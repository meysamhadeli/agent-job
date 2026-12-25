namespace AgentJob.Api.Features.Applications;

/// <summary>
/// Generic DOM readers. They use labels, accessibility attributes and form structure that
/// apply to any website instead of selectors tied to one site.
/// </summary>
public static class BrowserScripts
{
    public const string ReadPage = """
        (prefix) => {
          prefix = prefix || '';
          const clean = (value) => String(value || '').replace(/\s+/g, ' ').trim();
          const isVisible = (el) => {
            if (!el) return false;
            const style = window.getComputedStyle(el);
            if (!style || style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
          };
          const textOf = (el) => clean(el.innerText || el.textContent || el.value || el.getAttribute?.('aria-label') || el.getAttribute?.('title') || '');
          const labelFor = (el) => {
            const parts = [];
            const aria = el.getAttribute('aria-label'); if (aria) parts.push(aria);
            const labelledby = el.getAttribute('aria-labelledby');
            if (labelledby) for (const id of labelledby.split(/\s+/)) {
              const ref = document.getElementById(id); if (ref) parts.push(textOf(ref));
            }
            if (el.id) {
              try {
                const lbl = document.querySelector('label[for="' + CSS.escape(el.id) + '"]');
                if (lbl) parts.push(textOf(lbl));
              } catch {}
            }
            const wrapping = el.closest('label'); if (wrapping) parts.push(textOf(wrapping));
            let prev = el.previousElementSibling;
            for (let i = 0; prev && i < 2; i++, prev = prev.previousElementSibling) {
              if (['LABEL', 'SPAN', 'P', 'DIV', 'LEGEND', 'STRONG'].includes(prev.tagName)) parts.push(textOf(prev));
            }
            const fieldset = el.closest('fieldset');
            if (fieldset) { const legend = fieldset.querySelector('legend'); if (legend) parts.push(textOf(legend)); }
            const parent = el.parentElement;
            if (parent && parent.children.length <= 3) {
              const direct = [...parent.childNodes].filter((node) => node.nodeType === 3).map((node) => node.textContent).join(' ');
              if (clean(direct)) parts.push(direct);
            }
            for (const attr of ['placeholder', 'name', 'id', 'autocomplete', 'data-testid', 'title', 'data-automation-id', 'data-field-path']) {
              const value = el.getAttribute(attr); if (value) parts.push(value);
            }
            return clean(parts.filter(Boolean).join(' | '));
          };
          // Reads the browser's own validation state: aria-invalid / native validity plus the
          // visible error message rendered next to the field. The error is only taken from a
          // wrapper that holds this field alone, so another field's message is never borrowed.
          const fieldError = (el) => {
            let invalid = el.getAttribute('aria-invalid') === 'true';
            if (!invalid && el.willValidate) {
              try { invalid = !el.checkValidity(); } catch { invalid = false; }
            }
            let error = '';
            if (invalid) {
              let box = el.parentElement;
              for (let depth = 0; box && depth < 5 && !error; depth++, box = box.parentElement) {
                if (box === document.body || box === document.documentElement) break;
                const others = [...box.querySelectorAll('input, select, textarea')].filter((control) => control !== el && control.type !== 'hidden');
                if (others.length > 0) break; // the wrapper now groups other fields
                const messages = [...box.querySelectorAll('[class*="error"], [role="alert"], [class*="invalid"], [class*="validation"], [class*="message"]')]
                  .filter((node) => node !== el && isVisible(node) && !node.contains(el))
                  .map((node) => clean(node.innerText || node.textContent || ''))
                  .filter((text) => text.length > 3 && text.length < 240);
                if (messages.length > 0) error = messages.find((text) => !/^(required|erforderlich|obligatoire)\*?$/i.test(text)) || messages[0];
              }
            }
            return { invalid, error: error.slice(0, 240) };
          };

          const bodyText = clean(document.body ? document.body.innerText : '').slice(0, 30000);
          const pageTitle = clean(document.title || '');
          const frames = [...document.querySelectorAll('iframe')].filter(isVisible).map((frame) =>
            [frame.getAttribute('src') || '', frame.getAttribute('title') || '', frame.getAttribute('id') || ''].join(' ')
          ).filter(Boolean);
          const captchaWidget = [...document.querySelectorAll(
            'iframe[src*="recaptcha"], iframe[src*="hcaptcha"], iframe[src*="turnstile"], iframe[src*="captcha"], iframe[src*="challenge"],' +
            'iframe[title*="captcha" i], iframe[title*="challenge" i], .g-recaptcha, .h-captcha, .cf-turnstile, .frc-captcha, .altcha, [data-sitekey],' +
            '#challenge-form, #challenge-running, #challenge-stage'
          )].some(isVisible);
          const hasPassword = [...document.querySelectorAll('input[type="password"]')].some(isVisible);
          const challengeTitle =
            /^(?:just a moment[.!…]*|additional verification required|attention required!?\s*\|\s*cloudflare)$/i.test(pageTitle) ||
            /^(?:additional verification required|verify you are human(?: by completing the action below)?[.!]?|verifying you are human[.!…]*|performing security verification[.!…]*|checking your browser(?: before accessing [^\n]+)?[.!…]*)\s*$/im.test(bodyText.slice(0, 12000)) ||
            /this page is displayed while the website verifies you are not a bot/i.test(bodyText);
          const ipBlocked =
            /^(?:your ip (?:address |range )?(?:has been |is )?(?:temporarily )?blocked\.?|ip (?:address |range )?(?:has been |is )?(?:temporarily )?blocked\.?)/im.test(bodyText.slice(0, 12000));
          const captchaSuspected =
            captchaWidget ||
            frames.some((frame) => /(captcha|recaptcha|hcaptcha|turnstile|challenge)/i.test(frame)) ||
            /(complete the captcha|are you a robot|confirm you are not a robot|please verify you are human|verify (that )?you are (a )?human by|performing security verification|checking your browser before accessing)/i.test(bodyText) ||
            (challengeTitle && /(?:\bCloudflare\b|\b(?:Your )?Ray ID\b)/i.test(bodyText)) ||
            ipBlocked;
          // Self-solving / invisible captcha widgets (FriendlyCaptcha, Altcha, invisible Turnstile).
          // They mount and solve on their own; waiting for the solution avoids clicking submit
          // while the widget is still running.
          const autoCaptchaRoots = [...document.querySelectorAll(
            '.frc-container, [class*="frc-container"], altcha-widget, .altcha, .cf-turnstile'
          )].filter(isVisible);
          const autoCaptchaPresent = autoCaptchaRoots.length > 0;
          const autoCaptchaSolved = autoCaptchaPresent && (
            document.querySelector('.frc-container.frc-success') !== null ||
            [...document.querySelectorAll('input[name="frc-captcha-solution"]')].some((input) => {
              const value = input.value || '';
              return value.length > 0 && !value.startsWith('.');
            }) ||
            [...document.querySelectorAll('input[name="cf-turnstile-response"]')].some((input) => (input.value || '').length > 20)
          );
          const loginSuspected = /(sign in to (apply|continue)|log in to (apply|continue)|create (an )?account to (apply|continue)|already have an account|forgot (your )?password|anmelden|registrieren|konto erstellen|passwort vergessen|se connecter|créer un compte|mot de passe oublié|iniciar sesión|crear una cuenta|accedi|registrati|密碼|ログイン)/i.test(bodyText);
          const successSuspected = /(thank you for (applying|your application)|application (has been |was )?(submitted|sent|received)|we (have )?received your application|successfully (applied|submitted)|your application is complete|bewerbung (wurde )?(erfolgreich )?(abgeschickt|gesendet|eingegangen)|vielen dank für ihre bewerbung|application complete)/i.test(bodyText);
          const alreadyApplied = /(you (have )?already applied|already submitted (your|an) application|application already (sent|submitted)|bereits beworben)/i.test(bodyText);

          const fields = [];
          const radioGroups = new Map();
          let index = 0;
          const candidates = document.querySelectorAll('input, textarea, select, [contenteditable="true"], [role="textbox"], [role="combobox"]');
          for (const el of candidates) {
            const tag = el.tagName.toLowerCase();
            let type = tag === 'input' ? (el.getAttribute('type') || 'text').toLowerCase()
              : tag === 'textarea' ? 'textarea'
              : tag === 'select' ? 'select' : 'contenteditable';
            const customComboHost = tag === 'select' && !isVisible(el) && el.parentElement &&
              [...el.parentElement.children].some((sibling) => sibling !== el &&
                (sibling.getAttribute('role') === 'combobox' || /chosen|select2|combo/i.test(String(sibling.className || ''))));
            const isFile = type === 'file';
            if (el.getAttribute('role') === 'combobox') {
              if (tag !== 'input' && el.querySelector('input:not([type="hidden"]), textarea')) continue;
              type = 'combobox';
            } else if (tag === 'input' && el.closest('[role="combobox"]')) {
              type = 'combobox';
            }
            if (['hidden', 'submit', 'button', 'image', 'reset', 'search'].includes(type)) continue;
            if (!isVisible(el) && !isFile && !customComboHost) continue;
            if (el.disabled || el.readOnly) continue;
            if (el.closest('[aria-hidden="true"]')) continue;
            if (el.getAttribute('role') === 'searchbox' || el.closest('[role="search"]')) continue;
            if (el.closest('.chosen-container, .select2-container, .chosen-search, .select2-search')) continue;
            if (el.closest('[role="combobox"]') && el.getAttribute('role') !== 'combobox') continue;
            if (el.closest('nav') && !el.closest('form')) continue;

            const label = labelFor(el);
            const required = Boolean(el.required) || el.getAttribute('aria-required') === 'true' || /(?:^|\s)\*(?:\s|$)/.test(label) ||
              /(?:^|\s)\*\s*\|/.test(label) ||
              /\(\s*(erforderlich|required|obligatoire|obligatorio|obbligatorio)\s*\)/i.test(label);

            if (type === 'radio') {
              const name = el.getAttribute('name') || '';
              const fieldset = el.closest('fieldset');
              const legend = fieldset ? textOf(fieldset.querySelector('legend')) : '';
              const groupLabel = legend || el.closest('[role="radiogroup"]')?.getAttribute('aria-label') || label;
              const mapKey = name ? 'name:' + name : 'label:' + groupLabel;
              let group = radioGroups.get(mapKey);
              if (!group) {
                group = {
                  key: prefix + 'f' + (index++),
                  label: clean(groupLabel || label),
                  type: 'radio',
                  name,
                  autocomplete: '',
                  required: false,
                  value: '',
                  checked: false,
                  invalid: false,
                  error: '',
                  options: [],
                };
                radioGroups.set(mapKey, group);
              }
              group.required = group.required || required;
              const groupError = fieldError(el);
              if (groupError.invalid || groupError.error) {
                group.invalid = true;
                if (!group.error) group.error = groupError.error;
              }
              const optionIndex = group.options.length;
              el.setAttribute('data-autojob-field', group.key);
              el.setAttribute('data-autojob-option', String(optionIndex));
              const optionLabel = clean(textOf(el.closest('label')) || el.value || label);
              group.options.push({ value: el.value || optionLabel, label: optionLabel, index: optionIndex });
              if (el.checked) group.checked = true;
              continue;
            }

            const key = prefix + 'f' + (index++);
            el.setAttribute('data-autojob-field', key);
            let options = [];
            if (tag === 'select' || customComboHost) {
              type = 'select';
              options = [...el.options]
                .filter((option) => !option.disabled || option.value)
                .map((option) => ({ value: option.value || '', label: clean(option.textContent), index: option.index }));
            }
            fields.push({
              key,
              label,
              type,
              name: el.getAttribute('name') || '',
              autocomplete: el.getAttribute('autocomplete') || '',
              required,
              value: typeof el.value === 'string' ? el.value : '',
              checked: Boolean(el.checked),
              ...fieldError(el),
              options,
            });
          }
          for (const group of radioGroups.values()) fields.push(group);

          const controls = [];
          let controlIndex = 0;
          for (const el of document.querySelectorAll('button, a, input[type="submit"], input[type="button"], [role="button"], [role="link"]')) {
            if (!isVisible(el)) continue;
            const text = clean(el.innerText || el.value || el.getAttribute('aria-label') || el.getAttribute('title') || '');
            if (!text) continue;
            const key = prefix + 'c' + (controlIndex++);
            el.setAttribute('data-autojob-control', key);
            const tag = el.tagName.toLowerCase();
            controls.push({
              key,
              text: text.slice(0, 200),
              kind: tag === 'a' || el.getAttribute('role') === 'link' ? 'link' : 'button',
              type: tag === 'input'
                ? (el.getAttribute('type') || '').toLowerCase()
                : (tag === 'button' ? (el.getAttribute('type') || 'submit').toLowerCase() : ''),
              disabled: Boolean(el.disabled) || el.getAttribute('aria-disabled') === 'true',
              href: tag === 'a' ? (el.href || '') : '',
            });
          }

          return JSON.stringify({
            url: location.href,
            title: document.title || '',
            bodyText,
            hasPassword,
            captchaSuspected,
            autoCaptchaPending: autoCaptchaPresent && !autoCaptchaSolved,
            autoCaptchaSolved,
            loginSuspected,
            successSuspected,
            alreadyApplied,
            fields,
            controls,
          });
        }
        """;

