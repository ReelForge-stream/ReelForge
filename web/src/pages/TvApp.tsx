import { Link, useSearchParams } from 'react-router-dom';
import { Icon, useApi, useAsync } from '../lib/ui';

type AppInfo = { Version: string; RokuDownloadUrl: string; ReleaseUrl: string; AndroidDownloadUrl?: string; AndroidShortPath?: string };

/**
 * "Get the TV app": download link for the ReelForge Roku app that matches this server, and step-by-step
 * install instructions (Roku only allows store apps, plus one app installed in developer mode per TV).
 */
export default function TvApp() {
  const api = useApi();
  const app = useAsync(() => api.tvApp(), []);
  const [params, setParams] = useSearchParams();
  const which = params.get('tv') === 'google' ? 'google' : 'roku';

  return (
    <div className="page tv-app">
      <div className="page-head">
        <h1>Get the TV app</h1>
      </div>

      <div className="tv-pick" role="tablist" aria-label="Which TV">
        <button role="tab" aria-selected={which === 'roku'} className={which === 'roku' ? 'on' : ''} onClick={() => setParams({}, { replace: true })}>
          Roku TV or stick
        </button>
        <button role="tab" aria-selected={which === 'google'} className={which === 'google' ? 'on' : ''} onClick={() => setParams({ tv: 'google' }, { replace: true })}>
          Google TV / Android TV
        </button>
      </div>

      {which === 'roku' ? <RokuGuide app={app.data} isAdmin={api.isAdmin} /> : <GoogleGuide app={app.data} isAdmin={api.isAdmin} />}
    </div>
  );
}

