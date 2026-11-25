import { timeStr } from './time';

/**
 * Event reminders, stored as minutes before the start (remindMinutes). All-day events start at midnight, so theirs
 * read as a time of day: 300 is "The evening before at 7pm", -480 is "On the day at 8am".
 */

/** Minutes after midnight of the event's start time ("16:00" → 960); 0 for all-day events. */
export function startMinutes(start: string | Date, allDay: boolean): number {
  if (allDay) return 0;
  const d = typeof start === 'string' ? new Date(start) : start;
  return d.getHours() * 60 + d.getMinutes();
}

const clock = (minuteOfDay: number) => timeStr(new Date(2000, 0, 1, Math.floor(minuteOfDay / 60), minuteOfDay % 60));

function duration(mins: number): string {
  const d = Math.floor(mins / 1440), h = Math.floor((mins % 1440) / 60), m = mins % 60;
  const parts = [d && `${d} day${d === 1 ? '' : 's'}`, h && `${h} hour${h === 1 ? '' : 's'}`, m && `${m} minute${m === 1 ? '' : 's'}`].filter(Boolean);
  return parts.join(' ');
}

function daysBefore(n: number): string {
  if (n === 0) return 'On the day';
  if (n === 1) return 'The day before';
  if (n === 7) return 'A week before';
  if (n === 14) return 'Two weeks before';
  return `${n} days before`;
}

/**
 * How a reminder reads: "When it starts", "15 minutes before", "1 hour before", "2 days before", "The day before at
 * 7pm", "On the day at 8am". `startMin` is the event's start as minutes after midnight (startMinutes).
 */
export function reminderLabel(mins: number, startMin: number, allDay: boolean): string {
  const at = startMin - mins; // minutes from the start day's midnight; negative is an earlier day
  const dayOffset = Math.floor(at / 1440);
  const time = clock(((at % 1440) + 1440) % 1440);
  if (allDay) return `${daysBefore(-dayOffset)} at ${time}`;
  if (mins === 0) return 'When it starts';
  if (mins % 1440 === 0) return mins === 10080 ? 'A week before' : mins === 20160 ? 'Two weeks before' : `${duration(mins)} before`;
  if (dayOffset === 0 || mins < 180) return `${duration(mins)} before`;
  return `${daysBefore(-dayOffset)} at ${time}`;
}

/** Reminders, earliest first, as one line: "The day before at 7pm, 1 hour before". */
export function remindersText(list: number[], startMin: number, allDay: boolean): string {
  return [...list].sort((a, b) => b - a).map((m) => reminderLabel(m, startMin, allDay)).join(', ');
}

/** Minutes before the start for a time of day `daysEarlier` days before the event's day ("the evening before at 7pm"). */
const atTime = (startMin: number, daysEarlier: number, hour: number) => startMin + daysEarlier * 1440 - hour * 60;

/** The choices in the event sheet, for this event's start (the "evening before" ones depend on it). */
export function reminderChoices(startMin: number, allDay: boolean): number[] {
  if (allDay) return [atTime(0, 0, 8), atTime(0, 1, 19), atTime(0, 1, 8), atTime(0, 2, 19), atTime(0, 7, 19)];
  const list = [0, 10, 15, 30, 60, 120, 1440, atTime(startMin, 1, 19), 2880, 10080];
  return [...new Set(list)].filter((m) => m >= 0).sort((a, b) => a - b);
}
