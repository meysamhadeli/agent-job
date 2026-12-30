const { app, BrowserWindow, dialog, Menu, protocol, session, shell } = require('electron');
const { spawn, spawnSync } = require('node:child_process');
const fs = require('node:fs');
const fsp = require('node:fs/promises');
const http = require('node:http');
const path = require('node:path');

const APP_NAME = 'agent-job';
// The per-user folder keeps its original name so existing installs keep their database,
// CV files and browser profile.
const DATA_FOLDER = 'AgentJob';
const APP_SCHEME = 'app';
const APP_HOST = 'agentjob';
const API_PORT = Number(process.env.AGENTJOB_API_PORT || 5229);
const API_BASE_URL = process.env.AGENTJOB_API_URL || `http://localhost:${API_PORT}`;
const RENDERER_DEV_URL = process.env.VITE_DEV_SERVER_URL || process.env.AGENTJOB_RENDERER_URL || '';
const IS_DEV = !app.isPackaged;

app.setName(APP_NAME);
app.setPath('userData', path.join(app.getPath('appData'), DATA_FOLDER));

const userDataDir = app.getPath('userData');
const customDataDir = process.env.AGENTJOB_DATA_DIR ? path.resolve(process.env.AGENTJOB_DATA_DIR) : null;
const logDir = path.join(userDataDir, 'logs');
const apiLogPath = path.join(logDir, 'api.log');

const gotSingleInstanceLock = app.requestSingleInstanceLock();
let mainWindow = null;
let apiProcess = null;
let apiLogStream = null;
let apiExitInfo = null;
let backendReady = false;
let quitting = false;

const MIME_TYPES = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.map': 'application/json; charset=utf-8',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.gif': 'image/gif',
  '.ico': 'image/x-icon',
  '.webp': 'image/webp',
  '.woff': 'font/woff',
  '.woff2': 'font/woff2',
  '.ttf': 'font/ttf',
  '.txt': 'text/plain; charset=utf-8',
  '.wasm': 'application/wasm',
};

function log(message) {
  console.log(`[desktop] ${message}`);
}

protocol.registerSchemesAsPrivileged([
  {
    scheme: APP_SCHEME,
    privileges: {
      standard: true,
      secure: true,
      supportFetchAPI: true,
      corsEnabled: true,
      stream: true,
    },
  },
]);

if (!gotSingleInstanceLock) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (!mainWindow) return;
    if (mainWindow.isMinimized()) mainWindow.restore();
    mainWindow.show();
    mainWindow.focus();
  });

  app.whenReady().then(start).catch(handleFatalError);
}

app.on('window-all-closed', () => {
  if (process.platform !== 'darwin') app.quit();
});

app.on('activate', () => {
  if (BrowserWindow.getAllWindows().length === 0 && gotSingleInstanceLock) {
    createWindow();
    void (backendReady ? loadRenderer(mainWindow) : ensureBackend().then(() => loadRenderer(mainWindow)));
  }
});

app.on('before-quit', () => {
  quitting = true;
  stopBackend();
});

process.on('exit', () => stopBackend());

async function start() {
  fs.mkdirSync(userDataDir, { recursive: true });
  if (customDataDir) fs.mkdirSync(customDataDir, { recursive: true });
  fs.mkdirSync(logDir, { recursive: true });
  rotateApiLog();

  registerAppProtocol();
  registerDownloadHandler();
  createMenu();
  createWindow();
  await ensureBackend();
  await loadRenderer(mainWindow);
}

function rendererDirectory() {
  return app.isPackaged
    ? path.join(process.resourcesPath, 'renderer')
    : path.join(__dirname, '..', 'build', 'renderer');
}

function registerAppProtocol() {
  protocol.handle(APP_SCHEME, async (request) => {
    const url = new URL(request.url);
    if (url.hostname !== APP_HOST) {
      return new Response('Not found', { status: 404 });
    }
    const root = path.resolve(rendererDirectory());
    let relative = decodeURIComponent(url.pathname || '/');
    if (!relative || relative === '/') relative = '/index.html';
    const target = path.resolve(root, `.${relative}`);
    if (target !== root && !target.startsWith(`${root}${path.sep}`)) {
      return new Response('Forbidden', { status: 403 });
    }
    try {
      const data = await fsp.readFile(target);
      const type = MIME_TYPES[path.extname(target).toLowerCase()] || 'application/octet-stream';
      return new Response(data, { status: 200, headers: { 'content-type': type } });
    } catch {
      return new Response('Not found', { status: 404 });
    }
  });
}

function registerDownloadHandler() {
  session.defaultSession.on('will-download', (_event, item) => {
    const win = BrowserWindow.getFocusedWindow() || mainWindow;
    const fileName = item.getFilename() || 'agentjob-download';
    const savePath = dialog.showSaveDialogSync(win, {
      title: 'Save file',
      defaultPath: path.join(app.getPath('downloads'), fileName),
    });
    if (!savePath) {
      item.cancel();
      return;
    }
    item.setSavePath(savePath);
  });
}