    /// <summary>
    /// Waits for a self-solving captcha widget (FriendlyCaptcha, Altcha, invisible Turnstile)
    /// to mount and finish. Gives up early when no widget shows up.
    /// </summary>
    public const string WaitForAutoCaptcha = """
        async (timeoutMs) => {
          const isVisible = (el) => {
            if (!el) return false;
            const style = window.getComputedStyle(el);
            if (!style || style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
          };
          const probe = () => {
            const roots = [...document.querySelectorAll(
              '.frc-container, [class*="frc-container"], altcha-widget, .altcha, .cf-turnstile'
            )].filter(isVisible);
            if (roots.length === 0) return { present: false, solved: false };
            const solved =
              document.querySelector('.frc-container.frc-success') !== null ||
              [...document.querySelectorAll('input[name="frc-captcha-solution"]')].some((input) => {
                const value = input.value || '';
                return value.length > 0 && !value.startsWith('.');
              }) ||
              [...document.querySelectorAll('input[name="cf-turnstile-response"]')].some((input) => (input.value || '').length > 20);
            return { present: true, solved };
          };
          const started = Date.now();
          const appearWindow = Math.min(timeoutMs, 2500);
          let state = probe();
          let clicked = false;
          let lastText = '';
          const stages = [];
          const describe = () => {
            const root = [...document.querySelectorAll('.frc-container, [class*="frc-container"], altcha-widget, .altcha, .cf-turnstile')][0];
            if (!root) return '';
            return (String(root.className || '') + ' | ' + String(root.innerText || '').replace(/\s+/g, ' ').trim()).slice(0, 140);
          };
          while (Date.now() - started < timeoutMs) {
            if (state.present && state.solved) break;
            if (!state.present && Date.now() - started > appearWindow) break;
            if (state.present && !clicked && !state.solved) {
              const button = [...document.querySelectorAll('.frc-container .frc-button, button.frc-button, .altcha button[type="submit"], .altcha-button')]
                .filter(isVisible)
                .find((el) => !el.disabled);
              if (button) { button.click(); clicked = true; }
            }
            const text = describe();
            if (text !== lastText) { stages.push({ t: Date.now() - started, text }); lastText = text; }
            await new Promise((resolve) => setTimeout(resolve, 400));
            state = probe();
          }
          return JSON.stringify({ present: state.present, solved: state.present && state.solved, waitedMs: Date.now() - started, stages: stages.slice(0, 12) });
        }
        """;

