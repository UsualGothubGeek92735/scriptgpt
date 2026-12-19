using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScriptGPT;

public enum PermissionDecision
{
    Allow,
    Confirm,
    Deny,
}

public sealed record PermissionResult(PermissionDecision Decision, string Reason = "")
{
    public static PermissionResult Allow(string reason = "") => new(PermissionDecision.Allow, reason);
    public static PermissionResult Confirm(string reason) => new(PermissionDecision.Confirm, reason);
    public static PermissionResult Deny(string reason) => new(PermissionDecision.Deny, reason);
}

public sealed class Permissions
{
    public string Profile { get; set; } = "standard";
    public bool ReadOnly { get; set; }
    public bool AllowDangerousTools { get; set; } = true;
    public bool AutoApproveDangerous { get; set; }
    public bool Network { get; set; } = true;
    public bool Ssh { get; set; } = true;
    public bool Browser { get; set; } = true;
    public bool Hardware { get; set; } = true;
    public bool AllowAdmin { get; set; } = true;
    public bool OfflineMode { get; set; }
    public List<string> AllowedTools { get; set; } = new();
    public List<string> DeniedTools { get; set; } = new();
    public List<string> ConfirmTools { get; set; } = new();
    public List<string> AllowedPaths { get; set; } = new();
    public List<string> DeniedPaths { get; set; } = DefaultDeniedPaths();
    public List<string> AllowedSshHosts { get; set; } = new();
    public List<string> DeniedCommandPatterns { get; set; } = DefaultDeniedCommands();

    public static List<string> DefaultDeniedPaths() => new()
    {
        "~/.ssh",
        "~/.aws",
        "~/.gnupg",
        "~/.config/gh",
        "~/.git-credentials",
        "~/.kube",
        "~/.docker",
    };

    public static List<string> DefaultDeniedCommands() => new()
    {
        @"rm\s+-[a-zA-Z]*r[a-zA-Z]*f?\s+/(\s|$)",
        @"\bmkfs(\.\w+)?\b",
        @"\bdd\b[^\n]*\bof=/dev/",
        @":\(\)\s*\{\s*:\|:&\s*\};:",
        @"\bchmod\s+-R\s+000\s+/",
    };

    public string Summary()
    {
        static string OnOff(bool value) => value ? "on" : "off";
        static string List(IEnumerable<string> values) =>
            values.Any() ? string.Join(", ", values) : "(none)";

        var text = new StringBuilder();
        text.AppendLine($"profile:              {Profile}");
        text.AppendLine($"read-only:            {OnOff(ReadOnly)}");
        text.AppendLine($"dangerous tools:      {(AllowDangerousTools ? "allowed" : "blocked")}");
        text.AppendLine($"auto-approve danger:  {OnOff(AutoApproveDangerous)}");
        text.AppendLine($"network:              {OnOff(Network)}");
        text.AppendLine($"ssh:                  {OnOff(Ssh)}");
        text.AppendLine($"browser:              {OnOff(Browser)}");
        text.AppendLine($"hardware:             {OnOff(Hardware)}");
        text.AppendLine($"admin/elevated:       {(AllowAdmin ? "allowed" : "blocked (No Admin)")}");
        text.AppendLine($"offline mode:         {OnOff(OfflineMode)}");
        text.AppendLine($"allowed tools:        {List(AllowedTools)}");
        text.AppendLine($"denied tools:         {List(DeniedTools)}");
        text.AppendLine($"confirm tools:        {List(ConfirmTools)}");
        text.AppendLine($"allowed paths:        {List(AllowedPaths)}");
        text.AppendLine($"denied paths:         {List(DeniedPaths)}");
        text.AppendLine($"allowed ssh hosts:    {List(AllowedSshHosts)}");
        text.AppendLine($"blocked command rules: {DeniedCommandPatterns.Count}");
        return text.ToString().TrimEnd();
    }
}

