import { Fragment, type ReactNode } from 'react';

interface Props {
  text: string;
}

interface InlineRun {
  text: string;
  bold: boolean;
  href?: string;
}

type Block =
  | { kind: 'heading'; text: string }
  | { kind: 'paragraph'; runs: InlineRun[] }
  | { kind: 'list'; ordered: boolean; items: InlineRun[][] };

const HTML_TAG = /<(?:br|p|div|section|ul|ol|li|strong|b|h[1-6])\b[^>]*>/i;
const BULLET = /^(?:[•·▪◦–—-]|[+*])\s+(.*)$/;
const ORDERED = /^\d{1,3}[.)]\s+(.*)$/;
const HEADING_PREFIX = /^#{1,6}\s+(.+?)\s*#*\s*$/;
const SETEXT_UNDERLINE = /^(?:=+|-+)\s*$/;
const HORIZONTAL_RULE = /^(?:-[ \t]*){3,}$|^(?:\*[ \t]*){3,}$|^(?:_[ \t]*){3,}$/;
const WHOLE_BOLD = /^(?:\*\*|__)(.+?)(?:\*\*|__)$/;
const TABLE_DIVIDER = /^(?::?-{2,}:?)$/;

/**
 * Section headings Indeed and Glassdoor flatten into the posting text. The board HTML has them
 * as real headings; older plain-text board records glued them to the paragraphs around them.
 */
const FLAT_HEADINGS = [
  'Deine Aufgaben',
  'Dein Profil',
  'Deine Benefits',
  'Deine Vorteile',
  'Deine Perspektiven',
  'Deine Ansprechpartner',
  'Das bringst du mit',
  'Das erwartet dich',
  'Was wir bieten',
  'Was Sie erwartet',
  'Was Sie mitbringen',
  'Ihre Aufgaben',
  'Ihr Profil',
  'Ihre Benefits',
  'Ihre Vorteile',
  'Unser Angebot',
  'Über uns',
  'Your tasks',
  'Your profile',
  'What we offer',
  'What you bring',
  'About us',
  'About the role',
  'About you',
  'Who we are',
  'Job Description',
  'Requirements',
  'Responsibilities',
  'Qualifications',
  'Benefits',
  'Kontakt',
];

const ABBREVIATIONS = new Set([
  'z.b', 'u.a', 'd.h', 'bzw', 'ca', 'evtl', 'ggf', 'inkl', 'zzgl', 'etc', 'nr', 'abs', 'dr', 'prof',
  'st', 'str', 'vgl', 'engl', 'm/w/d', 'w/m/d', 'd/m/w', 'usw', 'sog', 'max', 'min', 'tel',
]);

