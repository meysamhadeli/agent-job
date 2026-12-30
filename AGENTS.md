# AGENTS.md

Context for AI coding agents working in this repo. Product name is **agent-job**
(folders/namespaces still use `AgentJob.*`; do not rename them).

## What this is

Job-search desk: scan boards with the API's built-in job-board crawler, score listings
against a profile/CV, track them through manual application stages, and fill
application forms in the user's own browser with a Chrome MV3 extension.
It never auto-submits applications.

## Projects

| Path | Stack | Notes |
| --- | --- | --- |
| `src/AgentJob.slnx` | .NET 10 solution | API + tests |
| `src/AgentJob.Api/` | ASP.NET Core minimal API, EF Core + SQLite | feature folders under `Features/`, endpoints in `Endpoints/ApiEndpoints.cs` |
| `src/AgentJob.Tests/` | xUnit | 278 tests, in-memory SQLite |
| `src/AgentJob.Web/` | React 18 + TypeScript + Vite | plain CSS in `src/styles.css`, API client in `src/api.ts` |
| `src/AgentJob.Desktop/` | Electron + electron-builder | Windows desktop shell; always rebuilt from the web frontend app (`npm run dist`); bundles built renderer + self-contained API in NSIS installer |
| `src/AgentJob.Extension/` | Chrome MV3 | content scripts + popup; `background.js` proxies API calls |

API data is shared between the web API and Electron desktop in
`%APPDATA%\AgentJob\App_Data` on Windows (platform app-data equivalent elsewhere):
`autojob.db`, CV files, ATS/search skills, browser profile. On startup the API
copies legacy repo `src/AgentJob.Api/App_Data` into that shared folder when the
shared database is still empty. `Storage:DatabasePath` overrides the DB path
(Docker sets it to `App_Data/autojob.db`). Schema changes go through
`Data/SchemaUpgrade.cs` (no EF migrations).

## Commands (run from repo root)

- Build: `dotnet build src/AgentJob.slnx --nologo -v:q`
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
- Scans scrape LinkedIn, Indeed and XING **inside the API** (`Features/Crawler/`:
  `Boards/LinkedInBoardScraper`, `Boards/IndeedBoardScraper`,
  `Boards/XingBoardScraper`, `CrawlerHttpSession`, wired through
  `Boards/BoardsCrawlerSearchProvider` in `Program.cs`
  behind `ICrawlerSearchProvider`). There is no external crawler process and no
  MCP server: the scrapers are plain C# in the API and return complete records
  (`CrawlerSearchResponse.Complete`), so `ScanService` skips the detail round trip.
  `XingBoardScraper` reads the public job search page (`/jobs/search?keywords=…&location=…&page=N`,
  20 cards) and always reads each job page's schema.org `JobPosting` JSON-LD for the
  description, posting date, employment type and employer logo (a card only holds a teaser).
  XING applies some postings itself ("Einfach bewerben") and sends the rest to the employer:
  the job page's `directApply` and its `application` entry in the embedded `window.crate`
  `APOLLO_STATE` (`JobXingApplication` / `JobXingCustomApplication` = applied on XING,
  `UrlApplication` + `applyUrl` = the employer's form, looked up through the page's
  `VisibleJob:<id>.<hash>` entity because the state also lists similar postings) say which.
  `EasyApplyOnly` keeps only the XING-native ones (a card that only links to the employer is
  skipped before its page is read); the employer's `applyUrl` becomes `JobUrlDirect` →
  `Listing.DirectUrl`, so Apply opens the employer's posting while XING-native listings Apply
  on the XING posting.
  Every board now records how a posting is applied to as `Listing.EasyApply` (`bool?`: true =
  applied on the board, false = sent to the employer, null = unknown) and the feed shows an
  **Easy apply** tag when it is true (`ListingFeed.tsx`). XING maps `directApply` / the
  `application` entry, Indeed maps "no employer apply URL left" (`ProcessJob`), and LinkedIn
  reads the job page's apply button class (`LinkedInJobPageClient.ParseEasyApply`:
  `apply-link-onsite` = true, `apply-link-offsite` = false, the search page carries no
  marker so the `f_AL=true` filter sets true). `EasyApplyOnly` works on all three boards:
  XING drops employer-only cards/pages, Indeed drops `EasyApply != true` postings after
  `ProcessJob`, LinkedIn leans on its `f_AL=true` guest filter.
  Glassdoor was removed: it sits behind a Cloudflare wall on every IP and no longer works.
  `CrawlerOptions` holds the tuning (`Crawler` section in `appsettings.json`),
  `CrawlerSettings` the editable overrides (`CrawlerSettingsStore` /
  `LiveCrawlerOptions` in `Features/Crawler/CrawlerSettings.cs`), `CrawlerModels` the request/
  response/job records. Proxies are **not** part of the crawler settings: they live in the
  general settings' **Proxy** tab (`SettingsDialog.tsx` → `ProxyPanel.tsx`, stored as the
  `ProxyEnabled` / `ProxyList` app-setting rows, applied live through
  `CrawlerSettingsStore.ApplyProxies`, legacy `CrawlerSettings.proxies` only read as a
  fallback). No proxy address is hardcoded anywhere; `ProxyPool` rotates the configured ones.
