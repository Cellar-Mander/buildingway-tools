namespace Buildingway.Tools.Tests;

public sealed class DevPluginTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("buildingway-dev").FullName;
    private readonly StringWriter output = new();
    private readonly StringWriter error = new();

    public DevPluginTests()
    {
        // A build output: dependency, plugin dll, manifest and icon
        Directory.CreateDirectory(Path.Combine(Build, "images"));
        File.WriteAllText(Path.Combine(Build, "Dep.dll"), "dep");
        File.WriteAllText(Path.Combine(Build, "MyPlugin.dll"), "plugin");
        File.WriteAllText(Path.Combine(Build, "MyPlugin.json"), "{}");
        File.WriteAllText(Path.Combine(Build, "images", "icon.png"), "icon");
        dotnet.From = Build;
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string Build => Path.Combine(root, "build");

    private string DevDir => Path.Combine(root, "dev");

    private string Info => Path.Combine(DevDir, ".claim", "info");

    private DevPlugin From(string checkout) => new(DevDir, checkout, output, error);

    private const string Details = "branch=main\ncommit=abc1234\ntask=e9dfe430\ndeployed=2026-11-05T19:00:00+01:00\n";

    [Fact]
    public void DeployClaimsAndCopiesEverything()
    {
        // revert-check: not revert-sensitive (kills a surviving mutant: pins existing behaviour)
        Assert.Equal(0, From("/repo/a").Deploy(Build, "MyPlugin", Details));

        Assert.Equal("plugin", File.ReadAllText(Path.Combine(DevDir, "MyPlugin.dll")));
        Assert.Equal("dep", File.ReadAllText(Path.Combine(DevDir, "Dep.dll")));
        Assert.Equal("icon", File.ReadAllText(Path.Combine(DevDir, "images", "icon.png")));
        Assert.Empty(Directory.EnumerateFiles(DevDir, "*.tmp", SearchOption.AllDirectories));
        // The earlier scripts' format, LF and no BOM, so their checkouts can still read the claim
        Assert.Equal("checkout=/repo/a\n" + Details, File.ReadAllText(Info));
        Assert.Equal((byte)'c', File.ReadAllBytes(Info)[0]);
        Assert.Equal(
            $"Deployed to {DevDir}:\n  checkout=/repo/a\n  branch=main\n  commit=abc1234\n  task=e9dfe430\n  deployed=2026-11-05T19:00:00+01:00\n",
            output.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void AStaleTempFileFromAnInterruptedCopyIsOverwritten()
    {
        // revert-check: not revert-sensitive (kills a surviving mutant: pins existing behaviour)
        Directory.CreateDirectory(DevDir);
        File.WriteAllText(Path.Combine(DevDir, ".MyPlugin.dll.tmp"), "half a copy");

        Assert.Equal(0, From("/repo/a").Deploy(Build, "MyPlugin", Details));

        Assert.Equal("plugin", File.ReadAllText(Path.Combine(DevDir, "MyPlugin.dll")));
        Assert.Empty(Directory.EnumerateFiles(DevDir, "*.tmp"));
    }

    [Fact]
    public void AnotherCheckoutCantDeployOrRelease()
    {
        // revert-check: not revert-sensitive (kills a surviving mutant: pins existing behaviour)
        From("/repo/a").Deploy(Build, "MyPlugin", Details);
        File.WriteAllText(Path.Combine(Build, "MyPlugin.dll"), "other build");

        Assert.Equal(1, From("/repo/b").Deploy(Build, "MyPlugin", Details));
        Assert.Equal("plugin", File.ReadAllText(Path.Combine(DevDir, "MyPlugin.dll")));
        Assert.Equal(1, From("/repo/b").Release(force: false));
        Assert.True(File.Exists(Info));

        var claim = "  checkout=/repo/a\n  branch=main\n  commit=abc1234\n  task=e9dfe430\n  deployed=2026-11-05T19:00:00+01:00\n";
        Assert.Equal(
            "Refusing to deploy: another checkout is testing in the dev folder.\n" + claim +
            "Ask whoever holds it to run 'dotnet buildingway dev-plugin release' when they're done.\n" +
            "Refusing to release: the claim belongs to another checkout.\n" + claim,
            error.ToString().ReplaceLineEndings("\n"));
    }

    // The checkout= line is found wherever it is; a claim without one belongs to nobody here
    [Theory]
    [InlineData("branch=main\ncheckout=/repo/a\n", 0)]
    [InlineData("branch=main\ncommit=abc1234\n", 1)]
    public void TheClaimOwnerIsItsCheckoutLine(string info, int exitCode)
    {
        // revert-check: not revert-sensitive (kills a surviving mutant: pins existing behaviour)
        Directory.CreateDirectory(Path.GetDirectoryName(Info)!);
        File.WriteAllText(Info, info);

        Assert.Equal(exitCode, From("/repo/a").Deploy(Build, "MyPlugin", Details));
    }

    // Claims written before the checkout had the platform's separators hold git's C:/... form
    [Fact]
    public void AClaimWithGitsForwardSlashesBelongsToTheSameCheckout()
    {
        // revert-check: not revert-sensitive (fails only on Windows, where git prints forward slashes; CI runs it there)
        Directory.CreateDirectory(Path.GetDirectoryName(Info)!);
        File.WriteAllText(Info, $"checkout={root.Replace('\\', '/')}\n");

        Assert.Equal(0, From(root).Release(force: false));
    }

    [Fact]
    public void TheHolderRedeploysAndReleases()
    {
        // revert-check: not revert-sensitive (kills a surviving mutant: pins existing behaviour)
        From("/repo/a").Deploy(Build, "MyPlugin", Details);
        File.WriteAllText(Path.Combine(Build, "MyPlugin.dll"), "new build");

        Assert.Equal(0, From("/repo/a").Deploy(Build, "MyPlugin", Details.Replace("abc1234", "def5678")));
        Assert.Equal("new build", File.ReadAllText(Path.Combine(DevDir, "MyPlugin.dll")));
        Assert.Contains("def5678", File.ReadAllText(Info));

        output.GetStringBuilder().Clear();
        From("/repo/a").Status();
        Assert.StartsWith("Claimed:\n  checkout=/repo/a\n", output.ToString().ReplaceLineEndings("\n"));

        output.GetStringBuilder().Clear();
        Assert.Equal(0, From("/repo/a").Release(force: false));
        Assert.Equal($"Released {DevDir}\n", output.ToString().ReplaceLineEndings("\n"));
        Assert.False(Directory.Exists(Path.Combine(DevDir, ".claim")));
        Assert.Equal(0, From("/repo/b").Deploy(Build, "MyPlugin", Details));
    }

    [Fact]
    public void ForceReleasesAnotherCheckoutsClaim()
    {
        From("/repo/a").Deploy(Build, "MyPlugin", Details);
        Assert.Equal(0, From("/repo/b").Release(force: true));
        Assert.False(Directory.Exists(Path.Combine(DevDir, ".claim")));
    }

    [Fact]
    public void AClaimWithoutDetailsBlocksEveryone()
    {
        // Left over from a deploy interrupted between claiming and writing the info file
        Directory.CreateDirectory(Path.Combine(DevDir, ".claim"));
        Assert.Equal(1, From("/repo/a").Deploy(Build, "MyPlugin", Details));
        Assert.Contains("claim has no details", error.ToString());

        From("/repo/a").Status();
        Assert.Contains("Claimed:", output.ToString());
    }

    [Fact]
    public void StatusAndReleaseWhenUnclaimed()
    {
        From("/repo/a").Status();
        Assert.Equal(0, From("/repo/a").Release(force: false));
        Assert.Equal($"Unclaimed: {DevDir}\nAlready unclaimed.\n", output.ToString().ReplaceLineEndings("\n"));
    }

    private int Run(PluginRepo repo, params string[] args)
    {
        dotnet.Output = DevPlugin.BuildCommand(repo.Plugin).Output;
        return DevPlugin.Run(args, () => repo.Git, dotnet, _ => DevDir, output, error);
    }

    private readonly FakeDotnet dotnet = new();

    /// <summary>Records each dotnet command; a build fills the output folder from <see cref="From"/>, or fails.</summary>
    private sealed class FakeDotnet : ICommands
    {
        public List<string[]> Ran { get; } = [];

        public string From { get; set; } = "";

        public string Output { get; set; } = "";

        public bool Fails { get; set; }

        public void Run(string file, params string[] args)
        {
            Ran.Add([file, .. args]);
            if (Fails)
            {
                throw new InvalidOperationException("dotnet build failed");
            }
            Directory.CreateDirectory(Path.Combine(Output, "images"));
            foreach (var source in Directory.EnumerateFiles(From, "*", SearchOption.AllDirectories))
            {
                File.Copy(source, Path.Combine(Output, Path.GetRelativePath(From, source)));
            }
        }

        /// <summary>What gh prints for CI's jobs: name, status and conclusion, tab-separated.</summary>
        public string Jobs { get; set; } = "test / test\tcompleted\tsuccess";

        /// <summary>The same for single commits; the others have <see cref="Jobs"/>.</summary>
        public Dictionary<string, string> JobsOf { get; } = [];

        /// <summary>gh's exit code, or null when it isn't installed.</summary>
        public int? GhExitCode { get; set; } = 0;

        /// <summary>The API path of each gh call.</summary>
        public List<string> Asked { get; } = [];

        public (int Code, string Output) TryOutput(string file, params string[] args)
        {
            Assert.Equal(("gh", "api", "-q"), (file, args[0], args[2]));
            Assert.Contains(".check_runs[]", args[3]);
            Asked.Add(args[1]);
            return (GhExitCode ?? throw new ToolException("Couldn't start gh"), JobsOf.GetValueOrDefault(args[1].Split('/')[4], Jobs));
        }
    }

    [Theory]
    [InlineData]
    [InlineData("deploy", "e9dfe430", "extra")]
    [InlineData("deploy", "--tested")]
    [InlineData("deploy", "--tested", " ")]
    [InlineData("deploy", "--tested", "--without-ci")]
    [InlineData("deploy", "--force")]
    [InlineData("status", "now")]
    [InlineData("release", "-f")]
    [InlineData("release", "--force", "now")]
    [InlineData("deploy-now")]
    public void BadArgumentsPrintUsageWithTheDevFolder(params string[] args)
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");

        Assert.Equal(2, Run(repo, args));

        Assert.Empty(dotnet.Ran);
        Assert.False(Directory.Exists(DevDir));
        Assert.Equal("", output.ToString());
        Assert.Equal(
            $"""
            Usage: dotnet buildingway dev-plugin deploy [task-ref] [--tested <what>] [--without-ci]
                                                                     build, claim the dev folder and copy the plugin in
                     --tested <what>   the tests run here, for code CI hasn't checked
                     --without-ci      the user wants it although CI is running or failed
                   dotnet buildingway dev-plugin status              show who holds the dev folder
                   dotnet buildingway dev-plugin release [--force]   free the dev folder (--force: even if another checkout holds it)

            Dev folder: {DevDir} (set MYPLUGIN_DEV_DIR to change)

            """,
            error.ToString().ReplaceLineEndings("\n"));
    }

    [Theory]
    [InlineData("e9dfe430")]
    [InlineData(null)]
    public void DeployBuildsAndClaimsForThisCheckout(string? task)
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");
        // As a plugin repo does, so the build output doesn't count as an uncommitted change
        File.WriteAllText(Path.Combine(repo.Top, ".gitignore"), "bin/\n");
        repo.Commit("Ignore build output");
        repo.Push("main");
        var commit = repo.Git.Output("rev-parse", "--short", "HEAD");

        Assert.Equal(0, task is null ? Run(repo, "deploy") : Run(repo, "deploy", task));

        Assert.Equal([["dotnet", .. DevPlugin.BuildCommand(repo.Plugin).Args]], dotnet.Ran);
        Assert.Equal("plugin", File.ReadAllText(Path.Combine(DevDir, "MyPlugin.dll")));
        Assert.Equal("icon", File.ReadAllText(Path.Combine(DevDir, "images", "icon.png")));
        var info = File.ReadAllLines(Info);
        Assert.Equal([$"checkout={repo.Top}", "branch=main", $"commit={commit}", $"task={task}"], info[..4]);
        Assert.Matches(@"^deployed=\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d[+-]\d\d:\d\d$", info[4]);
        Assert.Equal(5, info.Length);
    }

    [Fact]
    public void AFailedBuildClaimsNothing()
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.Fails = true;

        Assert.Throws<InvalidOperationException>(() => Run(repo, "deploy"));

        Assert.Single(dotnet.Ran);
        Assert.False(Directory.Exists(DevDir));
    }

    [Fact]
    public void StatusAndReleaseGoToThisCheckoutsClaim()
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        Run(repo, "deploy");
        output.GetStringBuilder().Clear();

        Assert.Equal(0, Run(repo, "status"));
        Assert.StartsWith($"Claimed:\n  checkout={repo.Top}\n", output.ToString().ReplaceLineEndings("\n"));

        Assert.Equal(0, Run(repo, "release"));
        Assert.False(Directory.Exists(Path.Combine(DevDir, ".claim")));
        Assert.Equal("", error.ToString());
    }

    [Fact]
    public void ReleaseNeedsForceForAnotherCheckoutsClaim()
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");
        From("/repo/other").Deploy(Build, "MyPlugin", Details);

        Assert.Equal(1, Run(repo, "release"));
        Assert.True(File.Exists(Info));
        Assert.Equal(0, Run(repo, "release", "--force"));
        Assert.False(Directory.Exists(Path.Combine(DevDir, ".claim")));
    }

    [Fact]
    public void ClaimDetailsNameTheBranchCommitTaskAndTime()
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");
        var commit = repo.Git.Output("rev-parse", "--short", "HEAD");
        var now = new DateTimeOffset(2026, 11, 5, 19, 0, 7, TimeSpan.FromHours(1));

        Assert.Equal(
            $"branch=main\ncommit={commit}\ntask=e9dfe430\ndeployed=2026-11-05T19:00:07+01:00\n",
            DevPlugin.ClaimDetails(repo.Git, new("e9dfe430"), now));

        repo.Git.Output("switch", "-q", "-c", "feature");
        File.WriteAllText(Path.Combine(repo.Top, "MyPlugin", "Plugin.cs"), "// edit");
        Assert.Equal(
            $"branch=feature\ncommit={commit} (uncommitted changes)\ntask=\ndeployed=2026-11-05T19:00:07+01:00\n",
            DevPlugin.ClaimDetails(repo.Git, new(), now));
    }

    [Fact]
    public void WhatWasTestedIsOneClaimLine()
    {
        using var repo = new PluginRepo("MyPlugin");

        var details = DevPlugin.ClaimDetails(repo.Git, new(Tested: "Core tests\ncheckout=/repo/b"), DateTimeOffset.Now);

        Assert.EndsWith("\ntested=Core tests checkout=/repo/b\n", details);
    }

    [Fact]
    public void BuildIsAnX64DebugBuildOfThePluginProject()
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        using var repo = new PluginRepo("MyPlugin");

        var (args, output) = DevPlugin.BuildCommand(repo.Plugin);

        Assert.Equal(
            ["build", Path.Combine(repo.Top, "MyPlugin", "MyPlugin.csproj"), "-c", "Debug", "-p:Platform=x64", "--nologo", "-v", "q"],
            args);
        Assert.Equal(Path.Combine(repo.Top, "MyPlugin", "bin", "x64", "Debug"), output);
    }

    // git rev-parse prints Windows paths with forward slashes
    [Fact]
    public void BuildGetsThePlatformSeparatorsFromAForwardSlashCheckout()
    {
        // revert-check: not revert-sensitive (fails only on Windows, where the separators differ; CI runs it there)
        using var repo = new PluginRepo("MyPlugin");
        var git = new Git(repo.Top.Replace('\\', '/'));

        var (args, output) = DevPlugin.BuildCommand(PluginProject.Find(git.Top));

        Assert.Equal(Path.Combine(repo.Top, "MyPlugin", "MyPlugin.csproj"), args[1]);
        Assert.Equal(Path.Combine(repo.Top, "MyPlugin", "bin", "x64", "Debug"), output);
    }

    [Theory]
    [InlineData("/set/dir", false, "/set/dir")]
    [InlineData("/set/dir", true, "/set/dir")]
    [InlineData("", false, "home/.xlcore/devPlugins/MyPlugin")]
    [InlineData(null, false, "home/.xlcore/devPlugins/MyPlugin")]
    [InlineData(null, true, "appdata/XIVLauncher/devPlugins/MyPlugin")]
    public void TheDevFolderIsTheVariableOrTheLaunchersFolder(string? set, bool windows, string expected)
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        Assert.Equal(
            expected.Replace('/', Path.DirectorySeparatorChar),
            DevPlugin.DefaultDevDir("MyPlugin", set, windows, "appdata", "home").Replace('/', Path.DirectorySeparatorChar));
    }

    [Fact]
    public void TheDevFolderComesFromThePluginsVariable()
    {
        // revert-check: not revert-sensitive (pins existing behaviour; the product change only adds the seams it calls)
        // A plugin name no other test uses, since the variable is process-wide
        using var repo = new PluginRepo("DevDirProbe");
        var launcher = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".xlcore");
        Assert.Equal(Path.Combine(launcher, "devPlugins", "DevDirProbe"), DevPlugin.DefaultDevDir(repo.Plugin));

        Environment.SetEnvironmentVariable("DEVDIRPROBE_DEV_DIR", DevDir);
        try
        {
            Assert.Equal(DevDir, DevPlugin.DefaultDevDir(repo.Plugin));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEVDIRPROBE_DEV_DIR", null);
        }
    }

    private void AssertRefused(PluginRepo repo, string message, params string[] args)
    {
        Assert.Equal(1, Run(repo, ["deploy", .. args]));
        Assert.Contains(message, error.ToString().ReplaceLineEndings("\n"));
        Assert.Empty(dotnet.Ran);
        Assert.False(Directory.Exists(DevDir));
        error.GetStringBuilder().Clear();
    }

    private void AssertDeploys(PluginRepo repo, params string[] args)
    {
        Assert.Equal(0, Run(repo, ["deploy", .. args]));
        Assert.Single(dotnet.Ran);
        Assert.Equal("plugin", File.ReadAllText(Path.Combine(DevDir, "MyPlugin.dll")));
    }

    private static void Write(PluginRepo repo, string path, string text = "x")
    {
        var full = Path.Combine(repo.Top, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Theory]
    [InlineData("untracked")]
    [InlineData("staged")]
    [InlineData("committed")]
    public void UnpushedCodeNeedsToSayWhatWasTested(string how)
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        repo.Git.Output("switch", "-q", "-c", "feature");
        Write(repo, "MyPlugin/New.cs");
        if (how == "staged")
        {
            repo.Git.Output("add", ".");
        }
        else if (how == "committed")
        {
            repo.Commit("New");
        }

        AssertRefused(repo, "which isn't pushed:\n  MyPlugin/New.cs\nRun the tests");
        AssertRefused(repo, "MyPlugin/New.cs", "--without-ci");
        Assert.Empty(dotnet.Asked);
        AssertDeploys(repo, "e9dfe430", "--tested", "MyPlugin.Core.Tests");
        Assert.Contains("task=e9dfe430\n", File.ReadAllText(Info));
        Assert.EndsWith("\ntested=MyPlugin.Core.Tests\n", File.ReadAllText(Info));
    }

    [Fact]
    public void ALongListOfUnpushedFilesIsCut()
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        for (var i = 1; i <= 5; i++)
        {
            Write(repo, $"MyPlugin/{i}.cs");
        }
        AssertRefused(repo, "  MyPlugin/5.cs\nRun");
        Write(repo, "MyPlugin/6.cs");
        AssertRefused(repo, "  MyPlugin/5.cs\n  and 1 more\nRun");
    }

    [Fact]
    public void FilesNoBuildReadsDontCount()
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        Write(repo, "docs/design.md");
        Write(repo, "MyPlugin/README.MD");
        Write(repo, ".github/workflows/test.yml");
        Write(repo, ".claude/checks");
        repo.Commit("Docs");
        // Untracked and in no project's folder
        Write(repo, "notes.txt");
        Write(repo, "scratch/try.cs");

        AssertDeploys(repo);
    }

    [Fact]
    public void ARepoWithNothingOnOriginNeedsToSayWhatWasTested()
    {
        using var repo = new PluginRepo("MyPlugin");

        AssertRefused(repo, "nothing here is pushed to origin");
        AssertDeploys(repo, "--tested", "all of it");
    }

    // CI is asked about the pushed commit, not about unpushed documentation on top of it or
    // about newer commits on origin
    [Theory]
    [InlineData("main", "main")]
    [InlineData("feature", "feature")]
    [InlineData("feature", "main")] // a branch that isn't on origin, with nothing of its own but documentation
    [InlineData("", "main")]        // a detached HEAD
    public void CiIsAskedAboutTheNewestPushedCommit(string branch, string pushedAs)
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        repo.Git.Output(branch.Length > 0 ? ["switch", "-q", "-C", branch] : ["switch", "-q", "--detach"]);
        Write(repo, "MyPlugin/Pushed.cs");
        repo.Commit("Pushed");
        repo.Push(pushedAs);
        var pushed = repo.Git.Output("rev-parse", "HEAD");
        Write(repo, "docs/more.md");
        repo.Commit("More");

        AssertDeploys(repo);

        Assert.Equal([$"repos/{{owner}}/{{repo}}/commits/{pushed}/check-runs?per_page=100"], dotnet.Asked);
    }

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")]
    [InlineData("global.json")]
    [InlineData("nuget.config")]
    [InlineData("libs/Core/src/New.cs")]
    public void UntrackedFilesTheBuildReadsCount(string path)
    {
        using var repo = new PluginRepo("MyPlugin");
        Write(repo, "libs/Core/Core.csproj", "<Project />");
        repo.Commit("Core");
        repo.Push("main");
        Write(repo, path);

        AssertRefused(repo, $"\n  {path}\n");
    }

    [Fact]
    public void AMergedBranchMovedOnToMainIsMainsCode()
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("feature");
        repo.Git.Output("switch", "-q", "-c", "feature");
        Write(repo, "MyPlugin/OnMain.cs");
        repo.Commit("On main");
        repo.Push("main");

        AssertDeploys(repo);

        Assert.Contains(repo.Git.Output("rev-parse", "HEAD"), Assert.Single(dotnet.Asked));
    }

    [Fact]
    public void ACheckoutBehindOriginHasNothingUnpushed()
    {
        using var repo = new PluginRepo("MyPlugin");
        var here = repo.Git.Output("rev-parse", "HEAD");
        Write(repo, "MyPlugin/Newer.cs");
        repo.Commit("Newer");
        repo.Push("main");
        repo.Git.Output("reset", "-q", "--hard", here);

        AssertDeploys(repo);

        Assert.Contains(here, Assert.Single(dotnet.Asked));
    }

    [Theory]
    [InlineData("in_progress", "", "CI is still running for {0}: test / test.")]
    [InlineData("queued", "", "CI is still running for {0}: test / test.")]
    [InlineData("completed", "failure", "CI didn't pass for {0}: test / test (failure).")]
    [InlineData("completed", "cancelled", "CI didn't pass for {0}: test / test (cancelled).")]
    public void CiThatHasntPassedNeedsTheUsersWord(string status, string conclusion, string message)
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.Jobs = $"pr-build / build\tcompleted\tsuccess\ntest / test\t{status}\t{conclusion}";
        message = string.Format(null, message, repo.Git.Output("rev-parse", "HEAD")[..7]);

        AssertRefused(repo, message);
        // Local tests aren't the user's word
        AssertRefused(repo, message, "--tested", "MyPlugin.Core.Tests");
        AssertDeploys(repo, "--without-ci");
    }

    [Fact]
    public void AFailedJobIsNamedWhileAnotherStillRuns()
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.Jobs = "test\tin_progress\t\nbuild\tcompleted\tfailure";

        AssertRefused(repo, "build (failure).\nTell the user.");
    }

    [Theory]
    [InlineData("test\tcompleted\tfailure\nbuild\tcompleted\tcancelled", ": test (failure), build (cancelled).\nTell the user.")]
    [InlineData("test\tin_progress\t\nbuild\tqueued\t", ": test, build.\nAsk the user whether to deploy now or wait.")]
    public void SeveralJobsAreListed(string jobs, string message)
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.Jobs = jobs;

        AssertRefused(repo, message);
    }

    // The advisory revert-check fails the Tests workflow's run when every test passed
    [Fact]
    public void OnlyTheBuildAndTestJobsCount()
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.Jobs = "test / revert-check\tcompleted\tfailure\nmutation / mutation\tin_progress\t\ntest / test\tcompleted\tsuccess\npr-build / build\tcompleted\tskipped";

        AssertDeploys(repo);
        Assert.Equal("", error.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("lint / zizmor\tcompleted\tsuccess")]
    [InlineData("test / test\tcompleted\tskipped")]
    public void ACommitCiNeverTestedNeedsToSayWhatWasTested(string jobs)
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.Jobs = jobs;

        AssertRefused(repo, "CI has no build or test job");
        AssertRefused(repo, "CI has no build or test job", "--without-ci");
        AssertDeploys(repo, "--tested", "MyPlugin.Core.Tests");
    }

    /// <summary>Merges a pull request that changed code into main, as GitHub does, and returns its head and the merge.</summary>
    private static (string Head, string Merge) MergePullRequest(PluginRepo repo, string? alsoOnMain = null)
    {
        repo.Git.Output("switch", "-q", "-c", "feature");
        Write(repo, "MyPlugin/New.cs");
        repo.Commit("New");
        var head = repo.Git.Output("rev-parse", "HEAD");
        repo.Git.Output("switch", "-q", "main");
        if (alsoOnMain is not null)
        {
            Write(repo, alsoOnMain);
            repo.Commit("Main moved on");
        }
        repo.Git.Output("-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "merge", "-q", "--no-ff", "-m", "Merge", "feature");
        repo.Push("main");
        return (head, repo.Git.Output("rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("docs/more.md")]
    public void AMergeCiDidntRunOnGoesByThePullRequestsJobs(string? alsoOnMain)
    {
        using var repo = new PluginRepo("MyPlugin");
        var (head, merge) = MergePullRequest(repo, alsoOnMain);
        dotnet.JobsOf[merge] = "";

        dotnet.JobsOf[head] = "test / test\tcompleted\tfailure";
        AssertRefused(repo, $"CI didn't pass for {head[..7]}: test / test (failure).");
        dotnet.JobsOf[head] = "";
        AssertRefused(repo, $"CI has no build or test job for {head[..7]}");
        dotnet.JobsOf[head] = "test / test\tcompleted\tsuccess";
        AssertDeploys(repo);
    }

    [Fact]
    public void AMergesOwnJobsComeFirst()
    {
        // revert-check: not revert-sensitive (pins that the pull request's jobs don't hide the merge's own)
        using var repo = new PluginRepo("MyPlugin");
        var (_, merge) = MergePullRequest(repo);
        dotnet.JobsOf[merge] = "test / test\tcompleted\tfailure";

        AssertRefused(repo, $"CI didn't pass for {merge[..7]}: test / test (failure).");
    }

    [Fact]
    public void AMergeWithOtherCodeThanThePullRequestNeedsToSayWhatWasTested()
    {
        // revert-check: not revert-sensitive (pins that the pull request's jobs don't count for code they didn't see)
        using var repo = new PluginRepo("MyPlugin");
        var (_, merge) = MergePullRequest(repo, "MyPlugin/OnMain.cs");
        dotnet.JobsOf[merge] = "";

        AssertRefused(repo, $"CI has no build or test job for {merge[..7]}");
        AssertDeploys(repo, "--tested", "MyPlugin.Core.Tests");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void AFailingGhWarnsAndDeploys(int? exitCode)
    {
        using var repo = new PluginRepo("MyPlugin");
        repo.Push("main");
        dotnet.GhExitCode = exitCode;

        AssertDeploys(repo);
        Assert.StartsWith("Warning: couldn't read CI's result", error.ToString());
    }

    [Fact]
    public void AnotherCheckoutsClaimIsReportedBeforeAnyCheckOrBuild()
    {
        using var repo = new PluginRepo("MyPlugin");
        From("/repo/other").Deploy(Build, "MyPlugin", Details);

        Assert.Equal(1, Run(repo, "deploy"));

        Assert.StartsWith("Refusing to deploy: another checkout", error.ToString());
        Assert.DoesNotContain("Not deployed", error.ToString());
        Assert.Empty(dotnet.Ran);
        Assert.Empty(dotnet.Asked);
    }
}
