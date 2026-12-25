import { useEffect, useState, type FormEvent } from 'react';
import { api } from '../api';
import { errorMessage } from '../format';
import {
  BOARDS,
  COUNTRIES,
  EXTRA_BOARDS,
  HOURS_OPTIONS,
  JOB_TYPES,
  RESULTS_OPTIONS,
} from '../presets';
import { CloseIcon, TrashIcon } from '../icons';
import type { CvUploadResult, WorkspaceDetail, WorkspacePayload } from '../types';

interface FormState {
  title: string;
  goal: string;
  /** Kept from the saved workspace for title scoring; not edited here. */
  roles: string;
  skills: string;
  countryCode: string;
  city: string;
  workModes: string[];
  seniority: string;
  minSalary: string;
  currency: string;
  excludeKeywords: string;
  hardRules: string;
  notes: string;
  coverLetterLanguage: string;
  coverLetterTone: string;
  coverLetterNotes: string;
  minScore: string;
  saveMinScore: string;
  boards: string[];
  terms: string;
  resultsPerTerm: string;
  hoursOld: string;
  remoteOnly: boolean;
  easyApplyOnly: boolean;
  jobType: string;
  fetchDescriptions: boolean;
  maxDetailsPerRun: string;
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
  hardRules: '',
  notes: '',
  coverLetterLanguage: '',
  coverLetterTone: '',
  coverLetterNotes: '',
  minScore: '70',
  saveMinScore: '',
  boards: ['linkedin'],
  terms: '',
  resultsPerTerm: '50',
  hoursOld: '720',
  remoteOnly: false,
  easyApplyOnly: false,
  jobType: '',
  fetchDescriptions: true,
  maxDetailsPerRun: '40',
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
    hardRules: profile.hardRules ?? '',
    notes: profile.notes,
    coverLetterLanguage: profile.coverLetterLanguage ?? '',
    coverLetterTone: profile.coverLetterTone ?? '',
    coverLetterNotes: profile.coverLetterNotes ?? '',
    minScore: String(profile.minScore),
    saveMinScore: profile.saveMinScore == null ? '' : String(profile.saveMinScore),
    boards: sourceOptions.boards,
    terms: sourceOptions.terms.join(', '),
    resultsPerTerm: String(sourceOptions.resultsPerTerm),
    hoursOld: sourceOptions.hoursOld == null ? '' : String(sourceOptions.hoursOld),
    remoteOnly: sourceOptions.remoteOnly,
    easyApplyOnly: sourceOptions.easyApplyOnly,
    jobType: sourceOptions.jobType,
    fetchDescriptions: sourceOptions.fetchDescriptions,
    maxDetailsPerRun: String(sourceOptions.maxDetailsPerRun),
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

function toPayload(form: FormState): WorkspacePayload {
  const minSalary = form.minSalary.trim() === '' ? null : toNumber(form.minSalary, 0);
  const rawSaveScore = form.saveMinScore.trim();
  const country = COUNTRIES.find((item) => item.code === form.countryCode);
  const countryName = country?.name ?? '';
  const city = form.city.trim();
  // One location control feeds JobSpy, scoring and the form-fill country at once.
  const searchLocation = countryName ? (city ? `${city}, ${countryName}` : countryName) : city;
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
      hardRules: form.hardRules.trim(),
      notes: form.notes.trim(),
      coverLetterLanguage: form.coverLetterLanguage,
      coverLetterTone: form.coverLetterTone,
      coverLetterNotes: form.coverLetterNotes.trim(),
      minScore: Math.max(0, Math.min(100, toNumber(form.minScore, 70))),
      saveMinScore: rawSaveScore === '' ? null : Math.max(0, Math.min(100, toNumber(rawSaveScore, 0))),
    },
    sourceOptions: {
      boards: form.boards.length > 0 ? form.boards : ['linkedin'],
      terms: splitList(form.terms),
      location: searchLocation,
      resultsPerTerm: Math.max(1, Math.min(1000, toNumber(form.resultsPerTerm, 50))),
      hoursOld: form.hoursOld === '' ? null : Math.max(1, toNumber(form.hoursOld, 720)),

      remoteOnly: form.remoteOnly,
      easyApplyOnly: form.easyApplyOnly,
      jobType: form.jobType,
      indeedCountry: country?.indeed ?? 'usa',
      fetchDescriptions: form.fetchDescriptions,
      maxDetailsPerRun: Math.max(0, Math.min(100, toNumber(form.maxDetailsPerRun, 40))),
    },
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
            <p>{mode === 'create' ? 'Describe the roles you want and where to look.' : 'Search, matching and CV for this workspace.'}</p>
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
              </div>
              <div className="field">
                <label htmlFor="ws-city">City</label>
                <input
                  id="ws-city"
                  value={form.city}
                  onChange={(event) => update('city', event.target.value)}
                  placeholder="Optional, e.g. Berlin"
                />
              </div>
            </div>
            <div className="field">
              <label htmlFor="ws-terms">Search keywords</label>
              <input
                id="ws-terms"
                value={form.terms}
                onChange={(event) => update('terms', event.target.value)}
                placeholder="C#, .NET, AI engineering"
              />
              <span className="hint">
                Comma separated, up to ten. The planner and the AI assistant add local-language and CV-skill variants.
              </span>
            </div>
            <details className="more-boards">
              <summary>Advanced search brief</summary>
              <div className="field">
                <label htmlFor="ws-goal">Goal</label>
                <textarea
                  id="ws-goal"
                  value={form.goal}
                  onChange={(event) => update('goal', event.target.value)}
                  placeholder="Find backend roles across Germany posted in the last month."
                  rows={2}
                  maxLength={2000}
                />
                <span className="hint">Used when no search keywords are set.</span>
              </div>
            </details>
          </section>

