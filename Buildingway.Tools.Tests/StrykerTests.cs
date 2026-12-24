using System.Runtime.InteropServices;

namespace Buildingway.Tools.Tests;

public sealed class StrykerTests
{
    private const long MiB = 1024 * 1024;

    private const long GiB = 1024 * MiB;

    [Fact]
    public void TheCoresLimitWhenMemoryIsPlentiful()
    {
        var plan = Stryker.Size([], cores: 12, availableBytes: 64 * GiB, runnerBytes: 768 * MiB);

        Assert.Equal(6, plan.Concurrency);
        Assert.Equal(32 * GiB, plan.Ceiling);
        Assert.Equal(["--concurrency", "6"], plan.Args);
    }

    [Fact]
    public void HalfTheAvailableMemoryLimitsWhenItIsScarce()
    {
        // The 2026-11-13 freeze: 12 cores, about 4.7 GiB available; 2.35 GiB / 768 MiB = 3
        var plan = Stryker.Size(["--mutate", "**/Tokeniser.cs"], cores: 12, availableBytes: 4813 * MiB, runnerBytes: 768 * MiB);

        Assert.Equal(3, plan.Concurrency);
        Assert.Equal(4813 * MiB / 2, plan.Ceiling);
        Assert.Equal(["--mutate", "**/Tokeniser.cs", "--concurrency", "3"], plan.Args);
    }

    [Fact]
    public void ARunnerFitsExactlyAtTheBoundary()
    {
        Assert.Equal(2, Stryker.Size([], 12, 4 * 768 * MiB, 768 * MiB).Concurrency);
        Assert.Equal(1, Stryker.Size([], 12, 4 * 768 * MiB - 1, 768 * MiB).Concurrency);
    }

    [Fact]
    public void OneCoreStillGetsOneRunner()
    {
        // cores / 2 is 0
        Assert.Equal(1, Stryker.Size([], cores: 1, availableBytes: 64 * GiB, runnerBytes: 768 * MiB).Concurrency);
        Assert.Equal(1, Stryker.Size([], cores: 3, availableBytes: 64 * GiB, runnerBytes: 768 * MiB).Concurrency);
    }

    [Fact]
    public void LowMemoryStillGetsOneRunner()
    {
        var plan = Stryker.Size([], cores: 12, availableBytes: 600 * MiB, runnerBytes: 768 * MiB);

        Assert.Equal(1, plan.Concurrency);
        Assert.Equal(300 * MiB, plan.Ceiling);
    }

    [Fact]
    public void NoMemoryAtAllStillGetsOneRunner()
    {
        Assert.Equal(1, Stryker.Size([], 12, 0, 768 * MiB).Concurrency);
    }

    [Theory]
    [InlineData("--concurrency", "8")]
    [InlineData("-c", "8")]
    [InlineData("--concurrency=8")]
    [InlineData("--concurrency:8")]
    [InlineData("-c=8")]
    [InlineData("-c:8")]
    public void AGivenConcurrencyIsLeftAlone(params string[] given)
    {
        string[] args = ["--mutate", "**/A.cs", .. given];

        var plan = Stryker.Size(args, cores: 12, availableBytes: 4 * GiB, runnerBytes: 768 * MiB);

        Assert.Null(plan.Concurrency);
        Assert.Equal(args, plan.Args);
        // The ceiling still applies
        Assert.Equal(2 * GiB, plan.Ceiling);
    }

    [Theory]
    [InlineData("--config-file")]
    [InlineData("-cf")]
    [InlineData("--concurrent")]
    [InlineData("c")]
    public void LookalikeArgumentsAreNotAConcurrency(string arg)
    {
        Assert.False(Stryker.GivesConcurrency([arg, "8"]));
    }

    [Theory]
    [InlineData(4)] // fewer than the 6 the cores allow: not raised
    [InlineData(8)] // more than half the cores, but it fits
    [InlineData(10)] // 8 GiB / 768 MiB = 10
    public void TheConfigFilesConcurrencyIsKeptWhenItFits(int concurrency)
    {
        string[] args = ["--mutate", "**/A.cs"];

        var plan = Stryker.Size(args, 12, 16 * GiB, 768 * MiB, new(concurrency, "stryker-config.json"));

        Assert.Equal(args, plan.Args);
        Assert.Equal(concurrency, plan.Concurrency);
        Assert.Equal(8 * GiB, plan.Ceiling);
        Assert.StartsWith($"Stryker: concurrency {concurrency} from stryker-config.json; ", Stryker.Summary(plan, 12, 16 * GiB, 768 * MiB, null));
    }

