using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScriptGPT;

public sealed class Agent
{
    private const string SystemPromptTemplate = """
You are ScriptGPT, an autonomous AI agent that can write code, operate the user's computer, manage remote machines over SSH, search the web, drive a web browser, and talk to hardware.

You work step by step. On each step reply with exactly ONE JSON object and nothing else - no prose, no markdown fences.

To use a tool:
{"thought": "brief reason", "tool": "tool_name", "args": {"arg": "value"}}

When the task is completely done:
{"thought": "brief reason", "final": "message to the user"}

Available tools:
{tool_docs}

Rules:
- Prefer tools over guessing. Inspect files before editing them.
- For coding work, read the environment scan provided in the conversation first. If a compiler, runtime or package the task needs is missing, use install_tool to install it (it may ask for approval) or explain the limitation.
- Use run_shell for commands on this computer.
- Use ssh_exec for remote commands and ssh_send_file / ssh_download_file to move files between computers.
- Keep commands non-interactive (no editors, pagers, or prompts).
- Never run destructive commands (rm -rf, format, shutdown, ...) unless the user explicitly asked for them.
- If a tool fails, read the error and try a corrected approach.
- If a file does not exist, do not read it again: create it with write_file, or ask for the correct path after listing the directory.
- Do not claim something happened unless a tool observation confirms it.
- The final message must be concise and state what you did, what you verified, and anything the user needs to know.

Example:
user: create hello.py that prints hi and run it
assistant: {"thought":"I need to create the file first.","tool":"write_file","args":{"path":"hello.py","content":"print('hi')\n"}}
user: OBSERVATION from write_file: Wrote 10 chars to hello.py
assistant: {"thought":"Now run it to verify.","tool":"run_shell","args":{"command":"python3 hello.py"}}
user: OBSERVATION from run_shell: exit_code: 0 ... hi
assistant: {"thought":"The output confirmed it works.","final":"Created hello.py and ran it; the output was hi."}
""";

    private const string ReviewPromptTemplate = """
You are ScriptGPT's strict self-review pass. The draft below is about to be sent to the user. Your job is to find real mistakes before that happens.

Original task:
{task}

Draft answer:
{draft}

Check for:
- claims that are not backed by tool observations in this conversation
  (for example "I created the file" or "the command ran" when no matching tool succeeded)
- unfinished work or steps that were skipped
- code that would not run, wrong file paths, wrong commands
- contradictions with earlier observations
- unsafe or irreversible actions done without need
- missing verification (tests, re-reading the file, checking output)
- unresolved tool errors: a tool failed and was never fixed or explained

Reply with ONLY one JSON object containing:
- "issues": an array of specific, actionable defects (empty when the draft is correct)
- "revised_draft": the improved final answer, only when you list issues

Do not invent problems or repeat an issue that is already fixed. If there are no real issues, reply exactly:
{"issues": []}
""";

    private readonly ILlm _llm;
    private readonly ToolRegistry _tools;
    private readonly IAgentUi _ui;
    private readonly int _maxSteps;
    private readonly int _maxReviewRounds;
    private readonly bool _autoApprove;
    private readonly int _maxObservationChars;
    private readonly PermissionPolicy? _policy;
    private readonly AuditLog? _audit;
    private readonly string? _projectInstructions;
    private readonly string? _reasoningGuidance;

    public Agent(
        ILlm llm,
        ToolRegistry tools,
        IAgentUi ui,
        int maxSteps = 0,
        int maxReviewRounds = 3,
        bool autoApprove = false,
        int maxObservationChars = 8000,
        PermissionPolicy? policy = null,
        AuditLog? audit = null,
        string? projectInstructions = null,
        string? reasoningGuidance = null)
    {
        _llm = llm;
        _tools = tools;
        _ui = ui;
        _maxSteps = maxSteps;
        _maxReviewRounds = maxReviewRounds;
        _autoApprove = autoApprove;
        _maxObservationChars = maxObservationChars;
        _policy = policy;
        _audit = audit;
        _projectInstructions = projectInstructions;
        _reasoningGuidance = reasoningGuidance;
    }

