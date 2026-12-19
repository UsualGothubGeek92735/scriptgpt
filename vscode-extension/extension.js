const vscode = require('vscode');
const { spawn, execFile } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');

let chatPanel;
let currentProcess;
let jobsProvider;
let chatsProvider;
let statusBar;

function activate(context) {
    jobsProvider = new JobsProvider();
    vscode.window.registerTreeDataProvider('scriptgpt.jobsView', jobsProvider);
    chatsProvider = new ChatsProvider();
    vscode.window.registerTreeDataProvider('scriptgpt.chatsView', chatsProvider);

    statusBar = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 50);
    statusBar.text = '$(hubot) ScriptGPT';
    statusBar.tooltip = 'Open the ScriptGPT chat panel';
    statusBar.command = 'scriptgpt.ask';
    statusBar.show();

    context.subscriptions.push(
        vscode.commands.registerCommand('scriptgpt.ask', () => openChat(context)),
        vscode.commands.registerCommand('scriptgpt.terminal', openTerminal),
        vscode.commands.registerCommand('scriptgpt.background', runBackground),
        vscode.commands.registerCommand('scriptgpt.jobs', () => jobsProvider.refresh()),
        vscode.commands.registerCommand('scriptgpt.jobs.open', openJob),
        vscode.commands.registerCommand('scriptgpt.chats', () => chatsProvider.refresh()),
        vscode.commands.registerCommand('scriptgpt.chats.open', openSavedChat),
        vscode.commands.registerCommand('scriptgpt.manage', managePermissions),
        vscode.commands.registerCommand('scriptgpt.selectModel', selectModel),
        vscode.commands.registerCommand('scriptgpt.voice', () => runInTerminal(executable() + ' voice')),
        vscode.commands.registerCommand('scriptgpt.plugins', () => runInTerminal(executable() + ' plugins')),
        vscode.commands.registerCommand('scriptgpt.companion', openCompanion),
        vscode.commands.registerCommand('scriptgpt.lofi', () => runInTerminal(executable() + ' lofi')),
        vscode.commands.registerCommand('scriptgpt.openDesktop', () => launchDetached(executable(), ['--desktop'])),
        vscode.commands.registerCommand('scriptgpt.update', () => runInTerminal(executable() + ' update')),
        statusBar
    );
}

function deactivate() {
    if (currentProcess) {
        currentProcess.kill();
    }
}

function configDir() {
    if (process.env.SCRIPTGPT_CONFIG_DIR) {
        return process.env.SCRIPTGPT_CONFIG_DIR;
    }
    if (process.platform === 'win32') {
        return path.join(process.env.APPDATA || '', 'scriptgpt');
    }
    return path.join(os.homedir(), '.config', 'scriptgpt');
}

function executable() {
    const configured = vscode.workspace.getConfiguration('scriptgpt').get('executable') || 'scriptgpt';
    if (configured !== 'scriptgpt') {
        return configured;
    }
    const local = process.platform === 'win32'
        ? path.join(process.env.LOCALAPPDATA || '', 'ScriptGPT', 'bin', 'scriptgpt.cmd')
        : path.join(os.homedir(), '.local', 'bin', 'scriptgpt');
    return fs.existsSync(local) ? local : configured;
}

function workdir() {
    const configured = vscode.workspace.getConfiguration('scriptgpt').get('workdir');
    if (configured) {
        return configured;
    }
    const folder = vscode.workspace.workspaceFolders && vscode.workspace.workspaceFolders[0];
    return folder ? folder.uri.fsPath : os.homedir();
}

function spawnScriptGPT(args) {
    return spawn(executable(), args, {
        cwd: workdir(),
        env: process.env,
        shell: process.platform === 'win32',
    });
}

function stripAnsi(text) {
    return String(text)
        .replace(/\x1b\[[0-9;?]*[a-zA-Z]/g, '')
        .replace(/\x1b\][^\x07]*\x07/g, '');
}

function openTerminal() {
    const terminal = vscode.window.createTerminal({ name: 'ScriptGPT', cwd: workdir() });
    terminal.show();
    terminal.sendText(executable());
}

function modelArgs() {
    const model = vscode.workspace.getConfiguration('scriptgpt').get('model');
    return model ? ['--model', model] : [];
}

function modelLabel() {
    return vscode.workspace.getConfiguration('scriptgpt').get('model') || 'Ollama';
}

function runInTerminal(command) {
    const terminal = vscode.window.createTerminal({ name: 'ScriptGPT', cwd: workdir() });
    terminal.show();
    terminal.sendText(command);
}

function launchDetached(command, args) {
    try {
        const child = spawn(command, args, {
            cwd: workdir(),
            detached: true,
            stdio: 'ignore',
            shell: process.platform === 'win32',
        });
        child.unref();
    } catch (error) {
        vscode.window.showErrorMessage('Could not launch ' + command + ': ' + error.message);
    }
}

