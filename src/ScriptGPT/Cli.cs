using System.Runtime.InteropServices;
using System.Text.Json;

namespace ScriptGPT;

public static class Cli
{
    private const string HelpText = """
ScriptGPT - a self-reviewing local AI coding agent powered by Ollama.

Usage:
  scriptgpt                         interactive session
  scriptgpt launch                  check Ollama and the model, then open the AI app
  scriptgpt bg "<task>"             run a task in the background (keeps running after exit)
  scriptgpt jobs [id]               list background jobs or show one
  scriptgpt lofi [seconds]          play generated lofi music (default 60s)
  scriptgpt plugins [enable|disable <name>]  list or toggle plugins
  scriptgpt plugins dir            show/create the plugin folder
  scriptgpt update                 check for and install the newest release
  scriptgpt sound-preview [typing <style>|assistant|user]  play a UI sound
  scriptgpt youtube <url or search>  read a YouTube video's info and transcript
  scriptgpt github [status|repo <name>|issues <repo>|prs <repo>|search <query>]  use signed-in GitHub
  scriptgpt voice                   voice chat (say the wake word to start a new chat)
  scriptgpt voice-debug             show microphone and speech tool status
  scriptgpt voice-setup             install microphone and speech tools for this OS
  scriptgpt voices                  list available text-to-speech voices
  scriptgpt voice-preview [text]    speak a sample with the configured voice
  scriptgpt --desktop               open the desktop app
  scriptgpt "<task>"                run one task
  scriptgpt setup                   check hardware, set up SSH, install/start Ollama, pull the best model
  scriptgpt first-run               one-time welcome setup (Ollama, model, companion, self-test)
  scriptgpt doctor                  show hardware, model recommendation and dependency status
  scriptgpt models                  list installed Ollama models
  scriptgpt permissions [profile]   show permissions or apply a profile (readonly, safe, standard, full)
  scriptgpt audit [count]           show recent tool calls from the audit log
  scriptgpt manage                  update, repair or delete the installation
  scriptgpt install                 install launchers, desktop entry and VS Code extension
  scriptgpt uninstall [purge]       remove the installation (purge also removes settings)
  scriptgpt ssh-setup [user@host]    set up SSH keys/config/agent/server and optionally install the key on a host
  scriptgpt ssh-status              show SSH client, key, agent and server status
  scriptgpt browser-install         check for a browser used by browser automation
  scriptgpt web-debug [url]         test web fetch + browser control end to end
  scriptgpt install-extension       install the bundled ScriptGPT VS Code extension

Options:
  -m, --model <name>               Ollama model to use
  --ollama-url <url>               Ollama server URL (default http://localhost:11434)
  -y, --yes                        auto-approve prompts and dangerous tools
  --max-steps <n>                  maximum agent steps per task (0 = unlimited)
  --max-review-rounds <n>          maximum self-review passes before replying
  --workdir <path>                 working directory for file and shell tools
  --headful                        show the automation browser window
  --desktop                        open the graphical desktop app
  --no-browser                     with --desktop, do not open the app window automatically
  --desktop-port <n>               port for the desktop app (default: random)
  --version                        print the version
  -h, --help                       show this help

Interactive commands:
  /help  /models  /model <name>  /permissions  /audit  /manage  /bg <task>  /jobs  /clear  /exit

Prompt commands (type them as a task):
  /debug [focus]    find and fix bugs, potential bugs and blockers
  /ssh-debug [host] diagnose and repair SSH
  /test  /review  /security  /optimize  /explain <x>  /install <tool>  /scan
""";

    public static int Run(string[] args)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch (Exception)
        {
            // Some redirected consoles refuse encoding changes.
        }
        if (!Console.IsOutputRedirected)
        {
            try { Console.Title = "ScriptGPT"; } catch (Exception) { /* not supported everywhere */ }
        }

        var argv = args.ToList();
        string? command = null;
        if (argv.Count > 0 && argv[0] is "setup" or "first-run" or "doctor" or "models" or "ssh-setup" or "ssh-status" or "browser-install" or "web-debug" or "permissions" or "audit" or "manage" or "launch" or "bg" or "jobs" or "lofi" or "plugins" or "update" or "sound-preview" or "youtube" or "github" or "worker" or "install-extension" or "install" or "uninstall" or "voice" or "voice-debug" or "voice-setup" or "voices" or "voice-preview")
        {
            command = argv[0];
            argv.RemoveAt(0);
        }