    public const string ClickControl = """
        (key) => {
          const el = document.querySelector('[data-autojob-control="' + key + '"]');
          if (!el) return false;
          el.scrollIntoView({ block: 'center', inline: 'center' });
          el.click();
          return true;
        }
        """;

    public const string FillFieldValue = """
        ({ key, value }) => {
          const el = document.querySelector('[data-autojob-field="' + key + '"]');
          if (!el) return false;
          el.focus?.();
          const tag = el.tagName.toLowerCase();
          if (el.getAttribute('contenteditable') === 'true') {
            el.textContent = value;
          } else {
            const proto = tag === 'textarea' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
            const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
            if (setter) setter.call(el, value); else el.value = value;
          }
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          el.dispatchEvent(new Event('blur', { bubbles: true }));
          if (el.getAttribute('contenteditable') === 'true') return true;
          return String(el.value || '').length > 0;
        }
        """;

    /// <summary>
    /// Writes many fields in one synchronous pass. Used because server-rendered sites
    /// (Wicket, JSF, ...) replace the form body after AJAX validation; a batch write finishes
    /// before any re-render can wipe the values set earlier in the same pass.
    /// Returns how many fields were written successfully.
    /// </summary>
    public const string FillFieldsBatch = """
        (fills) => {
          let ok = 0;
          const fire = (el) => {
            el.dispatchEvent(new Event('input', { bubbles: true }));
            el.dispatchEvent(new Event('change', { bubbles: true }));
            el.dispatchEvent(new Event('blur', { bubbles: true }));
          };
          for (const fill of fills) {
            try {
              const el = document.querySelector('[data-autojob-field="' + fill.key + '"]');
              if (!el) continue;
              if (fill.kind === 'select') {
                if (el.tagName.toLowerCase() !== 'select') continue;
                const index = Number(fill.optionIndex);
                if (!Number.isFinite(index) || index < 0 || index >= el.options.length) continue;
                el.selectedIndex = index;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
                try {
                  if (window.jQuery) {
                    window.jQuery(el).trigger('change');
                    window.jQuery(el).trigger('chosen:updated');
                    window.jQuery(el).trigger('select2:select');
                  }
                } catch {}
                if (el.selectedIndex === index) ok++;
                continue;
              }
              if (fill.kind === 'checkbox' || fill.kind === 'boolean') {
                const want = Boolean(fill.check);
                if (Boolean(el.checked) !== want) {
                  const label = el.closest('label');
                  if (label) label.click(); else el.click();
                  if (Boolean(el.checked) !== want) el.checked = want;
                }
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('change', { bubbles: true }));
                if (Boolean(el.checked) === want) ok++;
                continue;
              }
              if (fill.kind === 'radio') {
                const option = (fill.optionIndex === null || fill.optionIndex === undefined)
                  ? el
                  : document.querySelector('[data-autojob-field="' + fill.key + '"][data-autojob-option="' + fill.optionIndex + '"]');
                if (!option) continue;
                if (!option.checked) {
                  const label = option.closest('label');
                  if (label) label.click(); else option.click();
                  if (!option.checked) option.checked = true;
                }
                option.dispatchEvent(new Event('input', { bubbles: true }));
                option.dispatchEvent(new Event('change', { bubbles: true }));
                if (option.checked) ok++;
                continue;
              }
              const value = fill.value || '';
              if (el.getAttribute('contenteditable') === 'true') {
                el.textContent = value;
                el.dispatchEvent(new Event('input', { bubbles: true }));
                el.dispatchEvent(new Event('blur', { bubbles: true }));
                ok++;
                continue;
              }
              const tag = el.tagName.toLowerCase();
              const proto = tag === 'textarea' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
              const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
              if (setter) setter.call(el, value); else el.value = value;
              fire(el);
              if (value.length === 0 || String(el.value || '').length > 0) ok++;
            } catch {}
          }
          return ok;
        }
        """;

