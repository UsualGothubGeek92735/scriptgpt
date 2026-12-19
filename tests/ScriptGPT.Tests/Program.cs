using System.Text.Json;
using ScriptGPT;

var tests = new List<(string Name, Action Body)>
{
    ("protocol parses a tool action", () =>
    {
        var action = Protocol.ParseAction("""{"thought":"run","tool":"run_shell","args":{"command":"ls"}}""");
        Assert(action is not null, "action should parse");
        Assert(action!.Tool == "run_shell", "tool name");
        Assert(action.Args.GetProperty("command").GetString() == "ls", "args");
    }),
    ("protocol parses a final action", () =>
    {
        var action = Protocol.ParseAction("""{"final":"all good"}""");
        Assert(action?.Final == "all good", "final text");
    }),
    ("protocol handles fenced JSON", () =>
    {
        var action = Protocol.ParseAction("Here:\n```json\n{\"tool\":\"web_search\",\"args\":{\"query\":\"x\"}}\n```");
        Assert(action?.Tool == "web_search", "fenced tool");
    }),
    ("protocol handles action object variant", () =>
    {
        var action = Protocol.ParseAction("""{"action":{"name":"ssh_exec","arguments":{"host":"box","command":"uptime"}}}""");
        Assert(action?.Tool == "ssh_exec", "nested tool");
        Assert(action!.Args.GetProperty("host").GetString() == "box", "nested args");
    }),
    ("protocol rejects invalid output", () =>
    {
        Assert(Protocol.ParseAction("I will just do it.") is null, "plain prose is invalid");
    }),
    ("protocol converts a final tool-shaped reply", () =>
    {
        var action = Protocol.ParseAction("""{"tool":"final","args":{"message":"done"}}""");
        Assert(action?.Final == "done", "final tool becomes a final answer");
    }),
    ("agent runs a tool then reviews until clean", () =>
    {
        var seen = new List<string>();
        var llm = new FakeLlm(new[]
        {
            """{"tool":"echo","args":{"text":"hello"}}""",
            """{"final":"draft answer"}""",
            """{"issues":["missing detail"],"revised_draft":"better answer"}""",
            """{"issues":[]}""",
        });
        var registry = new ToolRegistry();
        registry.Add(new Tool(
            "echo",
            "Echo text.",
            new Dictionary<string, string> { ["text"] = "str" },
            args => { var text = args.RequireString("text"); seen.Add(text); return "echo: " + text; }));
        var ui = new FakeUi();
        var agent = new Agent(llm, registry, ui, maxReviewRounds: 3);
        var result = agent.Run("say hello");
        Assert(seen.SequenceEqual(new[] { "hello" }), "tool was called");
        Assert(result == "better answer", "final answer was revised");
        Assert(ui.Issues.Count == 1, "one review round with issues");
    }),
    ("agent stops at the review limit", () =>
    {
        var draft = new string('d', 450);
        var llm = new FakeLlm(new[]
        {
            "{\"final\":\"" + draft + "\"}",
            "{\"issues\":[\"the answer is missing the requested detail\"],\"revised_draft\":\"" + draft + " a\"}",
            "{\"issues\":[\"the answer still has the wrong number\"],\"revised_draft\":\"" + draft + " b\"}",
            "final cleaned answer",
        });
        var agent = new Agent(llm, new ToolRegistry(), new FakeUi(), maxReviewRounds: 2);
        var result = agent.Run("implement this in code");
        Assert(result.StartsWith("final cleaned answer"), "final cleanup runs after the cap");
        Assert(result.Contains("self-review did not fully pass"), "unverified answer is labelled");
    }),
    ("simple replies skip self-review", () =>
    {
        var llm = new FakeLlm(new[] { """{"final":"Hello! How can I help?"}""" });
        var agent = new Agent(llm, new ToolRegistry(), new FakeUi());
        var result = agent.Run("hi");
        Assert(result == "Hello! How can I help?", "answer returned");
        Assert(llm.Calls.Count == 1, "no review call for a trivial reply");
    }),
    ("zero max steps means unlimited", () =>
    {
        var registry = new ToolRegistry();
        var calls = 0;
        registry.Add(new Tool(
            "tick",
            "Count.",
            new Dictionary<string, string>(),
            _ =>
            {
                calls++;
                return "ok";
            }));
        var llm = new FakeLlm(new[]
        {
            """{"tool":"tick","args":{"n":1}}""",
            """{"tool":"tick","args":{"n":2}}""",
            """{"tool":"tick","args":{"n":3}}""",
            """{"final":"finished"}""",
            """{"issues":[]}""",
        });
        var agent = new Agent(llm, registry, new FakeUi(), maxSteps: 0);
        var result = agent.Run("write code for this");
        Assert(result == "finished", "finished without a step cap");
        Assert(calls == 3, "all steps ran");
    }),
    ("conversation and coding modes", () =>
    {
        Assert(Agent.ModeFor("tell me a joke") == "conversation", "chat is conversation");
        Assert(Agent.ModeFor("what is a file?") == "conversation", "general question is conversation");
        Assert(Agent.ModeFor("write a python script") == "coding", "script request is coding");
        Assert(Agent.ModeFor("implement this feature") == "coding", "implementation is coding");
    }),
    ("thinking levels adjust review depth", () =>
    {
        Assert(ThinkingLevels.Resolve("high").Name == "high", "resolved");
        Assert(ThinkingLevels.Resolve("unknown").Name == "normal", "defaults to normal");
        Assert(ThinkingLevels.AdjustRounds(4, "quick") == 2, "quick reduces rounds");
        Assert(ThinkingLevels.AdjustRounds(4, "max") == 8, "max increases rounds");
        Assert(ThinkingLevels.AdjustRounds(0, "quick") == 0, "never negative");
        Assert(ThinkingLevels.Guidance("normal").Length > 0, "guidance present");
    }),
    ("vague review issues are ignored", () =>
    {
        var draft = new string('d', 450);
        var llm = new FakeLlm(new[]
        {
            "{\"final\":\"" + draft + "\"}",
            "{\"issues\":[\"concrete problem\"]}",
        });
        var agent = new Agent(llm, new ToolRegistry(), new FakeUi());
        var result = agent.Run("write code for this");
        Assert(result == draft, "draft kept");
        Assert(llm.Calls.Count == 2, "no extra review round");
    }),
    ("non-issues are ignored", () =>
    {
        var draft = new string('d', 450);
        var llm = new FakeLlm(new[]
        {
            "{\"final\":\"" + draft + "\"}",
            "{\"issues\":[\"the command ran\"],\"revised_draft\":\"" + draft + " x\"}",
        });
        var agent = new Agent(llm, new ToolRegistry(), new FakeUi());
        var result = agent.Run("write code for this");
        Assert(result == draft, "draft kept instead of a cosmetic rewrite");
    }),
    ("update check throttle", () =>
    {
        var now = DateTimeOffset.UtcNow;
        Assert(!Updater.IsCheckDue(now.AddMinutes(-10), now, TimeSpan.FromHours(1)), "recent check is skipped");
        Assert(Updater.IsCheckDue(now.AddHours(-2), now, TimeSpan.FromHours(1)), "old check runs");
    }),
    ("first run marker", () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "scriptgpt-firstrun-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR", directory);
        try
        {
            Assert(!FirstRunSetup.IsComplete, "not complete initially");
            Directory.CreateDirectory(directory);
            File.WriteAllText(FirstRunSetup.MarkerPath, "{}");
            Assert(FirstRunSetup.IsComplete, "complete after marker");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR", previous);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }),
    ("self-test sees working SSH (manual)", () =>
    {
        if (Environment.GetEnvironmentVariable("SCRIPTGPT_SSH_TEST") != "1")
            return;
        Assert(SelfTest.SshWorks(), "ssh localhost works");
    }),
    ("github tools see the signed-in account (manual)", () =>
    {
        if (Environment.GetEnvironmentVariable("SCRIPTGPT_GITHUB_TEST") != "1")
            return;
        var tool = GitHubTools.Build().First(t => t.Name == "github_status");
        var output = tool.Run(new ToolArgs(Json(new { })));
        Assert(output.Contains("login:", StringComparison.OrdinalIgnoreCase), "login line present");
    }),
    ("environment scan reports the OS", () =>
    {
        var tool = EnvironmentTools.Build(Path.GetTempPath()).First(t => t.Name == "scan_environment");
        var output = tool.Run(new ToolArgs(Json(new { })));
        Assert(output.Contains("OS:"), "os line present");
        Assert(output.Contains("ScriptGPT:"), "own version present");
        Assert(output.Contains("ollama:"), "ollama probe present");
        Assert(output.Contains("Package managers:"), "package manager section present");
    }),
    ("shell selection runs commands", () =>
    {
        var tool = ShellTools.Build(Path.GetTempPath()).First();
        if (OperatingSystem.IsWindows())
        {
            var cmd = tool.Run(new ToolArgs(Json(new { command = "echo hello", shell = "cmd" })));
            Assert(cmd.Contains("hello"), "cmd output");
        }
        else
        {
            var sh = tool.Run(new ToolArgs(Json(new { command = "echo hello", shell = "sh" })));
            Assert(sh.Contains("hello"), "sh output");
            var bash = tool.Run(new ToolArgs(Json(new { command = "echo bash-ok", shell = "bash" })));
            Assert(bash.Contains("bash-ok"), "bash output");
        }
    }),
    ("risk analysis covers Windows commands", () =>
    {
        Assert(CommandRisk.IsRisky("Remove-Item C:\\temp -Recurse"), "Remove-Item is risky");
        Assert(CommandRisk.RequiresAdmin("Start-Process powershell -Verb RunAs"), "RunAs needs admin");
        Assert(CommandRisk.RequiresAdmin("sudo apt-get install git"), "sudo needs admin");
        Assert(!CommandRisk.RequiresAdmin("echo hello"), "plain command needs no admin");
    }),
    ("slash commands expand into tasks", () =>
    {
        var debug = SlashCommands.Expand("/debug file paths");
        Assert(debug.Contains("Debug this project"), "debug prompt");
        Assert(debug.Contains("file paths"), "focus preserved");
        var ssh = SlashCommands.Expand("/ssh-debug box");
        Assert(ssh.Contains("ssh_status"), "ssh debug uses ssh_status");
        Assert(ssh.Contains("box"), "host preserved");
        Assert(SlashCommands.Expand("/exit") == "/exit", "unknown commands pass through");
    }),
    ("wake word matching", () =>
    {
        Assert(Voice.ContainsWakeWord("hey script gpt, write a poem", "ScriptGPT"), "spaced wake word");
        Assert(Voice.ContainsWakeWord("Hey Friday what's up", "Friday"), "custom wake word");
        Assert(!Voice.ContainsWakeWord("hello there", "ScriptGPT"), "no false match");
        Assert(Voice.StripWakeWord("hey script gpt write a poem", "ScriptGPT") == "write a poem", "wake word stripped");
    }),
    ("hex transcript parsing", () =>
    {
        Assert(Voice.ExtractTranscript("hello world") == "hello world", "plain text");
        Assert(Voice.ExtractTranscript("""{"transcript":"hi there"}""") == "hi there", "json transcript");
    }),
    ("voice setup plans cover each OS", () =>
    {
        var linux = VoiceSetup.PlanFor("linux");
        Assert(linux.Any(s => s.Kind == VoiceInstallKind.LinuxPackage && s.Target == "alsa-utils"), "linux recorder");
        Assert(linux.Any(s => s.Kind == VoiceInstallKind.Hex), "linux speech-to-text");
        var macos = VoiceSetup.PlanFor("macos");
        Assert(macos.Any(s => s.Kind == VoiceInstallKind.Brew && s.Target == "sox"), "mac recorder");
        Assert(macos.Any(s => s.Kind == VoiceInstallKind.BrewCask), "mac hex");
        var windows = VoiceSetup.PlanFor("windows");
        Assert(windows.Any(s => s.Kind == VoiceInstallKind.Winget && s.Target == "Gyan.FFmpeg"), "windows recorder");
        Assert(windows.Any(s => s.Kind == VoiceInstallKind.Hex), "windows speech-to-text");
    }),
    ("ai cursor has a session colour", () =>
    {
        Assert(AiCursor.Color.StartsWith('#') && AiCursor.Color.Length == 7, "hex colour");
        Assert(AiCursor.Markup("hi").Contains(AiCursor.Color), "markup uses the colour");
    }),
    ("screen info reports the display", () =>
    {
        if (Environment.GetEnvironmentVariable("DISPLAY") is null)
            return;
        var tool = ScreenTools.Build().First(t => t.Name == "screen_info");
        var output = tool.Run(new ToolArgs(Json(new { })));
        Assert(output.Contains("screen:"), "screen size present");
    }),
    ("browser cursor and click (manual)", () =>
    {
        if (Environment.GetEnvironmentVariable("SCRIPTGPT_BROWSER_TEST") != "1")
            return;
        var session = new BrowserSession(headless: false);
        try
        {
            var html = "<button id=\"b\" onclick=\"document.body.innerText='clicked'\">Click</button>";
            session.Open("data:text/html," + Uri.EscapeDataString(html));
            session.Click("#b");
            Thread.Sleep(300);
            Assert(session.Snapshot(500).Contains("clicked"), "the click worked");
        }
        finally
        {
            session.Close();
        }
    }),
    ("install tool detects an existing tool", () =>
    {
        var tool = EnvironmentTools.Build(Path.GetTempPath()).First(t => t.Name == "install_tool");
        var output = tool.Run(new ToolArgs(Json(new { tool = "dotnet" })));
        Assert(output.Contains("already installed"), "dotnet is present for the test run");
    }),
    ("hardware recommendation for 8 GB GPU", () =>
    {
        var hw = new Hardware("Linux", "x86_64", "CPU", 8, 32, Gpu: "GPU", VramGb: 8);
        Assert(HardwareDetector.RecommendModel(hw).Name == "qwen2.5-coder:7b", "7b for 8 GB VRAM");
    }),
    ("hardware recommendation for 64 GB unified memory", () =>
    {
        var hw = new Hardware("macOS", "arm64", "Apple M4", 12, 64, Gpu: "Metal", UnifiedMemory: true);
        Assert(HardwareDetector.RecommendModel(hw).Name == "qwen2.5-coder:32b", "32b for 64 GB unified");
    }),
    ("hardware recommendation for small CPU-only machine", () =>
    {
        var hw = new Hardware("Linux", "x86_64", "CPU", 4, 8);
        Assert(HardwareDetector.RecommendModel(hw).Name == "qwen2.5-coder:3b", "3b for 8 GB CPU-only");
    }),
    ("file tools write, read and edit", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "scriptgpt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var tools = FileTools.Build(root).ToDictionary(tool => tool.Name);
            Invoke(tools["write_file"], new { path = "src/a.txt", content = "hello" });
            var content = Invoke(tools["read_file"], new { path = "src/a.txt" });
            Assert(content.Contains("hello"), "read content");
            Invoke(tools["edit_file"], new { path = "src/a.txt", old = "hello", @new = "bye" });
            Assert(File.ReadAllText(Path.Combine(root, "src", "a.txt")) == "bye", "edited content");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }),
    ("permissions deny sensitive paths", () =>
    {
        var workdir = Path.GetTempPath();
        var secret = Path.Combine(workdir, "secret-" + Guid.NewGuid().ToString("N"));
        var permissions = new Permissions();
        permissions.DeniedPaths.Add(secret);
        var policy = new PermissionPolicy(permissions, workdir);
        var tool = FileTools.Build(workdir).First(t => t.Name == "read_file");
        var decision = policy.Evaluate(tool, Json(new { path = Path.Combine(secret, "key.txt") }));
        Assert(decision.Decision == PermissionDecision.Deny, "sensitive path denied");
    }),
    ("permissions enforce allowed paths", () =>
    {
        var workdir = Path.Combine(Path.GetTempPath(), "scriptgpt-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workdir);
        try
        {
            var permissions = new Permissions();
            permissions.AllowedPaths.Add(workdir);
            var policy = new PermissionPolicy(permissions, workdir);
            var tool = FileTools.Build(workdir).First(t => t.Name == "write_file");
            var inside = policy.Evaluate(tool, Json(new { path = Path.Combine(workdir, "a.txt"), content = "x" }));
            Assert(inside.Decision == PermissionDecision.Allow, "inside allowed");
            var outside = policy.Evaluate(tool, Json(new { path = "/etc/passwd", content = "x" }));
            Assert(outside.Decision == PermissionDecision.Deny, "outside denied");
        }
        finally
        {
            Directory.Delete(workdir, recursive: true);
        }
    }),
    ("permissions read-only mode", () =>
    {
        var permissions = new Permissions { ReadOnly = true };
        var policy = new PermissionPolicy(permissions, Path.GetTempPath());
        var tools = FileTools.Build(Path.GetTempPath()).ToDictionary(t => t.Name);
        Assert(policy.Evaluate(tools["read_file"], Json(new { path = "any.txt" })).Decision != PermissionDecision.Deny, "reads allowed");
        Assert(policy.Evaluate(tools["write_file"], Json(new { path = "any.txt", content = "x" })).Decision == PermissionDecision.Deny, "writes denied");
    }),
    ("permissions block dangerous commands", () =>
    {
        var policy = new PermissionPolicy(new Permissions(), Path.GetTempPath());
        var tool = ShellTools.Build(Path.GetTempPath()).First();
        Assert(policy.Evaluate(tool, Json(new { command = "rm -rf /" })).Decision == PermissionDecision.Deny, "rm -rf / blocked");
        Assert(policy.Evaluate(tool, Json(new { command = "echo hello" })).Decision == PermissionDecision.Allow, "normal command is allowed");
        Assert(policy.Evaluate(tool, Json(new { command = "rm build/output.txt" })).Decision == PermissionDecision.Confirm, "risky command confirms");
    }),
    ("permissions ssh host allowlist", () =>
    {
        var permissions = new Permissions();
        permissions.AllowedSshHosts.Add("*.example.com");
        var policy = new PermissionPolicy(permissions, Path.GetTempPath());
        var tool = SshTools.Build(Path.GetTempPath()).First(t => t.Name == "ssh_exec");
        Assert(policy.Evaluate(tool, Json(new { host = "box.example.com", command = "uptime" })).Decision != PermissionDecision.Deny, "allowed host");
        Assert(policy.Evaluate(tool, Json(new { host = "evil.test", command = "uptime" })).Decision == PermissionDecision.Deny, "blocked host");
    }),
    ("permissions disable network", () =>
    {
        var permissions = new Permissions { Network = false };
        var policy = new PermissionPolicy(permissions, Path.GetTempPath());
        var tool = WebTools.Build().First(t => t.Name == "web_search");
        Assert(policy.Evaluate(tool, Json(new { query = "x" })).Decision == PermissionDecision.Deny, "network disabled");
    }),
    ("permissions No Admin blocks elevated actions", () =>
    {
        var permissions = new Permissions { AllowAdmin = false };
        var policy = new PermissionPolicy(permissions, Path.GetTempPath());
        var shell = ShellTools.Build(Path.GetTempPath()).First();
        Assert(policy.Evaluate(shell, Json(new { command = "sudo apt-get install -y git" })).Decision == PermissionDecision.Deny, "sudo blocked");
        Assert(policy.Evaluate(shell, Json(new { command = "systemctl restart ssh" })).Decision == PermissionDecision.Deny, "service change blocked");
        Assert(policy.Evaluate(shell, Json(new { command = "echo hi" })).Decision == PermissionDecision.Allow, "normal command allowed");
        var installer = EnvironmentTools.Build(Path.GetTempPath()).First(t => t.Name == "install_tool");
        Assert(policy.Evaluate(installer, Json(new { tool = "git" })).Decision == PermissionDecision.Deny, "installer blocked");
    }),
    ("permissions offline mode blocks network and installs", () =>
    {
        var permissions = new Permissions { OfflineMode = true };
        var policy = new PermissionPolicy(permissions, Path.GetTempPath());
        var web = WebTools.Build().First(t => t.Name == "web_search");
        Assert(policy.Evaluate(web, Json(new { query = "x" })).Decision == PermissionDecision.Deny, "web blocked");
        var browser = BrowserTools.Build(new BrowserSession(headless: true), Path.GetTempPath()).First(t => t.Name == "browser_open");
        Assert(policy.Evaluate(browser, Json(new { url = "https://example.com" })).Decision == PermissionDecision.Deny, "browser blocked");
        var installer = EnvironmentTools.Build(Path.GetTempPath()).First(t => t.Name == "install_tool");
        Assert(policy.Evaluate(installer, Json(new { tool = "git" })).Decision == PermissionDecision.Deny, "installer blocked");
        var github = GitHubTools.Build().First(t => t.Name == "github_status");
        Assert(policy.Evaluate(github, Json(new { })).Decision == PermissionDecision.Deny, "github blocked offline");
        var shell = ShellTools.Build(Path.GetTempPath()).First();
        Assert(policy.Evaluate(shell, Json(new { command = "echo hi" })).Decision == PermissionDecision.Allow, "local shell still works");
    }),
    ("network safety guard blocks mutations", () =>
    {
        foreach (var command in new[]
                 {
                     "ip link set eth0 down",
                     "nmcli connection down wifi",
                     "sudo iptables -F",
                     "netplan apply",
                     "netsh interface ip reset",
                     "systemctl restart NetworkManager",
                 })
            Assert(NetworkGuard.CommandReason(command) is not null, command + " blocked");
        Assert(NetworkGuard.CommandReason("ip addr show") is null, "read-only ip is allowed");
        Assert(NetworkGuard.CommandReason("echo hello") is null, "normal command is allowed");
        Assert(NetworkGuard.PathReason("/etc/netplan/01.yaml") is not null, "netplan path protected");
        Assert(NetworkGuard.PathReason("/tmp/x.txt") is null, "normal path allowed");
    }),
    ("permissions cannot bypass the network guard", () =>
    {
        var permissions = new Permissions { AutoApproveDangerous = true };
        permissions.DeniedPaths.Clear();
        permissions.AllowedPaths.Add("/");
        var policy = new PermissionPolicy(permissions, Path.GetTempPath());
        var shell = ShellTools.Build(Path.GetTempPath()).First();
        Assert(
            policy.Evaluate(shell, Json(new { command = "sudo ip link set eth0 down" })).Decision
            == PermissionDecision.Deny,
            "network command denied");
        var write = FileTools.Build(Path.GetTempPath()).First(tool => tool.Name == "write_file");
        Assert(
            policy.Evaluate(write, Json(new { path = "/etc/resolv.conf", content = "x" })).Decision
            == PermissionDecision.Deny,
            "network config denied");
    }),
    ("audit log writes and reads entries", () =>
    {
        var path = Path.Combine(Path.GetTempPath(), "scriptgpt-audit-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var log = new AuditLog(path);
            log.Record("read_file", Json(new { path = "a.txt" }), "content", "Allow");
            log.Record("run_shell", Json(new { command = "ls" }), "ok", "Confirmed");
            var entries = log.Tail(10);
            Assert(entries.Count == 2, "two entries");
            Assert(entries[1].Tool == "run_shell", "order preserved");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }),
    ("embedded desktop resources exist", () =>
    {
        var names = typeof(DesktopHost).Assembly.GetManifestResourceNames();
        Assert(names.Contains("ScriptGPT.wwwroot.index.html"), "desktop UI embedded");
        Assert(names.Contains("ScriptGPT.updater.py"), "updater script embedded");
    }),
    ("agent includes chat history", () =>
    {
        var llm = new FakeLlm(new[] { """{"final":"ok"}""", """{"issues":[]}""" });
        var agent = new Agent(llm, new ToolRegistry(), new FakeUi());
        agent.Run("next", new[] { new ChatMessage("user", "first"), new ChatMessage("assistant", "reply") });
        var sent = llm.Calls[0];
        Assert(sent.Any(m => m.Role == "user" && m.Content == "first"), "history user message included");
        Assert(sent.Any(m => m.Role == "assistant" && m.Content == "reply"), "history assistant message included");
    }),
    ("chat store round-trip", () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "scriptgpt-chats-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR", directory);
        try
        {
            var chat = ChatStore.Create();
            chat.Title = "Test chat";
            chat.Messages.Add(new ChatMessageRecord { Role = "user", Text = "hello" });
            ChatStore.Save(chat);
            var loaded = ChatStore.LoadAll();
            Assert(loaded.Count == 1, "one chat loaded");
            Assert(loaded[0].Title == "Test chat", "title persisted");
            Assert(loaded[0].Messages[0].Text == "hello", "message persisted");
            ChatStore.Delete(chat.Id);
            Assert(ChatStore.LoadAll().Count == 0, "chat deleted");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR", previous);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }),
    ("agent honors cancellation", () =>
    {
        var llm = new FakeLlm(new[] { """{"final":"never"}""" });
        var agent = new Agent(llm, new ToolRegistry(), new FakeUi());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            agent.Run("task", cancellation: cancellation.Token);
            Assert(false, "cancellation should throw");
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }
    }),
    ("agent streams model chunks", () =>
    {
        var llm = new FakeLlm(new[] { """{"final":"streamed"}""", """{"issues":[]}""" });
        var ui = new FakeUi();
        var agent = new Agent(llm, new ToolRegistry(), ui);
        var result = agent.Run("task");
        Assert(result == "streamed", "final answer");
        Assert(ui.Streamed.Count > 0 && ui.Streamed[0].Contains("streamed"), "chunks forwarded");
    }),
    ("agent repairs a failed tool before finishing", () =>
    {
        var registry = new ToolRegistry();
        var attempts = 0;
        registry.Add(new Tool(
            "flaky",
            "Fails once.",
            new Dictionary<string, string>(),
            _ =>
            {
                attempts++;
                if (attempts == 1)
                    throw new ToolException("boom");
                return "fixed";
            }));
        var llm = new FakeLlm(new[]
        {
            """{"tool":"flaky","args":{}}""",
            """{"final":"done"}""",
            """{"tool":"flaky","args":{}}""",
            """{"final":"done"}""",
            """{"issues":[]}""",
        });
        var ui = new FakeUi();
        var agent = new Agent(llm, registry, ui);
        var result = agent.Run("task");
        Assert(result == "done", "final answer returned");
        Assert(attempts == 2, "tool retried");
        Assert(ui.Warnings.Any(w => w.Contains("last tool")), "repair was requested");
    }),
    ("typing dots pulse smoothly and vary by seed", () =>
    {
        var first = GtkDesktopHost.TypingMarkup(0, seed: 1);
        var later = GtkDesktopHost.TypingMarkup(4, seed: 1);
        var otherSeed = GtkDesktopHost.TypingMarkup(0, seed: 2);
        Assert(first.Count(character => character == '●') == 3, "three dots");
        Assert(first.Contains("alpha="), "alpha animation");
        Assert(first != later, "frames differ");
        Assert(first != otherSeed, "seeds differ");
        Assert(first == GtkDesktopHost.TypingMarkup(0, seed: 1), "deterministic per seed");
        Assert(!first.Contains("alpha=\"0\""), "dots never fully disappear");
    }),
    ("protocol extracts a partial final", () =>
    {
        Assert(Protocol.PartialFinal("""{"thought":"x","final":"hel""") == "hel", "partial text");
        Assert(Protocol.PartialFinal("""{"final":"line\nnext"}""") == "line\nnext", "escapes decoded");
        Assert(Protocol.PartialFinal("""{"tool":"run_shell"}""") is null, "no final yet");
    }),
    ("chat search filters titles and messages", () =>
    {
        var first = new ChatSession
        {
            Id = "a",
            Title = "Build the app",
            Messages = { new ChatMessageRecord { Role = "user", Text = "compile it" } },
        };
        var second = new ChatSession
        {
            Id = "b",
            Title = "Other",
            Messages = { new ChatMessageRecord { Role = "assistant", Text = "hello world" } },
        };
        var chats = new[] { first, second };
        Assert(ChatStore.Filter(chats, "build").Count == 1, "title match");
        Assert(ChatStore.Filter(chats, "world").Single().Id == "b", "message match");
        Assert(ChatStore.Filter(chats, "").Count == 2, "empty returns all");
    }),
    ("chat export to markdown", () =>
    {
        var chat = new ChatSession { Title = "Demo", UpdatedAt = "now" };
        chat.Messages.Add(new ChatMessageRecord { Role = "user", Text = "hi" });
        chat.Messages.Add(new ChatMessageRecord { Role = "assistant", Text = "hello" });
        var markdown = ChatStore.ToMarkdown(chat);
        Assert(markdown.Contains("# Demo"), "title");
        Assert(markdown.Contains("## You"), "user heading");
        Assert(markdown.Contains("## ScriptGPT"), "assistant heading");
        Assert(markdown.Contains("hello"), "content");
    }),
    ("vtt transcript parsing", () =>
    {
        const string vtt = "WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nHello <b>world</b>\n\n00:00:02.000 --> 00:00:03.000\nHello <b>world</b>\n\n00:00:03.000 --> 00:00:04.000\nSecond &amp; line\n";
        var text = MediaTools.VttToText(vtt);
        Assert(text.Contains("Hello world"), "caption text");
        Assert(text.Contains("Second & line"), "html decoded");
        Assert(text.Split("Hello world").Length - 1 == 1, "duplicate removed");
    }),
    ("tic-tac-toe game flow", () =>
    {
        var tools = GameTools.Build().ToDictionary(tool => tool.Name);
        var start = tools["game_start"].Run(new ToolArgs(Json(new { game = "tic-tac-toe" })));
        Assert(start.Contains("X moves first"), "game started");
        var moves = new[]
        {
            new { move = "1", player = "X" },
            new { move = "4", player = "O" },
            new { move = "2", player = "X" },
            new { move = "5", player = "O" },
            new { move = "3", player = "X" },
        };
        var result = "";
        foreach (var move in moves)
            result = tools["game_move"].Run(new ToolArgs(Json(move)));
        Assert(result.Contains("X wins"), "X wins");
    }),
    ("2048 game flow", () =>
    {
        var tools = GameTools.Build().ToDictionary(tool => tool.Name);
        var start = tools["game_start"].Run(new ToolArgs(Json(new { game = "2048" })));
        Assert(start.Contains("Score:"), "game started");
        var result = tools["game_move"].Run(new ToolArgs(Json(new { move = "left" })));
        Assert(result.Contains("Score:"), "board returned after the move");
    }),
    ("context token estimate", () =>
    {
        var messages = new[]
        {
            new ChatMessageRecord { Role = "user", Text = new string('a', 40) },
            new ChatMessageRecord { Role = "assistant", Text = new string('b', 40) },
        };
        Assert(ChatStore.EstimateTokens(messages) == 20, "80 chars is about 20 tokens");
    }),
    ("code highlighting marks strings and comments", () =>
    {
        var code = GtkDesktopHost.HighlightCode("var x = \"hi\"; // note", "csharp");
        Assert(code.Contains("#86efac"), "string colour");
        Assert(code.Contains("#6b7280"), "comment colour");
        Assert(GtkDesktopHost.HighlightCode("x < y", "csharp").Contains("&lt;"), "escaped");
    }),
    ("plugins discover, run and toggle", () =>
    {
        if (OperatingSystem.IsWindows())
            return;
        var directory = Path.Combine(Path.GetTempPath(), "scriptgpt-plugins-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR", directory);
        try
        {
            Assert(Directory.Exists(Plugins.EnsureDirectory()), "plugin directory created");
            var pluginDirectory = Path.Combine(directory, "plugins", "hello");
            Directory.CreateDirectory(pluginDirectory);
            File.WriteAllText(Path.Combine(pluginDirectory, "plugin.json"), """
            {
              "name": "hello",
              "description": "Test plugin",
              "tools": [
                { "name": "hello_echo", "description": "Echo input", "command": ["/bin/sh", "run.sh"], "dangerous": false, "timeoutSeconds": 10 }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(pluginDirectory, "run.sh"), "cat\n");
            Assert(Plugins.Discover().Count == 1, "plugin discovered");
            Assert(Plugins.SetEnabled("hello", true), "plugin enabled");
            Assert(ConfigStore.Load().EnabledPlugins.Contains("hello"), "enabled list saved");
            var tool = Plugins.LoadEnabled().Single();
            var output = tool.Run(new ToolArgs(Json(new { name = "Ada" })));
            Assert(output.Contains("\"name\":\"Ada\""), "args reached the plugin");
            Assert(Plugins.SetEnabled("hello", false), "plugin disabled");
            Assert(!ConfigStore.Load().EnabledPlugins.Contains("hello"), "enabled list updated");
            Assert(!Plugins.LoadEnabled().Any(), "no plugin tools when disabled");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SCRIPTGPT_CONFIG_DIR", previous);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }),
    ("sound cues generate valid wav files", () =>
    {
        foreach (var cue in new[] { SoundCue.User, SoundCue.Assistant, SoundCue.Typing })
        {
            var path = Path.Combine(Path.GetTempPath(), "cue-" + cue + "-" + Guid.NewGuid().ToString("N") + ".wav");
            try
            {
                SoundEffects.Generate(path, cue);
                var bytes = File.ReadAllBytes(path);
                Assert(bytes.Length > 44, $"{cue} has data");
                Assert(System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF", "riff header");
                Assert(bytes.Skip(44).Any(value => value != 0), $"{cue} is not silent");
            }
            finally
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
    }),
    ("typing sound styles are distinct", () =>
    {
        var signatures = new HashSet<string>();
        foreach (var name in SoundEffects.TypingProfileNames)
        {
            var path = Path.Combine(
                Path.GetTempPath(),
                $"typing-{name}-{Guid.NewGuid():N}.wav");
            try
            {
                SoundEffects.GenerateTyping(path, name);
                var bytes = File.ReadAllBytes(path);
                Assert(bytes.Length > 44, $"{name} has audio");
                signatures.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            }
            finally
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
        Assert(signatures.Count == SoundEffects.TypingProfileNames.Count, "each style is different");
    }),
    ("typing volume scales the sound", () =>
    {
        int Peak(string path)
        {
            var bytes = File.ReadAllBytes(path);
            var peak = 0;
            for (var index = 44; index + 1 < bytes.Length; index += 2)
                peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(bytes, index)));
            return peak;
        }

        var loud = Path.Combine(Path.GetTempPath(), "vol-loud-" + Guid.NewGuid().ToString("N") + ".wav");
        var quiet = Path.Combine(Path.GetTempPath(), "vol-quiet-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            SoundEffects.GenerateTyping(loud, "clicky", 1.0);
            SoundEffects.GenerateTyping(quiet, "clicky", 0.25);
            Assert(Peak(quiet) < Peak(loud), "lower volume is quieter");
            Assert(Peak(quiet) > 0, "quiet sound is still audible");
        }
        finally
        {
            if (File.Exists(loud)) File.Delete(loud);
            if (File.Exists(quiet)) File.Delete(quiet);
        }
    }),
    ("ssh tools copy files (manual)", () =>
    {
        if (Environment.GetEnvironmentVariable("SCRIPTGPT_SSH_TEST") != "1")
            return;
        var directory = Path.Combine(Path.GetTempPath(), "scriptgpt-ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var tools = SshTools.Build(directory).ToDictionary(tool => tool.Name);
            var exec = tools["ssh_exec"].Run(new ToolArgs(Json(new
            {
                host = "localhost",
                command = "echo SSH-OK",
            })));
            Assert(exec.Contains("SSH-OK"), "ssh command ran");

            var local = Path.Combine(directory, "send.txt");
            File.WriteAllText(local, "hello over ssh");
            var remote = Path.Combine(directory, "remote.txt");
            tools["ssh_send_file"].Run(new ToolArgs(Json(new
            {
                host = "localhost",
                local_path = local,
                remote_path = remote,
            })));
            Assert(File.Exists(remote), "file uploaded");
            Assert(File.ReadAllText(remote) == "hello over ssh", "uploaded content");

            var back = Path.Combine(directory, "back.txt");
            tools["ssh_download_file"].Run(new ToolArgs(Json(new
            {
                host = "localhost",
                remote_path = remote,
                local_path = back,
            })));
            Assert(File.ReadAllText(back) == "hello over ssh", "downloaded content");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }),
    ("lofi generator writes a valid wav", () =>
    {        var path = Path.Combine(Path.GetTempPath(), "lofi-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            LofiMusic.Generate(path, 2);
            var bytes = File.ReadAllBytes(path);
            Assert(bytes.Length > 44, "has audio data");
            Assert(System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF", "riff header");
            Assert(System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WAVE", "wave header");
            Assert(bytes.Skip(44).Any(value => value != 0), "not silent");
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }),
    ("updater version and asset selection", () =>
    {
        Assert(Updater.ParseVersion("v1.2.3") == new Version(1, 2, 3), "version parsed");
        Assert(Updater.IsNewer("v1.0.5", new Version(1, 0, 4)), "newer detected");
        Assert(!Updater.IsNewer("v1.0.4", new Version(1, 0, 4)), "equal is not newer");
        Assert(Updater.AssetNameFor("linux", "arm64") == "scriptgpt-linux-arm64", "linux arm64 asset");
        Assert(Updater.AssetNameFor("windows", "x64") == "scriptgpt-windows-x86_64.exe", "windows asset");
        Assert(Updater.AssetNameFor("macos", "arm64") == "scriptgpt-macos-arm64", "macos asset");
    }),
    ("installation repair, idempotency and delete", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "scriptgpt-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "scriptgpt.dll"), "fake");
            var installation = new Installation(
                installDir: Path.Combine(root, "install"),
                binDir: Path.Combine(root, "bin"),
                applicationsDir: Path.Combine(root, "applications"),
                desktopDir: Path.Combine(root, "desktop"),
                iconPath: Path.Combine(root, "icons", "scriptgpt.svg"),
                configDir: Path.Combine(root, "config"),
                home: root,
                sourceDir: source);

            installation.Repair();
            Assert(File.Exists(installation.LauncherPath), "launcher created");
            Assert(File.Exists(installation.DesktopLauncherPath), "desktop launcher created");
            Assert(File.Exists(installation.DesktopShortcutPath), "desktop shortcut created");
            Assert(File.Exists(installation.IconPath), "icon created");
            Assert(File.Exists(Path.Combine(installation.InstallDir, "scriptgpt.dll")), "app files installed");
            var entry = File.ReadAllText(installation.DesktopShortcutPath);
            Assert(entry.Contains("Terminal=false"), "desktop launches the GUI");
            Assert(entry.Contains(installation.DesktopLauncherPath), "desktop entry points at the desktop launcher");
            if (!OperatingSystem.IsWindows())
                Assert((File.GetUnixFileMode(installation.LauncherPath) & UnixFileMode.UserExecute) != 0, "launcher is executable");

            installation.Repair(); // must be idempotent

            installation.Delete();
            Assert(!File.Exists(installation.LauncherPath), "launcher removed");
            Assert(!Directory.Exists(installation.InstallDir), "install removed");
            Assert(Directory.Exists(installation.ConfigDir), "config kept by default");

            installation.Delete(purgeConfig: true);
            Assert(!Directory.Exists(installation.ConfigDir), "config purged");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }),
};

var failed = 0;
foreach (var (name, body) in tests)
{
    try
    {
        body();
        Console.WriteLine($"ok   {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {name}: {ex.Message}");
    }
}

Console.WriteLine($"{tests.Count - failed}/{tests.Count} tests passed");
return failed == 0 ? 0 : 1;

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

static string Invoke(Tool tool, object args)
{
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(args));
    return tool.Run(new ToolArgs(document.RootElement.Clone()));
}

static JsonElement Json(object args)
{
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(args));
    return document.RootElement.Clone();
}

sealed class FakeLlm : ILlm
{
    private readonly Queue<string> _replies;

    public FakeLlm(IEnumerable<string> replies) => _replies = new Queue<string>(replies);

    public List<IReadOnlyList<ChatMessage>> Calls { get; } = new();

    public string Chat(
        IReadOnlyList<ChatMessage> messages,
        CancellationToken cancellation = default,
        Action<string>? onChunk = null)
    {
        cancellation.ThrowIfCancellationRequested();
        Calls.Add(messages);
        var reply = _replies.Dequeue();
        onChunk?.Invoke(reply);
        return reply;
    }
}

sealed class FakeUi : IAgentUi
{
    public List<IReadOnlyList<string>> Issues { get; } = new();
    public List<string> Streamed { get; } = new();
    public List<string> Warnings { get; } = new();

    public T Status<T>(string text, Func<T> action) => action();

    public void Stream(string chunk) => Streamed.Add(chunk);

    public void Warn(string text) => Warnings.Add(text);

    public void ToolCall(string name, JsonElement args) { }

    public void Thought(string text) { }

    public void Observation(string text) { }

    public bool Confirm(string question) => true;

    public void ReviewIssues(int round, IReadOnlyList<string> issues) => Issues.Add(issues);

    public void ReviewClean(int round) { }

    public void ReviewCapped(int rounds) { }
}
