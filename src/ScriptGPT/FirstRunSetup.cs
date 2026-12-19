using System.Diagnostics;
using System.Text.Json;

namespace ScriptGPT;

/// <summary>
/// One-time setup on first launch: install/start Ollama, pull the best model,
/// install the companion, and self-test the machine.
/// </summary>
public static class FirstRunSetup
{
    public static string MarkerPath => Path.Combine(ConfigStore.ConfigDir, "first-run.json");
    private static string LockPath => Path.Combine(ConfigStore.ConfigDir, "first-run.lock");

    public static bool IsComplete => File.Exists(MarkerPath);

    public static int Run(Config config, Ui ui, bool assumeYes)
    {
        if (IsComplete)
        {
            ui.Info("First-run setup has already been completed.");
            return 0;
        }

        ui.Panel(
            "Welcome to ScriptGPT",
            "First launch setup: Ollama, the best model for this hardware, SSH, " +
            "the companion app and a self-test.");

        config = Bootstrap.Setup(config, ui, assumeYes);
        CompanionInstaller.EnsureInstalled(ui);
        var ok = SelfTest.Run(ui);

        try
        {
            Directory.CreateDirectory(ConfigStore.ConfigDir);
            File.WriteAllText(
                MarkerPath,
                JsonSerializer.Serialize(
                    new
                    {
                        completedAt = DateTimeOffset.Now.ToString("o"),
                        ok,
                        model = config.Model,
                    },
                    new JsonSerializerOptions { WriteIndented = true }));
            if (File.Exists(LockPath))
                File.Delete(LockPath);
        }
        catch (IOException)
        {
            // The marker is a convenience; do not fail setup over it.
        }

        ui.Success(
            ok
                ? "First-run setup complete."
                : "First-run setup finished with warnings. Run `scriptgpt doctor`.");
        return ok ? 0 : 1;
    }

    /// <summary>Opens the terminal setup from the desktop app, at most once every 15 minutes.</summary>
    public static void SpawnTerminalSetup()
    {
        if (IsComplete)
            return;
        try
        {
            if (File.Exists(LockPath) &&
                DateTime.UtcNow - File.GetLastWriteTimeUtc(LockPath) < TimeSpan.FromMinutes(15))
                return;
            Directory.CreateDirectory(ConfigStore.ConfigDir);
            File.WriteAllText(LockPath, DateTimeOffset.UtcNow.ToString("o"));

            var command = SelfCommand() + " first-run";
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(
                    "cmd.exe",
                    $"/c start \"ScriptGPT setup\" cmd.exe /k \"{command}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }
            if (OperatingSystem.IsMacOS())
            {
                var script = "tell application \"Terminal\" to do script \"" +
                             command.Replace("\"", "\\\"") + "\"";
                Process.Start("osascript", new[] { "-e", script });
                return;
            }

            var terminal = Exec.FindOnPath("x-terminal-emulator")
                           ?? Exec.FindOnPath("lxterminal")
                           ?? Exec.FindOnPath("xterm");
            if (terminal is null)
                return;
            var psi = new ProcessStartInfo(terminal) { UseShellExecute = false };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command + "; printf '\\nSetup finished. Press enter to close.'; read _");
            Process.Start(psi);
        }
        catch
        {
            // A terminal is optional; the user can run `scriptgpt first-run`.
        }
    }

    private static string SelfCommand()
    {
        var process = Environment.ProcessPath ?? "scriptgpt";
        if (Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Environment.GetCommandLineArgs().FirstOrDefault();
            if (entry is not null && entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return Quote(process) + " " + Quote(entry);
        }
        return Quote(process);
    }

    private static string Quote(string value) =>
        OperatingSystem.IsWindows()
            ? "\"" + value + "\""
            : "'" + value.Replace("'", "'\\''") + "'";
}
