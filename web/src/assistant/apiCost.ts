import type { BetaMessage } from '@anthropic-ai/sdk/resources/beta/messages/messages';
import { useSyncExternalStore } from 'react';
import { readStored, writeStored } from '../storage';

/**
 * TESTING ONLY: an estimate of what the API assistant has cost, from each reply's `usage` and list prices.
 * Requests that fail or are stopped mid-stream report no usage, so they aren't counted.
 */

/** US$ per million tokens: input, output, cache write (5-minute), cache read. */
interface Rates { input: number; output: number; cacheWrite: number; cacheRead: number }

const PRICES: Record<string, Rates> = {
  'claude-sonnet-5-5': { input: 2, output: 10, cacheWrite: 2.5, cacheRead: 0.1 },
  'claude-sonnet-5': { input: 2, output: 10, cacheWrite: 2.5, cacheRead: 0.2 },
  'claude-opus-5-5': { input: 4, output: 20, cacheWrite: 5, cacheRead: 0.2 },
  'claude-opus-5': { input: 5, output: 25, cacheWrite: 6.25, cacheRead: 0.5 },
  'claude-opus-4-8': { input: 5, output: 25, cacheWrite: 6.25, cacheRead: 0.5 },
  'claude-haiku-5-5': { input: 0.1, output: 0.5, cacheWrite: 0.125, cacheRead: 0.01 },
};
const DEFAULT_MODEL = 'claude-haiku-5-5';
/** Haiku 5.5 charges 5x for a prompt over 100K tokens ($0.50 / $2.50 per MTok). */
const HAIKU_LONG_PROMPT = 100_000;

export function messageCost(message: BetaMessage): number {
  const rates = PRICES[message.model] ?? PRICES[Object.keys(PRICES).find((k) => message.model.startsWith(k)) ?? DEFAULT_MODEL];
  const u = message.usage;
  const prompt = u.input_tokens + (u.cache_creation_input_tokens ?? 0) + (u.cache_read_input_tokens ?? 0);
  const tier = message.model.startsWith('claude-haiku-5-5') && prompt > HAIKU_LONG_PROMPT ? 5 : 1;
  return tier * (
    u.input_tokens * rates.input
    + u.output_tokens * rates.output
    + (u.cache_creation_input_tokens ?? 0) * rates.cacheWrite
    + (u.cache_read_input_tokens ?? 0) * rates.cacheRead
  ) / 1_000_000;
}

// ------------------------------------------------------------------ lifetime total (this browser)

const KEY = 'hb.apiCostTotal';
const listeners = new Set<() => void>();

export function getTotalCost(): number {
  const v = Number(readStored(KEY));
  return Number.isFinite(v) ? v : 0;
}

export function addTotalCost(usd: number): void {
  writeStored(KEY, String(getTotalCost() + usd));
  listeners.forEach((fn) => fn());
}

export function resetTotalCost(): void {
  writeStored(KEY, '0');
  listeners.forEach((fn) => fn());
}

export function useTotalCost(): number {
  return useSyncExternalStore((fn) => { listeners.add(fn); return () => { listeners.delete(fn); }; }, getTotalCost, () => 0);
}

export function formatCost(usd: number): string {
  return usd < 0.01 ? `$${usd.toFixed(4)}` : `$${usd.toFixed(2)}`;
}
