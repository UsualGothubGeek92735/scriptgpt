using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ScriptGPT;

public sealed record ChatRequest(string Message);
public sealed record ConfirmRequest(string Id, bool Approved);

public sealed class DesktopSession
{
    private int _busy;
    private ToolRegistry? _registry;

    public Config Config { get; }
    public string Workdir { get; }
    public bool AssumeYes { get; }
    public ConcurrentDictionary<string, TaskCompletionSource<bool>> PendingConfirms { get; } = new();

    public DesktopSession(Config config, string workdir, bool assumeYes)
    {
        Config = config;
        Workdir = workdir;
        AssumeYes = assumeYes;
    }

    public bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    public void Exit() => Interlocked.Exchange(ref _busy, 0);

    public Agent CreateAgent(IAgentUi ui)
    {
        EditorIntegration.Configure(Config.OpenEditorOnWrite);
        if (!Bootstrap.ServerUp(Config.OllamaUrl))
            Bootstrap.EnsureServer(Config.OllamaUrl, new Ui());
        var llm = new OllamaClient(Config.Model, Config.OllamaUrl, Config.Temperature, Config.NumCtx);
        _registry ??= ToolSetup.BuildRegistry(Workdir, Config.BrowserHeadless);
        var policy = new PermissionPolicy(PermissionsStore.Load(), Workdir);
        return new Agent(
            llm,
            _registry,
            ui,
            Config.MaxSteps,
            ThinkingLevels.AdjustRounds(Config.MaxReviewRounds, Config.ThinkingLevel),
            AssumeYes || Config.AutoApprove,
            policy: policy,
            audit: new AuditLog(),
            projectInstructions: ProjectInstructions.Load(Workdir),
            reasoningGuidance: ThinkingLevels.Guidance(Config.ThinkingLevel));
    }
}

/// <summary>
/// Local desktop app: an ASP.NET Core server on 127.0.0.1 serving the UI,
/// opened in a chromeless browser window. No external packages required.
/// </summary>
public static class DesktopHost
{
    public static int Run(Config config, string workdir, bool assumeYes, bool openBrowser, int port = 0)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(port > 0 ? $"http://127.0.0.1:{port}" : "http://127.0.0.1:0");

        var app = builder.Build();
        var session = new DesktopSession(config, workdir, assumeYes);
        var indexHtml = ReadUi();

        app.MapGet("/", () => Results.Content(indexHtml, "text/html"));

        app.MapGet("/api/status", () => Results.Json(BuildStatus(session)));
        app.MapGet("/api/ssh", () => Results.Json(new { status = SshSetup.StatusReport() }));
        app.MapPost("/api/manage/update", () =>
            Results.Json(new { ok = true, message = Installation.Current().Update() }));
        app.MapPost("/api/manage/repair", () =>
            Results.Json(new { ok = true, message = Installation.Current().Repair() }));
        app.MapPost("/api/manage/delete", (bool? purge, IHostApplicationLifetime lifetime) =>
        {
            var message = Installation.Current().Delete(purge ?? false);
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                lifetime.StopApplication();
            });
            return Results.Json(new { ok = true, message });
        });
        app.MapGet("/api/permissions", () =>
        {
            var permissions = PermissionsStore.Load();
            return Results.Json(new
            {
                path = PermissionsStore.Path,
                summary = permissions.Summary(),
            });
        });
        app.MapGet("/api/audit", (int? count) =>
        {
            var entries = new AuditLog().Tail(Math.Clamp(count ?? 30, 1, 200));
            return Results.Json(entries.Select(entry => new
            {
                entry.Timestamp,
                entry.Tool,
                entry.Decision,
                entry.Reason,
                result = entry.Result.Length > 200 ? entry.Result[..200] : entry.Result,
            }));
        });
        app.MapPost("/api/confirm", (ConfirmRequest request) =>
        {
            if (session.PendingConfirms.TryRemove(request.Id, out var pending))
            {
                pending.TrySetResult(request.Approved);
                return Results.Ok(new { ok = true });
            }
            return Results.NotFound(new { error = "no pending confirmation" });
        });
        app.MapPost("/api/shutdown", (IHostApplicationLifetime lifetime) =>
        {
            lifetime.StopApplication();
            return Results.Ok(new { ok = true });
        });
        app.MapPost("/api/chat", (HttpContext context, ChatRequest request) =>
            Chat(context, request, session));

        app.Start();
        var addresses = app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()
            ?.Addresses;
        var url = addresses?.FirstOrDefault() ?? $"http://127.0.0.1:{port}";

        Console.WriteLine($"ScriptGPT desktop is running at {url}");
        Console.WriteLine("Press Ctrl+C to stop.");
        if (openBrowser)
            OpenAppWindow(url);

        app.WaitForShutdown();
        return 0;
    }

    private static async Task Chat(HttpContext context, ChatRequest request, DesktopSession session)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "message is required" });
            return;
        }
        if (!session.TryEnter())
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = "ScriptGPT is already working on a message." });
            return;
        }

        context.Response.ContentType = "text/event-stream";
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["Connection"] = "keep-alive";

        var ui = new WebAgentUi(context.Response, session);
        try
        {
            var agent = session.CreateAgent(ui);
            ui.SendFinal(agent.Run(request.Message));
        }
        catch (Exception ex)
        {
            ui.SendError(ex.Message);
        }
        finally
        {
            session.Exit();
        }
    }

    private static string ReadUi()
    {
        var assembly = typeof(DesktopHost).Assembly;
        using var stream = assembly.GetManifestResourceStream("ScriptGPT.wwwroot.index.html")
            ?? throw new InvalidOperationException("The embedded desktop UI was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static object BuildStatus(DesktopSession session)
    {
        var permissions = PermissionsStore.Load();
        var hardware = HardwareDetector.Detect();
        return new
        {
            model = session.Config.Model,
            ollama = Bootstrap.ServerUp(session.Config.OllamaUrl),
            ollamaUrl = session.Config.OllamaUrl,
            profile = permissions.Profile,
            readOnly = permissions.ReadOnly,
            network = permissions.Network,
            ssh = permissions.Ssh,
            browser = permissions.Browser,
            hardwareEnabled = permissions.Hardware,
            permissionsPath = PermissionsStore.Path,
            workdir = session.Workdir,
            installDir = Installation.Current().InstallDir,
            auditCount = new AuditLog().Count(),
            hardwareInfo = HardwareDetector.Describe(hardware),
            recommendedModel = HardwareDetector.RecommendModel(hardware).Name,
            liquidGlass = session.Config.LiquidGlass,
            version = typeof(DesktopHost).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
        };
    }

    private static void OpenAppWindow(string url)
    {
        var browser = BrowserSession.FindBrowser();
        if (browser is not null)
        {
            try
            {
                var psi = new ProcessStartInfo(browser) { UseShellExecute = false };
                psi.ArgumentList.Add($"--app={url}");
                psi.ArgumentList.Add("--window-size=1380,900");
                psi.ArgumentList.Add("--no-first-run");
                psi.ArgumentList.Add("--no-default-browser-check");
                Process.Start(psi);
                return;
            }
            catch
            {
                // Fall back to the default browser.
            }
        }
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", new[] { url });
            else
                Process.Start("xdg-open", new[] { url });
        }
        catch
        {
            // The URL is printed above; the user can open it manually.
        }
    }
}

