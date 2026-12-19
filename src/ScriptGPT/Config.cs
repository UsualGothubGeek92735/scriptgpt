using System.Text.Json;

namespace ScriptGPT;

public sealed class Config
{
    public string Model { get; set; } = "qwen2.5-coder:7b";
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public int MaxSteps { get; set; } = 0;
    public int MaxReviewRounds { get; set; } = 4;
    public double Temperature { get; set; } = 0.2;
    public string ThinkingLevel { get; set; } = "normal";
    public bool AutoApprove { get; set; }
    public bool BrowserHeadless { get; set; } = true;
    public bool OpenEditorOnWrite { get; set; } = true;
    public bool VoiceEnabled { get; set; } = true;
    public bool LiquidGlass { get; set; } = true;
    public bool AutoUpdate { get; set; } = true;
    public bool SoundEffects { get; set; } = true;
    public string TypingSound { get; set; } = "clicky";
    public double TypingVolume { get; set; } = 0.7;
    public string UserName { get; set; } = "there";
    public string WakeWord { get; set; } = "ScriptGPT";
    public string VoiceName { get; set; } = "";
    public string VoiceListenCommand { get; set; } = "";
    public string VoiceSpeakCommand { get; set; } = "";
    public List<string> EnabledPlugins { get; set; } = new();
    public int? NumCtx { get; set; }
}

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static string ConfigDir
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR")
                             ?? Environment.GetEnvironmentVariable("CODELOOP_CONFIG_DIR");
            if (!string.IsNullOrWhiteSpace(overridden))
                return Path.GetFullPath(overridden);

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string current;
            string legacy;
            if (OperatingSystem.IsWindows())
            {
                var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                current = Path.Combine(appData, "scriptgpt");
                legacy = Path.Combine(appData, "codeloop");
            }
            else
            {
                current = Path.Combine(home, ".config", "scriptgpt");
                legacy = Path.Combine(home, ".config", "codeloop");
            }

            if (!Directory.Exists(current) && Directory.Exists(legacy))
            {
                try
                {
                    Directory.Move(legacy, current);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keep using the legacy directory if it cannot be moved.
                    return legacy;
                }
            }
            return current;
        }
    }

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    public static Config Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                return JsonSerializer.Deserialize<Config>(json, JsonOptions) ?? new Config();
            }
        }
        catch (Exception)
        {
            // A broken config should not stop the app; fall back to defaults.
        }
        return new Config();
    }

    public static void Save(Config config)
    {
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, JsonOptions));
    }
}
