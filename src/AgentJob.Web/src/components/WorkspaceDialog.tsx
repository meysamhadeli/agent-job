import { useEffect, useState, type FormEvent } from 'react';
import { api } from '../api';
import { errorMessage } from '../format';
import {
  BOARDS,
  COUNTRIES,
  HOURS_OPTIONS,
} from '../presets';
import { CloseIcon, TrashIcon } from '../icons';
import type { CvUploadResult, WorkspaceDetail, WorkspacePayload } from '../types';

interface FormState {
  title: string;
  /** Kept from the saved workspace for planning; not edited here. */
  goal: string;
  /** Kept from the saved workspace for title scoring; not edited here. */
  roles: string;
  /** Kept from the saved workspace; resume-text skills are used when empty. */
  skills: string;
  countryCode: string;
  city: string;
  workModes: string[];
  seniority: string;
  minSalary: string;
  currency: string;
  excludeKeywords: string;
  excludeDescription: string;
  /** Kept from the saved workspace for scoring; not edited here. */
  hardRules: string;
  notes: string;
  coverLetterLanguage: string;
  coverLetterTone: string;
  coverLetterNotes: string;
  minScore: string;
  saveMinScore: string;
  boards: string[];
  terms: string;
  description: string;
  /** Pasted resume text: the only resume text AI drafts and scoring read. */
  resumeText: string;
  resultsPerTerm: string;
  jobsPerBatch: string;
  hoursOld: string;
  remoteOnly: boolean;
  easyApplyOnly: boolean;
  jobType: string;
}

const DEFAULT_FORM: FormState = {
  title: '',
  goal: '',
  roles: '',
  skills: '',
  countryCode: '',
  city: '',
  workModes: ['remote', 'hybrid', 'onsite'],
  seniority: '',
  minSalary: '',
  currency: 'EUR',
  excludeKeywords: '',
  excludeDescription: '',
  hardRules: '',
  notes: '',
  coverLetterLanguage: '',
  coverLetterTone: '',
  coverLetterNotes: '',
  minScore: '70',
  saveMinScore: '',
  boards: ['linkedin', 'indeed'],
  terms: '',
  description: '',
  resumeText: '',
  resultsPerTerm: '1000',
  jobsPerBatch: '10',
  hoursOld: '720',
  remoteOnly: false,
  easyApplyOnly: false,
  jobType: '',
};

function toForm(workspace: WorkspaceDetail | null): FormState {
  if (!workspace) return { ...DEFAULT_FORM };
  const { profile, sourceOptions } = workspace;
  const savedLocation = (sourceOptions.location || '').trim();
  let country = COUNTRIES.find((item) => item.code === (profile.country || '').trim().toUpperCase());
  if (!country && savedLocation) {
    country = COUNTRIES.find((item) => item.name.toLowerCase() === savedLocation.toLowerCase());
  }
  const countryName = country?.name ?? '';
  const city = savedLocation && countryName && savedLocation.toLowerCase() !== countryName.toLowerCase()
    ? savedLocation.replace(new RegExp(`(^|,\\s*)${countryName}\\s*$`, 'i'), '').replace(/,\s*$/, '').trim()
    : savedLocation && !countryName
      ? savedLocation
      : '';
  return {
    title: workspace.title,
    goal: workspace.goal,
    roles: profile.roles.join(', '),
    skills: profile.skills.join(', '),
    countryCode: country?.code ?? '',
    city,
    workModes: profile.workModes.length > 0 ? profile.workModes : DEFAULT_FORM.workModes,
    seniority: profile.seniority,
    minSalary: profile.minSalary == null ? '' : String(profile.minSalary),
    currency: profile.currency || country?.currency || 'EUR',
    excludeKeywords: profile.excludeKeywords.join(', '),
    excludeDescription: profile.excludeDescription ?? '',
    hardRules: profile.hardRules ?? '',
    notes: profile.notes,
    coverLetterLanguage: profile.coverLetterLanguage ?? '',
    coverLetterTone: profile.coverLetterTone ?? '',
    coverLetterNotes: profile.coverLetterNotes ?? '',
    minScore: String(profile.minScore),
    saveMinScore: profile.saveMinScore == null ? '' : String(profile.saveMinScore),
    boards: sourceOptions.boards,
    terms: sourceOptions.terms.join(', '),
    description: sourceOptions.description ?? '',
    resumeText: workspace.resumeText ?? '',
    resultsPerTerm: String(sourceOptions.resultsPerTerm),
    jobsPerBatch: String(sourceOptions.jobsPerBatch ?? 10),
    hoursOld: sourceOptions.hoursOld == null ? '' : String(sourceOptions.hoursOld),
    remoteOnly: sourceOptions.remoteOnly,
    easyApplyOnly: sourceOptions.easyApplyOnly,
    jobType: sourceOptions.jobType,
  };
}

