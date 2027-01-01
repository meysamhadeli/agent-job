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

`deployments/docker-compose.yml` bind-mounts that **same** host folder into the container
(`${AGENTJOB_DATA_DIR:-${APPDATA}/AgentJob/App_Data}:/app/App_Data`), so a compose run shows
exactly the workspaces, listings and settings of the local `dotnet run` / Electron run. There is
no private volume any more: the SQLite file is shared, so only one API may write it at a time
(stop the local API before `docker compose up`, or point `AGENTJOB_DATA_DIR` elsewhere).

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
  skipped before its page is read). Because of that skipping, a batch offset cannot be a search
  page offset: `XingSearchCache` (`Boards/XingSearchCache.cs`) holds one cursor per search
  (search URL + easyApplyOnly + hoursOld, 10 min) that the batches of a term share — the search
  page is read once, cards are read in order and the batch returns `Jobs.Skip(offset).Take(wanted)`.
  Counting offsets by returned postings instead made the next batch land back on cards the
  previous one had already walked (measured: "30 returned in 3 batches" but only 14 distinct jobs);
  the employer's `applyUrl` becomes `JobUrlDirect` →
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
  fallback). No proxy address is hardcoded anywhere; `ProxyPool` rotates the configured ones
  and probes `https://www.linkedin.com/robots.txt` (not the guest search: a bare probe burns
  one of the ~3 reads an address is allowed and can flag it) with the crawler's user agent.
  `CrawlerProxy` builds every `WebProxy`: inside a container a loopback address
  (`http://127.0.0.1:3129`, a VPN client's local port) is rewritten to
  `host.docker.internal`, and `deployments/docker-compose.yml` maps that name
  (`extra_hosts: host.docker.internal:host-gateway`) — without it the container dials its own
  loopback and every request fails with "The proxy did not answer". The page lookups
  (`LinkedInJobPageClient`, `JobPostingPageClient`, `CompanyWebsiteLogoClient`,
  `ApplyUrlResolver`) go through `ProxyHttpClients`, which hands out one client per proxy
  address and rotates per read, so descriptions and logos are not fetched over the exit the
  board just throttled. A configured proxy list whose addresses all fail the check is never
  bypassed for the direct connection (that is the blocked exit): the provider re-checks the
  list a few times with a short pause and only then ends the batch with the proxy error.
- Scan tasks are durable: every scan run has one `ScanTask` row per (run, term, board)
  (`Entities.cs`, unique index `IX_ScanTasks_RunId_Term_Board`), updated at each per-batch save with
  `NextOffset`, `Status` (`pending` / `failed` / `done`), `Attempts`, `LastError`, `NextAttemptAt`.
  `GET /api/runs/{id}/tasks` lists them; `POST /api/runs/{id}/resume` starts a run that continues the
  non-done tasks from their offsets (keeps the existing listings, no feed clear). The failed
  searches are shown in the **Failed searches** grid (`ListingFeed.tsx`, Retry / Skip via
  `resumeRun`). `ScanScheduler` calls `ResumeDueSearchesAsync` every 30 s: a failed row is resumed
  after 2 min × attempts; a row with `MaxSearchTries` (3) failed tries is no longer auto-resumed but stays
  `failed` in the grid (manual Retry / Skip). Restart durability: `RecoverInterruptedAsync` marks an
  interrupted run `failed` (stage `interrupted`) and its open searches `pending` via `PendOpenSearchesAsync`
  (offset kept, no attempt counted). `WorkspaceDetailDto.RemainingSearches` counts the last run's non-done
  tasks and drives the desk's **Resume remaining** / **Rescan from scratch** banner. A fresh scan
  (`ExecuteRunAsync` without `resumeFromRunId`) deletes the workspace's older `ScanTasks`. Every board error and cooldown wait writes both a notification
  issue and a failed task row (`taskError` in the batch save; cooldown call site). Known limit: `resultsLimit`
  counts only new listings on a resumed run.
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
  updates while the scan runs. The run row's one-line tally reconciles the numbers:
  `found` (postings the board returned) · `new` (listings kept) · `strong` ·
  `dropped` (off-topic keyword filter, below the save score, over the results limit;
  `ScanRun.DroppedCount`) · `merged` (duplicates folded into the best match;
  `ScanRun.MergedCount`), so a scan whose feed is smaller than the raw count says why
  without opening the issues below it.
  Default boards are `linkedin` + `indeed` (LinkedIn guest search answers 429 quickly
  on a residential IP). Proxies are optional and set in **Settings → Proxy** (the app
  always bypasses the OS proxy): when enabled, each search leaves through the next
  proxy address.
  A term is crawled in **small batches** (`SourceOptions.JobsPerBatch`, 10 = one
  search-page read on every board; a workspace setting), and
  `ScanService` keeps paging the same term up to its `SourceOptions.ResultsPerTerm`
  target (1000). Every batch is written to the feed right after it returns, so the desk
  fills while the scan still runs (the web UI polls `getWorkspace` + `listListings`
  while a run is active) and a 429 only cuts off the tail of one batch instead of a
  whole term. The report keeps **one** success row per board and term with the running
  total ("400 jobs returned in 8 batches."), not one row per batch. Clearing the old
  feed is silent (logged only, no info issue).
  On LinkedIn the batch at `offset 0` reads the public search page (up to 60 cards in one
  request) but returns only its 10-job slice (`request.ResultsWanted`); the rest stays in
  `LinkedInSearchPageCache` (10 min, shared by the provider) and the next batches of the term
  take their slices from there without a request, so a 100-job term costs the same 5 page reads
  (`60 + 4 × 10`) while the feed fills batch by batch. A term is therefore fetched as
  100 = 10 × 10 batches, each saved to the feed as it arrives.
  Batches of one term always run **one after another** on every board: no board gets two
  search calls at once (`ScanService.SearchBatchAsync` asks a single request, and there is
  no parallel-batch option any more — parallel calls only burn a board's per-address quota
  faster and answer HTTP 429 sooner). A batch that comes back short (`BoardJobCount`) ends
  the term, and the report counts every batch the term returned.
  Measured board limits drive the pacing (`CrawlerOptions.Paced` adds a random 0-35 %
  on top of every minimum gap, because a fixed cadence reads as a bot): Indeed has no
  rate limit, XING needs a short page gap, LinkedIn answers 429 after a small burst.
  `Crawler:UserAgent` (a current desktop Chrome) is sent on every board request. A
  refused batch is **never dropped**: `ScanService` waits out the cooldown
  (`WaitForBoardCooldownAsync`, the desk shows the countdown with Retry now / Skip) and
  asks the same batch again from the same offset, and the cooldown grows with every pass
  that delivered nothing (`BackOffBoardCooldown`: `RateLimitCooldownMinutes` x 2^(pass-1),
  cap 15 min; LinkedIn's 429 clears within about a minute, the number the jobspy project
  documents) so a real penalty on the exit address is not poked every minute — the report
  then suggests a proxy in Settings → Proxy. Only a backend
  `Crawler:RateLimitRetryCount` of 0 (or the user's Skip) leaves a board alone for the run, and
  the cooldown is written down for the next
  scan. A cooldown saved by an earlier scan is **waited out** by the next scan's first batch
  (the desk can cut it short with Retry now / Skip) instead of dropping the board for the
  whole run, so a scan never comes back empty just because the previous one ended on a 429.
  A retry pause grows geometrically per attempt (`RateLimitRetryDelaySeconds` x 2^(attempt-1):
  30 s, 60 s, 120 s) and the scan-level retry is skipped when the pacer already recorded a
  refusal (`pacer.IsBlocked()`), so the pacer's pause and the scan's pause never stack into a
  multi-minute stall.
  LinkedIn's rate limit is per exit address and shared by the guest search and the guest
  posting fragment: measured, about **three reads in a row pass, the fourth answers
  HTTP 429**, a refused read stays refused for ~30 s (about a minute after a heavier
  burst), the 429 has **no `Retry-After`** and its body is a Cloudflare challenge page,
  and parallel readers made it far worse (25 % pass rate, then an hours-long block).
  Jobspy's rule is the same: "LinkedIn rate limits bursts of requests with a 429, which
  clears within about a minute. Use proxies for larger searches."
  `Features/Listings/LinkedInPagePacer.cs` is the control loop that follows from it: an
  AIMD learner **per exit address** (the direct connection or one proxy), one read in
  flight at a time per address, gap starting from `Crawler:LinkedInPageDelayMilliseconds`
  (8000 ms), **x0.85 after every 3 reads that pass** once the gap is at or below the
  configured one, **x0.7 on every passing read** while it sits above it (a gap a refusal
  doubled is the tail of a block, not a learned limit), **x2 on every 429 plus a pause of
  at least 30 s** (the measured refusal window; a shorter pause retries into the same
  block and doubles the gap again), honouring a longer `Retry-After`, floor 2 s, ceiling
  60 s. The
  pacer is a DI singleton: `LinkedInBoardScraper` (guest search, paced when the proxies do
  not rotate) and `ScanService` (listing page reads and the background polish) take their
  turn in the same learner, so the search stops burning the page reads' share of the
  quota. The learned gap of the direct address is written to the
  `LinkedInPageGapMilliseconds` app-setting row at the end of a scan/polish and restored
  on the next run (capped at 2 x the configured gap, so a gap learned during a long block
  cannot lock the next run at 60 s).
  The scraper keeps the session cookies (`ClearCookies: false`) and sends **no** `referer`:
  measured, `referer: https://www.linkedin.com/jobs/search` alone turns a passing read into
  HTTP 999. A 429 answer hands out the session cookies (bcookie, lidc, JSESSIONID) and the
  next read that replays them answers 200 with the job cards, while a fresh jar is refused
  again, so the jar is kept across a 429/403/timeout; only HTTP 999 drops it
  (`ICrawlerHttp.ResetCookies`), because its body is the bot-check page that sets
  `trkCode` / `trkInfo`. Alongside the pacer it keeps its own fallback (`pageDelay` from
  `Crawler:LinkedInSearchPageDelayMilliseconds` 7000 ms plus `Paced` jitter) for the
  rotating-proxy case. `BoardsCrawlerSearchProvider` holds ONE `CrawlerHttpSession` per
  proxy set + user agent (`HttpFor`), so the cookie jar survives between the batches of a
  scan; the session retries inside itself only when the proxies rotate to a new address
  (`Rotates`), one address never gets three unpaced attempts. A page that still answers
  429/403/999, times out or comes back with no job cards (LinkedIn's soft block page) is
  asked again after the pacer's pause (`MaxPacedPageThrottles` 1 per page; the jobs read
  so far are kept either way). HTTP 999 is LinkedIn's block code for a replayed bot-check
  cookie or a flagged address: it is treated like a 429, but it is the one code that drops
  the cookie jar (`ICrawlerHttp.ResetCookies`), since the 429 cookies are what make the
  next read pass. When the address is still
  blocked after that retry the scraper ends the batch instead of falling into
  `seeMoreJobPostings` (a read into the same block), and the scan asks the same offset again
  after the board cooldown. After `MaxEmptyBoardPasses` (3) cooldown waits in a row that
  deliver nothing, the board is left alone for the rest of the run (error row, proxy hint,
  cooldown saved for the next scan) so a blocked address cannot hold a scan for its whole
  budget.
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
  Scan order is two-phase: every search batch is only fetched and saved first (raw previews
  in the feed). After the last batch, all new listings are scored once (`ScoreBatchAsync`),
  then the survivors are completed in chunks of `CrawlerOptions.MaxDetailBatchSize`
  (`EnrichBatchAsync`: company logos, descriptions, LinkedIn pages), and each chunk is
  re-scored. Failed page reads are not retried inside that phase (`LinkedInPending` is
  cleared per chunk); the background polish fills them later. The completion step below
  describes what each chunk does: its LinkedIn job pages are read
  (`EnrichLinkedInAsync`), company logos filled (`CompanyLogoService`), run-on
  descriptions healed (`DescriptionHealService`) and the listings scored, so the desk
  shows logos, full text and match scores while the scan still runs — a stopped or
  interrupted scan never leaves raw previews behind. The per-scan lookup budgets
  (`LookupBudget`: company pages, company websites, description pages) are shared by all
  batch steps; a live batch's apply-page lookup is capped to 5 s / 10 requests
  (`ScanService.ScanApplySeconds` / `ScanApplyRequests`) and `ApplyUrlResolver.FillAsync`
  cancels its in-flight lookups when its window closes, so a slow employer site cannot
  stall the search by minutes (the background polish still has the full allowance); the
  LinkedIn job page allowance (`MaxDetailsPerRun` pages and `LinkedInPageBudgetSeconds`)
  applies per batch and listings a batch did not reach wait in `LinkedInPending` for the
  next batch. The reads are **sequential through the pacer** (parallel readers measured
  far more 429s) and happen **during the scan**: a batch reads its pages as long as the
  page budget window is open and one read still fits in it, the stage says "Reading
  LinkedIn listing pages (7 of 10)", and two refused reads end the step — so a card
  arrives with its description instead of the desk sitting on "Finishing" afterwards.
  What is left over is read by the
  background polish, which runs the same pacer with `patient: true` and a 20-minute total
  cap per pass (`ScanService.PolishWindow`, shared across chunks; `PolishRemaining` feeds the
  banner's "N left" via `WorkspaceDetailDto.PolishRemaining`), and each listing is asked at
  most once per pass (`LinkedInPending` cleared per chunk): a refused listing goes back to the end of the queue and is asked
  again after the pacer's pause, and it saves after every page so the desk fills while
  the polish runs. Three refused reads in a row (without one page coming back) end the
  chunk (`PatientBlockLimit`): the address is blocked beyond a normal window, so the
  listings stay unfinished and the next scan asks again instead of the ribbon spinning
  for its whole hour — the listings themselves are the queue (an unfinished listing
  still misses its logo or a structured description, which is what `NeedsPolish` and
  `ResumePolishAsync` look for, so it survives app restarts).
  `LinkedInJobPageClient` reads the public guest
  posting fragment (`/jobs-guest/jobs/api/jobPosting/{id}`, ~1 s, same markup as the job
  page) and falls back to `/jobs/view/{id}`; a 429 keeps its `Retry-After` on the result.
  A page 429 no longer touches the board cooldown (that stays for the guest search): the
  pacer pauses the bucket and the read is queued. The scan report keeps one "refused N of
  M listing page reads" note per budget. When the headless lookup browser is not
  installed (the Docker image ships no Chromium) or its Playwright driver cannot start,
  `HeadlessBrowser` fails fast and remembers it for 10 min (`HeadlessBrowser.Installed` /
  `CanLaunch`), so the browser fallback costs one quick try instead of a launch timeout
  per page.
  `RecoverInterruptedAsync` and the end of every scan start `PolishWorkspaceAsync` in
  the background for listings that still miss a score, a company picture or a readable
  description, so an unfinished feed heals itself without a new scan (cancelled as soon
  as a scan starts). The polish scores every card before any page is read, then works
  through the listings from the best match down, so the top of the desk completes first,
  and it scores a card again after its page replaced the preview text. The notes the
  finish pass collects (HTTP 429, lookup budgets) are appended to the last scan run
  (`AppendRunIssuesAsync`), so the notification bell states what happened instead of only
  the log carrying it.
  Every notification row about a rate limit is **red and names HTTP 429**: the backend
  messages say `HTTP 429` ("answered HTTP 429 to 3 listing page reads in a row — this exit
  address is blocked, so 19 unfinished listings wait for the next scan"), and the web
  falls back to a red row plus an appended `(HTTP 429)` for notes stored by an earlier
  build (`RATE_LIMIT_TEXT` in `App.tsx`). A plain note stays grey, a result row green.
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
  The Settings dialog has **no Job crawler tab** any more. The batch size is a
  workspace setting: the workspace dialog's "Where to search" section holds the job boards,
  "Posted within", "Results per scan" (`#ws-results-per-term`) and "Jobs per batch"
  (`#ws-jobs-per-batch`, 10–100 but never more than "Results per scan") share one row; the
  "Easy apply only" toggle (`#ws-easy-apply`, "Easy apply" row) sits at the end of the
  "What fits" section; job type and remote
  only still travel in `SourceOptions`/`WorkspacePayload` but are not edited in the
  dialog (defaults: 1000, any type, off). Everything else about the crawler is backend-only
  tuning in appsettings.json's `Crawler` section: the retry count
  (`Crawler:RateLimitRetryCount`, 3), the LinkedIn gap between search pages
  (`LinkedInSearchPageDelayMilliseconds`), the first pause after a 429
  (`RateLimitRetryDelaySeconds`, 30 s, doubling per retry), the board cooldown and the
  LinkedIn job-page budget — none of them is editable in the desk. `CrawlerSettingsStore` /
  `LiveCrawlerOptions` still exist for the cooldown/budget overrides and `IOptions<CrawlerOptions>`
  resolves to the live store, so a saved change applies to the next scan. `SettingsService`
  exposes the DTOs as `crawler` / `crawlerDefaults` (four tuning numbers only), and `/api/health`
  reports the crawler under `crawler`.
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
   `ResultsPerTerm` (the **cap of the desk**: the scan keeps at most that many
   listings, default 1000, max 2000; every keyword is still searched for up to
   that many — keywords are alternatives, so two of them can overshoot — and the
   search stops as soon as the limit is reached; the feed is trimmed **after** the
   duplicate merge, so the cap counts distinct roles (trimming before the merge left
   the desk short of the configured number), `ScanService` `resultsLimit` /
   `droppedOverLimit`, reported as "N listings were not kept: the scan reached the
   limit of M results."; the dialog labels it "Results per scan"),
   `HoursOld`, `RemoteOnly`, `EasyApplyOnly`,
   `JobType`, `IndeedCountry`, `MaxDetailsPerRun` (LinkedIn job pages one batch may
   read for logo, description, posting age and applicants, default and maximum 100 — a
   batch is at most 50 jobs, so the default covers all of it; LinkedIn previews carry
   none of them, and `Crawler:LinkedInPageBudgetSeconds` 360 per batch with
   `LinkedInPageDelayMilliseconds` 8000 is what stops the step earlier; what a batch
   does not reach is read with the next batch; not edited in the dialog: the backend
   default is the best value), and up to `MaxTerms = 20`
   search terms. The scan plan is **only** what the user typed: `Terms` split one
   by one — no AI terms, no local-language or CV expansions, no proven-term
   additions (`ScanService.ExecuteRunAsync` and `ResolveTerms`). The description
   becomes the terms only when the keyword box is empty, and roles/goal are the
   last fallback. Keywords are **alternatives (OR)**: `SearchQueryPlanner.ListSeparators`
   splits a typed keyword on comma, semicolon, pipe, slash, newline **and dash**
   (`"C#, .NET"` and `"C#-.NET"` both become two board searches), and the keyword
   filter keeps a posting when **any** word of the keyword shows up
   (`ScoreEngine.MatchesTitleOrDescription` → `MatchesAnyToken`, so `"C# .NET"`
   keeps an ad that only says `C#`), while the exclusion keywords stay AND inside
   one keyword and OR across the list. After searching,
   `ScoreEngine.MatchesTitleOrDescription` drops a new listing whose title and
   posting text mention none of the typed keywords or description phrases (a
   preview without text is kept, since the board matched it), and the run reports
   how many were dropped.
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
   (25, target roles), **Job skills** (30, the **share of the job's asks the candidate covers**:
   every skill the posting text names counts once — the candidate skills that appear in the title
   or text, plus the asks `CvTextExtractor.SuggestSkills` finds in the posting text that the
   candidate does not cover (`CoversSkill`: "SQL" covers "SQL Server", ".NET" does not cover
   "ASP.NET Core") — so the note reads "Job needs …; you have all of them" or "…; missing: …",
   and a profile skill the ad never asks for costs nothing; the title is left out of the
   missing-scan because a term that only names the role is what Title match scores), **Search
   keywords** (20, the share of the active keywords the posting mentions — the bar counts found
   keywords only, the note says how many sat in the title and how many only in the posting text —
   company and location never count), **Seniority**
   (10, shown like every other line so the points add up to the ring; it runs only when the
   profile sets one, otherwise `WorkspaceResume.SuggestSeniority` reads the level from the pasted
   resume text) and **Salary** (10, only with a minimum). Profile skills and the skills only the
   pasted resume text names count the same on the Job skills line. Exclusion keywords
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
- **When the user asks for the app to be run, the AI runs it itself in the live
  browser** — in VS Code Copilot: start the API and web dev servers (or
  `docker compose`) from the terminal, then open the app in Copilot's live
  browser (`http://localhost:5173`, `open_browser_page`) and verify the UI there
  with the browser tools (read the page, click, screenshot). Never ask the user
  to start it, never treat curl/API/log output alone as a UI check, and never
  report a change as verified without running it in the browser.
- **Update order: web first, then desktop.** After every frontend change, run
  `npm run dist` in `src/AgentJob.Desktop` as part of the same task so the
  desktop app is never behind the web app.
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

When a change adds or alters a user-visible feature, a run/build step, a setting or a
behaviour the README describes, update `README.md` in the same task (e.g. the failed-search
queue). Keep the README in sync with the web and desktop builds.
- `src/AgentJob.Extension/README.md` — extension install and behavior.
