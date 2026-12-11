import { useContext, useEffect, useState } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';
import { defaultServer, isDemo, joinPartyAsGuest, partyPreview, saveSession } from '../lib/api';
import type { PartyPreview, Session } from '../lib/types';
import { ApiContext, Icon, Logo } from '../lib/ui';

/** The code in /party/<code>. */
export function partyCodeFromPath(pathname: string): string | null {
  const m = /\/party\/([A-Za-z0-9]{4,10})\/?$/.exec(pathname);
  return m ? m[1].toUpperCase() : null;
}

/**
 * The invite page (/party/<code>). Signed in: shows the party and joins it. Not signed in: join as a guest with
 * just a name (the server makes a temporary profile), or sign in with your own profile instead.
 */
export default function PartyJoin({ onGuest, onSignIn }: { onGuest?: (s: Session) => void; onSignIn?: () => void }) {
  const api = useContext(ApiContext);
  const nav = useNavigate();
  const location = useLocation();
  const code = partyCodeFromPath(location.pathname) ?? '';
  const left = new URLSearchParams(location.search).has('left');
  const server = api?.session.server ?? defaultServer();
  const [preview, setPreview] = useState<PartyPreview | null>(null);
  const [gone, setGone] = useState<string | null>(null);
  const [name, setName] = useState(() => {
    try {
      return localStorage.getItem('reelforge.guestName') ?? '';
    } catch {
      return '';
    }
  });
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);

  // A guest profile from another party is no use here
  const staleGuest = api?.session.guest && api.session.guest.code !== code;
  useEffect(() => {
    if (staleGuest) {
      saveSession(null);
      window.location.reload();
    }
  }, [staleGuest]);

  useEffect(() => {
    if (!code) return;
    partyPreview(server, code)
      .then(setPreview)
      .catch((e: Error) => setGone(e.message));
  }, [server, code]);

  const go = (itemId: string) => nav(`/play/${itemId}?party=${code}`, { replace: true });

  const joinAsGuest = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!preview || !name.trim()) return;
    setBusy(true);
    setProblem(null);
    try {
      try {
        localStorage.setItem('reelforge.guestName', name.trim());
      } catch {
        /* ignore */
      }
      const s = await joinPartyAsGuest(server, code, name.trim());
      onGuest?.(s);
      go(preview.ItemId);
    } catch (err) {
      setProblem((err as Error).message);
      setBusy(false);
    }
  };

  const backdrop = preview && !isDemo ? `${server}/Items/${preview.BackdropItemId ?? preview.ItemId}/Images/Backdrop?maxWidth=1600&quality=80` : null;

  return (
    <div className="party-join">
      {backdrop && <img className="pj-backdrop" src={backdrop} alt="" onError={(e) => (e.currentTarget.style.display = 'none')} />}
      <div className="pj-shade" aria-hidden="true" />
      <main className="pj-card">
        <div className="pj-brand"><Logo /><span>ReelForge</span></div>
        {gone ? (
          <>
            <h1>That watch party has ended</h1>
            <p className="muted">{gone.includes('code') ? 'It ended, or the code in the link is wrong. Ask for a new link.' : gone}</p>
            {api && !api.session.guest && <button className="btn primary" onClick={() => nav('/', { replace: true })}>Go to ReelForge</button>}
          </>
        ) : !preview ? (
          <p className="muted">Looking for the party…</p>
        ) : (
          <>
            <p className="pj-kicker"><Icon.party /> {left ? 'You left the watch party' : `${preview.HostName} invited you to a watch party`}</p>
            <h1>{preview.Title ?? 'Watch party'}</h1>
            {preview.Subtitle && <p className="pj-sub">{preview.Subtitle}</p>}
            <p className="muted">{preview.People === 1 ? `${preview.HostName} is waiting` : `${preview.People} people watching`} · code <strong>{code}</strong></p>

            {api && !staleGuest ? (
              <button className="btn primary pj-go" onClick={() => go(preview.ItemId)} autoFocus>
                <Icon.play /> {left || api.session.guest ? 'Back to the party' : 'Join the party'}
              </button>
            ) : (
              <form className="pj-form" onSubmit={joinAsGuest}>
                <label>
                  <span>Your name</span>
                  <input className="input" value={name} onChange={(e) => setName(e.target.value)} maxLength={30} autoComplete="nickname" autoFocus required placeholder="So people know who joined" />
                </label>
                <button className="btn primary pj-go" type="submit" disabled={busy || !name.trim()}>
                  <Icon.play /> {busy ? 'Joining…' : 'Join as a guest'}
                </button>
                {problem && <p className="hint agent-error" role="alert">{problem}</p>}
                {onSignIn && (
                  <button type="button" className="link-btn" onClick={onSignIn}>
                    Have a profile on this server? Sign in instead
                  </button>
                )}
              </form>
            )}
          </>
        )}
      </main>
    </div>
  );
}
