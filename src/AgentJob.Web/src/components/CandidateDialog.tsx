import { useEffect, useState, type FormEvent } from 'react';
import { api } from '../api';
import { errorMessage } from '../format';
import { CloseIcon } from '../icons';
import { COUNTRIES } from '../presets';
import type { CandidatePayload, CandidateProfile } from '../types';

interface Props {
  onClose: () => void;
  workspaceId?: string | null;
}

const asDate = (value: string) => (/^\d{4}-\d{2}-\d{2}$/.test(value ?? '') ? value : '');

const EMPTY: CandidateProfile = {
  firstName: '',
  lastName: '',
  email: '',
  phone: '',
  address: '',
  city: '',
  postalCode: '',
  country: '',
  linkedInUrl: '',
  website: '',
  gitHubUrl: '',
  salaryExpectation: '',
  noticePeriod: '',
  workAuthorization: '',
  availability: '',
  languages: '',
};

export default function CandidateDialog({ onClose }: Props) {
  const [profile, setProfile] = useState<CandidateProfile>(EMPTY);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [status, setStatus] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose]);

  useEffect(() => {
    let cancelled = false;
    api
      .getCandidate()
      .then((result) => {
        if (!cancelled) setProfile({ ...EMPTY, ...result, availability: asDate(result.availability) });
      })
      .catch((caught) => {
        if (!cancelled) setError(errorMessage(caught));
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });
    return () => {
      cancelled = true;
    };
  }, []);

  const field = <K extends keyof CandidateProfile>(key: K, value: CandidateProfile[K]) =>
    setProfile((current) => ({ ...current, [key]: value }));

  async function save(event?: FormEvent) {
    event?.preventDefault();
    setSaving(true);
    setError(null);
    setStatus(null);
    try {
      const payload: CandidatePayload = { ...profile };
      const saved = await api.updateCandidate(payload);
      setProfile({ ...EMPTY, ...saved, availability: asDate(saved.availability) });
      setStatus('Candidate facts saved.');
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setSaving(false);
    }
  }

  const textFields: { key: keyof CandidateProfile; label: string; type?: string; placeholder?: string }[] = [
    { key: 'firstName', label: 'First name' },
    { key: 'lastName', label: 'Last name' },
    { key: 'email', label: 'Email', type: 'email' },
    { key: 'phone', label: 'Phone' },
    { key: 'address', label: 'Street address' },
    { key: 'city', label: 'City' },
    { key: 'postalCode', label: 'Postal code' },
    { key: 'country', label: 'Country' },
    { key: 'linkedInUrl', label: 'LinkedIn URL' },
    { key: 'website', label: 'Website' },
    { key: 'gitHubUrl', label: 'GitHub URL', type: 'url', placeholder: 'https://github.com/you' },
    { key: 'salaryExpectation', label: 'Salary expectation (number only)', type: 'number', placeholder: '75000' },
    { key: 'noticePeriod', label: 'Notice period', placeholder: 'e.g. 3 months' },
    { key: 'availability', label: 'Available from (start date)', type: 'date' },
    { key: 'workAuthorization', label: 'Work authorization', placeholder: 'e.g. EU citizen' },
    { key: 'languages', label: 'Languages', placeholder: 'English, German' },
  ];

  return (
    <div
      className="dialog-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <div className="dialog dialog-wide" role="dialog" aria-modal="true" aria-labelledby="candidate-dialog-title">
        <header className="dialog-head">
          <div>
            <h2 id="candidate-dialog-title">Candidate facts</h2>
            <p>Used to fill application forms and write outreach messages.</p>
          </div>
          <button type="button" className="icon-btn" onClick={onClose} aria-label="Close">
            <CloseIcon />
          </button>
        </header>

        <div className="dialog-body">
          {loading && <p className="section-note">Loading candidate facts…</p>}

          {!loading && (
            <form className="form-section" onSubmit={(event) => void save(event)}>
              <h3>Profile</h3>
              <div className="field-grid">
                {textFields.map((item) => (
                  <div className="field" key={item.key}>
                    <label htmlFor={`cand-${item.key}`}>{item.label}</label>
                    {item.key === 'country' ? (
                      <select
                        id={`cand-${item.key}`}
                        value={String(profile.country ?? '')}
                        onChange={(event) => field('country', event.target.value)}
                      >
                        <option value="">Select a country</option>
                        {profile.country && !COUNTRIES.some((country) => country.name === profile.country) && (
                          <option value={profile.country}>{profile.country}</option>
                        )}
                        {COUNTRIES.map((country) => (
                          <option key={country.code} value={country.name}>{country.name}</option>
                        ))}
                      </select>
                    ) : (
                      <input
                        id={`cand-${item.key}`}
                        type={item.type ?? 'text'}
                        value={String(profile[item.key] ?? '')}
                        onChange={(event) => {
                          if (item.key === 'salaryExpectation') {
                            field(item.key, event.target.value.replace(/[^\d]/g, ''));
                          } else {
                            field(item.key, event.target.value);
                          }
                        }}
                        placeholder={item.placeholder}
                        min={item.type === 'number' ? 0 : undefined}
                        inputMode={item.key === 'salaryExpectation' ? 'numeric' : undefined}
                      />
                    )}
                  </div>
                ))}
              </div>
              <div className="settings-actions">
                <button type="submit" className="btn primary small" disabled={saving}>
                  {saving ? 'Saving…' : 'Save candidate facts'}
                </button>
              </div>
            </form>
          )}

          {status && <p className="saved-note" role="status">{status}</p>}
          {error && <p className="form-error" role="alert">{error}</p>}
        </div>
      </div>
    </div>
  );
}
