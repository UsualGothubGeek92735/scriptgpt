using System.Runtime.InteropServices;
using System.Text;

namespace ScriptGPT;

/// <summary>
/// Lets the agent inspect the machine and install missing development tools
/// before writing code.
/// </summary>
public static class EnvironmentTools
{
    private sealed record Probe(string Name, string Command, string[] VersionArgs);

    private sealed record PackageInfo(
        string Executable,
        string Default,
        string? Apt = null,
        string? Brew = null,
        string? Winget = null,
        string? Pacman = null,
        string? Apk = null);

    private static readonly Probe[] Probes =
    {
        new("dotnet", "dotnet", new[] { "--version" }),
        new("ollama", "ollama", new[] { "--version" }),
        new("python3", "python3", new[] { "--version" }),
        new("pip3", "pip3", new[] { "--version" }),
        new("node", "node", new[] { "--version" }),
        new("npm", "npm", new[] { "--version" }),
        new("git", "git", new[] { "--version" }),
        new("gcc", "gcc", new[] { "--version" }),
        new("g++", "g++", new[] { "--version" }),
        new("make", "make", new[] { "--version" }),
        new("cmake", "cmake", new[] { "--version" }),
        new("java", "java", new[] { "-version" }),
        new("go", "go", new[] { "version" }),
        new("rustc", "rustc", new[] { "--version" }),
        new("cargo", "cargo", new[] { "--version" }),
        new("docker", "docker", new[] { "--version" }),
        new("sqlite3", "sqlite3", new[] { "--version" }),
        new("jq", "jq", new[] { "--version" }),
        new("ffmpeg", "ffmpeg", new[] { "-version" }),
        new("imagemagick", "convert", new[] { "-version" }),
        new("curl", "curl", new[] { "--version" }),
        new("ssh", "ssh", new[] { "-V" }),
        new("vscode", "code", new[] { "--version" }),
        new("xdotool", "xdotool", new[] { "--version" }),
    };

