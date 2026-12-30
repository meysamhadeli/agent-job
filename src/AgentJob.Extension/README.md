# agent-job Autofill (Chrome extension)

Fills job application forms in your own browser from your agent-job candidate profile, on any ATS
(Workday, Greenhouse, Lever, Ashby, SmartRecruiters, SuccessFactors, ...).
It is a rules-first implementation of the "JobNavigator" approach:

- The **API** stores your facts and exposes them at `GET /api/autofill/config`.
- The **extension** matches field labels locally and fills fields with native input events.
- Resume upload fields are filled with the CV file attached in workspace settings (`GET /api/autofill/resume`).
- Every text box and textarea that is not already covered by your candidate facts gets a small ✦ **AI**
  icon. Clicking it drafts and fills that field from your candidate profile and CV; cover letter
  sections generate a full cover letter from your profile, CV and the job posting.
- **Mark applied** / **Mark rejected** in the popup or in the on-page dock (✓ Applied / ✕ Rejected, bottom-right of application forms) sends the page URL to
  `POST /api/autofill/applied`, so the listing moves to the Applied or Rejected stage in agent-job.
- **AI is optional** and only drafts answers on demand — you review before submitting.
- The extension **never submits**, never signs in, never creates accounts, never solves
  CAPTCHAs, and never touches password fields.

## Install (unpacked, developer mode)

1. Start the agent-job API (default `http://localhost:5229`).
2. Open `chrome://extensions` in Chrome and enable **Developer mode**.
3. Click **Load unpacked** and select this folder (`src/AgentJob.Extension`).
4. Pin **agent-job Autofill** to the toolbar. Open the popup to set the API URL and preferences:
   - **Form fill button**: `auto` (fill when a form appears, default) or `off`.
   - **AI fill icons for fields and cover letters**: show ✦ icons on text boxes, textareas and cover letter fields.
5. Open any job application page — the form fills automatically, including the resume PDF. Click a ✦ icon to AI-fill that field. After you submit the form yourself, open the popup and click **Mark applied** (or **Mark rejected** when skipping it) to move the tracked listing to that stage.

## Files

| File | Purpose |
| --- | --- |
| `manifest.json` | MV3 manifest: content scripts on all pages, background worker, popup. |
| `background.js` | Talks to the agent-job API (`/api/autofill/config`, `/api/autofill/resume`, `/api/autofill/draft`, `/api/autofill/applied`) to avoid mixed-content blocks on https pages. |
| `lib/autofill_match.js` | Pure label/option matching (`matchFieldKey`, `matchOption`, normalization). |
| `content_autofill_fill.js` | Field discovery, plan building, native value setting, resume upload, dropdowns/radios/checkboxes, date formatting, self-id decline, AI icons per field. |
| `content_autofill.js` | AI draft overlay for free-text question fields (Insert / Regenerate / Copy). |
| `popup.html`, `popup.js` | Settings: API base, trigger mode, AI overlay toggle, connection check, **Mark applied** / **Mark rejected**. |

## How fields are matched

1. **Label patterns** — longest phrase match per concept (`firstName`, `lastName`, `email`,
   `phone`, `address`, `postalCode`, `city`, `country`, `linkedin`, `github`, `website`, `salary`,
   `noticePeriod`, `availability`, `workAuthorization`, `languages`, `coverLetter`). Patterns
   include your Settings dictionary (`AutofillFieldPatternsJson` / `AutofillOptionSynonymsJson`).
   Salary is filled as digits; ISO start dates are converted to `DD.MM.YYYY` / `TT.MM.JJJJ`
   hints or the native `<input type="date">` value.
2. **Option synonyms** — selects/radios/comboboxes pick the closest option using yes/no and
   decline synonyms in multiple languages.
3. **Demographics** — protected questions only get a "prefer not to say" option when present;
   otherwise they are left for you.
4. **Consent checkboxes** — terms/privacy checkboxes are ticked; you still review and submit.
5. **Resume file fields** — upload the PDF CV from workspace settings (`GET /api/autofill/resume`).
6. **AI icons** — every free-text field or cover letter section not covered by your candidate facts gets a ✦ icon that drafts from your profile, CV and the job posting; cover letter fields use `kind: "coverLetter"`.
7. **Mark applied / rejected** — the popup buttons send the page URL to `POST /api/autofill/applied`; the API
   matches it against tracked listing URLs (host + path, ignoring `www`, scheme and query) and sets
   the listing status to `applied` or `rejected`.

The extension never submits a form; review the filled values before you submit.

## Limits and safety

- Password, IBAN/SSN, CAPTCHA, verification-code and non-resume file fields are skipped.
- No form is ever submitted and no submit button is ever clicked.
- Filled values are dispatched with `input` and `change` events so React/Vue/Workday handlers
  accept them, but some highly custom widgets may still need manual input.
