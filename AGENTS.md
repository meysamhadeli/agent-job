# AGENTS.md

Context for AI coding agents working in this repo. Product name is **AgentJob**
(folders/namespaces still use `AgentJob.*`; do not rename them).

## What this is

Job-search desk: scan boards through the JobSpy MCP server, score listings
against a profile/CV, track them through manual application stages, and fill
application forms in the user's own browser with a Chrome MV3 extension.
It never auto-submits applications.

## Projects

| Path | Stack | Notes |
| --- | --- | --- |
| `src/AgentJobDotNet.slnx` | .NET 10 solution | API + tests |
| `src/AgentJob.Api/` | ASP.NET Core minimal API, EF Core + SQLite | feature folders under `Features/`, endpoints in `Endpoints/ApiEndpoints.cs` |
| `src/AgentJob.Tests/` | xUnit | 171 tests, in-memory SQLite |
| `src/AgentJob.Web/` | React 18 + TypeScript + Vite | plain CSS in `src/styles.css`, API client in `src/api.ts` |
| `src/AgentJob.Desktop/` | Electron + electron-builder | Windows desktop shell; bundles built renderer + self-contained API in NSIS installer |
| `src/AgentJob.Extension/` | Chrome MV3 | content scripts + popup; `background.js` proxies API calls |

API data is shared between the web API and Electron desktop in
`%APPDATA%\AgentJob\App_Data` on Windows (platform app-data equivalent elsewhere):
`autojob.db`, CV files, ATS/search skills, browser profile. On startup the API
copies legacy repo `src/AgentJob.Api/App_Data` into that shared folder when the
shared database is still empty. `Storage:DatabasePath` overrides the DB path
(Docker sets it to `App_Data/autojob.db`). Schema changes go through
`Data/SchemaUpgrade.cs` (no EF migrations).

## Commands (run from repo root)

- Build: `dotnet build src/AgentJobDotNet.slnx --nologo -v:q`
- Test: `dotnet test src/AgentJob.Tests/AgentJob.Tests.csproj --nologo --no-build -v:m`
- API: `dotnet run --project src/AgentJob.Api --launch-profile http` (port 5229)
- Web: `cd src/AgentJob.Web && npm run dev` (port 5173, proxies `/api` to 5229);
  build check: `npm run build` (`tsc --noEmit && vite build`)
- Extension syntax check: `node --check src/AgentJob.Extension/*.js`
- Desktop dev: `cd src/AgentJob.Desktop && npm install && npm run dev`
- Windows installer: `cd src/AgentJob.Desktop && npm run dist` →
  `release/AgentJob-Setup-1.0.0.exe` (`npm run pack` = unpacked app).
  `npm run dist` rebuilds the renderer and publishes the API self-contained to
  `build/api` first (`electron-builder` packages it under `resources/api`).

Gotchas:
- Building while the API is running fails (locked exe). Kill `AgentJob.Api`
  first (`taskkill //IM AgentJob.Api.exe //F` on Windows) and restart after.
- Tests run against a fresh in-memory SQLite DB per test; time is injected via
  `TimeProvider`, never `DateTime.UtcNow` in services.
- Board search is throttled and rate-limit aware: `search_jobs` returns max 25
  previews per board per call, `get_job_details` max 5 IDs per call. Do not
  raise paging defaults blindly (LinkedIn answers 429 quickly).
- Desktop shell (`electron/main.cjs`): serves the built renderer over
  `app://agentjob`, spawns the API (`AgentJob.Api.exe` when packaged,
  `dotnet run` in dev) on `http://localhost:5229`, passes the API URL to the
  renderer via `window.agentJobDesktop.apiBaseUrl`, opens external links in the
  default browser and routes downloads through a save dialog. Packaged data is
  `%APPDATA%\AgentJob\App_Data`; logs are `%APPDATA%\AgentJob\logs\api.log`.
  Electron 45 downloads its binary via the `postinstall` script (`install-electron`).
- API CORS always allows the Electron origin `app://agentjob` in addition to
  `Cors:Origins`.

## Workflow / domain model (important)

Manual apply with autofill:

1. Scan finds listings; each workspace has `SourceOptions` (boards, terms,
   location, `ResultsPerTerm` (default 50, max 1000), `HoursOld`, `RemoteOnly`,
   `EasyApplyOnly`, `JobType`, `IndeedCountry`, `MaxDetailsPerRun`).
   There is **no** distance option (removed on purpose).
2. User opens a listing (`Open & fill`), the extension fills the form
   (rules first, ✦ AI icons for uncovered text fields and cover letter fields),
   the user reviews and submits manually.