- Board search is throttled and rate-limit aware: `ScanService` asks **one board per
  call**, so every batch has one clear outcome: a returned batch is a `success` issue,
  a board failure is an `error` issue that names the reason in plain words
  (`ReadableBoardError`: HTTP 429, dead proxy, timeout) plus how many jobs of the
  batch were kept, and a retry pause is a `warning` that is dropped when the retry
  succeeds. The desk shows the live run as a minimal one-line ribbon ("Searching C#,
  .NET, AI Engineer" + Stop) and puts all scan issues into a **notification bell** in
  the topbar (`App.tsx`: `.notif-*`): the badge counts listings that arrived since the
  bell was last opened plus unseen error/warning alerts and keeps adding while unopened
  (`autojob.notificationSeen` in localStorage), and the dropdown is one scrollable
  LinkedIn-style feed with the newest rows on top (the live run with Retry now / Skip,
  then the last runs). The run's `IssuesJson` is written after every batch so the bell
  updates while the scan runs.
  Default boards are `linkedin` + `indeed` (LinkedIn guest search answers 429 quickly
  on a residential IP). Proxies are optional and set in **Settings → Proxy** (the app
  always bypasses the OS proxy): when enabled, each search leaves through the next
  proxy address.
  A term is crawled in **small batches** (`Crawler:LinkedInResultsPerRequest`,
  50 jobs = one search-page read plus about four `seeMoreJobPostings` pages), and
  `ScanService` keeps paging the same term up to its `SourceOptions.ResultsPerTerm`
  target (1000). Every batch is written to the feed right after it returns, so the desk
  fills while the scan still runs (the web UI polls `getWorkspace` + `listListings`
  while a run is active) and a 429 only cuts off the tail of one batch instead of a
  whole term. The report keeps **one** success row per board and term with the running
  total ("400 jobs returned in 8 batches."), not one row per batch. Clearing the old
  feed is silent (logged only, no info issue).
  Batches of one term run **in parallel** (`Crawler:BatchParallelism`, 1–10, default 4;
  `ScanService.SearchBatchAsync` asks offsets `offset`, `offset + pageSize`, … at once):
  Indeed runs all of them side by side, while the rate-limited boards (LinkedIn, XING)
  only do when proxies are configured and never run more batches at once than proxy
  addresses (`WaitsOutRateLimits` → `min(BatchParallelism, proxies)`, 1 without
  proxies). A batch that comes back short (`BoardJobCount`) ends the term even when a
  sibling batch filled its page, and the report counts the parallel group as N batches.
  Measured board limits drive the pacing (`CrawlerOptions.Paced` adds a random 0-35 %
  on top of every minimum gap, because a fixed cadence reads as a bot): Indeed has no
  rate limit, XING needs a short page gap, LinkedIn answers 429 after a burst
  and clears in about a minute (retry pauses 30 s then 60 s,
  `RateLimitCooldownMinutes` 3 — measured: LinkedIn guest search hands out ~100 jobs
  per ~3-minute window from one IP). `Crawler:UserAgent` (a current desktop Chrome) is
  sent on every board request. A throttled board is paused, not dropped: `ScanService`
  waits out the cooldown (`WaitForBoardCooldownAsync`, the desk shows the countdown
  with Retry now / Skip) and asks the same batch again from the same offset (only while
  `RateLimitRetryCount` allows retries — with 0 the board is left alone for the run and
  the cooldown is just written down for the next scan).
  The LinkedIn scraper (`Features/Crawler/Boards/LinkedInBoardScraper.cs`) is what keeps a
  LinkedIn batch from 429ing in the first place: the guest search endpoint is limited
  per IP and measured without a session about **eight pages (~80 jobs) a minute** pass
  before the ninth answers 429. The scraper therefore keeps the session cookies
  (`ClearCookies: false`) and sends a `referer` of the jobs search page, which measured
  raised the burst to 12+ consecutive pages at ~8 s spacing, and it waits
  `Crawler:LinkedInSearchPageDelayMilliseconds` (7000 ms) plus `Paced`'s 0-35 % jitter
  between guest search pages (the wait also applies before a batch's first page, which
  spaces the terms apart since each term is its own scraper instance).
  `BoardsCrawlerSearchProvider` holds ONE `CrawlerHttpSession` per proxy set + user
  agent (`HttpFor`), so the cookie jar survives between the batches of a scan. A page
  that still answers 429/403, times out or comes back with no job cards (LinkedIn's
  soft block page) is asked again after `throttleDelaySeconds` × attempt
  (`MaxPageThrottleRetries` 4, per page — one throttled page must not spend the
  retries of the page after it), and the jobs read so far are kept either way.
  The first page of a batch comes from the public **jobs search page**
  (`/jobs/search?...&start=0`), which answers with **60 cards in one request** in the
  same order as the first six `seeMoreJobPostings` pages (measured); the scraper parses
  them with the same card regexes and continues with `seeMoreJobPostings` at the exact
  card count it got (guests only get the first search page: `start=25` there redirects
  back to `start=0`). The count is not stable — LinkedIn answers **59 cards** when one
  posting is gone — so the batch must not treat a short search page as the end of the
  results (that is what stopped the `C#` term at 59 jobs); a page that only repeated
  known cards is asked once more before the batch ends. Most board endpoints cap a
  single search at about 1000 jobs and deep pages (10 jobs each through `seeMoreJobPostings`)
  are the only way past the first 60 per term (`ResultsPerTerm` accepts up to 2000, default
  1000; `CrawlerOptions.MaxResultsPerRequest` caps one batch ask at 1000) — proxies remain
  the only way past a board's quota entirely.
  Every batch is completed the moment it arrives (`ScanService.EnrichBatchAsync` +
  `ScoreBatchAsync`), not after the whole search: its LinkedIn job pages are read
  (`EnrichLinkedInAsync`), company logos filled (`CompanyLogoService`), run-on
  descriptions healed (`DescriptionHealService`) and the listings scored, so the desk
  shows logos, full text and match scores while the scan still runs — a stopped or
  interrupted scan never leaves raw previews behind. The per-scan lookup budgets
  (`LookupBudget`: company pages, company websites, description pages) are shared by all
  batch steps; a live batch's apply-page lookup is capped to 20 s / 40 requests
  (`ScanService.ScanApplySeconds` / `ScanApplyRequests`) and `ApplyUrlResolver.FillAsync`
  cancels its in-flight lookups when its window closes, so a slow employer site cannot
  stall the search by minutes (the background polish still has the full allowance); the LinkedIn job page allowance (`MaxDetailsPerRun` pages and
  `LinkedInPageBudgetSeconds`) applies per batch, reads are paced across batches
  (`BatchEnrichment.LinkedInPageLastCall`) and listings a batch did not reach wait in
  `LinkedInPending` for the next one. The pages of one batch are read **side by side**
  (`Crawler:BatchParallelism` readers, cap `MaxLinkedInPageReaders` 6) through a slot
  gate that keeps the aggregate pacing the same as the single-read order
  (`LinkedInPageDelayMilliseconds` ÷ readers, jittered by `Paced`): the wall clock drops
  to the read latency instead of the sum of all reads without pushing the board harder
  (a 100-job LinkedIn run measured 4.7 min instead of never finishing). The stage says so
  ("Reading LinkedIn listing pages (7 of 10) — 5 at a time"); a 429 stops new reads, the
  ones in flight finish, and the block counts once per batch.
  `LinkedInJobPageClient` reads the public guest
  posting fragment (`/jobs-guest/jobs/api/jobPosting/{id}`, ~1 s, same markup as the job
  page) and falls back to `/jobs/view/{id}`; a 429 keeps its `Retry-After` on the result.
  A 429 pauses the page reads for the
  cooldown (`EnrichLinkedInAsync` waits it out, then continues with the next batch);
  after 3 blocks (`MaxLinkedInPageBlocks`) the page reads are left alone for the rest of
  the run. The scan report keeps one "stopped reading LinkedIn pages" note per budget.
  The guest posting fragment answers about one read per 6 s per IP for a long stretch
  before it starts blocking (measured; the block clears in about a minute), so the
  background polish runs `EnrichLinkedInAsync` with `patient: true`: it pauses the
  cooldown on a 429, asks the same listing again, starts at a 6 s gap and widens it 1.5×
  per block (cap 20 s), up to `MaxPolishPagePauses` pauses, with a 60-minute page budget
  per chunk — the search itself never waits like that, it leaves the rest to the polish.
  `RecoverInterruptedAsync` and the end of every scan start `PolishWorkspaceAsync` in
  the background for listings that still miss a score, a company picture or a readable
  description, so an unfinished feed heals itself without a new scan (cancelled as soon
  as a scan starts). The polish scores every card before any page is read, then works
  through the listings from the best match down, so the top of the desk completes first,
  and it scores a card again after its page replaced the preview text.
  `IsThrottleMessage` counts a stalled/timed-out read
  as a throttle too (LinkedIn throttles by stalling as well as by 429), and one board
  has at most one countdown row (`ClearBoardWaitIssues`). A throttle with no cooldown
  configured (`RateLimitCooldownMinutes` 0) counts as a transient board failure
  instead: the board is skipped for that term only. The board cooldown is written to
  the `BoardCooldowns` app-setting row at the end of every scan and read back at the
  next scan, so a scan started right after an app restart still skips the board instead
  of walking into another 429 (the skip warning says "back in N min"). Indeed's
  `date_posted` is the day a job was added, which is what `hours_old` filters on.
  ZipRecruiter is not offered (always 403 without a proxy). A dead local proxy (Windows
  `ProxyEnable` 1, `ProxyServer` 127.0.0.1:3129 in this dev machine) makes both the
  crawler and the AI calls fail with a proxy tunnel error — that is an environment
  state, not a code bug.
  The JobPost schema (`id, site, job_url, job_url_direct, title, company, location,
  date_posted, job_type, salary_source, interval, min_amount, max_amount, currency,
  is_remote, job_level, job_function, listing_type, emails, description,
  company_industry, company_url, company_logo, company_url_direct, company_addresses,
  company_num_employees, company_revenue, company_description, skills,
  experience_range, company_rating, company_reviews_count, vacancy_count,
  work_from_home_type`) is fully mapped by `CrawlerJob`.
  The Settings dialog's **Job crawler** tab (`SettingsDialog.tsx` →
  `CrawlerPanel.tsx`) holds the crawler controls — LinkedIn jobs per batch
  (`LinkedInResultsPerRequest`), LinkedIn delay between pages
  (`LinkedInSearchPageDelayMilliseconds`), rate-limit retries, first pause, board
  cooldown and the LinkedIn job-page budget — with "Use recommended defaults"
  (`CrawlerDefaults` from appsettings). The workspace dialog's "Where to search"
  section holds the job boards, "Posted within" and "Results per term"; the
  "Easy apply only" toggle (`#ws-easy-apply`, "Easy apply" row) sits at the end of the
  "What fits" section; job type and remote
  only still travel in `SourceOptions`/`WorkspacePayload` but are not edited in the
  dialog (defaults: 1000, any type, off). Overrides live in the `CrawlerSettings` app-setting row
  (`CrawlerSettingsStore` / `LiveCrawlerOptions`); `IOptions<CrawlerOptions>` resolves
  to the live store, so a saved change applies to the next scan. `SettingsService`
  exposes the DTOs as `crawler` / `crawlerDefaults`, and `/api/health` reports the
  crawler under `crawler`.