function selectModel() {
    execFile(
        executable(),
        ['models'],
        { cwd: workdir(), shell: process.platform === 'win32' },
        (error, stdout, stderr) => {
            if (error) {
                vscode.window.showErrorMessage('Could not list models: ' + (stderr || error.message));
                return;
            }
            const models = String(stdout)
                .split('\n')
                .map((line) => line.trim())
                .filter(Boolean);
            if (models.length === 0) {
                vscode.window.showWarningMessage('No Ollama models installed. Run scriptgpt setup first.');
                return;
            }
            vscode.window.showQuickPick(models, { placeHolder: 'Model for ScriptGPT' }).then((choice) => {
                if (!choice) {
                    return;
                }
                vscode.workspace
                    .getConfiguration('scriptgpt')
                    .update('model', choice, vscode.ConfigurationTarget.Global);
                vscode.window.showInformationMessage('ScriptGPT model: ' + choice);
            });
        }
    );
}

function openCompanion() {
    const companion = process.platform === 'win32'
        ? path.join(process.env.LOCALAPPDATA || '', 'ScriptGPT Companion', 'scriptgpt-companion.exe')
        : path.join(os.homedir(), '.local', 'bin', 'scriptgpt-companion');
    if (fs.existsSync(companion)) {
        launchDetached(companion, ['--gui']);
    } else {
        runInTerminal('scriptgpt-companion');
    }
}

function runBackground() {
    vscode.window.showInputBox({
        prompt: 'Task to run in the background (it keeps running after VS Code closes)',
        placeHolder: 'e.g. run the tests and fix the failures',
    }).then((task) => {
        if (!task) {
            return;
        }
        const child = spawnScriptGPT(['bg', '--workdir', workdir(), task]);
        let output = '';
        child.stdout.on('data', (data) => (output += data));
        child.stderr.on('data', (data) => (output += data));
        child.on('error', (error) => {
            vscode.window.showErrorMessage('ScriptGPT could not start: ' + error.message);
        });
        child.on('close', (code) => {
            jobsProvider.refresh();
            if (code === 0) {
                vscode.window.showInformationMessage('ScriptGPT background job started.');
            } else {
                vscode.window.showErrorMessage('ScriptGPT failed: ' + stripAnsi(output).trim());
            }
        });
    });
}

function openJob(job) {
    const terminal = vscode.window.createTerminal({ name: 'ScriptGPT job ' + job.id, cwd: job.workdir || workdir() });
    terminal.show();
    terminal.sendText(`${executable()} jobs ${job.id}`);
}

function managePermissions() {
    const terminal = vscode.window.createTerminal({ name: 'ScriptGPT permissions', cwd: workdir() });
    terminal.show();
    terminal.sendText(`${executable()} manage`);
}

function openChat(context) {
    if (chatPanel) {
        chatPanel.reveal();
        return;
    }
    chatPanel = vscode.window.createWebviewPanel(
        'scriptgpt.chat',
        'ScriptGPT',
        vscode.ViewColumn.One,
        { enableScripts: true, retainContextWhenHidden: true }
    );
    chatPanel.webview.html = chatHtml(chatPanel.webview);

    chatPanel.onDidDispose(() => {
        chatPanel = undefined;
        if (currentProcess) {
            currentProcess.kill();
            currentProcess = undefined;
        }
    }, null, context.subscriptions);

    chatPanel.webview.onDidReceiveMessage((message) => {
        if (message.type === 'run') {
            runTask(message.task);
        } else if (message.type === 'stop') {
            if (currentProcess) {
                currentProcess.kill();
            }
        }
    }, null, context.subscriptions);
}

function post(message) {
    if (chatPanel) {
        chatPanel.webview.postMessage(message);
    }
}

function runTask(task) {
    if (currentProcess) {
        post({ type: 'output', text: 'A task is already running. Stop it first.\n' });
        return;
    }
    const autoApprove = vscode.workspace.getConfiguration('scriptgpt').get('autoApprove');
    const rounds = vscode.workspace.getConfiguration('scriptgpt').get('reviewRounds') || 6;
    const args = ['--workdir', workdir(), '--max-review-rounds', String(rounds), ...modelArgs()];
    if (autoApprove) {
        args.push('--yes');
    }
    args.push(task);

    post({ type: 'start' });
    const child = spawnScriptGPT(args);
    currentProcess = child;
    const forward = (data) => post({ type: 'output', text: stripAnsi(data.toString()) });
    child.stdout.on('data', forward);
    child.stderr.on('data', forward);
    child.on('error', (error) => {
        currentProcess = undefined;
        post({ type: 'output', text: 'Failed to start ScriptGPT: ' + error.message + '\n' });
        post({ type: 'done', code: -1 });
    });
    child.on('close', (code) => {
        currentProcess = undefined;
        post({ type: 'done', code });
        jobsProvider.refresh();
        chatsProvider.refresh();
    });
}

