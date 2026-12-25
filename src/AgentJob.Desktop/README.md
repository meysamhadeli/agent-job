# AgentJob Desktop

Windows desktop build of AgentJob. Electron wraps the existing React interface
and starts the C# ASP.NET Core API as a local child process, so one installer
provides the full app.

## Architecture

- `electron/main.cjs` — creates the window, serves the built React bundle over
  the custom `app://agentjob` protocol, starts/stops the bundled API, opens
  external links in the default browser, and shows a save dialog for downloads.
- `electron/preload.cjs` — exposes the local API URL to the renderer as
  `window.agentJobDesktop`.
- `scripts/build-renderer.mjs` — builds `../AgentJob.Web` and copies `dist/`
  to `build/renderer`.
- `scripts/publish-api.mjs` — publishes `../AgentJob.Api` self-contained for
  `win-x64` to `build/api`.
- `assets/icon.ico` — app and installer icon (regenerate with
  `python scripts/generate-icon.py` if Python + Pillow are available).

## Build a Windows installer

Requirements: Node.js 20+ and the .NET SDK 10.

```bash
cd src/AgentJob.Desktop
npm install
npm run dist
```

The installer is written to `release/AgentJob-Setup-1.0.0.exe`. It installs per
user by default and creates Desktop and Start Menu shortcuts. The installer is
not code-signed, so Windows may show a SmartScreen prompt.

Other scripts:

- `npm run dev` — Vite dev server + Electron with the API run through `dotnet run`.
- `npm run pack` — unpacked app in `release/win-unpacked/`.
- `npm run build:renderer` — rebuild only the React bundle.
- `npm run publish:api` — rebuild only the self-contained API.

## Runtime notes

- Data lives in `%APPDATA%\AgentJob\App_Data` (`autojob.db`, CV files,
  Playwright profile) and is shared with the web API started via `dotnet run`.
  API logs are in `%APPDATA%\AgentJob\logs\api.log`. Existing legacy
  `src/AgentJob.Api/App_Data` data is copied there automatically on first start.
- Override the data directory with `AGENTJOB_DATA_DIR`; point at an existing API
  with `AGENTJOB_API_URL`; change the local port with `AGENTJOB_API_PORT`.
- The API listens on `http://localhost:5229` by default so the Chrome/Edge
  autofill extension can connect without reconfiguration.
- JobSpy still needs `uv`/`uvx` on `PATH`, and Playwright browser sessions still
  need Playwright's Chromium cache; these are not bundled in the installer.
