export interface SearchProfile {
  roles: string[];
  skills: string[];
  locations: string[];
  country: string;
  workModes: string[];
  seniority: string;
  minSalary: number | null;
  currency: string;
  excludeKeywords: string[];
  /** Free-text "describe what you don't want"; keywords are extracted from it for exclusions. */
  excludeDescription: string;
  hardRules: string;
  notes: string;
  coverLetterLanguage: string;
  coverLetterTone: string;
  coverLetterNotes: string;
  minScore: number;
  saveMinScore: number | null;
}

export interface SourceOptions {
  boards: string[];
  terms: string[];
  /** Free-text "describe the job you want" input; the planner and AI turn it into search terms. */
  description: string;
  location: string;
  resultsPerTerm: number;
  /** Jobs one board call asks for (one batch); each batch lands in the feed as it arrives. */
  jobsPerBatch: number;
  hoursOld: number | null;
  remoteOnly: boolean;
  easyApplyOnly: boolean;
  jobType: string;
  indeedCountry: string;
  /** Not edited in the dialog: the backend default (100) is the best value. */
  maxDetailsPerRun?: number;
}

export interface DraftDescriptionResult {
  description: string;
  aiUsed: boolean;
}

export interface ScanIssue {
  severity: string;
  board: string | null;
  term: string | null;
  message: string;
  /** When a rate-limited board is asked again; only set on the slow-down warnings. */
  retryAt?: string | null;
  retrySeconds?: number | null;
}

export interface ScanRun {
  id: string;
  workspaceId: string;
  trigger: string;
  status: string;
  stage: string;
  startedAt: string;
  finishedAt: string | null;
  foundCount: number;
  newCount: number;
  strongMatchCount: number;
  droppedCount: number;
  mergedCount: number;
  requestsCount: number;
  terms: string[];
  issues: ScanIssue[];
  error: string | null;
}

export interface ScanTask {
  id: string;
  term: string;
  board: string;
  status: string;
  nextOffset: number;
  attempts: number;
  lastError: string | null;
  nextAttemptAt: string | null;
  updatedAt: string;
}

/** A failed search waiting in the queue; `runId` is the run that can resume it. */
export interface SearchQueueItem {
  id: string;
  runId: string;
  term: string;
  board: string;
  nextOffset: number;
  attempts: number;
  lastError: string | null;
  updatedAt: string;
}

export interface ListingStats {
  total: number;
  strongMatches: number;
  new: number;
  shortlisted: number;
  applied: number;
  interview: number;
  rejected: number;
  dismissed: number;
}

export interface WorkspaceSummary {
  id: string;
  title: string;
  goal: string;
  totalListings: number;
  strongMatches: number;
  newListings: number;
  shortlisted: number;
  applied: number;
  interview: number;
  rejected: number;
  dismissed: number;
  intervalMinutes: number;
  scheduleEnabled: boolean;
  lastScanAt: string | null;
  nextScanAt: string | null;
  scanning: boolean;
  lastRunStatus: string | null;
  createdAt: string;
  updatedAt: string;
}

export interface WorkspaceDetail {
  id: string;
  title: string;
  goal: string;
  profile: SearchProfile;
  sourceOptions: SourceOptions;
  cvFileName: string | null;
  cvTextLength: number;
  cvText: string;
  /** Pasted resume text: the only resume text AI drafts and scoring read. */
  resumeText: string;
  intervalMinutes: number;
  scheduleEnabled: boolean;
  lastScanAt: string | null;
  nextScanAt: string | null;
  createdAt: string;
  updatedAt: string;
  stats: ListingStats;
  activeRun: ScanRun | null;
  lastRun: ScanRun | null;
  /** True while the API is still finishing listings (logos, descriptions, scores) in the background. */
  polishing: boolean;
  /** Listings the background finish pass has not reached yet. */
  polishRemaining: number;
  /** True when the user stopped the finish pass; Resume continues it. */
  polishStopped: boolean;
  /** Searches of the last run that never finished; Resume remaining continues them. */
  remainingSearches: number;
}

export interface WorkspacePayload {
  title: string;
  goal: string;
  profile: SearchProfile;
  sourceOptions: SourceOptions;
  /** Pasted resume text: the only resume text AI drafts and scoring read. */
  resumeText: string;
  intervalMinutes: number;
  scheduleEnabled: boolean;
}

export interface ListingCounts {
  total: number;
  new: number;
  shortlisted: number;
  applied: number;
  interview: number;
  rejected: number;
  dismissed: number;
  strongMatches: number;
}