class JobsProvider {
    constructor() {
        this._onDidChange = new vscode.EventEmitter();
        this.onDidChangeTreeData = this._onDidChange.event;
    }

    refresh() {
        this._onDidChange.fire();
    }

    getTreeItem(element) {
        return element;
    }

    getChildren(element) {
        if (element) {
            return [];
        }
        const directory = path.join(configDir(), 'jobs');
        if (!fs.existsSync(directory)) {
            return [];
        }
        const items = [];
        for (const file of fs.readdirSync(directory).filter((name) => name.endsWith('.json'))) {
            try {
                const job = JSON.parse(fs.readFileSync(path.join(directory, file), 'utf8'));
                const item = new vscode.TreeItem(job.task || job.id, vscode.TreeItemCollapsibleState.None);
                item.description = job.status;
                item.tooltip = `${job.task}\nstatus: ${job.status}\nmodel: ${job.model}\nworkdir: ${job.workdir}`;
                item.contextValue = 'scriptgptJob';
                item.iconPath = new vscode.ThemeIcon(
                    job.status === 'done' ? 'pass' : job.status === 'error' ? 'error' : 'sync~spin'
                );
                item.command = {
                    command: 'scriptgpt.jobs.open',
                    title: 'Open job',
                    arguments: [job],
                };
                items.push(item);
            } catch (error) {
                // Ignore a job file that is being written.
            }
        }
        return items.sort((a, b) => String(a.label).localeCompare(String(b.label)));
    }
}

class ChatsProvider {
    constructor() {
        this._onDidChange = new vscode.EventEmitter();
        this.onDidChangeTreeData = this._onDidChange.event;
    }

    refresh() {
        this._onDidChange.fire();
    }

    getTreeItem(element) {
        return element;
    }

    getChildren(element) {
        if (element) {
            return [];
        }
        const directory = path.join(configDir(), 'chats');
        if (!fs.existsSync(directory)) {
            return [];
        }
        const items = [];
        for (const file of fs.readdirSync(directory).filter((name) => name.endsWith('.json'))) {
            try {
                const chat = JSON.parse(fs.readFileSync(path.join(directory, file), 'utf8'));
                const item = new vscode.TreeItem(
                    chat.title || chat.id || file,
                    vscode.TreeItemCollapsibleState.None
                );
                item.description = chat.updatedAt ? new Date(chat.updatedAt).toLocaleString() : '';
                item.tooltip = `${(chat.messages || []).length} messages`;
                item.contextValue = 'scriptgptChat';
                item.iconPath = new vscode.ThemeIcon('comment-discussion');
                item.command = {
                    command: 'scriptgpt.chats.open',
                    title: 'Open chat',
                    arguments: [chat],
                };
                items.push(item);
            } catch (error) {
                // Ignore a chat file that is being written.
            }
        }
        return items.sort((a, b) => String(b.description).localeCompare(String(a.description)));
    }
}

function openSavedChat(chat) {
    const panel = vscode.window.createWebviewPanel(
        'scriptgpt.savedChat',
        chat.title || 'ScriptGPT chat',
        vscode.ViewColumn.One,
        { enableScripts: false }
    );
    const escape = (value) =>
        String(value == null ? '' : value)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;');
    const messages = (chat.messages || [])
        .map(
            (message) => `
        <div class="message ${escape(message.role)}">
          <div class="role">${escape(message.role)}</div>
          <pre>${escape(message.text)}</pre>
        </div>`
        )
        .join('');
    panel.webview.html = `<!DOCTYPE html><html><head><meta charset="utf-8"><style>
      body { padding: 16px; font-family: var(--vscode-font-family); color: var(--vscode-foreground); }
      h2 { margin: 0 0 12px; }
      .message { border: 1px solid var(--vscode-panel-border); border-radius: 8px; padding: 8px 12px; margin: 8px 0; }
      .message.user { border-color: var(--vscode-focusBorder); }
      .role { font-size: 10px; text-transform: uppercase; color: var(--vscode-descriptionForeground); margin-bottom: 4px; }
      pre { margin: 0; white-space: pre-wrap; word-break: break-word; font-family: var(--vscode-editor-font-family); }
    </style></head><body><h2>${escape(chat.title)}</h2>${messages}</body></html>`;
}

