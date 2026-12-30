import type { WorkspacePayload } from './types';

export const CSHARP_GERMANY_PRESET: WorkspacePayload = {
  title: 'C# / .NET — Germany',
  goal: 'Find C# and .NET roles across Germany posted in the last month.',
  profile: {
    roles: ['C# Developer', '.NET Developer'],
    skills: ['C#', '.NET', 'ASP.NET Core', 'SQL', 'Azure'],
    locations: ['Germany'],
    country: 'DE',
    workModes: ['remote', 'hybrid', 'onsite'],
    seniority: '',
    minSalary: null,
    currency: 'EUR',
    excludeKeywords: [],
    excludeDescription: '',
    hardRules: 'Reject if not stated: The role is in Germany or fully remote [germany, deutschland, berlin, remote]',
    notes: '',
    coverLetterLanguage: '',
    coverLetterTone: '',
    coverLetterNotes: '',
    minScore: 70,
    saveMinScore: null,
  },
  sourceOptions: {
    // Indeed and LinkedIn: LinkedIn guest search answers HTTP 429 quickly, Indeed keeps handing
    // out postings. Other boards can be ticked in workspace settings.
    boards: ['linkedin', 'indeed'],
    // Core keywords only: the planner expands them into combined, German-title and CV-skill
    // searches, and the AI assistant adds wording variants when it is enabled.
    terms: ['C#', '.NET', 'AI engineering'],
    description: '',
    location: 'Germany',
    resultsPerTerm: 1000,
    hoursOld: 720,
    remoteOnly: false,
    easyApplyOnly: false,
    jobType: '',
    indeedCountry: 'germany',
    maxDetailsPerRun: 100,
  },
  resumeText: '',
  intervalMinutes: 720,
  scheduleEnabled: false,
};

// Only boards the in-app scrapers search.
export const BOARDS: { id: string; label: string }[] = [
  { id: 'linkedin', label: 'LinkedIn' },
  { id: 'indeed', label: 'Indeed' },
  { id: 'xing', label: 'XING' },
];

export const EXTRA_BOARDS: { id: string; label: string }[] = [
  { id: 'bayt', label: 'Bayt' },
  { id: 'naukri', label: 'Naukri' },
  { id: 'bdjobs', label: 'BDJobs' },
  { id: 'hellowork', label: 'HelloWork' },
  { id: 'seek', label: 'Seek' },
];

export const HOURS_OPTIONS: { value: string; label: string }[] = [
  { value: '24', label: 'Last 24 hours' },
  { value: '168', label: 'Last 7 days' },
  { value: '720', label: 'Last 30 days' },
  { value: '2160', label: 'Last 90 days' },
  { value: '', label: 'Any time' },
];

export const RESULTS_OPTIONS: string[] = ['25', '50', '100', '200', '400', '600', '1000'];
export const CURRENCIES: string[] = [
  'EUR', 'USD', 'GBP', 'CHF', 'CAD', 'AUD', 'NZD', 'SEK', 'NOK', 'DKK', 'PLN', 'CZK',
  'HUF', 'RON', 'BGN', 'TRY', 'INR', 'AED', 'SAR', 'SGD', 'JPY', 'CNY', 'BRL', 'MXN', 'ZAR',
];

export interface CountryOption {
  code: string;
  name: string;
  /** Indeed country value for the crawler. */
  indeed: string;
  currency: string;
}

