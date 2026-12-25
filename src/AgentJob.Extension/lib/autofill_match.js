// Pure label and option matching shared by the content scripts.
// Loaded as an IIFE so reloading in the same isolated world never redeclares names.
(() => {
  if (globalThis.AjMatch) return;

  // Labels that describe a different person or thing and must not receive the candidate's full name.
  const NAME_DISQUALIFIER = /(company|firma|organization|organisation|username|user name|file|reference|emergency|middle|bank|account|school|university|employer)/i;

  // Questions about protected characteristics: never auto-answered, only "prefer not to say" is chosen.
  // Word boundaries are required: without them "Anfrage" matches age\b and "trace" matches race.
  const DEMOGRAPHIC = /(?<![a-z0-9])(gender\w*|geschlecht\w*|geslacht|pronouns?|salutation|anrede|aanhef|race|racial|ethnicity|ethnic|etniciteit|afkomst|veteran\w*|disabilit\w*|disabled|handicap\w*|beperking|hispanic|latino|eeo|equal employment|diversity|demographic\w*|voluntary self|self[- ]?identif\w*|date of birth|birth ?date|birthday|dob|geburtsdatum|geboortedatum|geboorteplaats|geburtsjahr|geboortejaar|geburtstag|age|alter|leeftijd|nationality|nationaliteit|staatsangeh\w*|religion|marital|familienstand|burgerlijke staat|children|kinder)(?![a-z0-9])/i;

  // Privacy/terms consent checkboxes only: optional opt-ins (newsletter, talent pool, marketing)
  // must stay untouched. Generic words like "agree", "accept" or "einverstanden" are too broad.
  const CONSENT = /(?<![a-z0-9])(privacy|privacy policy|privacyverklaring|privacybeleid|datenschutz\w*|datenschutzhinweis\w*|terms|terms (and conditions|of use|of service)|algemene voorwaarden|voorwaarden|agb|conditions of (use|service)|read and agree|habe gelesen|gelesen und akzeptiert|einwilligung|willige ein|toestemming|ik ga akkoord|ga akkoord|akkoord met de privacy|consent to (the )?(processing|storage|privacy|terms)|i agree to the (privacy|terms)|akzeptiere die datenschutz|zustimmung zur datenschutz|verarbeitung meiner daten|verwerking van mijn gegevens)(?![a-z0-9])/i;

  // Fields the extension never touches.
  const SKIP_LABEL = /(?<![a-z0-9])(password\w*|passwort\w*|wachtwoord\w*|captcha|recaptcha|hcaptcha|security code|beveiligingscode|one[- ]?time code|verification code|credit card\w*|creditcard\w*|cvv|cvc|iban|ssn|social security|tax id|steuer\w*|personalausweis|id number)(?![a-z0-9])/i;

  // A date format hint in the label (e.g. "(TT.MM.JJJJ)") means only a date value may be filled.
  const DATE_HINT = /(tt\.mm\.(jjjj|jj)|dd\.mm\.(yyyy|yy)|dd[-\/]mm[-\/](jjjj|yyyy)|mm\/dd\/yyyy|dd\/mm\/yyyy|yyyy-mm-dd|jjjj-mm-dd|dd-mm-yyyy)/i;
  const DATE_VALUE = /^\d{1,4}[.\/-]\d{1,2}[.\/-]\d{1,4}$/;

  // Labels asking for digits only (e.g. "Gehaltswunsch p.a. (nur Zahl)").
  const NUMERIC_HINT = /(?<![a-z0-9])(nur zahl\w*|nur ziffern|only digits|digits only|numbers only|numeric only|nur numerisch)(?![a-z0-9])/i;

  function normalize(value) {
    return (value || '')
      .toString()
      .toLowerCase()
      .replace(/[\u2019']/g, '')
      .replace(/[^\p{L}\p{N}]+/gu, ' ')
      .trim()
      .replace(/\s+/g, ' ');
  }

  // Same shape as the server's CandidateService.NormalizeKey so saved answers match labels.
  function normalizeKey(value) {
    return normalize(value);
  }

  function containsPhrase(haystack, phrase) {
    if (!phrase) return false;
    return (' ' + haystack + ' ').includes(' ' + phrase + ' ');
  }

  /**
   * Best field concept for a field signature (label + name + id + placeholder + vendor attributes).
   * Longest matching phrase wins; earlier concepts win ties.
   * Matching is phrase-based (not exact label equality) with a word-order fallback for
   * multi-word phrases: "Expected annual gross salary (EUR)", "Wat is je salarisverwachting?",
   * "Ihre Gehaltsvorstellung (brutto)" all match their concept.
   */
  function matchFieldKey(signature, fieldPatterns) {
    const haystack = normalize(signature);
    if (!haystack) return null;
    const haystackWords = new Set(haystack.split(' '));
    let best = null;
    let bestFuzzy = null;
    for (const [key, phrases] of Object.entries(fieldPatterns || {})) {
      for (const raw of phrases || []) {
        const phrase = normalize(raw);
        if (!phrase) continue;
        if (key === 'fullName' && NAME_DISQUALIFIER.test(haystack)) continue;
        if (containsPhrase(haystack, phrase)) {
          if (!best || phrase.length > best.phrase.length) best = { key, phrase };
          continue;
        }
        // Word-order fallback: all words of a multi-word phrase appear in the label.
        const parts = phrase.split(' ').filter(Boolean);
        if (parts.length < 2 || phrase.length < 8) continue;
        if (parts.every((part) => haystackWords.has(part))) {
          if (!bestFuzzy || phrase.length > bestFuzzy.phrase.length) bestFuzzy = { key, phrase };
        }
      }
    }
    const winner = best || bestFuzzy;
    if (!winner) return null;
    // A generic "name" hit on a company/user field is still rejected above via NAME_DISQUALIFIER.
    return winner.key;
  }

  function isTruthy(value) {
    const text = (value || '').toString().trim().toLowerCase();
    if (['yes', 'true', 'ja', 'oui', 'si', 'sí', 'y', '1', 'on', 'agree', 'i agree', 'accept'].includes(text)) return true;
    return /^(yes|ja|true)\b/.test(text);
  }

  function isFalsy(value) {
    const text = (value || '').toString().trim().toLowerCase();
    if (['no', 'false', '0', 'nein', 'non', 'n', 'off', 'disagree'].includes(text)) return true;
    return /^(no|false|nein|non|n)\b/.test(text);
  }

  function synonymsFor(desired, optionSynonyms) {
    const wanted = normalize(desired);
    if (!wanted) return [];
    const words = new Set([wanted]);
    for (const [key, synonyms] of Object.entries(optionSynonyms || {})) {
      const normalizedKey = normalize(key);
      const normalizedSynonyms = (synonyms || []).map(normalize).filter(Boolean);
      if (normalizedKey === wanted || normalizedSynonyms.includes(wanted)) {
        normalizedSynonyms.forEach((synonym) => words.add(synonym));
        if (normalizedKey) words.add(normalizedKey);
      }
    }
    return [...words];
  }

  /**
   * Choose the option closest to the desired value.
   * options: array of { label, value }.
   */
  function matchOption(options, desired, optionSynonyms) {
    const list = (options || []).filter((option) => option && (option.label || option.value));
    if (list.length === 0) return null;
    const words = synonymsFor(desired, optionSynonyms);
    if (words.length === 0) {
      // Empty desired value: fall back to truthiness for yes/no style choices only.
      return null;
    }

    const labelOf = (option) => normalize(option.label);
    const valueOf = (option) => normalize(option.value);

    // 1. Exact option label or value.
    for (const word of words) {
      const exact = list.find((option) => labelOf(option) === word || valueOf(option) === word);
      if (exact) return exact;
    }
    // 2. Label or value starts with the word (e.g. "Yes, I am authorized").
    for (const word of words) {
      if (word.length < 2) continue;
      const prefixed = list.find((option) => labelOf(option).startsWith(word + ' ') || valueOf(option).startsWith(word + ' '));
      if (prefixed) return prefixed;
    }
    // 3. Contains the word, longest word first.
    for (const word of [...words].sort((a, b) => b.length - a.length)) {
      if (word.length < 2) continue;
      const hit = list.find((option) => labelOf(option).includes(word) || valueOf(option).includes(word));
      if (hit) return hit;
    }
    return null;
  }

  function matchDeclineOption(options, optionSynonyms) {
    const list = (options || []).filter((option) => option && (option.label || option.value));
    if (list.length === 0) return null;
    const declineWords = synonymsFor('decline', optionSynonyms);
    for (const word of declineWords) {
      if (word.length < 3) continue;
      const hit = list.find((option) => normalize(option.label).includes(word) || normalize(option.value).includes(word));
      if (hit) return hit;
    }
    return null;
  }

  function matchConsentOption(options, optionSynonyms) {
    return matchOption(options, 'yes', optionSynonyms);
  }

  globalThis.AjMatch = {
    normalize,
    normalizeKey,
    matchFieldKey,
    matchOption,
    matchDeclineOption,
    matchConsentOption,
    isTruthy,
    isFalsy,
    DEMOGRAPHIC,
    CONSENT,
    SKIP_LABEL,
    DATE_HINT,
    DATE_VALUE,
    NUMERIC_HINT,
  };
})();