function RokuGuide({ app, isAdmin }: { app: AppInfo | null | undefined; isAdmin: boolean }) {
  const v = app?.Version;
  const releases = 'https://github.com/ReelForge-stream/ReelForge/releases/latest';

  return (
    <>
      <section className="tv-app-hero">
        <span className="link-icon" aria-hidden="true"><Icon.tv /></span>
        <div>
          <h2>ReelForge for Roku</h2>
          <p className="muted">
            For Roku TVs (TCL, Hisense, onn and others) and Roku streaming sticks. It's the full ReelForge: your libraries, My List, the
            billboard, and sign-in with a QR code.
          </p>
          <div className="tv-app-actions">
            {app ? (
              <a className="btn primary" href={app.RokuDownloadUrl} download>
                <Icon.download /> Download ReelForge for Roku{v ? ` (${v})` : ''}
              </a>
            ) : (
              <a className="btn primary" href={releases} target="_blank" rel="noreferrer">
                <Icon.download /> Download ReelForge for Roku
              </a>
            )}
            {app && (
              <a className="btn ghost" href={app.ReleaseUrl} target="_blank" rel="noreferrer">
                Release notes
              </a>
            )}
          </div>
          <p className="hint">
            Download it on a computer on the same Wi-Fi or network as the TV. It's a .zip file: <strong>don't unzip it</strong>.
            {app && <> If the download says the file isn't there, use the <a href={releases} target="_blank" rel="noreferrer">latest release</a> instead.</>}
          </p>
        </div>
      </section>

      <section className="panel tv-app-why">
        <h3>Why it isn't in the Roku Channel Store</h3>
        <p className="muted">
          ReelForge runs on your own server, so it's installed straight onto the TV instead. Roku allows one app installed this way on each TV, and it
          stays installed, also after restarts. It takes about 5 minutes per TV, once.
        </p>
      </section>

      <ol className="tv-steps">
        <li>
          <h3>Turn on developer mode on the TV</h3>
          <p>With the TV's Roku remote, press these buttons in a row, one at a time:</p>
          <p className="tv-keys" aria-label="Home three times, Up twice, Right, Left, Right, Left, Right">
            <kbd>Home</kbd><kbd>Home</kbd><kbd>Home</kbd><kbd>↑</kbd><kbd>↑</kbd><kbd>→</kbd><kbd>←</kbd><kbd>→</kbd><kbd>←</kbd><kbd>→</kbd>
          </p>
          <ul>
            <li>A <strong>Developer Settings</strong> screen opens. Write down the address it shows, for example <code>http://192.168.1.57</code>.</li>
            <li>Choose <strong>Enable installer and restart</strong>, then accept the agreement.</li>
            <li>Make up a <strong>password</strong> and write it down. The username is always <code>rokudev</code>.</li>
            <li>The TV restarts.</li>
          </ul>
          <p className="hint">Nothing happens? Make sure you're on the TV's home screen first, and press the buttons a little slower.</p>
        </li>
        <li>
          <h3>Open the TV's installer page</h3>
          <p>
            On the computer with the download, open a web browser and type the address from step 1 (for example <code>http://192.168.1.57</code>)
            into the address bar. Sign in with the username <code>rokudev</code> and your password.
          </p>
          <p className="hint">Type <code>http://</code>, not https. If the page doesn't open, check that the computer and the TV are on the same network.</p>
        </li>
        <li>
          <h3>Install ReelForge</h3>
          <p>
            Click <strong>Upload</strong>, pick the <code>ReelForge-Roku…zip</code> file you downloaded, then click <strong>Install with zip</strong>.
            After a few seconds ReelForge opens on the TV. From now on it's in the TV's list of apps, like any other.
          </p>
          <p className="hint">"Install failed"? Make sure you picked the .zip as downloaded, not an unzipped folder.</p>
        </li>
        <li>
          <h3>Sign in</h3>
          <p>
            The app finds this server on your home network by itself; if it asks, type the server's address. Then scan the <strong>QR code</strong>{' '}
            on the TV with your phone's camera and tap <strong>Sign in</strong>. No typing with the remote. You can also{' '}
            <Link to="/link">type the TV's 6-digit code here</Link>.
          </p>
        </li>
      </ol>

      <section className="panel">
        <h3>Updates</h3>
        {isAdmin ? (
          <p className="muted">
            In <Link to="/manager/tvs">Media Manager › TVs</Link>, turn on automatic updates for each TV with its developer password from step 1. The
            server then installs every new version of the app on that TV by itself. Without it, repeat steps 2 and 3 with the new download.
          </p>
        ) : (
          <p className="muted">
            Whoever runs this server can switch on automatic updates for your TV, so new versions install by themselves. Otherwise, repeat steps 2 and
            3 with the new download.
          </p>
        )}
        <p className="hint">Several TVs? Do the steps on each one. Each TV needs developer mode turned on once.</p>
      </section>
    </>
  );
}

/**
 * Google TV / Android TV: the Play Store doesn't have ReelForge, so it's installed with the free Downloader app,
 * straight from this server (a short address typed with the remote). After that it updates itself.
 */
function GoogleGuide({ app, isAdmin }: { app: AppInfo | null | undefined; isAdmin: boolean }) {
  // Opened on the server itself (localhost)? The TV needs the server's network address instead.
  const onServer = /^(localhost|127\.|\[?::1)/.test(window.location.hostname);
  const host = onServer ? `<server address>${window.location.port ? `:${window.location.port}` : ''}` : window.location.host;
  const short = `${window.location.protocol === 'https:' ? 'https://' : ''}${host}${app?.AndroidShortPath ?? '/reelforge/tv/apk'}`;
  const homeOnly = /^(localhost|127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)/.test(window.location.hostname);

  return (
    <>
      <section className="tv-app-hero">
        <span className="link-icon" aria-hidden="true"><Icon.tv /></span>
        <div>
          <h2>ReelForge for Google TV</h2>
          <p className="muted">
            For Chromecast with Google TV, the Google TV Streamer, NVIDIA Shield, and Sony, TCL, Hisense and other TVs with Google TV or
            Android TV. Your libraries, My List, search and the player, made for the remote.
          </p>
          <div className="tv-app-actions">
            {app?.AndroidDownloadUrl && (
              <a className="btn ghost" href={app.AndroidDownloadUrl} download>
                <Icon.download /> Download the app file{app.Version ? ` (${app.Version})` : ''}
              </a>
            )}
          </div>
          <p className="hint">You don't need a computer for this: the TV downloads the app from this server by itself (step 4).</p>
        </div>
      </section>

      <section className="panel tv-app-why">
        <h3>Why it isn't in the Play Store</h3>
        <p className="muted">
          ReelForge runs on your own server, so the app is installed straight onto the TV instead. It's free, takes about 5 minutes per TV, and
          after that the app updates itself.
        </p>
      </section>

      <ol className="tv-steps">
        <li>
          <h3>Turn on developer mode on the TV</h3>
          <p>
            On the TV, open <strong>Settings › System › About</strong>. Scroll down to <strong>Android TV OS build</strong> and press OK on it{' '}
            <strong>7 times</strong>, until it says "You are now a developer".
          </p>
          <p className="hint">If the TV asks for your PIN, enter it. On older Android TV sets it's Settings › Device Preferences › About › Build.</p>
        </li>
        <li>
          <h3>Install Downloader</h3>
          <p>
            Open the <strong>Google Play Store</strong> on the TV, search for <strong>Downloader</strong> (the orange one by AFTVnews) and install
            it. It's free.
          </p>
        </li>
        <li>
          <h3>Let Downloader install apps</h3>
          <p>
            Open <strong>Settings › Apps › Security &amp; restrictions › Unknown sources</strong> and turn on <strong>Downloader</strong>.
          </p>
          <p className="hint">On some TVs Downloader asks for this itself the first time: choose Settings, turn it on, then press Back.</p>
        </li>
        <li>
          <h3>Download ReelForge from this server</h3>
          <p>Open Downloader, select the address box and type, with the remote:</p>
          <p className="tv-address"><code>{short}</code></p>
          <p>
            Press <strong>Go</strong>. When it's downloaded, choose <strong>Install</strong>, then <strong>Open</strong>. Downloader then offers to
            delete the file: choose <strong>Delete</strong>, it's not needed any more.
          </p>
          {onServer && <p className="hint">Replace &lt;server address&gt; with this computer's address on your network, for example 192.168.1.10 (shown in Windows under Settings › Network › Properties).</p>}
          {homeOnly && !onServer && <p className="hint">This address works when the TV is on the same network as the server, which is how you'll usually set it up.</p>}
          <p className="hint">"File not found"? This server's release doesn't include the Google TV app yet. {isAdmin ? 'See the note at the bottom.' : 'Ask whoever runs the server.'}</p>
        </li>
        <li>
          <h3>Sign in</h3>
          <p>
            ReelForge finds this server on your network by itself; if it asks, type the server's address (for example <code>{onServer ? '192.168.1.10:8096' : window.location.host}</code>).
            Then pick your profile and sign in.
          </p>
          <p className="hint">To find it later, it's in the TV's apps row. Press and hold it, then choose Move to put it up front.</p>
        </li>
      </ol>

      <section className="panel">
        <h3>Updates</h3>
        <p className="muted">
          The app updates itself: in ReelForge, open <strong>Settings › Check for updates</strong>. The first time, the TV asks to let ReelForge
          install apps: allow it once, and from then on updates take one click.
        </p>
        {isAdmin && (
          <p className="hint">
            For admins: the Google TV app is built with each release only once the app's signing key is saved in the GitHub repository's secrets
            (see <code>tv/android/README.md</code>, Signing). Every release must use the same key, or TVs can't update the app in place.
          </p>
        )}
      </section>
    </>
  );
}