export interface ListingSummary {
  id: string;
  workspaceId: string;
  source: string;
  title: string;
  company: string;
  location: string;
  companyLogo: string | null;
  jobUrl: string;
  directUrl: string | null;
  postedDate: string | null;
  isRemote: boolean;
  jobType: string | null;
  jobLevel: string | null;
  salaryMin: number | null;
  salaryMax: number | null;
  salaryCurrency: string | null;
  salaryInterval: string | null;
  score: number;
  excluded: boolean;
  excludedBy: string | null;
  eligibility: string;
  eligibilityReason: string | null;
  liveness: string;
  livenessReason: string | null;
  livenessCheckedAt: string | null;
  status: string;
  starred: boolean;
  hasDescription: boolean;
  hasCoverLetter: boolean;
  firstSeenAt: string;
  lastSeenAt: string;
  workFromHomeType: string | null;
  postedText: string | null;
  applicantsText: string | null;
  applicantsCount: number | null;
  listingType: string | null;
  /** True when the posting applies on the board itself (Easy Apply / Einfach bewerben). */
  easyApply: boolean | null;
}

export interface ScoreLine {
  key: string;
  label: string;
  weight: number;
  ratio: number;
  note: string | null;
}

export interface RuleResult {
  rule: number;
  text: string;
  ifNotStated: 'accept' | 'reject' | 'hold' | string;
  result: 'pass' | 'fail' | 'unknown' | string;
  evidence: string;
}

export interface AiEvaluation {
  verdict: string;
  score: number;
  summary: string;
  redFlags: string[];
  gaps: string[];
  questions: string[];
  recommendation: string;
  evaluatedAt: string | null;
}

export interface ListingDetail extends Omit<ListingSummary, 'hasDescription' | 'workFromHomeType'> {
  externalId: string;
  ats: string;
  workFromHomeType: string | null;
  vacancyCount: number | null;
  description: string;
  emails: string | null;
  skills: string | null;
  companyUrl: string | null;
  companyIndustry: string | null;
  jobFunction: string | null;
  experienceRange: string | null;
  companyRating: string | null;
  companyReviewsCount: number | null;
  companyNumEmployees: string | null;
  companyRevenue: string | null;
  companyAddresses: string | null;
  companyDescription: string | null;
  scoreLines: ScoreLine[];
  ruleResults: RuleResult[];
  aiEvaluation: AiEvaluation | null;
  notes: string;
  coverLetter: string;
  coverLetterUpdatedAt: string | null;
  firstRunId: string | null;
}

export interface AppSettings {
  applicationMode: 'collect' | 'auto';
  autoCoverLetter: boolean;
  autoAttachResume: boolean;
  autoApplyDailyLimit: number;
  outreachDailyLimit: number;
  browserHeadless: boolean;
  chromeProfilePath: string;
  aiEnabled: boolean;
  aiBaseUrl: string;
  aiApiKey: string;
  aiModel: string;
  autofillFieldPatternsJson: string;
  autofillOptionSynonymsJson: string;
  crawler: CrawlerSettings;
  crawlerDefaults: CrawlerSettings;
  proxyEnabled: boolean;
  proxies: string[];
}

export interface CrawlerSettings {
  linkedInPageDelayMilliseconds: number;
  linkedInPageBudgetSeconds: number;
  rateLimitCooldownMinutes: number;
  searchBudgetMinutes: number;
}

export interface CandidateProfile {
  firstName: string;
  lastName: string;
  email: string;
  phone: string;
  address: string;
  city: string;
  postalCode: string;
  country: string;
  linkedInUrl: string;
  website: string;
  gitHubUrl: string;
  salaryExpectation: string;
  noticePeriod: string;
  workAuthorization: string;
  availability: string;
  languages: string;
}

export type CandidatePayload = Partial<CandidateProfile>;

export interface AssistantMessage {
  role: 'user' | 'assistant';
  content: string;
}

export interface AssistantChatResponse {
  reply: string;
  model: string;
}

export interface AssistantTestResult {
  ok: boolean;
  message: string;
}

export interface ApplicationStateCounts {
  all: number;
  toApply: number;
  running: number;
  needsYou: number;
  applied: number;
  failed: number;
  cancelled: number;
}

export interface ListingPage {
  items: ListingSummary[];
  total: number;
  counts: ListingCounts;
  applicationCounts: ApplicationStateCounts;
}

export interface Health {
  status: string;
  crawler: {
    ok: boolean;
    name: string;
    version: string | null;
    error: string | null;
  };
  ai: {
    enabled: boolean;
    model: string | null;
  };
}

export interface CvUploadResult {
  fileName: string;
  characters: number;
  suggestedSkills: string[];
  preview: string;
}

export interface ListingFilters {
  app: string;
  q: string;
  sort: string;
  minScore: string;
}
