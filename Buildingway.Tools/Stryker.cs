using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Buildingway.Tools;

/// <summary>
/// Sizes a Stryker run to the machine: how many test runners at once, and the memory ceiling the
/// whole run (Stryker and its test hosts) gets. A mutant that loops while allocating, such as one
/// that removes a loop's increment, otherwise allocates in every runner until the machine stops
/// responding. Pure, so the sizing is tested without systemd or a Windows job; StrykerHost reads
/// the machine and launches the run.
/// </summary>
internal static partial class Stryker
{
    /// <summary>Overrides <see cref="DefaultRunnerMiB"/>, in MiB.</summary>
    public const string RunnerVariable = "BUILDINGWAY_STRYKER_RUNNER_MB";

    /// <summary>
    /// Memory to allow per test runner. Measured on Jaunt.Core.Tests (Stryker 5.0.0, 408 tests,
    /// 2026-11-13): one runner peaked at 606 MiB for the whole run, four at 1562 MiB, so about
    /// 320 MiB per extra runner (vstest.console about 300 MiB and the test host about 130 MiB at
    /// their peaks). 768 MiB leaves room for bigger test projects.
    /// </summary>
    public const long DefaultRunnerMiB = 768;

    private const long MiB = 1024 * 1024;

    /// <summary>The concurrency a Stryker config file sets.</summary>
    internal sealed record Configured(int Concurrency, string File);

    /// <param name="Args">The arguments to pass to dotnet stryker.</param>
    /// <param name="Concurrency">The concurrency chosen here or kept from the config file, or null when the arguments gave one.</param>
    /// <param name="Ceiling">The memory ceiling in bytes: half the memory available at the start.</param>
    /// <param name="Configured">What the config file set, when the arguments gave nothing.</param>
    internal sealed record Plan(string[] Args, int? Concurrency, long Ceiling, Configured? Configured = null);

    /// <summary>
    /// Adds --concurrency N unless the arguments give one, where N = max(1, min(cores / 2,
    /// ceiling / per-runner)) and the ceiling is half the available memory. A concurrency from the
    /// config file is the repo's choice: never raised, and lowered only when fewer runners fit.
    /// </summary>
    public static Plan Size(string[] args, int cores, long availableBytes, long runnerBytes, Configured? configured = null)
    {
        var ceiling = availableBytes / 2;
        if (GivesConcurrency(args))
        {
            return new Plan(args, null, ceiling);
        }
        var fits = Math.Max(1, ceiling / runnerBytes);
        if (configured is not null && configured.Concurrency <= fits)
        {
            return new Plan(args, configured.Concurrency, ceiling, configured);
        }
        var concurrency = (int)(configured is null ? Math.Max(1, Math.Min(cores / 2, fits)) : fits);
        return new Plan([.. args, "--concurrency", concurrency.ToString(CultureInfo.InvariantCulture)], concurrency, ceiling, configured);
    }

    /// <summary>True when the arguments set Stryker's concurrency (-c, --concurrency, with or without a value attached).</summary>
    public static bool GivesConcurrency(string[] args) => args.Any(a =>
        a is "-c" or "--concurrency"
        || a.StartsWith("--concurrency=", StringComparison.Ordinal)
        || a.StartsWith("--concurrency:", StringComparison.Ordinal)
        || a.StartsWith("-c=", StringComparison.Ordinal)
        || a.StartsWith("-c:", StringComparison.Ordinal));

    /// <summary>The config files Stryker.NET looks for in its working folder, in its order.</summary>
    private static readonly string[] DefaultConfigFiles = ["stryker-config.json", "stryker-config.yml", "stryker-config.yaml"];

