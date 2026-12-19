namespace ScriptGPT;

/// <summary>
/// GitHub access through the already-authenticated gh CLI. Read-only tools are
/// safe; creating issues and pull requests require approval.
/// </summary>
public static class GitHubTools
{
    public static IEnumerable<Tool> Build() => new[]
    {
        new Tool(
            "github_status",
            "Show the GitHub account signed in on this computer (uses the gh CLI).",
            new Dictionary<string, string>(),
            _ => Status()),
        new Tool(
            "github_repo",
            "Show a GitHub repository's details.",
            new Dictionary<string, string> { ["repo"] = "str (owner/name)" },
            args => Gh(
                "repo", "view", args.RequireString("repo"),
                "--json", "name,description,url,visibility,defaultBranchRef,stargazerCount")),
        new Tool(
            "github_issues",
            "List GitHub issues for a repository.",
            new Dictionary<string, string>
            {
                ["repo"] = "str",
                ["limit"] = "int = 10",
                ["state"] = "str = 'open'",
            },
            args => Gh(
                "issue", "list", "-R", args.RequireString("repo"),
                "--limit", Math.Clamp(args.GetInt("limit", 10), 1, 50).ToString(),
                "--state", args.GetString("state") ?? "open",
                "--json", "number,title,state,url,author")),
        new Tool(
            "github_prs",
            "List pull requests for a repository.",
            new Dictionary<string, string>
            {
                ["repo"] = "str",
                ["limit"] = "int = 10",
                ["state"] = "str = 'open'",
            },
            args => Gh(
                "pr", "list", "-R", args.RequireString("repo"),
                "--limit", Math.Clamp(args.GetInt("limit", 10), 1, 50).ToString(),
                "--state", args.GetString("state") ?? "open",
                "--json", "number,title,state,url,author")),
        new Tool(
            "github_search_repos",
            "Search GitHub repositories.",
            new Dictionary<string, string> { ["query"] = "str", ["limit"] = "int = 5" },
            args => Gh(
                "search", "repos", args.RequireString("query"),
                "--limit", Math.Clamp(args.GetInt("limit", 5), 1, 20).ToString(),
                "--json", "fullName,description,stargazersCount,url")),
        new Tool(
            "github_create_issue",
            "Create a GitHub issue in a repository.",
            new Dictionary<string, string>
            {
                ["repo"] = "str",
                ["title"] = "str",
                ["body"] = "str = ''",
            },
            args => Gh(
                "issue", "create", "-R", args.RequireString("repo"),
                "--title", args.RequireString("title"),
                "--body", args.GetString("body") ?? ""),
            Dangerous: true),
        new Tool(
            "github_create_pr",
            "Create a pull request from a branch.",
            new Dictionary<string, string>
            {
                ["repo"] = "str",
                ["title"] = "str",
                ["body"] = "str = ''",
                ["base"] = "str = 'main'",
                ["head"] = "str",
            },
            args => Gh(
                "pr", "create", "-R", args.RequireString("repo"),
                "--title", args.RequireString("title"),
                "--body", args.GetString("body") ?? "",
                "--base", args.GetString("base") ?? "main",
                "--head", args.RequireString("head")),
            Dangerous: true),
    };

    private static string Status()
    {
        var gh = FindGh();
        var status = Exec.Capture(gh, new[] { "auth", "status" }, timeoutMs: 20_000);
        var text = (status.Stdout + status.Stderr).Trim();
        if (status.Code != 0)
            return "GitHub is not signed in. Run `gh auth login`." +
                   (text.Length > 0 ? Environment.NewLine + text : "");
        var login = Exec.Capture(gh, new[] { "api", "user", "--jq", ".login" }, timeoutMs: 20_000);
        return text + Environment.NewLine +
               "login: " + (login.Stdout.Trim() is { Length: > 0 } name ? name : "(unknown)");
    }

    private static string Gh(params string[] arguments)
    {
        var gh = FindGh();
        var result = Exec.Capture(gh, arguments, timeoutMs: 60_000);
        if (result.Code != 0)
            throw new ToolException(
                $"gh {string.Join(' ', arguments)} failed: " +
                Trim((result.Stderr + result.Stdout).Trim(), 1200));
        return (result.Stdout + result.Stderr).Trim();
    }

    private static string FindGh() =>
        Exec.FindOnPath("gh")
        ?? throw new ToolException("The GitHub CLI (gh) is not installed.");

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