function createMenu() {
  if (IS_DEV) return;
  const template = [
    {
      label: 'File',
      submenu: [{ role: 'quit' }],
    },
    {
      label: 'Edit',
      submenu: [
        { role: 'undo' },
        { role: 'redo' },
        { type: 'separator' },
        { role: 'cut' },
        { role: 'copy' },
        { role: 'paste' },
        { role: 'selectAll' },
      ],
    },
    {
      label: 'View',
      submenu: [
        { role: 'resetZoom' },
        { role: 'zoomIn' },
        { role: 'zoomOut' },
        { type: 'separator' },
        { role: 'togglefullscreen' },
      ],
    },
  ];
  Menu.setApplicationMenu(Menu.buildFromTemplate(template));
}

function createWindow() {
  mainWindow = new BrowserWindow({
    width: 1440,
    height: 920,
    minWidth: 1024,
    minHeight: 680,
    show: false,
    title: APP_NAME,
    backgroundColor: '#101724',
    autoHideMenuBar: true,
    icon: path.join(__dirname, '..', 'assets', 'icon.ico'),
    webPreferences: {
      preload: path.join(__dirname, 'preload.cjs'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: true,
      spellcheck: true,
      additionalArguments: [`--agentjob-api=${API_BASE_URL}`],
    },
  });

  mainWindow.once('ready-to-show', () => mainWindow.show());
  mainWindow.on('closed', () => {
    mainWindow = null;
  });

  mainWindow.webContents.setWindowOpenHandler(({ url }) => {
    openExternal(url);
    return { action: 'deny' };
  });

  mainWindow.webContents.on('will-navigate', (event, targetUrl) => {
    if (!isRendererUrl(targetUrl)) {
      event.preventDefault();
      openExternal(targetUrl);
    }
  });

  mainWindow.webContents.on('did-fail-load', (_event, errorCode, errorDescription, validatedUrl, isMainFrame) => {
    if (!isMainFrame || errorCode === -3) return;
    log(`Renderer failed to load (${errorCode} ${errorDescription}): ${validatedUrl}`);
    dialog.showErrorBox(APP_NAME, `The agent-job interface could not be loaded.\n\n${errorDescription} (${errorCode})`);
    app.quit();
  });

  if (IS_DEV && process.env.AGENTJOB_DEVTOOLS === '1') {
    mainWindow.webContents.openDevTools({ mode: 'detach' });
  }

  void mainWindow.loadURL(loadingPageUrl());
}

function loadingPageUrl() {
  const html = `<!doctype html>
<html>
  <head>
    <meta charset="utf-8" />
    <title>${APP_NAME}</title>
    <style>
      html, body { height: 100%; margin: 0; }
      body { background: #0f1725; color: #e9eef7; font-family: "Segoe UI", sans-serif; display: grid; place-items: center; }
      .box { text-align: center; }
      .ring { width: 34px; height: 34px; margin: 0 auto 18px; border-radius: 50%; border: 3px solid #253044; border-top-color: #f4d35e; animation: spin 0.9s linear infinite; }
      h1 { font-size: 22px; margin: 0 0 6px; letter-spacing: 0.02em; }
      p { margin: 0; color: #8f9bb0; font-size: 13px; }
      @keyframes spin { to { transform: rotate(360deg); } }
    </style>
  </head>
  <body>
    <div class="box">
      <div class="ring"></div>
      <h1>${APP_NAME}</h1>
      <p>Starting the local service…</p>
    </div>
  </body>
</html>`;
  return `data:text/html;charset=utf-8,${encodeURIComponent(html)}`;
}

async function loadRenderer(win) {
  if (!win || win.isDestroyed()) return;
  if (RENDERER_DEV_URL) {
    await win.loadURL(RENDERER_DEV_URL);
  } else {
    await win.loadURL(`${APP_SCHEME}://${APP_HOST}/index.html`);
  }
}

function isRendererUrl(value) {
  if (RENDERER_DEV_URL) {
    try {
      return new URL(value).origin === new URL(RENDERER_DEV_URL).origin;
    } catch {
      return false;
    }
  }
  return value.startsWith(`${APP_SCHEME}://${APP_HOST}/`);
}

function openExternal(value) {
  try {
    const target = new URL(value);
    if (target.protocol === 'http:' || target.protocol === 'https:' || target.protocol === 'mailto:') {
      void shell.openExternal(value);
    }
  } catch {
    // Ignore malformed URLs.
  }
}

async function ensureBackend() {
  if (process.env.AGENTJOB_API_URL) {
    log(`Using external API at ${API_BASE_URL}`);
    await waitForApi(API_BASE_URL, 60000);
    backendReady = true;
    return;
  }

  if (await isApiAlive(API_BASE_URL)) {
    log(`Using already running API at ${API_BASE_URL}`);
    backendReady = true;
    return;
  }

  spawnBackend();
  await waitForApi(API_BASE_URL, 90000);
  backendReady = true;
  log(`Backend ready at ${API_BASE_URL}`);
}

function resolveApiLaunch() {
  if (process.env.AGENTJOB_API_EXE) {
    const exe = path.resolve(process.env.AGENTJOB_API_EXE);
    return { command: exe, args: [], cwd: path.dirname(exe) };
  }

  if (app.isPackaged) {
    const exe = path.join(process.resourcesPath, 'api', 'AgentJob.Api.exe');
    if (!fs.existsSync(exe)) {
      throw new Error(`The bundled agent-job backend was not found at ${exe}.`);
    }
    return { command: exe, args: [], cwd: path.dirname(exe) };
  }

  const apiDir = path.resolve(__dirname, '..', '..', 'AgentJob.Api');
  const project = path.join(apiDir, 'AgentJob.Api.csproj');
  if (!fs.existsSync(project)) {
    throw new Error(`The agent-job API project was not found at ${project}.`);
  }
  return {
    command: 'dotnet',
    args: ['run', '--project', project, '--no-launch-profile', '-c', 'Debug'],
    cwd: apiDir,
  };
}

function spawnBackend() {
  const launch = resolveApiLaunch();
  const env = {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: app.isPackaged ? 'Production' : 'Development',
    ASPNETCORE_URLS: `http://localhost:${API_PORT}`,
    ...(customDataDir ? { Storage__DatabasePath: path.join(customDataDir, 'autojob.db') } : {}),
    DOTNET_CLI_TELEMETRY_OPTOUT: '1',
    DOTNET_NOLOGO: '1',
  };

  log(`Starting backend: ${launch.command} ${launch.args.join(' ')}`);
  apiExitInfo = null;
  apiLogStream = fs.createWriteStream(apiLogPath, { flags: 'a' });
  const stamp = new Date().toISOString();
  apiLogStream.write(`\n[${stamp}] Starting ${launch.command} ${launch.args.join(' ')}\n`);

  apiProcess = spawn(launch.command, launch.args, {
    cwd: launch.cwd,
    env,
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe'],
  });

  apiProcess.stdout.on('data', (chunk) => {
    apiLogStream?.write(chunk);
    process.stdout.write(chunk);
  });
  apiProcess.stderr.on('data', (chunk) => {
    apiLogStream?.write(chunk);
    process.stderr.write(chunk);
  });
  apiProcess.on('error', (error) => {
    apiExitInfo = { code: null, signal: null, error };
    apiLogStream?.write(`Backend spawn error: ${error.message}\n`);
  });
  apiProcess.on('exit', (code, signal) => {
    apiExitInfo = { code, signal };
    apiLogStream?.write(`Backend exited (code=${code}, signal=${signal})\n`);
    log(`Backend exited (code=${code}, signal=${signal})`);
    if (!quitting && backendReady) {
      dialog.showErrorBox(
        APP_NAME,
        `The agent-job backend stopped unexpectedly (code ${code ?? 'unknown'}).\n\nSee ${apiLogPath} for details.`,
      );
      app.quit();
    }
  });
}

function stopBackend() {
  const child = apiProcess;
  apiProcess = null;
  if (child && child.exitCode === null) {
    try {
      if (process.platform === 'win32' && child.pid) {
        spawnSync('taskkill', ['/pid', String(child.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore' });
      } else {
        child.kill('SIGTERM');
      }
    } catch {
      // Already gone.
    }
  }
  if (apiLogStream) {
    try {
      apiLogStream.end();
    } catch {
      // Ignore.
    }
    apiLogStream = null;
  }
}

function isApiAlive(baseUrl) {
  return new Promise((resolve) => {
    let parsed;
    try {
      parsed = new URL('/api/workspaces', baseUrl);
    } catch {
      resolve(false);
      return;
    }
    const request = http.get(parsed, { timeout: 1200 }, (response) => {
      response.resume();
      resolve(response.statusCode === 200);
    });
    request.on('timeout', () => {
      request.destroy();
      resolve(false);
    });
    request.on('error', () => resolve(false));
  });
}

async function waitForApi(baseUrl, timeoutMs) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    if (apiExitInfo) {
      const detail = apiExitInfo.error
        ? apiExitInfo.error.message
        : `exit code ${apiExitInfo.code ?? 'unknown'}`;
      throw new Error(`The agent-job backend did not start (${detail}).\n\n${readApiLogTail()}\nLog file: ${apiLogPath}`);
    }
    if (await isApiAlive(baseUrl)) return;
    await delay(250);
  }
  throw new Error(`The agent-job backend did not become ready at ${baseUrl}.\n\n${readApiLogTail()}\nLog file: ${apiLogPath}`);
}

function delay(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function readApiLogTail() {
  try {
    const content = fs.readFileSync(apiLogPath, 'utf8');
    return content.slice(-4000).trim();
  } catch {
    return '';
  }
}

function rotateApiLog() {
  try {
    if (!fs.existsSync(apiLogPath)) return;
    const stats = fs.statSync(apiLogPath);
    if (stats.size > 5 * 1024 * 1024) {
      fs.renameSync(apiLogPath, `${apiLogPath}.old`);
    }
  } catch {
    // Log rotation is best effort.
  }
}

function handleFatalError(error) {
  log(`Fatal startup error: ${error?.stack || error}`);
  dialog.showErrorBox(APP_NAME, `agent-job could not start.\n\n${error?.message || error}`);
  app.quit();
}
