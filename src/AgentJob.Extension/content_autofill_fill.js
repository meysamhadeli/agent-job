// Structured form autofill: discovers visible form fields, matches them against the AgentJob
// config (label patterns, option synonyms, saved answers) and fills them with native value
// setters + input/change events. Never touches password fields, never submits anything, and
// offers a one-click Undo of every change it made.
(() => {
  if (globalThis.__ajFillLoaded) return;
  globalThis.__ajFillLoaded = true;
  const M = globalThis.AjMatch;
  if (!M) return;

  const DEFAULTS = {
    autofillEnabled: true,
    structuredAutofillTrigger: 'auto',
    declineSelfId: true,
    autofillTriggerMode: 'auto-default',
    aiDraftEnabled: true,
  };

  let settings = { ...DEFAULTS };
  let configCache = null;
  let configFetchedAt = 0;
  let lastPlan = [];
  let undoSnapshot = [];
  let filling = false;
  let autoFilledUrl = '';
  let refreshTimer = null;
  let resumeCache = null;
  let aiIconRoot = null;
  let aiIconButtons = [];
  const aiBusyFields = new WeakSet();

  const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

  function sendMessage(message) {
    return new Promise((resolve, reject) => {
      try {
        chrome.runtime.sendMessage(message, (response) => {
          const error = chrome.runtime.lastError;
          if (error) {
            reject(new Error(error.message || 'Extension messaging failed.'));
            return;
          }
          if (!response) {
            reject(new Error('No response from agent-job extension worker.'));
            return;
          }
          if (!response.ok) {
            reject(new Error(response.error || 'Request failed.'));
            return;
          }
          resolve(response.data);
        });
      } catch (error) {
        reject(error);
      }
    });
  }

  // ---------------------------------------------------------------- DOM helpers

  function isVisible(el) {
    if (!el || !el.isConnected) return false;
    const style = getComputedStyle(el);
    if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse') return false;
    const rect = el.getBoundingClientRect();
    if (rect.width <= 0 && rect.height <= 0) return false;
    // Ignore fields that are off-screen because a collapse/display hidden ancestor hid them.
    if (rect.width < 2 && rect.height < 2 && style.opacity === '0') return false;
    return true;
  }

  function isVisibleControl(el) {
    if (isVisible(el)) return true;
    const label = labelFor(el);
    return Boolean(label && isVisible(label));
  }

  function labelFor(el) {
    const doc = el.ownerDocument;
    if (el.id) {
      const escaped = typeof CSS !== 'undefined' && CSS.escape ? CSS.escape(el.id) : el.id.replace(/"/g, '\\"');
      const explicit = doc.querySelector(`label[for="${escaped}"]`);
      if (explicit) return explicit;
    }
    return el.closest('label');
  }

  function textOf(node) {
    if (!node) return '';
    return (node.innerText || node.textContent || '').replace(/\s+/g, ' ').trim();
  }

  function fieldGroupContainer(el) {
    return (
      el.closest('fieldset') ||
      el.closest('[role="radiogroup"], [role="group"]') ||
      el.closest('[data-automation-id^="formField-"]') ||
      el.closest('[data-field-path]') ||
      el.closest('[class*="formField"], [class*="form-field"], [class*="question"], [class*="field"]') ||
      el.parentElement
    );
  }

  /// All text hints that describe a control (label, aria, placeholder, vendor attributes, name, id).
  function labelParts(el) {
    const doc = el.ownerDocument;
    const parts = [];
    const push = (value) => {
      if (value && value.trim()) parts.push(value.replace(/\s+/g, ' ').trim());
    };
    const explicit = labelFor(el);
    if (explicit) push(textOf(explicit));
    const labelledBy = el.getAttribute('aria-labelledby');
    if (labelledBy) {
      for (const id of labelledBy.split(/\s+/)) {
        const node = doc.getElementById(id);
        if (node) push(textOf(node));
      }
    }
    push(el.getAttribute('aria-label'));
    push(el.getAttribute('placeholder'));
    push(el.getAttribute('title'));

    const container = fieldGroupContainer(el);
    if (container && container !== el) {
      const legend = container.matches('fieldset') ? container.querySelector('legend') : null;
      if (legend) push(textOf(legend));
      if (container.matches('[data-automation-id^="formField-"]')) {
        push(container.getAttribute('data-automation-id'));
        const label = container.querySelector('label, legend');
        if (label) push(textOf(label));
      }
      if (container.matches('[data-field-path]')) {
        push(container.getAttribute('data-field-path'));
        const question = container.querySelector('label, legend, [class*="question-title"], [class*="questionTitle"]');
        if (question) push(textOf(question));
      }
      if (container.matches('[role="radiogroup"], [role="group"]')) push(container.getAttribute('aria-label'));
    }

    push(el.getAttribute('name'));
    push(el.getAttribute('id'));
    return parts;
  }

  function signatureOf(el) {
    return [...new Set(labelParts(el))].join(' | ');
  }

  function pageContext() {
    const meta = document.querySelector('meta[property="og:site_name"]');
    const company = (meta?.getAttribute('content') || location.hostname.replace(/^www\./, '')).trim();
    const title = (document.title || '').replace(/\s*[|\-–—·]\s*[^|\-–—·]+$/, '').trim();
    let description = '';
    const candidates = document.querySelectorAll(
      'main, article, [class*="job-description"], [class*="jobDescription"], [id*="job-description"], [class*="description"], [data-automation-id="jobPostingDescription"]'
    );
    for (const node of candidates) {
      const text = textOf(node);
      if (text.length > description.length) description = text;
    }
    if (!description) description = textOf(document.body);
    return { company, position: title, description: description.slice(0, 5000) };
  }

  function questionForField(field) {
    const el = field.element;
    const explicit = labelFor(el);
    const parts = [
      explicit ? textOf(explicit) : '',
      el.getAttribute('aria-label') || '',
      el.getAttribute('placeholder') || '',
      el.getAttribute('title') || '',
    ]
      .map((part) => part.trim())
      .filter(Boolean);
    const question = (parts.join(' — ') || field.signature || '').trim();
    return question ? question.slice(0, 500) : 'Application question';
  }

  function isCoverLetterField(field, concept) {
    if (concept === 'coverLetter') return true;
    return /(cover letter|covering letter|letter of motivation|motivation letter|anschreiben|motivationsschreiben|motivatiebrief|sollicitatiebrief)/i.test(
      field.signature || ''
    );
  }

  function isAiEligible(field) {
    if (field.kind !== 'text' && field.kind !== 'textarea') return false;
    if (['number', 'date', 'file', 'hidden', 'password', 'checkbox', 'radio'].includes(field.type)) return false;
    const signature = field.signature || '';
    if (signature.trim()) {
      if (M.SKIP_LABEL.test(signature)) return false;
      if (M.DEMOGRAPHIC.test(signature)) return false;
    }
    return true;
  }

  /// Fields that the predefined candidate facts already cover are filled by rules, not by AI.
  /// Cover letter sections are the exception: they have no fixed fact and always get the AI icon.
  function isCoveredByRules(field, profile, fieldPatterns) {
    if (isAlreadyFilled(field)) return true;
    const signature = field.signature || '';
    if (!signature.trim()) return false;
    const concept = M.matchFieldKey(signature, fieldPatterns || {});
    if (!concept) return false;
    if (concept === 'coverLetter') return false;
    return Boolean((profile?.[concept] || '').trim());
  }

  function ensureAiHost() {
    if (aiIconRoot && aiIconRoot.isConnected) return aiIconRoot;
    const host = document.createElement('div');
    host.id = 'autojob-ai-icons';
    host.style.cssText = 'all: initial; position: fixed; left: 0; top: 0; width: 0; height: 0; pointer-events: none; z-index: 2147483646;';
    const shadow = host.attachShadow({ mode: 'open' });
    shadow.innerHTML = `
      <style>
        :host { all: initial; }
        .list { position: absolute; left: 0; top: 0; width: 0; height: 0; }
        button {
          position: absolute; pointer-events: auto; width: 24px; height: 24px; padding: 0;
          display: flex; align-items: center; justify-content: center;
          border: 0; border-radius: 999px; cursor: pointer;
          font: 600 12px/1 system-ui, -apple-system, "Segoe UI", sans-serif;
          color: #fff; background: #1f6feb; box-shadow: 0 2px 8px rgba(0,0,0,.28);
        }
        button:hover { background: #3887ff; }
        button:disabled { opacity: .65; cursor: default; }
      </style>
      <div class="list"></div>`;
    document.documentElement.appendChild(host);
    aiIconRoot = host;
    return host;
  }

  function positionAiIcons() {
    for (const item of aiIconButtons) {
      const el = item.field.element;
      if (!el || !el.isConnected || !isVisible(el)) {
        item.button.style.display = 'none';
        continue;
      }
      const rect = el.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0 || rect.bottom < 0 || rect.top > window.innerHeight) {
        item.button.style.display = 'none';
        continue;
      }
      item.button.style.display = 'flex';
      const size = 24;
      const left = Math.min(window.innerWidth - size - 4, Math.max(4, rect.right - size - 4));
      const top = Math.max(4, rect.top + 4);
      item.button.style.left = `${left}px`;
      item.button.style.top = `${top}px`;
    }
  }

  // ---------------------------------------------------------------- status dock

  // On-page Applied/Rejected controls: marking from the popup needs a toolbar click,
  // which is easy to miss while the user is still in the form. Shown on application pages.
  let statusDock = null;
  let statusDockBusy = false;
  // Application forms are often embedded in an iframe; the child frame asks the top frame
  // to show the dock, because marking must use the top-level page URL.
  let dockRequestedByChild = false;

  const APPLY_HINT = /(bewerb|application|apply|karriere|career|\/jobs?\/)/i;
  const APPLY_ATS = /(personio|greenhouse|lever\.co|smartrecruiters|workday|icims|taleo|stepstone|softgarden|dpersonnel|jobvite|bamboohr|recruitee|join\.com)/i;
  const DOCK_MESSAGE = 'agentjob:status-dock';

  function looksLikeApplicationPage() {
    const fields = discoverFields();
    if (fields.length === 0) return false;
    const fileFields = fields.filter((field) => field.kind === 'file');
    if (fileFields.some((field) => !(field.accept && /^(image\/|image$)/i.test(field.accept) && !/pdf|doc/.test(field.accept)))) {
      return true;
    }
    const head = `${document.title || ''} ${location.hostname}${location.pathname}${location.search}`;
    if (APPLY_ATS.test(head) && fields.length >= 2) return true;
    if (fields.length >= 3 && APPLY_HINT.test(head)) return true;
    const text = (document.body?.innerText || '').slice(0, 6000);
    if (fields.length >= 2 && /(bewerbung|application form|jetzt bewerben|apply now|anschreiben|lebenslauf|submit application)/i.test(text)) {
      return true;
    }
    // A plain multi-field form without any apply wording (e.g. compact application widget).
    return fields.length >= 4;
  }

  function ensureStatusDock() {
    if (statusDock && statusDock.isConnected) return statusDock;
    const host = document.createElement('div');
    host.id = 'autojob-status-dock';
    host.style.cssText = 'all: initial; position: fixed; right: 16px; bottom: 16px; z-index: 2147483646;';
    const shadow = host.attachShadow({ mode: 'open' });
    shadow.innerHTML = `
      <style>
        :host { all: initial; }
        .dock {
          display: flex; align-items: center; gap: 8px;
          padding: 8px 10px; border-radius: 999px;
          background: rgba(16, 20, 24, .92); color: #e8eef5;
          font: 600 12px/1 system-ui, -apple-system, "Segoe UI", sans-serif;
          box-shadow: 0 6px 20px rgba(0, 0, 0, .3);
        }
        .brand { font-weight: 700; letter-spacing: .02em; opacity: .8; }
        button {
          display: inline-flex; align-items: center; gap: 5px;
          padding: 6px 10px; border: 0; border-radius: 999px; cursor: pointer;
          font: 600 12px/1 system-ui, -apple-system, "Segoe UI", sans-serif;
          color: #fff; background: #1f6feb; white-space: nowrap;
        }
        button:hover { background: #3887ff; }
        button.reject { background: #b42318; }
        button.reject:hover { background: #d92d20; }
        button:disabled { opacity: .6; cursor: default; }
        .note { max-width: 260px; font-weight: 500; color: #b7c5d3; }
        .note.err { color: #ff8a80; }
        .note.ok { color: #7ee2a8; }
      </style>
      <div class="dock">
        <span class="brand">agent-job</span>
        <button type="button" data-status="applied" title="Mark this job as applied">✓ Applied</button>
        <button type="button" data-status="rejected" class="reject" title="Mark this job as rejected">✕ Rejected</button>
        <span class="note" hidden></span>
      </div>`;
    for (const button of shadow.querySelectorAll('button')) {
      button.addEventListener('click', (event) => {
        event.preventDefault();
        event.stopPropagation();
        void markFromDock(button.dataset.status);
      });
    }
    document.documentElement.appendChild(host);
    statusDock = host;
    return host;
  }

  async function markFromDock(status) {
    if (statusDockBusy) return;
    statusDockBusy = true;
    const host = ensureStatusDock();
    const shadow = host.shadowRoot;
    const note = shadow.querySelector('.note');
    for (const button of shadow.querySelectorAll('button')) button.disabled = true;
    note.hidden = false;
    note.className = 'note';
    note.textContent = status === 'rejected' ? 'Marking rejected…' : 'Marking applied…';
    try {
      const data = await sendMessage({ type: 'aj_applied', payload: { url: location.href, status } });
      const name = [data?.company, data?.title].filter(Boolean).join(' — ');
      const found = Boolean(data?.found);
      note.className = `note ${found ? 'ok' : 'err'}`;
      note.textContent = `${data?.message || (found ? 'Saved.' : 'No tracked listing matches this page.')}${name ? ` ${name}` : ''}`;
    } catch (error) {
      note.className = 'note err';
      note.textContent = error?.message || 'Could not reach the agent-job API.';
    } finally {
      statusDockBusy = false;
      for (const button of host.shadowRoot.querySelectorAll('button')) button.disabled = false;
    }
  }

  function isApplicationContext() {
    return lastPlan.length > 0 || looksLikeApplicationPage();
  }

  function renderStatusDock() {
    if (window.top !== window) {
      if (!isApplicationContext()) return;
      try {
        window.top.postMessage({ source: DOCK_MESSAGE, type: 'show' }, '*');
      } catch {
        // Cross-origin frames may refuse postMessage in sandboxed widgets.
      }
      return;
    }
    if (!isApplicationContext() && !dockRequestedByChild) {
      if (statusDock) statusDock.style.display = 'none';
      return;
    }
    const host = ensureStatusDock();
    host.style.display = '';
  }

  window.addEventListener('message', (event) => {
    const data = event?.data;
    if (!data || data.source !== DOCK_MESSAGE) return;
    if (window.top !== window) {
      // Top frame probes child frames in case the form frame loaded before us.
      if (data.type === 'probe' && isApplicationContext()) {
        try {
          window.top.postMessage({ source: DOCK_MESSAGE, type: 'show' }, '*');
        } catch {
          // Ignore sandboxed frames.
        }
      }
      return;
    }
    // Only accept "show" signals from child frames of this page.
    if (data.type !== 'show') return;
    if (!event.source || event.source === window) return;
    dockRequestedByChild = true;
    renderStatusDock();
  });

  function probeChildFrames() {
    for (let i = 0; i < window.frames.length; i += 1) {
      try {
        window.frames[i].postMessage({ source: DOCK_MESSAGE, type: 'probe' }, '*');
      } catch {
        // Ignore cross-origin or sandboxed frames that refuse the message.
      }
    }
  }

  let aiRenderSeq = 0;

  async function renderAiIcons() {
    if (settings.aiDraftEnabled === false) {
      if (aiIconRoot) aiIconRoot.style.display = 'none';
      aiIconButtons = [];
      return;
    }
    const seq = ++aiRenderSeq;
    let config = configCache;
    try {
      config = await requestConfig();
    } catch {
      // Without config the rules cannot be evaluated; fall back to showing icons on eligible fields.
    }
    if (seq !== aiRenderSeq) return;
    const profile = config?.profile || {};
    const fieldPatterns = config?.fieldPatterns || {};
    const fields = discoverFields().filter(
      (field) => isAiEligible(field) && !isCoveredByRules(field, profile, fieldPatterns)
    );
    if (fields.length === 0) {
      if (aiIconRoot) aiIconRoot.style.display = 'none';
      aiIconButtons = [];
      return;
    }
    const host = ensureAiHost();
    host.style.display = '';
    const container = host.shadowRoot.querySelector('.list');
    container.replaceChildren();
    aiIconButtons = [];
    for (const field of fields) {
      const button = document.createElement('button');
      button.type = 'button';
      const busy = aiBusyFields.has(field.element);
      button.textContent = busy ? '…' : '✦';
      button.disabled = busy;
      button.title = busy ? 'Writing an answer…' : 'Fill this field with AI from your resume and profile';
      button.setAttribute('aria-label', 'Fill with AI');
      button.addEventListener('click', (event) => {
        event.preventDefault();
        event.stopPropagation();
        void aiFillField(field, button);
      });
      container.appendChild(button);
      aiIconButtons.push({ field, button });
    }
    positionAiIcons();
  }

  async function aiFillField(field, button) {
    if (aiBusyFields.has(field.element)) return;
    aiBusyFields.add(field.element);
    button.disabled = true;
    button.textContent = '…';
    try {
      const config = await requestConfig();
      const profile = config?.profile || {};
      const concept = M.matchFieldKey(field.signature || '', config?.fieldPatterns || {});
      const cover = isCoverLetterField(field, concept);
      const ctx = pageContext();
      const maxLength = Number(field.element.getAttribute('maxlength')) || 0;
      const maxChars = cover
        ? maxLength > 0 ? Math.min(6000, Math.max(200, maxLength)) : 3500
        : maxLength > 0 ? Math.min(2000, Math.max(60, maxLength)) : field.kind === 'textarea' ? 1200 : 400;
      const response = await sendMessage({
        type: 'aj_draft',
        payload: {
          question: questionForField(field),
          company: ctx.company,
          position: ctx.position,
          description: ctx.description,
          maxChars,
          kind: cover ? 'coverLetter' : 'field',
          workspaceId: config?.resume?.workspaceId || undefined,
        },
      });
      let answer = (response?.answer || '').trim();
      if (!answer) throw new Error('The assistant returned an empty answer.');
      if (maxLength > 0 && answer.length > maxLength) answer = answer.slice(0, maxLength);
      if (field.element.type === 'url' && !/^https?:\/\//i.test(answer)) answer = 'https://' + answer;
      // An AI click fills only the clicked field; it must never trigger the automatic
      // rule-based fill for the rest of the form on this URL.
      autoFilledUrl = location.href;
      snapshotElement(field.element);
      setNativeValue(field.element, answer);
      return profile;
    } catch {
      // Leave the field untouched; the icon resets below.
    } finally {
      aiBusyFields.delete(field.element);
      button.disabled = false;
      button.textContent = '✦';
      // Refresh the icon set so the filled field no longer shows an icon.
      scheduleRefresh(150);
    }
  }

  async function fetchResume() {
    if (resumeCache) return resumeCache;
    const data = await sendMessage({ type: 'aj_resume' });
    if (!data?.available || !data.dataBase64) throw new Error('Attach a CV in workspace settings first.');
    resumeCache = data;
    return data;
  }

  function base64ToBytes(base64) {
    const binary = atob(base64);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    return bytes;
  }

  async function attachResume(input) {
    if (typeof DataTransfer === 'undefined' || typeof File === 'undefined') return false;
    const data = await fetchResume();
    const bytes = base64ToBytes(data.dataBase64);
    const file = new File([bytes], data.fileName || 'resume.pdf', { type: data.mimeType || 'application/pdf' });
    const transfer = new DataTransfer();
    transfer.items.add(file);
    input.files = transfer.files;
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  }

  /// Keys used to look up a saved answer: every label part, most specific first.
  function matchKeysOf(el) {
    return [...new Set(labelParts(el))];
  }

  function optionRecord(input) {
    const label = labelFor(input);
    return {
      label: textOf(label) || input.getAttribute('aria-label') || input.value || '',
      value: input.value || '',
      element: input,
    };
  }

  function optionLabelFor(input) {
    return optionRecord(input).label;
  }

  // ---------------------------------------------------------------- discovery

  function discoverFields() {
    const fields = [];
    const nodes = document.querySelectorAll(
      'input, select, textarea, [role="combobox"], [aria-haspopup="listbox"]'
    );
    const radioGroups = new Map();
    const checkboxGroups = new Map();

    for (const el of nodes) {
      if (el.disabled || el.getAttribute('aria-disabled') === 'true') continue;
      const tag = el.tagName.toLowerCase();

      if (tag === 'input') {
        const type = (el.getAttribute('type') || 'text').toLowerCase();
        if (['hidden', 'password', 'submit', 'button', 'image', 'reset', 'search', 'time', 'datetime-local', 'month', 'week', 'range', 'color'].includes(type)) {
          continue;
        }
        // Site search boxes ("Suche...", name tx_kesearch_pi1[sword]) are not application fields.
        if (isSiteSearch(el)) continue;
        if (type === 'file') {
          fields.push({
            kind: 'file',
            type: 'file',
            element: el,
            signature: signatureOf(el),
            matchKeys: matchKeysOf(el),
            options: null,
            accept: (el.getAttribute('accept') || '').toLowerCase(),
          });
          continue;
        }
        if (type === 'radio' || type === 'checkbox') {
          if (!isVisibleControl(el)) continue;
          const record = optionRecord(el);
          if (!el.name) {
            // Unnamed radio/checkbox: treat as its own single field.
            if (type === 'radio') {
              const container = fieldGroupContainer(el);
              if (!container) continue;
              const key = `_radio_${record.label}_${fields.length}`;
              radioGroups.set(key, { container, options: [record] });
            } else {
              fields.push({
                kind: 'checkbox',
                element: el,
                signature: signatureOf(el),
                matchKeys: matchKeysOf(el),
                options: [record],
              });
            }
            continue;
          }
          const container = fieldGroupContainer(el);
          const map = type === 'radio' ? radioGroups : checkboxGroups;
          const key = `${type}:${el.name}`;
          if (!map.has(key)) map.set(key, { container, name: el.name, options: [] });
          map.get(key).options.push(record);
          continue;
        }
        if (!isVisible(el)) continue;
        const kind = el.getAttribute('role') === 'combobox' ? 'combobox' : 'text';
        fields.push({
          kind,
          type,
          element: el,
          signature: signatureOf(el),
          matchKeys: matchKeysOf(el),
          options: kind === 'combobox' ? [] : null,
        });
        continue;
      }

      if (tag === 'textarea') {
        if (!isVisible(el)) continue;
        fields.push({
          kind: 'textarea',
          type: 'textarea',
          element: el,
          signature: signatureOf(el),
          matchKeys: matchKeysOf(el),
          options: null,
        });
        continue;
      }

      if (tag === 'select') {
        if (!isVisible(el) || el.multiple) continue;
        fields.push({
          kind: 'select',
          type: 'select',
          element: el,
          signature: signatureOf(el),
          matchKeys: matchKeysOf(el),
          options: [...el.options].map((option) => ({
            label: (option.textContent || '').replace(/\s+/g, ' ').trim(),
            value: option.value || '',
            element: option,
          })),
        });
        continue;
      }

      // Custom combobox widgets (div with role=combobox, buttons with aria-haspopup=listbox).
      if (el.getAttribute('role') === 'combobox' || el.getAttribute('aria-haspopup') === 'listbox') {
        if (!isVisible(el)) continue;
        if (el.querySelector('input[type="file"], input[type="password"]')) continue;
        fields.push({
          kind: 'combobox',
          type: 'combobox',
          element: el,
          signature: signatureOf(el),
          matchKeys: matchKeysOf(el),
          options: [],
        });
      }
    }

    for (const [, group] of radioGroups) {
      const container = group.container;
      const legend = container?.querySelector?.('legend');
      const labelText = [
        legend ? textOf(legend) : '',
        ...labelParts(container || document.body).slice(0, 3),
        container?.getAttribute?.('data-field-path') || '',
        container?.getAttribute?.('data-automation-id') || '',
        textOf(container?.querySelector?.('[class*="question-title"], [class*="questionTitle"], [class*="legend"], [id*="label"]')),
      ].filter(Boolean);
      const signature = [
        ...new Set([
          ...labelText,
          ...labelParts(group.options[0].element),
          group.name || '',
        ]),
      ].join(' | ');
      fields.push({
        kind: 'radioGroup',
        element: container || group.options[0].element,
        signature,
        matchKeys: [...new Set(labelText.concat([group.name || '']))],
        options: group.options,
        name: group.name || '',
      });
    }

    // Checkboxes sharing a name form a multi-select group; leave those for the user.
    for (const [, group] of checkboxGroups) {
      if (group.options.length === 1) {
        const record = group.options[0];
        fields.push({
          kind: 'checkbox',
          element: record.element,
          signature: signatureOf(record.element),
          matchKeys: matchKeysOf(record.element),
          options: [record],
        });
      }
    }

    return fields;
  }

  // ---------------------------------------------------------------- planning

  function isAlreadyFilled(field) {
    if (field.kind === 'text' || field.kind === 'textarea') {
      return Boolean((field.element.value || '').trim());
    }
    if (field.kind === 'file') return Boolean(field.element.files && field.element.files.length > 0);
    if (field.kind === 'select') {
      const value = field.element.value;
      if (!value) return false;
      const selected = field.element.selectedOptions?.[0];
      const text = (selected?.textContent || '').trim().toLowerCase();
      // Placeholder options like "Select…" or "Bitte wählen" often carry a non-empty value.
      if (/^(select|choose|please|bitte|auswählen|auswahlen|--|…|\.\.\.)/i.test(text)) return false;
      return true;
    }
    if (field.kind === 'checkbox') return field.element.checked;
    if (field.kind === 'radioGroup') return field.options.some((option) => option.element.checked);
    return false;
  }

  function parseDateParts(value) {
    const text = (value || '').trim();
    let match = text.match(/^(\d{4})-(\d{2})-(\d{2})$/);
    if (match) return { year: match[1], month: match[2], day: match[3] };
    match = text.match(/^(\d{1,2})[.\/-](\d{1,2})[.\/-](\d{2,4})$/);
    if (match) {
      let year = match[3];
      if (year.length === 2) year = '20' + year;
      return { year, month: match[2].padStart(2, '0'), day: match[1].padStart(2, '0') };
    }
    return null;
  }

  // Format a date fact to what the field wants: ISO for <input type=date>,
  // label hint format (TT.MM.JJJJ -> DD.MM.YYYY) for text fields, otherwise unchanged.
  function formatDateForField(value, signature, field) {
    const parts = parseDateParts(value);
    if (!parts) return null;
    if (field.type === 'date') return `${parts.year}-${parts.month}-${parts.day}`;
    if (/(tt\.mm\.jjjj|dd\.mm\.yyyy|dd[\/-]mm[\/-]yyyy)/i.test(signature)) {
      return `${parts.day}.${parts.month}.${parts.year}`;
    }
    if (/(tt\.mm\.jj(?![a-z])|dd\.mm\.yy(?![a-z]))/i.test(signature)) {
      return `${parts.day}.${parts.month}.${parts.year.slice(-2)}`;
    }
    if (/mm[\/-]dd[\/-]yyyy/i.test(signature)) return `${parts.month}/${parts.day}/${parts.year}`;
    if (/yyyy-mm-dd/i.test(signature)) return `${parts.year}-${parts.month}-${parts.day}`;
    return value.trim();
  }

  const FILE_COVER = /(cover|letter|motivation|anschreiben|motivatiebrief|sollicitatiebrief|photo|foto|picture|image|avatar|portfolio|passport|ausweis|id[- ]?card)/i;
  const FILE_RESUME = /(resume|résumé|curriculum vitae|\bcv\b|lebenslauf|bewerbungsunterlagen|bewerbungsmappe|attach|upload|document|dokument|file)/i;
  const FILE_OTHER = /(zeugnis|anlage|anhang|nachweis|zertifikat|certificate|reference|diploma|transcript|arbeitszeugnis|hochschul)/i;
  const SEARCH_FIELD = /(?<![a-z0-9])(suche|suchen|search|suchbegriff|stichwort|keywords?)(?![a-z0-9])/i;

  function isSiteSearch(el) {
    const name = (el.getAttribute('name') || '').toLowerCase();
    const id = (el.getAttribute('id') || '').toLowerCase();
    if (name.includes('ksearch') || name.includes('search') || id === 'search' || id.includes('search')) return true;
    const placeholder = (el.getAttribute('placeholder') || '').trim();
    if (placeholder && SEARCH_FIELD.test(placeholder)) return true;
    return false;
  }

  /// Visible label text of a file input: the label the user can read, not the internal name.
  /// PVA TePla and similar CMS forms have swapped name/id (name="anschreiben" on the
  /// "Lebenslauf / Komplette Unterlagen" field), so the label wins when present.
  function fileLabelText(el) {
    const explicit = labelFor(el);
    const parts = [
      explicit ? textOf(explicit) : '',
      el.getAttribute('aria-label') || '',
      el.getAttribute('placeholder') || '',
      el.getAttribute('title') || '',
    ];
    return parts.map((part) => part.trim()).filter(Boolean).join(' ');
  }

  /// Upload field that should receive the CV PDF. Returns a score (0 = not a resume field).
  function resumeFileScore(field) {
    const label = fileLabelText(field.element);
    const accept = field.accept || '';
    if (accept && /(image|jpe?g|png|gif|webp|svg)/i.test(accept) && !/(pdf|doc|word|text|rtf|odt)/i.test(accept)) return 0;
    if (label) {
      if (FILE_COVER.test(label)) return 0;
      if (FILE_OTHER.test(label)) return 0;
      if (/(resume|résumé|curriculum vitae|\bcv\b|lebenslauf)/i.test(label)) return 3;
      if (/(komplette unterlagen|unterlagen|documents|bewerbungsunterlagen|bewerbungsmappe)/i.test(label)) return 2;
      if (/(upload|datei|file|attach|anhang)/i.test(label)) return 0;
      return 0;
    }
    const signature = field.signature || '';
    if (M.SKIP_LABEL.test(signature)) return 0;
    if (/(resume|résumé|curriculum vitae|\bcv\b|lebenslauf)/i.test(signature)) return 1;
    return 0;
  }

  /// Upload controls that can be filled: at most one resume field, picked by the best score.
  function pickResumeFileField(fields) {
    const candidates = fields.filter((field) => field.kind === 'file');
    if (candidates.length === 1) return candidates[0];
    let best = null;
    let bestScore = 0;
    for (const field of candidates) {
      const score = resumeFileScore(field);
      if (score > bestScore) {
        best = field;
        bestScore = score;
      }
    }
    return best;
  }

  function buildPlan(config) {
    const fieldPatterns = config?.fieldPatterns || {};
    const optionSynonyms = config?.optionSynonyms || {};
    const profile = config?.profile || {};

    const plan = [];
    const skipped = [];
    const fields = discoverFields();
    const resumeField = pickResumeFileField(fields);
    for (const field of fields) {
      if (isAlreadyFilled(field)) continue;
      const signature = field.signature || '';
      if (field.kind === 'file') {
        if (field !== resumeField) {
          skipped.push({ field, reason: 'not a resume' });
          continue;
        }
        if (!config?.resume?.available) {
          skipped.push({ field, reason: 'no resume' });
          continue;
        }
        plan.push({ field, action: 'file', value: config.resume.fileName || 'resume.pdf', source: 'resume' });
        continue;
      }
      if (!signature.trim()) {
        skipped.push({ field, reason: 'no label' });
        continue;
      }
      if (M.SKIP_LABEL.test(signature)) {
        skipped.push({ field, reason: 'sensitive' });
        continue;
      }

      if (M.DEMOGRAPHIC.test(signature)) {
        if (!config.declineSelfId) {
          skipped.push({ field, reason: 'demographic' });
          continue;
        }
        if (field.kind === 'select' || field.kind === 'radioGroup') {
          const decline = M.matchDeclineOption(field.options, optionSynonyms);
          if (decline) {
            plan.push({ field, action: 'choose', option: decline, value: 'decline', source: 'decline' });
          } else {
            skipped.push({ field, reason: 'demographic' });
          }
        } else {
          skipped.push({ field, reason: 'demographic' });
        }
        continue;
      }

      let value = null;
      let source = '';
      const concept = M.matchFieldKey(signature, fieldPatterns);
      if (concept) {
        const fact = (profile[concept] || '').trim();
        if (fact) {
          value = fact;
          source = concept;
        }
      }

      if (field.kind === 'checkbox') {
        if (value === null) {
          if (M.CONSENT.test(signature)) {
            plan.push({ field, action: 'check', value: 'true', source: 'consent' });
          } else {
            skipped.push({ field, reason: 'unmatched' });
          }
          continue;
        }
        if (M.isTruthy(value)) {
          plan.push({ field, action: 'check', value, source });
        } else if (M.isFalsy(value)) {
          skipped.push({ field, reason: 'false' });
        } else if (M.CONSENT.test(signature)) {
          plan.push({ field, action: 'check', value, source });
        } else {
          skipped.push({ field, reason: 'unmatched' });
        }
        continue;
      }

      if (value === null) {
        skipped.push({ field, reason: 'unmatched' });
        continue;
      }

      if (field.kind === 'select' || field.kind === 'radioGroup' || field.kind === 'combobox') {
        let chosen = null;
        if (field.kind !== 'combobox') {
          chosen = M.matchOption(field.options, value, optionSynonyms);
          if (!chosen && (M.isTruthy(value) || M.isFalsy(value))) {
            chosen = M.matchOption(field.options, M.isTruthy(value) ? 'yes' : 'no', optionSynonyms);
          }
          if (!chosen) {
            skipped.push({ field, reason: 'no option' });
            continue;
          }
        }
        plan.push({ field, action: 'choose', option: chosen, value, source });
        continue;
      }

      // Text and textarea controls.
      let text = value.replace(/\r\n/g, '\n');
      // Date fields and date-format hints ("TT.MM.JJJJ", "DD.MM.YYYY") accept only a date value;
      // ISO dates are converted to the format the field expects.
      if (field.type === 'date' || M.DATE_HINT.test(signature)) {
        const formatted = formatDateForField(text, signature, field);
        if (!formatted) {
          skipped.push({ field, reason: 'needs a date' });
          continue;
        }
        text = formatted;
      }
      if (field.type === 'number' || (field.kind === 'text' && M.NUMERIC_HINT.test(signature))) {
        const match = text.replace(/,/g, '').match(/\d+(\.\d+)?/);
        if (!match) {
          skipped.push({ field, reason: 'not a number' });
          continue;
        }
        text = match[0];
      }
      if (field.type === 'url') {
        if (!/^https?:\/\//i.test(text)) text = 'https://' + text;
      }
      const maxLength = field.element.getAttribute('maxlength');
      if (maxLength && Number(maxLength) > 0 && text.length > Number(maxLength)) {
        text = text.slice(0, Number(maxLength));
      }
      plan.push({ field, action: 'fill', value: text, source });
    }
    return { plan, skipped };
  }

  // ---------------------------------------------------------------- apply

  function setNativeValue(el, value) {
    const proto = Object.getPrototypeOf(el);
    const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
    if (setter) setter.call(el, value);
    else el.value = value;
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  }

  function snapshotElement(el) {
    if (!el || undoSnapshot.some((entry) => entry.el === el)) return;
    if (el.tagName.toLowerCase() === 'select') {
      undoSnapshot.push({ el, value: el.value });
    } else if (el.type === 'checkbox' || el.type === 'radio') {
      undoSnapshot.push({ el, checked: el.checked });
    } else {
      undoSnapshot.push({ el, value: el.value });
    }
  }

  function chooseOption(option) {
    const input = option.element;
    if (!input || input.tagName.toLowerCase() === 'option') return false;
    if (input.checked) return true;
    input.click();
    if (!input.checked) {
      const label = labelFor(input);
      if (label) label.click();
    }
    return Boolean(input.checked);
  }

  function collectVisibleOptions(doc) {
    const selector = [
      '[role="option"]',
      '[role="listbox"] li',
      '[data-automation-id="promptOption"]',
      '[data-automation-id*="menuItem"]',
      'ul[role="listbox"] > li',
      'li[role="option"]',
    ].join(', ');
    const seen = new Set();
    const result = [];
    for (const node of doc.querySelectorAll(selector)) {
      if (seen.has(node)) continue;
      seen.add(node);
      if (!isVisible(node)) continue;
      const label = textOf(node);
      if (!label) continue;
      result.push({
        label,
        value: node.getAttribute('data-value') || node.getAttribute('data-automation-id') || '',
        element: node,
      });
    }
    return result;
  }

  async function chooseComboboxOption(field, desired, optionSynonyms, declineMode) {
    const el = field.element;
    el.scrollIntoView({ block: 'center', behavior: 'instant' });
    el.click();
    await delay(200);
    let options = collectVisibleOptions(el.ownerDocument);
    if (options.length === 0) {
      await delay(300);
      options = collectVisibleOptions(el.ownerDocument);
    }
    if (options.length === 0) return false;
    const chosen = declineMode
      ? M.matchDeclineOption(options, optionSynonyms)
      : M.matchOption(options, desired, optionSynonyms) ||
        (M.isTruthy(desired) || M.isFalsy(desired)
          ? M.matchOption(options, M.isTruthy(desired) ? 'yes' : 'no', optionSynonyms)
          : null);
    if (!chosen) {
      el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
      return false;
    }
    chosen.element.click();
    await delay(120);
    return true;
  }

  async function applyPlan(plan, optionSynonyms) {
    let filled = 0;
    const failures = [];
    for (const item of plan) {
      const field = item.field;
      try {
        if (item.action === 'fill') {
          if (isAlreadyFilled(field)) continue;
          snapshotElement(field.element);
          setNativeValue(field.element, item.value);
          filled++;
          continue;
        }
        if (item.action === 'file') {
          if (isAlreadyFilled(field)) continue;
          const attached = await attachResume(field.element);
          if (attached) filled++;
          else failures.push(field);
          continue;
        }
        if (item.action === 'check') {
          if (field.element.checked) continue;
          snapshotElement(field.element);
          chooseOption(field.options?.[0] || { element: field.element });
          if (!field.element.checked) chooseOption({ element: field.element });
          if (field.element.checked) filled++;
          else failures.push(field);
          continue;
        }
        if (item.action === 'choose') {
          if (field.kind === 'select') {
            const option = item.option;
            snapshotElement(field.element);
            const setter = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value')?.set;
            if (setter) setter.call(field.element, option.value);
            else field.element.value = option.value;
            field.element.dispatchEvent(new Event('input', { bubbles: true }));
            field.element.dispatchEvent(new Event('change', { bubbles: true }));
            filled++;
            continue;
          }
          if (field.kind === 'radioGroup') {
            const option = item.option;
            snapshotElement(option.element);
            if (option.element.checked || chooseOption(option)) {
              filled++;
            } else {
              failures.push(field);
            }
            continue;
          }
          if (field.kind === 'combobox') {
            const ok = await chooseComboboxOption(
              field,
              item.value,
              optionSynonyms,
              item.source === 'decline'
            );
            if (ok) filled++;
            else failures.push(field);
            continue;
          }
        }
      } catch {
        failures.push(field);
      }
    }
    return { filled, failures };
  }

  // ---------------------------------------------------------------- flow

  async function loadSettings() {
    const stored = await chrome.storage.sync.get(DEFAULTS);
    // One-time migration: older installs defaulted to click-to-fill.
    const modeOnly = await chrome.storage.sync.get(['autofillTriggerMode']);
    if (modeOnly.autofillTriggerMode !== 'auto-default') {
      try {
        await chrome.storage.sync.set({
          structuredAutofillTrigger: 'auto',
          autofillEnabled: true,
          autofillTriggerMode: 'auto-default',
        });
      } catch {
        // Ignore storage failures; defaults still apply.
      }
      settings = { ...DEFAULTS, ...stored, structuredAutofillTrigger: 'auto', autofillEnabled: true };
      return;
    }
    settings = { ...DEFAULTS, ...stored };
  }

  async function requestConfig(force = false) {
    if (!force && configCache && Date.now() - configFetchedAt < 60000) return configCache;
    const config = await sendMessage({ type: 'aj_config' });
    configCache = config;
    configFetchedAt = Date.now();
    return config;
  }

  async function runFill(forceConfig) {
    if (filling) return;
    filling = true;
    try {
      const config = await requestConfig(forceConfig);
      const { plan } = buildPlan(config);
      lastPlan = plan;
      if (plan.length === 0) return;
      undoSnapshot = [];
      await applyPlan(plan, config.optionSynonyms || {});
      renderStatusDock();
    } catch {
      undoSnapshot = [];
    } finally {
      filling = false;
    }
  }

  async function triggerAutoFill() {
    if (!settings.autofillEnabled || settings.structuredAutofillTrigger === 'off') return;
    if (document.querySelectorAll('input[type="password"]').length > 0 && discoverFields().length === 0) {
      return;
    }
    let config;
    try {
      config = await requestConfig();
    } catch {
      return;
    }
    const { plan } = buildPlan(config);
    lastPlan = plan;
    const total = plan.length;
    if (total === 0) return;
    if (settings.structuredAutofillTrigger === 'auto' && autoFilledUrl !== location.href) {
      autoFilledUrl = location.href;
      setTimeout(() => void runFill(false), 600);
    }
  }

  function scheduleRefresh(delayMs = 700) {
    if (refreshTimer) clearTimeout(refreshTimer);
    refreshTimer = setTimeout(() => {
      refreshTimer = null;
      if (location.href !== lastUrl) {
        lastUrl = location.href;
        autoFilledUrl = '';
        undoSnapshot = [];
        lastPlan = [];
        dockRequestedByChild = false;
      }
      void renderAiIcons();
      void triggerAutoFill();
      renderStatusDock();
    }, delayMs);
  }

  let lastUrl = location.href;

  function observe() {
    const observer = new MutationObserver(() => scheduleRefresh());
    observer.observe(document.documentElement, { childList: true, subtree: true });
    setTimeout(() => observer.disconnect(), 60000);
  }

  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== 'sync') return;
    if (changes.autofillEnabled || changes.structuredAutofillTrigger || changes.aiDraftEnabled) {
      void loadSettings().then(() => scheduleRefresh(100));
    }
  });

  window.addEventListener('scroll', positionAiIcons, true);
  window.addEventListener('resize', positionAiIcons);

  async function init() {
    try {
      await loadSettings();
    } catch {
      // Keep defaults when storage is unavailable.
    }
    void renderAiIcons();
    void triggerAutoFill();
    renderStatusDock();
    observe();
    if (window.top === window) {
      probeChildFrames();
      setTimeout(probeChildFrames, 1500);
    }
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', () => void init(), { once: true });
  } else {
    void init();
  }
})();
