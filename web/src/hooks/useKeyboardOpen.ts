import { useEffect, useState } from 'react';

/**
 * Whether the on-screen keyboard is up: the message box has focus on a touch screen. (iPhone doesn't resize the page
 * for the keyboard, so the box having focus is the signal that works everywhere.)
 */
export function useKeyboardOpen() {
  const [open, setOpen] = useState(false);
  useEffect(() => {
    if (!window.matchMedia('(pointer: coarse)').matches) return;
    const check = () => setOpen(!!document.activeElement?.matches('.composer textarea, .composer input'));
    // focusout fires before the next element is focused: look once focus has landed.
    const later = () => window.setTimeout(check, 0);
    document.addEventListener('focusin', check);
    document.addEventListener('focusout', later);
    return () => { document.removeEventListener('focusin', check); document.removeEventListener('focusout', later); };
  }, []);
  return open;
}