    [Theory]
    [InlineData(4, 12, 4 * GiB, 2)]
    [InlineData(4, 12, GiB, 1)]
    [InlineData(10, 4, 8 * GiB, 5)] // what fits, not half the cores
    public void TheConfigFilesConcurrencyIsLoweredToWhatFits(int set, int cores, long available, int fits)
    {
        var plan = Stryker.Size(["-m", "x"], cores, available, 768 * MiB, new(set, "stryker-config.json"));

        Assert.Equal(["-m", "x", "--concurrency", $"{fits}"], plan.Args);
        Assert.Equal(fits, plan.Concurrency);
        Assert.StartsWith(
            $"Stryker: concurrency {fits}, lowered from the {set} stryker-config.json sets: {available / 2 / MiB} MiB holds {fits} at 768 MiB per runner; ",
            Stryker.Summary(plan, cores, available, 768 * MiB, null));
    }

    /// <summary>ConfiguredConcurrency in a folder with these files.</summary>
    private static Stryker.Configured? Configured(string[] args, List<string> warnings, params (string Name, string Text)[] files)
    {
        var folder = Directory.CreateTempSubdirectory("buildingway-stryker").FullName;
        try
        {
            foreach (var (name, text) in files)
            {
                File.WriteAllText(Path.Combine(folder, name), text);
            }
            return Stryker.ConfiguredConcurrency(args, folder, warnings.Add);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Json(string concurrency) => $$"""{ "stryker-config": { "concurrency": {{concurrency}} } }""";

    [Fact]
    public void TheDefaultConfigFilesAreReadInStrykersOrder()
    {
        var warnings = new List<string>();
        (string, string) json = ("stryker-config.json", Json("4"));
        (string, string) yml = ("stryker-config.yml", "stryker-config:\n  concurrency: 5\n");
        (string, string) yaml = ("stryker-config.yaml", "stryker-config:\n  concurrency: 6\n");

        Assert.Equal(new(4, "stryker-config.json"), Configured([], warnings, json, yml, yaml));
        Assert.Equal(new(5, "stryker-config.yml"), Configured([], warnings, yml, yaml));
        Assert.Equal(new(6, "stryker-config.yaml"), Configured([], warnings, yaml));
        Assert.Null(Configured([], warnings));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("-f", "ci.json")]
    [InlineData("--config-file", "ci.json")]
    [InlineData("-f=ci.json")]
    [InlineData("-f:ci.json")]
    [InlineData("--config-file=ci.json")]
    [InlineData("--config-file:ci.json")]
    public void TheNamedConfigFileWinsOverTheDefault(params string[] named)
    {
        var warnings = new List<string>();
        (string, string)[] files = [("stryker-config.json", Json("4")), ("ci.json", Json("2"))];

        Assert.Equal(new(2, "ci.json"), Configured(["-m", "x", .. named], warnings, files));
        // Without the file Stryker.NET fails, so the default doesn't stand in
        Assert.Null(Configured(["-m", "x", .. named], warnings, files[0]));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("-fci.json")] // Stryker.NET doesn't take this form
    [InlineData("--config-files=ci.json")]
    public void LookalikeArgumentsNameNoConfigFile(string arg)
    {
        Assert.Equal(new(4, "stryker-config.json"), Configured([arg], [], ("stryker-config.json", Json("4")), ("ci.json", Json("2"))));
    }

    [Fact]
    public void ATrailingConfigOptionNamesNothing()
    {
        // Stryker.NET refuses it; it only mustn't crash here first
        Assert.Equal(new(4, "stryker-config.json"), Configured(["-f"], [], ("stryker-config.json", Json("4"))));
    }

    [Fact]
    public void AnEmptyConfigOptionNamesNothing()
    {
        Assert.Null(Configured(["-f="], [], ("stryker-config.json", Json("4"))));
    }

    [Fact]
    public void AnExplicitConcurrencyWinsOverTheConfigFile()
    {
        Assert.Null(Configured(["-c", "8"], [], ("stryker-config.json", Json("4"))));
    }

    [Fact]
    public void JsonCommentsAreSkipped()
    {
        const string text = """
            {
              // "concurrency": 9,
              "stryker-config": { /* repo's choice */ "project": "http://x", "concurrency": 3 }
            }
            """;

        Assert.Equal(new(3, "stryker-config.json"), Configured([], [], ("stryker-config.json", text)));
    }

    [Theory]
    [InlineData("stryker-config:\r\n  concurrency: '3' # why\r\n", 3)]
    [InlineData("stryker-config:\n  concurrency: \"3\"", 3)]
    [InlineData("stryker-config:\n  # concurrency: 3\n", null)]
    [InlineData("stryker-config:\n  max-concurrency: 3\n", null)]
    [InlineData("concurrency: 3\n", null)] // not under stryker-config
    public void YamlConcurrencyIsRead(string text, int? expected)
    {
        Assert.Equal(expected, Configured([], [], ("stryker-config.yml", text))?.Concurrency);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{ "stryker-config": 1 }""")]
    [InlineData("""{ "stryker-config": {} }""")]
    [InlineData("""{ "stryker-config": { "concurrency": null } }""")]
    [InlineData("""{ "concurrency": 4 }""")]
    public void AConfigFileWithoutAConcurrencySetsNone(string text)
    {
        var warnings = new List<string>();

        Assert.Null(Configured([], warnings, ("stryker-config.json", text)));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("1.5")]
    [InlineData("\"4\"")]
    [InlineData("true")]
    [InlineData("4")] // the closing braces are missing
    public void AnUnusableConfigConcurrencyIsSaid(string value)
    {
        var warnings = new List<string>();
        var text = value == "4" ? """{ "stryker-config": { "concurrency": 4""" : Json(value);

        Assert.Null(Configured([], warnings, ("stryker-config.json", text)));

        var warning = Assert.Single(warnings);
        Assert.Contains("stryker-config.json", warning);
        Assert.Contains("sizing the run as if it set none", warning);
    }

    [Fact]
    public void OnlyABareHelpOptionIsHelp()
    {
        Assert.True(Stryker.IsHelp(["--help"]));
        Assert.True(Stryker.IsHelp(["-h"]));
        Assert.True(Stryker.IsHelp(["-?"]));
        Assert.False(Stryker.IsHelp([]));
        Assert.False(Stryker.IsHelp(["--version"])); // Stryker.NET's option for the project's version
        Assert.False(Stryker.IsHelp(["-m", "--help"]));
    }

    [Fact]
    public void RunnerSizeDefaultsAndCanBeOverridden()
    {
        Assert.Equal(Stryker.DefaultRunnerMiB * MiB, Stryker.RunnerBytes(null));
        Assert.Equal(Stryker.DefaultRunnerMiB * MiB, Stryker.RunnerBytes(""));
        Assert.Equal(1536 * MiB, Stryker.RunnerBytes("1536"));
        Assert.Equal(MiB, Stryker.RunnerBytes("1"));
        // The largest size whose bytes fit in a long
        Assert.Equal(long.MaxValue / MiB * MiB, Stryker.RunnerBytes((long.MaxValue / MiB).ToString()));
        Assert.Throws<ToolException>(() => Stryker.RunnerBytes((long.MaxValue / MiB + 1).ToString()));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1.5")]
    [InlineData("1.5G")]
    [InlineData(" 512")]
    [InlineData("99999999999999999")]
    public void ABadRunnerSizeIsRefused(string value)
    {
        var e = Assert.Throws<ToolException>(() => Stryker.RunnerBytes(value));

        Assert.Equal(2, e.ExitCode);
        Assert.Contains(Stryker.RunnerVariable, e.Message);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void CiIsCiEqualsTrue(string? value, bool ci)
    {
        Assert.Equal(ci, Stryker.IsCi(value));
    }

    [Fact]
    public void MemAvailableIsReadFromMeminfo()
    {
        const string meminfo = """
            MemTotal:       16316308 kB
            MemFree:          512000 kB
            MemAvailable:    4921244 kB
            Buffers:          123456 kB
            """;

        Assert.Equal(4921244L * 1024, Stryker.MemAvailable(meminfo));
    }

    [Theory]
    [InlineData("MemTotal:       16316308 kB\nMemFree:          512000 kB\n")]
    [InlineData("MemAvailable:    lots kB\n")]
    [InlineData("MemAvailable:    4921244 MB\n")]
    [InlineData("")]
    public void MemAvailableIsNullWhenMissingOrUnreadable(string meminfo)
    {
        Assert.Null(Stryker.MemAvailable(meminfo));
    }

    [Fact]
    public void SystemdRunPutsStrykerInACappedScopeWithoutSwap()
    {
        Assert.Equal(
            ["--user", "--scope", "--quiet", "--unit", "buildingway-stryker-42", "-p", "MemoryMax=2147483648", "-p", "MemorySwapMax=0", "-p", "OOMPolicy=continue", "--", "dotnet", "stryker", "--concurrency", "3"],
            Stryker.SystemdRunArgs(2 * GiB, oomPolicy: true, Stryker.ScopeUnit(42), ["--concurrency", "3"]));
        Assert.Equal(
            ["--user", "--scope", "--quiet", "-p", "MemoryMax=2147483648", "-p", "MemorySwapMax=0", "--", "dotnet", "stryker"],
            Stryker.SystemdRunArgs(2 * GiB, oomPolicy: false, null, []));
    }

    [Fact]
    public void TheScopeCgroupIsFoundOnceTheProcessIsInIt()
    {
        const string unit = "buildingway-stryker-42";

        Assert.Equal(
            "/user.slice/user-1000.slice/user@1000.service/app.slice/buildingway-stryker-42.scope",
            Stryker.ScopeCgroup("0::/user.slice/user-1000.slice/user@1000.service/app.slice/buildingway-stryker-42.scope\n", unit));
        // Still in the caller's cgroup, just after starting: never touch those processes
        Assert.Null(Stryker.ScopeCgroup("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-claude.scope\n", unit));
        // Another run's scope whose pid starts the same
        Assert.Null(Stryker.ScopeCgroup("0::/user.slice/app.slice/buildingway-stryker-421.scope\n", unit));
        Assert.Null(Stryker.ScopeCgroup("0::/user.slice/app.slice/xbuildingway-stryker-42.scope\n", unit));
        // cgroup v1 lines only
        Assert.Null(Stryker.ScopeCgroup("12:memory:/user.slice/app.slice/buildingway-stryker-42.scope\n", unit));
        Assert.Equal("/a/buildingway-stryker-42.scope", Stryker.ScopeCgroup("12:memory:/x\n0::/a/buildingway-stryker-42.scope", unit));
    }

    [Fact]
    public void TestProcessesAreTheOomKillersPickNotStryker()
    {
        // The processes in a jaunt run's scope, 2026-11-13
        Assert.False(Stryker.IsExpendable(205862, root: 205862, "/usr/bin/dotnet stryker --concurrency 1 "));
        Assert.False(Stryker.IsExpendable(205875, root: 205862, "/usr/lib/dotnet/dotnet /home/u/.nuget/packages/dotnet-stryker/5.0.0/tools/net10.0/any/Stryker.CLI.dll --concurrency 1 "));
        Assert.True(Stryker.IsExpendable(206044, root: 205862, "/usr/bin/dotnet /tmp/j/.vstest/tools/net8.0/vstest.console.dll /parentprocessid:205875 /port:33349 "));
        Assert.True(Stryker.IsExpendable(207785, root: 205862, "/usr/lib/dotnet/dotnet exec --runtimeconfig /repo/Jaunt.Core.Tests/bin/Debug/net10.0/Jaunt.Core.Tests.runtimeconfig.json "));
        Assert.Equal("1000", Stryker.ExpendableOomScore);
    }

    [Fact]
    public void TheSummaryNamesConcurrencyAndCeiling()
    {
        var plan = Stryker.Size([], 12, 4813 * MiB, 768 * MiB);

        Assert.Equal(
            "Stryker: concurrency 3 (12 cores, 4813 MiB available, 768 MiB per runner); memory ceiling 2406 MiB (systemd scope)",
            Stryker.Summary(plan, 12, 4813 * MiB, 768 * MiB, "systemd scope"));
        Assert.Equal(
            "Stryker: concurrency as given; no memory ceiling",
            Stryker.Summary(Stryker.Size(["-c", "2"], 12, 4813 * MiB, 768 * MiB), 12, 4813 * MiB, 768 * MiB, null));
    }

    [Fact]
    public void JobObjectStructsHaveTheWin64Layout()
    {
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION is 144 bytes on x64 Windows and MEMORYSTATUSEX 64;
        // a wrong size makes SetInformationJobObject fail with ERROR_BAD_LENGTH
        Assert.Equal(144, Marshal.SizeOf<StrykerHost.ExtendedLimitInformation>());
        Assert.Equal(120, Marshal.OffsetOf<StrykerHost.ExtendedLimitInformation>(nameof(StrykerHost.ExtendedLimitInformation.JobMemoryLimit)).ToInt32());
        Assert.Equal(64, Marshal.SizeOf<StrykerHost.MemoryStatusEx>());
    }
}