function escapeRegex(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/** Drops markdown escapes and emphasis markers, keeping bold and links. */
function cleanText(value: string): string {
  return value
    .replace(/\\([\\`*_{}[\]()#+\-.!>|])/g, '$1')
    .replace(/(^|[\s(])([*_])([^*_\n]+)\2(?=[\s.,;:!?)]|$)/g, '$1$3');
}

/** Splits **bold**, [text](url) and bare links into runs. */
function parseInline(line: string): InlineRun[] {
  const runs: InlineRun[] = [];
  const pattern = /\*\*([^*]+)\*\*|__([^_]+)__|\[([^\]]+)\]\(([^)\s]+)\)|<((?:https?:\/\/)[^>\s]+)>/g;
  let last = 0;
  let match: RegExpExecArray | null;
  const pushPlain = (value: string) => {
    const text = cleanText(value);
    if (text) runs.push({ text, bold: false });
  };
  while ((match = pattern.exec(line)) !== null) {
    if (match.index > last) pushPlain(line.slice(last, match.index));
    if (match[1] !== undefined || match[2] !== undefined) {
      runs.push({ text: cleanText(match[1] ?? match[2] ?? ''), bold: true });
    } else if (match[3] !== undefined) {
      const href = /^https?:\/\//i.test(match[4] ?? '') ? match[4] : undefined;
      runs.push({ text: cleanText(match[3]), bold: false, href });
    } else if (match[5] !== undefined) {
      runs.push({ text: match[5], bold: false, href: match[5] });
    }
    last = match.index + match[0].length;
  }
  if (last < line.length) pushPlain(line.slice(last));
  return trimRuns(runs);
}

function trimRuns(runs: InlineRun[]): InlineRun[] {
  const result: InlineRun[] = [];
  for (const run of runs) {
    const text = run.text.replace(/\s+/g, ' ');
    if (!text.trim()) {
      // Keep a single space between bold spans and the surrounding words.
      if (result.length > 0 && text.length > 0) result.push({ text: ' ', bold: false });
      continue;
    }
    result.push({ text, bold: run.bold });
  }
  while (result.length > 0) {
    const first = result[0];
    const trimmed = first.text.replace(/^\s+/, '');
    if (trimmed) {
      result[0] = { ...first, text: trimmed };
      break;
    }
    result.shift();
  }
  while (result.length > 0) {
    const last = result[result.length - 1];
    const trimmed = last.text.replace(/\s+$/, '');
    if (trimmed) {
      result[result.length - 1] = { ...last, text: trimmed };
      break;
    }
    result.pop();
  }
  return result;
}

function looksLikeHeading(line: string, next: string | undefined): boolean {
  if (line.length === 0 || line.length > 80) return false;
  if (/[.,;:!?]$/.test(line)) return false;
  if (parseInline(line).some((run) => run.bold)) return false;
  return next !== undefined && BULLET.test(next);
}

/** Splits a long run-on paragraph into readable paragraph blocks at sentence boundaries. */
function splitLongParagraph(section: string): string {
  if (section.length <= 700) return section;
  const sentences: string[] = [];
  let start = 0;
  for (let index = 0; index < section.length - 1; index += 1) {
    const ch = section[index];
    if (ch !== '.' && ch !== '!' && ch !== '?' && ch !== ':' && ch !== ';') continue;
    if (section[index + 1] !== ' ') continue;
    const word = (section.slice(start, index + 1).trim().split(' ').pop() ?? '').toLowerCase();
    const bare = word.replace(/\.$/, '');
    // "z. B.", "u. a." and "z." / "B." alone are no sentence ends.
    if (bare.length <= 1 || ABBREVIATIONS.has(bare)) continue;
    const next = section[index + 2] ?? '';
    if (next && !/[A-ZÄÖÜ0-9„"'(•]/.test(next)) continue;
    sentences.push(section.slice(start, index + 1).trim());
    start = index + 2;
  }
  const tail = section.slice(start).trim();
  if (tail) sentences.push(tail);
  if (sentences.length < 3) return section;
  const paragraphs: string[] = [];
  let chunk: string[] = [];
  let size = 0;
  for (const sentence of sentences) {
    chunk.push(sentence);
    size += sentence.length;
    if (chunk.length >= 3 || size >= 480) {
      paragraphs.push(chunk.join(' '));
      chunk = [];
      size = 0;
    }
  }
  if (chunk.length > 0) paragraphs.push(chunk.join(' '));
  return paragraphs.join('\n\n');
}

/**
 * Older board records store Indeed and Glassdoor postings without any line break: the posting's
 * headings and paragraphs are glued together. Break at the known section headings and long
 * run-on paragraphs so they read like the board page.
 */
function restructureFlat(text: string): string {
  if (text.includes('\n')) return text;
  let result = text;
  for (const heading of FLAT_HEADINGS) {
    const pattern = new RegExp(
      `(^|[.!?:;]\\s+)(${escapeRegex(heading)})(?=\\s+[A-ZÄÖÜ0-9„"'(\\-•]|\\s*$)`,
      'g',
    );
    result = result.replace(pattern, (_match, prefix: string, value: string) => `${prefix}\n\n## ${value}\n\n`);
  }
  return result
    .split('\n\n')
    .map((part) => (/^##\s/.test(part.trim()) ? part : splitLongParagraph(part)))
    .join('\n\n');
}

function blocksFromText(raw: string): Block[] {
  const text = restructureFlat(raw.replace(/\r\n?/g, '\n').replace(/\t/g, ' '));
  const lines = text.split('\n');
  const blocks: Block[] = [];
  let paragraph: string[] = [];
  let list: InlineRun[][] = [];
  let listOrdered = false;

  const flushParagraph = () => {
    const joined = paragraph.join(' ').replace(/\s+/g, ' ').trim();
    if (joined) blocks.push({ kind: 'paragraph', runs: parseInline(joined) });
    paragraph = [];
  };
  const flushList = () => {
    if (list.length > 0) blocks.push({ kind: 'list', ordered: listOrdered, items: list });
    list = [];
    listOrdered = false;
  };
  const pushListItem = (item: string, ordered: boolean) => {
    flushParagraph();
    if (list.length > 0 && listOrdered !== ordered) flushList();
    listOrdered = ordered;
    list.push(parseInline(item.trim()));
  };

  for (let index = 0; index < lines.length; index += 1) {
    const line = lines[index].trim();
    if (!line) {
      flushParagraph();
      flushList();
      continue;
    }
    const nextLine = lines.slice(index + 1).find((candidate) => candidate.trim().length > 0)?.trim();
    if (SETEXT_UNDERLINE.test(line) && paragraph.length > 0) {
      // Markdown setext heading: the paragraph line above is the section title.
      const heading = paragraph.join(' ').trim();
      paragraph = [];
      flushList();
      blocks.push({ kind: 'heading', text: cleanText(heading) });
      continue;
    }
    if (HORIZONTAL_RULE.test(line)) {
      flushParagraph();
      flushList();
      continue;
    }
    const heading = HEADING_PREFIX.exec(line);
    if (heading) {
      flushParagraph();
      flushList();
      blocks.push({ kind: 'heading', text: cleanText(heading[1]).trim() });
      continue;
    }
    if (line.startsWith('|') && line.endsWith('|')) {
      // Markdown table from the board HTML: one row per line, divider rows dropped.
      flushParagraph();
      flushList();
      const cells = line.slice(1, -1).split('|').map((cell) => cell.trim()).filter(Boolean);
      if (cells.length > 0 && !cells.every((cell) => TABLE_DIVIDER.test(cell))) {
        blocks.push({ kind: 'paragraph', runs: parseInline(cells.join(' · ')) });
      }
      continue;
    }
    const bullet = BULLET.exec(line);
    if (bullet) {
      pushListItem(bullet[1], false);
      continue;
    }
    const ordered = ORDERED.exec(line);
    if (ordered) {
      pushListItem(ordered[1], true);
      continue;
    }
    flushList();
    const boldHeading = WHOLE_BOLD.exec(line);
    if (boldHeading) {
      flushParagraph();
      blocks.push({ kind: 'heading', text: cleanText(boldHeading[1]).trim() });
      continue;
    }
    if (paragraph.length === 0 && looksLikeHeading(line, nextLine)) {
      blocks.push({ kind: 'heading', text: cleanText(line).trim() });
      continue;
    }
    paragraph.push(line);
  }
  flushParagraph();
  flushList();
  return blocks;
}

/** Converts HTML descriptions into the same block model as plain text. */
function blocksFromHtml(html: string): Block[] {
  const doc = new DOMParser().parseFromString(html, 'text/html');
  const blocks: Block[] = [];
  let paragraph: InlineRun[] = [];
  let list: InlineRun[][] = [];

  const flushParagraph = () => {
    const runs = trimRuns(paragraph);
    if (runs.length > 0) blocks.push({ kind: 'paragraph', runs });
    paragraph = [];
  };
  const flushList = () => {
    const items = list.filter((item) => item.length > 0);
    if (items.length > 0) blocks.push({ kind: 'list', ordered: false, items });
    list = [];
  };
  const appendText = (value: string, bold: boolean) => {
    const text = value.replace(/\s+/g, ' ');
    if (!text.trim()) {
      if (paragraph.length > 0) paragraph.push({ text: ' ', bold: false });
      return;
    }
    if (list.length > 0) list[list.length - 1].push({ text, bold });
    else paragraph.push({ text, bold });
  };
  const walk = (node: Node, bold: boolean) => {
    if (node.nodeType === Node.TEXT_NODE) {
      appendText(node.textContent ?? '', bold);
      return;
    }
    if (node.nodeType !== Node.ELEMENT_NODE) return;
    const element = node as HTMLElement;
    const tag = element.tagName.toUpperCase();
    if (tag === 'BR') {
      appendText(' ', bold);
      return;
    }
    if (tag === 'STRONG' || tag === 'B') {
      element.childNodes.forEach((child) => walk(child, true));
      return;
    }
    if (/^H[1-6]$/.test(tag)) {
      flushParagraph();
      flushList();
      const heading = (element.textContent ?? '').replace(/\s+/g, ' ').trim();
      if (heading) blocks.push({ kind: 'heading', text: heading });
      return;
    }
    if (tag === 'UL' || tag === 'OL') {
      flushParagraph();
      flushList();
      element.childNodes.forEach((child) => walk(child, bold));
      flushList();
      return;
    }
    if (tag === 'LI') {
      flushParagraph();
      list.push([]);
      element.childNodes.forEach((child) => walk(child, bold));
      return;
    }
    if (tag === 'P' || tag === 'DIV' || tag === 'SECTION') {
      flushParagraph();
      flushList();
      element.childNodes.forEach((child) => walk(child, bold));
      flushParagraph();
      flushList();
      return;
    }
    element.childNodes.forEach((child) => walk(child, bold));
  };

  doc.body.childNodes.forEach((child) => walk(child, false));
  flushParagraph();
  flushList();
  return blocks;
}

function renderRuns(runs: InlineRun[]): ReactNode[] {
  return runs.map((run, index) => {
    if (run.href) {
      return (
        <a key={index} href={run.href} target="_blank" rel="noreferrer noopener">
          {run.text}
        </a>
      );
    }
    return run.bold ? <strong key={index}>{run.text}</strong> : <Fragment key={index}>{run.text}</Fragment>;
  });
}

/**
 * Renders a job description the way LinkedIn shows it: paragraphs, bold section headings and
 * bullet lists instead of one run-on block of text. Handles the markdown the crawler returns for every
 * board (## headings, **bold**, * and - bullets, [links](url)), the structured text the LinkedIn
 * page reader produces (## headings, **bold**, • bullets) as well as raw HTML descriptions and
 * older flat Indeed and Glassdoor records.
 */
export default function JobDescription({ text }: Props) {
  const isHtml = HTML_TAG.test(text);
  const blocks = isHtml ? blocksFromHtml(text) : blocksFromText(text);

  if (blocks.length === 0) {
    return <div className="description-text job-description">{text}</div>;
  }

  return (
    <div className="description-text job-description">
      {blocks.map((block, index) => {
        if (block.kind === 'heading') {
          return (
            <h4 className="job-description-heading" key={index}>
              {block.text}
            </h4>
          );
        }
        if (block.kind === 'list') {
          const List = block.ordered ? 'ol' : 'ul';
          return (
            <List key={index}>
              {block.items.map((item, itemIndex) => (
                <li key={itemIndex}>{renderRuns(item)}</li>
              ))}
            </List>
          );
        }
        return <p key={index}>{renderRuns(block.runs)}</p>;
      })}
    </div>
  );
}
