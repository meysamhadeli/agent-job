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
  hoursOld: number | null;
  remoteOnly: boolean;
  easyApplyOnly: boolean;
  jobType: string;
  indeedCountry: string;
  /** Not edited in the dialog: the backend default (100) is the best value. */
  maxDetailsPerRun?: number;
}

export interface SuggestSearchTermsResult {
  keywords: string[];
  terms: string[];
  aiUsed: boolean;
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
  requestsCount: number;
  terms: string[];
  issues: ScanIssue[];
  error: string | null;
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

export interface LivenessBatchResult {
  checked: number;
  active: number;
  expired: number;
  uncertain: number;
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
  telegramEnabled: boolean;
  telegramBotToken: string;
  telegramChatId: string;
  telegramNotifyScans: boolean;
  telegramNotifyStrongMatches: boolean;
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
  linkedInResultsPerRequest: number;
  linkedInSearchPageDelayMilliseconds: number;
  linkedInPageDelayMilliseconds: number;
  linkedInPageBudgetSeconds: number;
  rateLimitRetryCount: number;
  rateLimitRetryDelaySeconds: number;
  rateLimitCooldownMinutes: number;
  searchBudgetMinutes: number;
  batchParallelism: number;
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

export interface FieldOption {
  value: string;
  label: string;
}

export interface ApplicationQuestion {
  id: string;
  attemptId: string;
  listingId: string;
  label: string;
  fieldType: string;
  options: FieldOption[];
  answer: string;
  answered: boolean;
  createdAt: string;
  answeredAt: string | null;
}

export interface ApplicationFilledField {
  label: string;
  value: string;
  kind: string;
}

export interface ApplicationEvidence {
  url: string;
  pageTitle: string;
  fieldsFilled: number;
  filledFields: ApplicationFilledField[];
  filledLabels: string[];
  skippedLabels: string[];
  notes: string[];
  confirmationText: string | null;
  capturedAt: string | null;
  submitClicked: boolean;
  confirmed: boolean;
  unconfirmed: boolean;
  ats: string;
}

export interface ApplicationAttempt {
  id: string;
  listingId: string;
  workspaceId: string;
  mode: string;
  status: string;
  currentUrl: string;
  pageTitle: string;
  note: string;
  error: string;
  fieldsFilled: number;
  questions: ApplicationQuestion[];
  listingTitle: string;
  company: string;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  updatedAt: string | null;
  evidence: ApplicationEvidence | null;
}

export interface ApplicationBatchItem {
  id: string;
  listingId: string;
  position: number;
  status: string;
  attemptId: string | null;
  title: string;
  company: string;
  error: string;
  updatedAt: string;
}

export interface ApplicationBatch {
  id: string;
  workspaceId: string;
  mode: string;
  scope: string;
  status: string;
  note: string;
  error: string;
  totalCount: number;
  processedCount: number;
  submittedCount: number;
  preparedCount: number;
  needsUserCount: number;
  failedCount: number;
  skippedCount: number;
  currentListingId: string | null;
  currentAttemptId: string | null;
  currentTitle: string;
  currentCompany: string;
  items: ApplicationBatchItem[];
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  updatedAt: string | null;
}

export interface Contact {
  id: string;
  listingId: string;
  workspaceId: string;
  name: string;
  role: string;
  profileUrl: string;
  source: string;
  note: string;
  status: string;
  createdAt: string;
  sentAt: string | null;
}

export interface FindContactsResponse {
  contacts: Contact[];
  message: string;
}

export interface Diagnostics {
  version: string;
  dataDirectory: string;
  databasePath: string;
  databaseBytes: number;
  workspaces: number;
  listings: number;
  activeApplications: number;
  pendingQuestions: number;
  contacts: number;
  browserReady: boolean;
  browserError: string | null;
  browserProfileDirectory: string;
  aiConfigured: boolean;
  telegramConfigured: boolean;
  checkedAt: string;
}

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

export interface TelegramTestResult {
  ok: boolean;
  message: string;
}

export interface RestoreResult {
  workspaces: number;
  listings: number;
  mode: string;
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
