import { X } from 'lucide-react';
import type { FormEvent, ReactNode } from 'react';

interface SheetProps {
  title: ReactNode;
  onClose: () => void;
  /** 'sheet' slides in from the right; 'dialog' is centred. */
  variant?: 'sheet' | 'dialog';
  /** Makes the panel a form. */
  onSubmit?: (e: FormEvent<HTMLFormElement>) => void;
  /** Between the header and the scrolling body, e.g. tabs. */
  nav?: ReactNode;
  footer?: ReactNode;
  /** Shows the fields but disables them all (someone who can only look). */
  readOnly?: boolean;
  children: ReactNode;
}

/** A modal panel over a backdrop: clicking the backdrop or the close button closes it. */
export function Sheet({ title, onClose, variant = 'sheet', onSubmit, nav, footer, readOnly, children }: SheetProps) {
  const content = (
    <>
      <header className="sheet-head">
        <h2>{title}</h2>
        <button type="button" className="btn ghost" onClick={onClose} aria-label="Close"><X aria-hidden /></button>
      </header>
      {nav}
      <div className={variant === 'dialog' ? 'dialog-body' : 'sheet-body'}>
        {readOnly ? <fieldset className="sheet-readonly" disabled>{children}</fieldset> : children}
      </div>
      {footer && <footer className="sheet-foot">{footer}</footer>}
    </>
  );
  const stop = (e: React.MouseEvent) => e.stopPropagation();
  return (
    <div className="sheet-backdrop" onClick={onClose}>
      {onSubmit
        ? <form className={variant} onClick={stop} onSubmit={onSubmit}>{content}</form>
        : <div className={variant} onClick={stop}>{content}</div>}
    </div>
  );
}

/** A footer delete button that asks before acting. */
export function ConfirmDelete({ confirming, onConfirming, question, label, busy, onDelete }: {
  confirming: boolean;
  onConfirming: (v: boolean) => void;
  question: string;
  /** e.g. "Delete" or "Remove"; the first button reads `${label}…`. */
  label: string;
  busy: boolean;
  onDelete: () => void;
}) {
  if (!confirming) return <button type="button" className="btn ghost danger-text" onClick={() => onConfirming(true)}>{label}…</button>;
  return (
    <>
      <span className="muted">{question}</span>
      <button type="button" className="btn danger" disabled={busy} onClick={onDelete}>{label}</button>
      <button type="button" className="btn ghost" onClick={() => onConfirming(false)}>Keep</button>
    </>
  );
}