- Desktop shell (`electron/main.cjs`): serves the built renderer over
  `app://agentjob`, spawns the API (`AgentJob.Api.exe` when packaged,
  `dotnet run` in dev) on `http://localhost:5229`, passes the API URL to the
  renderer via `window.agentJobDesktop.apiBaseUrl`, opens external links in the
  default browser and routes downloads through a save dialog. Packaged data is
  `%APPDATA%\AgentJob\App_Data`; logs are `%APPDATA%\AgentJob\logs\api.log`.
  Electron 45 downloads its binary via the `postinstall` script (`install-electron`).
  The desktop app is always rebuilt from the web frontend app (never edited
  separately): after any web or API change run `npm run dist` so the packaged
  app carries the current web build.
- API CORS always allows the Electron origin `app://agentjob` in addition to
  `Cors:Origins`.

## Workflow / domain model (important)

Manual apply with autofill:

1. Scan finds listings; each workspace has `SourceOptions` (boards, terms,
   `Description` (free-text "describe the job you want"), location,
   `ResultsPerTerm` (per term per board, default 1000, max 2000; one batch call
   fetches the whole term), `HoursOld`, `RemoteOnly`, `EasyApplyOnly`,
   `JobType`, `IndeedCountry`, `MaxDetailsPerRun` (LinkedIn job pages one batch may
   read for logo, description, posting age and applicants, default and maximum 100 — a
   batch is at most 50 jobs, so the default covers all of it; LinkedIn previews carry
   none of them, and `Crawler:LinkedInPageBudgetSeconds` 360 per batch with
   `LinkedInPageDelayMilliseconds` 3000 is what stops the step earlier; what a batch
   does not reach is read with the next batch; not edited in the dialog: the backend
   default is the best value), and up to `MaxTerms = 20`
   search terms. The scan plan is **only** what the user typed: `Terms` split one
   by one — no AI terms, no local-language or CV expansions, no proven-term
   additions (`ScanService.ExecuteRunAsync` and `ResolveTerms`). The description
   becomes the terms only when the keyword box is empty, and roles/goal are the
   last fallback. After searching, `ScoreEngine.MatchesTitleOrDescription` drops a
   new listing whose title and posting text mention none of the typed keywords or
   description phrases (a preview without text is kept, since the board matched
   it), and the run reports how many were dropped.
   Per-term yield is capped by the board, not us: Indeed reports ~800-1000
   postings per query at most and only ~360 for `C#` in Germany over 30 days.
   There is **no** distance option (removed on purpose).
   Search keywords come from `Terms` plus `SearchQueryPlanner.KeywordsFromDescription`
   (role phrases + skill names out of the description); both boxes always count together through
   `SearchQueryPlanner.IntentKeywords`, which the scan plan, the score context and the rescore after
   saving workspace settings all use (`ListingMapping.RescoreAsync`; `WorkspaceService.UpdateAsync`
   rescores whenever the profile or the source options changed). `AiAssistantService.SuggestSearchTermsAsync`
   also reads the description. `POST /api/workspaces/{id}/suggest-terms` (and
   `/api/workspaces/suggest-terms` before the workspace is saved) previews the terms for the
   API/scan flow; the dialog no longer has "Suggest search terms" / "Suggest exclusion keywords"
   buttons (removed once the inline ✦ description drafting replaced them).
   The dialog shows only the search brief: the workspace `Goal` and the profile `Skills`
   field are no longer edited there (kept in the DB, CV skills feed matching).
   Exclusions mirror that input: `SearchProfile.ExcludeDescription` is the free-text
   "describe what you don't want" box; `SearchQueryPlanner.ExcludeKeywordsFromDescription`
   pulls keywords out of it (used by `ScoreEngine` together with `ExcludeKeywords`), and the
   same `suggest-terms` endpoint with `exclude: true` returns AI + planner exclusion
   keywords via `AiAssistantService.SuggestExcludeKeywordsAsync`.
   Scoring (`ScoreEngine`) builds the "Match skills" box from weighted lines: **Title match**
   (25, target roles), **Job skills** (30, the skills the posting asks for matched against the
   profile skills and the pasted resume text — the note names the needed skills, how many only
   come from the resume text and which profile skills the ad does not ask for), **Search keywords**
   (20, matched against the job title at
   full weight and the posting text at 0.8 only — company and location never count), **Seniority**
   (10, scored but not shown as a bar: `DtoMapper.MapScoreLines` drops the `seniority` line; it
   runs only when the profile sets one, otherwise `WorkspaceResume.SuggestSeniority` reads the
   level from the pasted resume text) and **Salary**
   (10, only with a minimum). Profile skills are the core of the Job skills line; skills that only the
   resume text names are a bonus capped at a quarter of the profile weight
   (`ResumeSkillBonusShare`), so a long resume never dilutes a focused profile. Exclusion keywords
   from both exclude boxes share one list; seniority words (`junior`, `intern`, `werkstudent`, …)
   only drop a listing whose title or job level carries them, so senior ads that mention mentoring
   juniors stay. Seniority is detected from the job level or the job title (never the posting body,
   where German ads mention Ausbildung/Praktikum in passing) and levels two steps apart score 0.
   The feed is ordered by that score and saving the resume text, keywords, description or filters
   re-ranks it (`ListingMapping.RescoreAsync`).
   The ✦ icon inside both description boxes calls `POST /api/workspaces/{id}/draft-description`
   (and `/api/workspaces/draft-description` before saving) → `ScanService.DraftDescriptionAsync`
   → `AiAssistantService.DraftSearchDescriptionAsync` writes the brief from the pasted resume text,
   the profile and a `SearchBriefContext` built from the live filters (intent keywords, boards,
   location, posted-within, remote-only, job type, exclusions, seniority, work modes) plus the best
   titles the current filter returned, so the drafted brief lines up with the "Match skills" box;
   the dialog sends its unsaved box values with the request. `SearchBriefDraft` is the deterministic
   fallback when the assistant is off. The exclusion draft mirrors the wanted-job box
   (`wantDescription`) and the Seniority selector.
   LinkedIn job pages are read by `LinkedInJobPageClient` and also yield
   `PostedText` ("2 weeks ago"), `ApplicantsText`/`ApplicantsCount`
   ("136 applicants") and `WorkFromHomeType`; the LinkedIn preview records expose
   no applicant count. Board descriptions can arrive as one run-on line, so the
   scrapers emit markdown (headings, bullets, bold survive) and
   `LinkedInJobPageClient.HtmlToText` converts the LinkedIn page HTML into the
   same shape (`## ` headings, `• ` bullets, `**bold**`) and
   `LinkedInPageMapping.Apply` replaces a flattened LinkedIn description with it;
   `POST /api/listings/{id}/refresh` re-reads the page on demand (no UI button —
   scans heal flattened descriptions automatically). LinkedIn answers plain
   HttpClient calls with
   HTTP 403/429 (bot wall, per-IP): `LinkedInPageBrowser` retries in the
   Playwright automation browser, and failures surface as a reader alert —
   never loop retries. `JobDescription.tsx` renders those blocks LinkedIn-style.
   Descriptions of **all** boards are repaired the same way:
   `JobPostingPageClient` reads the application page (ATS portals publish the
   posting as a schema.org `JobPosting` in their JSON-LD block) and converts its
   HTML with `JobPostingPageClient.HtmlToText` / `Normalize` (plain-text postings
   get `SplitRunOn` paragraphs); `DescriptionHealService` replaces run-on records
   both during a scan (after every batch, budget `Crawler:DescriptionPageRequestsPerRun` /
   `DescriptionPageBudgetSeconds` for the whole scan) and through
   `POST /api/workspaces/{id}/descriptions/heal`. Listings with only a board URL
   cannot be healed this way; `JobDescription.tsx` still breaks them at known
   section headings and long run-on paragraphs (`restructureFlat`).
   Company pictures: `CompanyLogoService` shares a known logo across every
   listing of a company, reads LinkedIn company pages, then falls back to
   `CompanyWebsiteLogoClient` — the employer's own website (`<link rel=icon>` /
   apple-touch-icon, then the favicon services) and the ATS apply page
   (logo image, JSON-LD `logo`, JSON-LD `sameAs` website). Board, social and
   portal hosts are rejected (`DomainFrom`, `HostMatchesCompany`,
   `CompanySiteFor`), so a portal favicon or share banner never becomes the
   logo. Budget: `Crawler:WebsiteLogoRequestsPerRun` /
   `WebsiteLogoBudgetSeconds` (shared across the batch steps of one scan);
   `POST /api/workspaces/{id}/logos/refresh` runs a
   thorough pass that ignores the 14-day "nothing found" memory.
   **A scan replaces the feed**: `ScanService.ExecuteRunAsync` clears every listing of the
   workspace (plus their application attempts/questions, batch items and contacts) before
   searching (`ClearListingsAsync`), so the desk only ever shows the results of the latest
   scan. An info issue reports how many old listings were removed.