        var config = ConfigStore.Load();
        var envHost = Environment.GetEnvironmentVariable("OLLAMA_HOST");
        if (!string.IsNullOrWhiteSpace(envHost))
            config.OllamaUrl = NormalizeUrl(envHost);
        var envModel = Environment.GetEnvironmentVariable("SCRIPTGPT_MODEL");
        if (!string.IsNullOrWhiteSpace(envModel))
            config.Model = envModel;

        var taskParts = new List<string>();
        var workdirOption = ".";
        var assumeYes = false;
        var desktop = false;
        var noBrowser = false;
        var desktopPort = 0;

        for (var i = 0; i < argv.Count; i++)
        {
            switch (argv[i])
            {
                case "--model":
                case "-m":
                    if (i + 1 >= argv.Count)
                        return Usage("--model needs a value");
                    config.Model = argv[++i];
                    break;
                case "--ollama-url":
                    if (i + 1 >= argv.Count)
                        return Usage("--ollama-url needs a value");
                    config.OllamaUrl = NormalizeUrl(argv[++i]);
                    break;
                case "--yes":
                case "-y":
                    assumeYes = true;
                    config.AutoApprove = true;
                    break;
                case "--max-steps":
                    if (i + 1 >= argv.Count || !int.TryParse(argv[++i], out var maxSteps))
                        return Usage("--max-steps needs a number");
                    config.MaxSteps = Math.Max(0, maxSteps);
                    break;
                case "--max-review-rounds":
                    if (i + 1 >= argv.Count || !int.TryParse(argv[++i], out var rounds))
                        return Usage("--max-review-rounds needs a number");
                    config.MaxReviewRounds = Math.Max(0, rounds);
                    break;
                case "--workdir":
                    if (i + 1 >= argv.Count)
                        return Usage("--workdir needs a value");
                    workdirOption = argv[++i];
                    break;
                case "--headful":
                    config.BrowserHeadless = false;
                    break;
                case "--desktop":
                    desktop = true;
                    break;
                case "--no-browser":
                    noBrowser = true;
                    break;
                case "--desktop-port":
                    if (i + 1 >= argv.Count || !int.TryParse(argv[++i], out var parsedPort))
                        return Usage("--desktop-port needs a number");
                    desktopPort = Math.Clamp(parsedPort, 0, 65535);
                    break;
                case "--version":
                    Console.WriteLine($"scriptgpt {Version()}");
                    return 0;
                case "--help":
                case "-h":
                    Console.WriteLine(HelpText);
                    return 0;
                default:
                    if (argv[i].StartsWith('-'))
                        return Usage($"Unknown option: {argv[i]}");
                    taskParts.Add(argv[i]);
                    break;
            }
        }

        var ui = new Ui(config.AutoApprove);
        var workdir = Path.GetFullPath(workdirOption);
        Directory.CreateDirectory(workdir);
        EditorIntegration.Configure(config.OpenEditorOnWrite);
        var permissions = PermissionsStore.Load();
        var policy = new PermissionPolicy(permissions, workdir);
        var audit = new AuditLog();

