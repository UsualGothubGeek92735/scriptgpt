namespace ScriptGPT;

/// <summary>
/// Quick end-to-end check that the agent can act on this computer:
/// shell commands, files, Ollama, and SSH (repairing SSH when needed).
/// </summary>
public static class SelfTest
{
    public static bool Run(Ui ui)
    {
        var ok = true;
        ui.Panel("Self-test", "Checking shell, files, Ollama and SSH...");

        try
        {
            var result = OperatingSystem.IsWindows()
                ? Exec.Capture("cmd.exe", new[] { "/c", "echo scriptgpt-ok" }, timeoutMs: 15_000)
                : Exec.Capture("/bin/sh", new[] { "-c", "echo scriptgpt-ok" }, timeoutMs: 15_000);
            if (result.Stdout.Contains("scriptgpt-ok", StringComparison.Ordinal))
                ui.Success("Shell commands: ok");
            else
            {
                ui.Warn("Shell commands: failed");
                ok = false;
            }
        }
        catch (Exception ex)
        {
            ui.Warn("Shell commands: " + ex.Message);
            ok = false;
        }

        var file = Path.Combine(
            Path.GetTempPath(),
            "scriptgpt-selftest-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(file, "ok");
            if (File.ReadAllText(file) == "ok")
                ui.Success("File access: ok");
            else
            {
                ui.Warn("File access: failed");
                ok = false;
            }
        }
        catch (Exception ex)
        {
            ui.Warn("File access: " + ex.Message);
            ok = false;
        }
        finally
        {
            try { File.Delete(file); } catch { /* ignore */ }
        }

        var config = ConfigStore.Load();
        try
        {
            if (!Bootstrap.ServerUp(config.OllamaUrl) && Bootstrap.FindOllama() is not null)
                Bootstrap.EnsureServer(config.OllamaUrl, ui);
            if (!Bootstrap.ServerUp(config.OllamaUrl))
            {
                ui.Warn("Ollama: offline");
                ok = false;
            }
            else
            {
                var models = new OllamaClient(config.Model, config.OllamaUrl).ListModels();
                if (models.Contains(config.Model))
                {
                    ui.Success($"Ollama model: {config.Model}");
                }
                else
                {
                    ui.Warn($"Ollama model missing: {config.Model}");
                    ok = false;
                }
            }
        }
        catch (Exception ex)
        {
            ui.Warn("Ollama: " + ex.Message);
            ok = false;
        }

        if (SshWorks())
        {
            ui.Success("SSH to localhost: ok");
        }
        else
        {
            ui.Warn("SSH to localhost failed; attempting a repair...");
            try
            {
                SshSetup.EnsureBasics(ui);
                EnsureLocalhostKey(ui);
                if (!SshWorks())
                {
                    SshSetup.Run(ui, enableServer: true);
                    EnsureLocalhostKey(ui);
                }
            }
            catch (Exception ex)
            {
                ui.Warn("SSH repair: " + ex.Message);
            }

            if (SshWorks())
                ui.Success("SSH to localhost: fixed");
            else
            {
                ui.Warn("SSH to localhost: still unavailable");
                ok = false;
            }
        }

        return ok;
    }

    public static bool SshWorks()
    {
        var ssh = Exec.FindOnPath("ssh");
        if (ssh is null)
            return false;
        var result = Exec.Capture(
            ssh,
            new[]
            {
                "-o", "BatchMode=yes",
                "-o", "StrictHostKeyChecking=accept-new",
                "-o", "ConnectTimeout=5",
                "localhost", "echo scriptgpt-ssh-ok",
            },
            timeoutMs: 20_000);
        return result.Stdout.Contains("scriptgpt-ssh-ok", StringComparison.Ordinal);
    }

    private static void EnsureLocalhostKey(Ui ui)
    {
        if (OperatingSystem.IsWindows())
            return;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sshDir = Path.Combine(home, ".ssh");
        var publicKey = new[] { "id_ed25519.pub", "id_ecdsa.pub", "id_rsa.pub" }
            .Select(name => Path.Combine(sshDir, name))
            .FirstOrDefault(File.Exists);
        if (publicKey is null)
        {
            ui.Warn("No SSH public key found.");
            return;
        }

        var authorized = Path.Combine(sshDir, "authorized_keys");
        var key = File.ReadAllText(publicKey).Trim();
        var existing = File.Exists(authorized) ? File.ReadAllText(authorized) : "";
        if (!existing.Contains(key, StringComparison.Ordinal))
        {
            Directory.CreateDirectory(sshDir);
            File.AppendAllText(
                authorized,
                (existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "") + key + "\n");
            ui.Info("Authorized this machine's SSH key for localhost.");
        }
        if (File.Exists(authorized))
            File.SetUnixFileMode(authorized, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
