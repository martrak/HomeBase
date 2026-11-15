import type { Problem } from './api';
import { parse, shortDate, timeStr } from './time';

export const kindLabel: Record<string, string> = {
  overlap: 'Overlap', travel_infeasible: 'Not enough travel time', care_gap: 'Care gap', ride_gap: 'Ride gap', caregiver_overlap: 'Caregiver double-booked',
};

/** Care and ride gaps: someone is missing (as opposed to a conflict between events). */
export const isGap = (p: Pick<Problem, 'kind'>) => p.kind === 'care_gap' || p.kind === 'ride_gap';

/** Text for asking Claude about a problem. */
export function problemPrompt(p: Problem): string {
  const when = `${shortDate(p.start)} ${timeStr(parse(p.start))}–${timeStr(parse(p.end))}`;
  if (p.kind === 'care_gap') return `There's a care gap: ${p.message} on ${when} (gap ${p.start} to ${p.end}). What are our options? Propose a care plan.`;
  if (p.kind === 'ride_gap') return `Ride problem on ${when}: ${p.message}. Who could drive? Propose a fix.`;
  return `Conflict on ${when}: ${p.message}. How should we fix it?`;
}
