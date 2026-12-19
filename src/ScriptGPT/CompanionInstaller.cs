using System.Runtime.InteropServices;
using System.Text.Json;

namespace ScriptGPT;

/// <summary>Installs or updates ScriptGPT Companion when the main app is set up.</summary>
public static class CompanionInstaller
{
    private const string Repo = "UsualGothubGeek92735/scriptgpt-companion";

    public static string? FindCompanion()
    {
        if (Exec.FindOnPath("scriptgpt-companion") is { } found)
            return found;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            var windows = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScriptGPT Companion",
                "scriptgpt-companion.exe");
            return File.Exists(windows) ? windows : null;
        }
        var unix = Path.Combine(home, ".local", "bin", "scriptgpt-companion");
        return File.Exists(unix) ? unix : null;
    }

    public static bool EnsureInstalled(Ui ui)
    {
        if (FindCompanion() is { } installed)
        {
            ui.Success($"Companion: {installed}");
            try
            {
                var update = Exec.Capture(installed, new[] { "--update" }, timeoutMs: 600_000);
                var message = (update.Stdout + update.Stderr).Trim();
                if (message.Length > 0)
                    ui.Info(message);
            }
            catch (Exception ex)
            {
                ui.Warn("Could not update the companion: " + ex.Message);
            }
            return true;
        }

        ui.Info("Companion is not installed; downloading it...");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ScriptGPT");
            var json = http
                .GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest")
                .GetAwaiter()
                .GetResult();
            using var document = JsonDocument.Parse(json);
            var wanted = AssetName()
                ?? throw new ToolException("No companion build matches this platform.");
            string? url = null;
            if (document.RootElement.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.TryGetProperty("name", out var name) &&
                        name.GetString() == wanted &&
                        asset.TryGetProperty("browser_download_url", out var download))
                        url = download.GetString();
                }
            }
            if (url is null)
            {
                ui.Warn($"The latest companion release has no {wanted} build.");
                return false;
            }

            var target = TargetPath();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
            File.WriteAllBytes(target, bytes);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    target,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            WriteLauncher(target);
            ui.Success($"Companion installed: {target}");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or ToolException)
        {
            ui.Warn("Companion install failed: " + ex.Message);
            return false;
        }
    }

    private static string? AssetName()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x86_64",
            _ => null,
        };
        if (arch is null)
            return null;
        if (OperatingSystem.IsWindows())
            return "scriptgpt-companion-windows-x86_64.exe";
        if (OperatingSystem.IsMacOS())
            return "scriptgpt-companion-macos-arm64";
        return $"scriptgpt-companion-linux-{arch}";
    }

    private static string TargetPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ScriptGPT Companion",
                "scriptgpt-companion.exe");
        }
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "lib", "scriptgpt-companion", "scriptgpt-companion");
    }

    private static void WriteLauncher(string target)
    {
        if (OperatingSystem.IsWindows())
            return;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var bin = Path.Combine(home, ".local", "bin");
        Directory.CreateDirectory(bin);
        var launcher = Path.Combine(bin, "scriptgpt-companion");
        File.WriteAllText(
            launcher,
            "#!/bin/sh\n" +
            "# ScriptGPT Companion launcher\n" +
            $"exec \"{target}\" \"$@\"\n");
        File.SetUnixFileMode(
            launcher,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
}
