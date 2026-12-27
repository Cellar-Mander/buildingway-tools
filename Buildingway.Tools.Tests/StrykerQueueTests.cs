using System.Text.Json;

namespace Buildingway.Tools.Tests;

public sealed class StrykerQueueTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("buildingway-queue").FullName;

    private readonly List<string> warnings = [];

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Queue => Path.Combine(root, "run-guard");

    private string Proc => Path.Combine(root, "proc");

    /// <summary>A process as /proc shows it, with a name that has the separators in it.</summary>
    private void Process(int pid, int parent, long start)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Proc, $"{pid}")).FullName;
        File.WriteAllText(Path.Combine(folder, "stat"),
            $"{pid} (a) b 9 (c) S {parent} 1 1 0 -1 4194560 1 2 3 4 5 6 7 8 20 0 1 0 {start} 1000 10 18446744073709551615\n");
    }

    /// <summary>A ticket file as run-guard writes it.</summary>
    private void WriteTicket(int n, string text) =>
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Queue, "tickets")).FullName, $"{n}.json"), text);

    private void Running(int n, int pid, long start, string state = "running") => WriteTicket(n,
        $$"""{"n": {{n}}, "cmd": "x", "cwd": "/x", "issued": 1000.25, "state": "{{state}}", "pid": {{pid}}, "start": {{start}}, "began": 1012.75, "log": "/data/peaks.jsonl"}""");

    /// <summary>A folder on PATH with a run-guard in it.</summary>
    private string PathWithRunGuard()
    {
        var bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName;
        File.WriteAllText(Path.Combine(bin, "run-guard"), "");
        return bin;
    }

    private StrykerQueue.Entry Enter(bool requeued = false, string? path = null) =>
        StrykerQueue.Enter(Queue, 30, Proc, requeued, path, warnings.Add);

    // This process is 30, started by 20 (dotnet), started by 10 (run-guard), started by 1
    private void Family()
    {
        Process(30, 20, 300);
        Process(20, 10, 200);
        Process(10, 1, 100);
        Process(1, 0, 1);
    }

    [Fact]
    public void ARunRunGuardStartedUsesItsTicket()
    {
        Family();
        Running(6, pid: 99, start: 100);
        Running(7, pid: 10, start: 100);

        var entry = Enter(path: PathWithRunGuard());

        Assert.Equal(new StrykerQueue.Entry(new StrykerQueue.Ticket(7, 12.5, "/data/peaks.jsonl"), null), entry);
        Assert.Equal(entry, Enter(requeued: true, path: PathWithRunGuard()));
    }

    [Fact]
    public void ABareRunGoesThroughRunGuard()
    {
        Family();
        var bin = PathWithRunGuard();
        var path = string.Join(Path.PathSeparator, Path.Combine(root, "nothing"), bin);

        // No queue folder yet, then one with someone else's run in it
        Assert.Equal(new StrykerQueue.Entry(null, Path.Combine(bin, "run-guard")), Enter(path: path));
        Running(7, pid: 99, start: 100);
        Assert.Equal(new StrykerQueue.Entry(null, Path.Combine(bin, "run-guard")), Enter(path: path));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(10, 101, "running")] // an earlier process with the ancestor's pid
    [InlineData(10, 100, "waiting")] // not its turn yet
    [InlineData(40, 100, "running")] // no ancestor
    public void OnlyAnAncestorsRunningTicketCounts(int pid, long start, string state)
    {
        Family();
        Running(7, pid, start, state);

        Assert.Null(StrykerQueue.HeldTicket(Path.Combine(Queue, "tickets"), 30, Proc));
    }

    [Fact]
    public void UnreadableTicketsArePassedOver()
    {
        Family();
        WriteTicket(1, "{");
        WriteTicket(2, "[]");
        WriteTicket(3, """{"n": 3, "state": "running"}""");
        WriteTicket(4, """{"n": 4, "state": "running", "pid": "10", "start": 100, "issued": 1, "began": 2}""");
        WriteTicket(5, """{"n": 5, "state": "running", "pid": 1.5, "start": 100, "issued": 1, "began": 2}""");
        Running(7, pid: 10, start: 100);

        Assert.Equal(7, StrykerQueue.HeldTicket(Path.Combine(Queue, "tickets"), 30, Proc)?.Number);
    }

    [Fact]
    public void ARequeuedRunWithoutATicketStopsInsteadOfQueueingBehindItself()
    {
        Family();
        Running(7, pid: 99, start: 100);

        var e = Assert.Throws<ToolException>(() => Enter(requeued: true, path: PathWithRunGuard()));

        Assert.Contains("Nothing ran", e.Message);
        Assert.Contains(StrykerQueue.RequeuedVariable, e.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithoutRunGuardARunGoesOnAndWarnsWhereTheQueueIsInUse(string? path)
    {
        Family();

        Assert.Equal(new StrykerQueue.Entry(null, null), Enter(path: path));
        Assert.Empty(warnings);

        Directory.CreateDirectory(Queue);
        Assert.Equal(new StrykerQueue.Entry(null, null), Enter(path: path));
        Assert.Contains("run-guard isn't on PATH", Assert.Single(warnings));
    }

    [Theory]
    [InlineData("true", "true", true)]
    [InlineData("true", null, false)] // an agent could set CI=true to skip the queue
    [InlineData(null, "true", false)]
    [InlineData(null, null, false)]
    public void ACiRunnerSetsBothVariables(string? ci, string? gitHubActions, bool expected)
    {
        Assert.Equal(expected, StrykerQueue.IsCiRunner(ci, gitHubActions));
    }

    [Theory]
    [InlineData("/run/user/1000", "/run/user/1000/run-guard")]
    [InlineData("", "/tmp/run-guard-1000/run-guard")]
    [InlineData(null, "/tmp/run-guard-1000/run-guard")]
    public void TheFolderIsRunGuards(string? runtimeDir, string expected)
    {
        Assert.Equal(expected, StrykerQueue.Folder(runtimeDir, 1000).Replace('\\', '/'));
    }

    [Fact]
    public void RunGuardGetsACommandItKnows()
    {
        // A local tool runs under dotnet
        Assert.Equal(
            ["--max-wait", "0", "--", "dotnet", "buildingway", "stryker", "--mutate", "**/A b.cs"],
            StrykerQueue.RunGuardArgs("/usr/lib/dotnet/dotnet", ["--mutate", "**/A b.cs"]));
        Assert.Equal(
            ["--max-wait", "0", "--", "dotnet", "buildingway", "stryker"],
            StrykerQueue.RunGuardArgs(null, []));
        // `dotnet tool install -g` and --tool-path make a launcher
        Assert.Equal(
            ["--max-wait", "0", "--", "/home/u/.dotnet/tools/buildingway", "stryker", "-m", "x"],
            StrykerQueue.RunGuardArgs("/home/u/.dotnet/tools/buildingway", ["-m", "x"]));
    }

    [Fact]
    public void ARunGuardThatCantStartIsAnError()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }
        // Success would replace this process, so only the failure can be tested here
        var missing = Path.Combine(root, "run-guard");

        var e = Assert.Throws<ToolException>(() => StrykerHost.BecomeRunGuard(missing, ["--", "x"]));

        Assert.Equal($"Couldn't start {missing}: No such file or directory", e.Message);
    }

    [Fact]
    public void ATicketFromAnOlderRunGuardNamesNoLog()
    {
        Family();
        WriteTicket(7, """{"n": 7, "state": "running", "pid": 10, "start": 100, "issued": 1000.25, "began": 1012.75}""");

        Assert.Equal(new StrykerQueue.Ticket(7, 12.5, null), StrykerQueue.HeldTicket(Path.Combine(Queue, "tickets"), 30, Proc));
    }

    [Fact]
    public void TheLineIsAddedToTheLogTheTicketNames()
    {
        var log = Path.Combine(root, "data", "peaks.jsonl");

        StrykerHost.LogPeak(log, "first");
        StrykerHost.LogPeak(log, "second");

        Assert.Equal("first\nsecond\n", File.ReadAllText(log));
    }

    [Fact]
    public void ALogThatCantBeWrittenDoesntFailTheRun()
    {
        StrykerHost.LogPeak(root, "line");

        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void ThePeakLineHasRunGuardsFields()
    {
        const long mib = 1024 * 1024;
        var plan = new Stryker.Plan([], 4, 3000 * mib);

        var line = StrykerQueue.PeakLine(
            new DateTime(2026, 12, 24, 16, 5, 9), "/repo/a", ["--mutate", "**/It's.cs", "-c", "4"], plan, 1562 * mib,
            new StrykerQueue.Ticket(7, 12.6, null), TimeSpan.FromSeconds(80.4), 3);

        Assert.DoesNotContain('\n', line);
        using var json = JsonDocument.Parse(line);
        Assert.Equal(
            [
                "at=2026-12-24T16:05:09", "cwd=/repo/a", """cmd=dotnet buildingway stryker --mutate '**/It'"'"'s.cs' -c 4""",
                "concurrency=4", "peak_mib=1562", "max_mib=3000", "waited_s=13", "seconds=80", "exit=3",
            ],
            json.RootElement.EnumerateObject().Select(p => $"{p.Name}={p.Value}"));
    }
}
