/**
 * Puts a prompt in the message box for the person to finish (a card's "It ends at…" chip), without sending it.
 */
const listeners = new Set<(text: string) => void>();

export const draftBus = {
  fill(text: string) { listeners.forEach((fn) => fn(text)); },
  on(fn: (text: string) => void): () => void {
    listeners.add(fn);
    return () => { listeners.delete(fn); };
  },
};

/**
 * A suggested prompt from a card: one ending in "…" goes in the box to be finished ("It ends at "); a whole one is
 * sent as it is.
 */
export function runPrompt(text: string, send: (t: string) => void) {
  const open = /(…|\.\.\.)\s*$/.test(text);
  if (open) draftBus.fill(text.replace(/\s*(…|\.\.\.)\s*$/, '') + ' ');
  else send(text);
}
