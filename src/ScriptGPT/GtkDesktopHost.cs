using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScriptGPT;

/// <summary>
/// Native desktop chat on Linux using GTK3 directly (no browser, no web page).
/// Apple-Messages-style dark layout with a persistent chat history sidebar.
/// </summary>
public static class GtkDesktopHost
{
    private const string Gtk = "libgtk-3.so.0";
    private const string Gdk = "libgdk-3.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Glib = "libglib-2.0.so.0";

    private delegate void WidgetCallback(IntPtr widget, IntPtr data);
    private delegate int IdleCallback(IntPtr data);
    private delegate int TimeoutCallback(IntPtr data);

    private static readonly TimeoutCallback OnUpdatePoll = _ => PollUpdateStatus();
    private static int _updatePolls;

    private static readonly TimeoutCallback OnDump = _ =>
    {
        DumpWidget(_window, 0);
        gtk_main_quit();
        return 0;
    };

    private static Config _config = new();

    private static readonly string[] SuggestionLabels =
    {
        "Debug this project",
        "Debug SSH",
        "Run the tests",
        "Explain this project",
    };

    private static readonly string[] SuggestionPrompts =
    {
        "/debug",
        "/ssh-debug",
        "/test",
        "/explain the files in this project",
    };

    private static readonly WidgetCallback OnSuggestion = (_, data) =>
    {
        var index = data.ToInt32();
        if (index < 0 || index >= SuggestionPrompts.Length)
            return;
        gtk_entry_set_text(_entry, SuggestionPrompts[index]);
        gtk_widget_grab_focus(_entry);
        SendMessage();
    };

    private static readonly WidgetCallback OnDestroy = (_, _) =>
    {
        LofiMusic.Stop();
        gtk_main_quit();
    };
    private static readonly WidgetCallback OnSend = (_, _) => SendMessage();
    private static readonly WidgetCallback OnNewChat = (_, _) => NewChat();
    private static readonly WidgetCallback OnChatSelected = (_, data) => SelectChat(data.ToInt32());
    private static readonly WidgetCallback OnToggleActivity = (_, _) => ToggleActivity();
    private static readonly WidgetCallback OnPermissions = (_, _) =>
        ShowInfo("Permissions", PermissionsStore.Load().Summary() + Environment.NewLine + Environment.NewLine + PermissionsStore.Path);
    private static readonly WidgetCallback OnAudit = (_, _) => ShowAudit();
    private static readonly WidgetCallback OnManage = (_, _) => ShowManage();
    private static readonly WidgetCallback OnVoice = (_, _) => ToggleVoice();
    private static readonly WidgetCallback OnVoiceClose = (_, _) => StopVoice();
    private static readonly WidgetCallback OnExport = (_, _) => ExportChat();
    private static readonly WidgetCallback OnQuit = (_, _) => gtk_widget_destroy(_window);
    private static readonly WidgetCallback OnStop = (_, _) => _runCancellation?.Cancel();
    private static readonly WidgetCallback OnSearchChanged = (_, _) =>
    {
        _chatFilter = Marshal.PtrToStringUTF8(gtk_entry_get_text(_searchEntry)) ?? "";
        RebuildChatList();
    };
    private static readonly WidgetCallback OnModelChanged = (_, _) =>
    {
        if (_modelCombo == IntPtr.Zero)
            return;
        var text = gtk_combo_box_text_get_active_text(_modelCombo);
        if (text == IntPtr.Zero)
            return;
        var model = Marshal.PtrToStringUTF8(text) ?? "";
        g_free(text);
        if (model.Length > 0)
            _config.Model = model;
    };
    private delegate int KeyCallback(IntPtr widget, IntPtr eventKey, IntPtr data);
    private static readonly KeyCallback OnKeyPress = HandleKeyPress;
    private static readonly KeyCallback OnFocusIn = (_, _, _) =>
    {
        _windowFocused = true;
        gtk_window_set_urgency_hint(_window, 0);
        return 0;
    };
    private static readonly KeyCallback OnFocusOut = (_, _, _) =>
    {
        _windowFocused = false;
        return 0;
    };
    private static readonly KeyCallback OnEntryKey = (widget, eventKey, data) =>
    {
        var key = Marshal.PtrToStructure<GdkEventKey>(eventKey);
        if ((key.Keyval is >= 0x20 and <= 0x7E) || key.Keyval == 0xFF08)
            SoundEffects.PlayTyping(_config);
        return 0;
    };
    private static readonly IdleCallback OnIdle = InvokeIdle;
    private static readonly TimeoutCallback OnTypingTick = _ =>
    {
        if (!_typingActive)
            return 0;
        _typingFrame++;
        gtk_label_set_markup(
            _typingLabel,
            AiCursor.Markup(TypingMarkup(_typingFrame, _typingSeed)));
        return 1;
    };

    private static IntPtr _window;
    private static IntPtr _chatBox;
    private static IntPtr _chatScrolled;
    private static IntPtr _entry;
    private static IntPtr _sendButton;
    private static IntPtr _spinner;
    private static IntPtr _statusLabel;
    private static IntPtr _headerTitle;
    private static IntPtr _modelCombo;
    private static IntPtr _searchEntry;
    private static IntPtr _stopButton;
    private static IntPtr _micButton;
    private static IntPtr _voicePanel;
    private static IntPtr _voiceLabel;
    private static IntPtr _chatList;
    private static List<string> _models = new();
    private static List<ChatSession> _visibleChats = new();
    private static string _chatFilter = "";
    private static CancellationTokenSource? _runCancellation;

    private static readonly List<IntPtr> ChatWidgets = new();
    private static readonly List<IntPtr> ChatListWidgets = new();
    private static readonly List<IntPtr> ActivityWidgets = new();
    private static List<ChatSession> _chats = new();
    private static ChatSession? _currentChat;
    private static string _workdir = ".";
    private static string? _glassBackdrop;
    private static bool _assumeYes;
    private static bool _busy;
    private static DesktopSession? _session;
    private static bool _windowFocused = true;
    private static CancellationTokenSource? _voiceCancellation;
    private static IntPtr _liveLabel;
    private static IntPtr _typingLabel;
    private static IntPtr _typingButton;
    private static IntPtr _activityBox;
    private static IntPtr _activityScroll;
    private static uint _typingTimer;
    private static int _typingFrame;
    private static int _typingSeed;
    private static bool _typingActive;
    private static bool _activityVisible;
    private static IntPtr _contextLabel;
    private static readonly StringBuilder LiveBuffer = new();
    private static readonly object LiveLock = new();
    private static DateTime _lastLivePost = DateTime.MinValue;
    private static int _liveGeneration;

    public static bool TryRun(Config config, string workdir, bool assumeYes)
    {
        if (!OperatingSystem.IsLinux())
            return false;
        try
        {
            if (gtk_init_check(IntPtr.Zero, IntPtr.Zero) == 0)
                return false;

            _config = config;
            _workdir = Path.GetFullPath(workdir);
            _assumeYes = assumeYes;
            _session = new DesktopSession(_config, _workdir, _assumeYes);
            _glassBackdrop = config.LiquidGlass ? PrepareGlassBackdrop() : null;

            _chats = ChatStore.LoadAll().ToList();
            if (_chats.Count == 0)
            {
                var first = ChatStore.Create();
                ChatStore.Save(first);
                _chats.Add(first);
            }
            _currentChat = _chats[0];

            BuildWindow();
            RenderChat(_currentChat);
            UpdateHeader();
            RebuildChatList();
            gtk_widget_show_all(_window);
            gtk_window_maximize(_window);
            gtk_widget_hide(_spinner);
            gtk_widget_hide(_activityScroll);
            gtk_widget_hide(_voicePanel);
            gtk_widget_grab_focus(_entry);
            if (Environment.GetEnvironmentVariable("SCRIPTGPT_GTK_DUMP") == "1")
                g_timeout_add(1500, Fp(OnDump), IntPtr.Zero);
            FirstRunSetup.SpawnTerminalSetup();
            Preflight();
            gtk_main();
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- layout

    private static void BuildWindow()
    {
        var permissions = PermissionsStore.Load();
        _window = gtk_window_new(0);
        gtk_window_set_title(_window, "ScriptGPT");
        var screen = gdk_screen_get_default();
        gtk_window_set_default_size(_window, gdk_screen_get_width(screen), gdk_screen_get_height(screen));
        gtk_window_set_icon_name(_window, "scriptgpt");
        gtk_window_set_position(_window, 1);
        g_signal_connect_data(_window, "destroy", Fp(OnDestroy), IntPtr.Zero, IntPtr.Zero, 0);
        g_signal_connect_data(_window, "key-press-event", Fp(OnKeyPress), IntPtr.Zero, IntPtr.Zero, 0);
        g_signal_connect_data(_window, "focus-in-event", Fp(OnFocusIn), IntPtr.Zero, IntPtr.Zero, 0);
        g_signal_connect_data(_window, "focus-out-event", Fp(OnFocusOut), IntPtr.Zero, IntPtr.Zero, 0);
        ApplyCss(_config.LiquidGlass);

        var root = gtk_box_new(0, 0);
        gtk_container_add(_window, root);

        // Sidebar -------------------------------------------------------
        var sidebar = gtk_box_new(1, 8);
        gtk_widget_set_size_request(sidebar, 272, -1);
        AddClass(sidebar, "sidebar");
        gtk_box_pack_start(root, sidebar, false, false, 0);

        var brand = Label("<span size=\"large\" weight=\"bold\">◆ ScriptGPT</span>", "brand", selectable: false);
        gtk_box_pack_start(sidebar, brand, false, false, 0);
        gtk_box_pack_start(sidebar, Label("local AI agent", "sub", selectable: false), false, false, 0);

        gtk_box_pack_start(sidebar, Label("MODEL", "section", selectable: false), false, false, 4);
        _modelCombo = gtk_combo_box_text_new();
        try
        {
            _models = new OllamaClient(_config.Model, _config.OllamaUrl).ListModels().ToList();
        }
        catch
        {
            _models = new List<string>();
        }
        if (_models.Count == 0)
            _models.Add(_config.Model);
        foreach (var model in _models)
            gtk_combo_box_text_append_text(_modelCombo, model);
        var activeModel = _models.IndexOf(_config.Model);
        gtk_combo_box_set_active(_modelCombo, activeModel >= 0 ? activeModel : 0);
        g_signal_connect_data(_modelCombo, "changed", Fp(OnModelChanged), IntPtr.Zero, IntPtr.Zero, 0);
        gtk_box_pack_start(sidebar, _modelCombo, false, false, 0);
        gtk_box_pack_start(
            sidebar,
            Label($"{Escape(permissions.Profile)}  ·  {Escape(ShortPath(_workdir))}", "sub", selectable: false),
            false,
            false,
            0);
        gtk_box_pack_start(sidebar, gtk_separator_new(0), false, false, 6);

        var brandRow = gtk_box_new(0, 6);
        gtk_box_pack_start(sidebar, brandRow, false, false, 2);
        gtk_box_pack_start(brandRow, Label("Chats", "section", selectable: false), true, true, 0);

        _searchEntry = gtk_search_entry_new();
        gtk_entry_set_placeholder_text(_searchEntry, "Search chats");
        g_signal_connect_data(_searchEntry, "search-changed", Fp(OnSearchChanged), IntPtr.Zero, IntPtr.Zero, 0);
        gtk_box_pack_start(sidebar, _searchEntry, false, false, 0);

        var listScrolled = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero);
        gtk_scrolled_window_set_policy(listScrolled, 1, 1);
        AddClass(listScrolled, "chat-list");
        _chatList = gtk_box_new(1, 3);
        gtk_container_add(listScrolled, _chatList);
        gtk_box_pack_start(sidebar, listScrolled, true, true, 0);

        var footer = gtk_box_new(1, 4);
        AddFooterRow(footer, Button("Permissions", OnPermissions), Button("Audit", OnAudit));
        AddFooterRow(footer, Button("Manage", OnManage), Button("Voice", OnVoice));
        AddFooterRow(footer, Button("Export", OnExport), Button("Quit", OnQuit));
        gtk_box_pack_end(sidebar, footer, false, false, 0);

        // Main ----------------------------------------------------------
        var main = gtk_box_new(1, 0);
        gtk_box_pack_start(root, main, true, true, 0);

        var header = gtk_box_new(0, 10);
        AddClass(header, "header");
        gtk_box_pack_start(main, header, false, false, 0);
        _headerTitle = Label("<b>New chat</b>", "header-title", selectable: false);
        gtk_box_pack_start(header, _headerTitle, true, true, 0);
        gtk_widget_set_halign(_headerTitle, 3);

        var headerRight = gtk_box_new(0, 8);
        gtk_box_pack_end(header, headerRight, false, false, 0);
        _contextLabel = Label("", "context", selectable: false);
        gtk_box_pack_start(headerRight, _contextLabel, false, false, 0);
        _spinner = gtk_spinner_new();
        gtk_widget_hide(_spinner);
        gtk_box_pack_start(headerRight, _spinner, false, false, 0);
        _statusLabel = Label("Ready", "status", selectable: false);
        gtk_box_pack_start(headerRight, _statusLabel, false, false, 0);
        var compose = Button("＋", OnNewChat);
        AddClass(compose, "compose");
        gtk_box_pack_start(headerRight, compose, false, false, 0);

        _chatScrolled = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero);
        gtk_scrolled_window_set_policy(_chatScrolled, 1, 1);
        AddClass(_chatScrolled, "chat-area");
        _chatBox = gtk_box_new(1, 5);
        gtk_widget_set_margin_start(_chatBox, 32);
        gtk_widget_set_margin_end(_chatBox, 32);
        gtk_widget_set_margin_top(_chatBox, 18);
        gtk_widget_set_margin_bottom(_chatBox, 18);
        AddClass(_chatBox, "chat-area");
        gtk_container_add(_chatScrolled, _chatBox);
        gtk_box_pack_start(main, _chatScrolled, true, true, 0);

        _activityScroll = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero);
        gtk_scrolled_window_set_policy(_activityScroll, 1, 1);
        gtk_widget_set_size_request(_activityScroll, -1, 170);
        AddClass(_activityScroll, "activity-scroll");
        _activityBox = gtk_box_new(1, 2);
        gtk_widget_set_margin_start(_activityBox, 22);
        gtk_widget_set_margin_end(_activityBox, 22);
        gtk_widget_set_margin_top(_activityBox, 8);
        gtk_widget_set_margin_bottom(_activityBox, 8);
        gtk_container_add(_activityScroll, _activityBox);
        gtk_box_pack_start(main, _activityScroll, false, false, 0);
        gtk_widget_hide(_activityScroll);

