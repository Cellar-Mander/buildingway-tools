using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Buildingway.Tools;

/// <summary>
/// `buildingway stryker`'s place in run-guard's queue (skinkit's dev-tools plugin), which runs one
/// local test, build or mutation run at a time. A run that has no ticket starts itself again
/// through run-guard; the one run-guard started finds its ticket and goes ahead. The queue's rules
/// (order, free memory, no full runs) stay in run-guard; this reads its ticket files and appends to its
/// log, so it relies on the fields named here.
/// </summary>
internal static partial class StrykerQueue
{
    /// <summary>Set for the run started through run-guard, so one that can't find its ticket stops instead of queueing behind itself.</summary>
    public const string RequeuedVariable = "BUILDINGWAY_STRYKER_REQUEUED";

    /// <param name="WaitedSeconds">How long the ticket waited for its turn.</param>
    internal sealed record Ticket(long Number, double WaitedSeconds);

    /// <summary>What to do: run on <paramref name="Ticket"/>, start again through <paramref name="RunGuard"/>, or (neither) run without the queue.</summary>
    internal sealed record Entry(Ticket? Ticket, string? RunGuard);

    /// <summary>A CI runner, as run-guard tells: CI=true alone could be set to skip the queue.</summary>
    public static bool IsCiRunner(string? ci, string? gitHubActions) => Stryker.IsCi(ci) && Stryker.IsCi(gitHubActions);

    /// <summary>run-guard's folder: its tickets, counter and lock.</summary>
    public static string Folder(string? runtimeDir, uint uid) =>
        Path.Combine(string.IsNullOrEmpty(runtimeDir) ? $"/tmp/run-guard-{uid.ToString(CultureInfo.InvariantCulture)}" : runtimeDir, "run-guard");

    /// <param name="requeued">Whether <see cref="RequeuedVariable"/> is set.</param>
    /// <param name="path">PATH, to find run-guard on.</param>
    public static Entry Enter(string folder, int pid, string proc, bool requeued, string? path, Action<string> warn)
    {
        if (HeldTicket(Path.Combine(folder, "tickets"), pid, proc) is { } ticket)
        {
            return new Entry(ticket, null);
        }
        if (requeued)
        {
            throw new ToolException($"run-guard started this run, but its ticket isn't in {folder}. Nothing ran. (Unset {RequeuedVariable} if you set it.)");
        }
        var runGuard = FindOnPath(path);
        if (runGuard is null && Directory.Exists(folder))
        {
            warn("⚠ run-guard's queue is in use here, but run-guard isn't on PATH: this run only waits for other buildingway stryker runs.");
        }
        return new Entry(null, runGuard);
    }

    /// <summary>
    /// The running ticket that one of this process's ancestors holds, or null. Going by ancestry
    /// rather than a variable or an option leaves nothing to set to skip the queue.
    /// </summary>
    public static Ticket? HeldTicket(string tickets, int pid, string proc)
    {
        var running = RunningTickets(tickets);
        if (running.Count == 0)
        {
            return null;
        }
        while (ReadStat(proc, pid) is var (parent, start))
        {
            // The start time tells a holder from a later process with its pid
            if (running.TryGetValue((pid, start), out var ticket))
            {
                return ticket;
            }
            pid = parent;
        }
        return null;
    }

    private static Dictionary<(int Pid, long Start), Ticket> RunningTickets(string folder)
    {
        var found = new Dictionary<(int, long), Ticket>();
        if (!Directory.Exists(folder))
        {
            return found;
        }
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(file));
                var t = json.RootElement;
                if (t.GetProperty("state").GetString() == "running")
                {
                    found[(t.GetProperty("pid").GetInt32(), t.GetProperty("start").GetInt64())] =
                        new Ticket(t.GetProperty("n").GetInt64(), t.GetProperty("began").GetDouble() - t.GetProperty("issued").GetDouble());
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // Finished meanwhile, or not a running ticket run-guard wrote
            }
        }
        return found;
    }

    /// <summary>The parent and start time from /proc/PID/stat, or null when the process is gone.</summary>
    private static (int Parent, long Start)? ReadStat(string proc, int pid)
    {
        try
        {
            // "PID (NAME) STATE PPID ... START ...": NAME may hold spaces and brackets
            var stat = File.ReadAllText(Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture), "stat"));
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return (int.Parse(fields[1], CultureInfo.InvariantCulture), long.Parse(fields[19], CultureInfo.InvariantCulture));
        }
        catch (IOException)
        {
            // Gone, or the walk went past the first process
        }
        return null;
    }

    private static string? FindOnPath(string? path) =>
        path?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder, "run-guard"))
            .FirstOrDefault(File.Exists);

    /// <summary>
    /// run-guard's arguments to run this command again in the queue, waiting as long as it takes. The
    /// command keeps a form run-guard knows (`buildingway stryker`), so it leaves the memory scope to this tool.
    /// </summary>
    /// <param name="processPath">This process: the tool's own launcher when installed globally, else dotnet.</param>
    public static string[] RunGuardArgs(string? processPath, string[] args) =>
    [
        "--max-wait", "0", "--",
        .. Path.GetFileName(processPath) == "buildingway" ? (string[])[processPath!] : ["dotnet", "buildingway"],
        "stryker", .. args,
    ];

    /// <summary>run-guard's log of each run's wait and peak memory.</summary>
    public static string PeaksPath(string? stateHome, string home) =>
        Path.Combine(string.IsNullOrEmpty(stateHome) ? Path.Combine(home, ".local", "state") : stateHome, "run-guard", "peaks.jsonl");

    /// <summary>The run's line for run-guard's log, with the fields run-guard writes for the runs it fences.</summary>
    public static string PeakLine(DateTime at, string cwd, string[] args, Stryker.Plan plan, long peakBytes, Ticket ticket, TimeSpan took, int exit) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["at"] = at.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            ["cwd"] = cwd,
            ["cmd"] = string.Join(' ', ((string[])["dotnet", "buildingway", "stryker", .. args]).Select(Quote)),
            ["concurrency"] = plan.Concurrency,
            ["peak_mib"] = peakBytes / (1024 * 1024),
            ["max_mib"] = plan.Ceiling / (1024 * 1024),
            ["waited_s"] = (long)Math.Round(ticket.WaitedSeconds),
            ["seconds"] = (long)Math.Round(took.TotalSeconds),
            ["exit"] = exit,
        });

    private static string Quote(string arg) => Plain().IsMatch(arg) ? arg : $"'{arg.Replace("'", "'\"'\"'")}'";

    [GeneratedRegex(@"^[A-Za-z0-9_@%+=:,./-]+\z")]
    private static partial Regex Plain();
}