function splitList(value: string): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const part of value.split(/[,\n]/)) {
    const item = part.trim();
    if (!item) continue;
    const key = item.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    result.push(item);
  }
  return result;
}

function toNumber(value: string, fallback: number): number {
  const parsed = Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
}

const MAX_RESULTS_PER_SCAN = 2000;
const MIN_JOBS_PER_BATCH = 10;
const MAX_JOBS_PER_BATCH = 100;

/**
 * Jobs-per-batch range for the current "Results per scan": a batch larger than the scan target
 * can never be used, so the upper bound follows it (10 = one search-page read, 100 = the
 * crawler's per-workspace batch cap).
 */
function batchBounds(resultsPerTerm: string): { min: number; max: number } {
  const results = Math.max(1, Math.min(MAX_RESULTS_PER_SCAN, toNumber(resultsPerTerm, 1000)));
  return { min: MIN_JOBS_PER_BATCH, max: Math.max(MIN_JOBS_PER_BATCH, Math.min(MAX_JOBS_PER_BATCH, results)) };
}

function clampBatch(value: string, resultsPerTerm: string): number {
  const bounds = batchBounds(resultsPerTerm);
  return Math.max(bounds.min, Math.min(bounds.max, toNumber(value, MIN_JOBS_PER_BATCH)));
}

/** Location string built from the unsaved country/city controls, for the preview calls. */
function draftLocation(form: FormState): string {
  const countryName = COUNTRIES.find((item) => item.code === form.countryCode)?.name ?? '';
  const city = form.city.trim();
  return countryName ? (city ? `${city}, ${countryName}` : countryName) : city;
}

function toPayload(form: FormState): WorkspacePayload {
  const minSalary = form.minSalary.trim() === '' ? null : toNumber(form.minSalary, 0);
  const rawSaveScore = form.saveMinScore.trim();
  const country = COUNTRIES.find((item) => item.code === form.countryCode);
  const countryName = country?.name ?? '';
  const city = form.city.trim();
  // One location control feeds the crawler, scoring and the form-fill country at once.
  const searchLocation = draftLocation(form);
  const locations = countryName
    ? (city ? [countryName, city] : [countryName])
    : (city ? [city] : []);
  return {
    title: form.title.trim(),
    goal: form.goal.trim(),
    profile: {
      roles: splitList(form.roles),
      skills: splitList(form.skills),
      locations,
      country: country?.code ?? '',
      workModes: form.workModes,
      seniority: form.seniority,
      minSalary: minSalary && minSalary > 0 ? minSalary : null,
      currency: form.currency.trim().toUpperCase() || country?.currency || 'EUR',
      excludeKeywords: splitList(form.excludeKeywords),
      excludeDescription: form.excludeDescription.trim(),
      hardRules: form.hardRules.trim(),
      notes: form.notes.trim(),
      coverLetterLanguage: form.coverLetterLanguage,
      coverLetterTone: form.coverLetterTone,
      coverLetterNotes: form.coverLetterNotes.trim(),
      minScore: Math.max(0, Math.min(100, toNumber(form.minScore, 70))),
      saveMinScore: rawSaveScore === '' ? null : Math.max(0, Math.min(100, toNumber(rawSaveScore, 0))),
    },
    sourceOptions: {
      boards: form.boards.length > 0 ? form.boards : ['linkedin', 'indeed'],
      terms: splitList(form.terms),
      description: form.description.trim(),
      location: searchLocation,
      resultsPerTerm: Math.max(1, Math.min(MAX_RESULTS_PER_SCAN, toNumber(form.resultsPerTerm, 1000))),
      jobsPerBatch: clampBatch(form.jobsPerBatch, form.resultsPerTerm),
      hoursOld: form.hoursOld === '' ? null : Math.max(1, toNumber(form.hoursOld, 720)),

      remoteOnly: form.remoteOnly,
      easyApplyOnly: form.easyApplyOnly,
      jobType: form.jobType,
      indeedCountry: country?.indeed ?? 'usa',
    },
    resumeText: form.resumeText.trim(),
    intervalMinutes: 720,
    scheduleEnabled: false,
  };
}

