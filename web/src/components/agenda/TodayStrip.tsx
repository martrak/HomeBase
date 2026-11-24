import { Cake, Check, MessageCircle, Star, TriangleAlert } from 'lucide-react';
import type { Today } from '../../api';
import { isGap } from '../../problems';
import { useApp } from '../../state';
import { dayLabel, longDayLabel, parse, relativeDays, timeStr } from '../../time';
import { MemberChips } from '../Chips';
import './TodayStrip.css';

/** Today's remaining events, important dates coming up and problems in the next two weeks. */
export function TodayStrip({ info, onJump }: { info: Today | null; onJump: (date: string) => void }) {
  const app = useApp();
  if (!info) return <div className="today-strip" />;
  const now = parse(info.now);
  const next = info.today.filter((o) => !o.allDay && parse(o.end) > now).slice(0, 3);
  const open = info.problems.filter(isGap);
  const conflicts = info.problems.filter((p) => !isGap(p));
  return (
    <div className="today-strip">
      <div className="ts-block">
        <div className="ts-title">{longDayLabel(now)}</div>
        {next.length === 0 ? <div className="muted">Nothing else today</div> : next.map((o) => (
          <div key={o.id} className="ts-line" onClick={() => app.openSheet({ mode: 'edit', occurrence: o })}>
            <b>{timeStr(parse(o.start))}</b> {o.title} <MemberChips ids={o.members} />
            {o.leaveBy && <span className="leave">leave {timeStr(parse(o.leaveBy))}</span>}
          </div>
        ))}
      </div>
      <div className="ts-block">
        <div className="ts-title">Coming up</div>
        {info.important.length === 0 ? <div className="muted">No important dates soon</div> : info.important.slice(0, 4).map((d) => (
          <div key={d.title + d.date} className="ts-line" onClick={() => onJump(d.date.slice(0, 10))}>
            {d.kind === 'birthday' ? <Cake aria-hidden /> : <Star className="fill" aria-hidden />} {d.title} <span className="muted">{relativeDays(d.daysAway)}</span>
            {!app.readOnly && <button className="ts-ask" title={`Ask Claude about ${d.title}`} aria-label={`Ask Claude about ${d.title}`}
              onClick={(e) => { e.stopPropagation(); app.askAboutDate(d); }}><MessageCircle aria-hidden /></button>}
          </div>
        ))}
      </div>
      <div className={`ts-block ${open.length ? 'alert' : ''}`}>
        <div className="ts-title">Next 2 weeks</div>
        {open.length === 0 && conflicts.length === 0 && <div className="ok-line"><Check aria-hidden /> Kids covered, no conflicts</div>}
        {open.slice(0, 3).map((p) => (
          <div key={p.kind + p.start + p.members.join()} className="ts-line bad" onClick={() => onJump(p.start.slice(0, 10))}>
            <TriangleAlert aria-hidden /> {dayLabel(parse(p.start))}: {p.message}
          </div>
        ))}
        {conflicts.length > 0 && <div className="ts-line warn" onClick={() => onJump(conflicts[0].start.slice(0, 10))}>{conflicts.length} conflict{conflicts.length > 1 ? 's' : ''}</div>}
      </div>
    </div>
  );
}