function chatHtml(webview) {
    const nonce = Array.from({ length: 24 }, () =>
        'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'[
            Math.floor(Math.random() * 62)
        ]).join('');
    return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="UTF-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'nonce-${nonce}'; script-src 'nonce-${nonce}';">
<meta name="viewport" content="width=device-width, initial-scale=1.0">
<style nonce="${nonce}">
  :root { color-scheme: light dark; }
  body {
    margin: 0; padding: 14px; height: 100vh; box-sizing: border-box;
    display: flex; flex-direction: column; gap: 10px;
    font-family: var(--vscode-font-family); color: var(--vscode-foreground);
  }
  header { display: flex; align-items: baseline; gap: 10px; }
  header h1 { font-size: 15px; margin: 0; font-weight: 600; }
  header span { color: var(--vscode-descriptionForeground); font-size: 11px; }
  #log {
    flex: 1; overflow: auto; margin: 0; padding: 12px;
    background: var(--vscode-editor-background);
    border: 1px solid var(--vscode-panel-border); border-radius: 8px;
    font-family: var(--vscode-editor-font-family);
    font-size: var(--vscode-editor-font-size);
    white-space: pre-wrap; word-break: break-word; line-height: 1.5;
  }
  .composer {
    display: flex; gap: 8px; align-items: flex-end;
    border: 1px solid var(--vscode-panel-border); border-radius: 8px; padding: 8px;
    background: var(--vscode-input-background);
  }
  textarea {
    flex: 1; resize: none; min-height: 38px; max-height: 160px;
    background: transparent; color: var(--vscode-input-foreground);
    border: none; outline: none; font: inherit; padding: 6px;
  }
  button {
    border: none; border-radius: 6px; padding: 7px 12px; cursor: pointer;
    background: var(--vscode-button-background); color: var(--vscode-button-foreground);
    font: inherit;
  }
  button:hover { background: var(--vscode-button-hoverBackground); }
  button.secondary {
    background: var(--vscode-button-secondaryBackground);
    color: var(--vscode-button-secondaryForeground);
  }
  button:disabled { opacity: .5; cursor: default; }
  #log::after {
    content: '▍';
    color: var(--vscode-focusBorder);
    animation: blink 1s steps(1) infinite;
  }
  body:not(.running) #log::after { content: ''; }
  @keyframes blink { 50% { opacity: 0; } }
  .chips { display: flex; flex-wrap: wrap; gap: 6px; }
  .chip {
    font-size: 11px; padding: 3px 9px; border-radius: 999px;
    background: var(--vscode-badge-background); color: var(--vscode-badge-foreground);
  }
  .hint { color: var(--vscode-descriptionForeground); font-size: 11px; }
</style>
</head>
<body>
  <header><h1>ScriptGPT</h1><span>local AI agent · ${modelLabel()}</span></header>
  <pre id="log">Ready. Ask ScriptGPT to build, fix, run or research something.</pre>
  <div class="chips">
    ${['/debug', '/ssh-debug', '/test', '/review', '/security', '/optimize', '/scan']
        .map((command) => `<button class="chip" data-command="${command}">${command}</button>`)
        .join('')}
  </div>
  <div class="composer">
    <textarea id="input" rows="2" placeholder="Ask ScriptGPT…"></textarea>
    <button id="send">Send</button>
    <button id="stop" class="secondary" disabled>Stop</button>
  </div>
  <div class="hint">Enter sends · Shift+Enter adds a line · chips fill a task command · risky actions follow your ScriptGPT permissions</div>
  <script nonce="${nonce}">
    const vscode = acquireVsCodeApi();
    const log = document.getElementById('log');
    const input = document.getElementById('input');
    const send = document.getElementById('send');
    const stop = document.getElementById('stop');
    let running = false;

    function append(text) {
      log.textContent += text;
      log.scrollTop = log.scrollHeight;
    }

    function setRunning(value) {
      running = value;
      send.disabled = value;
      stop.disabled = !value;
      document.body.classList.toggle('running', value);
    }

    function submit() {
      const task = input.value.trim();
      if (!task || running) return;
      append('\\n\\n> ' + task + '\\n\\n');
      input.value = '';
      vscode.postMessage({ type: 'run', task });
    }

    send.onclick = submit;
    stop.onclick = () => vscode.postMessage({ type: 'stop' });
    document.querySelectorAll('.chip').forEach((chip) => {
      chip.onclick = () => {
        input.value = chip.dataset.command + ' ';
        input.focus();
      };
    });
    input.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' && !event.shiftKey) {
        event.preventDefault();
        submit();
      }
    });

    window.addEventListener('message', (event) => {
      const message = event.data;
      if (message.type === 'output') append(message.text);
      else if (message.type === 'start') setRunning(true);
      else if (message.type === 'done') { setRunning(false); append('\\n[finished' + (message.code === 0 ? '' : ' with code ' + message.code) + ']\\n'); }
    });
  </script>
</body>
</html>`;
}

module.exports = { activate, deactivate };