interface Props {
  mode: 'create' | 'edit';
  workspace: WorkspaceDetail | null;
  onClose: () => void;
  onSaved: (workspace: WorkspaceDetail) => void;
  onDeleted?: (id: string) => void;
}

export default function WorkspaceDialog({ mode, workspace, onClose, onSaved, onDeleted }: Props) {
  const [form, setForm] = useState<FormState>(() => toForm(workspace));
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [uploading, setUploading] = useState(false);
  const [cvName, setCvName] = useState(workspace?.cvFileName ?? null);
  const [cvResult, setCvResult] = useState<CvUploadResult | null>(null);
  const [drafting, setDrafting] = useState<'' | 'want' | 'exclude'>('');
  const [draftError, setDraftError] = useState<{ target: 'want' | 'exclude'; message: string } | null>(null);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose]);

  const update = <K extends keyof FormState>(key: K, value: FormState[K]) =>
    setForm((current) => ({ ...current, [key]: value }));

  const toggleListValue = (key: 'workModes' | 'boards', value: string) =>
    setForm((current) => {
      const has = current[key].includes(value);
      return { ...current, [key]: has ? current[key].filter((item) => item !== value) : [...current[key], value] };
    });

  /** Fills a description box with a brief the AI wrote from the resume text (the exclusion draft mirrors the wanted job). */
  async function handleDraftDescription(target: 'want' | 'exclude') {
    setDrafting(target);
    setDraftError(null);
    try {
      const result = await api.draftDescription(workspace?.id ?? null, {
        exclude: target === 'exclude',
        description: target === 'exclude' ? form.excludeDescription.trim() : form.description.trim(),
        wantDescription: form.description.trim(),
        location: draftLocation(form),
        country: form.countryCode,
        resumeText: form.resumeText.trim(),
        terms: splitList(form.terms),
        boards: form.boards,
        hoursOld: form.hoursOld === '' ? null : toNumber(form.hoursOld, 720),
        remoteOnly: form.remoteOnly,
        jobType: form.jobType,
        excludeKeywords: splitList(form.excludeKeywords),
        excludeDescription: form.excludeDescription.trim(),
        seniority: form.seniority,
        workModes: form.workModes,
      });
      if (result.description) {
        if (target === 'exclude') update('excludeDescription', result.description);
        else update('description', result.description);
      }
    } catch (caught) {
      setDraftError({ target, message: errorMessage(caught) });
    } finally {
      setDrafting('');
    }
  }

  async function handleSubmit(event: FormEvent) {
    event.preventDefault();
    if (!form.title.trim()) {
      setError('Give the workspace a title.');
      return;
    }
    setSaving(true);
    setError(null);
    try {
      const payload = toPayload(form);
      const saved = mode === 'create' || !workspace
        ? await api.createWorkspace(payload)
        : await api.updateWorkspace(workspace.id, payload);
      onSaved(saved);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setSaving(false);
    }
  }

  async function handleDelete() {
    if (!workspace || !onDeleted) return;
    setDeleting(true);
    setError(null);
    try {
      await api.deleteWorkspace(workspace.id);
      onDeleted(workspace.id);
    } catch (caught) {
      setError(errorMessage(caught));
      setDeleting(false);
    }
  }

  async function handleUpload(file: File) {
    if (!workspace) return;
    setUploading(true);
    setError(null);
    try {
      const result = await api.uploadCv(workspace.id, file);
      setCvName(result.fileName);
      setCvResult(result);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setUploading(false);
    }
  }

  function addSuggestedSkills() {
    if (!cvResult) return;
    const merged = splitList([form.skills, ...cvResult.suggestedSkills].join(', '));
    update('skills', merged.join(', '));
    setCvResult(null);
  }

  const selectCountry = (code: string) => {
    const country = COUNTRIES.find((item) => item.code === code);
    setForm((current) => ({
      ...current,
      countryCode: code,
      currency: country?.currency ?? current.currency,
    }));
  };

  const batch = batchBounds(form.resultsPerTerm);
  const batchValue = String(clampBatch(form.jobsPerBatch, form.resultsPerTerm));

  return (
    <div
      className="dialog-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <div className="dialog" role="dialog" aria-modal="true" aria-labelledby="workspace-dialog-title">
        <header className="dialog-head">
          <div>
            <h2 id="workspace-dialog-title">{mode === 'create' ? 'New workspace' : 'Workspace settings'}</h2>
            <p>{mode === 'create' ? 'Describe the roles you want and where to look.' : 'Search, matching and resume text for this workspace.'}</p>
          </div>
          <button type="button" className="icon-btn" onClick={onClose} aria-label="Close">
            <CloseIcon />
          </button>
        </header>

        <form className="dialog-body" onSubmit={handleSubmit}>
          <section className="form-section">
            <h3>Workspace</h3>
            <div className="field">
              <label htmlFor="ws-title">Workspace name</label>
              <input
                id="ws-title"
                value={form.title}
                onChange={(event) => update('title', event.target.value)}
                placeholder="e.g. C# / .NET jobs — Germany"
                maxLength={200}
                required
              />
              <span className="hint">
                A label for this workspace only. It is not used in job board searches — those use the search keywords below.
              </span>
            </div>
          </section>

          <section className="form-section">
            <h3>Search</h3>
            <div className="field-grid">
              <div className="field">
                <label htmlFor="ws-country">Country</label>
                <select id="ws-country" value={form.countryCode} onChange={(event) => selectCountry(event.target.value)}>
                  <option value="">Select a country</option>
                  {COUNTRIES.map((country) => (
                    <option key={country.code} value={country.code}>{country.name}</option>
                  ))}
                </select>
                <span className="hint">Where the search runs. Also sets the salary currency.</span>
              </div>
              <div className="field">
                <label htmlFor="ws-city">City</label>
                <input
                  id="ws-city"
                  value={form.city}
                  onChange={(event) => update('city', event.target.value)}
                  placeholder="Optional, e.g. Berlin"
                />
                <span className="hint">Optional. Leave empty to search the whole country.</span>
              </div>
            </div>
            <div className="field">
              <label htmlFor="ws-terms">Search keywords</label>
              <input
                id="ws-terms"
                value={form.terms}
                onChange={(event) => update('terms', event.target.value)}
                placeholder="C#, .NET"
              />
              <span className="hint">
                Separate alternatives with a comma or a dash — <code>C#, .NET</code> searches C# and .NET
                separately (OR) and keeps a posting when its title or text names one of them. Up to twenty.
              </span>
            </div>
            <div className="field">
              <label htmlFor="ws-description">Describe the job you want</label>
              <div className="description-box">
                <textarea
                  id="ws-description"
                  value={form.description}
                  onChange={(event) => update('description', event.target.value)}
                  placeholder="Senior .NET backend developer building AI features, hybrid or remote, posted this month"
                  rows={3}
                  maxLength={800}
                />
                <button
                  type="button"
                  className={`ai-inline-btn ${drafting === 'want' ? 'is-busy' : ''}`}
                  disabled={drafting !== ''}
                  title="Write this description from your resume text"
                  aria-label="Write this description from my resume text"
                  onClick={() => void handleDraftDescription('want')}
                >
                  {drafting === 'want' ? '…' : '✦'}
                </button>
              </div>
              <span className="hint">
                Optional. Click ✦ to draft it from your resume text, or type it yourself. A listing is kept when its title
                or posting text mentions one of the keywords above or a phrase from this text; it also steers the match
                score. When the keyword box is empty it becomes the search itself.
              </span>
              {draftError?.target === 'want' && <p className="field-error" role="alert">{draftError.message}</p>}
            </div>
          </section>

          <section className="form-section">
            <h3>What fits</h3>
            <div className="field-grid">
              <div className="field">
                <span className="label-text">Work modes</span>
                <div className="chip-row">
                  {[
                    { id: 'remote', label: 'Remote' },
                    { id: 'hybrid', label: 'Hybrid' },
                    { id: 'onsite', label: 'On-site' },
                  ].map((mode) => (
                    <label key={mode.id} className={`check-chip ${form.workModes.includes(mode.id) ? 'is-on' : ''}`}>
                      <input
                        type="checkbox"
                        checked={form.workModes.includes(mode.id)}
                        onChange={() => toggleListValue('workModes', mode.id)}
                      />
                      {mode.label}
                    </label>
                  ))}
                </div>
                <span className="hint">Where you are willing to work. Used for scoring.</span>
              </div>
              <div className="field">
                <span className="label-text">Easy apply</span>
                <div className="chip-row">
                  <label className={`check-chip ${form.easyApplyOnly ? 'is-on' : ''}`}>
                    <input
                      id="ws-easy-apply"
                      type="checkbox"
                      checked={form.easyApplyOnly}
                      onChange={(event) => update('easyApplyOnly', event.target.checked)}
                    />
                    Easy apply only
                  </label>
                </div>
                <span className="hint">Only jobs you can apply to on the board itself.</span>
              </div>
            </div>
            <div className="field-grid three">
              <div className="field">
                <label htmlFor="ws-minscore">Strong match from score</label>
                <input
                  id="ws-minscore"
                  type="number"
                  min={0}
                  max={100}
                  value={form.minScore}
                  onChange={(event) => update('minScore', event.target.value)}
                />
                <span className="hint">0 to 100. Listings at or above this score count as strong matches.</span>
              </div>
              <div className="field">
                <label htmlFor="ws-minsalary">Minimum salary</label>
                <input
                  id="ws-minsalary"
                  type="number"
                  min={0}
                  step={1000}
                  value={form.minSalary}
                  onChange={(event) => update('minSalary', event.target.value)}
                  placeholder="Optional"
                />
                <span className="hint">Optional. In the currency of the selected country.</span>
              </div>
              <div className="field">
                <label htmlFor="ws-seniority">Seniority</label>
                <select id="ws-seniority" value={form.seniority} onChange={(event) => update('seniority', event.target.value)}>
                  <option value="">Any</option>
                  <option value="intern">Intern</option>
                  <option value="junior">Junior</option>
                  <option value="mid">Mid-level</option>
                  <option value="senior">Senior</option>
                  <option value="lead">Lead</option>
                </select>
                <span className="hint">Optional. Feeds the seniority match score.</span>
              </div>
            </div>
            <details className="more-boards">
              <summary>Advanced matching</summary>
              <div className="field">
                <label htmlFor="ws-exclude">Exclude keywords</label>
                <input
                  id="ws-exclude"
                  value={form.excludeKeywords}
                  onChange={(event) => update('excludeKeywords', event.target.value)}
                  placeholder="PHP, Salesforce"
                />
                <span className="hint">Comma separated (OR). Listings containing any of these are dropped.</span>
              </div>
              <div className="field">
                <label htmlFor="ws-exclude-description">Describe what you don't want</label>
                <div className="description-box">
                  <textarea
                    id="ws-exclude-description"
                    value={form.excludeDescription}
                    onChange={(event) => update('excludeDescription', event.target.value)}
                    placeholder="No PHP or Salesforce roles, no consulting agencies, no on-site only jobs"
                    rows={3}
                    maxLength={800}
                  />
                  <button
                    type="button"
                    className={`ai-inline-btn ${drafting === 'exclude' ? 'is-busy' : ''}`}
                    disabled={drafting !== ''}
                    title="Write this description from your resume text and the job you want"
                    aria-label="Write this description from my resume text"
                    onClick={() => void handleDraftDescription('exclude')}
                  >
                    {drafting === 'exclude' ? '…' : '✦'}
                  </button>
                </div>
                <span className="hint">
                  Optional. Click ✦ to draft it from your resume text, or type it yourself. agent-job pulls keywords out
                  of this text and the AI adds matching ones; they drop listings on their own and together with the
                  exclude keywords above.
                </span>
                {draftError?.target === 'exclude' && <p className="field-error" role="alert">{draftError.message}</p>}
              </div>
            </details>
          </section>

          <section className="form-section">
            <h3>Where to search</h3>
            <div className="field">
              <span className="label-text">Job boards</span>
              <div className="chip-row">
                {BOARDS.map((board) => (
                  <label key={board.id} className={`check-chip ${form.boards.includes(board.id) ? 'is-on' : ''}`}>
                    <input
                      type="checkbox"
                      checked={form.boards.includes(board.id)}
                      onChange={() => toggleListValue('boards', board.id)}
                    />
                    {board.label}
                  </label>
                ))}
              </div>
              <span className="hint">The boards a scan searches.</span>
            </div>
            <div className="field-grid three">
              <div className="field">
                <label htmlFor="ws-hours">Posted within</label>
                <select id="ws-hours" value={form.hoursOld} onChange={(event) => update('hoursOld', event.target.value)}>
                  {HOURS_OPTIONS.map((option) => (
                    <option key={option.value} value={option.value}>{option.label}</option>
                  ))}
                </select>
                <span className="hint">Only jobs posted in this window.</span>
              </div>
              <div className="field">
                <label htmlFor="ws-results-per-term">Results per scan</label>
                <input
                  id="ws-results-per-term"
                  type="number"
                  min={1}
                  max={MAX_RESULTS_PER_SCAN}
                  value={form.resultsPerTerm}
                  onChange={(event) => {
                    const value = event.target.value;
                    setForm((current) => ({
                      ...current,
                      resultsPerTerm: value,
                      jobsPerBatch: String(clampBatch(current.jobsPerBatch, value)),
                    }));
                  }}
                />
                <span className="hint">
                  How many jobs a scan saves for you (1–2000).
                </span>
              </div>
              <div className="field">
                <label htmlFor="ws-jobs-per-batch">Jobs per batch</label>
                <input
                  id="ws-jobs-per-batch"
                  type="number"
                  min={batch.min}
                  max={batch.max}
                  value={batchValue}
                  onChange={(event) => update('jobsPerBatch', event.target.value)}
                />
                <span className="hint">
                  Jobs one board call asks for (10–100, never more than Results per scan). Small batches fill the
                  desk sooner.
                </span>
              </div>
            </div>
          </section>

          <section className="form-section">
            <h3>Resume text</h3>
            <div className="field">
              <label htmlFor="ws-resume-text">Resume text for AI & scoring</label>
              <textarea
                id="ws-resume-text"
                value={form.resumeText}
                onChange={(event) => update('resumeText', event.target.value)}
                placeholder="Paste your resume text here (experience, skills, projects)"
                rows={8}
                maxLength={40000}
              />
              <span className="hint">
                Paste your resume as plain text. Only this text is read by the AI (search terms, descriptions, letters,
                answers) and by scoring. The uploaded CV file stays private and is only attached automatically to
                application forms — it is never sent to an AI.
              </span>
            </div>
          </section>

          {mode === 'edit' && workspace && (
            <>
              <section className="form-section">
                <h3>CV file</h3>
                <p className="section-note">
                  {cvName
                    ? `${cvName} is on file (${workspace.cvTextLength.toLocaleString()} characters extracted).`
                    : 'No CV file uploaded yet. PDF, DOCX, TXT, and Markdown are supported.'}
                </p>
                <p className="section-note">
                  The uploaded file is only attached to job application forms. Its text is never sent to an AI —
                  paste your resume text above for that.
                </p>
                <label className="file-picker">
                  <input
                    type="file"
                    accept=".pdf,.doc,.docx,.txt,.md,.markdown,.rtf,.odt"
                    disabled={uploading}
                    onChange={(event) => {
                      const file = event.target.files?.[0];
                      if (file) void handleUpload(file);
                      event.target.value = '';
                    }}
                  />
                  <span>{uploading ? 'Reading CV…' : cvResult || cvName ? 'Replace CV file' : 'Choose CV file'}</span>
                </label>
                {cvResult && (
                  <div className="cv-result">
                    <p>{cvResult.characters.toLocaleString()} characters read from {cvResult.fileName}.</p>
                    {cvResult.suggestedSkills.length > 0 && (
                      <>
                        <p className="cv-skills">Found skills: {cvResult.suggestedSkills.join(', ')}</p>
                        <button type="button" className="btn subtle small" onClick={addSuggestedSkills}>
                          Add these skills to the profile
                        </button>
                      </>
                    )}
                  </div>
                )}
              </section>
            </>
          )}

          {error && <p className="form-error" role="alert">{error}</p>}

          <footer className="dialog-foot">
            <div className="dialog-foot-left">
              {mode === 'edit' && workspace && onDeleted && !confirmDelete && (
                <button type="button" className="btn danger-ghost" onClick={() => setConfirmDelete(true)}>
                  <TrashIcon /> Delete workspace
                </button>
              )}
              {confirmDelete && (
                <div className="confirm-delete">
                  <span>Delete this workspace and its listings?</span>
                  <button type="button" className="btn danger small" disabled={deleting} onClick={() => void handleDelete()}>
                    {deleting ? 'Deleting…' : 'Delete'}
                  </button>
                  <button type="button" className="btn ghost small" onClick={() => setConfirmDelete(false)}>
                    Cancel
                  </button>
                </div>
              )}
            </div>
            <div className="dialog-foot-right">
              <button type="button" className="btn ghost" onClick={onClose}>Cancel</button>
              <button type="submit" className="btn primary" disabled={saving}>
                {saving ? 'Saving…' : mode === 'create' ? 'Create workspace' : 'Save changes'}
              </button>
            </div>
          </footer>
        </form>
      </div>
    </div>
  );
}