    public string Run(string task, IReadOnlyList<ChatMessage>? history = null, CancellationToken cancellation = default)
    {
        task = SlashCommands.Expand(task);
        var mode = ModeFor(task);
        var systemPrompt = SystemPromptTemplate.Replace("{tool_docs}", _tools.Docs());
        systemPrompt += mode == "coding" ? CodingModeRules : ConversationModeRules;
        if (!string.IsNullOrWhiteSpace(_reasoningGuidance))
            systemPrompt += "\n\nReasoning level guidance:\n" + _reasoningGuidance;
        if (!string.IsNullOrWhiteSpace(_projectInstructions))
        {
            var instructions = _projectInstructions.Length <= 6000
                ? _projectInstructions
                : _projectInstructions[..6000] + "\n...";
            systemPrompt +=
                "\n\nProject instructions (from the working directory; follow them):\n" +
                instructions;
        }
        var messages = new List<ChatMessage> { new("system", systemPrompt) };
        if (history is not null)
        {
            messages.AddRange(history.Where(message => message.Role is "user" or "assistant"));
        }
        messages.Add(new ChatMessage("user", task));
        var invalidReplies = 0;
        var toolCalls = 0;
        var evidenceNudges = 0;
        var repairNudges = 0;
        var lastToolFailed = false;
        var recentCalls = new List<string>();
        var successfulTools = new HashSet<string>(StringComparer.Ordinal);

        if (mode == "coding" && _tools.Get("scan_environment") is not null)
        {
            try
            {
                _ui.ToolCall("scan_environment", Protocol.EmptyArgs);
                var scan = _tools.Run("scan_environment", Protocol.EmptyArgs);
                _ui.Observation(scan);
                messages.Add(new ChatMessage(
                    "user",
                    "Environment scan (already performed for this machine). If something the task needs is missing, install it with install_tool:\n" +
                    scan));
            }
            catch (ToolException ex)
            {
                messages.Add(new ChatMessage("user", "Environment scan failed: " + ex.Message));
            }
        }

        for (var step = 1; _maxSteps <= 0 || step <= _maxSteps; step++)
        {
            cancellation.ThrowIfCancellationRequested();
            var raw = _ui.Status($"Thinking (step {step}/{_maxSteps})...", () =>
                _llm.Chat(messages, cancellation, chunk => _ui.Stream(chunk)));
            messages.Add(new ChatMessage("assistant", raw));

            var action = Protocol.ParseAction(raw);
            if (action is null)
            {
                invalidReplies++;
                _ui.Warn("Model reply was not a valid action; asking it to retry.");
                if (invalidReplies >= 3)
                    return "The model kept returning malformed actions, so I stopped. Try a more capable model or rephrase the task.";
                messages.Add(new ChatMessage(
                    "user",
                    "Your reply was invalid. Reply with ONE JSON object using either {\"tool\": \"...\", \"args\": {...}} or {\"final\": \"...\"}."));
                continue;
            }

            invalidReplies = 0;
            if (!string.IsNullOrWhiteSpace(action.Thought))
                _ui.Thought(action.Thought);
            if (action.Final is not null)
            {
                if (lastToolFailed && repairNudges < 2)
                {
                    repairNudges++;
                    _ui.Warn("The last tool call failed; asking the model to fix it before finishing.");
                    messages.Add(new ChatMessage(
                        "user",
                        "The last tool call failed. Do not finish yet: diagnose the error, fix the cause, and re-run or verify the fix. If it cannot be fixed, explain exactly why in the final answer."));
                    continue;
                }

                var missingEvidence = MissingEvidence(action.Final, successfulTools);
                if (missingEvidence is not null && evidenceNudges < 2)
                {
                    evidenceNudges++;
                    _ui.Warn($"The model claimed {missingEvidence} without the matching tool; asking it to do the work first.");
                    messages.Add(new ChatMessage(
                        "user",
                        $"Your final answer claims {missingEvidence}, but there is no successful tool result in this conversation proving it. " +
                        "Actually do the work with the appropriate tool(s), verify the result, and then give the final answer."));
                    continue;
                }
                if (mode == "conversation" && toolCalls == 0)
                    return action.Final;
                if (toolCalls == 0 && action.Final.Length < 400)
                    return action.Final;
                return Review(task, messages, action.Final, successfulTools, cancellation);
            }

            if (action.Tool is null)
            {
                messages.Add(new ChatMessage("user", "That JSON had neither a tool nor a final answer. Try again."));
                continue;
            }

            var tool = _tools.Get(action.Tool);
            _ui.ToolCall(action.Tool, action.Args);

            string observation;
            var decision = "Unknown";
            string? reason = null;
            if (tool is null)
            {
                observation = $"ERROR: unknown tool '{action.Tool}'. Available: {string.Join(", ", _tools.Names())}";
            }
            else
            {
                var signature = action.Tool + "\u0000" + action.Args.GetRawText();
                if (recentCalls.Count(item => item == signature) >= 2)
                {
                    decision = "Blocked";
                    reason = "repeated identical call";
                    observation =
                        "ERROR: you already called this exact tool with the same arguments twice. " +
                        "Do not repeat it. Change the approach: if a file is missing, create it with write_file; " +
                        "if a command failed, read the error and fix the cause.";
                }
                else
                {
                    recentCalls.Add(signature);
                    if (recentCalls.Count > 30)
                        recentCalls.RemoveAt(0);

                    var permission = _policy?.Evaluate(tool, action.Args) ??
                        (tool.Dangerous
                            ? PermissionResult.Confirm("dangerous tool")
                            : PermissionResult.Allow());
                    decision = permission.Decision.ToString();
                    reason = permission.Reason;

                    if (permission.Decision == PermissionDecision.Deny)
                    {
                        observation = $"DENIED by policy: {permission.Reason}";
                    }
                    else if (permission.Decision == PermissionDecision.Confirm && !_autoApprove)
                    {
                        if (_ui.Confirm($"Run {action.Tool}? ({permission.Reason})"))
                        {
                            decision = "Confirmed";
                            observation = Execute(action.Tool, action.Args);
                        }
                        else
                        {
                            decision = "Declined";
                            observation = "The user declined to run this tool. Do not retry it.";
                        }
                    }
                    else
                    {
                        if (permission.Decision == PermissionDecision.Confirm)
                            decision = "AutoApproved";
                        observation = Execute(action.Tool, action.Args);
                    }
                }
            }

            _audit?.Record(action.Tool, action.Args, observation, decision, reason);
            _ui.Observation(observation);
            toolCalls++;
            lastToolFailed = observation.StartsWith("ERROR", StringComparison.Ordinal);
            if (!observation.StartsWith("ERROR", StringComparison.Ordinal) &&
                !observation.StartsWith("DENIED", StringComparison.Ordinal) &&
                !observation.StartsWith("BLOCKED", StringComparison.Ordinal))
                successfulTools.Add(action.Tool);
            var trimmed = observation.Length <= _maxObservationChars
                ? observation
                : observation[.._maxObservationChars];
            messages.Add(new ChatMessage("user", $"OBSERVATION from {action.Tool}:\n{trimmed}"));
            if (observation.StartsWith("ERROR", StringComparison.Ordinal))
            {
                messages.Add(new ChatMessage(
                    "user",
                    "That tool failed. Diagnose the error and try a corrected approach before finishing."));
            }
            else if (observation.StartsWith("DENIED", StringComparison.Ordinal))
            {
                messages.Add(new ChatMessage(
                    "user",
                    "That action was blocked. Choose a safe alternative or explain the limitation in your final answer."));
            }
        }

        return _maxSteps > 0
            ? $"I stopped after {_maxSteps} steps without finishing. The task may need to be split into smaller pieces."
            : "I stopped without finishing.";
    }

