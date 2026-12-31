import { useEffect, useState, type FormEvent } from 'react';
import { api } from '../api';
import { errorMessage } from '../format';
import { COUNTRIES } from '../presets';
import type { CandidatePayload, CandidateProfile } from '../types';

interface Props {
  workspaceId?: string | null;
}

const asDate = (value: string) => (/^\d{4}-\d{2}-\d{2}$/.test(value ?? '') ? value : '');

// fullName writes through to firstName/lastName, confirmEmail guards the email input;
// neither is stored on its own.
type FieldKey = keyof CandidateProfile | 'fullName' | 'confirmEmail';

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

export default function CandidatePanel(_props: Props) {
  const [profile, setProfile] = useState<CandidateProfile>(EMPTY);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [status, setStatus] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  // Raw text while the full-name box is being typed in; null shows the derived name.
  const [fullNameDraft, setFullNameDraft] = useState<string | null>(null);
  const [confirmEmail, setConfirmEmail] = useState('');

  useEffect(() => {
    let cancelled = false;
    api
      .getCandidate()
      .then((result) => {
        if (cancelled) return;
        setProfile({ ...EMPTY, ...result, availability: asDate(result.availability) });
        setConfirmEmail(result.email ?? '');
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

  const derivedFullName = `${profile.firstName} ${profile.lastName}`.trim();

  // Typing a full name fills first and last name: the first word is the first name.
  const applyFullName = (value: string) => {
    setFullNameDraft(value);
    const parts = value.trim().split(/\s+/).filter(Boolean);
    setProfile((current) => ({
      ...current,
      firstName: parts[0] ?? '',
      lastName: parts.slice(1).join(' '),
    }));
  };

  async function save(event?: FormEvent) {
    event?.preventDefault();
    if (profile.email.trim().toLowerCase() !== confirmEmail.trim().toLowerCase()) {
      setStatus(null);
      setError('Email and confirm email must match.');
      return;
    }
    setSaving(true);
    setError(null);
    setStatus(null);
    try {
      const payload: CandidatePayload = { ...profile };
      const saved = await api.updateCandidate(payload);
      setProfile({ ...EMPTY, ...saved, availability: asDate(saved.availability) });
      setFullNameDraft(null);
      setConfirmEmail(saved.email ?? '');
      setStatus('Candidate facts saved.');
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setSaving(false);
    }
  }

  const textFields: { key: FieldKey; label: string; type?: string; placeholder?: string; wide?: boolean }[] = [
    { key: 'fullName', label: 'Full name', placeholder: 'First name Last name', wide: true },
    { key: 'firstName', label: 'First name' },
    { key: 'lastName', label: 'Last name' },
    { key: 'email', label: 'Email', type: 'email' },
    { key: 'confirmEmail', label: 'Confirm email', type: 'email', placeholder: 'Repeat your email' },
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

  const valueFor = (key: FieldKey): string => {
    if (key === 'fullName') return fullNameDraft ?? derivedFullName;
    if (key === 'confirmEmail') return confirmEmail;
    return String(profile[key] ?? '');
  };

  if (loading) return <p className="section-note">Loading candidate facts…</p>;

  return (
    <form className="form-section" onSubmit={(event) => void save(event)}>
      <h3>Profile</h3>
      <div className="field-grid">
        {textFields.map((item) => (
          <div className={item.wide ? 'field wide' : 'field'} key={item.key}>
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
                value={valueFor(item.key)}
                onChange={(event) => {
                  const value = event.target.value;
                  if (item.key === 'fullName') {
                    applyFullName(value);
                  } else if (item.key === 'confirmEmail') {
                    setConfirmEmail(value);
                  } else if (item.key === 'salaryExpectation') {
                    field(item.key, value.replace(/[^\d]/g, ''));
                  } else {
                    field(item.key, value);
                  }
                }}
                onBlur={item.key === 'fullName' ? () => setFullNameDraft(null) : undefined}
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

      {status && <p className="saved-note" role="status">{status}</p>}
      {error && <p className="form-error" role="alert">{error}</p>}
    </form>
  );
}
