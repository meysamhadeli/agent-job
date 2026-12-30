# 💼 agent-job

**agent-job** is a local job-search desk for scanning job boards, scoring every
posting against your profile and CV, tracking applications, and autofilling
application forms in your own browser. It never submits applications
automatically — you stay in control.

The same React UI and the same C# ASP.NET Core backend run both in a **web
browser** and as a **Windows desktop app (Electron)**. Both modes share the same
SQLite database and files, so everything you enter in one mode is available in
the other.

> [!NOTE]
> Web mode and desktop mode are two ways to open the **same app**, not two
> separate products. Any UI, dialog, setting, or feature works identically in
> both modes.

---

## ✨ Features

### 🔍 Job discovery and scanning

- 🔎 **Job board search** with built-in scrapers in the API: LinkedIn, Indeed,
  XING, Bayt, Naukri, BDJobs, HelloWork, Seek.
- 🧠 **Smart query expansion**: keywords expand into combined, local-language
  and CV-skill queries (optionally refined by AI).
- 🚦 **Rate-limit aware scanning**: throttled requests, 429 pause/retry,
  cooldown, per-run budgets, and configurable results per term.
- 🗂️ **Workspace profiles**: each workspace has its own search terms, boards,
  location, work modes, salary, skills, goal, keywords, and hard rules.
- ⚡ **Built-in preset**: one-click **C# / .NET — Germany** workspace on first
  launch.

### 🎯 Matching, scoring and tracking

- 📊 **Fit score 0–100** based on title, skills, keywords, seniority, salary,
  freshness, and profile.
- 🧱 **Hard rules and elimination rules** (`accept`, `reject`, `hold if not
  stated`) with visible evidence.
- 🧭 **Feed stages**: **To apply**, **Applied**, **Rejected**; stars, notes,
  search, score filters, and pagination.
- 📖 **Listing reader** with full description, source link, company info,
  salary, seniority, work mode, and score reasoning.
- ❤️ **Liveness checks** to detect closed or stale postings.
- 📤 **Export** listings to CSV or JSON.
- ♻️ **Deduplication** and rescoring when a workspace profile or CV changes.

### 👤 Profile, CV and candidate facts

- 📄 Upload a **PDF, DOCX, TXT or MD CV**; extract text and suggest skills.
- 🪪 **Candidate facts** (name, email, phone, address, links, salary
  expectation, notice period, work authorization, availability, languages)
  edited once and reused for autofill.
- 🛠️ Per-workspace **search profile** and source options.

### 🧩 Browser autofill extension (Chrome / Edge MV3)

- 🧾 Fills application forms with native input events on most ATS platforms
  (Workday, Greenhouse, Lever, Ashby, SmartRecruiters, SuccessFactors, …).
- 📎 Attaches the uploaded CV PDF to resume upload fields.
- ✦ **AI icons** on uncovered text fields and cover-letter sections draft
  answers from your candidate profile, CV and job posting.
- ✅ Popup buttons **Mark applied** / **Mark rejected**, plus the on-page
  **✓ Applied / ✕ Rejected** dock on application pages, update the tracked
  listing by URL.
- 🛡️ **Safety first**: never submits forms, never signs in, never solves
  CAPTCHAs, never touches password or IBAN/SSN fields.
- 📚 See [`src/AgentJob.Extension/README.md`](src/AgentJob.Extension/README.md)
  for install and matching details.

### 🤖 AI assistant and automation (optional)

- 💬 **OpenAI-compatible AI assistant** for chatting about a listing or
  workspace, drafting answers, and generating cover letters.
- 🧪 **AI evaluation** of listings.
- 🤝 **Contacts and outreach** tools.
- 🏷️ **Company logos**, 📨 **Telegram notifications** with commands
  (`/status`, `/matches`, …), 💾 **backups** (JSON export/restore), and
  🩺 **diagnostics**.

---

## 🚀 Two ways to run agent-job