    public const string CheckField = """
        ({ key, option, value }) => {
          const selector = option === null || option === undefined
            ? '[data-autojob-field="' + key + '"]'
            : '[data-autojob-field="' + key + '"][data-autojob-option="' + option + '"]';
          const el = document.querySelector(selector);
          if (!el) return false;
          if (Boolean(el.checked) !== Boolean(value)) {
            const label = el.closest('label') || (el.id ? document.querySelector('label[for="' + CSS.escape(el.id) + '"]') : null);
            if (label) label.click(); else el.click();
          }
          if (Boolean(el.checked) !== Boolean(value)) el.checked = Boolean(value);
          el.dispatchEvent(new Event('input', { bubbles: true }));
          el.dispatchEvent(new Event('change', { bubbles: true }));
          return Boolean(el.checked) === Boolean(value);
        }
        """;

    public const string ReadFieldValue = """
        (key) => {
          const el = document.querySelector('[data-autojob-field="' + key + '"]');
          if (!el) return '';
          if (el.getAttribute('contenteditable') === 'true') return String(el.innerText || el.textContent || '');
          return String(el.value ?? '');
        }
        """;

    public const string PickComboboxOption = """
        ({ key, value }) => {
          const clean = (value) => String(value || '').replace(/\s+/g, ' ').trim().toLowerCase();
          const isVisible = (el) => {
            const style = window.getComputedStyle(el);
            if (!style || style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') return false;
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
          };
          const wanted = clean(value);
          if (!wanted) return false;
          const tokens = wanted.split(' ').filter((token) => token.length > 1);
          const options = [...document.querySelectorAll(
            '[role="option"], .select__option, [class*="menu"] li, [role="listbox"] li, li[role="option"], [class*="option"]'
          )].filter((el) => isVisible(el) && !el.disabled && el.getAttribute('aria-disabled') !== 'true');
          const textOf = (el) => clean(el.innerText || el.textContent);
          const match = options.find((el) => textOf(el) === wanted)
            || options.find((el) => textOf(el).includes(wanted))
            || options.find((el) => { const text = textOf(el); return text.length > 1 && wanted.includes(text); })
            || options.find((el) => { const text = textOf(el); return tokens.length > 0 && tokens.every((token) => text.includes(token)); });
          if (!match) return false;
          match.scrollIntoView({ block: 'nearest' });
          match.click();
          return true;
        }
        """;

