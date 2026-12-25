import type { ListingSummary } from './types';

export const STATUS_LABELS: Record<string, string> = {
  new: 'New',
  shortlisted: 'Shortlisted',
  applied: 'Applied',
  interview: 'Interview',
  rejected: 'Rejected',
  dismissed: 'Dismissed',
};

export function statusLabel(status: string): string {
  return STATUS_LABELS[status] ?? status;
}

const SOURCE_LABELS: Record<string, string> = {
  linkedin: 'LinkedIn',
  indeed: 'Indeed',
  zip_recruiter: 'ZipRecruiter',
  glassdoor: 'Glassdoor',
  bayt: 'Bayt',
  naukri: 'Naukri',
  bdjobs: 'BDJobs',
  hellowork: 'HelloWork',
  seek: 'Seek',
  arbeitnow: 'Arbeitnow',
  remotive: 'Remotive',
  workable: 'Workable',
  himalayas: 'Himalayas',
  hnhiring: 'Hacker News',
  jobdanmark: 'Jobdanmark',
  jobnet: 'Jobnet',
  gupy: 'Gupy',
  stepstone: 'StepStone',
  xing: 'XING',
  greenhouse: 'Greenhouse',
  ashby: 'Ashby',
  lever: 'Lever',
  personio: 'Personio',
};

export function sourceLabel(source: string): string {
  return SOURCE_LABELS[source] ?? source;
}

const ATS_LABELS: Record<string, string> = {
  greenhouse: 'Greenhouse',
  ashby: 'Ashby',
  lever: 'Lever',
  workable: 'Workable',
  personio: 'Personio',
  smartrecruiters: 'SmartRecruiters',
  workday: 'Workday',
  bamboohr: 'BambooHR',
  teamtailor: 'Teamtailor',
  breezy: 'Breezy',
  recruitee: 'Recruitee',
  jobvite: 'Jobvite',
  icims: 'iCIMS',
  taleo: 'Taleo',
  successfactors: 'SAP SuccessFactors',
};

export function atsLabel(vendor: string): string {
  return ATS_LABELS[vendor] ?? vendor;
}

export const LIVENESS_LABELS: Record<string, string> = {
  active: 'Live',
  expired: 'Expired',
  uncertain: 'Unverified',
};

export function livenessLabel(status: string): string {
  return LIVENESS_LABELS[status] ?? 'Not checked';
}

export const APPLICATION_STATUS_LABELS: Record<string, string> = {
  queued: 'Queued',
  opening: 'Opening',
  needs_user: 'Needs you',
  needs_input: 'Needs answers',
  ready: 'Ready to submit',
  submit_requested: 'Submitting',
  submitting: 'Submitting',
  submitted: 'Submitted',
  failed: 'Failed',
  cancelled: 'Cancelled',
};

export function applicationStatusLabel(status: string): string {
  return APPLICATION_STATUS_LABELS[status] ?? status;
}

export const CONTACT_STATUS_LABELS: Record<string, string> = {
  found: 'Found',
  drafted: 'Drafted',
  approved: 'Approved',
  sent: 'Sent',
  skipped: 'Skipped',
  failed: 'Failed',
};

export function contactStatusLabel(status: string): string {
  return CONTACT_STATUS_LABELS[status] ?? status;
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

export function formatPosted(date: string | null | undefined): string {
  if (!date) return 'Date not stated';
  const parsed = new Date(date + 'T00:00:00');
  if (Number.isNaN(parsed.getTime())) return date;
  const today = new Date();
  const start = new Date(today.getFullYear(), today.getMonth(), today.getDate());
  const posted = new Date(parsed.getFullYear(), parsed.getMonth(), parsed.getDate());
  const days = Math.round((start.getTime() - posted.getTime()) / 86_400_000);
  if (days <= 0) return 'Posted today';
  if (days === 1) return 'Posted yesterday';
  if (days < 30) return `Posted ${days} days ago`;
  return `Posted ${parsed.toLocaleDateString('en-US', { month: 'short', day: 'numeric' })}`;
}

export function formatDateTime(value: string | null | undefined): string {
  if (!value) return 'Not yet';
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return value;
  return date.toLocaleString('en-US', {
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  });
}

export function formatSalary(listing: Pick<ListingSummary, 'salaryMin' | 'salaryMax' | 'salaryCurrency' | 'salaryInterval'>): string | null {
  const { salaryMin, salaryMax, salaryCurrency, salaryInterval } = listing;
  if ((salaryMin == null || salaryMin <= 0) && (salaryMax == null || salaryMax <= 0)) return null;
  const fmt = (value: number) => value >= 1000 ? `${Math.round(value / 1000)}k` : `${Math.round(value)}`;
  const currency = salaryCurrency ? ` ${salaryCurrency}` : '';
  const range = salaryMin && salaryMax
    ? `${fmt(salaryMin)}–${fmt(salaryMax)}`
    : fmt((salaryMax ?? salaryMin)!);
  const interval = salaryInterval ? ` / ${salaryInterval.replace(/^yearly$/i, 'year').replace(/^monthly$/i, 'month')}` : '';
  return `${range}${currency}${interval}`;
}

export type ScoreTier = 'excluded' | 'strong' | 'fair' | 'low';

export function scoreTier(score: number, excluded: boolean, minScore: number): ScoreTier {
  if (excluded) return 'excluded';
  if (score >= minScore) return 'strong';
  if (score >= 50) return 'fair';
  return 'low';
}

export function errorMessage(error: unknown): string {
  if (error instanceof Error) return error.message;
  return 'Something went wrong.';
}

export function plural(count: number, one: string, many = `${one}s`): string {
  return `${count} ${count === 1 ? one : many}`;
}