| Mode | Best for | How it starts |
| --- | --- | --- |
| 🌐 **Web mode** | Daily browser use, development, Docker | Run the .NET API and the Vite/React dev server |
| 🖥️ **Desktop mode (Windows)** | One-click Windows app experience | Run the Electron app/installer; it starts the bundled .NET API automatically |

Both modes use the **same `AgentJob.Web` renderer** and the **same backend API**,
and both read/write the **same data directory**.

### 📁 Shared data directory

On Windows, both modes use:

```text
%APPDATA%\AgentJob\App_Data
```

This contains:

- �️ `autojob.db` — SQLite database (workspaces, listings, profile, settings, …)
- 📁 `cv/` — uploaded CV files
- 📚 `ats-playbooks/` — ATS skill/playbook library
- 🔎 `search-skills/` — job-search skill library
- 🌐 `chrome-profile/` — Playwright browser profile

API logs for the desktop app are written to:

```text
%APPDATA%\AgentJob\logs\api.log
```

> [!IMPORTANT]
> On startup, if the shared database is still empty, the API automatically
> copies legacy data from `src/AgentJob.Api/App_Data` into the shared folder.

---

## 📋 Prerequisites

- 🔷 **.NET SDK 10** — backend API
- 🟢 **Node.js 20+** — React renderer and Electron desktop app
- 🌐 **Chrome or Edge** — optional, for the autofill extension
- 🐳 **Docker Desktop** — optional, for Docker Compose

---

## 🌐 Run in Web Mode

### 1️⃣ Start the C# API

From the repository root:

```bash
dotnet run --project src/AgentJob.Api --launch-profile http
```

The API runs at **http://localhost:5229**.

### 2️⃣ Start the React web app

In a second terminal:

```bash
cd src/AgentJob.Web
npm install
npm run dev
```

Open **http://localhost:5173**. Vite proxies `/api` requests to the API on port
`5229`.

You can also build the web app:

```bash
cd src/AgentJob.Web
npm run build
```

> [!TIP]
> `VITE_API_URL` can point the web app at a different API URL if needed.

### 🐳 Optional: Web mode with Docker Compose

```bash
docker compose -f deployments/docker-compose.yml up --build
```

- 🌐 Web frontend: **http://localhost:5173**
- 🔌 API: **http://localhost:5229**
- 💾 Data is stored in the `autojob-data` volume (`/app/App_Data`).
- ⚙️ Docker sets `Storage__DatabasePath=App_Data/autojob.db`.
- 🌍 The container ships **no browser**: open the desk in any browser on the host and
  let the Chrome/Edge extension fill forms there. The API's browser-only steps (the
  Playwright fallback for LinkedIn pages and the apply-page web search) are skipped
  when no Chromium is installed; the direct board scrapers work without one.

---

## 🖥️ Run in Desktop Mode (Windows / Electron)

### 📦 Install the built Windows app

Run the installer produced by the desktop build:

```text
src/AgentJob.Desktop/release/AgentJob-Setup-1.0.0.exe
```

After installation, launch **agent-job** from the Start Menu or Desktop
shortcut. The desktop app:

- 🧩 serves the built React UI over `app://agentjob`,
- ⚙️ starts the bundled self-contained `AgentJob.Api.exe` on
  **http://localhost:5229**,
- 🌍 opens external links in your default browser,
- 💾 uses a Save dialog for file downloads,
- 📁 reads/writes the shared `%APPDATA%\AgentJob\App_Data` data directory.

> [!WARNING]
> The installer is currently **unsigned**, so Windows SmartScreen may show a
> warning.

### 🛠️ Run desktop app in development

```bash
cd src/AgentJob.Desktop
npm install
npm run dev
```

This starts the Vite dev server and Electron, with the API launched through
`dotnet run`.

Other desktop scripts:

```bash
cd src/AgentJob.Desktop

npm run build:renderer   # rebuild only the React bundle into build/renderer
npm run publish:api      # publish self-contained win-x64 API into build/api
npm run pack             # unpacked app in release/win-unpacked
npm run dist             # build Windows NSIS installer
```