        var composer = gtk_box_new(0, 8);
        AddClass(composer, "composer");
        _entry = gtk_entry_new();
        gtk_entry_set_placeholder_text(_entry, "Message ScriptGPT…");
        gtk_widget_set_margin_start(_entry, 28);
        g_signal_connect_data(_entry, "activate", Fp(OnSend), IntPtr.Zero, IntPtr.Zero, 0);
        g_signal_connect_data(_entry, "key-press-event", Fp(OnEntryKey), IntPtr.Zero, IntPtr.Zero, 0);
        gtk_box_pack_start(composer, _entry, true, true, 0);
        _micButton = Button("🎤", OnVoice);
        AddClass(_micButton, "mic");
        gtk_widget_set_size_request(_micButton, 38, 36);
        gtk_box_pack_start(composer, _micButton, false, false, 0);
        _sendButton = Button("↑", OnSend);
        gtk_widget_set_size_request(_sendButton, 38, 36);
        AddClass(_sendButton, "send");
        gtk_box_pack_start(composer, _sendButton, false, false, 0);
        _stopButton = Button("■", OnStop);
        gtk_widget_set_size_request(_stopButton, 38, 36);
        gtk_widget_set_margin_end(_stopButton, 28);
        gtk_widget_set_sensitive(_stopButton, 0);
        AddClass(_stopButton, "stop");
        gtk_box_pack_start(composer, _stopButton, false, false, 0);

        _voicePanel = gtk_box_new(0, 8);
        AddClass(_voicePanel, "voice-bar");
        gtk_widget_set_margin_start(_voicePanel, 28);
        gtk_widget_set_margin_end(_voicePanel, 28);
        gtk_widget_set_margin_top(_voicePanel, 8);
        _voiceLabel = Label("Voice chat active", "voice-label", selectable: false);
        gtk_box_pack_start(_voicePanel, _voiceLabel, true, true, 0);
        var voiceClose = Button("✕", OnVoiceClose);
        AddClass(voiceClose, "voice-close");
        gtk_box_pack_end(_voicePanel, voiceClose, false, false, 0);
        gtk_box_pack_start(main, _voicePanel, false, false, 0);
        gtk_widget_hide(_voicePanel);

