import type { PartyEvent, PartySnapshot } from './types';

/** The parts of watch-party syncing that are plain arithmetic (kept apart so they can be tested without a browser). */

export const TICKS = 10_000_000;

/** Where the party is, in seconds into the title, at server time <paramref name="serverNowMs"/>. */
export function targetSeconds(s: Pick<PartySnapshot, 'Playing' | 'PositionTicks' | 'UpdatedMs'>, serverNowMs: number): number {
  const base = s.PositionTicks / TICKS;
  return s.Playing ? base + Math.max(0, serverNowMs - s.UpdatedMs) / 1000 : base;
}

export interface SyncStep {
  /** Jump here (seconds), when far off. */
  seek?: number;
  play?: boolean;
  pause?: boolean;
  /** Playback speed to catch up or let others catch up. */
  rate: number;
}

/** Jump instead of nudging when this far off (seconds). Paused, any visible difference is fixed. */
export const SEEK_IF_OFF = 1.5;
const PAUSED_SEEK_IF_OFF = 0.12;
/** Close enough: play at normal speed. */
const IN_SYNC = 0.08;
const MAX_NUDGE = 0.08;

/** What a player should do to line up with the party. */
export function syncStep(current: number, target: number, partyPlaying: boolean, videoPaused: boolean): SyncStep {
  const drift = current - target; // positive: we're ahead
  const step: SyncStep = { rate: 1 };
  if (partyPlaying && videoPaused) step.play = true;
  if (!partyPlaying && !videoPaused) step.pause = true;
  const limit = partyPlaying ? SEEK_IF_OFF : PAUSED_SEEK_IF_OFF;
  if (Math.abs(drift) > limit) {
    step.seek = Math.max(0, target);
  } else if (partyPlaying && Math.abs(drift) > IN_SYNC) {
    step.rate = 1 - Math.max(-MAX_NUDGE, Math.min(MAX_NUDGE, drift * 0.5));
  }
  return step;
}

/** A short line for what someone did, shown over the player ("Alex paused"). */
export function describeEvent(e: PartyEvent, formatTime: (sec: number) => string): string | null {
  switch (e.Type) {
    case 'state':
      return e.Playing ? `${e.By} pressed play` : `${e.By} paused at ${formatTime((e.PositionTicks ?? 0) / TICKS)}`;
    case 'item':
      return `${e.By} moved everyone to the next one`;
    case 'join':
      return `${e.By} joined`;
    case 'leave':
      return `${e.By} left`;
    case 'end':
      return e.By === 'ReelForge' ? 'The party ended' : `${e.By} ended the party`;
    default:
      return null;
  }
}

/** The address friends should use for the invite link. */
export function inviteLink(code: string, origin: string, publicUrl?: string | null): string {
  const base = (publicUrl?.trim() || origin).replace(/\/+$/, '');
  return `${base}/reelforge/party/${code}`;
}

/** True for addresses only reachable at home (localhost, 192.168.x.x, 10.x.x.x, 172.16–31.x.x, *.local). */
export function isHomeOnly(origin: string): boolean {
  try {
    const h = new URL(origin).hostname;
    return (
      h === 'localhost' ||
      h.endsWith('.local') ||
      /^127\./.test(h) ||
      /^10\./.test(h) ||
      /^192\.168\./.test(h) ||
      /^172\.(1[6-9]|2\d|3[01])\./.test(h) ||
      /^\[?(fe80|fd|fc)/i.test(h)
    );
  } catch {
    return false;
  }
}