`npm run dist` rebuilds the renderer, publishes the self-contained .NET API, and
creates:

```text
src/AgentJob.Desktop/release/AgentJob-Setup-1.0.0.exe
```

Desktop runtime environment overrides:

- 📁 `AGENTJOB_DATA_DIR` — custom data directory
- 🔌 `AGENTJOB_API_URL` — use an already running/external API
- 🔢 `AGENTJOB_API_PORT` — change the local API port (default `5229`)

> [!NOTE]
> The default API URL stays `http://localhost:5229` so the Chrome/Edge autofill
> extension works with both web and desktop modes without changing its API URL.
>
> Web and desktop UI must stay consistent: both use the same React renderer and
> backend. After renderer changes, rebuild/reinstall the desktop app and verify
> both modes.

> [!WARNING]
> The desktop installer bundles Electron and the .NET API, but **does not
> bundle** Playwright Chromium; install it if you use browser automation.

More desktop details are in [`src/AgentJob.Desktop/README.md`](src/AgentJob.Desktop/README.md).

---

## 🧩 Install the Browser Autofill Extension

1. Start agent-job in **web mode** or **desktop mode** (API at
   `http://localhost:5229`).
2. Open `chrome://extensions` (or `edge://extensions`) and enable **Developer
   mode**.
3. Click **Load unpacked** and select `src/AgentJob.Extension`.
4. Pin **agent-job Autofill**. In the popup, confirm the API URL
   (`http://localhost:5229`) and set form-fill/AI icon preferences.
5. Open a job posting, let the form fill, review it, submit it yourself, then
   use **Mark applied** / **Mark rejected** in the popup or the on-page dock.

> [!CAUTION]
> The extension **never submits** a form, never signs in, and never solves
> CAPTCHAs. Always review filled values before you submit anything yourself.

---

## ⚙️ Configuration

`src/AgentJob.Api/appsettings.json`:

- `Storage:DatabasePath` — optional SQLite path override. By default the web
  API and Electron desktop app share `%APPDATA%\AgentJob\App_Data\autojob.db`
  on Windows (platform app-data equivalent elsewhere); Docker sets
  `App_Data/autojob.db` relative to the container content root.
- `Crawler:*` — user agent, LinkedIn jobs per batch, page delays, LinkedIn page
  budget, rate-limit retry/cooldown, and search budget. Proxies are set in the app
  (Settings → Proxy) and stored in the database, not in appsettings.
- `Cors:Origins` — allowed frontend origins (default `http://localhost:5173`;
  Electron origin `app://agentjob` is always allowed).

App-wide settings — AI base URL/model/key, Telegram, autofill dictionaries —
and candidate facts are edited in the **Settings** dialog and stored in the
database. API keys are never included in backups.

---

## 🗂️ Repository Layout

```text
deployments/                Docker Compose and container configuration
src/AgentJobDotNet.slnx     .NET 10 solution (API + tests)
src/AgentJob.Api/           ASP.NET Core minimal API, EF Core + SQLite, direct job-board crawler
src/AgentJob.Tests/         xUnit tests (in-memory SQLite)
src/AgentJob.Web/           React 18 + TypeScript + Vite frontend
src/AgentJob.Desktop/       Electron Windows shell + NSIS installer build
src/AgentJob.Extension/     Chrome/Edge MV3 autofill extension
AGENTS.md                   notes for AI coding agents
```

---

## 🧪 Tests and Build Checks

```bash
# Backend build + tests
dotnet build src/AgentJobDotNet.slnx --nologo -v:q
dotnet test src/AgentJob.Tests/AgentJob.Tests.csproj --nologo --no-build -v:m

# Web renderer type-check and build
cd src/AgentJob.Web
npm run build

# Extension syntax check
node --check src/AgentJob.Extension/*.js

# Desktop syntax check
cd src/AgentJob.Desktop
node --check electron/main.cjs
node --check electron/preload.cjs
```