        switch (command)
        {
            case "permissions":
            {
                var requested = taskParts.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(requested))
                {
                    var name = requested.Equals("reset", StringComparison.OrdinalIgnoreCase)
                        ? "standard"
                        : requested.ToLowerInvariant();
                    if (!PermissionsStore.PresetNames().Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        ui.Error($"Unknown profile '{requested}'. Choose: {string.Join(", ", PermissionsStore.PresetNames())}");
                        return 1;
                    }
                    permissions = PermissionsStore.Preset(name);
                    PermissionsStore.Save(permissions);
                    policy = new PermissionPolicy(permissions, workdir);
                    ui.Info($"Applied permissions profile '{name}'.");
                }
                ui.Panel("Permissions", permissions.Summary());
                ui.Info($"Permissions file: {PermissionsStore.Path}");
                return 0;
            }
            case "audit":
            {
                var count = 20;
                if (taskParts.FirstOrDefault() is { } rawCount &&
                    int.TryParse(rawCount, out var parsedCount))
                    count = Math.Clamp(parsedCount, 1, 500);
                var entries = audit.Tail(count);
                if (entries.Count == 0)
                {
                    ui.Info("No audit entries yet.");
                    return 0;
                }
                foreach (var entry in entries)
                {
                    ui.Info(
                        $"{entry.Timestamp}  {entry.Decision,-12} {entry.Tool}" +
                        (string.IsNullOrEmpty(entry.Reason) ? "" : $"  ({entry.Reason})"));
                    var result = entry.Result.Replace("\r", " ").Replace("\n", " ");
                    ui.Info("   " + (result.Length > 180 ? result[..180] + "..." : result));
                }
                ui.Info($"Audit log: {audit.Path}");
                return 0;
            }
            case "manage":
                return Manage(ui);
            case "install":
                Plugins.EnsureDirectory();
                ui.Info(Installation.Current().Repair());
                EditorIntegration.EnsureExtension(ui, force: false);
                return 0;
            case "uninstall":
            {
                var purge = taskParts.Any(part => part.Equals("purge", StringComparison.OrdinalIgnoreCase));
                if (!ui.Confirm("Delete the ScriptGPT installation?"))
                    return 1;
                ui.Info(Installation.Current().Delete(purge));
                return 0;
            }
            case "launch":
                return Launch(config, ui, workdir, assumeYes);
            case "bg":
            {
                var backgroundTask = string.Join(" ", taskParts).Trim();
                if (backgroundTask.Length == 0)
                {
                    ui.Error("Usage: scriptgpt bg \"<task>\"");
                    return 2;
                }
                if (!EnsureReady(config, ui, interactive: true, assumeYes))
                    return 1;
                BackgroundJobs.Start(config, workdir, backgroundTask, assumeYes, ui);
                return 0;
            }
            case "jobs":
            {
                var id = taskParts.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(id))
                    ui.Panel("Background jobs", BackgroundJobs.FormatList());
                else
                    ui.Panel($"Job {id}", BackgroundJobs.FormatDetail(id));
                return 0;
            }
            case "worker":
                return Worker(config, taskParts.FirstOrDefault() ?? "");
            case "lofi":
            {
                var seconds = taskParts.FirstOrDefault() is { } raw && int.TryParse(raw, out var parsed)
                    ? Math.Clamp(parsed, 1, 3600)
                    : 60;
                ui.Info(LofiMusic.Toggle());
                if (!LofiMusic.IsPlaying)
                    return 1;
                var stopped = false;
                ConsoleCancelEventHandler handler = (_, eventArgs) =>
                {
                    eventArgs.Cancel = true;
                    stopped = true;
                };
                Console.CancelKeyPress += handler;
                try
                {
                    for (var index = 0; index < seconds && !stopped; index++)
                        Thread.Sleep(1000);
                }
                finally
                {
                    LofiMusic.Stop();
                    Console.CancelKeyPress -= handler;
                }
                ui.Info("Lofi music stopped.");
                return 0;
            }
            case "plugins":
            {
                var subcommand = taskParts.FirstOrDefault()?.ToLowerInvariant();
                if (subcommand == "dir")
                {
                    ui.Info(Plugins.EnsureDirectory());
                    return 0;
                }
                if (subcommand is "enable" or "disable")
                {
                    var name = taskParts.Skip(1).FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        ui.Error("Usage: scriptgpt plugins enable|disable <name>");
                        return 2;
                    }
                    if (!Plugins.SetEnabled(name, subcommand == "enable"))
                    {
                        ui.Error($"Plugin not found: {name}");
                        return 1;
                    }
                    ui.Success($"Plugin '{name}' {(subcommand == "enable" ? "enabled" : "disabled")}.");
                    return 0;
                }
                ui.Panel("Plugins", Plugins.FormatList());
                return 0;
            }
            case "update":
            {
                var result = Updater.CheckAndInstall(progress: ui.Info, ignoreThrottle: true);
                if (result.Installed || result.UpdateAvailable)
                    ui.Success(result.Message);
                else
                    ui.Info(result.Message);
                return result.Checked ? 0 : 1;
            }
            case "github":
            {
                var tools = GitHubTools.Build().ToDictionary(tool => tool.Name);
                var action = taskParts.FirstOrDefault()?.ToLowerInvariant() ?? "status";
                var rest = taskParts.Skip(1).ToList();
                var arguments = new Dictionary<string, object?>();
                string toolName;
                switch (action)
                {
                    case "status":
                        toolName = "github_status";
                        break;
                    case "repo":
                        toolName = "github_repo";
                        arguments["repo"] = rest.FirstOrDefault() ?? "";
                        break;
                    case "issues":
                        toolName = "github_issues";
                        arguments["repo"] = rest.FirstOrDefault() ?? "";
                        break;
                    case "prs":
                        toolName = "github_prs";
                        arguments["repo"] = rest.FirstOrDefault() ?? "";
                        break;
                    case "search":
                        toolName = "github_search_repos";
                        arguments["query"] = string.Join(" ", rest);
                        break;
                    default:
                        ui.Error("Usage: scriptgpt github [status|repo <name>|issues <repo>|prs <repo>|search <query>]");
                        return 2;
                }
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
                ui.Info(tools[toolName].Run(new ToolArgs(document.RootElement.Clone())));
                return 0;
            }
            case "youtube":
            {
                var query = string.Join(" ", taskParts).Trim();
                if (query.Length == 0)
                {
                    ui.Error("Usage: scriptgpt youtube <url or search>");
                    return 2;
                }
                ui.Info(MediaTools.WatchVideo(query));
                return 0;
            }
            case "sound-preview":
            {
                var kind = taskParts.FirstOrDefault()?.ToLowerInvariant() ?? "user";
                var originalEffects = config.SoundEffects;
                var originalTyping = config.TypingSound;
                config.SoundEffects = true;
                try
                {
                    if (kind == "typing")
                    {
                        config.TypingSound = taskParts.Skip(1).FirstOrDefault() ?? config.TypingSound;
                        SoundEffects.PlayTyping(config);
                        Thread.Sleep(250);
                    }
                    else
                    {
                        SoundEffects.Play(kind == "assistant" ? SoundCue.Assistant : SoundCue.User, config);
                        Thread.Sleep(650);
                    }
                }
                finally
                {
                    config.SoundEffects = originalEffects;
                    config.TypingSound = originalTyping;
                }
                return 0;
            }
            case "voice":
            {
                if (!config.VoiceEnabled)
                {
                    ui.Warn("Voice chat is turned off. Enable it in the companion app (Voice → Voice chat) or set voiceEnabled=true in config.json.");
                    return 1;
                }
                if (!EnsureReady(config, ui, interactive: true, assumeYes))
                    return 1;
                var voicePermissions = PermissionsStore.Load();
                var voicePolicy = new PermissionPolicy(voicePermissions, workdir);
                var voiceAudit = new AuditLog();
                var (_, voiceAgent) = BuildRuntime(config, ui, workdir, voicePolicy, voiceAudit);
                return Voice.RunSession(
                    config,
                    message => ui.Info(message),
                    prompt =>
                    {
                        var answer = voiceAgent.Run(prompt);
                        ui.Final(answer);
                        return answer;
                    });
            }
            case "voice-debug":
                ui.Panel("Voice", Voice.Detect(config).Details);
                return 0;
            case "voice-setup":
                VoiceSetup.EnsureVoice(config, ui, assumeYes);
                return 0;
            case "voices":
                ui.Panel("Voices", Voice.ListVoices(config));
                return 0;
            case "voice-preview":
            {
                var text = string.Join(" ", taskParts).Trim();
                if (text.Length == 0)
                    text = "Hi, I'm ScriptGPT. This is how I sound.";
                var backends = Voice.Detect(config);
                if (backends.Speaker is null)
                {
                    ui.Warn("No text-to-speech engine found. Run `scriptgpt voice-setup`.");
                    return 1;
                }
                ui.Info(
                    $"Voice: {(string.IsNullOrEmpty(config.VoiceName) ? "default" : config.VoiceName)} " +
                    $"({backends.Speaker})");
                Voice.Speak(text, config, backends);
                return 0;
            }
            case "doctor":
                return Doctor(config, workdir);
            case "setup":
                Bootstrap.Setup(config, ui, assumeYes);
                return 0;
            case "first-run":
                return FirstRunSetup.Run(config, ui, assumeYes);
            case "ssh-setup":
                SshSetup.Run(ui, taskParts.FirstOrDefault(), enableServer: assumeYes);
                return 0;
            case "ssh-status":
                ui.Panel("SSH", SshSetup.StatusReport());
                return 0;
            case "browser-install":
                return BrowserCheck(ui);
            case "web-debug":
                return WebDebug(ui, taskParts.FirstOrDefault() ?? "https://example.com", config.BrowserHeadless);
            case "install-extension":
                return EditorIntegration.EnsureExtension(ui, force: true) ? 0 : 1;
            case "models":
                if (!Bootstrap.ServerUp(config.OllamaUrl))
                {
                    ui.Error($"Ollama is not reachable at {config.OllamaUrl}. Run `scriptgpt setup`.");
                    return 1;
                }
                try
                {
                    var models = new OllamaClient(config.Model, config.OllamaUrl).ListModels();
                    ui.Info(models.Count == 0 ? "No models installed." : string.Join(Environment.NewLine, models));
                    return 0;
                }
                catch (LlmException ex)
                {
                    ui.Error(ex.Message);
                    return 1;
                }
        }

        if (desktop)
        {
            AutoInstall(ui);
            Console.WriteLine("Opening the ScriptGPT desktop app...");
            if (GtkDesktopHost.TryRun(config, workdir, assumeYes))
                return 0;
            Console.WriteLine("Native GTK UI unavailable; opening a terminal window...");
            if (NativeDesktopHost.TryRun(workdir))
                return 0;
            if (OperatingSystem.IsLinux())
            {
                ui.Error("No graphical window is available. Run `scriptgpt` in a terminal instead.");
                return 1;
            }
            return DesktopHost.Run(config, workdir, assumeYes, openBrowser: !noBrowser, port: desktopPort);
        }

        var task = string.Join(" ", taskParts).Trim();
        var interactive = task.Length == 0;
        if (interactive)
            AutoInstall(ui);
        if (!EnsureReady(config, ui, interactive, assumeYes))
            return 1;

        var (llm, agent) = BuildRuntime(config, ui, workdir, policy, audit);

        if (!interactive)
        {
            try
            {
                ui.Final(agent.Run(task));
                return 0;
            }
            catch (LlmException ex)
            {
                ui.Error(ex.Message);
                return 1;
            }
        }

        return Repl(config, ui, agent, llm, permissions, audit, workdir);
    }

    private static bool EnsureReady(Config config, Ui ui, bool interactive, bool assumeYes)
    {
        if (!Bootstrap.ServerUp(config.OllamaUrl))
        {
            if (Bootstrap.FindOllama() is not null)
            {
                if (!Bootstrap.EnsureServer(config.OllamaUrl, ui))
                {
                    ui.Error("Ollama is not running.");
                    return false;
                }
            }
            else
            {
                ui.Warn("Ollama is not installed.");
                if (interactive && (assumeYes || ui.Confirm("Run setup now to install Ollama and set up SSH?")))
                {
                    config = Bootstrap.Setup(config, ui, assumeYes);
                    if (!Bootstrap.ServerUp(config.OllamaUrl))
                        return false;
                }
                else
                {
                    ui.Info("Run `scriptgpt setup` to install Ollama and a model.");
                    return false;
                }
            }
        }

        var client = new OllamaClient(config.Model, config.OllamaUrl);
        List<string> models;
        try
        {
            models = client.ListModels();
        }
        catch (LlmException ex)
        {
            ui.Error(ex.Message);
            return false;
        }

        if (!models.Contains(config.Model))
        {
            var hardware = HardwareDetector.Detect();
            var recommended = HardwareDetector.RecommendModel(hardware);
            ui.Warn($"Configured model is not installed: {config.Model}");

            var fallback = models.Contains(recommended.Name)
                ? recommended.Name
                : models.FirstOrDefault(name => name.Contains("coder", StringComparison.OrdinalIgnoreCase))
                  ?? models.FirstOrDefault();

            if (fallback is null &&
                (interactive || assumeYes) &&
                (assumeYes || ui.Confirm(
                    $"Download {recommended.Name} now? ({recommended.Params}, ~{recommended.DownloadGb} GB)")))
            {
                if (Bootstrap.PullModel(recommended.Name, config.OllamaUrl, ui))
                {
                    try { models = client.ListModels(); }
                    catch (LlmException) { /* keep the old list */ }
                    fallback = models.Contains(recommended.Name)
                        ? recommended.Name
                        : models.FirstOrDefault();
                }
            }

            if (fallback is null)
            {
                ui.Error($"No model is installed. Run `scriptgpt setup` or: ollama pull {recommended.Name}");
                return false;
            }

            config.Model = fallback;
            ui.Info($"Using installed model: {fallback}");
        }
        else
        {
            ui.Success($"Model ready: {config.Model}");
        }

        var warning = HardwareDetector.FitWarning(HardwareDetector.Detect(), config.Model, suggestUpgrade: false);
        if (warning is not null)
            ui.Warn(warning);
        return true;
    }

    private static (OllamaClient Llm, Agent Agent) BuildRuntime(
        Config config,
        Ui ui,
        string workdir,
        PermissionPolicy policy,
        AuditLog audit)
    {
        var llm = new OllamaClient(config.Model, config.OllamaUrl, config.Temperature, config.NumCtx);
        var registry = ToolSetup.BuildRegistry(workdir, config.BrowserHeadless);
        var agent = new Agent(
            llm,
            registry,
            ui,
            config.MaxSteps,
            ThinkingLevels.AdjustRounds(config.MaxReviewRounds, config.ThinkingLevel),
            config.AutoApprove,
            policy: policy,
            audit: audit,
            projectInstructions: ProjectInstructions.Load(workdir),
            reasoningGuidance: ThinkingLevels.Guidance(config.ThinkingLevel));
        return (llm, agent);
    }

    private static int Launch(Config config, Ui ui, string workdir, bool assumeYes)
    {
        ui.Panel("ScriptGPT launcher", "Checking Ollama and the model before starting the app.");
        if (!EnsureReady(config, ui, interactive: true, assumeYes))
        {
            ui.Info("Press enter to close...");
            Console.ReadLine();
            return 1;
        }

        ui.Info("Checking SSH...");
        SshSetup.EnsureBasics(ui);
        if (config.VoiceEnabled && Voice.Detect(config).Speaker is null)
        {
            ui.Info("No text-to-speech engine found; installing one...");
            VoiceSetup.EnsureTextToSpeech(config, ui, assumeYes);
        }

        if (config.AutoUpdate)
        {
            var update = Updater.CheckAndInstall(progress: ui.Info);
            if (update.Installed || update.UpdateAvailable)
                ui.Info(update.Message);
        }

        ui.Success("Everything is ready. Opening ScriptGPT...");
        ui.Info(BackgroundJobs.Summary());
        Thread.Sleep(300);
        if (!Console.IsOutputRedirected)
        {
            try { Console.Clear(); } catch (IOException) { /* ignore */ }
        }

        var permissions = PermissionsStore.Load();
        var policy = new PermissionPolicy(permissions, workdir);
        var audit = new AuditLog();
        var (llm, agent) = BuildRuntime(config, ui, workdir, policy, audit);
        return Repl(config, ui, agent, llm, permissions, audit, workdir);
    }

    private static int Worker(Config config, string jobId)
    {
        var job = BackgroundJobs.Load(jobId);
        if (job is null)
        {
            Console.Error.WriteLine($"Unknown background job: {jobId}");
            return 1;
        }

        var ui = new FileAgentUi(BackgroundJobs.LogPath(jobId));
        try
        {
            EditorIntegration.Configure(config.OpenEditorOnWrite);
            var policy = new PermissionPolicy(PermissionsStore.Load(), job.Workdir);
            var llm = new OllamaClient(job.Model, config.OllamaUrl, config.Temperature, config.NumCtx);
            var registry = ToolSetup.BuildRegistry(job.Workdir, config.BrowserHeadless);
            var agent = new Agent(
                llm,
                registry,
                ui,
                config.MaxSteps,
                ThinkingLevels.AdjustRounds(config.MaxReviewRounds, config.ThinkingLevel),
                job.AssumeYes,
                policy: policy,
                audit: new AuditLog(),
                projectInstructions: ProjectInstructions.Load(job.Workdir),
                reasoningGuidance: ThinkingLevels.Guidance(config.ThinkingLevel));
            var answer = agent.Run(job.Task);
            job.FinalAnswer = answer;
            job.Status = "done";
            job.FinishedAt = DateTimeOffset.Now.ToString("o");
            ui.Final(answer);
        }
        catch (Exception ex)
        {
            job.Status = "error";
            job.Error = ex.Message;
            job.FinishedAt = DateTimeOffset.Now.ToString("o");
            ui.Error(ex.Message);
        }
        BackgroundJobs.Save(job);
        return job.Status == "done" ? 0 : 1;
    }

    private static int Repl(
        Config config,
        Ui ui,
        Agent agent,
        OllamaClient llm,
        Permissions permissions,
        AuditLog audit,
        string workdir)
    {
        ui.Banner(config.Model, workdir, permissions.Profile);
        while (true)
        {
            ui.Prompt();
            string? line;
            try
            {
                line = Console.ReadLine();
            }
            catch (IOException)
            {
                line = null;
            }
            if (line is null)
            {
                ui.Info("bye");
                return 0;
            }

            line = line.Trim();
            if (line.Length == 0)
                continue;

            switch (line)
            {
                case "/exit":
                case "/quit":
                case "exit":
                case "quit":
                    ui.Info("bye");
                    return 0;
                case "/help":
                    ui.Panel(
                        "Commands",
                        "/help          show this help\n" +
                        "/models        list installed Ollama models\n" +
                        "/model <name>  switch model for this session\n" +
                        "/permissions   show the active permission policy\n" +
                        "/audit         show recent tool calls\n" +
                        "/manage        update, repair or delete the app\n" +
                        "/bg <task>     run a task in the background\n" +
                        "/jobs          list background jobs\n" +
                        "/voice         voice chat (wake word starts a new chat)\n" +
                        "/voice-debug   microphone and speech tool status\n" +
                        "/debug /ssh-debug /test /review /security /optimize /explain /install /scan   AI task commands\n" +
                        "/clear         clear the screen\n" +
                        "/exit          quit",
                        ConsoleColor.Cyan);
                    continue;
                case "/models":
                    try
                    {
                        var modelList = string.Join(", ", llm.ListModels());
                        ui.Info(modelList.Length > 0 ? modelList : "no models installed");
                    }
                    catch (LlmException ex) { ui.Error(ex.Message); }
                    continue;
                case "/clear":
                    try { Console.Clear(); } catch (IOException) { /* redirected output */ }
                    continue;
                case "/permissions":
                    ui.Panel("Permissions", permissions.Summary());
                    ui.Info($"Permissions file: {PermissionsStore.Path}");
                    continue;
                case "/manage":
                    Manage(ui);
                    continue;
                case "/jobs":
                    ui.Panel("Background jobs", BackgroundJobs.FormatList());
                    continue;
                case "/voice-debug":
                    ui.Panel("Voice", Voice.Detect(config).Details);
                    continue;
                case "/voice":
                    if (!config.VoiceEnabled)
                    {
                        ui.Warn("Voice chat is turned off. Enable it in the companion app (Voice → Voice chat).");
                        continue;
                    }
                    Voice.RunSession(
                        config,
                        message => ui.Info(message),
                        prompt =>
                        {
                            var answer = agent.Run(prompt);
                            ui.Final(answer);
                            return answer;
                        });
                    continue;
                case "/audit":
                {
                    var entries = audit.Tail(10);
                    if (entries.Count == 0)
                    {
                        ui.Info("No audit entries yet.");
                    }
                    else
                    {
                        foreach (var entry in entries)
                            ui.Info($"{entry.Timestamp}  {entry.Decision,-12} {entry.Tool}");
                        ui.Info($"Audit log: {audit.Path}");
                    }
                    continue;
                }
            }

            if (line.StartsWith("/bg ", StringComparison.Ordinal))
            {
                var backgroundTask = line[4..].Trim();
                if (backgroundTask.Length == 0)
                    ui.Warn("Usage: /bg <task>");
                else
                    BackgroundJobs.Start(config, workdir, backgroundTask, config.AutoApprove, ui);
                continue;
            }

            if (line.StartsWith("/model ", StringComparison.Ordinal))
            {
                llm.Model = line[7..].Trim();
                config.Model = llm.Model;
                ui.Info($"Model set to {llm.Model}");
                continue;
            }

            try
            {
                ui.Final(agent.Run(line));
            }
            catch (LlmException ex)
            {
                ui.Error(ex.Message);
            }
        }
    }

    private static int Doctor(Config config, string workdir)
    {
        var ui = new Ui();
        var hardware = HardwareDetector.Detect();
        var recommended = HardwareDetector.RecommendModel(hardware);
        ui.Panel("Hardware", HardwareDetector.Describe(hardware));
        ui.Panel(
            "Recommended model",
            $"{recommended.Name} ({recommended.Params}, ~{recommended.DownloadGb} GB){Environment.NewLine}{recommended.Note}");

        var ollama = Bootstrap.FindOllama();
        ui.Info($"Ollama binary: {ollama ?? "NOT FOUND"}");
        if (Bootstrap.ServerUp(config.OllamaUrl))
        {
            ui.Info($"Ollama server: running at {config.OllamaUrl}");
            try
            {
                var models = new OllamaClient(config.Model, config.OllamaUrl).ListModels();
                ui.Info($"Installed models: {(models.Count > 0 ? string.Join(", ", models) : "none")}");
            }
            catch (LlmException ex)
            {
                ui.Warn(ex.Message);
            }
        }
        else
        {
            ui.Warn($"Ollama server: not reachable at {config.OllamaUrl}");
        }

        ui.Info($"Configured model: {config.Model}");
        var fit = HardwareDetector.FitWarning(hardware, config.Model);
        if (fit is not null)
            ui.Warn(fit);
        else
            ui.Info("Configured model fits this hardware.");

        ui.Panel("SSH", SshSetup.StatusReport());
        ui.Info($"Browser: {BrowserSession.FindBrowser() ?? "not found - install Chrome, Edge or Chromium"}");
        var permissions = PermissionsStore.Load();
        ui.Info($"Permissions: {permissions.Profile} profile ({PermissionsStore.Path})");
        ui.Info($"Audit log: {Path.Combine(ConfigStore.ConfigDir, "audit.jsonl")}");
        ui.Info($"Config file: {ConfigStore.ConfigPath}");
        ui.Info($"Working directory: {workdir}");
        ui.Info($".NET runtime: {RuntimeInformation.FrameworkDescription}");
        return 0;
    }

    private static void AutoInstall(Ui ui)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SCRIPTGPT_NO_AUTOINSTALL")))
            return;
        try
        {
            var installation = Installation.Current();
            var needsShortcuts =
                !File.Exists(installation.LauncherPath) ||
                (!OperatingSystem.IsWindows() && !File.Exists(installation.DesktopEntryPath));
            if (needsShortcuts)
            {
                ui.Info("Installing ScriptGPT launchers...");
                ui.Info(installation.Repair());
            }
            EditorIntegration.EnsureExtension(ui, force: false);
        }
        catch (Exception ex)
        {
            ui.Warn("Automatic install skipped: " + ex.Message);
        }
    }

    private static int Manage(Ui ui)
    {
        var installation = Installation.Current();
        while (true)
        {
            ui.Panel(
                "ScriptGPT management",
                $"install: {installation.InstallDir}{Environment.NewLine}" +
                $"config:  {installation.ConfigDir}{Environment.NewLine}{Environment.NewLine}" +
                $"1) Update{Environment.NewLine}" +
                $"2) Repair / patch{Environment.NewLine}" +
                $"3) Delete{Environment.NewLine}" +
                $"0) Exit");
            Console.Write("choice> ");
            var choice = Console.ReadLine()?.Trim();
            switch (choice)
            {
                case "1":
                    ui.Info(installation.Update());
                    break;
                case "2":
                    ui.Info(installation.Repair());
                    break;
                case "3":
                    if (!ui.Confirm("Delete the ScriptGPT installation?"))
                        break;
                    var purge = ui.Confirm("Also delete settings and permissions?");
                    ui.Info(installation.Delete(purge));
                    return 0;
                case "0":
                case null:
                    return 0;
            }
        }
    }

    private static int WebDebug(Ui ui, string url, bool headless)
    {
        var fetch = WebTools.Build().First(tool => tool.Name == "web_fetch");
        using (var document = JsonDocument.Parse(JsonSerializer.Serialize(new { url, max_chars = 1200 })))
        {
            ui.Info("--- web_fetch ---");
            try
            {
                var text = fetch.Run(new ToolArgs(document.RootElement.Clone()));
                ui.Info(text.Length > 1600 ? text[..1600] + "..." : text);
            }
            catch (Exception ex)
            {
                ui.Warn("web_fetch failed: " + ex.Message);
            }
        }

        var session = new BrowserSession(headless: headless);
        try
        {
            ui.Info("--- browser control ---");
            ui.Info(session.Open(url));
            ui.Info(session.Snapshot(1000));
            var screenshot = Path.Combine(Path.GetTempPath(), "scriptgpt-web-debug.png");
            ui.Info(session.Screenshot(screenshot, Path.GetTempPath()));
            ui.Success("Web access and browser control are working.");
            return 0;
        }
        catch (Exception ex)
        {
            ui.Error("Browser control failed: " + ex.Message);
            return 1;
        }
        finally
        {
            session.Close();
        }
    }

    private static int BrowserCheck(Ui ui)    {
        var browser = BrowserSession.FindBrowser();
        if (browser is null)
        {
            ui.Error("No Chrome, Edge, Brave or Chromium browser was found.");
            ui.Info("Install one (for example from https://www.google.com/chrome/) and run this again.");
            return 1;
        }
        ui.Info($"Found browser: {browser}");
        ui.Info("No download is needed - ScriptGPT drives this browser through the DevTools protocol.");
        return 0;
    }

    private static string NormalizeUrl(string value)
    {
        value = value.Trim().TrimEnd('/');
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            value = "http://" + value;
        return value;
    }

    private static int Usage(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine();
        Console.Error.WriteLine(HelpText);
        return 2;
    }

    private static string Version() =>
        typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
}
