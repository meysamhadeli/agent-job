import { useEffect, useState, type FormEvent } from 'react';
import { api } from '../api';
import { errorMessage } from '../format';
import { CloseIcon } from '../icons';
import type { AppSettings } from '../types';
import CandidatePanel from './CandidatePanel';
import CrawlerPanel from './CrawlerPanel';
import ProxyPanel from './ProxyPanel';

interface Props {
  workspaceId?: string | null;
  onClose: () => void;
  onOpenAssistant: () => void;
}

type SettingsTab = 'candidate' | 'assistant' | 'crawler' | 'proxy';

const TABS: { id: SettingsTab; label: string }[] = [
  { id: 'candidate', label: 'Candidate facts' },
  { id: 'assistant', label: 'AI assistant' },
  { id: 'crawler', label: 'Job crawler' },
  { id: 'proxy', label: 'Proxy' },
];

export default function SettingsDialog({ workspaceId, onClose, onOpenAssistant }: Props) {
  const [tab, setTab] = useState<SettingsTab>('candidate');
  const [settings, setSettings] = useState<AppSettings | null>(null);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [testingAi, setTestingAi] = useState(false);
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
    setLoading(true);
    api
      .getSettings()
      .then((result) => {
        if (!cancelled) setSettings(result);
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

  const update = <K extends keyof AppSettings>(key: K, value: AppSettings[K]) =>
    setSettings((current) => (current ? { ...current, [key]: value } : current));

  async function saveSettings(event?: FormEvent) {
    event?.preventDefault();
    if (!settings) return;
    setSaving(true);
    setError(null);
    setStatus(null);
    try {
      const saved = await api.updateSettings(settings);
      setSettings(saved);
      setStatus('Settings saved.');
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setSaving(false);
    }
  }

  async function testAi() {
    if (!settings) return;
    setTestingAi(true);
    setError(null);
    setStatus(null);
    try {
      await api.updateSettings(settings);
      const result = await api.assistantTest();
      if (result.ok) setStatus(result.message);
      else setError(result.message);
    } catch (caught) {
      setError(errorMessage(caught));
    } finally {
      setTestingAi(false);
    }
  }

  return (
    <div
      className="dialog-backdrop"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <div className="dialog" role="dialog" aria-modal="true" aria-labelledby="settings-dialog-title">
        <header className="dialog-head">
          <div>
            <h2 id="settings-dialog-title">Settings</h2>
            <p>
              AI assistant, job crawler and local data. Resume and cover letter preferences live in each
              workspace's settings.
            </p>
          </div>
          <button type="button" className="icon-btn" onClick={onClose} aria-label="Close">
            <CloseIcon />
          </button>
        </header>

        <div className="settings-tabs" role="tablist" aria-label="Settings sections">
          {TABS.map((item) => (
            <button
              key={item.id}
              type="button"
              role="tab"
              aria-selected={tab === item.id}
              className={`settings-tab ${tab === item.id ? 'is-active' : ''}`}
              onClick={() => setTab(item.id)}
            >
              {item.label}
            </button>
          ))}
        </div>

        <div className="dialog-body">
          {loading && <p className="section-note">Loading settings…</p>}

          {tab === 'candidate' && <CandidatePanel workspaceId={workspaceId} />}

          {settings && tab === 'assistant' && (
            <form className="form-section" onSubmit={(event) => void saveSettings(event)}>
              <h3>AI assistant</h3>
              <div className="chip-row">
                <label className={`check-chip ${settings.aiEnabled ? 'is-on' : ''}`}>
                  <input
                    type="checkbox"
                    checked={settings.aiEnabled}
                    onChange={(event) => update('aiEnabled', event.target.checked)}
                  />
                  Enable AI features
                </label>
              </div>
              <div className="field-grid">
                <div className="field">
                  <label htmlFor="ai-base">API base URL</label>
                  <input
                    id="ai-base"
                    value={settings.aiBaseUrl}
                    onChange={(event) => update('aiBaseUrl', event.target.value)}
                    placeholder="https://api.openai.com/v1"
                  />
                  <span className="hint">Any OpenAI-compatible chat completions endpoint.</span>
                </div>
                <div className="field">
                  <label htmlFor="ai-model">Model</label>
                  <input
                    id="ai-model"
                    value={settings.aiModel}
                    onChange={(event) => update('aiModel', event.target.value)}
                    placeholder="gpt-4o-mini"
                  />
                </div>
              </div>
              <div className="field">
                <label htmlFor="ai-key">API key</label>
                <input
                  id="ai-key"
                  type="password"
                  value={settings.aiApiKey}
                  onChange={(event) => update('aiApiKey', event.target.value)}
                  autoComplete="off"
                />
                <span className="hint">Stored locally and not included in backups. Optional for local endpoints.</span>
              </div>
              <span className="hint">
                Test connection saves these settings and sends one small request to the selected model so you can confirm
                the AI integration works before a scan or application.
              </span>
              <div className="settings-actions">
                <button type="submit" className="btn primary small" disabled={saving}>
                  {saving ? 'Saving…' : 'Save settings'}
                </button>
                <button type="button" className="btn ghost small" onClick={onOpenAssistant}>
                  Open assistant chat
                </button>
                <button
                  type="button"
                  className="btn subtle small"
                  disabled={testingAi || !settings.aiBaseUrl.trim() || !settings.aiModel.trim()}
                  onClick={() => void testAi()}
                >
                  {testingAi ? 'Testing connection…' : 'Test connection'}
                </button>
              </div>
            </form>
          )}

          {settings && tab === 'crawler' && (
            <CrawlerPanel
              settings={settings}
              saving={saving}
              onChange={(crawler) => update('crawler', crawler)}
              onSave={(event) => void saveSettings(event)}
            />
          )}

          {settings && tab === 'proxy' && (
            <ProxyPanel
              settings={settings}
              saving={saving}
              onChange={(changes) => setSettings((current) => (current ? { ...current, ...changes } : current))}
              onSave={(event) => void saveSettings(event)}
            />
          )}

          {status && <p className="saved-note" role="status">{status}</p>}
          {error && <p className="form-error" role="alert">{error}</p>}
        </div>
      </div>
    </div>
  );
}
