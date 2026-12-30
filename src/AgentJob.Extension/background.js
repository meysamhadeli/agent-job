// Service worker: the only place that talks to the AgentJob API.
// Content scripts cannot fetch http://localhost from https pages (mixed content / CSP),
// so they message this worker and it performs the request.

const DEFAULT_API_BASE = 'http://localhost:5229';

async function apiBase() {
  const stored = await chrome.storage.sync.get({ apiBase: DEFAULT_API_BASE });
  return (stored.apiBase || DEFAULT_API_BASE).trim().replace(/\/+$/, '');
}

async function request(path, options = {}) {
  const base = await apiBase();
  const url = base + path;
  let response;
  try {
    response = await fetch(url, {
      ...options,
      headers: { 'Content-Type': 'application/json', ...(options.headers || {}) },
      signal: AbortSignal.timeout(options.timeout || 30000),
    });
  } catch (error) {
    throw new Error(`Cannot reach agent-job at ${base} (${error?.message || 'network error'}). Start the agent-job API first.`);
  }
  if (response.status === 204) return null;
  const text = await response.text();
  let data = null;
  if (text) {
    try {
      data = JSON.parse(text);
    } catch {
      data = { raw: text };
    }
  }
  if (!response.ok) {
    const detail = data?.detail || data?.title || `HTTP ${response.status}`;
    throw new Error(detail);
  }
  return data;
}

chrome.runtime.onMessage.addListener((message, _sender, sendResponse) => {
  const handle = async () => {
    switch (message?.type) {
      case 'aj_config':
        return request('/api/autofill/config', { method: 'GET', timeout: 15000 });
      case 'aj_resume':
        return request('/api/autofill/resume', { method: 'GET', timeout: 60000 });
      case 'aj_draft':
        return request('/api/autofill/draft', {
          method: 'POST',
          body: JSON.stringify(message.payload || {}),
          timeout: 90000,
        });
      case 'aj_applied':
        return request('/api/autofill/applied', {
          method: 'POST',
          body: JSON.stringify(message.payload || {}),
          timeout: 30000,
        });
      case 'aj_ping': {
        const base = await apiBase();
        const health = await request('/api/health', { method: 'GET', timeout: 15000 });
        return { base, health };
      }
      default:
        throw new Error('Unknown message type.');
    }
  };
  handle()
    .then((data) => sendResponse({ ok: true, data }))
    .catch((error) => sendResponse({ ok: false, error: error?.message || 'Request failed.' }));
  return true;
});
