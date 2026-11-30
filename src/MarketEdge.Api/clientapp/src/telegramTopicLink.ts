// Only numeric identifiers leave the browser. The server never fetches a pasted URL.
export function parseTopicLink(input: string) {
  const match = /^https:\/\/t\.me\/c\/([1-9]\d{0,12})\/([1-9]\d{0,9})(?:\/([1-9]\d{0,9})|\?thread=([1-9]\d{0,9}))?$/.exec(input.trim());
  if (!match) return null;
  const chatId = `-100${match[1]}`;
  const messageThreadId = Number(match[4] ?? match[2]);
  return Math.abs(Number(chatId)) <= 4503599627370495 && messageThreadId > 1 && messageThreadId <= 2147483647
    ? { chatId, messageThreadId } : null;
}
