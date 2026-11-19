import type { UiCommand } from '../state';

/**
 * Display commands from the assistant's tools (show_date, set_filter, highlight). They come back in the
 * result of the tool call this browser made, so they only ever move this person's view.
 */
const listeners = new Set<(cmd: UiCommand) => void>();

export const uiBus = {
  emit(cmd: UiCommand) { listeners.forEach((fn) => fn(cmd)); },
  on(fn: (cmd: UiCommand) => void): () => void {
    listeners.add(fn);
    return () => { listeners.delete(fn); };
  },
};