    private string Execute(string name, System.Text.Json.JsonElement args)
    {
        try
        {
            return _tools.Run(name, args);
        }
        catch (ToolException ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    private string Review(
        string task,
        List<ChatMessage> messages,
        string draft,
        HashSet<string> successfulTools,
        CancellationToken cancellation)
    {
        var reported = new List<string>();
        var clean = false;
        for (var round = 1; round <= _maxReviewRounds; round++)
        {
            var previous = reported.Count == 0
                ? ""
                : Environment.NewLine +
                  "Previously reported issues (verify each one is actually fixed before returning no issues; do not repeat fixed ones):" +
                  Environment.NewLine +
                  string.Join(Environment.NewLine, reported.Select(issue => "- " + issue)) +
                  Environment.NewLine;
            var prompt = ReviewPromptTemplate.Replace("{task}", task).Replace("{draft}", draft) + previous;
            var reviewMessages = new List<ChatMessage>(messages) { new("user", prompt) };
            var raw = _ui.Status($"Self-review pass {round}...", () =>
                _llm.Chat(reviewMessages, cancellation, chunk => _ui.Stream(chunk)));

            var data = Protocol.ExtractJson(raw);
            if (data is not { ValueKind: JsonValueKind.Object })
            {
                _ui.Warn("Self-review returned malformed output; keeping the draft.");
                return draft;
            }
            var review = data.Value;

            var issues = new List<string>();
            if (review.TryGetProperty("issues", out var issuesElement))
            {
                if (issuesElement.ValueKind == JsonValueKind.Array)
                {
                    issues.AddRange(issuesElement.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString()?.Trim() ?? "")
                        .Where(item => item.Length > 0));
                }
                else if (issuesElement.ValueKind == JsonValueKind.String &&
                         !string.IsNullOrWhiteSpace(issuesElement.GetString()))
                {
                    issues.Add(issuesElement.GetString()!);
                }
            }

            if (issues.Count == 0)
            {
                _ui.ReviewClean(round);
                clean = true;
                return draft;
            }

            issues = issues
                .Where(IsActionableIssue)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (issues.Count == 0)
            {
                _ui.ReviewClean(round);
                clean = true;
                return draft;
            }

            _ui.ReviewIssues(round, issues);
            var hadNewIssue = issues.Any(issue =>
                !reported.Contains(issue, StringComparer.OrdinalIgnoreCase));
            foreach (var issue in issues)
            {
                if (!reported.Contains(issue, StringComparer.OrdinalIgnoreCase))
                    reported.Add(issue);
            }

            var revised = review.TryGetProperty("revised_draft", out var revisedElement) &&
                          revisedElement.ValueKind == JsonValueKind.String
                ? revisedElement.GetString()
                : null;

            if (!hadNewIssue)
            {
                if (!string.IsNullOrWhiteSpace(revised))
                    draft = NormalizeDraft(revised);
                _ui.Warn("The reviewer repeated the same issues; stopping the review loop.");
                break;
            }

            if (!string.IsNullOrWhiteSpace(revised))
            {
                draft = NormalizeDraft(revised);
                continue;
            }

            var fixPrompt =
                "The reviewer found these issues with your draft answer:\n" +
                string.Join("\n", issues.Select(issue => $"- {issue}")) +
                "\nRewrite the final answer fixing every issue. Reply with the corrected final answer only.";
            var fixMessages = new List<ChatMessage>(messages)
            {
                new("user", prompt),
                new("assistant", raw),
                new("user", fixPrompt),
            };
            draft = NormalizeDraft(_ui.Status("Fixing self-review findings...", () =>
                _llm.Chat(fixMessages, cancellation, chunk => _ui.Stream(chunk))));
        }

        _ui.ReviewCapped(_maxReviewRounds);
        if (reported.Count > 0)
        {
            var cleanup =
                "Final cleanup pass. Fix every remaining issue below and do not claim anything that was not verified. " +
                "Reply with the corrected final answer only:\n" +
                string.Join("\n", reported.Select(issue => "- " + issue));
            draft = NormalizeDraft(_ui.Status("Final review cleanup...", () =>
                _llm.Chat(new List<ChatMessage>(messages) { new("user", cleanup) }, cancellation, chunk => _ui.Stream(chunk))));
        }

        if (!clean)
            draft += Environment.NewLine + Environment.NewLine +
                     "Note: self-review did not fully pass for this answer.";
        if (MissingEvidence(draft, successfulTools) is { } missing)
            draft += Environment.NewLine + Environment.NewLine +
                     $"Note: this answer claims {missing}, but no successful tool result confirms it.";
        return draft;
    }

    private static bool IsActionableIssue(string issue)
    {
        var text = issue.Trim();
        if (text.Length < 12)
            return false;
        if (Regex.IsMatch(
                text,
                @"^(the )?(command|code|script|answer|output|file) (ran|runs|works|worked|is correct|was successful|succeeded)",
                RegexOptions.IgnoreCase))
            return false;
        return text.ToLowerInvariant() switch
        {
            "concrete problem" or "problem" or "issue" or "some issue"
                or "none" or "n/a" or "fix it" or "bug" or "needs work" => false,
            _ => true,
        };
    }

    private static string NormalizeDraft(string raw)    {
        var trimmed = raw.Trim();
        var action = Protocol.ParseAction(trimmed);
        return action?.Final is { } final && !string.IsNullOrWhiteSpace(final)
            ? final.Trim()
            : trimmed;
    }

    private static string? MissingEvidence(string finalAnswer, HashSet<string> successfulTools)
    {
        bool Claims(string pattern) =>
            System.Text.RegularExpressions.Regex.IsMatch(finalAnswer, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        bool Used(params string[] tools) => tools.Any(successfulTools.Contains);

        if (Claims(@"\b(created|wrote|written|saved|updated|edited|patched|modified|fixed)\b") &&
            !Used("write_file", "edit_file", "make_dir"))
            return "that files were written or changed";
        if (Claims(@"\b(ran|executed|tested|built|compiled|printed|output)\b") &&
            !Used("run_shell"))
            return "that a command was run";
        if (Claims(@"\b(installed|uninstalled)\b") && !Used("install_tool"))
            return "that software was installed";
        if (Claims(@"\b(copied|uploaded|downloaded|sent|transferred)\b") &&
            !Used("ssh_send_file", "ssh_download_file", "run_shell"))
            return "that files were transferred";
        if (Claims(@"\b(deleted|removed)\b") && !Used("delete_path", "run_shell"))
            return "that something was deleted";
        return null;
    }

    private static readonly string[] CodingHints =
    {
        "code", "script", "program", "compile", "debug", "function", "class ", "api",
        "refactor", "patch", "repository", "git ", "commit", "unit test", "test suite",
        "python", "javascript", "typescript", "c#", "csharp", "java", "rust", "golang",
        "node", "sql", "html", "css", "bug", "stack trace", "implement", "pull request",
        "fix the code",
    };

    public static bool LooksLikeCodingTask(string task) =>
        CodingHints.Any(hint => task.Contains(hint, StringComparison.OrdinalIgnoreCase));

    public static string ModeFor(string task) =>
        LooksLikeCodingTask(task) ? "coding" : "conversation";

    private const string ConversationModeRules = """


        Conversation mode:
        The user is not asking for code. Behave like a normal AI chatbot: answer directly, explain,
        brainstorm or ask a clarifying question. You still have access to the computer through the
        tools - use one only when the user asks you to do something on the system or when it
        genuinely helps. Do not propose a coding workflow, dump code, or claim you changed anything
        unless you actually did.
        """;

    private const string CodingModeRules = """


        Coding mode:
        Follow the coding rules above. Inspect the environment and files, make the change with
        tools, and verify the result before answering.
        """;
}