export const COUNTRIES: CountryOption[] = [
  { code: 'DE', name: 'Germany', indeed: 'germany', currency: 'EUR' },
  { code: 'AT', name: 'Austria', indeed: 'austria', currency: 'EUR' },
  { code: 'CH', name: 'Switzerland', indeed: 'switzerland', currency: 'CHF' },
  { code: 'GB', name: 'United Kingdom', indeed: 'united kingdom', currency: 'GBP' },
  { code: 'IE', name: 'Ireland', indeed: 'ireland', currency: 'EUR' },
  { code: 'FR', name: 'France', indeed: 'france', currency: 'EUR' },
  { code: 'NL', name: 'Netherlands', indeed: 'netherlands', currency: 'EUR' },
  { code: 'BE', name: 'Belgium', indeed: 'belgium', currency: 'EUR' },
  { code: 'LU', name: 'Luxembourg', indeed: 'luxembourg', currency: 'EUR' },
  { code: 'ES', name: 'Spain', indeed: 'spain', currency: 'EUR' },
  { code: 'PT', name: 'Portugal', indeed: 'portugal', currency: 'EUR' },
  { code: 'IT', name: 'Italy', indeed: 'italy', currency: 'EUR' },
  { code: 'PL', name: 'Poland', indeed: 'poland', currency: 'PLN' },
  { code: 'CZ', name: 'Czechia', indeed: 'czech republic', currency: 'CZK' },
  { code: 'SK', name: 'Slovakia', indeed: 'slovakia', currency: 'EUR' },
  { code: 'HU', name: 'Hungary', indeed: 'hungary', currency: 'HUF' },
  { code: 'RO', name: 'Romania', indeed: 'romania', currency: 'RON' },
  { code: 'BG', name: 'Bulgaria', indeed: 'bulgaria', currency: 'BGN' },
  { code: 'SE', name: 'Sweden', indeed: 'sweden', currency: 'SEK' },
  { code: 'NO', name: 'Norway', indeed: 'norway', currency: 'NOK' },
  { code: 'DK', name: 'Denmark', indeed: 'denmark', currency: 'DKK' },
  { code: 'FI', name: 'Finland', indeed: 'finland', currency: 'EUR' },
  { code: 'EE', name: 'Estonia', indeed: 'estonia', currency: 'EUR' },
  { code: 'LV', name: 'Latvia', indeed: 'latvia', currency: 'EUR' },
  { code: 'LT', name: 'Lithuania', indeed: 'lithuania', currency: 'EUR' },
  { code: 'GR', name: 'Greece', indeed: 'greece', currency: 'EUR' },
  { code: 'TR', name: 'Türkiye', indeed: 'turkey', currency: 'TRY' },
  { code: 'US', name: 'United States', indeed: 'usa', currency: 'USD' },
  { code: 'CA', name: 'Canada', indeed: 'canada', currency: 'CAD' },
  { code: 'MX', name: 'Mexico', indeed: 'mexico', currency: 'MXN' },
  { code: 'BR', name: 'Brazil', indeed: 'brazil', currency: 'BRL' },
  { code: 'AR', name: 'Argentina', indeed: 'argentina', currency: 'USD' },
  { code: 'AU', name: 'Australia', indeed: 'australia', currency: 'AUD' },
  { code: 'NZ', name: 'New Zealand', indeed: 'new zealand', currency: 'NZD' },
  { code: 'IN', name: 'India', indeed: 'india', currency: 'INR' },
  { code: 'SG', name: 'Singapore', indeed: 'singapore', currency: 'SGD' },
  { code: 'JP', name: 'Japan', indeed: 'japan', currency: 'JPY' },
  { code: 'KR', name: 'South Korea', indeed: 'south korea', currency: 'USD' },
  { code: 'CN', name: 'China', indeed: 'china', currency: 'CNY' },
  { code: 'IL', name: 'Israel', indeed: 'israel', currency: 'USD' },
  { code: 'AE', name: 'United Arab Emirates', indeed: 'united arab emirates', currency: 'AED' },
  { code: 'SA', name: 'Saudi Arabia', indeed: 'saudi arabia', currency: 'SAR' },
  { code: 'ZA', name: 'South Africa', indeed: 'south africa', currency: 'ZAR' },
  { code: 'EG', name: 'Egypt', indeed: 'egypt', currency: 'USD' },
  { code: 'NG', name: 'Nigeria', indeed: 'nigeria', currency: 'USD' },
  { code: 'KE', name: 'Kenya', indeed: 'kenya', currency: 'USD' },
  { code: 'ID', name: 'Indonesia', indeed: 'indonesia', currency: 'USD' },
  { code: 'MY', name: 'Malaysia', indeed: 'malaysia', currency: 'USD' },
  { code: 'PH', name: 'Philippines', indeed: 'philippines', currency: 'USD' },
  { code: 'TH', name: 'Thailand', indeed: 'thailand', currency: 'USD' },
  { code: 'VN', name: 'Vietnam', indeed: 'vietnam', currency: 'USD' },
  { code: 'BD', name: 'Bangladesh', indeed: 'bangladesh', currency: 'USD' },
  { code: 'PK', name: 'Pakistan', indeed: 'pakistan', currency: 'USD' },
  { code: 'UA', name: 'Ukraine', indeed: 'ukraine', currency: 'USD' },
  { code: 'RS', name: 'Serbia', indeed: 'serbia', currency: 'EUR' },
  { code: 'HR', name: 'Croatia', indeed: 'croatia', currency: 'EUR' },
  { code: 'SI', name: 'Slovenia', indeed: 'slovenia', currency: 'EUR' },
];

export const JOB_TYPES: { value: string; label: string }[] = [
  { value: '', label: 'Any type' },
  { value: 'fulltime', label: 'Full-time' },
  { value: 'parttime', label: 'Part-time' },
  { value: 'contract', label: 'Contract' },
  { value: 'temporary', label: 'Temporary' },
  { value: 'internship', label: 'Internship' },
  { value: 'perdiem', label: 'Per diem' },
  { value: 'other', label: 'Other' },
  { value: 'volunteer', label: 'Volunteer' },
];

export const INDEED_COUNTRIES: { value: string; label: string }[] = [
  { value: 'usa', label: 'United States' },
  { value: 'germany', label: 'Germany' },
  { value: 'austria', label: 'Austria' },
  { value: 'switzerland', label: 'Switzerland' },
  { value: 'united kingdom', label: 'United Kingdom' },
  { value: 'netherlands', label: 'Netherlands' },
  { value: 'france', label: 'France' },
  { value: 'canada', label: 'Canada' },
  { value: 'australia', label: 'Australia' },
  { value: 'india', label: 'India' },
];