          <section className="form-section">
            <h3>What fits</h3>
            <div className="field">
              <label htmlFor="ws-skills">Skills</label>
              <input
                id="ws-skills"
                value={form.skills}
                onChange={(event) => update('skills', event.target.value)}
                placeholder="C#, .NET, ASP.NET Core, SQL"
              />
              <span className="hint">Found in the listing title and description; CV skills count too.</span>
            </div>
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
            </div>
            <div className="field-grid">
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
            </div>
            <details className="more-boards">
              <summary>Advanced matching</summary>
              <div className="field compact">
                <label htmlFor="ws-seniority">Seniority</label>
                <select id="ws-seniority" value={form.seniority} onChange={(event) => update('seniority', event.target.value)}>
                  <option value="">Any</option>
                  <option value="intern">Intern</option>
                  <option value="junior">Junior</option>
                  <option value="mid">Mid-level</option>
                  <option value="senior">Senior</option>
                  <option value="lead">Lead</option>
                </select>
              </div>
              <div className="field">
                <label htmlFor="ws-exclude">Exclude keywords</label>
                <input
                  id="ws-exclude"
                  value={form.excludeKeywords}
                  onChange={(event) => update('excludeKeywords', event.target.value)}
                  placeholder="PHP, Salesforce"
                />
                <span className="hint">Listings containing any of these are dropped.</span>
              </div>
              <div className="field">
                <label htmlFor="ws-hardrules">Elimination rules</label>
                <textarea
                  id="ws-hardrules"
                  value={form.hardRules}
                  onChange={(event) => update('hardRules', event.target.value)}
                  placeholder={'Hold if not stated: The role is in Germany or remote [germany, deutschland, remote]\nReject if not stated: Salary is at least 70000 EUR [70000, 70k]'}
                  rows={4}
                  className="rules-input"
                />
                <span className="hint">
                  One rule per line, up to 12. Start with “Accept if not stated”, “Reject if not stated” or
                  “Hold if not stated”. Add checkable keywords in [brackets] or “quotes”; otherwise numbers,
                  capitalized words and common requirement words are used.
                </span>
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
              <details className="more-boards">
                <summary>More boards</summary>
                <div className="chip-row">
                  {EXTRA_BOARDS.map((board) => (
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
              </details>
            </div>
            <div className="field-grid">
              <div className="field">
                <label htmlFor="ws-hours">Posted within</label>
                <select id="ws-hours" value={form.hoursOld} onChange={(event) => update('hoursOld', event.target.value)}>
                  {HOURS_OPTIONS.map((option) => (
                    <option key={option.value} value={option.value}>{option.label}</option>
                  ))}
                </select>
              </div>
            </div>
            <details className="more-boards">
              <summary>Advanced search options</summary>
              <div className="field-grid three">
                <div className="field">
                  <label htmlFor="ws-results">Results per term</label>
                  <select id="ws-results" value={form.resultsPerTerm} onChange={(event) => update('resultsPerTerm', event.target.value)}>
                    {[...new Set([...RESULTS_OPTIONS, form.resultsPerTerm])]
                      .sort((a, b) => Number(a) - Number(b))
                      .map((value) => (
                        <option key={value} value={value}>{value}</option>
                      ))}
                  </select>
                </div>
                <div className="field">
                  <label htmlFor="ws-jobtype">Job type</label>
                  <select id="ws-jobtype" value={form.jobType} onChange={(event) => update('jobType', event.target.value)}>
                    {JOB_TYPES.map((option) => (
                      <option key={option.value} value={option.value}>{option.label}</option>
                    ))}
                  </select>
                </div>
              </div>
              <div className="chip-row">
                <label className={`check-chip ${form.remoteOnly ? 'is-on' : ''}`}>
                  <input type="checkbox" checked={form.remoteOnly} onChange={(event) => update('remoteOnly', event.target.checked)} />
                  Remote only
                </label>
                <label className={`check-chip ${form.easyApplyOnly ? 'is-on' : ''}`}>
                  <input type="checkbox" checked={form.easyApplyOnly} onChange={(event) => update('easyApplyOnly', event.target.checked)} />
                  Easy apply only
                </label>
                <label className={`check-chip ${form.fetchDescriptions ? 'is-on' : ''}`}>
                  <input
                    type="checkbox"
                    checked={form.fetchDescriptions}
                    onChange={(event) => update('fetchDescriptions', event.target.checked)}
                  />
                  Read full descriptions
                </label>
              </div>
              <div className="field compact">
                <label htmlFor="ws-maxdetails">Full details per scan</label>
                <input
                  id="ws-maxdetails"
                  type="number"
                  min={0}
                  max={100}
                  value={form.maxDetailsPerRun}
                  onChange={(event) => update('maxDetailsPerRun', event.target.value)}
                />
              </div>
            </details>
          </section>

          {mode === 'edit' && workspace && (
            <>
              <section className="form-section">
                <h3>CV & resume</h3>
                <p className="section-note">
                  {cvName
                    ? `${cvName} is on file (${workspace.cvTextLength.toLocaleString()} characters extracted).`
                    : 'No CV uploaded yet. PDF, DOCX, TXT, and Markdown are supported.'}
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