2. User opens a listing (`Open & fill`), the extension fills the form
   (rules first, ✦ AI icons for uncovered text fields and cover letter fields),
   the user reviews and submits manually. The reader's **Apply** is a plain link to the job
   posting: `Listing.DirectUrl` (the employer's posting page, set by `ApplyUrlResolver` only
   when the page's JobPosting data names the same role — never a careers overview or the
   company site) when known, otherwise `Listing.JobUrl` (the posting on the board).
   The XING scraper ignores a `hiringOrganization.url` on xing.com (the XING company
   profile is not an employer website).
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

Resume text vs uploaded CV file (privacy boundary — do not break):
- `Workspace.ResumeText` (pasted in the workspace settings `#ws-resume-text`
  box) is the **only** resume text that reaches an AI model or the scorer:
  search planning (`ScanService`, `SearchQueryPlanner`), AI term/description
  drafts, the ✦ autofill/cover-letter drafts, AI cover letters, chat, AI
  evaluation, form-field mapping, answer drafting and `ScoreEngine` resume
  skills all read it through `WorkspaceResume.ForAi(workspace)`.
- `Workspace.CvText` is the extraction of the uploaded CV file. It is stored
  and previewed in the settings dialog only; it must never be sent to an AI
  model or used for scoring, and there is no fallback to it anywhere.
