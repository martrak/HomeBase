import { ChevronDown, ChevronRight } from 'lucide-react';
import { useState } from 'react';
import type { Proposal } from '../api';
import { ProposalCard, statusLabel, useReview } from './ProposalCard';
import './ReviewList.css';

export function ReviewList({ proposals }: { proposals: Proposal[] }) {
  const { busy, review } = useReview();
  const [showDone, setShowDone] = useState(false);
  const pending = proposals.filter((p) => p.status === 'pending').sort((a, b) => a.createdAt.localeCompare(b.createdAt));
  const done = proposals.filter((p) => p.status !== 'pending').slice(0, 30);

  return (
    <div className="review">
      {pending.length === 0 ? (
        <p className="empty-note">Nothing to review. When Claude suggests adding, changing or removing something, it shows up here first — nothing changes until you accept.</p>
      ) : (
        <div className="review-actions">
          <span>{pending.length} waiting for you</span>
          <span className="spacer" />
          <button className="btn small" disabled={busy} onClick={() => void review(pending.map((p) => p.id), [])}>Accept all</button>
          <button className="btn small ghost" disabled={busy} onClick={() => void review([], pending.map((p) => p.id))}>Reject all</button>
        </div>
      )}
      {pending.map((p) => (
        <ProposalCard key={p.id} p={p} busy={busy} review={review} />
      ))}
      {done.length > 0 && (
        <div className="done">
          <button className="link" onClick={() => setShowDone((s) => !s)}>{showDone ? <ChevronDown aria-hidden /> : <ChevronRight aria-hidden />} Recent decisions ({done.length})</button>
          {showDone && done.map((p) => (
            <div key={p.id} className={`done-line ${p.status}`}>
              <span className="pstatus">{statusLabel[p.status] ?? p.status}</span> {p.summary}
              {p.reason && <span className="muted"> · {p.reason}</span>}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
