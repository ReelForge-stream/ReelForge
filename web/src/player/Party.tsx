import { useEffect, useRef, useState, type RefObject } from 'react';
import { describeEvent, inviteLink, isHomeOnly, syncStep, targetSeconds, type PartyApi } from '../lib/party';
import type { PartyEvent } from '../lib/types';
import { Icon, useToast } from '../lib/ui';

export const REACTIONS = ['😂', '😮', '❤️', '👏', '🔥', '😱', '😭', '👀'];
const norm = (id: string) => id.replace(/-/g, '').toLowerCase();

function clock(sec: number): string {
  const s = Math.max(0, Math.floor(sec));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  return h ? `${h}:${String(m).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}` : `${m}:${String(s % 60).padStart(2, '0')}`;
}

/**
 * Keeps this player lined up with the party, and tells the party when this viewer plays, pauses or seeks.
 * Returns whether the browser blocked playback until the viewer taps (autoplay rules).
 */
export function usePartySync(party: PartyApi | null, video: RefObject<HTMLVideoElement | null>, itemId: string, ready: boolean, onItem: (id: string) => void) {
  const [needsTap, setNeedsTap] = useState(false);
  const quietUntil = useRef(0); // our own play/pause/seek: don't report it back
  const lastSeek = useRef(0);
  const partyRef = useRef(party);
  partyRef.current = party;
  const snap = party?.snapshot;

  // Someone moved everyone to another title (next episode): follow
  useEffect(() => {
    if (snap && !snap.Ended && norm(snap.ItemId) !== norm(itemId)) onItem(snap.ItemId);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [snap?.ItemId, itemId]);

  const tick = useRef<() => void>(() => undefined);
  tick.current = () => {
    const p = partyRef.current;
    const v = video.current;
    const s = p?.snapshot;
    if (!p || !v || !s || s.Ended || !ready || norm(s.ItemId) !== norm(itemId) || !(v.duration > 0) || v.readyState < 1) return;
    if (v.seeking) return; // still getting there
    const raw = targetSeconds(s, p.serverNow());
    // Past the end: stay on the last frame, don't restart
    if (v.ended && raw >= v.duration - 1) return;
    const target = Math.min(raw, v.duration - 0.25);
    const step = syncStep(v.currentTime, target, s.Playing, v.paused);
    // A slow connection takes a while to land after a jump: give it time before jumping again
    if (step.seek != null && Date.now() - lastSeek.current > 3000) {
      lastSeek.current = Date.now();
      quietUntil.current = Date.now() + 1200;
      v.currentTime = step.seek;
    }
    if (step.pause) {
      quietUntil.current = Date.now() + 1200;
      v.pause();
    }
    if (step.play) {
      quietUntil.current = Date.now() + 1200;
      v.play()
        .then(() => setNeedsTap(false))
        .catch(() => setNeedsTap(true));
    }
    if (Math.abs(v.playbackRate - step.rate) > 0.004) v.playbackRate = step.rate;
  };

  useEffect(() => {
    tick.current();
  }, [snap, ready]);

  useEffect(() => {
    const v = video.current;
    if (!party || !v || !ready) return;
    const iv = window.setInterval(() => tick.current(), 500);
    const own = () => Date.now() < quietUntil.current || v.readyState === 0; // ours, or a stream being swapped
    const onPlay = () => {
      if (!own()) partyRef.current?.control('play', v.currentTime);
    };
    const onPause = () => {
      if (!own() && !v.ended) partyRef.current?.control('pause', v.currentTime);
    };
    const onWaiting = () => partyRef.current?.status(v.currentTime, true);
    const onPlaying = () => partyRef.current?.status(v.currentTime, false);
    v.addEventListener('play', onPlay);
    v.addEventListener('pause', onPause);
    v.addEventListener('waiting', onWaiting);
    v.addEventListener('playing', onPlaying);
    const st = window.setInterval(() => partyRef.current?.status(v.currentTime, v.readyState < 3 && !v.paused), 5000);
    return () => {
      clearInterval(iv);
      clearInterval(st);
      v.removeEventListener('play', onPlay);
      v.removeEventListener('pause', onPause);
      v.removeEventListener('waiting', onWaiting);
      v.removeEventListener('playing', onPlaying);
      v.playbackRate = 1;
    };
    // party identity changes every render; the refs carry the latest
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [!!party, ready, video]);

  return {
    needsTap,
    /** The viewer jumped somewhere: everyone goes there. */
    seek: (sec: number) => partyRef.current?.control('seek', sec),
    /** Lets the viewer start playback after the browser blocked it. */
    tapToPlay: () => {
      quietUntil.current = Date.now() + 1200;
      video.current?.play().then(() => setNeedsTap(false)).catch(() => undefined);
    },
  };
}

/** What floats over the picture: "Alex paused", reactions, chat when the panel is closed, the ended screen. */
export function PartyOverlay({
  party,
  panelOpen,
  needsTap,
  onTapToPlay,
  onDone,
  isGuest,
}: {
  party: PartyApi;
  panelOpen: boolean;
  needsTap: boolean;
  onTapToPlay: () => void;
  onDone: () => void;
  isGuest: boolean;
}) {
  const [toasts, setToasts] = useState<{ id: number; text: string }[]>([]);
  const [floaters, setFloaters] = useState<{ id: number; emoji: string; by: string; x: number }[]>([]);
  const { feed, take } = party;

  useEffect(() => {
    if (!feed.length) return;
    const last = feed[feed.length - 1].Seq;
    for (const e of feed) {
      if (e.Type === 'reaction' && e.Text) {
        const f = { id: e.Seq, emoji: e.Text, by: e.By, x: 8 + Math.random() * 30 };
        setFloaters((fl) => [...fl.slice(-14), f]);
        window.setTimeout(() => setFloaters((fl) => fl.filter((x) => x.id !== f.id)), 3200);
        continue;
      }
      const text = e.Type === 'chat' ? (panelOpen ? null : `${e.By}: ${e.Text}`) : describeEvent(e, clock);
      if (!text || e.Type === 'end') continue;
      const t = { id: e.Seq, text };
      setToasts((ts) => [...ts.slice(-3), t]);
      window.setTimeout(() => setToasts((ts) => ts.filter((x) => x.id !== t.id)), e.Type === 'chat' ? 6000 : 3500);
    }
    take(last);
  }, [feed, take, panelOpen]);

  if (party.ended) {
    return (
      <div className="party-ended" role="dialog" aria-modal="true" aria-labelledby="party-ended-title">
        <Icon.party />
        <h1 id="party-ended-title">The watch party has ended</h1>
        <p className="muted">{isGuest ? 'Thanks for watching along.' : 'You can keep watching on your own.'}</p>
        <button className="btn primary" onClick={onDone} autoFocus>{isGuest ? 'Done' : 'Keep watching'}</button>
      </div>
    );
  }

  return (
    <>
      <div className="party-toasts" aria-live="polite">
        {toasts.map((t) => (
          <div key={t.id} className="party-toast">{t.text}</div>
        ))}
        {party.error && <div className="party-toast warn">{party.error}</div>}
      </div>
      <div className="party-floaters" aria-hidden="true">
        {floaters.map((f) => (
          <div key={f.id} className="party-floater" style={{ left: `${f.x}%` }}>
            <span className="pf-emoji">{f.emoji}</span>
            <span className="pf-by">{f.by}</span>
          </div>
        ))}
      </div>
      {needsTap && (
        <button className="party-tap btn primary" onClick={onTapToPlay}>
          <Icon.play /> Tap to join in
        </button>
      )}
    </>
  );
}

/** The side panel: invite, who's here, chat and reactions. */
export function PartyPanel({
  party,
  myId,
  isHost,
  isGuest,
  onClose,
  onLeave,
}: {
  party: PartyApi;
  myId: string;
  isHost: boolean;
  isGuest: boolean;
  onClose: () => void;
  onLeave: () => void;
}) {
  const toast = useToast();
  const [text, setText] = useState('');
  const [sending, setSending] = useState(false);
  const [publicUrl, setPublicUrl] = useState(() => {
    try {
      return localStorage.getItem('reelforge.publicUrl') ?? '';
    } catch {
      return '';
    }
  });
  const [confirmEnd, setConfirmEnd] = useState(false);
  const listRef = useRef<HTMLOListElement>(null);
  const homeOnly = isHomeOnly(location.origin);
  const link = inviteLink(party.code, location.origin, homeOnly ? publicUrl : null);

  useEffect(() => {
    const l = listRef.current;
    if (l) l.scrollTop = l.scrollHeight;
  }, [party.chat.length]);

  const savePublic = (v: string) => {
    setPublicUrl(v);
    try {
      localStorage.setItem('reelforge.publicUrl', v.trim());
    } catch {
      /* ignore */
    }
  };

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(link);
      toast('Invite link copied');
    } catch {
      toast(link);
    }
  };
  const share = async () => {
    try {
      await navigator.share({ title: 'Join my watch party', text: `Watch with me on ReelForge (code ${party.code})`, url: link });
    } catch {
      /* closed the share sheet */
    }
  };

  const send = async (e: React.FormEvent) => {
    e.preventDefault();
    const t = text.trim();
    if (!t || sending) return;
    setSending(true);
    try {
      await party.sendChat(t);
      setText('');
    } catch (err) {
      toast((err as Error).message);
    } finally {
      setSending(false);
    }
  };

  return (
    <aside className="party-panel" aria-label="Watch party" onPointerDown={(e) => e.stopPropagation()} onKeyDown={(e) => e.stopPropagation()}>
      <header className="pp-head">
        <div>
          <h2>Watch party</h2>
          <span className="muted">Code <strong className="pp-code">{party.code}</strong></span>
        </div>
        <button className="pc-btn" onClick={onClose} aria-label="Close the party panel"><Icon.close /></button>
      </header>

      {!isGuest && (
        <section className="pp-invite" aria-label="Invite people">
          <div className="pp-link">
            <input className="input" readOnly value={link} aria-label="Invite link" onFocus={(e) => e.currentTarget.select()} />
          </div>
          <div className="pp-invite-actions">
            <button className="btn sm" onClick={copy}><Icon.copy /> Copy link</button>
            {typeof navigator.share === 'function' && <button className="btn sm ghost" onClick={share}><Icon.share /> Share</button>}
          </div>
          {homeOnly && (
            <label className="pp-public">
              <span>This page is open on your home address, which only works on your Wi-Fi. For friends elsewhere, put your internet address here:</span>
              <input className="input" placeholder="https://home.reelforge.stream" value={publicUrl} onChange={(e) => savePublic(e.target.value)} inputMode="url" />
            </label>
          )}
          <p className="hint">Anyone with the link can join, with or without an account. Guests only see this library, and their profile is deleted when the party ends.</p>
        </section>
      )}

      <section className="pp-people" aria-label="Who's here">
        <h3>{party.members.length === 1 ? 'Just you so far' : `${party.members.length} watching`}</h3>
        <ul>
          {party.members.map((m) => (
            <li key={m.UserId}>
              <span className="pp-avatar" aria-hidden="true">{m.Name.slice(0, 1).toUpperCase()}</span>
              <span className="pp-name">{m.Name}{norm(m.UserId) === norm(myId) ? ' (you)' : ''}</span>
              {m.IsHost && <span className="chip-tag ember">Host</span>}
              {m.IsGuest && <span className="chip-tag">Guest</span>}
              {m.Buffering && <span className="pp-loading">loading…</span>}
            </li>
          ))}
        </ul>
      </section>

      <section className="pp-chat" aria-label="Chat">
        <ol ref={listRef} className="pp-messages" aria-live="polite">
          {party.chat.length === 0 && <li className="pp-empty muted">Say hi. Messages show up for everyone, over the movie too.</li>}
          {party.chat.map((m: PartyEvent) => (
            <li key={m.Seq} className={norm(m.ByUserId) === norm(myId) ? 'mine' : undefined}>
              <span className="pp-by">{m.By}</span>
              <span className="pp-text">{m.Text}</span>
            </li>
          ))}
        </ol>
        <div className="pp-reactions" role="group" aria-label="Send a reaction">
          {REACTIONS.map((r) => (
            <button key={r} className="pp-react" onClick={() => party.react(r)} aria-label={`React ${r}`}>{r}</button>
          ))}
        </div>
        <form className="pp-compose" onSubmit={send}>
          <input className="input" value={text} onChange={(e) => setText(e.target.value)} maxLength={500} placeholder="Message everyone" aria-label="Message" enterKeyHint="send" />
          <button className="btn primary sm" type="submit" disabled={!text.trim() || sending} aria-label="Send"><Icon.send /></button>
        </form>
      </section>

      <footer className="pp-foot">
        {isHost ? (
          confirmEnd ? (
            <div className="pp-confirm">
              <span>End it for everyone?</span>
              <button className="btn sm danger" onClick={() => party.end().catch((e: Error) => toast(e.message))}>End party</button>
              <button className="btn sm ghost" onClick={() => setConfirmEnd(false)}>Cancel</button>
            </div>
          ) : (
            <button className="btn sm ghost" onClick={() => setConfirmEnd(true)}>End the party for everyone</button>
          )
        ) : (
          <button className="btn sm ghost" onClick={onLeave}>Leave the party</button>
        )}
      </footer>
    </aside>
  );
}
