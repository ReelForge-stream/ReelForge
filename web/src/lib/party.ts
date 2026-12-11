import { useCallback, useEffect, useRef, useState } from 'react';
import { ApiError, type Api } from './api';
import type { PartyEvent, PartyMember, PartySnapshot } from './types';

/**
 * Watch parties, browser side. The server holds one playback state per party (playing or paused, a position,
 * and the server time it was set). Each player works out where it should be right now from that state and the
 * server's clock, then nudges itself there: small drift is fixed by playing a touch faster or slower (nobody
 * notices), big drift by jumping. Anything the viewer does to the player (play, pause, seek, next episode) is
 * sent to the server, which tells everyone else.
 */

export { TICKS, targetSeconds, syncStep, describeEvent, inviteLink, isHomeOnly, SEEK_IF_OFF, type SyncStep } from './partySync';
import { TICKS } from './partySync';

export interface PartyApi {
  code: string;
  snapshot: PartySnapshot | null;
  members: PartyMember[];
  /** Chat messages, oldest first. */
  chat: PartyEvent[];
  /** Fresh happenings for the player to show (reactions, "Alex paused"); cleared with take(). */
  feed: PartyEvent[];
  ended: boolean;
  error: string | null;
  /** The server's clock, as best measured. */
  serverNow: () => number;
  control: (action: 'play' | 'pause' | 'seek' | 'item', seconds: number, itemId?: string) => void;
  sendChat: (text: string) => Promise<void>;
  react: (emoji: string) => void;
  status: (seconds: number, buffering: boolean) => void;
  leave: () => Promise<void>;
  end: () => Promise<void>;
  take: (seq: number) => void;
}

/** Joins a party and keeps up with it until the component goes away. */
export function useParty(api: Api, code: string | null): PartyApi | null {
  const [snapshot, setSnapshot] = useState<PartySnapshot | null>(null);
  const [chat, setChat] = useState<PartyEvent[]>([]);
  const [feed, setFeed] = useState<PartyEvent[]>([]);
  const [ended, setEnded] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const offset = useRef(0); // server clock minus ours
  const seq = useRef(0);
  // After this viewer plays/pauses/seeks, the change shows at once; older news from the server mustn't undo it
  const inFlight = useRef({ count: 0, since: 0 });
  const latest = useRef<PartySnapshot | null>(null); // the newest state the server has sent
  const stopLoop = useRef<() => void>(() => undefined);

  const apply = useCallback((s: PartySnapshot, fresh: PartyEvent[]) => {
    if (!latest.current || s.Seq >= latest.current.Seq) latest.current = s;
    // While this viewer's own changes are on their way, keep showing them (events still come through)
    const holdOn = inFlight.current.count > 0 && Date.now() - inFlight.current.since < 4000;
    if (!holdOn) setSnapshot(latest.current);
    const news = fresh.filter((e) => e.Seq > seq.current);
    if (news.length) {
      seq.current = Math.max(seq.current, ...news.map((e) => e.Seq));
      setChat((c) => [...c, ...news.filter((e) => e.Type === 'chat')].slice(-200));
      setFeed((f) => [...f, ...news].slice(-40));
    }
    if (s.Ended) setEnded(true);
  }, []);

  useEffect(() => {
    // A new party (or none): start clean
    setSnapshot(null);
    setChat([]);
    setFeed([]);
    setEnded(false);
    setError(null);
    seq.current = 0;
    latest.current = null;
    inFlight.current = { count: 0, since: 0 };
    if (!code) return;
    const ctrl = new AbortController();
    let stopped = false;
    stopLoop.current = () => {
      stopped = true;
      ctrl.abort();
    };

    const measureClock = async () => {
      let best = Infinity;
      for (let i = 0; i < 5 && !stopped; i++) {
        const t0 = Date.now();
        try {
          const { ServerTimeMs } = await api.party.time();
          const t1 = Date.now();
          if (t1 - t0 < best) {
            best = t1 - t0;
            offset.current = ServerTimeMs + (t1 - t0) / 2 - t1;
          }
        } catch {
          /* try the next sample */
        }
      }
    };

    (async () => {
      try {
        await measureClock();
        const first = await api.party.join(code);
        if (stopped) return;
        // History before joining: show the chat, not a burst of old "X joined" lines
        seq.current = 0;
        apply(first, first.Events.filter((e) => e.Type === 'chat'));
        seq.current = first.Seq;
        let since = first.Seq;
        let lastClock = Date.now();
        while (!stopped) {
          try {
            const s = await api.party.events(code, since, ctrl.signal);
            if (stopped) return;
            apply(s, s.Events);
            since = Math.max(since, s.Seq);
            setError(null);
            if (s.Ended) return;
            if (Date.now() - lastClock > 60_000) {
              lastClock = Date.now();
              void measureClock();
            }
          } catch (e) {
            if (stopped) return;
            if (e instanceof ApiError && (e.status === 401 || e.status === 404 || e.status === 410)) {
              setEnded(true);
              return;
            }
            setError('Lost touch with the party. Reconnecting…');
            await new Promise((r) => setTimeout(r, 2000));
          }
        }
      } catch (e) {
        if (stopped) return;
        if (e instanceof ApiError && (e.status === 401 || e.status === 404 || e.status === 410)) setEnded(true);
        else setError((e as Error).message);
      }
    })();

    return () => {
      stopped = true;
      ctrl.abort();
    };
  }, [api, code, apply]);

  const serverNow = useCallback(() => Date.now() + offset.current, []);

  const control = useCallback(
    (action: 'play' | 'pause' | 'seek' | 'item', seconds: number, itemId?: string) => {
      if (!code) return;
      if (inFlight.current.count === 0) inFlight.current.since = Date.now();
      inFlight.current.count++;
      if (action !== 'item') {
        setSnapshot((old) => {
          if (!old) return old;
          return {
            ...old,
            Playing: action === 'play' ? true : action === 'pause' ? false : old.Playing,
            PositionTicks: Math.round(Math.max(0, seconds) * TICKS),
            UpdatedMs: Date.now() + offset.current,
          };
        });
      }
      api.party
        .control(code, action, Math.round(Math.max(0, seconds) * TICKS), itemId)
        .then((s) => {
          inFlight.current.count = Math.max(0, inFlight.current.count - 1);
          // Shown once nothing else of ours is on its way; whatever is newest wins (ours, or someone else's after it)
          apply(s, s.Events);
        })
        .catch((e: Error) => {
          inFlight.current.count = Math.max(0, inFlight.current.count - 1);
          setError(e.message);
          if (inFlight.current.count === 0 && latest.current) setSnapshot(latest.current); // undo the guess
        });
    },
    [api, code, apply],
  );

  if (!code) return null;
  return {
    code,
    snapshot,
    members: snapshot?.Members ?? [],
    chat,
    feed,
    ended,
    error,
    serverNow,
    control,
    sendChat: async (text) => {
      await api.party.chat(code, text);
    },
    react: (emoji) => void api.party.react(code, emoji).catch(() => undefined),
    status: (seconds, buffering) => void api.party.status(code, Math.round(seconds * TICKS), buffering).catch(() => undefined),
    leave: async () => {
      stopLoop.current(); // stop listening first, or the next poll would count as coming back
      await api.party.leave(code).catch(() => undefined);
    },
    end: async () => {
      await api.party.end(code);
    },
    take: (s) => setFeed((f) => f.filter((e) => e.Seq > s)),
  };
}