- The uploaded PDF (`CvFilePath`) stays attachment-only: `AutofillService`
  serves it to the extension's resume upload field
  (`GET /api/autofill/resume`), which is the sole consumer of the file.
- Saving a changed `ResumeText` counts as `searchChanged` in
  `WorkspaceService.UpdateAsync`: term stats drop and the feed is rescored.

Removed / do not resurrect:
- Automated application queue: the UI (`ApplicationsDialog`, `ApplicationBadge`,
  `ApplicationPanel`, `ApplicationEvidenceView`), the web API client calls, the
  backend `Features/Applications/ApplicationService.cs`, its endpoints
  (`/api/applications*`, `/api/application-batches*`,
  `/api/application-questions/*`, `/api/listings/{id}/apply`) and Telegram
  (notifications, polling commands, settings and `/api/settings/telegram/test`)
  as well as backups (`/api/backup*`, `Features/Backups`) are gone. The `ApplicationAttempt` /
  `ApplicationBatch` / `ApplicationQuestion` tables stay in the DB because the
  scan still clears them. `HeadlessBrowser`, `BrowserAutomation`, `AtsSkills`,
  `AtsPlaybooks`, `AtsDetector`, `ApplicationFormMapper`,
  `FormAutofillDictionary` and `ApplicationAutomationModels` stay: the apply-page
  lookup, contacts, diagnostics and the extension's `/api/autofill/config` need
  them.