    /// <summary>
    /// The concurrency in the config file Stryker.NET will read: the one -f/--config-file names, else
    /// the first default one in <paramref name="folder"/>. Null when the arguments give a concurrency or
    /// the file sets none; a value it can't use gets a warning (Stryker.NET reports a missing file itself).
    /// </summary>
    public static Configured? ConfiguredConcurrency(string[] args, string folder, Action<string> warn)
    {
        if (GivesConcurrency(args))
        {
            return null;
        }
        var file = NamedConfigFile(args) ?? DefaultConfigFiles.FirstOrDefault(f => File.Exists(Path.Combine(folder, f)));
        if (string.IsNullOrEmpty(file) || !File.Exists(Path.Combine(folder, file)))
        {
            return null;
        }
        try
        {
            var text = File.ReadAllText(Path.Combine(folder, file));
            var value = file.EndsWith(".yml", StringComparison.Ordinal) || file.EndsWith(".yaml", StringComparison.Ordinal)
                ? YamlConcurrency().Match(text).Groups[2].Value
                : JsonConcurrency(text);
            if (value.Length == 0)
            {
                return null;
            }
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var concurrency) && concurrency > 0)
            {
                return new Configured(concurrency, file);
            }
            warn($"⚠ {file} sets concurrency {value}, not a whole number above 0; sizing the run as if it set none.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            warn($"⚠ Couldn't read a concurrency from {file} ({e.Message}); sizing the run as if it set none.");
        }
        return null;
    }

    /// <summary>The file -f or --config-file names: "-f X", "-f=X" or "-f:X", but not "-fX".</summary>
    private static string? NamedConfigFile(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            foreach (var option in (string[])["-f", "--config-file"])
            {
                if (args[i] == option)
                {
                    return i + 1 < args.Length ? args[i + 1] : "";
                }
                if (args[i].StartsWith(option + "=", StringComparison.Ordinal) || args[i].StartsWith(option + ":", StringComparison.Ordinal))
                {
                    return args[i][(option.Length + 1)..];
                }
            }
        }
        return null;
    }

    /// <summary>stryker-config.concurrency as written, or "" when it isn't set.</summary>
    private static string JsonConcurrency(string text)
    {
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("stryker-config", out var config) && config.ValueKind == JsonValueKind.Object
            && config.TryGetProperty("concurrency", out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetRawText()
            : "";
    }

    // Only the one key, so no YAML parser
    [GeneratedRegex("""^[ \t]+concurrency:[ \t]*(['"]?)(\d+)\1[ \t]*(?:#.*)?\r?$""", RegexOptions.Multiline)]
    private static partial Regex YamlConcurrency();

    /// <summary>Only asks for Stryker's help: nothing runs, so it needs no queue and no limits.</summary>
    public static bool IsHelp(string[] args) => args is ["-h" or "-?" or "--help"];

    /// <summary>Bytes per runner: <see cref="RunnerVariable"/> in MiB when set, else the default.</summary>
    public static long RunnerBytes(string? variable)
    {
        if (string.IsNullOrEmpty(variable))
        {
            return DefaultRunnerMiB * MiB;
        }
        return long.TryParse(variable, NumberStyles.None, CultureInfo.InvariantCulture, out var mib) && mib is > 0 and <= long.MaxValue / MiB
            ? mib * MiB
            : throw new ToolException($"{RunnerVariable} must be a whole number of MiB above 0, not \"{variable}\".", 2);
    }

    /// <summary>CI providers set CI=true; there the runner is disposable, so only the concurrency is capped.</summary>
    public static bool IsCi(string? variable) => string.Equals(variable, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>MemAvailable from /proc/meminfo, in bytes, or null when it isn't there.</summary>
    public static long? MemAvailable(string meminfo)
    {
        foreach (var line in meminfo.Split('\n'))
        {
            // "MemAvailable:    4921244 kB"
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["MemAvailable:", var kb, "kB"] && long.TryParse(kb, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return value * 1024;
            }
        }
        return null;
    }

    /// <summary>
    /// The systemd-run arguments that run dotnet stryker in a transient user scope: a cgroup with
    /// the ceiling and no swap, which the test hosts Stryker starts inherit. The kernel's OOM
    /// killer then ends the biggest process in it (the runaway test host) instead of the machine
    /// thrashing. <paramref name="oomPolicy"/> keeps the scope running when that happens; systemd
    /// 253 and later otherwise stop the whole scope, and earlier ones don't accept it on a scope.
    /// </summary>
    /// <param name="unit">The scope's name, so the run's processes can be found in its cgroup; systemd picks one when null.</param>
    public static string[] SystemdRunArgs(long ceiling, bool oomPolicy, string? unit, string[] strykerArgs) =>
    [
        "--user", "--scope", "--quiet",
        .. unit is null ? [] : (string[])["--unit", unit],
        "-p", $"MemoryMax={ceiling.ToString(CultureInfo.InvariantCulture)}",
        "-p", "MemorySwapMax=0",
        .. oomPolicy ? (string[])["-p", "OOMPolicy=continue"] : [],
        "--", "dotnet", "stryker", .. strykerArgs,
    ];

    /// <summary>The scope a run started by process <paramref name="pid"/> runs in.</summary>
    public static string ScopeUnit(int pid) => $"buildingway-stryker-{pid.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The cgroup directory under /sys/fs/cgroup from a /proc/PID/cgroup file, when the process is
    /// in <paramref name="unit"/>'s scope yet (systemd moves it there just after it starts); else null.
    /// </summary>
    public static string? ScopeCgroup(string procCgroup, string unit)
    {
        // cgroup v2: "0::/user.slice/.../app.slice/buildingway-stryker-123.scope"
        var line = procCgroup.Split('\n').FirstOrDefault(l => l.StartsWith("0::/", StringComparison.Ordinal));
        return line is not null && line.EndsWith($"/{unit}.scope", StringComparison.Ordinal) ? line[3..] : null;
    }

    /// <summary>
    /// The OOM killer's first pick in the scope: every process but the dotnet stryker launcher
    /// (<paramref name="root"/>) and the Stryker host it starts. Left alone, the killer picks the
    /// biggest process, and when two runaway test hosts overflow the ceiling at once that can be
    /// Stryker itself, ending the run without a report (seen on jaunt, 2026-11-13).
    /// </summary>
    public static bool IsExpendable(int pid, int root, string cmdline) =>
        pid != root && !cmdline.Contains("Stryker.CLI", StringComparison.Ordinal);

    /// <summary>The oom_score_adj given to expendable processes: always killed before one at 0.</summary>
    public const string ExpendableOomScore = "1000";

    /// <summary>The one line saying what the run gets.</summary>
    /// <param name="ceilingBy">What enforces the ceiling, or null when nothing does.</param>
    public static string Summary(Plan plan, int cores, long availableBytes, long runnerBytes, string? ceilingBy)
    {
        var concurrency = plan switch
        {
            { Concurrency: null } => "concurrency as given",
            { Concurrency: { } n, Configured: { } c } when n == c.Concurrency => $"concurrency {n} from {c.File}",
            { Concurrency: { } n, Configured: { } c } =>
                $"concurrency {n}, lowered from the {c.Concurrency} {c.File} sets: {MiBs(plan.Ceiling)} holds {n} at {MiBs(runnerBytes)} per runner",
            { Concurrency: { } n } => $"concurrency {n} ({cores} cores, {MiBs(availableBytes)} available, {MiBs(runnerBytes)} per runner)",
        };
        var ceiling = ceilingBy is null ? "no memory ceiling" : $"memory ceiling {MiBs(plan.Ceiling)} ({ceilingBy})";
        return $"Stryker: {concurrency}; {ceiling}";
    }

    private static string MiBs(long bytes) => $"{(bytes / MiB).ToString(CultureInfo.InvariantCulture)} MiB";
}
