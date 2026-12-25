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
        string? pushed = null;
        List<string> unpushed = [];
        // By name, not @{upstream}: a new branch's upstream may be origin/main. main first, since a
        // merged branch that moved on to main has main's code but an old origin/<branch>.
        foreach (var branch in new[] { "main", git.Output("branch", "--show-current") })
        {
            if (PushedCommit(branch) is not { } commit)
            {
                continue;
            }
            pushed = commit;
            unpushed = UnpushedCode(commit);
            if (unpushed.Count == 0)
            {
                break;
            }
        }
        if (pushed is null)
        {
            return tested is not null || Refuse("nothing here is pushed to origin, so CI hasn't checked this code.", TestFirst);
        }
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

    /// <summary>The newest commit of this checkout that origin's branch has, or null when there is no such branch.</summary>
    private string? PushedCommit(string branch)
    {
        var (code, commit) = git.TryOutput("merge-base", $"refs/remotes/origin/{branch}", "HEAD");
        return code == 0 ? commit : null;
    }

    /// <summary>Files that differ from the pushed commit, committed or not, and that a build or test may read.</summary>
    private List<string> UnpushedCode(string pushed)
    {
        var tracked = Files("diff", "--name-only", "-z", pushed);
        // Untracked files elsewhere, such as notes at the root, aren't part of a build
        var untracked = Files("ls-files", "--others", "--exclude-standard", "-z").Where(InBuild);
        return [.. tracked.Concat(untracked).Where(IsCode)];
    }

    private string[] Files(params string[] args) => git.Output(args).Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool IsCode(string path) =>
        !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith(".github/", StringComparison.Ordinal) &&
        !path.StartsWith(".claude/", StringComparison.Ordinal);

    /// <summary>In a folder at or below a project's, or a build file at the root, such as Directory.Build.props.</summary>
    private bool InBuild(string path)
    {
        for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (Directory.EnumerateFiles(Path.Combine(git.Top, dir), "*.csproj").Any())
            {
                return true;
            }
        }
        return !path.Contains('/') && Path.GetExtension(path) is ".props" or ".targets" or ".json" or ".config";
    }

    private bool CiPassed(string commit, string? tested, bool withoutCi)
    {
        var found = Jobs(commit);
        // CI runs on pull requests, and on main only weekly, so a merge has no jobs until then. The PR's stand in for
        // them, when the merge added no other code.
        if (found is { Count: 0 } && MergedHead(commit) is { } head)
        {
            commit = head;
            found = Jobs(head);
        }
        var at = commit[..7];
        if (found is not { } jobs)
        {
            error.WriteLine($"Warning: couldn't read CI's result for {at} from GitHub (gh api failed); deploying without it.");
            return true;
        }
        if (jobs.Count == 0)
        {
            return tested is not null || Refuse(
                $"CI has no build or test job for {at} (no PR, a PR with conflicts, or pushed moments ago).", TestFirst);
        }
        if (withoutCi)
        {
            return true;
        }
        var failed = jobs.Where(j => j is { Status: "completed", Conclusion: not "success" }).ToList();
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

    /// <summary>The head that a merge commit merged, or null when it isn't a merge or its code differs from the head's.</summary>
    private string? MergedHead(string commit)
    {
        var (code, head) = git.TryOutput("rev-parse", "--verify", "-q", $"{commit}^2");
        return code == 0 && !Files("diff", "--name-only", "-z", head, commit).Any(IsCode) ? head : null;
    }

    /// <summary>CI's build and test jobs for a commit, without skipped ones, or null when GitHub can't be asked.</summary>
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
            .Where(f => f[0].Split(" / ")[^1] is "build" or "test" && f[2] != "skipped")
            .Select(f => (f[0], f[1], f[2]))];
    }

    private bool Refuse(string why, string next)
    {
        error.WriteLine($"Not deployed: {why}");
        error.WriteLine(next);
        return false;
    }
}