        gtk_box_pack_start(main, composer, false, false, 0);
    }

    private static void AddFooterRow(IntPtr footer, params IntPtr[] buttons)
    {
        var row = gtk_box_new(0, 4);
        foreach (var button in buttons)
        {
            AddClass(button, "footer-button");
            gtk_box_pack_start(row, button, true, true, 0);
        }
        gtk_box_pack_start(footer, row, false, false, 0);
    }

    // ---------------------------------------------------------------- chats

    private static void NewChat()
    {
        if (_busy)
            return;
        PruneEmptyChat();
        if (_searchEntry != IntPtr.Zero)
        {
            gtk_entry_set_text(_searchEntry, "");
            _chatFilter = "";
        }
        var chat = ChatStore.Create();
        ChatStore.Save(chat);
        _chats.Insert(0, chat);
        _currentChat = chat;
        RenderChat(chat);
        UpdateHeader();
        RebuildChatList();
        gtk_widget_grab_focus(_entry);
    }

    private static void SelectChat(int index)
    {
        if (_busy)
            return;
        if (index < 0 || index >= _visibleChats.Count)
            return;
        var target = _visibleChats[index];
        if (ReferenceEquals(target, _currentChat))
            return;
        PruneEmptyChat();
        _currentChat = target;
        RenderChat(target);
        UpdateHeader();
        RebuildChatList();
        gtk_widget_grab_focus(_entry);
    }

    private static void PruneEmptyChat()
    {
        if (_currentChat is not { Messages.Count: 0 })
            return;
        ChatStore.Delete(_currentChat.Id);
        _chats.Remove(_currentChat);
    }

    private static void RebuildChatList()
    {
        foreach (var widget in ChatListWidgets)
            gtk_widget_destroy(widget);
        ChatListWidgets.Clear();

        _chats = _chats
            .OrderByDescending(chat => chat.UpdatedAt, StringComparer.Ordinal)
            .ToList();
        _visibleChats = ChatStore.Filter(_chats, _chatFilter).ToList();
        for (var index = 0; index < _visibleChats.Count; index++)
        {
            var chat = _visibleChats[index];
            var item = gtk_button_new();
            AddClass(item, "chat-item");
            if (ReferenceEquals(chat, _currentChat))
                AddClass(item, "chat-item-active");

            var row = gtk_box_new(0, 7);
            var avatar = Label("◆", "chat-avatar", selectable: false);
            gtk_widget_set_valign(avatar, 1);
            gtk_box_pack_start(row, avatar, false, false, 0);
            var box = gtk_box_new(1, 1);
            var title = Label(
                "<b>" + Escape(Trim(chat.Title, 26)) + "</b>",
                "chat-title",
                selectable: false);
            var preview = Label(
                Escape(Trim(Preview(chat), 40)),
                "chat-preview",
                selectable: false);
            gtk_label_set_ellipsize(preview, 3);
            var top = gtk_box_new(0, 4);
            gtk_box_pack_start(top, title, true, true, 0);
            gtk_box_pack_end(
                top,
                Label(Escape(FormatChatTime(chat.UpdatedAt)), "chat-time", selectable: false),
                false,
                false,
                0);
            gtk_box_pack_start(box, top, false, false, 0);
            gtk_box_pack_start(box, preview, false, false, 0);
            gtk_box_pack_start(row, box, true, true, 0);
            gtk_container_add(item, row);
            g_signal_connect_data(item, "clicked", Fp(OnChatSelected), new IntPtr(index), IntPtr.Zero, 0);
            gtk_box_pack_start(_chatList, item, false, false, 0);
            gtk_widget_show_all(item);
            ChatListWidgets.Add(item);
        }
    }

    private static string Preview(ChatSession chat)
    {
        var last = chat.Messages.LastOrDefault();
        if (last is null)
            return "No messages yet";
        return last.Text.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static string FormatChatTime(string iso)
    {
        if (!DateTimeOffset.TryParse(iso, out var when))
            return "";
        var local = when.LocalDateTime;
        return local.Date == DateTime.Today
            ? local.ToString("h:mm tt")
            : local.ToString("MMM d");
    }

    private static void UpdateHeader()
    {
        var title = _currentChat?.Title ?? "New chat";
        gtk_label_set_markup(_headerTitle, "<b>" + Escape(Trim(title, 42)) + "</b>");
    }

    // ---------------------------------------------------------------- transcript

    private static void RenderChat(ChatSession chat)
    {
        foreach (var widget in ChatWidgets)
            gtk_widget_destroy(widget);
        ChatWidgets.Clear();
        if (_typingTimer != 0)
        {
            g_source_remove(_typingTimer);
            _typingTimer = 0;
        }
        _typingActive = false;
        _typingButton = IntPtr.Zero;
        _typingLabel = IntPtr.Zero;
        foreach (var widget in ActivityWidgets)
            gtk_widget_destroy(widget);
        ActivityWidgets.Clear();
        _activityVisible = false;
        gtk_widget_hide(_activityScroll);
        if (_typingButton != IntPtr.Zero)
            gtk_widget_hide(_typingButton);
        _liveLabel = IntPtr.Zero;
        lock (LiveLock)
        {
            LiveBuffer.Clear();
            _liveGeneration++;
        }
        UpdateContextLabel();

        if (chat.Messages.Count == 0)
        {
            AddWelcome();
            return;
        }

        AddDay(chat);
        foreach (var message in chat.Messages)
            RenderMessage(message.Role, message.Text);
        ScrollToBottom();
    }

    private static void AddWelcome()
    {
        var box = gtk_box_new(1, 8);
        gtk_widget_set_halign(box, 3);
        gtk_widget_set_valign(box, 3);
        gtk_widget_set_margin_top(box, 24);

        var logo = Label("<span size=\"xx-large\" weight=\"bold\">◆</span>", "welcome-logo", selectable: false);
        gtk_widget_set_halign(logo, 3);
        gtk_box_pack_start(box, logo, false, false, 0);

        var title = Label("<span size=\"x-large\" weight=\"bold\">How can I help?</span>", "welcome-title", selectable: false);
        gtk_widget_set_halign(title, 3);
        gtk_box_pack_start(box, title, false, false, 0);

        var sub = Label(
            "I can write code, run commands, debug, use SSH, search the web and more.",
            "welcome-sub",
            selectable: false);
        gtk_widget_set_halign(sub, 3);
        gtk_box_pack_start(box, sub, false, false, 4);

        for (var rowIndex = 0; rowIndex < 2; rowIndex++)
        {
            var row = gtk_box_new(0, 8);
            gtk_widget_set_halign(row, 3);
            for (var column = 0; column < 2; column++)
            {
                var index = rowIndex * 2 + column;
                if (index >= SuggestionLabels.Length)
                    break;
                var button = gtk_button_new_with_label(SuggestionLabels[index]);
                AddClass(button, "suggestion");
                g_signal_connect_data(button, "clicked", Fp(OnSuggestion), new IntPtr(index), IntPtr.Zero, 0);
                gtk_box_pack_start(row, button, false, false, 0);
            }
            gtk_box_pack_start(box, row, false, false, 2);
        }

        gtk_box_pack_start(_chatBox, box, true, true, 0);
        gtk_widget_show_all(box);
        ChatWidgets.Add(box);
    }

    private static void AddDay(ChatSession chat)
    {
        var text = DateTimeOffset.TryParse(chat.CreatedAt, out var when)
            ? when.LocalDateTime.ToString("dddd, MMM d · h:mm tt")
            : "Today";
        var label = Label(Escape(text), "day", selectable: false);
        gtk_widget_set_halign(label, 3);
        gtk_box_pack_start(_chatBox, label, false, false, 4);
        gtk_widget_show(label);
        ChatWidgets.Add(label);
    }

    private static void RenderMessage(string role, string text)
    {
        switch (role)
        {
            case "user":
                AddBubble("user", Escape(text), alignEnd: true);
                break;
            case "assistant":
                AddBubble("assistant", MarkdownToPango(text), alignEnd: false);
                break;
            case "tool":
                RenderTool(text);
                break;
            case "thought":
                AddActivity("thought", "<i>∴ " + Escape(Trim(text, 220)) + "</i>");
                break;
            case "observation":
                AddObservation(text);
                break;
            case "review":
                AddActivity(
                    text.Contains("clean", StringComparison.OrdinalIgnoreCase) ? "review-clean" : "review",
                    "◇ " + Escape(text));
                break;
            case "error":
                AddActivity("error", "✖ " + Escape(text));
                break;
            default:
                AddChat("assistant", Escape(text));
                break;
        }
    }

    private static void RenderTool(string text)
    {
        var space = text.IndexOf(' ');
        var name = space < 0 ? text : text[..space];
        var rest = space < 0 ? "" : text[(space + 1)..];
        AddActivity(
            "tool",
            AiCursor.Markup(
                $"<b>{Escape(name)}</b>  <span foreground=\"#8b9bb4\">{Escape(Trim(rest, 160))}</span>"));
    }

    private static void Persist(string role, string text)
    {
        if (_currentChat is null)
            NewChat();
        _currentChat!.Messages.Add(new ChatMessageRecord
        {
            Role = role,
            Text = text,
            Timestamp = DateTimeOffset.Now.ToString("o"),
        });
        if (_currentChat.Title == "New chat" && role == "user")
            _currentChat.Title = Trim(text.Replace("\n", " "), 36);
        ChatStore.Save(_currentChat);
        UpdateContextLabel();
    }

    private static IReadOnlyList<ChatMessage>? BuildHistory()
    {
        if (_currentChat is null)
            return null;
        var history = _currentChat.Messages
            .Where(message => message.Role is "user" or "assistant")
            .TakeLast(12)
            .Select(message => new ChatMessage(
                message.Role,
                message.Text.Length > 2000 ? message.Text[..2000] : message.Text))
            .ToList();
        return history.Count == 0 ? null : history;
    }

    private static void SendMessage()
    {
        if (_busy || _currentChat is null)
            return;
        var text = Marshal.PtrToStringUTF8(gtk_entry_get_text(_entry))?.Trim();
        if (string.IsNullOrEmpty(text))
            return;

        gtk_entry_set_text(_entry, "");
        var history = BuildHistory();
        Persist("user", text);
        AddBubble("user", Escape(text), alignEnd: true);
        SoundEffects.Play(SoundCue.User, _config);
        RebuildChatList();

        var cancellation = new CancellationTokenSource();
        _runCancellation = cancellation;
        SetBusy(true);

        var session = _session ?? new DesktopSession(_config, _workdir, _assumeYes);
        var ui = new GtkAgentUi();
        _ = Task.Run(() =>
        {
            try
            {
                var agent = session.CreateAgent(ui);
                var answer = agent.Run(text, history, cancellation.Token);
                Post(() =>
                {
                    Persist("assistant", answer);
                    AddChat("assistant", MarkdownToPango(answer));
                    SoundEffects.Play(SoundCue.Assistant, _config);
                    NotifyReply();
                    RebuildChatList();
                });
            }
            catch (OperationCanceledException)
            {
                Post(() =>
                {
                    Persist("review", "Stopped by the user.");
                    AddChat("review", "■ Stopped by the user.");
                });
            }
            catch (Exception ex)
            {
                Post(() =>
                {
                    Persist("error", ex.Message);
                    AddChat("error", "✖ " + Escape(ex.Message));
                    NotifyReply();
                });
            }
            finally
            {
                Post(() =>
                {
                    if (ReferenceEquals(_runCancellation, cancellation))
                        _runCancellation = null;
                    cancellation.Dispose();
                    SetBusy(false);
                });
            }
        });
    }

    private static void SetBusy(bool busy)
    {
        _busy = busy;
        gtk_widget_set_sensitive(_entry, busy ? 0 : 1);
        gtk_widget_set_sensitive(_sendButton, busy ? 0 : 1);
        gtk_widget_set_sensitive(_stopButton, busy ? 1 : 0);
        gtk_widget_set_sensitive(_micButton, busy ? 0 : 1);
        if (busy)
        {
            gtk_widget_show(_spinner);
            gtk_spinner_start(_spinner);
            ShowTyping();
        }
        else
        {
            HideTyping();
            ClearLive();
            gtk_spinner_stop(_spinner);
            gtk_widget_hide(_spinner);
            gtk_label_set_markup(_statusLabel, "Ready");
            UpdateContextLabel();
            gtk_widget_grab_focus(_entry);
        }
    }

    private static void SetStatus(string text) => gtk_label_set_markup(_statusLabel, Escape(text));

    private static void AddChat(string cssClass, string markup, bool alignEnd = false)
    {
        var label = gtk_label_new(null);
        gtk_label_set_markup(label, markup);
        gtk_label_set_line_wrap(label, 1);
        gtk_label_set_line_wrap_mode(label, 2);
        gtk_label_set_xalign(label, 0);
        gtk_label_set_selectable(label, 1);
        gtk_label_set_max_width_chars(label, cssClass == "user" ? 58 : 100);
        gtk_widget_set_halign(label, cssClass == "day" ? 3 : alignEnd ? 2 : 1);
        AddClass(label, cssClass);
        gtk_box_pack_start(_chatBox, label, false, false, 0);
        gtk_widget_show(label);
        ChatWidgets.Add(label);
        BringTypingToEnd();
        ScrollToBottom();
    }

    private static void AddBubble(string cssClass, string markup, bool alignEnd)
    {
        var row = gtk_box_new(0, 7);
        var label = gtk_label_new(null);
        gtk_label_set_markup(label, markup);
        gtk_label_set_line_wrap(label, 1);
        gtk_label_set_line_wrap_mode(label, 2);
        gtk_label_set_xalign(label, 0);
        gtk_label_set_selectable(label, 1);
        gtk_label_set_max_width_chars(label, alignEnd ? 58 : 78);
        gtk_widget_set_halign(label, alignEnd ? 2 : 1);
        AddClass(label, cssClass);

        if (alignEnd)
            gtk_box_pack_end(row, label, false, false, 0);
        else
            gtk_box_pack_start(row, label, false, false, 0);
        gtk_box_pack_start(_chatBox, row, false, true, 0);
        gtk_widget_show_all(row);
        ChatWidgets.Add(row);
        BringTypingToEnd();
        ScrollToBottom();
    }

    private static void AddObservation(string text)
    {
        var isError = text.StartsWith("ERROR", StringComparison.Ordinal) ||
                      text.StartsWith("DENIED", StringComparison.Ordinal) ||
                      text.StartsWith("BLOCKED", StringComparison.Ordinal);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var preview = string.Join('\n', lines.Take(12).Select(line => Trim(line, 150)));
        if (lines.Length > 12)
            preview += $"\n… {lines.Length - 12} more line(s)";

        var expander = gtk_expander_new(isError ? "error details" : $"output · {lines.Length} line(s)");
        gtk_expander_set_expanded(expander, isError ? 1 : 0);
        var label = Label(Escape(preview), "observation-text");
        gtk_container_add(expander, label);
        AddClass(expander, "expander");
        gtk_box_pack_start(_activityBox, expander, false, false, 0);
        gtk_widget_show_all(expander);
        ActivityWidgets.Add(expander);
        if (_typingButton != IntPtr.Zero)
        {
            gtk_widget_show(_typingButton);
            gtk_widget_set_sensitive(_typingButton, 1);
        }
    }

    private static void BringTypingToEnd()
    {
        if (_typingButton != IntPtr.Zero)
            gtk_box_reorder_child(_chatBox, _typingButton, -1);
    }

    private static void ScrollToBottom()
    {
        var adjustment = gtk_scrolled_window_get_vadjustment(_chatScrolled);
        var upper = gtk_adjustment_get_upper(adjustment);
        var page = gtk_adjustment_get_page_size(adjustment);
        gtk_adjustment_set_value(adjustment, Math.Max(0, upper - page));
    }

    // ---------------------------------------------------------------- dialogs

    private static void ShowInfo(string title, string text)
    {
        var dialog = gtk_dialog_new();
        gtk_window_set_title(dialog, title);
        gtk_window_set_transient_for(dialog, _window);
        gtk_window_set_modal(dialog, 1);
        gtk_dialog_add_button(dialog, "Close", 0);
        var content = gtk_dialog_get_content_area(dialog);
        var label = Label(Escape(text), "dialog-text");
        var scrolled = gtk_scrolled_window_new(IntPtr.Zero, IntPtr.Zero);
        gtk_widget_set_size_request(scrolled, 620, 360);
        gtk_container_add(scrolled, label);
        gtk_box_pack_start(content, scrolled, true, true, 12);
        gtk_widget_show_all(dialog);
        gtk_dialog_run(dialog);
        gtk_widget_destroy(dialog);
    }

    private static bool ShowConfirm(string question)
    {
        var dialog = gtk_dialog_new();
        gtk_window_set_title(dialog, "ScriptGPT");
        gtk_window_set_transient_for(dialog, _window);
        gtk_window_set_modal(dialog, 1);
        gtk_dialog_add_button(dialog, "Deny", 0);
        gtk_dialog_add_button(dialog, "Approve", 1);
        var content = gtk_dialog_get_content_area(dialog);
        gtk_box_pack_start(content, Label(Escape(question), "dialog-text"), false, false, 16);
        gtk_widget_show_all(dialog);
        var response = gtk_dialog_run(dialog);
        gtk_widget_destroy(dialog);
        return response == 1;
    }

    private static void ShowAudit()
    {
        var entries = new AuditLog().Tail(30);
        var text = entries.Count == 0
            ? "No audit entries yet."
            : string.Join(
                Environment.NewLine,
                entries.Select(entry =>
                    $"{entry.Timestamp}  {entry.Decision,-12} {entry.Tool}{Environment.NewLine}    {Trim(entry.Result, 160)}"));
        ShowInfo("Audit log", text);
    }

    private static void ShowManage()
    {
        var dialog = gtk_dialog_new();
        gtk_window_set_title(dialog, "Manage ScriptGPT");
        gtk_window_set_transient_for(dialog, _window);
        gtk_window_set_modal(dialog, 1);
        gtk_dialog_add_button(dialog, "Update", 1);
        gtk_dialog_add_button(dialog, "Repair", 2);
        gtk_dialog_add_button(dialog, "Delete", 3);
        gtk_dialog_add_button(dialog, "Cancel", 0);
        var content = gtk_dialog_get_content_area(dialog);
        gtk_box_pack_start(content, Label("Choose an action for this installation:", null), false, false, 12);
        gtk_box_pack_start(content, Label(Escape(Installation.Current().InstallDir), "value"), false, false, 0);
        gtk_widget_show_all(dialog);
        var response = gtk_dialog_run(dialog);
        gtk_widget_destroy(dialog);

        if (response is not (1 or 2 or 3))
            return;
        if (response == 3 && !ShowConfirm("Delete ScriptGPT?\n\nLaunchers and the desktop shortcut are removed. Settings are kept."))
            return;

        var action = response == 1 ? "update" : response == 2 ? "repair" : "delete";
        AddChat("tool", $"<b>{action}</b> installation…");
        SetBusy(true);
        _ = Task.Run(() =>
        {
            var installation = Installation.Current();
            var message = action switch
            {
                "update" => installation.Update(),
                "repair" => installation.Repair(),
                _ => installation.Delete(),
            };
            Post(() =>
            {
                AddChat("observation", Escape(message));
                SetBusy(false);
                if (action == "delete")
                    gtk_main_quit();
            });
        });
    }

    private static void NotifyReply()
    {
        if (_windowFocused)
            return;
        try
        {
            gtk_window_set_urgency_hint(_window, 1);
            if (Exec.FindOnPath("notify-send") is { } notify)
                Exec.Capture(notify, new[] { "ScriptGPT", "Your reply is ready." }, timeoutMs: 5000);
            else if (OperatingSystem.IsMacOS() && Exec.FindOnPath("osascript") is { } osascript)
                Exec.Capture(
                    osascript,
                    new[] { "-e", "display notification \"Your reply is ready.\" with title \"ScriptGPT\"" },
                    timeoutMs: 5000);
        }
        catch
        {
            // Notifications are best effort.
        }
    }

    private static void ExportChat()
    {
        if (_currentChat is null)
            return;
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            directory = ConfigStore.ConfigDir;
        Directory.CreateDirectory(directory);
        var safe = new string(_currentChat.Title
            .Select(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '_' ? character : '_')
            .ToArray())
            .Trim();
        if (safe.Length == 0)
            safe = "chat";
        var path = Path.Combine(directory, $"ScriptGPT-{safe}-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        File.WriteAllText(path, ChatStore.ToMarkdown(_currentChat));
        ShowInfo("Chat exported", path);
    }

    private static int HandleKeyPress(IntPtr widget, IntPtr eventKey, IntPtr data)
    {
        var key = Marshal.PtrToStructure<GdkEventKey>(eventKey);
        if (key.Keyval is 0xFF0D or 0xFF8D && !_busy)
        {
            if (gtk_widget_has_focus(_entry) != 0 || gtk_widget_has_focus(_searchEntry) != 0)
                return 0;
            var pending = Marshal.PtrToStringUTF8(gtk_entry_get_text(_entry)) ?? "";
            if (pending.Trim().Length == 0)
                return 0;
            SendMessage();
            return 1;
        }
        if (key.Keyval == 0xFF1B)
        {
            gtk_entry_set_text(_searchEntry, "");
            return 1;
        }
        if ((key.State & 4) == 0)
            return 0;
        switch (key.Keyval)
        {
            case 0x6E: // Ctrl+N
                NewChat();
                return 1;
            case 0x66: // Ctrl+F
                gtk_widget_grab_focus(_searchEntry);
                return 1;
            case 0x71: // Ctrl+Q
                gtk_widget_destroy(_window);
                return 1;
            case 0x6C: // Ctrl+L
            {
                var message = LofiMusic.Toggle();
                AddChat("thought", Escape("♫ " + message));
                return 1;
            }
            default:
                return 0;
        }
    }

    private static void ToggleVoice()
    {
        if (_voiceCancellation is not null)
        {
            StopVoice();
            return;
        }
        if (!_config.VoiceEnabled)
        {
            ShowInfo("Voice chat", "Voice chat is turned off. Enable it in the ScriptGPT Companion app (Voice → Voice chat).");
            return;
        }

        var backends = Voice.Detect(_config);
        if (!backends.ReadyForChat)
        {
            ShowInfo("Voice chat", backends.Details);
            return;
        }

        _voiceCancellation = new CancellationTokenSource();
        var token = _voiceCancellation.Token;
        gtk_label_set_markup(
            _voiceLabel,
            $"<b>Voice chat</b> listening for \"{Escape(_config.WakeWord)}\"");
        gtk_widget_show_all(_voicePanel);
        _ = Task.Run(() =>
        {
            try
            {
                Voice.RunSession(                    _config,
                    message => Post(() => AddActivity("thought", Escape(message))),
                    prompt =>
                    {
                        Post(() => gtk_label_set_markup(_voiceLabel, "<b>Voice chat</b> · working…"));
                        try
                        {
                            var session = _session ?? new DesktopSession(_config, _workdir, _assumeYes);
                            var agentUi = new GtkAgentUi();
                            var agent = session.CreateAgent(agentUi);
                            var answer = agent.Run(prompt, cancellation: token);
                            Post(() =>
                            {
                                Persist("assistant", answer);
                                AddChat("assistant", MarkdownToPango(answer));
                                SoundEffects.Play(SoundCue.Assistant, _config);
                                NotifyReply();
                                RebuildChatList();
                            });
                            return answer;
                        }
                        finally
                        {
                            Post(() => gtk_label_set_markup(
                                _voiceLabel,
                                $"<b>Voice chat</b> listening for \"{Escape(_config.WakeWord)}\""));
                        }
                    },
                    token);
            }
            catch (OperationCanceledException)
            {
                // The user ended voice chat with the X.
            }
            finally
            {
                Post(() =>
                {
                    _voiceCancellation?.Dispose();
                    _voiceCancellation = null;
                    gtk_widget_hide(_voicePanel);
                });
            }
        });
    }

    private static void StopVoice()
    {
        if (_voiceCancellation is null)
            return;
        _voiceCancellation.Cancel();
        _voiceCancellation.Dispose();
        _voiceCancellation = null;
        gtk_widget_hide(_voicePanel);
        AddChat("tool", "<b>voice</b> stopped");
    }

    // ---------------------------------------------------------------- preflight

    private static bool StartBackgroundUpdater()
    {
        try
        {
            var installation = Installation.Current();
            var script = Path.Combine(installation.InstallDir, "updater.py");
            var python = Exec.FindOnPath("python3");
            if (python is null || !File.Exists(script))
                return false;

            var status = Path.Combine(ConfigStore.ConfigDir, "updater-status.json");
            try
            {
                if (File.Exists(status))
                    File.Delete(status);
            }
            catch (IOException)
            {
                // Continue; the poll ignores an unreadable status.
            }

            var command =
                $"nohup {ShellQuote(python)} {ShellQuote(script)} " +
                $"--current-version {ShellQuote(Updater.CurrentVersion().ToString(3))} " +
                $"--install-dir {ShellQuote(installation.InstallDir)} --silent >/dev/null 2>&1 &";
            var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
            Process.Start(psi);
            _updatePolls = 0;
            g_timeout_add(3000, Fp(OnUpdatePoll), IntPtr.Zero);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int PollUpdateStatus()
    {
        if (++_updatePolls > 400)
            return 0;
        try
        {
            var path = Path.Combine(ConfigStore.ConfigDir, "updater-status.json");
            if (!File.Exists(path))
                return 1;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.TryGetProperty("status", out var status) &&
                status.GetString() == "installed")
            {
                File.Delete(path);
                RestartApplication();
                return 0;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // The updater may still be writing the file; retry.
        }
        return 1;
    }

    private static void RestartApplication()
    {
        try
        {
            if (Environment.ProcessPath is { } executable)
            {
                var psi = new ProcessStartInfo(executable) { UseShellExecute = false };
                psi.ArgumentList.Add("--desktop");
                Process.Start(psi);
            }
        }
        catch
        {
            // The window still closes; the user can relaunch.
        }
        gtk_main_quit();
    }

    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''") + "'";

    private static void Preflight()
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (!Bootstrap.ServerUp(_config.OllamaUrl) &&
                    !Bootstrap.EnsureServer(_config.OllamaUrl, new Ui()))
                {
                    Post(() => AddChat(
                        "error",
                        $"Ollama is offline at {Escape(_config.OllamaUrl)} and could not be started. Run `scriptgpt setup`."));
                    return;
                }
                var models = new OllamaClient(_config.Model, _config.OllamaUrl).ListModels();
                if (models.Count == 0)
                {
                    Post(() => AddChat("error", "No Ollama model is installed. Run `scriptgpt setup`."));
                    return;
                }

                var model = _config.Model;
                if (!models.Contains(model))
                {
                    var recommended = HardwareDetector.RecommendModel(HardwareDetector.Detect()).Name;
                    model = models.Contains(recommended)
                        ? recommended
                        : models.FirstOrDefault(name => name.Contains("coder", StringComparison.OrdinalIgnoreCase))
                          ?? models[0];
                    var chosen = model;
                    Post(() =>
                    {
                        _config.Model = chosen;
                        if (_modelCombo != IntPtr.Zero)
                        {
                            if (!_models.Contains(chosen))
                            {
                                _models.Add(chosen);
                                gtk_combo_box_text_append_text(_modelCombo, chosen);
                            }
                            gtk_combo_box_set_active(_modelCombo, _models.IndexOf(chosen));
                        }
                        AddActivity("review", $"Configured model was missing; using {Escape(chosen)}.");
                    });
                }
                Post(() => AddChat("assistant", $"Hello {Escape(_config.UserName)}, how are you?"));
            }
            catch (Exception ex)
            {
                Post(() => AddChat("error", "Model check failed: " + Escape(ex.Message)));
            }

            if (!_config.AutoUpdate)
                return;
            if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && StartBackgroundUpdater())
                return;
            try
            {
                var update = Updater.CheckAndInstall(progress: message =>
                    Post(() => AddActivity("review", Escape(message))));
                if (update.Installed)
                {
                    if (OperatingSystem.IsWindows())
                        Post(() => AddActivity("review", Escape(update.Message)));
                    else
                        Post(RestartApplication);
                    return;
                }
                if (update.UpdateAvailable)
                    Post(() => AddActivity("review", Escape(update.Message)));
            }
            catch (Exception ex)
            {
                Post(() => AddActivity("review", "Update check failed: " + Escape(ex.Message)));
            }
        });
    }

    // ---------------------------------------------------------------- agent bridge

    private sealed class GtkAgentUi : IAgentUi
    {
        public T Status<T>(string text, Func<T> action)
        {
            Post(ClearLive);
            Post(() => SetStatus(text));
            try
            {
                return action();
            }
            finally
            {
                Post(() => SetStatus("Working…"));
            }
        }

        public void Stream(string chunk)
        {
            lock (LiveLock)
                LiveBuffer.Append(chunk);
            var now = DateTime.UtcNow;
            if ((now - _lastLivePost).TotalMilliseconds < 150)
                return;
            _lastLivePost = now;

            string snapshot;
            int generation;
            lock (LiveLock)
            {
                snapshot = LiveBuffer.ToString();
                generation = _liveGeneration;
            }
            var partial = Protocol.PartialFinal(snapshot);
            if (partial is not null)
                Post(() => UpdateLive(partial, generation));
        }

        public void Thought(string text)
        {
            var first = text.Replace("\r\n", "\n").Split('\n')[0].Trim();
            if (first.Length == 0)
                return;
            Post(() =>
            {
                ClearLive();
                Persist("thought", first);
                AddActivity("thought", "<i>∴ " + Escape(Trim(first, 220)) + "</i>");
            });
        }

        public void Warn(string text)
        {
            Post(() =>
            {
                ClearLive();
                Persist("review", "⚠ " + text);
                AddActivity("review", "⚠ " + Escape(text));
            });
        }

        public void ToolCall(string name, System.Text.Json.JsonElement args)
        {
            var rendered = args.GetRawText().Replace("\n", " ");
            Post(() =>
            {
                ClearLive();
                Persist("tool", $"{name} {rendered}");
                RenderTool($"{name} {rendered}");
            });
        }

        public void Observation(string text)
        {
            Post(() =>
            {
                ClearLive();
                Persist("observation", text);
                AddObservation(text);
            });
        }

        public bool Confirm(string question)
        {
            if (_voiceCancellation is { IsCancellationRequested: false })
            {
                var backends = Voice.Detect(_config);
                if (backends.ReadyForChat && backends.Speaker is not null)
                {
                    Voice.Speak("Approval needed. " + question + " Say yes or no.", _config, backends);
                    var heard = (Voice.Listen(_config, backends, 5) ?? "").Trim().ToLowerInvariant();
                    if (heard.Contains("yes") || heard.Contains("yeah") || heard.Contains("approve") ||
                        heard.Contains("go ahead") || heard.Contains("okay"))
                        return true;
                    if (heard.Contains("no") || heard.Contains("nope") || heard.Contains("deny") ||
                        heard.Contains("cancel") || heard.Contains("stop"))
                        return false;
                }
            }

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(() => completion.TrySetResult(ShowConfirm(question)));
            return completion.Task.Wait(TimeSpan.FromMinutes(5)) && completion.Task.Result;
        }

        public void ReviewIssues(int round, IReadOnlyList<string> issues)
        {
            var summary = $"self-review {round}: {issues.Count} issue(s): {string.Join("; ", issues)}";
            Post(() =>
            {
                ClearLive();
                Persist("review", summary);
                AddActivity("review", "◇ " + Escape(Trim(summary, 400)));
            });
        }

        public void ReviewClean(int round)
        {
            Post(() =>
            {
                ClearLive();
                Persist("review", $"self-review {round}: clean");
                AddActivity("review-clean", $"◇ self-review {round}: clean");
            });
        }

        public void ReviewCapped(int rounds)
        {
            Post(() =>
            {
                ClearLive();
                Persist("review", $"self-review reached {rounds} rounds; final cleanup.");
                AddActivity("review", $"⚠ self-review reached {rounds} rounds; final cleanup.");
            });
        }
    }

    private static void ShowTyping()
    {
        _typingActive = true;
        _typingFrame = 0;
        _typingSeed = Random.Shared.Next();
        EnsureTypingWidget();
        gtk_label_set_markup(_typingLabel, AiCursor.Markup(TypingMarkup(0, _typingSeed)));
        gtk_widget_show_all(_typingButton);
        if (_typingTimer == 0)
            _typingTimer = g_timeout_add(80, Fp(OnTypingTick), IntPtr.Zero);
    }

    private static void HideTyping()
    {
        _typingActive = false;
        if (_typingTimer != 0)
        {
            g_source_remove(_typingTimer);
            _typingTimer = 0;
        }
        if (_typingButton == IntPtr.Zero)
            return;
        gtk_widget_destroy(_typingButton);
        ChatWidgets.Remove(_typingButton);
        _typingButton = IntPtr.Zero;
        _typingLabel = IntPtr.Zero;
    }

    private static void EnsureTypingWidget()
    {
        if (_typingButton != IntPtr.Zero)
            return;
        _typingButton = gtk_button_new();
        AddClass(_typingButton, "typing-toggle");
        _typingLabel = Label("", "typing-dots", selectable: false);
        gtk_container_add(_typingButton, _typingLabel);
        g_signal_connect_data(_typingButton, "clicked", Fp(OnToggleActivity), IntPtr.Zero, IntPtr.Zero, 0);
        gtk_widget_set_halign(_typingButton, 1);
        gtk_box_pack_start(_chatBox, _typingButton, false, true, 0);
        gtk_widget_show_all(_typingButton);
        ChatWidgets.Add(_typingButton);
        ScrollToBottom();
    }

    private static void ToggleActivity()
    {
        _activityVisible = !_activityVisible;
        if (_activityVisible)
        {
            gtk_widget_show_all(_activityScroll);
            var adjustment = gtk_scrolled_window_get_vadjustment(_activityScroll);
            gtk_adjustment_set_value(adjustment, gtk_adjustment_get_upper(adjustment));
        }
        else
        {
            gtk_widget_hide(_activityScroll);
        }
    }

    private static void AddActivity(string cssClass, string markup)
    {
        var label = gtk_label_new(null);
        gtk_label_set_markup(label, markup);
        gtk_label_set_line_wrap(label, 1);
        gtk_label_set_line_wrap_mode(label, 2);
        gtk_label_set_xalign(label, 0);
        gtk_label_set_selectable(label, 1);
        gtk_label_set_max_width_chars(label, 100);
        gtk_widget_set_halign(label, 1);
        AddClass(label, cssClass);
        gtk_box_pack_start(_activityBox, label, false, false, 0);
        gtk_widget_show(label);
        ActivityWidgets.Add(label);
        if (_typingButton != IntPtr.Zero)
        {
            gtk_widget_show(_typingButton);
            gtk_widget_set_sensitive(_typingButton, 1);
        }
    }

    /// <summary>Smooth per-dot alpha pulse; the seed randomizes the pattern.</summary>
    public static string TypingMarkup(int frame, int seed = 0)
    {
        var random = new Random(seed);
        var phase = frame * 0.32;
        var builder = new StringBuilder();
        for (var index = 0; index < 3; index++)
        {
            var offset = random.NextDouble() * Math.PI * 2;
            var speed = 0.65 + random.NextDouble() * 0.9;
            var wave = 0.5 + 0.5 * Math.Sin(phase * speed + offset);
            var alpha = (int)(9000 + wave * 56535);
            if (index > 0)
                builder.Append(' ');
            builder.Append("<span foreground=\"#67dcb8\" alpha=\"")
                .Append(alpha)
                .Append("\">●</span>");
        }
        return builder.ToString();
    }

    private static void ClearLive()
    {        lock (LiveLock)
        {
            LiveBuffer.Clear();
            _liveGeneration++;
        }
        if (_liveLabel == IntPtr.Zero)
            return;
        gtk_widget_destroy(_liveLabel);
        ChatWidgets.Remove(_liveLabel);
        _liveLabel = IntPtr.Zero;
    }

    private static void UpdateLive(string text, int generation)
    {
        lock (LiveLock)
        {
            if (generation != _liveGeneration)
                return;
        }
        if (_liveLabel == IntPtr.Zero)
        {
            _liveLabel = gtk_label_new(null);
            gtk_label_set_line_wrap(_liveLabel, 1);
            gtk_label_set_line_wrap_mode(_liveLabel, 2);
            gtk_label_set_xalign(_liveLabel, 0);
            gtk_label_set_selectable(_liveLabel, 1);
            gtk_label_set_max_width_chars(_liveLabel, 78);
            gtk_widget_set_halign(_liveLabel, 1);
            AddClass(_liveLabel, "assistant");
            gtk_box_pack_start(_chatBox, _liveLabel, false, true, 0);
            gtk_widget_show(_liveLabel);
            ChatWidgets.Add(_liveLabel);
        }
        if (text.Length > 4000)
            text = "…" + text[^4000..];
        gtk_label_set_markup(_liveLabel, MarkdownToPango(text) + " <span foreground=\"#5b6b84\">▍</span>");
        ScrollToBottom();
    }

    private static void UpdateContextLabel()
    {
        if (_contextLabel == IntPtr.Zero || _currentChat is null)
            return;
        gtk_label_set_markup(_contextLabel, $"~{ChatStore.EstimateTokens(_currentChat.Messages)} tok");
    }

    private static void Post(Action action)
    {
        var handle = GCHandle.Alloc(action);
        g_idle_add(Fp(OnIdle), GCHandle.ToIntPtr(handle));
    }

    private static int InvokeIdle(IntPtr data)
    {
        var handle = GCHandle.FromIntPtr(data);
        try
        {
            if (handle.Target is Action action)
                action();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
        }
        finally
        {
            handle.Free();
        }
        return 0;
    }

    // ---------------------------------------------------------------- painting

    private static IntPtr Label(string markup, string? cssClass, bool selectable = true)
    {
        var label = gtk_label_new(null);
        gtk_label_set_markup(label, markup);
        gtk_label_set_xalign(label, 0);
        gtk_label_set_line_wrap(label, 1);
        gtk_label_set_line_wrap_mode(label, 2);
        if (selectable)
            gtk_label_set_selectable(label, 1);
        if (cssClass is not null)
            AddClass(label, cssClass);
        return label;
    }

    private static IntPtr Button(string text, WidgetCallback callback)
    {
        var button = gtk_button_new_with_label(text);
        g_signal_connect_data(button, "clicked", Fp(callback), IntPtr.Zero, IntPtr.Zero, 0);
        return button;
    }

    private static void AddClass(IntPtr widget, string name) =>
        gtk_style_context_add_class(gtk_widget_get_style_context(widget), name);

    private static string MarkdownToPango(string text)
    {
        var builder = new StringBuilder();
        var inCode = false;
        var language = "";
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                if (inCode)
                {
                    language = raw.Trim().Trim('`').Trim();
                    builder.Append("<span font_family=\"monospace\" foreground=\"#9fb0c8\">");
                }
                else
                {
                    language = "";
                    builder.Append("</span>");
                }
                builder.Append('\n');
                continue;
            }
            if (inCode)
            {
                builder.Append(HighlightCode(raw, language)).Append('\n');
                continue;
            }

            var line = Escape(raw);
            line = Regex.Replace(line, @"\*\*([^*]+)\*\*", "<b>$1</b>");
            line = Regex.Replace(
                line,
                @"`([^`]+)`",
                "<span font_family=\"monospace\" foreground=\"#a5b4fc\">$1</span>");
            if (line.StartsWith("### ", StringComparison.Ordinal))
                line = "<b>" + line[4..] + "</b>";
            else if (line.StartsWith("## ", StringComparison.Ordinal))
                line = "<b><span size=\"large\">" + line[3..] + "</span></b>";
            else if (line.StartsWith("# ", StringComparison.Ordinal))
                line = "<b><span size=\"x-large\">" + line[2..] + "</span></b>";
            else if (line.StartsWith("- ", StringComparison.Ordinal))
                line = "  • " + line[2..];
            builder.Append(line).Append('\n');
        }
        if (inCode)
            builder.Append("</span>");
        return builder.ToString().TrimEnd();
    }

    /// <summary>Lightweight code colouring: strings green, comments grey.</summary>
    public static string HighlightCode(string line, string language)
    {
        var lang = language.ToLowerInvariant();
        var builder = new StringBuilder();
        var index = 0;
        while (index < line.Length)
        {
            if ((line[index] == '/' && index + 1 < line.Length && line[index + 1] == '/') ||
                (line[index] == '#' && lang is "python" or "py" or "bash" or "sh" or "shell" or "yaml" or "yml" or "toml"))
            {
                builder.Append("<span foreground=\"#6b7280\">")
                    .Append(Escape(line[index..]))
                    .Append("</span>");
                break;
            }

            if (line[index] is '"' or '\'')
            {
                var quote = line[index];
                var end = index + 1;
                while (end < line.Length)
                {
                    if (line[end] == '\\')
                    {
                        end += 2;
                        continue;
                    }
                    if (line[end] == quote)
                    {
                        end++;
                        break;
                    }
                    end++;
                }
                end = Math.Min(end, line.Length);
                builder.Append("<span foreground=\"#86efac\">")
                    .Append(Escape(line[index..end]))
                    .Append("</span>");
                index = end;
                continue;
            }

            builder.Append(Escape(line[index].ToString()));
            index++;
        }
        return builder.ToString();
    }

    private static string Escape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private static string ShortPath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(home, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }

    private static IntPtr Fp(Delegate callback) => Marshal.GetFunctionPointerForDelegate(callback);

    private static void DumpWidget(IntPtr widget, int depth)
    {
        gtk_widget_get_allocation(widget, out var rect);
        var name = Marshal.PtrToStringUTF8(gtk_widget_get_name(widget)) ?? "?";
        Console.Error.WriteLine(
            $"{new string(' ', depth * 2)}{name} x={rect.X} y={rect.Y} w={rect.Width} h={rect.Height}");
        if (g_type_check_instance_is_a(widget, gtk_container_get_type()) == 0)
            return;
        var children = gtk_container_get_children(widget);
        var node = children;
        while (node != IntPtr.Zero)
        {
            var child = Marshal.ReadIntPtr(node);
            var next = Marshal.ReadIntPtr(node, IntPtr.Size);
            DumpWidget(child, depth + 1);
            node = next;
        }
        if (children != IntPtr.Zero)
            g_list_free(children);
    }

    private static string? PrepareGlassBackdrop()
    {
        try
        {
            var assembly = typeof(GtkDesktopHost).Assembly;
            using var resource = assembly.GetManifestResourceStream("ScriptGPT.glass-aurora.png");
            if (resource is null)
                return null;
            var target = Path.Combine(ConfigStore.ConfigDir, "glass-aurora.png");
            Directory.CreateDirectory(ConfigStore.ConfigDir);
            if (!File.Exists(target) || new FileInfo(target).Length != resource.Length)
            {
                using var file = File.Create(target);
                resource.CopyTo(file);
            }
            return File.Exists(target) ? target : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyCss(bool glass)
    {
        const string baseCss = """
window { background-color: #000000; color: #f2f2f7; }
label { color: #f2f2f7; }
.sidebar { background-color: #141416; padding: 14px; border-right: 1px solid #2c2c2e; }
.brand { color: #f2f2f7; }
.sub { color: #8e8e93; font-size: 10px; }
.chat-list, .chat-list viewport { background-color: #141416; }
.chat-item { background-image: none; background-color: transparent; border: none; border-radius: 10px; padding: 6px 9px; }
.chat-item:hover { background-color: #2c2c2e; }
.chat-item-active { background-color: #0a84ff; }
.chat-title { font-size: 12px; color: #f2f2f7; }
.chat-preview { font-size: 10px; color: #8e8e93; }
.chat-item-active .chat-title { color: #ffffff; }
.chat-item-active .chat-preview { color: rgba(255,255,255,0.75); }
.new-chat { background-image: none; background-color: #2c2c2e; color: #f2f2f7; border: none; border-radius: 9px; padding: 6px 9px; }
.new-chat:hover { background-color: #3a3a3c; }
.footer-button { background-image: none; background-color: transparent; border: none; color: #8e8e93; padding: 4px 6px; font-size: 10px; }
.footer-button:hover { color: #f2f2f7; background-color: #2c2c2e; }
.header { background-color: #1c1c1e; padding: 9px 16px; border-bottom: 1px solid #2c2c2e; }
.header-title { font-size: 14px; }
.status { color: #8e8e93; font-size: 10px; }
.header button { font-size: 10px; padding: 3px 8px; }
button { background-image: none; background-color: #2c2c2e; color: #f2f2f7; border: 1px solid #3a3a3c; border-radius: 7px; padding: 4px 10px; box-shadow: none; }
button:hover { background-color: #3a3a3c; }
.chat-area, .chat-area viewport { background-color: #000000; }
.user { background-color: #0a84ff; color: #ffffff; border-radius: 16px; padding: 8px 13px; margin: 2px 0; }
.assistant { background-color: #26262a; color: #f2f2f7; border-radius: 16px; padding: 9px 13px; margin: 2px 0; }
.tool { color: #64d2ff; font-family: monospace; font-size: 11px; margin-left: 4px; }
.thought { color: #98989d; font-size: 11px; margin-left: 4px; }
.review { color: #ffd60a; font-size: 11px; margin-left: 4px; }
.review-clean { color: #30d158; font-size: 11px; margin-left: 4px; }
.error { color: #ff453a; font-size: 11px; margin-left: 4px; }
.expander { margin-left: 20px; color: #98989d; }
.observation-text { color: #8b9bb4; font-family: monospace; font-size: 10px; }
.composer { background-color: #1c1c1e; padding: 10px 16px 14px; border-top: 1px solid #2c2c2e; }
entry { background-color: #2c2c2e; color: #f2f2f7; border: 1px solid #3a3a3c; border-radius: 18px; padding: 6px 12px; }
entry:focus { border-color: #0a84ff; }
.send { background-image: none; background-color: #0a84ff; color: #ffffff; border: none; border-radius: 17px; padding: 0; font-weight: 700; }
.send:hover { background-color: #409cff; }
.send:disabled { opacity: 0.4; }
.dialog-text { font-family: monospace; font-size: 11px; }
.value { color: #64d2ff; font-family: monospace; font-size: 11px; }
.section { color: #6e6e73; font-size: 9px; font-weight: 700; }
.compose { background-image: none; background-color: #2c2c2e; color: #64d2ff; border-radius: 999px; padding: 0 8px; font-weight: 700; }
.chat-avatar { background-color: #2c2c2e; color: #64d2ff; border-radius: 999px; padding: 2px 6px; font-size: 9px; }
.chat-item-active .chat-avatar { background-color: rgba(255,255,255,0.22); color: #ffffff; }
.user { border-radius: 18px; padding: 9px 14px; }
.assistant { border-radius: 18px; padding: 10px 14px; }
.assistant-avatar { background-color: #22d3ee; color: #041018; border-radius: 999px; padding: 2px 6px; font-size: 9px; font-weight: 700; }
.day { color: #6e6e73; font-size: 10px; margin: 6px 0; }
.welcome-logo { background-color: #0a84ff; color: #ffffff; border-radius: 999px; padding: 10px 20px; }
.welcome-title { color: #f2f2f7; }
.welcome-sub { color: #8e8e93; font-size: 11px; }
.suggestion { background-image: none; background-color: #1c1c1e; color: #f2f2f7; border: 1px solid #2c2c2e; border-radius: 12px; padding: 7px 12px; font-size: 11px; }
.suggestion:hover { border-color: #0a84ff; background-color: #142033; }
.chat-item { padding: 6px 8px; }
.header-title { font-size: 13px; }

/* Liquid-glass surfaces: translucent layers, top highlights, hairline borders, soft shadows. */
window { background-image: linear-gradient(150deg, #08080a, #101018 48%, #08080a); }
.sidebar {
  background-color: rgba(22,22,26,0.82);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.045), rgba(255,255,255,0.0));
  border-right: 1px solid rgba(255,255,255,0.08);
  box-shadow: 1px 0 0 rgba(255,255,255,0.03), 8px 0 30px rgba(0,0,0,0.35);
}
.header {
  background-color: rgba(30,30,34,0.78);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.055), rgba(255,255,255,0.01));
  border-bottom: 1px solid rgba(255,255,255,0.09);
  box-shadow: 0 1px 0 rgba(255,255,255,0.04), 0 8px 26px rgba(0,0,0,0.35);
}
.composer {
  background-color: rgba(26,26,30,0.80);
  background-image: linear-gradient(0deg, rgba(255,255,255,0.04), rgba(255,255,255,0.0));
  border-top: 1px solid rgba(255,255,255,0.09);
  box-shadow: 0 -1px 0 rgba(255,255,255,0.03), 0 -8px 26px rgba(0,0,0,0.30);
}
entry {
  background-color: rgba(58,58,62,0.55);
  border: 1px solid rgba(255,255,255,0.12);
  box-shadow: 0 1px 2px rgba(0,0,0,0.45), 0 1px 0 rgba(255,255,255,0.05);
}
.user {
  background-color: rgba(10,132,255,0.92);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.16), rgba(255,255,255,0.0));
  border: 1px solid rgba(255,255,255,0.18);
  box-shadow: 0 1px 0 rgba(255,255,255,0.20), 0 6px 18px rgba(10,132,255,0.22);
}
.assistant {
  background-color: rgba(52,52,56,0.66);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.045), rgba(255,255,255,0.0));
  border: 1px solid rgba(255,255,255,0.09);
  box-shadow: 0 1px 0 rgba(255,255,255,0.05), 0 8px 22px rgba(0,0,0,0.35);
}
.chat-item-active {
  background-image: linear-gradient(180deg, rgba(64,156,255,0.95), rgba(10,132,255,0.80));
  border: 1px solid rgba(255,255,255,0.16);
  box-shadow: 0 2px 10px rgba(10,132,255,0.28), 0 1px 0 rgba(255,255,255,0.20);
}
.send {
  background-image: linear-gradient(180deg, #409cff, #0a84ff);
  border: 1px solid rgba(255,255,255,0.20);
  box-shadow: 0 2px 10px rgba(10,132,255,0.35), 0 1px 0 rgba(255,255,255,0.25);
}
.suggestion {
  background-color: rgba(28,28,30,0.62);
  border: 1px solid rgba(255,255,255,0.09);
  box-shadow: 0 6px 18px rgba(0,0,0,0.28), 0 1px 0 rgba(255,255,255,0.04);
}
.compose {
  background-color: rgba(58,58,62,0.65);
  border: 1px solid rgba(255,255,255,0.12);
}

/* Liquid-glass refinement: one coherent hue, glass on the chrome, readable transcript. */
window {
  background-image: linear-gradient(160deg, #0a1018, #0f1826 55%, #0a1018);
}
.sidebar {
  background-color: rgba(20,26,36,0.66);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.05), rgba(255,255,255,0.0));
  border-right: 1px solid rgba(255,255,255,0.10);
  box-shadow: 8px 0 30px rgba(0,0,0,0.35);
}
.header {
  background-color: rgba(20,26,36,0.66);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.06), rgba(255,255,255,0.0));
  border-bottom: 1px solid rgba(255,255,255,0.10);
  box-shadow: 0 8px 24px rgba(0,0,0,0.30);
}
.composer {
  background-color: rgba(20,26,36,0.68);
  background-image: linear-gradient(0deg, rgba(255,255,255,0.04), rgba(255,255,255,0.0));
  border-top: 1px solid rgba(255,255,255,0.10);
}
.chat-area, .chat-area viewport {
  background-color: #0b0d11;
}
.assistant {
  background-color: rgba(38,38,42,0.90);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.04), rgba(255,255,255,0.0));
  border: 1px solid rgba(255,255,255,0.08);
  box-shadow: 0 8px 22px rgba(0,0,0,0.30);
}
.user {
  background-color: rgba(10,132,255,0.92);
  background-image: linear-gradient(180deg, rgba(255,255,255,0.14), rgba(255,255,255,0.0));
  border: 1px solid rgba(255,255,255,0.20);
  box-shadow: 0 6px 18px rgba(10,132,255,0.20);
}
.chat-item {
  background-color: transparent;
}
.chat-item-active {
  background-image: linear-gradient(180deg, rgba(64,156,255,0.95), rgba(10,132,255,0.85));
  border: 1px solid rgba(255,255,255,0.12);
}
entry {
  background-color: rgba(44,44,46,0.85);
  border: 1px solid rgba(255,255,255,0.12);
}
.suggestion {
  background-color: rgba(28,28,30,0.85);
  border: 1px solid rgba(255,255,255,0.10);
}
.footer-button {
  color: rgba(255,255,255,0.55);
}
.context { color: #5b6b84; font-size: 10px; }

/* AI Buddy inspired theme: slate surfaces, mint accent, amber highlights, gradients. */
window {
  background-image: linear-gradient(150deg, #0f1217 0%, #14211f 45%, #191e25 100%);
}
.brand { color: #67dcb8; }
.sub { color: #98a6b3; }
.section { color: #6d7b89; }
.value { color: #67dcb8; }
.sidebar {
  background-color: rgba(25, 30, 37, 0.78);
  background-image: linear-gradient(180deg, rgba(103, 220, 184, 0.08), rgba(25, 30, 37, 0.0) 45%);
  border-right: 1px solid rgba(103, 220, 184, 0.18);
  box-shadow: 8px 0 34px rgba(0, 0, 0, 0.45);
}
.chat-list, .chat-list viewport { background-color: transparent; }
.chat-item { background-color: transparent; border-radius: 10px; }
.chat-item:hover { background-color: rgba(103, 220, 184, 0.10); }
.chat-item-active {
  background-image: linear-gradient(135deg, rgba(103, 220, 184, 0.30), rgba(43, 82, 73, 0.65));
  border: 1px solid rgba(103, 220, 184, 0.45);
  box-shadow: 0 4px 16px rgba(103, 220, 184, 0.18);
}
.chat-title { color: #e2e9f1; }
.chat-preview { color: #98a6b3; }
.chat-avatar {
  background-color: rgba(103, 220, 184, 0.16);
  color: #67dcb8;
  border-radius: 999px;
  padding: 2px 6px;
}
.chat-item-active .chat-avatar { background-color: #67dcb8; color: #0d251f; }
.compose {
  background-image: linear-gradient(135deg, #67dcb8, #2b9f84);
  background-color: #67dcb8;
  color: #0d251f;
  border: none;
}
.header {
  background-color: rgba(25, 30, 37, 0.72);
  background-image: linear-gradient(180deg, rgba(103, 220, 184, 0.08), rgba(25, 30, 37, 0.0));
  border-bottom: 1px solid rgba(103, 220, 184, 0.16);
  box-shadow: 0 8px 26px rgba(0, 0, 0, 0.35);
}
.header-title { color: #e2e9f1; }
.status { color: #67dcb8; }
.context { color: #6d7b89; }
.chat-area, .chat-area viewport { background-color: #0f1217; }
.user {
  background-color: #67dcb8;
  background-image: linear-gradient(135deg, #67dcb8, #2fae8e);
  color: #0d251f;
  border: 1px solid rgba(226, 233, 241, 0.25);
  box-shadow: 0 6px 18px rgba(103, 220, 184, 0.20);
}
.assistant {
  background-color: rgba(32, 38, 46, 0.86);
  background-image: linear-gradient(180deg, rgba(103, 220, 184, 0.05), rgba(32, 38, 46, 0.0));
  color: #e2e9f1;
  border: 1px solid rgba(64, 75, 89, 0.75);
  box-shadow: 0 8px 22px rgba(0, 0, 0, 0.35);
}
.assistant-avatar {
  background-color: #67dcb8;
  background-image: linear-gradient(135deg, #67dcb8, #2b9f84);
  color: #0d251f;
}
.tool { color: #67dcb8; }
.thought { color: #98a6b3; }
.review { color: #ffc269; }
.review-clean { color: #67dcb8; }
.error { color: #ff786e; }
.day { color: #6d7b89; }
.expander { color: #98a6b3; }
.observation-text { color: #a6b1be; }
.composer {
  background-color: rgba(25, 30, 37, 0.78);
  background-image: linear-gradient(0deg, rgba(103, 220, 184, 0.06), rgba(25, 30, 37, 0.0));
  border-top: 1px solid rgba(103, 220, 184, 0.16);
}
entry {
  background-color: rgba(15, 18, 23, 0.85);
  color: #e2e9f1;
  border: 1px solid rgba(64, 75, 89, 0.9);
  border-radius: 18px;
}
entry:focus { border-color: #67dcb8; }
.send {
  background-image: linear-gradient(135deg, #67dcb8, #2b9f84);
  background-color: #67dcb8;
  color: #0d251f;
  border: none;
}
.send:hover { background-image: linear-gradient(135deg, #8be9cd, #35b595); }
.stop {
  background-color: rgba(255, 120, 110, 0.16);
  color: #ff786e;
  border: 1px solid rgba(255, 120, 110, 0.4);
  border-radius: 18px;
}
.suggestion {
  background-color: rgba(32, 38, 46, 0.78);
  color: #e2e9f1;
  border: 1px solid rgba(64, 75, 89, 0.8);
  border-radius: 12px;
}
.suggestion:hover { border-color: #67dcb8; background-color: rgba(39, 67, 61, 0.85); }
.welcome-logo {
  background-color: #67dcb8;
  background-image: linear-gradient(135deg, #67dcb8, #2b9f84);
  color: #0d251f;
}
.welcome-title { color: #e2e9f1; }
.welcome-sub { color: #98a6b3; }
.footer-button { color: #98a6b3; }
.footer-button:hover { color: #67dcb8; background-color: rgba(103, 220, 184, 0.10); }
combobox, combobox button {
  background-color: rgba(41, 48, 58, 0.85);
  color: #e2e9f1;
  border: 1px solid rgba(67, 83, 91, 0.9);
  border-radius: 8px;
}
.dialog-text { color: #e2e9f1; }
button {
  background-color: rgba(41, 48, 58, 0.85);
  color: #e2e9f1;
  border: 1px solid rgba(67, 83, 91, 0.9);
}
button:hover {
  background-color: rgba(39, 67, 61, 0.9);
  border-color: rgba(103, 220, 184, 0.45);
}

/* Messages-style conversation details. */
.user {
  background-color: #67dcb8;
  background-image: linear-gradient(135deg, #67dcb8, #2fae8e);
  color: #0d251f;
  border: none;
  border-radius: 18px 18px 5px 18px;
  box-shadow: 0 4px 14px rgba(103,220,184,0.22);
}
.assistant {
  background-color: #26262a;
  background-image: none;
  color: #f2f2f7;
  border: none;
  border-radius: 18px 18px 18px 5px;
  box-shadow: none;
}
.chat-item-active {
  background-color: #2b5249;
  background-image: linear-gradient(135deg, rgba(103,220,184,0.35), rgba(43,82,73,0.75));
  border: 1px solid rgba(103,220,184,0.35);
}
.chat-time { color: #8e8e93; font-size: 9px; }
.chat-item-active .chat-time { color: rgba(255,255,255,0.75); }
.typing {
  background-color: #26262a;
  color: #8e8e93;
  border-radius: 18px;
  padding: 7px 14px;
}
.header-title { font-size: 14px; }
entry { border-radius: 20px; padding: 7px 14px; }
.send {
  background-color: #67dcb8;
  background-image: linear-gradient(135deg, #67dcb8, #2b9f84);
  border-radius: 18px;
  color: #0d251f;
}
.send:hover { background-color: #8be9cd; background-image: linear-gradient(135deg, #8be9cd, #35b595); }
.stop {
  background-color: #2c2c2e;
  color: #ff453a;
  border-radius: 18px;
}
.mic {
  background-color: rgba(103, 220, 184, 0.14);
  background-image: none;
  color: #67dcb8;
  border: 1px solid rgba(103, 220, 184, 0.35);
  border-radius: 18px;
  padding: 0;
}
.mic:hover { background-color: rgba(103, 220, 184, 0.25); }
.voice-bar {
  background-color: rgba(25, 30, 37, 0.92);
  border: 1px solid rgba(103, 220, 184, 0.35);
  border-radius: 14px;
  padding: 7px 12px;
}
.voice-label { color: #67dcb8; font-size: 11px; }
.voice-close {
  background: transparent;
  background-image: none;
  border: none;
  color: #98a6b3;
  padding: 0 6px;
}
.voice-close:hover { color: #ff786e; background: transparent; }
.activity-scroll, .activity-scroll viewport {
  background-color: rgba(15, 18, 23, 0.94);
  border-top: 1px solid rgba(255, 255, 255, 0.08);
}
.typing-toggle {
  background-color: #26262a;
  background-image: none;
  border: 1px solid rgba(255, 255, 255, 0.08);
  box-shadow: none;
  padding: 2px 12px;
  border-radius: 999px;
}
.typing-toggle:hover { background-color: #2f2f33; }
.typing-dots { color: #67dcb8; font-size: 10px; }
""";

        var css = glass
            ? baseCss
            : baseCss + """
/* Flat theme when Liquid glass is disabled in the companion. */
window { background-image: none; background-color: #0f1217; }
.sidebar { background-color: #191e25; background-image: none; box-shadow: none; border-right: 1px solid #404b59; }
.header { background-color: #191e25; background-image: none; box-shadow: none; border-bottom: 1px solid #404b59; }
.composer { background-color: #191e25; background-image: none; box-shadow: none; border-top: 1px solid #404b59; }
.assistant { background-color: #20262e; background-image: none; border: none; box-shadow: none; }
.user { background-color: #67dcb8; background-image: none; color: #0d251f; border: none; box-shadow: none; }
.chat-item-active { background-image: none; background-color: #2b5249; border: none; box-shadow: none; }
entry { background-color: #0f1217; border: 1px solid #404b59; box-shadow: none; }
.suggestion { background-color: #20262e; border: 1px solid #404b59; box-shadow: none; }
.compose { background-color: #67dcb8; color: #0d251f; border: none; }
""";

        if (glass && _glassBackdrop is not null)
        {
            css += Environment.NewLine +
                   "window { background-image: url(\"file://" + _glassBackdrop + "\"); background-repeat: no-repeat; }" +
                   Environment.NewLine;
        }

        var provider = gtk_css_provider_new();
        gtk_css_provider_load_from_data(provider, css, -1, IntPtr.Zero);
        gtk_style_context_add_provider_for_screen(gdk_screen_get_default(), provider, 800);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdkRectangle
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdkEventKey
    {
        public int Type;
        public IntPtr Window;
        public byte SendEvent;
        public uint Time;
        public uint State;
        public uint Keyval;
        public int Length;
        public IntPtr String;
        public ushort HardwareKeycode;
        public byte Group;
        public byte IsModifier;
    }

    // ---------------------------------------------------------------- P/Invoke

    [DllImport(Gtk)] private static extern int gtk_init_check(IntPtr argc, IntPtr argv);
    [DllImport(Gtk)] private static extern void gtk_main();
    [DllImport(Gtk)] private static extern void gtk_main_quit();

    [DllImport(Gtk)] private static extern IntPtr gtk_window_new(int type);
    [DllImport(Gtk)] private static extern void gtk_window_set_title(IntPtr window, string title);
    [DllImport(Gtk)] private static extern void gtk_window_set_default_size(IntPtr window, int width, int height);
    [DllImport(Gtk)] private static extern void gtk_window_set_icon_name(IntPtr window, string name);
    [DllImport(Gtk)] private static extern void gtk_window_set_position(IntPtr window, int position);
    [DllImport(Gtk)] private static extern void gtk_window_maximize(IntPtr window);
    [DllImport(Gtk)] private static extern void gtk_window_set_urgency_hint(IntPtr window, int setting);
    [DllImport(Gtk)] private static extern void gtk_window_set_modal(IntPtr window, int modal);
    [DllImport(Gtk)] private static extern void gtk_window_set_transient_for(IntPtr window, IntPtr parent);

    [DllImport(Gtk)] private static extern IntPtr gtk_box_new(int orientation, int spacing);
    [DllImport(Gtk)] private static extern void gtk_box_pack_start(IntPtr box, IntPtr child, bool expand, bool fill, uint padding);
    [DllImport(Gtk)] private static extern void gtk_box_pack_end(IntPtr box, IntPtr child, bool expand, bool fill, uint padding);
    [DllImport(Gtk)] private static extern void gtk_box_reorder_child(IntPtr box, IntPtr child, int position);
    [DllImport(Gtk)] private static extern IntPtr gtk_separator_new(int orientation);
    [DllImport(Gtk)] private static extern void gtk_container_add(IntPtr container, IntPtr widget);

    [DllImport(Gtk)] private static extern IntPtr gtk_label_new(string? text);
    [DllImport(Gtk)] private static extern void gtk_label_set_markup(IntPtr label, string markup);
    [DllImport(Gtk)] private static extern void gtk_label_set_line_wrap(IntPtr label, int wrap);
    [DllImport(Gtk)] private static extern void gtk_label_set_line_wrap_mode(IntPtr label, int mode);
    [DllImport(Gtk)] private static extern void gtk_label_set_xalign(IntPtr label, float align);
    [DllImport(Gtk)] private static extern void gtk_label_set_selectable(IntPtr label, int selectable);
    [DllImport(Gtk)] private static extern void gtk_label_set_max_width_chars(IntPtr label, int chars);
    [DllImport(Gtk)] private static extern void gtk_label_set_ellipsize(IntPtr label, int mode);

    [DllImport(Gtk)] private static extern IntPtr gtk_button_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_button_new_with_label(string label);
    [DllImport(Gtk)] private static extern IntPtr gtk_entry_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_entry_get_text(IntPtr entry);
    [DllImport(Gtk)] private static extern void gtk_entry_set_text(IntPtr entry, string text);
    [DllImport(Gtk)] private static extern void gtk_entry_set_placeholder_text(IntPtr entry, string text);

    [DllImport(Gtk)] private static extern IntPtr gtk_scrolled_window_new(IntPtr hAdjustment, IntPtr vAdjustment);
    [DllImport(Gtk)] private static extern void gtk_scrolled_window_set_policy(IntPtr scrolled, int hPolicy, int vPolicy);
    [DllImport(Gtk)] private static extern IntPtr gtk_scrolled_window_get_vadjustment(IntPtr scrolled);
    [DllImport(Gtk)] private static extern double gtk_adjustment_get_upper(IntPtr adjustment);
    [DllImport(Gtk)] private static extern double gtk_adjustment_get_page_size(IntPtr adjustment);
    [DllImport(Gtk)] private static extern void gtk_adjustment_set_value(IntPtr adjustment, double value);

    [DllImport(Gtk)] private static extern IntPtr gtk_spinner_new();
    [DllImport(Gtk)] private static extern void gtk_spinner_start(IntPtr spinner);
    [DllImport(Gtk)] private static extern void gtk_spinner_stop(IntPtr spinner);
    [DllImport(Gtk)] private static extern IntPtr gtk_expander_new(string label);
    [DllImport(Gtk)] private static extern void gtk_expander_set_expanded(IntPtr expander, int expanded);
    [DllImport(Gtk)] private static extern IntPtr gtk_clipboard_get(IntPtr atom);
    [DllImport(Gtk)] private static extern void gtk_clipboard_set_text(IntPtr clipboard, string text, int length);

    [DllImport(Gtk)] private static extern IntPtr gtk_search_entry_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_combo_box_text_new();
    [DllImport(Gtk)] private static extern void gtk_combo_box_text_append_text(IntPtr combo, string text);
    [DllImport(Gtk)] private static extern IntPtr gtk_combo_box_text_get_active_text(IntPtr combo);
    [DllImport(Gtk)] private static extern void gtk_combo_box_set_active(IntPtr combo, int index);
    [DllImport(Glib)] private static extern void g_free(IntPtr memory);

    [DllImport(Gtk)] private static extern IntPtr gtk_dialog_new();
    [DllImport(Gtk)] private static extern IntPtr gtk_dialog_add_button(IntPtr dialog, string text, int responseId);
    [DllImport(Gtk)] private static extern IntPtr gtk_dialog_get_content_area(IntPtr dialog);
    [DllImport(Gtk)] private static extern int gtk_dialog_run(IntPtr dialog);

    [DllImport(Gtk)] private static extern IntPtr gtk_css_provider_new();
    [DllImport(Gtk)] private static extern int gtk_css_provider_load_from_data(IntPtr provider, string data, nint length, IntPtr error);
    [DllImport(Gtk)] private static extern IntPtr gtk_widget_get_style_context(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_style_context_add_class(IntPtr context, string name);
    [DllImport(Gtk)] private static extern void gtk_style_context_add_provider_for_screen(IntPtr screen, IntPtr provider, uint priority);

    [DllImport(Gtk)] private static extern void gtk_widget_show(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_show_all(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_hide(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_destroy(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_set_sensitive(IntPtr widget, int sensitive);
    [DllImport(Gtk)] private static extern void gtk_widget_set_size_request(IntPtr widget, int width, int height);
    [DllImport(Gtk)] private static extern void gtk_widget_set_halign(IntPtr widget, int align);
    [DllImport(Gtk)] private static extern void gtk_widget_set_valign(IntPtr widget, int align);
    [DllImport(Gtk)] private static extern void gtk_widget_grab_focus(IntPtr widget);
    [DllImport(Gtk)] private static extern int gtk_widget_has_focus(IntPtr widget);
    [DllImport(Gtk)] private static extern void gtk_widget_get_allocation(IntPtr widget, out GdkRectangle allocation);
    [DllImport(Gtk)] private static extern IntPtr gtk_widget_get_name(IntPtr widget);
    [DllImport(Gtk)] private static extern IntPtr gtk_container_get_children(IntPtr container);
    [DllImport(Gtk)] private static extern ulong gtk_container_get_type();
    [DllImport(Gtk)] private static extern void gtk_widget_set_margin_start(IntPtr widget, int margin);
    [DllImport(Gtk)] private static extern void gtk_widget_set_margin_end(IntPtr widget, int margin);
    [DllImport(Gtk)] private static extern void gtk_widget_set_margin_top(IntPtr widget, int margin);
    [DllImport(Gtk)] private static extern void gtk_widget_set_margin_bottom(IntPtr widget, int margin);

    [DllImport(Gdk)] private static extern IntPtr gdk_screen_get_default();
    [DllImport(Gdk)] private static extern int gdk_screen_get_width(IntPtr screen);
    [DllImport(Gdk)] private static extern int gdk_screen_get_height(IntPtr screen);

    [DllImport(GObject, CharSet = CharSet.Ansi)]
    private static extern ulong g_signal_connect_data(
        IntPtr instance,
        string signal,
        IntPtr handler,
        IntPtr data,
        IntPtr destroyData,
        int connectFlags);

    [DllImport(GObject)]
    private static extern int g_type_check_instance_is_a(IntPtr instance, ulong ifaceType);

    [DllImport(Glib)] private static extern uint g_idle_add(IntPtr function, IntPtr data);
    [DllImport(Glib)] private static extern uint g_timeout_add(uint interval, IntPtr function, IntPtr data);
    [DllImport(Glib)] private static extern int g_source_remove(uint tag);
    [DllImport(Glib)] private static extern void g_list_free(IntPtr list);
}
