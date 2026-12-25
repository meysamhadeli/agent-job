const DEFAULTS = {
  apiBase: 'http://localhost:5229',
  autofillEnabled: true,
  structuredAutofillTrigger: 'auto',
  aiDraftEnabled: true,
  autofillDefaultLength: 250,
  autofillTriggerMode: 'auto-default',
};

const apiBaseInput = document.getElementById('apiBase');
const triggerSelect = document.getElementById('trigger');
const aiDraftInput = document.getElementById('aiDraft');
const statusLine = document.getElementById('status');

function setStatus(text, kind = '') {
  statusLine.textContent = text;
  statusLine.className = kind;
}

async function load() {
  const stored = await chrome.storage.sync.get(DEFAULTS);
  const modeOnly = await chrome.storage.sync.get(['autofillTriggerMode']);
  if (modeOnly.autofillTriggerMode !== 'auto-default') {
    const migrated = {
      structuredAutofillTrigger: 'auto',
      autofillEnabled: true,
      autofillTriggerMode: 'auto-default',
    };
    await chrome.storage.sync.set(migrated);
    Object.assign(stored, migrated);
  }
  apiBaseInput.value = stored.apiBase;
  triggerSelect.value = stored.structuredAutofillTrigger;
  aiDraftInput.checked = Boolean(stored.aiDraftEnabled);
}

document.getElementById('save').addEventListener('click', async () => {
  const apiBase = (apiBaseInput.value || DEFAULTS.apiBase).trim().replace(/\/+$/, '');
  await chrome.storage.sync.set({
    apiBase,
    structuredAutofillTrigger: triggerSelect.value,
    aiDraftEnabled: aiDraftInput.checked,
    autofillEnabled: triggerSelect.value !== 'off',
    autofillTriggerMode: 'auto-default',
  });
  setStatus('Saved. Reload the job page to apply.', 'ok');
});

document.getElementById('check').addEventListener('click', async () => {
  setStatus('Checking…');
  const apiBase = (apiBaseInput.value || DEFAULTS.apiBase).trim().replace(/\/+$/, '');
  await chrome.storage.sync.set({ apiBase });
  try {
    const response = await chrome.runtime.sendMessage({ type: 'aj_ping' });
    if (!response?.ok) throw new Error(response?.error || 'No answer');
    const ai = response.data?.health?.ai;
    setStatus(`Connected to ${response.data.base} · AI ${ai?.enabled ? 'enabled' : 'disabled'}`, 'ok');
  } catch (error) {
    setStatus(error?.message || 'Connection failed.', 'err');
  }
});

async function markPage(status) {
  const label = status === 'rejected' ? 'rejected' : 'applied';
  setStatus(`Marking this job as ${label}…`);
  const apiBase = (apiBaseInput.value || DEFAULTS.apiBase).trim().replace(/\/+$/, '');
  await chrome.storage.sync.set({ apiBase });
  try {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    const url = tab?.url || '';
    if (!/^https?:\/\//i.test(url)) throw new Error('Open the job posting page first.');
    const response = await chrome.runtime.sendMessage({ type: 'aj_applied', payload: { url, status } });
    if (!response?.ok) throw new Error(response?.error || 'No answer');
    const data = response.data;
    if (!data?.found) {
      setStatus(data?.message || 'No tracked listing matches this page.', 'err');
      return;
    }
    const name = [data.company, data.title].filter(Boolean).join(' — ');
    setStatus(`${data.message}${name ? ` ${name}` : ''}`, 'ok');
  } catch (error) {
    setStatus(error?.message || `Could not mark ${label}.`, 'err');
  }
}

document.getElementById('markApplied').addEventListener('click', () => void markPage('applied'));
document.getElementById('markRejected').addEventListener('click', () => void markPage('rejected'));

void load();