public static class PermissionsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string Path => System.IO.Path.Combine(ConfigStore.ConfigDir, "permissions.json");

    public static Permissions Load()
    {
        try
        {
            if (File.Exists(Path))
            {
                var json = File.ReadAllText(Path);
                return JsonSerializer.Deserialize<Permissions>(json, JsonOptions)
                    ?? Preset("standard");
            }
        }
        catch (Exception)
        {
            // Broken policy files fall back to the standard profile.
        }
        return Preset("standard");
    }

    public static void Save(Permissions permissions)
    {
        Directory.CreateDirectory(ConfigStore.ConfigDir);
        File.WriteAllText(Path, JsonSerializer.Serialize(permissions, JsonOptions));
    }

    public static Permissions Preset(string name)
    {
        var permissions = new Permissions { Profile = name };
        switch (name.Trim().ToLowerInvariant())
        {
            case "readonly":
                permissions.ReadOnly = true;
                break;
            case "safe":
                permissions.AllowedPaths = new List<string> { "." };
                permissions.ConfirmTools = new List<string>
                {
                    "run_shell", "ssh_exec", "ssh_send_file", "delete_path", "serial_send",
                };
                break;
            case "full":
                permissions.AutoApproveDangerous = true;
                permissions.DeniedPaths.Clear();
                permissions.DeniedCommandPatterns.Clear();
                break;
            case "standard":
                break;
            default:
                break;
        }
        return permissions;
    }

    public static IEnumerable<string> PresetNames() =>
        new[] { "readonly", "safe", "standard", "full" };
}