3. User marks the stage from the extension popup buttons **Mark applied** /
   **Mark rejected** — or from the on-page **✓ Applied / ✕ Rejected** dock the
   extension shows on application form pages — → `POST /api/autofill/applied`
   with `{ url, status }` → `ListingService.MarkAppliedByUrlAsync` matches
   tracked listing URLs (host + path + query, ignoring `www` and scheme).
   `ListingReader` has no stage editor: it only shows an Applied (blue) /
   Rejected (red) tag, and nothing for untouched listings.
4. Feed tabs: **To apply** (`new` + `shortlisted`), **Applied**, **Rejected**.
   Legacy statuses (`shortlisted`, `interview`, `dismissed`) still exist in the
   DB/filter code and in `ListingService.ListAsync` but are not offered for new
   work (reader shows them only when the listing already has one).

Removed / do not resurrect:
- Automated application queue UI (`ApplicationsDialog`, `ApplicationBadge`,
  `ApplicationPanel`, `ApplicationEvidenceView`) and its web API client calls.
  Backend `/api/applications*`, `/api/listings/{id}/apply`,
  `/api/application-batches*` endpoints are legacy and unused by the UI.
- Web cover letter editor in the reader; cover letters are generated from the
  extension ✦ icon (`POST /api/autofill/draft`, `kind: "coverLetter"`).
- Workspace settings for cover-letter language/tone/notes (fields still exist
  in `SearchProfile` JSON; not edited in the UI).
- Paste-resume-text box; CV comes from the uploaded file.
- Floating autofill pill / undo chip in the extension. The small
  `#autojob-status-dock` (✓ Applied / ✕ Rejected, bottom-right, application
  pages only) is intentional and stays.
- Distance (miles/km) search option.

## Key files

- `Features/Profiles/WorkspaceProfile.cs` — `SearchProfile`, `SourceOptions`,
  `WorkspaceJson` (JSON options; `ReadSourceOptions`).
- `Features/Scans/ScanService.cs` — scan pipeline, paging, budgets, rate limits.
- `Features/Listings/ListingService.cs` — feed query (`ListAsync` with
  `ApplicationState` stage filter), `UpdateAsync`, stage-by-URL
  `MarkAppliedByUrlAsync`.
- `Features/Assistant/AiAssistantService.cs` — chat, `DraftAutofillAnswerAsync`
  (extension AI icons, cover letters), AI cover letters.
- `Features/Autofill/AutofillService.cs` — facts/patterns/synonyms/CV for the
  extension (`/api/autofill/config`, `/api/autofill/resume`).
- `Features/Scoring/ScoreEngine.cs` — deterministic score + hard rules.
- `JobSpy/` — MCP client, models, `JobSpySearchProvider` (throttling/penalties).
- Web: components in `src/AgentJob.Web/src/components/`, stage tabs in
  `src/AgentJob.Web/src/applicationState.ts`, API client in `src/api.ts`,
  dialogs in `src/components/*Dialog.tsx`.
- Desktop: `src/AgentJob.Desktop/electron/main.cjs` (window, protocol,
  backend lifecycle), `electron/preload.cjs`, `scripts/build-renderer.mjs`,
  `scripts/publish-api.mjs`, `scripts/dev.mjs`, `assets/icon.ico`.
- `src/AgentJob.Extension/lib/autofill_match.js` — pure label/option matching,
  shared by content scripts and tests.
- `src/AgentJob.Extension/content_autofill_fill.js` — field discovery, fill
  plan, AI icon overlay (`aj_draft`); `content_autofill.js` — AI draft panel.

## Conventions

- **Web and desktop UI must always stay consistent.** The Electron app embeds
  the built `AgentJob.Web` renderer and talks to the same API/data. Any UI,
  dialog, settings, or feature change in the web app must work identically in
  the desktop app (and vice versa); rebuild/reinstall the desktop app after
  renderer changes and verify both surfaces. Never implement desktop-only UI
  behavior or fork the React components.
- Terse, direct code; no comment noise. Comments explain non-obvious reasons
  (rate limits, workarounds) in plain sentences.
- Sensitive values: never print API keys from `/api/settings` or DB rows.
- Extension DOM ids keep the `autojob-*` prefix and storage keys
  (`autojob.workspace`, `aj_*`) are stable — do not rename.
- `package.json` name is `agentjob-web`; extension manifest version is `1.0.8`
  (bump when content scripts change so users reload it).
- Settings: AI is OpenAI-compatible (`aiBaseUrl`, `aiModel`, `aiEnabled`);
  candidate facts live in `/api/candidate`, autofill dictionaries in settings.

## Docs

- `README.md` — feature summary + how to run.
- `src/AgentJob.Extension/README.md` — extension install and behavior.