    private static readonly Dictionary<string, PackageInfo> Packages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["python"] = new("python3", "python3", Brew: "python", Winget: "Python.Python.3.12", Pacman: "python"),
        ["python3"] = new("python3", "python3", Brew: "python", Winget: "Python.Python.3.12", Pacman: "python"),
        ["pip"] = new("pip3", "python3-pip", Brew: "python", Winget: "Python.Python.3.12", Pacman: "python-pip", Apk: "py3-pip"),
        ["node"] = new("node", "nodejs", Brew: "node", Winget: "OpenJS.NodeJS"),
        ["npm"] = new("npm", "npm", Brew: "node", Winget: "OpenJS.NodeJS"),
        ["git"] = new("git", "git", Winget: "Git.Git"),
        ["gcc"] = new("gcc", "gcc", Apt: "build-essential", Brew: "gcc", Winget: "Microsoft.VisualStudio.2022.BuildTools", Apk: "build-base"),
        ["g++"] = new("g++", "g++", Apt: "build-essential", Brew: "gcc", Winget: "Microsoft.VisualStudio.2022.BuildTools", Apk: "g++"),
        ["make"] = new("make", "make", Winget: ""),
        ["cmake"] = new("cmake", "cmake", Winget: "Kitware.CMake"),
        ["java"] = new("java", "java-17-openjdk-devel", Apt: "default-jdk", Brew: "openjdk", Winget: "Microsoft.OpenJDK.17", Pacman: "jdk-openjdk", Apk: "openjdk17"),
        ["go"] = new("go", "golang", Brew: "go", Winget: "GoLang.Go", Pacman: "go"),
        ["rust"] = new("rustc", "rust", Brew: "rustup-init", Winget: "Rustlang.Rustup", Pacman: "rust"),
        ["cargo"] = new("cargo", "cargo", Brew: "rustup-init", Winget: "Rustlang.Rustup", Pacman: "rust"),
        ["docker"] = new("docker", "docker", Apt: "docker.io", Brew: "docker", Winget: "Docker.DockerDesktop", Pacman: "docker", Apk: "docker"),
        ["sqlite3"] = new("sqlite3", "sqlite3", Brew: "sqlite", Winget: "SQLite.SQLite", Pacman: "sqlite"),
        ["jq"] = new("jq", "jq", Winget: "jqlang.jq"),
        ["ffmpeg"] = new("ffmpeg", "ffmpeg", Winget: "Gyan.FFmpeg"),
        ["imagemagick"] = new("convert", "imagemagick", Winget: "ImageMagick.ImageMagick"),
        ["curl"] = new("curl", "curl", Winget: "cURL.cURL"),
    };

    private static readonly object ScanLock = new();
    private static string? _cachedScan;
    private static string _cachedScanWorkdir = "";
    private static DateTime _cachedScanAt = DateTime.MinValue;
    private static readonly TimeSpan ScanTtl = TimeSpan.FromMinutes(10);

    public static IEnumerable<Tool> Build(string workdir)
    {
        workdir = Path.GetFullPath(workdir);

        string Scan(ToolArgs args) => ScanEnvironment(workdir);

        string Install(ToolArgs args)
        {
            var name = args.RequireString("tool").Trim().ToLowerInvariant();
            if (name is "dotnet" or ".net")
                return InstallDotnet();

            if (!Packages.TryGetValue(name, out var package))
                throw new ToolException(
                    $"Unknown tool '{name}'. Known: dotnet, {string.Join(", ", Packages.Keys.OrderBy(key => key))}.");

            if (Exec.FindOnPath(package.Executable) is { } existing)
                return $"{name} is already installed: {existing}";

            var (code, stdout, stderr, used) = InstallPackage(name, package);
            if (code != 0)
                throw new ToolException(
                    $"Installing {name} failed ({used}, exit {code}):{Environment.NewLine}" +
                    Truncate((stderr + Environment.NewLine + stdout).Trim(), 2000));

            var installed = Exec.FindOnPath(package.Executable);
            return installed is null
                ? $"{used} finished, but {package.Executable} is not on PATH yet. Restart the terminal and try again."
                : $"{name} installed: {installed}";
        }

        return new[]
        {
            new Tool(
                "scan_environment",
                "Scan this computer for installed languages, runtimes, developer tools and package managers. Run before coding.",
                new Dictionary<string, string>(),
                Scan),
            new Tool(
                "install_tool",
                "Install a missing development tool (python3, node, npm, git, gcc, make, cmake, java, go, rust, docker, sqlite3, jq, ffmpeg, imagemagick, curl, dotnet). Requires approval.",
                new Dictionary<string, string> { ["tool"] = "str" },
                Install,
                Dangerous: true),
        };
    }

    private static string ScanEnvironment(string workdir)
    {
        lock (ScanLock)
        {
            if (_cachedScan is not null &&
                _cachedScanWorkdir == workdir &&
                DateTime.UtcNow - _cachedScanAt < ScanTtl)
                return _cachedScan;
        }

        var lines = new string[Probes.Length];
        Parallel.For(
            0,
            Probes.Length,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) },
            index =>
            {
                var probe = Probes[index];
                var path = Exec.FindOnPath(probe.Command);
                if (path is null)
                {
                    lines[index] = $"  {probe.Name}: NOT FOUND";
                    return;
                }
                var result = Exec.Capture(path, probe.VersionArgs, timeoutMs: 5000);
                var version = FirstLine(result.Stdout + " " + result.Stderr);
                if (version.Length == 0)
                    version = result.Code == 0 ? "(installed)" : $"(exit {result.Code})";
                if (version.Length > 120)
                    version = version[..120] + "…";
                lines[index] = $"  {probe.Name}: {version}  [{path}]";
            });

        var text = new StringBuilder();
        text.AppendLine($"ScriptGPT: {Updater.CurrentVersion().ToString(3)}");
        text.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        text.AppendLine($"CPU cores: {Environment.ProcessorCount}");
        text.AppendLine($"Working directory: {workdir}");
        text.AppendLine($"Configured model: {ConfigStore.Load().Model}");
        text.AppendLine($"Shell: {Environment.GetEnvironmentVariable("SHELL") ?? Environment.GetEnvironmentVariable("COMSPEC") ?? "unknown"}");
        text.AppendLine();
        text.AppendLine("Development tools:");
        foreach (var line in lines)
            text.AppendLine(line);
        text.AppendLine();
        text.AppendLine("Package managers:");
        foreach (var manager in new[]
                 {
                     "apt-get", "dnf", "yum", "pacman", "zypper", "apk", "xbps-install", "emerge",
                     "brew", "winget", "choco", "pip3", "npm",
                 })
        {
            var path = Exec.FindOnPath(manager);
            text.AppendLine($"  {manager}: {path ?? "NOT FOUND"}");
        }

        var output = text.ToString().TrimEnd();
        lock (ScanLock)
        {
            _cachedScan = output;
            _cachedScanWorkdir = workdir;
            _cachedScanAt = DateTime.UtcNow;
        }
        return output;
    }

    private static (int Code, string Stdout, string Stderr, string Used) InstallPackage(
        string name,
        PackageInfo package)
    {
        if (OperatingSystem.IsWindows())
        {
            var winget = Exec.FindOnPath("winget")
                ?? throw new ToolException("winget was not found. Install the tool manually.");
            if (string.IsNullOrWhiteSpace(package.Winget))
                throw new ToolException($"No automatic Windows package is known for {name}.");
            var used = $"winget install {package.Winget}";
            var result = Exec.Capture(
                winget,
                new[]
                {
                    "install", "--id", package.Winget, "-e",
                    "--accept-source-agreements", "--accept-package-agreements",
                },
                timeoutMs: 900_000);
            return (result.Code, result.Stdout, result.Stderr, used);
        }

        if (OperatingSystem.IsMacOS())
        {
            var brew = Exec.FindOnPath("brew")
                ?? throw new ToolException("Homebrew was not found. Install it from https://brew.sh.");
            var packageName = package.Brew ?? package.Default;
            var used = $"brew install {packageName}";
            var result = Exec.Capture(brew, new[] { "install", packageName }, timeoutMs: 900_000);
            return (result.Code, result.Stdout, result.Stderr, used);
        }

        var manager = SystemPackages.FindLinuxManager()
            ?? throw new ToolException(
                "No supported package manager was found (apt, dnf, yum, pacman, zypper, apk, xbps or emerge).");
        var linuxPackage = PackageFor(package, manager.Name);
        if (string.IsNullOrWhiteSpace(linuxPackage))
            throw new ToolException($"No automatic package is known for {name} on {manager.Name}.");

        var installResult = SystemPackages.Install(manager, linuxPackage);
        return (installResult.Code, installResult.Stdout, installResult.Stderr, installResult.Used);
    }

    private static string PackageFor(PackageInfo package, string manager) => manager switch
    {
        "apt" => package.Apt ?? package.Default,
        "brew" => package.Brew ?? package.Default,
        "winget" => package.Winget ?? package.Default,
        "pacman" => package.Pacman ?? package.Default,
        "apk" => package.Apk ?? package.Default,
        _ => package.Default,
    };

    private static string InstallDotnet()
    {
        if (Exec.FindOnPath("dotnet") is { } existing)
            return $"dotnet is already installed: {existing}";

        if (OperatingSystem.IsWindows())
        {
            var winget = Exec.FindOnPath("winget")
                ?? throw new ToolException("winget was not found. Install the .NET SDK from https://dot.net.");
            var wingetResult = Exec.Capture(
                winget,
                new[]
                {
                    "install", "--id", "Microsoft.DotNet.SDK.10", "-e",
                    "--accept-source-agreements", "--accept-package-agreements",
                },
                timeoutMs: 900_000);
            if (wingetResult.Code != 0)
                throw new ToolException("The .NET SDK install failed. See https://dot.net.");
            return "The .NET SDK was installed with winget.";
        }

        var curl = Exec.FindOnPath("curl")
            ?? throw new ToolException("curl is required to install .NET automatically.");
        var script = Path.Combine(Path.GetTempPath(), "dotnet-install.sh");
        var download = Exec.Capture(
            curl,
            new[] { "-fsSL", "https://dot.net/v1/dotnet-install.sh", "-o", script },
            timeoutMs: 120_000);
        if (download.Code != 0)
            throw new ToolException("Could not download the .NET installer.");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var installDir = Path.Combine(home, ".dotnet");
        var bash = Exec.FindOnPath("bash") ?? "/bin/bash";
        var result = Exec.Capture(
            bash,
            new[] { script, "--channel", "10.0", "--install-dir", installDir },
            timeoutMs: 900_000);
        if (result.Code != 0)
            throw new ToolException(
                "The .NET install failed:" + Environment.NewLine + Truncate(result.Stderr, 1500));

        var dotnet = Path.Combine(installDir, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        return File.Exists(dotnet)
            ? $".NET SDK installed at {dotnet}. Add {installDir} to PATH if it is not there yet."
            : ".NET was installed but the dotnet executable was not found.";
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }
        return "";
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
}
