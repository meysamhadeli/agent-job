import type { FormEvent } from 'react';
import type { AppSettings } from '../types';

interface Props {
  settings: AppSettings;
  saving: boolean;
  onChange: (changes: Partial<Pick<AppSettings, 'proxyEnabled' | 'proxies'>>) => void;
  onSave: (event: FormEvent) => void;
}

export default function ProxyPanel({ settings, saving, onChange, onSave }: Props) {
  const active = settings.proxies.map((value) => value.trim()).filter((value) => value.length > 0);

  return (
    <form className="form-section" onSubmit={(event) => void onSave(event)}>
      <h3>Proxy</h3>
      <p className="section-note">
        Requests to the job boards (and their login walls) leave through these proxy addresses instead of your own
        connection. Each request uses the next healthy address; dead ones are skipped. Leave the list empty to connect
        directly. The system proxy is never used.
      </p>

      <div className="chip-row">
        <label className={`check-chip ${settings.proxyEnabled ? 'is-on' : ''}`}>
          <input
            type="checkbox"
            checked={settings.proxyEnabled}
            onChange={(event) => onChange({ proxyEnabled: event.target.checked })}
          />
          Use proxies for board requests
        </label>
      </div>

      <div className="field">
        <label htmlFor="proxy-list">Proxy addresses</label>
        <textarea
          id="proxy-list"
          rows={5}
          value={settings.proxies.join('\n')}
          onChange={(event) => onChange({ proxies: event.target.value.split(/\r?\n/) })}
          placeholder={'http://host:port\nhttp://user:pass@host:port'}
          spellCheck={false}
          autoComplete="off"
        />
        <span className="hint">
          One address per line, e.g. <code>http://host:port</code> or <code>http://user:pass@host:port</code>.{' '}
          {active.length === 0
            ? 'No proxies configured: direct connection.'
            : `${active.length} proxy address${active.length === 1 ? '' : 'es'} saved.`}
        </span>
      </div>

      <div className="settings-actions">
        <button type="submit" className="btn primary small" disabled={saving}>
          {saving ? 'Saving…' : 'Save settings'}
        </button>
      </div>
    </form>
  );
}
