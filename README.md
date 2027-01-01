# 💼 agent-job

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![React 18](https://img.shields.io/badge/React-18-61DAFB?logo=react&logoColor=black)](https://react.dev/)
[![Electron](https://img.shields.io/badge/Desktop-Electron-47848F?logo=electron&logoColor=white)](src/AgentJob.Desktop/)
[![Chrome MV3](https://img.shields.io/badge/Extension-Chrome%20MV3-4285F4?logo=googlechrome&logoColor=white)](src/AgentJob.Extension/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

**agent-job** is a personal job-search desk: it scans job boards, scores every posting against
your profile, reads the strong matches, tracks what you applied to, and fills application forms
in your own browser with a Chrome/Edge extension. It never submits applications for you.

> [!NOTE]
> The same React UI and the same C# ASP.NET Core API run in a **web browser** and as a
> **Windows desktop app (Electron)**. Both modes share the same SQLite database and files.

![agent-job — sample LinkedIn workspace](docs/agent-job-web.png)

## 📋 Contents

- [🗂️ Job boards we cover](#️-job-boards-we-cover)
- [✨ Features](#-features)
- [🚀 Run the app](#-run-the-app)
- [🧩 Browser extension](#-browser-extension)
- [🗄️ Data and configuration](#️-data-and-configuration)

---

## 🗂️ Job boards we cover

**3 job boards** are crawled **inside the API** — no login, no browser, no external scraper process.

> [!NOTE]
> **No login is needed on any job board.** All three boards are read from their public pages: no
> account, no cookies, no password. The app never signs in anywhere.

> [!WARNING]
> **The boards rate-limit.** LinkedIn and XING answer **HTTP 429** after a small burst of requests
> from one IP address, so calls go **one at a time** with a pause between pages. A refused call is
> waited out and retried. For larger searches use proxies (**Settings → Proxy**).

| # | Board | Search source | Apply detection | Notes |
| - | --- | --- | --- | --- |
| 1 | **LinkedIn** | Public guest jobs search (search page + `seeMoreJobPostings` paging) | Job page apply-button class (`Easy apply` / employer site) | Job pages read for logo, full description, posting age, applicant count |
| 2 | **Indeed** | Indeed job search (country selectable per workspace) | No employer apply URL left ⇒ `Easy apply` | No known rate limit; batches still run one at a time |
| 3 | **XING** | Public `/jobs/search` page (20 cards per page) | `directApply` + `application` entry in the page state | Job pages read for schema.org `JobPosting` description, date, employer logo; employer `applyUrl` becomes the **Apply** target |

Default boards for a new workspace are **LinkedIn + Indeed**; **XING** is ticked per workspace in
**Where to search**. All three support **Easy apply only**, **posted within**, **results per term**
(default 1000, max 2000), rate-limit pause/retry and optional proxy rotation. No other board has a
scraper in the API, so the boards above are the complete coverage list.

> [!IMPORTANT]
> Requests are limited on purpose: batches run **one after another** and 429 pauses grow on each retry.

---

## ✨ Features

### 🔍 Job search

- Workspace per search: name, country/city, keywords, free-text **"Describe the job you want"**
  (✦ AI draft), work modes, **Easy apply only**, **Strong match from score**, minimum salary,
  seniority, exclude keywords, **"Describe what you don't want"** (✦ AI draft), boards,
  posted-within, results per term, **Resume text** and CV upload.
- **One-click preset** on the welcome screen: **Start C# / .NET — Germany** workspace.
- **Rate-limit aware scanning**: calls run one at a time with pauses; a 429 pauses, retries and
  grows a cooldown. Optional proxies in **Settings → Proxy**.
- **A scan replaces the feed**: the search runs first and saves every batch (raw previews appear
  in the feed as they arrive). After the last batch all new listings are scored once, then their
  details and company logos are completed in small chunks, and each chunk is re-scored. A
  background polish fills in whatever a stopped or rate-limited chunk left unfinished (also heals
  an interrupted scan). A polish pass stops after 20 minutes; the banner shows how many listings
  are still left ("Finishing listings — N left"), and the rest is picked up by the next scan or restart.
- Scan progress, **Retry now** / **Skip** pause controls and the run history live in the
  **notification bell** in the topbar.
- **Failed-search queue**: every real board error (429, cooldown wait, dead proxy, timeout) lands in the
  **Failed searches** grid and in the notification bell, so none is lost. **Retry** runs one now, **Skip**
  drops it. Otherwise it retries automatically (about 2 min × attempt count); after 3 automatic tries it
  stays in the grid (the count stops at 3) for a manual Retry or Skip, and a manual Retry starts the
  count over. Opening a LinkedIn listing that has no description or logo yet reads its page on demand,
  so listings skipped by the detail threshold (`LinkedInDetailMinScore`, default 50) fill in when opened. The queue survives
  restarts. **Stopping a scan** is not a failure: the batch ends, and searches it did not finish are
  kept as pending (resumed by **Run scan** / resume), never listed as failed.
- **Resume or rescan**: when the last scan stopped with unfinished searches (app closed, internet lost,
  or Stop), the desk shows **Resume remaining (N left)**, which continues each board and term from its
  saved offset and keeps the listings already found. **Rescan from scratch** (asks first) clears the feed
  and all old search tracks, then starts a completely fresh scan. An app restart does not use up a try.

### 🎯 Scoring and tracking

- Fit score **0–100** with a visible breakdown that adds up to the ring: **Title match**,
  **Job skills** (share of the skills the ad asks for that your profile and resume text cover,
  with the missing ones named), **Search keywords** (found of searched), **Seniority**, **Salary**,
  plus **Elimination rules** (verify / exclude) and exclusion/eligibility flags.
- Feed with **To apply / Applied / Rejected** tabs, search, score tiers, company logos,
  **Easy apply** tag, posted age, applicant count, stars and pagination.
- Reader with the full posting (markdown-formatted), listed skills, contact email, company
  info, match breakdown, elimination rules, and **Apply** — a plain link to the employer's own
  posting when known, otherwise the board posting.

### 👤 Profile, CV and AI

- Upload a CV (**PDF, DOCX, TXT, MD**); its extracted text is preview-only and never sent to an
  AI model or the scorer.
- **Resume text** is the only resume the AI and scorer read.
- **Candidate facts** (full name, name, email with a confirm-email guard, phone, address, links,
  salary expectation, notice period, work authorization, availability, languages) edited once,
  reused for autofill.
- Optional **OpenAI-compatible AI assistant** (base URL, model, key in **Settings → AI assistant**):
  chat about a listing/workspace, ✦ search-brief drafting in workspace settings, extension
  ✦ field and cover-letter drafting.

### 🧩 Autofill extension (Chrome / Edge MV3)

- Fills application forms on most ATS platforms (Workday, Greenhouse, Lever, Ashby,
  SmartRecruiters, SuccessFactors, …) with native input events.
- Attaches the uploaded CV PDF to resume upload fields.
- ✦ **AI icons** on uncovered text fields and cover-letter sections draft answers from the
  candidate profile, resume text and job posting.
- **Mark applied** / **Mark rejected** in the popup, plus the on-page **✓ Applied / ✕ Rejected**
  dock on application pages, move the tracked listing to that stage by URL.
- **Safety**: never submits a form, never signs in, never solves CAPTCHAs, never touches
  password or IBAN/SSN fields.

### 🔌 API-only extras

Liveness checks, workspace export (CSV/JSON), AI listing evaluation, contact lookup/outreach,
diagnostics, bulk rescore, description healing and logo refresh are exposed as API endpoints.

---

## 🚀 Run the app

Requirements: **.NET SDK 10**, **Node.js 20+**, optional **Docker Desktop**, optional
**Chrome/Edge** for the extension.

| Mode | Platform | UI | API | Start |
| --- | --- | --- | --- | --- |
| 🌐 **Web** | Browser | `http://localhost:5173` | `http://localhost:5229` | `dotnet run` + `npm run dev` |
| 🐳 **Docker** | Container | `http://localhost:5173` | `http://localhost:5229` | `docker compose up --build` |
| 🖥️ **Desktop** | Windows | `app://agentjob` | bundled `AgentJob.Api.exe` on `:5229` | installer or `npm run dev` |

### 🌐 Web mode

```bash
# Terminal 1 — API
dotnet run --project src/AgentJob.Api --launch-profile http

# Terminal 2 — React UI
cd src/AgentJob.Web
npm install
npm run dev
```

Open **http://localhost:5173**. Vite proxies `/api` to port `5229`. Build check:
`npm run build` (`tsc --noEmit && vite build`).

### 🐳 Web mode with Docker Compose

```bash
docker compose -f deployments/docker-compose.yml up --build
```

- UI: **http://localhost:5173** · API: **http://localhost:5229**
- Uses the **same data folder** as the local run (`%APPDATA%\AgentJob\App_Data`). Only one API may
  write the SQLite file at a time, so stop the local API before `docker compose up`, or point
  `AGENTJOB_DATA_DIR` elsewhere.
- A proxy started on the host (Settings → Proxy, e.g. `http://127.0.0.1:3129`) is reached through
  `host.docker.internal`; the compose file maps that name for Linux hosts.
- The container ships **no browser**; Playwright-only steps are skipped, the board scrapers work without one.

### 🖥️ Desktop mode (Windows / Electron)

The desktop app is **always rebuilt from the web frontend**: it embeds the current
`AgentJob.Web` bundle and starts the bundled self-contained `AgentJob.Api.exe` on
**http://localhost:5229**.

| Task | Command / path |
| --- | --- |
| Install the built app | `src/AgentJob.Desktop/release/AgentJob-Setup-1.0.0.exe` |
| Dev (Vite + Electron) | `cd src/AgentJob.Desktop && npm install && npm run dev` |
| Rebuild React bundle | `npm run build:renderer` |
| Republish self-contained API | `npm run publish:api` |
| Unpacked app | `npm run pack` |
| Full installer | `npm run dist` |

Launch **agent-job** from the Start Menu or Desktop shortcut. It serves the UI over
`app://agentjob`, opens external links in your browser, uses a Save dialog for downloads, and
reads/writes the shared data folder. The installer is unsigned, so SmartScreen may warn.

Environment overrides: `AGENTJOB_DATA_DIR` (data folder), `AGENTJOB_API_URL` (external API),
`AGENTJOB_API_PORT` (local API port, default `5229`).

> [!IMPORTANT]
> The default API URL stays `http://localhost:5229` so the extension works in both modes. After
> any UI or API change run `npm run dist` so the desktop app carries the current web build. The
> installer does not bundle Playwright Chromium; install it if you use browser-only steps.

---

## 🧩 Browser extension

1. Start agent-job in **web** or **desktop** mode (API at `http://localhost:5229`).
2. Open `chrome://extensions` (or `edge://extensions`) and enable **Developer mode**.
3. **Load unpacked** → select `src/AgentJob.Extension`, pin **agent-job Autofill**.
4. In the popup confirm the API URL and set fill / AI preferences.
5. Open a job application page, review the filled form, submit it yourself, then
   **Mark applied** / **Mark rejected**.

More details: [`src/AgentJob.Extension/README.md`](src/AgentJob.Extension/README.md).

---

## 🗄️ Data and configuration

On Windows, both modes share `%APPDATA%\AgentJob\App_Data`:

| Item | Content |
| --- | --- |
| `autojob.db` | SQLite database (workspaces, listings, profile, settings, …) |
| `cv/` | uploaded CV files |
| `ats-playbooks/`, `search-skills/` | ATS and job-search skill libraries |
| `chrome-profile/`, `lookup-profile/` | Playwright browser profiles |

Desktop API logs: `%APPDATA%\AgentJob\logs\api.log`. If the shared database is still empty,
legacy data from `src/AgentJob.Api/App_Data` is copied in on first start.

`src/AgentJob.Api/appsettings.json`:

| Key | Purpose |
| --- | --- |
| `Storage:DatabasePath` | Override the SQLite path |
| `Crawler:*` | User agent, page delays/budget, rate-limit retries, cooldown and first 429 pause (backend only), search budget |
| `Cors:Origins` | Allowed frontend origins (`app://agentjob` is always allowed) |

App settings stored in the database (**Settings** dialog): **Candidate facts**,
**AI assistant** (OpenAI-compatible base URL/model/key), **Proxy**. Scan sizing (results per
scan, jobs per batch) lives in each workspace's own settings.
