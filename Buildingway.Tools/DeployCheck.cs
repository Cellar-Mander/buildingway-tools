namespace Buildingway.Tools;

/// <summary>
/// What dev-plugin deploy checks before it builds: code reaches the game only once CI's build and
/// tests passed on it, or the caller says what was tested here (--tested) or that the user won't
/// wait for CI (--without-ci).
/// </summary>
internal sealed class DeployCheck(Git git, ICommands commands, TextWriter error)
{
    private const int FilesShown = 5;

    // Each check run's name, status and conclusion, tab-separated
    private const string JobsQuery = ".check_runs[] | [.name, .status, .conclusion // \"\"] | @tsv";

    /// <summary>False, with the reason and the way on printed, when the deploy shouldn't go ahead.</summary>
    /// <param name="tested">What was tested here, or null.</param>
    /// <param name="withoutCi">Deploy whether CI is still running or failed.</param>
    public bool Passes(string? tested, bool withoutCi)
    {
        var pushed = PushedCommit();
        if (pushed is null)
        {
            return tested is not null || Refuse("nothing here is pushed to origin, so CI hasn't checked this code.", TestFirst);
        }
        var unpushed = UnpushedCode(pushed);
        if (unpushed.Count > 0)
        {
            var more = unpushed.Count > FilesShown ? $"\n  and {unpushed.Count - FilesShown} more" : "";
            return tested is not null || Refuse(
                $"CI hasn't checked this code, which isn't pushed:\n  {string.Join("\n  ", unpushed.Take(FilesShown))}{more}", TestFirst);
        }
        return CiPassed(pushed, tested, withoutCi);
    }

    private const string TestFirst = """
        Run the tests that reach it, then deploy again with --tested "<what you ran>",
        or --tested "<why no test reaches it>".
        """;

    /// <summary>The newest commit of this checkout that is on origin, or null.</summary>
    private string? PushedCommit()
    {
        // By name, not @{upstream}: a new branch's upstream may be origin/main
        var branch = "refs/remotes/origin/" + git.Output("branch", "--show-current");
        var (code, commit) = git.TryOutput("merge-base", git.HasRef(branch) ? branch : "refs/remotes/origin/main", "HEAD");
        return code == 0 ? commit : null;
    }

    /// <summary>Files that differ from the pushed commit, committed or not, and that a build or test may read.</summary>
    private List<string> UnpushedCode(string pushed)
    {
        var tracked = Files("diff", "--name-only", "-z", pushed);
        // Untracked files elsewhere, such as notes at the root, aren't part of a build
        var untracked = Files("ls-files", "--others", "--exclude-standard", "-z").Where(InProjectFolder);
        return [.. tracked.Concat(untracked).Where(IsCode)];
    }

    private string[] Files(params string[] args) => git.Output(args).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool IsCode(string path) =>
        !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith(".github/", StringComparison.Ordinal) &&
        !path.StartsWith(".claude/", StringComparison.Ordinal);

    private bool InProjectFolder(string path) =>
        path.IndexOf('/') is > 0 and var slash &&
        Directory.EnumerateFiles(Path.Combine(git.Top, path[..slash]), "*.csproj").Any();

    private bool CiPassed(string commit, string? tested, bool withoutCi)
    {
        if (withoutCi)
        {
            return true;
        }
        var at = commit[..7];
        if (Jobs(commit) is not { } jobs)
        {
            error.WriteLine($"Warning: couldn't read CI's result for {at} from GitHub (gh api failed); deploying without it.");
            return true;
        }
        if (jobs.Count == 0)
        {
            return tested is not null || Refuse(
                $"CI has no build or test job for {at} (no PR, a PR with conflicts, or pushed moments ago).", TestFirst);
        }
        var failed = jobs.Where(j => j is { Status: "completed", Conclusion: not ("success" or "skipped" or "neutral") }).ToList();
        if (failed.Count > 0)
        {
            return Refuse(
                $"CI didn't pass for {at}: {string.Join(", ", failed.Select(j => $"{j.Name} ({j.Conclusion})"))}.",
                "Tell the user. Only if they still want this build in the game, deploy again with --without-ci.");
        }
        var running = jobs.Where(j => j.Status != "completed").ToList();
        return running.Count == 0 || Refuse(
            $"CI is still running for {at}: {string.Join(", ", running.Select(j => j.Name))}.",
            "Ask the user whether to deploy now or wait. Now: deploy again with --without-ci. Wait: deploy again once CI is done.");
    }

    /// <summary>CI's build and test jobs for a commit, or null when GitHub can't be asked.</summary>
    private List<(string Name, string Status, string Conclusion)>? Jobs(string commit)
    {
        int code;
        string output;
        try
        {
            // gh fills in {owner}/{repo} from the checkout
            (code, output) = commands.TryOutput("gh", "api", $"repos/{{owner}}/{{repo}}/commits/{commit}/check-runs?per_page=100", "-q", JobsQuery);
        }
        catch (ToolException)
        {
            return null; // gh isn't installed
        }
        if (code != 0)
        {
            return null;
        }
        // By job, not workflow run: the Tests workflow also holds the advisory revert-check. A
        // reusable workflow's job is named "<caller's job> / build" or "<caller's job> / test".
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t'))
            .Where(f => f[0].Split(" / ")[^1] is "build" or "test")
            .Select(f => (f[0], f[1], f[2]))];
    }

    private bool Refuse(string why, string next)
    {
        error.WriteLine($"Not deployed: {why}");
        error.WriteLine(next);
        return false;
    }
}
