/** Turns a stored error into plain text: markdown links and file:// paths become their label. */
export function readableError(text: string): string {
  return text
    .replace(/!?\[([^\]]*)\]\((?:file|https?):\/\/[^)]*\)/g, '$1')
    .replace(/(?:file|https?):\/\/\S+/g, '')
    .replace(/\s+/g, ' ')
    .trim();
}