- Web cover letter editor in the reader; cover letters are generated from the
  extension ✦ icon (`POST /api/autofill/draft`, `kind: "coverLetter"`).
- Workspace settings for cover-letter language/tone/notes (fields still exist
  in `SearchProfile` JSON; not edited in the UI).
- Goal, Skills and the "More boards" group in workspace settings (the first two
  stay in the DB/JSON, boards come from the fixed `BOARDS` list), and Seniority
  inside "Advanced matching" (it sits in the "What fits" grid).
- Elimination rules editor in workspace settings (`SearchProfile.HardRules` stays
  in the DB/JSON and its rules still run; exclusions are expressed in the
  "describe what you don't want" box instead).
- Floating autofill pill / undo chip in the extension. The small
  `#autojob-status-dock` (✓ Applied / ✕ Rejected, bottom-right, application
  pages only) is intentional and stays.
- Distance (miles/km) search option.

## Key files

- `Features/Workspaces/WorkspaceProfile.cs` — `SearchProfile`, `SourceOptions`,
  `WorkspaceJson` (JSON options; `ReadSourceOptions`).
- `Features/Workspaces/WorkspaceService.cs` — workspace CRUD, CV upload, rescoring
  on save.
- `Features/Workspaces/WorkspaceResume.cs` — `WorkspaceResume.ForAi(workspace)` /
  `Clean(text)`: the one gate for resume text that reaches an AI model or the
  scorer (reads `Workspace.ResumeText` only, cap 40000 chars).