    public const string VerifyComboboxValue = """
        ({ key, value }) => {
          const clean = (value) => String(value || '').replace(/\s+/g, ' ').trim().toLowerCase();
          const el = document.querySelector('[data-autojob-field="' + key + '"]');
          if (!el) return false;
          const wanted = clean(value);
          if (!wanted) return true;
          const tokens = wanted.split(' ').filter((token) => token.length > 1);
          const container = el.closest('[class*="control"], [class*="select"], [class*="combo"], [class*="field"], [role="combobox"]');
          const haystack = [
            el.value || '',
            el.getAttribute('aria-valuetext') || '',
            el.getAttribute('aria-label') || '',
            el.innerText || '',
            container ? container.innerText || '' : '',
          ].map(clean).filter((text) => text.length > 0);
          return haystack.some((text) =>
            text.includes(wanted) ||
            (text.length > 2 && wanted.includes(text)) ||
            (tokens.length > 0 && tokens.every((token) => text.includes(token))));
        }
        """;

    public const string ReadContactLinks = """
        () => {
          const clean = (value) => String(value || '').replace(/\s+/g, ' ').trim();
          const isVisible = (el) => {
            const style = window.getComputedStyle(el);
            if (!style || style.display === 'none' || style.visibility === 'hidden') return false;
            const rect = el.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0;
          };
          const roleWords = /(hiring team|job poster|posted by|recruiter|talent|hiring manager|people lead|engineering manager|manager|team lead|owner|author)/i;
          const results = [];
          const seen = new Set();
          for (const link of document.querySelectorAll('a[href]')) {
            if (!isVisible(link)) continue;
            const href = link.href || '';
            if (!/^https?:/i.test(href)) continue;
            const text = clean(link.innerText || link.textContent || link.getAttribute('aria-label') || '');
            if (!text || text.length > 120) continue;
            const words = text.split(/\s+/);
            if (words.length < 2 || words.length > 6) continue;
            if (/\d/.test(text)) continue;
            const profileHint = /\/(in|people|employees|profile)\//i.test(href)
              || /(linkedin\.com|xing\.com)/i.test(href);
            const context = clean((link.closest('li, article, section, div') || link.parentElement)?.innerText || '').slice(0, 400);
            if (!profileHint && !roleWords.test(context)) continue;
            const key = href + '|' + text;
            if (seen.has(key)) continue;
            seen.add(key);
            let role = 'Contact';
            const match = context.match(roleWords);
            if (match) role = match[0].charAt(0).toUpperCase() + match[0].slice(1).toLowerCase();
            const img = link.querySelector('img');
            const name = text.split(/\s+[—–|·-]\s+/)[0].trim();
            results.push({ name: name || text, role, profileUrl: href, source: 'page', image: img ? (img.src || '') : '' });
            if (results.length >= 30) break;
          }
          return JSON.stringify(results);
        }
        """;
}