public sealed class PermissionPolicy
{
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "read_file", "list_dir", "search_files", "web_search", "web_fetch",
        "browser_snapshot", "serial_list", "ssh_status", "app_status", "screen_info",
        "github_status", "github_repo", "github_issues", "github_prs", "github_search_repos",
    };

    private readonly string _workdir;
    public Permissions Permissions { get; }

    public PermissionPolicy(Permissions permissions, string workdir)
    {
        Permissions = permissions;
        _workdir = System.IO.Path.GetFullPath(workdir);
    }

    public PermissionResult Evaluate(Tool tool, JsonElement args)
    {
        var name = tool.Name;
        if (Contains(Permissions.DeniedTools, name))
            return PermissionResult.Deny($"{name} is blocked by the denied tools list");
        if (Permissions.AllowedTools.Count > 0 && !Contains(Permissions.AllowedTools, name))
            return PermissionResult.Deny($"{name} is not on the allowed tools list");

        var category = CategoryOf(name);
        var commandText = args.ValueKind == JsonValueKind.Object &&
                          args.TryGetProperty("command", out var commandValue)
            ? commandValue.GetString() ?? ""
            : "";
        if (name is "run_shell" or "ssh_exec" &&
            NetworkGuard.CommandReason(commandText) is { } networkReason)
            return PermissionResult.Deny("network safety guard: the command would " + networkReason);
        if (name == "screen_type" &&
            args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("text", out var typedText) &&
            NetworkGuard.CommandReason(typedText.GetString() ?? "") is { } typedReason)
            return PermissionResult.Deny("network safety guard: the typed text would " + typedReason);

        if (Permissions.OfflineMode)
        {
            if (category is "web" or "browser" or "github")
                return PermissionResult.Deny("offline mode blocks network tools");
            if (name == "install_tool")
                return PermissionResult.Deny("offline mode blocks software installation");
        }
        if (category == "ssh" && !Permissions.Ssh)
            return PermissionResult.Deny("SSH tools are disabled");
        if (category == "browser" && !Permissions.Browser)
            return PermissionResult.Deny("browser tools are disabled");
        if (category is "web" or "browser" && !Permissions.Network)
            return PermissionResult.Deny("network access is disabled");
        if (category == "hardware" && !Permissions.Hardware)
            return PermissionResult.Deny("hardware tools are disabled");
        if (Permissions.ReadOnly && !ReadOnlyTools.Contains(name))
            return PermissionResult.Deny("read-only mode blocks this tool");
        if (tool.Dangerous && !Permissions.AllowDangerousTools)
            return PermissionResult.Deny("dangerous tools are disabled");

        if (!Permissions.AllowAdmin && name == "install_tool")
            return PermissionResult.Deny("No Admin mode blocks software installation");

        if (name is "run_shell" or "ssh_exec")
        {
            var command = commandText;
            if (!Permissions.AllowAdmin && CommandRisk.RequiresAdmin(command))
                return PermissionResult.Deny("No Admin mode blocks commands that require elevated rights");
            foreach (var pattern in Permissions.DeniedCommandPatterns)
            {
                try
                {
                    if (Regex.IsMatch(command, pattern, RegexOptions.IgnoreCase))
                        return PermissionResult.Deny($"command matches a blocked rule: {pattern}");
                }
                catch (ArgumentException)
                {
                    // Ignore invalid user-supplied patterns.
                }
            }

            if (CommandRisk.Match(command) is { } risk)
                return PermissionResult.Confirm($"risky command ({risk})");

            if (name == "run_shell")
            {
                foreach (var rule in Permissions.DeniedPaths)
                {
                    if (command.Contains(rule, StringComparison.OrdinalIgnoreCase) ||
                        command.Contains(Canonical(rule), StringComparison.OrdinalIgnoreCase))
                        return PermissionResult.Deny($"command references a blocked path: {rule}");
                }
            }
        }

        foreach (var path in LocalPathArgs(name, args))
        {
            var canonical = Canonical(path);
            if (NetworkGuard.PathReason(canonical) is { } networkPath)
                return PermissionResult.Deny("network safety guard: " + networkPath);
            if (Permissions.DeniedPaths.Any(rule => PathMatches(canonical, rule)))
                return PermissionResult.Deny($"path is blocked by policy: {path}");
            if (Permissions.AllowedPaths.Count > 0 &&
                !Permissions.AllowedPaths.Any(rule => PathMatches(canonical, rule)))
                return PermissionResult.Deny($"path is outside the allowed paths: {path}");
        }

        if (category == "ssh" && Permissions.AllowedSshHosts.Count > 0)
        {
            var host = args.ValueKind == JsonValueKind.Object &&
                       args.TryGetProperty("host", out var hostElement)
                ? hostElement.GetString() ?? ""
                : "";
            if (!Permissions.AllowedSshHosts.Any(pattern => HostMatches(host, pattern)))
                return PermissionResult.Deny($"SSH host is not allowed: {host}");
        }

        if (tool.Dangerous)
        {
            if (Permissions.AutoApproveDangerous && !Contains(Permissions.ConfirmTools, name))
                return PermissionResult.Allow("dangerous tool auto-approved by policy");
            return PermissionResult.Confirm(Contains(Permissions.ConfirmTools, name)
                ? "listed in confirm tools"
                : "dangerous tool");
        }
        if (Contains(Permissions.ConfirmTools, name))
            return PermissionResult.Confirm("listed in confirm tools");
        return PermissionResult.Allow();
    }

    private static bool Contains(IEnumerable<string> values, string value) =>
        values.Any(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));

    private static string CategoryOf(string toolName)
    {
        if (toolName.StartsWith("ssh_", StringComparison.Ordinal))
            return "ssh";
        if (toolName.StartsWith("browser_", StringComparison.Ordinal))
            return "browser";
        if (toolName.StartsWith("serial_", StringComparison.Ordinal))
            return "hardware";
        if (toolName.StartsWith("github_", StringComparison.Ordinal))
            return "github";
        if (toolName is "web_search" or "web_fetch")
            return "web";
        if (toolName == "run_shell")
            return "shell";
        return "files";
    }

    private static IEnumerable<string> LocalPathArgs(string toolName, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            yield break;
        var keys = toolName == "run_shell"
            ? new[] { "cwd" }
            : new[] { "path", "local_path" };
        foreach (var key in keys)
        {
            if (args.TryGetProperty(key, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                value.GetString() is { Length: > 0 } path)
                yield return path;
        }
    }

    private string Canonical(string path)
    {
        var expanded = ExpandHome(path);
        return System.IO.Path.GetFullPath(
            System.IO.Path.IsPathRooted(expanded)
                ? expanded
                : System.IO.Path.Combine(_workdir, expanded));
    }

    private bool PathMatches(string target, string rule)
    {
        var fullRule = Canonical(rule);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (target.Equals(fullRule, comparison))
            return true;
        var prefix = fullRule.EndsWith(System.IO.Path.DirectorySeparatorChar)
            ? fullRule
            : fullRule + System.IO.Path.DirectorySeparatorChar;
        return target.StartsWith(prefix, comparison);
    }

    private static string ExpandHome(string path)
    {
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            return System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                path[2..]);
        return path;
    }

    private static bool HostMatches(string host, string pattern)
    {
        var target = host.Trim();
        if (target.Contains('@'))
            target = target[(target.LastIndexOf('@') + 1)..];
        if (target.Count(c => c == ':') == 1)
            target = target[..target.LastIndexOf(':')];

        pattern = pattern.Trim();
        if (pattern == "*")
            return true;
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pattern[1..];
            return target.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                   target.Equals(pattern[2..], StringComparison.OrdinalIgnoreCase);
        }
        return target.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }
}
