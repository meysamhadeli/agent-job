import type { FormEvent } from 'react';
import type { AppSettings, CrawlerSettings } from '../types';

interface Props {
  settings: AppSettings;
  saving: boolean;
  onChange: (crawler: CrawlerSettings) => void;
  onSave: (event: FormEvent) => void;
}

export default function CrawlerPanel({ settings, saving, onChange, onSave }: Props) {
  const crawler = settings.crawler;

  const set = <K extends keyof CrawlerSettings>(key: K, value: CrawlerSettings[K]) =>
    onChange({ ...crawler, [key]: value });

  const numberField = (id: string, label: string, key: keyof CrawlerSettings, hint: string, min: number, max: number) => (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      <input
        id={id}
        type="number"
        min={min}
        max={max}
        value={crawler[key] as number}
        onChange={(event) => set(key, Number(event.target.value || 0) as CrawlerSettings[typeof key])}
      />
      <span className="hint">{hint}</span>
    </div>
  );

  return (
    <form className="form-section" onSubmit={(event) => void onSave(event)}>
      <h3>Job crawler</h3>
      <p className="section-note">
        A term is crawled in batches and every batch lands in the feed as it arrives, so listings show up while
        the scan still runs. LinkedIn rate-limits traffic: a throttled call waits, retries and then rests for a
        short cooldown. The workspace's results-per-term target sets how far a term is crawled.
      </p>
      <div className="settings-actions">
        <button
          type="button"
          className="btn subtle small"
          onClick={() => onChange(settings.crawlerDefaults)}
        >
          Use recommended defaults
        </button>
      </div>

      <div className="field-grid">
        {numberField(
          'crawler-batch',
          'LinkedIn jobs per batch',
          'linkedInResultsPerRequest',
          'How many jobs one batch asks for. Each batch is saved to the feed as soon as it arrives.',
          10,
          1000,
        )}
        {numberField(
          'crawler-parallel',
          'Parallel batches',
          'batchParallelism',
          'How many batches one term asks for at the same time. More batches at once means a term finishes faster.',
          1,
          10,
        )}
        {numberField(
          'crawler-li-delay',
          'LinkedIn delay between pages (ms)',
          'linkedInSearchPageDelayMilliseconds',
          'Minimum gap between two LinkedIn page reads; each read waits a random share longer. Below ~7000 ms the guest search starts answering 429.',
          0,
          60000,
        )}
        {numberField(
          'crawler-retry-count',
          'Retries per board call',
          'rateLimitRetryCount',
          'How often a rate-limited call is tried again before the board counts as failed.',
          0,
          10,
        )}
        {numberField(
          'crawler-retry-delay',
          'First pause after a 429 (seconds)',
          'rateLimitRetryDelaySeconds',
          'Doubles on each retry: 30 s, then 60 s.',
          0,
          600,
        )}
      </div>

      <div className="settings-actions">
        <button type="submit" className="btn primary small" disabled={saving}>
          {saving ? 'Saving…' : 'Save settings'}
        </button>
      </div>
    </form>
  );
}