- `Features/Workspaces/HardRuleParser.cs` — `SearchProfile.HardRules` text rules.
- `Features/Scans/ScanService.cs` — scan pipeline, one board per call in small
  batches up to results-per-term, budgets, rate limits.
- `Features/Listings/ListingService.cs` — feed query (`ListAsync` with
  `ApplicationState` stage filter), `UpdateAsync`, stage-by-URL
  `MarkAppliedByUrlAsync`.
- `Features/Assistant/AiAssistantService.cs` — chat, `DraftAutofillAnswerAsync`
  (extension AI icons, cover letters), AI cover letters.
- `Features/Autofill/AutofillService.cs` — facts/patterns/synonyms/CV for the
  extension (`/api/autofill/config`, `/api/autofill/resume`).
- `Features/Scoring/ScoreEngine.cs` — deterministic score + hard rules.
- `Features/Crawler/` — `CrawlerOptions`, `CrawlerSettings` (editable overrides),
  `CrawlerModels`, `CrawlerHttpSession` (`CrawlerHttp.cs`), `BoardStrategy` /
  `IBoardScraper` (`BoardStrategies.cs`), shared parsing helpers (`BoardModels.cs`),
  `ProxyPool`, and `Boards/` (LinkedIn, Indeed and XING scrapers,
  `BoardsCrawlerSearchProvider`).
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

