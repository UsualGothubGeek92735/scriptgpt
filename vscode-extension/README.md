# ScriptGPT for VS Code

The companion extension for [ScriptGPT](https://github.com/UsualGothubGeek92735/scriptgpt), the
local AI coding agent powered by Ollama.

## Features

- **ScriptGPT chat panel** - ask the agent to build, fix, run or research something without
  leaving VS Code. Output streams into the panel.
- **Terminal** - open the full ScriptGPT terminal app.
- **Background jobs** - start a task that keeps running after VS Code closes, and watch its
  status in the ScriptGPT activity-bar view.
- **Permissions** - open the ScriptGPT management/permission menu.
- **Status bar** - one click to open the chat panel.

## Requirements

- VS Code **1.49 or newer** (the extension only uses APIs available since 1.49)
- ScriptGPT installed and available as `scriptgpt` (or set `scriptgpt.executable`)
- Ollama running locally with a model installed (`scriptgpt setup`)

## Settings

| Setting | Default | Description |
|---|---|---|
| `scriptgpt.executable` | `scriptgpt` | ScriptGPT executable or full path |
| `scriptgpt.autoApprove` | `false` | Pass `--yes` (auto-approves risky actions) |
| `scriptgpt.workdir` | first workspace folder | Working directory for tasks |
| `scriptgpt.model` | `""` | Model passed with `--model` (use Select Model) |
| `scriptgpt.reviewRounds` | `6` | Self-review rounds for tasks started from VS Code |

## Commands

- `ScriptGPT: Ask (chat panel)`
- `ScriptGPT: Open Terminal`
- `ScriptGPT: Run Task in Background`
- `ScriptGPT: Refresh Background Jobs`
- `ScriptGPT: Manage Permissions`

## Development

```bash
npm run package     # builds scriptgpt-<version>.vsix
code --install-extension scriptgpt-*.vsix
```

The extension is packaged automatically on every ScriptGPT release and attached to the GitHub
release as a `.vsix` file.