public sealed class WebAgentUi : IAgentUi
{
    private readonly HttpResponse _response;
    private readonly DesktopSession _session;
    private readonly object _writeLock = new();
    private bool _closed;

    public WebAgentUi(HttpResponse response, DesktopSession session)
    {
        _response = response;
        _session = session;
    }

    private void Send(string type, Dictionary<string, object?>? fields = null)
    {
        if (_closed)
            return;
        fields ??= new Dictionary<string, object?>();
        fields["type"] = type;
        lock (_writeLock)
        {
            try
            {
                var json = JsonSerializer.Serialize(fields);
                var bytes = Encoding.UTF8.GetBytes($"data: {json}\n\n");
                _response.Body.WriteAsync(bytes, 0, bytes.Length).GetAwaiter().GetResult();
                _response.Body.FlushAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (
                ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _closed = true;
                Console.Error.WriteLine($"SSE write failed: {ex.Message}");
            }
        }
    }

    public void SendFinal(string answer) => Send("final", new() { ["text"] = answer });

    public void SendError(string message) => Send("error", new() { ["message"] = message });

    public T Status<T>(string text, Func<T> action)
    {
        Send("status", new() { ["text"] = text });
        try
        {
            return action();
        }
        finally
        {
            Send("idle");
        }
    }

    public void Warn(string text) => Send("warn", new() { ["text"] = text });

    public void ToolCall(string name, JsonElement args)
    {
        var rendered = args.GetRawText();
        if (rendered.Length > 500)
            rendered = rendered[..500] + "...";
        Send("tool", new() { ["name"] = name, ["args"] = rendered });
    }

    public void Thought(string text) => Send("thought", new() { ["text"] = text });

    public void Observation(string text) => Send("observation", new() { ["text"] = text });

    public bool Confirm(string question)
    {
        if (_closed)
            return false;
        var id = Guid.NewGuid().ToString("N");
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _session.PendingConfirms[id] = pending;
        Send("confirm", new() { ["id"] = id, ["question"] = question });

        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (!pending.Task.IsCompleted && !_closed && DateTime.UtcNow < deadline)
            pending.Task.Wait(TimeSpan.FromMilliseconds(250));

        _session.PendingConfirms.TryRemove(id, out _);
        if (!pending.Task.IsCompleted)
        {
            Warn("Approval timed out or the window closed; the action was denied.");
            return false;
        }
        return pending.Task.Result;
    }

    public void ReviewIssues(int round, IReadOnlyList<string> issues) =>
        Send("review", new() { ["round"] = round, ["issues"] = issues });

    public void ReviewClean(int round) => Send("review_clean", new() { ["round"] = round });

    public void ReviewCapped(int rounds) =>
        Warn($"Self-review reached the {rounds}-round limit; sending the best draft.");
}