- **Web and desktop UI must always stay consistent; the desktop app is always
  updated from the web frontend app.** The Electron app embeds
  the built `AgentJob.Web` renderer and talks to the same API/data. Any UI,
  dialog, settings, or feature change in the web app must work identically in
  the desktop app (and vice versa); after every web or API change run
  `npm run dist` in `src/AgentJob.Desktop` (rebuilds renderer from the web app,
  publishes the API, rebuilds the installer) and verify both surfaces. Never
  implement desktop-only UI behavior or fork the React components.
- Terse, direct code; no comment noise. Comments explain non-obvious reasons
  (rate limits, workarounds) in plain sentences.
- Sensitive values: never print API keys from `/api/settings` or DB rows.
- Extension DOM ids keep the `autojob-*` prefix and storage keys
  (`autojob.workspace`, `aj_*`) are stable — do not rename.
- `package.json` name is `agentjob-web`; extension manifest version is `1.0.10`
  (bump when content scripts change so users reload it).
- Settings: AI is OpenAI-compatible (`aiBaseUrl`, `aiModel`, `aiEnabled`);
  candidate facts live in `/api/candidate`, autofill dictionaries in settings.

## Docs

- `README.md` — feature summary + how to run.
- `src/AgentJob.Extension/README.md` — extension install and behavior.
