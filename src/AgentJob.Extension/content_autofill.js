// AI draft overlay: when a free-text application question is focused, shows a "Draft" chip.
// Drafts are written by the AgentJob API (streamed is not required: the panel shows a spinner),
// then reviewed by the user. Nothing is inserted into the field until the user clicks Insert.
(() => {
  if (globalThis.__ajDraftLoaded) return;
  globalThis.__ajDraftLoaded = true;
  if (window.top !== window) return;

  const DEFAULTS = { aiDraftEnabled: true, autofillDefaultLength: 250 };
  const LENGTHS = [120, 250, 500];
  const REFINEMENTS = [
    { label: 'More concise', twist: 'Make it more concise without losing the key point.' },
    { label: 'More specific', twist: 'Add a concrete example or detail from my real experience.' },
    { label: 'Warmer tone', twist: 'Use a warmer, more enthusiastic tone.' },
  ];

  let settings = { ...DEFAULTS };
  let activeField = null;
  let activeQuestion = '';
  let activeRefinements = [];
  let activeLength = DEFAULTS.autofillDefaultLength;
  let chipHost = null;
  let panelHost = null;
  let busy = false;

  function sendMessage(message) {
    return new Promise((resolve, reject) => {
      chrome.runtime.sendMessage(message, (response) => {
        const error = chrome.runtime.lastError;
        if (error) {
          reject(new Error(error.message || 'Extension messaging failed.'));
          return;
        }
        if (!response) {
          reject(new Error('No response from the agent-job extension worker.'));
          return;
        }
        if (!response.ok) {
          reject(new Error(response.error || 'Request failed.'));
          return;
        }
        resolve(response.data);
      });
    });
  }

  function textOf(node) {
    if (!node) return '';
    return (node.innerText || node.textContent || '').replace(/\s+/g, ' ').trim();
  }

  function labelOf(el) {
    const doc = el.ownerDocument;
    const parts = [];
    if (el.id) {
      const escaped = typeof CSS !== 'undefined' && CSS.escape ? CSS.escape(el.id) : el.id.replace(/"/g, '\\"');
      const explicit = doc.querySelector(`label[for="${escaped}"]`);
      if (explicit) parts.push(textOf(explicit));
    }
    const wrapping = el.closest('label');
    if (wrapping) parts.push(textOf(wrapping));
    const labelledBy = el.getAttribute('aria-labelledby');
    if (labelledBy) {
      for (const id of labelledBy.split(/\s+/)) {
        const node = doc.getElementById(id);
        if (node) parts.push(textOf(node));
      }
    }
    parts.push(el.getAttribute('aria-label') || '');
    parts.push(el.getAttribute('placeholder') || '');
    return parts.map((part) => part.trim()).filter(Boolean);
  }

  function isEligible(el) {
    if (!el || !(el instanceof HTMLElement)) return false;
    if (el.closest('#autojob-autofill-pill, #autojob-autodraft-chip, #autojob-autodraft-panel')) return false;
    const tag = el.tagName.toLowerCase();
    if (tag === 'textarea') {
      const labels = labelOf(el);
      // Long-answer boxes (cover letter, message, motivation) are draftable even without a question mark.
      return labels.some((label) => label.length >= 3);
    }
    if (tag === 'input') {
      const type = (el.getAttribute('type') || 'text').toLowerCase();
      if (!['text', 'search'].includes(type)) return false;
      const labels = labelOf(el);
      return labels.some((label) => /[?？]\s*$/.test(label));
    }
    return false;
  }

  function questionFor(el) {
    const labels = labelOf(el);
    const question = labels.find((label) => /[?？]/.test(label));
    return (question || labels[0] || 'Application question').slice(0, 500);
  }

  function pageContext() {
    const meta = document.querySelector('meta[property="og:site_name"]');
    const company = (meta?.getAttribute('content') || location.hostname.replace(/^www\./, '')).trim();
    const title = (document.title || '').replace(/\s*[|\-–—·]\s*[^|\-–—·]+$/, '').trim();
    let description = '';
    const nodes = document.querySelectorAll(
      'main, article, [class*="job-description"], [class*="jobDescription"], [id*="job-description"], [class*="description"], [data-automation-id="jobPostingDescription"]'
    );
    for (const node of nodes) {
      const text = textOf(node);
      if (text.length > description.length) description = text;
    }
    if (!description) description = textOf(document.body);
    return { company, position: title, description: description.slice(0, 5000) };
  }

  function setNativeValue(el, value) {
    const proto = Object.getPrototypeOf(el);
    const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
    if (setter) setter.call(el, value);
    else el.value = value;
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  }

  // ---------------------------------------------------------------- chip

  function ensureChip() {
    if (chipHost && chipHost.isConnected) return;
    const host = document.createElement('div');
    host.id = 'autojob-autodraft-chip';
    host.style.cssText = 'all: initial; position: fixed; z-index: 2147483646;';
    const shadow = host.attachShadow({ mode: 'open' });
    shadow.innerHTML = `
      <style>
        :host { all: initial; }
        button {
          font: 600 12px/1 system-ui, -apple-system, "Segoe UI", sans-serif;
          cursor: pointer; border: 0; border-radius: 999px; padding: 6px 11px;
          background: #111827; color: #fff; box-shadow: 0 4px 12px rgba(0,0,0,.22);
        }
        button:hover { background: #1f6feb; }
      </style>
      <button type="button">✦ Draft with agent-job</button>`;
    shadow.querySelector('button').addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      openPanel();
    });
    document.documentElement.appendChild(host);
    chipHost = host;
  }

  function positionChip() {
    if (!chipHost || !activeField || !activeField.isConnected) {
      hideChip();
      return;
    }
    const rect = activeField.getBoundingClientRect();
    if (rect.width === 0 && rect.height === 0) {
      hideChip();
      return;
    }
    chipHost.style.display = '';
    const top = Math.min(window.innerHeight - 40, Math.max(8, rect.bottom - 34));
    const right = Math.min(window.innerWidth - 170, rect.right + 8);
    chipHost.style.left = `${Math.max(8, right - 148)}px`;
    chipHost.style.top = `${top}px`;
  }

  function showChip() {
    ensureChip();
    positionChip();
  }

  function hideChip() {
    if (chipHost) chipHost.style.display = 'none';
  }

  // ---------------------------------------------------------------- panel

  function closePanel() {
    if (panelHost) {
      panelHost.remove();
      panelHost = null;
    }
  }

  function positionPanel() {
    if (!panelHost || !activeField || !activeField.isConnected) return;
    const rect = activeField.getBoundingClientRect();
    const width = 400;
    const left = Math.max(8, Math.min(window.innerWidth - width - 8, rect.left));
    panelHost.style.width = `${width}px`;
    panelHost.style.left = `${left}px`;
    const below = rect.bottom + 8;
    panelHost.style.top = `${Math.min(window.innerHeight - 120, Math.max(8, below))}px`;
  }

  function panelMarkup() {
    return `
      <style>
        :host { all: initial; }
        .panel {
          font: 13px/1.45 system-ui, -apple-system, "Segoe UI", sans-serif;
          color: #e8eef5; background: #10161d; border: 1px solid #263343;
          border-radius: 12px; padding: 12px; box-shadow: 0 12px 32px rgba(0,0,0,.35);
        }
        .head { display: flex; align-items: center; justify-content: space-between; gap: 8px; margin-bottom: 6px; }
        .title { font-weight: 700; font-size: 13px; }
        .close { background: transparent; border: 0; color: #93a4b5; font-size: 18px; line-height: 1; cursor: pointer; padding: 0 2px; }
        .question { color: #93a4b5; font-size: 12px; margin-bottom: 8px; max-height: 42px; overflow: hidden; }
        .row { display: flex; align-items: center; gap: 6px; margin-bottom: 8px; flex-wrap: wrap; }
        .label { color: #7f92a5; font-size: 11px; margin-right: 2px; }
        .chip {
          font: 500 11px/1 inherit; cursor: pointer; border: 1px solid #2c3a4a; border-radius: 999px;
          padding: 5px 9px; background: #18212b; color: #cfe0f0;
        }
        .chip.on { background: #1f6feb; border-color: #1f6feb; color: #fff; }
        textarea {
          width: 100%; box-sizing: border-box; min-height: 110px; resize: vertical;
          background: #0c1218; color: #e8eef5; border: 1px solid #263343; border-radius: 8px;
          padding: 8px; font: inherit; line-height: 1.45;
        }
        .actions { display: flex; gap: 6px; margin-top: 8px; flex-wrap: wrap; }
        .actions button {
          font: 600 12px/1 inherit; cursor: pointer; border: 0; border-radius: 8px; padding: 8px 11px;
          background: #24303d; color: #cfe0f0;
        }
        .actions button.primary { background: #1f6feb; color: #fff; }
        .actions button:disabled { opacity: .6; cursor: default; }
        .status { margin-top: 8px; font-size: 11px; color: #93a4b5; min-height: 14px; }
        .status.err { color: #ff9a9a; }
        .status.ok { color: #66d19e; }
      </style>
      <div class="panel" role="dialog" aria-label="agent-job draft">
        <div class="head">
          <span class="title">✦ Draft with agent-job</span>
          <button class="close" type="button" aria-label="Close">×</button>
        </div>
        <div class="question"></div>
        <div class="row lengths"><span class="label">Length</span></div>
        <div class="row refines"><span class="label">Refine</span></div>
        <textarea spellcheck="false" placeholder="Drafting…"></textarea>
        <div class="actions">
          <button class="insert primary" type="button">Insert</button>
          <button class="regen" type="button">Regenerate</button>
          <button class="copy" type="button">Copy</button>
        </div>
        <div class="status"></div>
      </div>`;
  }

  function openPanel() {
    if (!activeField) return;
    closePanel();
    hideChip();
    ensureChip();
    // Keep the chip host harmless while the panel is open.
    chipHost.style.display = 'none';

    const host = document.createElement('div');
    host.id = 'autojob-autodraft-panel';
    host.style.cssText = 'all: initial; position: fixed; z-index: 2147483647;';
    const shadow = host.attachShadow({ mode: 'open' });
    shadow.innerHTML = panelMarkup();
    document.documentElement.appendChild(host);
    panelHost = host;

    const questionEl = shadow.querySelector('.question');
    const textarea = shadow.querySelector('textarea');
    const statusEl = shadow.querySelector('.status');
    const lengthsRow = shadow.querySelector('.lengths');
    const refinesRow = shadow.querySelector('.refines');
    const insertBtn = shadow.querySelector('.insert');
    const regenBtn = shadow.querySelector('.regen');
    const copyBtn = shadow.querySelector('.copy');

    questionEl.textContent = activeQuestion;
    textarea.value = '';
    positionPanel();

    function setStatus(text, kind = '') {
      statusEl.textContent = text;
      statusEl.className = 'status' + (kind ? ' ' + kind : '');
    }

    function renderLengths() {
      for (const button of lengthsRow.querySelectorAll('button')) button.remove();
      for (const length of LENGTHS) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'chip' + (activeLength === length ? ' on' : '');
        button.textContent = String(length);
        button.addEventListener('click', () => {
          activeLength = length;
          renderLengths();
          void draft();
        });
        lengthsRow.appendChild(button);
      }
    }

    function renderRefinements() {
      for (const button of refinesRow.querySelectorAll('button')) button.remove();
      for (const refinement of REFINEMENTS) {
        const button = document.createElement('button');
        button.type = 'button';
        const active = activeRefinements.includes(refinement.twist);
        button.className = 'chip' + (active ? ' on' : '');
        button.textContent = refinement.label;
        button.addEventListener('click', () => {
          if (activeRefinements.includes(refinement.twist)) {
            activeRefinements = activeRefinements.filter((item) => item !== refinement.twist);
          } else {
            activeRefinements = [...activeRefinements, refinement.twist];
          }
          renderRefinements();
          void draft();
        });
        refinesRow.appendChild(button);
      }
    }

    async function draft() {
      if (busy) return;
      busy = true;
      insertBtn.disabled = true;
      regenBtn.disabled = true;
      textarea.value = '';
      textarea.placeholder = 'Drafting…';
      setStatus('Writing a draft from your profile and CV…');
      try {
        const context = pageContext();
        const coverLetter = /(cover letter|covering letter|letter of motivation|motivation letter|anschreiben|motivationsschreiben|motivatiebrief|sollicitatiebrief)/i.test(
          activeQuestion
        );
        const response = await sendMessage({
          type: 'aj_draft',
          payload: {
            question: activeQuestion,
            company: context.company,
            position: context.position,
            description: context.description,
            maxChars: coverLetter ? 3000 : activeLength,
            refinements: activeRefinements,
            kind: coverLetter ? 'coverLetter' : 'field',
          },
        });
        const answer = (response?.answer || '').trim();
        textarea.value = answer;
        textarea.placeholder = 'Draft answer';
        if (answer) {
          setStatus('Review and edit, then click Insert.', 'ok');
          insertBtn.disabled = false;
        } else {
          setStatus('The assistant returned an empty draft. Try Regenerate.', 'err');
        }
        regenBtn.disabled = false;
      } catch (error) {
        textarea.placeholder = 'Draft answer';
        setStatus(error?.message || 'Draft failed.', 'err');
        regenBtn.disabled = false;
      } finally {
        busy = false;
      }
    }

    shadow.querySelector('.close').addEventListener('click', () => closePanel());
    insertBtn.addEventListener('click', () => {
      if (!activeField || !activeField.isConnected) {
        setStatus('The field is no longer on the page.', 'err');
        return;
      }
      const answer = textarea.value.trim();
      if (!answer) {
        setStatus('Draft is empty.', 'err');
        return;
      }
      setNativeValue(activeField, answer);
      closePanel();
    });
    regenBtn.addEventListener('click', () => void draft());
    copyBtn.addEventListener('click', async () => {
      const answer = textarea.value.trim();
      if (!answer) return;
      try {
        await navigator.clipboard.writeText(answer);
        setStatus('Copied.', 'ok');
      } catch {
        setStatus('Copy failed; select the text manually.', 'err');
      }
    });
    renderLengths();
    renderRefinements();
    void draft();
  }

  // ---------------------------------------------------------------- events

  document.addEventListener('focusin', (event) => {
    if (!settings.aiDraftEnabled) return;
    const target = event.target;
    if (!isEligible(target)) {
      if (panelHost && target !== panelHost) hideChip();
      return;
    }
    if (busy) return;
    activeField = target;
    activeQuestion = questionFor(target);
    activeRefinements = [];
    activeLength = Number(settings.autofillDefaultLength) || DEFAULTS.autofillDefaultLength;
    showChip();
  });

  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') closePanel();
  });

  document.addEventListener('mousedown', (event) => {
    if (!panelHost) return;
    const path = event.composedPath();
    if (panelHost && path.includes(panelHost)) return;
    if (chipHost && path.includes(chipHost)) return;
    closePanel();
  });

  window.addEventListener('scroll', () => {
    positionChip();
    positionPanel();
  }, { passive: true });
  window.addEventListener('resize', () => {
    positionChip();
    positionPanel();
  }, { passive: true });

  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== 'sync') return;
    if (changes.aiDraftEnabled) settings.aiDraftEnabled = Boolean(changes.aiDraftEnabled.newValue);
    if (changes.autofillDefaultLength) settings.autofillDefaultLength = Number(changes.autofillDefaultLength.newValue) || DEFAULTS.autofillDefaultLength;
  });

  void chrome.storage.sync
    .get(DEFAULTS)
    .then((stored) => {
      settings = { ...DEFAULTS, ...stored };
    })
    .catch(() => {});
})();
