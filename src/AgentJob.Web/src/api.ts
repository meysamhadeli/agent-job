import type {
  AppSettings,
  AssistantChatResponse,
  AssistantMessage,
  AssistantTestResult,
  CandidatePayload,
  CandidateProfile,
  Contact,
  CvUploadResult,
  Diagnostics,
  DraftDescriptionResult,
  FindContactsResponse,
  Health,
  ListingDetail,
  ListingFilters,
  ListingPage,
  LivenessBatchResult,
  RestoreResult,
  ScanRun,
  SuggestSearchTermsResult,
  TelegramTestResult,
  WorkspaceDetail,
  WorkspacePayload,
  WorkspaceSummary,
} from './types';

const API_BASE = import.meta.env.VITE_API_URL ?? window.agentJobDesktop?.apiBaseUrl ?? '';

export class ApiError extends Error {
  status: number;
  errors?: Record<string, string[]>;

  constructor(message: string, status: number, errors?: Record<string, string[]>) {
    super(message);
    this.status = status;
    this.errors = errors;
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(`${API_BASE}/api${path}`, {
    ...init,
    headers: {
      ...(init?.body && !(init.body instanceof FormData) ? { 'Content-Type': 'application/json' } : {}),
      ...(init?.headers ?? {}),
    },
  });
  if (!response.ok) {
    let message = `Request failed (${response.status}).`;
    let errors: Record<string, string[]> | undefined;
    try {
      const problem = await response.json();
      message = problem.detail || problem.title || message;
      errors = problem.errors;
    } catch {
      // The body was not JSON; keep the generic message.
    }
    throw new ApiError(message, response.status, errors);
  }
  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

function listingQuery(filters: ListingFilters, skip = 0): string {
  const params = new URLSearchParams();
  params.set('applicationState', filters.app);
  params.set('sort', filters.sort);
  if (filters.q.trim()) params.set('q', filters.q.trim());
  if (filters.minScore) params.set('minScore', filters.minScore);
  params.set('take', '300');
  if (skip > 0) params.set('skip', String(skip));
  return params.toString();
}

export const api = {
  health: () => request<Health>('/health'),

  listWorkspaces: () => request<WorkspaceSummary[]>('/workspaces'),
  getWorkspace: (id: string) => request<WorkspaceDetail>(`/workspaces/${id}`),
  createWorkspace: (payload: WorkspacePayload) =>
    request<WorkspaceDetail>('/workspaces', { method: 'POST', body: JSON.stringify(payload) }),
  updateWorkspace: (id: string, payload: Partial<WorkspacePayload>) =>
    request<WorkspaceDetail>(`/workspaces/${id}`, { method: 'PUT', body: JSON.stringify(payload) }),
  deleteWorkspace: (id: string) => request<void>(`/workspaces/${id}`, { method: 'DELETE' }),
  uploadCv: (id: string, file: File) => {
    const form = new FormData();
    form.append('file', file);
    return request<CvUploadResult>(`/workspaces/${id}/cv`, { method: 'POST', body: form });
  },
  startScan: (id: string) =>
    request<{ run: ScanRun }>(`/workspaces/${id}/scan`, { method: 'POST' }),
  cancelScan: (id: string) =>
    request<void>(`/workspaces/${id}/scan/cancel`, { method: 'POST' }),
  retryScanNow: (id: string) =>
    request<void>(`/workspaces/${id}/scan/retry`, { method: 'POST' }),
  skipScanBoard: (id: string, board: string) =>
    request<void>(`/workspaces/${id}/scan/skip`, { method: 'POST', body: JSON.stringify({ board }) }),
  suggestSearchTerms: (
    id: string | null,
    payload: { description: string; location?: string; country?: string; exclude?: boolean; resumeText?: string },
  ) =>
    request<SuggestSearchTermsResult>(id ? `/workspaces/${id}/suggest-terms` : '/workspaces/suggest-terms', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  draftDescription: (
    id: string | null,
    payload: {
      exclude?: boolean;
      description?: string;
      wantDescription?: string;
      location?: string;
      country?: string;
      resumeText?: string;
      terms?: string[];
      boards?: string[];
      hoursOld?: number | null;
      remoteOnly?: boolean;
      jobType?: string;
      excludeKeywords?: string[];
      excludeDescription?: string;
      seniority?: string;
      workModes?: string[];
    },
  ) =>
    request<DraftDescriptionResult>(id ? `/workspaces/${id}/draft-description` : '/workspaces/draft-description', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  checkWorkspaceLiveness: (id: string, payload?: { listingIds?: string[]; limit?: number }) =>
    request<LivenessBatchResult>(`/workspaces/${id}/liveness`, { method: 'POST', body: JSON.stringify(payload ?? {}) }),
  getRun: (id: string) => request<ScanRun>(`/runs/${id}`),
  listRuns: (workspaceId: string, take = 8) => request<ScanRun[]>(`/workspaces/${workspaceId}/runs?take=${take}`),
  listListings: (workspaceId: string, filters: ListingFilters, skip = 0) =>
    request<ListingPage>(`/workspaces/${workspaceId}/listings?${listingQuery(filters, skip)}`),
  getListing: (id: string) => request<ListingDetail>(`/listings/${id}`),
  updateListing: (id: string, payload: { status?: string; starred?: boolean; notes?: string }) =>
    request<ListingDetail>(`/listings/${id}`, { method: 'PATCH', body: JSON.stringify(payload) }),
  checkListingLiveness: (id: string) =>
    request<ListingDetail>(`/listings/${id}/liveness`, { method: 'POST' }),
  evaluateListingAi: (id: string) =>
    request<{ listing: ListingDetail; message: string }>(`/listings/${id}/ai-evaluate`, { method: 'POST' }),
  resolveListingApplyUrl: (id: string) =>
    request<{ url: string; employer: boolean }>(`/listings/${id}/apply-url`, { method: 'POST' }),
  exportUrl: (workspaceId: string, format: 'csv' | 'json' = 'csv') =>
    `${API_BASE}/api/workspaces/${workspaceId}/export?format=${format}`,

  findContacts: (listingId: string) =>
    request<FindContactsResponse>(`/listings/${listingId}/contacts/find`, { method: 'POST' }),
  listContacts: (params?: { listingId?: string; workspaceId?: string }) => {
    const query = new URLSearchParams();
    if (params?.listingId) query.set('listingId', params.listingId);
    if (params?.workspaceId) query.set('workspaceId', params.workspaceId);
    const suffix = query.toString();
    return request<Contact[]>(`/contacts${suffix ? `?${suffix}` : ''}`);
  },
  updateContact: (id: string, payload: { note?: string; status?: string }) =>
    request<Contact>(`/contacts/${id}`, { method: 'PATCH', body: JSON.stringify(payload) }),
  sendContact: (id: string) => request<Contact>(`/contacts/${id}/send`, { method: 'POST' }),

  getCandidate: () => request<CandidateProfile>('/candidate'),
  updateCandidate: (payload: CandidatePayload) =>
    request<CandidateProfile>('/candidate', { method: 'PUT', body: JSON.stringify(payload) }),

  assistantChat: (payload: { message: string; history?: AssistantMessage[]; workspaceId?: string; listingId?: string }) =>
    request<AssistantChatResponse>('/assistant/chat', { method: 'POST', body: JSON.stringify(payload) }),
  assistantTest: () => request<AssistantTestResult>('/assistant/test', { method: 'POST', body: JSON.stringify({}) }),

  getDiagnostics: () => request<Diagnostics>('/diagnostics'),

  getSettings: () => request<AppSettings>('/settings'),
  updateSettings: (payload: Partial<AppSettings>) =>
    request<AppSettings>('/settings', { method: 'PUT', body: JSON.stringify(payload) }),
  testTelegram: (payload?: { botToken?: string; chatId?: string }) =>
    request<TelegramTestResult>('/settings/telegram/test', { method: 'POST', body: JSON.stringify(payload ?? {}) }),
  backupUrl: () => `${API_BASE}/api/backup`,
  restoreBackup: (backup: unknown, mode: 'merge' | 'replace') =>
    request<RestoreResult>(`/backup/restore?mode=${mode}`, { method: 'POST', body: JSON.stringify(backup) }),
};
