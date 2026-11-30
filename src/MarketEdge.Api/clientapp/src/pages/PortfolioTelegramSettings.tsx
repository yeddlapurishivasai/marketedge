import { useCallback, useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { fetchTelegramSettings, issueTelegramChallenge, saveTelegramSettings } from '../portfolioOperationsApi';
import type { TelegramChallenge, TelegramSettings, TelegramSettingsWrite } from '../portfolioOperationsApi';
import type { PortfolioId } from '../portfoliosApi';
import { displayMarket, displayTime } from '../portfolioDisplay';
import { OperationsHeader, OperationsStatus } from './PortfolioOperationsStatus';
import { PortfolioTelegramDelivery } from './PortfolioTelegramDelivery';
import { PortfolioOutboundTopic } from './PortfolioOutboundTopic';
import { useOwnerOperations } from './portfolioOperationsState';

type SettingsSave = (data: TelegramSettingsWrite, success: string) => void;
type ActiveChallenge = TelegramChallenge & { botVersion: number; routeVersion: number; linked: boolean };

function settingsValues(settings: TelegramSettings): TelegramSettingsWrite {
  const { botVersion, routeVersion, enabled, notifyPlans, notifyTrades } = settings;
  return { botVersion, routeVersion, enabled, notifyPlans, notifyTrades };
}

function BotSetup({ settings, disabled, save }: { settings: TelegramSettings; disabled: boolean; save: SettingsSave }) {
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (disabled) return;
    const form = event.currentTarget;
    const token = String(new FormData(form).get('token') ?? '').trim();
    if (!token) return;
    if (settings.botConfigured && !confirm('Rotate the shared bot token? This disables Telegram routes for this owner until setup is verified again.')) return;
    form.reset();
    save({ ...settingsValues(settings), enabled: false, token }, 'Bot credential saved. Test and save the topic for this portfolio.');
  }
  return <section className="portfolio-ops-section" aria-label="Bot credential">
    <h3>Shared Telegram bot</h3>
    <p className="portfolio-muted">This bot is shared across your portfolios. The token can be replaced, but it is never shown again.</p>
    <form onSubmit={submit} autoComplete="off">
      <fieldset className="portfolio-fields" disabled={disabled}>
        <label className="portfolio-field">
          <span className="form-label">{settings.botConfigured ? 'Replacement bot token' : 'Bot token'}</span>
          <input className="form-input" type="password" autoComplete="new-password" name="token"
            autoCapitalize="none" spellCheck={false} required maxLength={145}
            pattern="[1-9][0-9]{0,15}:[A-Za-z0-9_\-]{20,128}" />
          <small className="portfolio-muted">Paste the token from BotFather, not the bot username.</small>
        </label>
      </fieldset>
      <div className="portfolio-actions">
        <button className="btn btn-outline" type="submit" disabled={disabled}>
          {settings.botConfigured ? 'Rotate bot token' : 'Save bot token'}
        </button>
      </div>
    </form>
  </section>;
}

function ChallengeInstructions({ challenge, onDismiss }: { challenge: TelegramChallenge; onDismiss: () => void }) {
  const command = `${challenge.kind === 'owner' ? '/link' : '/bind'} ${challenge.code}`;
  return <div className="portfolio-ops-help">
    <p>{challenge.kind === 'owner'
      ? 'Send this once in your private chat with the bot. Never send the owner-link code to the group.'
      : 'From your linked account, send this in the exact forum topic for this portfolio, not in General. If needed, address the bot as /bind@YourBotName.'}</p>
    <p><code>{command}</code></p>
    <p className="portfolio-muted">Expires {displayTime(challenge.expiresAt)}. After sending, refresh Telegram settings to check the result.</p>
    <button className="btn btn-ghost btn-sm" type="button" onClick={onDismiss}>Hide code</button>
  </div>;
}

function TelegramPreferences({ settings, verified, disabled, save }: {
  settings: TelegramSettings; verified: boolean; disabled: boolean; save: SettingsSave;
}) {
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (disabled) return;
    const form = new FormData(event.currentTarget);
    const enabled = verified && form.has('enabled');
    const values = { ...settingsValues(settings), enabled, notifyPlans: form.has('notifyPlans'), notifyTrades: form.has('notifyTrades') };
    if (enabled && !settings.enabled && !confirm('Enable Telegram for this topic? Group members may be able to read posts.')) return;
    save(values, 'Telegram preferences saved.');
  }

  return <section className="portfolio-ops-section" aria-label="Notification preferences">
    <h3>4. Choose notifications</h3>
    <p className="portfolio-muted">
      Published plans and approved additions distinguish what was added from what was retained.
      An unpublished preview does not change the watchlist or send a publication notification.
    </p>
    {!verified && <p className="portfolio-muted">Link the owner and verify this portfolio’s topic before enabling Telegram.</p>}
    <form onSubmit={submit}>
      <fieldset className="portfolio-fields portfolio-ops-options" disabled={disabled}>
        <label className="portfolio-checkbox">
          <input type="checkbox" name="enabled" defaultChecked={verified && settings.enabled} disabled={!verified} /> Enable Telegram for this portfolio
        </label>
        <label className="portfolio-checkbox">
          <input type="checkbox" name="notifyPlans" defaultChecked={settings.notifyPlans} /> Published plans and approved additions
        </label>
        <label className="portfolio-checkbox">
          <input type="checkbox" name="notifyTrades" defaultChecked={settings.notifyTrades} /> Committed paper Swing runs, including no-action results
        </label>
      </fieldset>
      <button className="btn btn-primary" type="submit" disabled={disabled}>Save Telegram preferences</button>
    </form>
  </section>;
}

export function PortfolioTelegramSettings({ id, market, disabled }: { id: PortfolioId; market: string; disabled: boolean }) {
  const read = useCallback((signal: AbortSignal) => fetchTelegramSettings(id, signal), [id]);
  const query = useOwnerOperations(read);
  const [challenge, setChallenge] = useState<ActiveChallenge | null>(null);
  const settings = query.data;
  const banner = `${market === 'us' ? 'US' : displayMarket(market)} Swing`;
  const cloudInbox = id === '0cc8d4e0-b32f-4008-a30c-49e0920f3e62' || id === 'e415ea48-a5ab-4759-a004-95be7bfe63c8';
  const verified = !!(settings?.botConfigured && settings.linked && settings.chatId != null
    && settings.messageThreadId != null && settings.messageThreadId > 1);
  const busy = disabled || query.loading || query.pending;
  const currentChallenge = challenge && settings && !query.readError && challenge.botVersion === settings.botVersion
    && challenge.routeVersion === settings.routeVersion && challenge.linked === settings.linked ? challenge : null;

  useEffect(() => {
    if (!challenge) return;
    const timer = setTimeout(() => setChallenge(null), Math.max(0, Date.parse(challenge.expiresAt) - Date.now()));
    return () => clearTimeout(timer);
  }, [challenge]);

  function start(kind: TelegramChallenge['kind']) {
    if (!settings || busy) return;
    setChallenge(null);
    void query.write(() => issueTelegramChallenge(id, kind, settings), '', result => {
      setChallenge({ ...result, botVersion: settings.botVersion, routeVersion: settings.routeVersion, linked: settings.linked });
    });
  }

  function save(data: TelegramSettingsWrite, success: string) {
    if (busy) return;
    setChallenge(null);
    void query.write(() => saveTelegramSettings(id, data), success);
  }

  return <section className="card portfolio-panel portfolio-operations" aria-label="Telegram settings">
    <OperationsHeader title="Telegram settings" refreshing={query.loading} busy={query.pending} onRefresh={query.refresh}>
      {banner} · Outbound topic setup
    </OperationsHeader>
    <OperationsStatus {...query} />
    {settings && <>
      <p><strong>Bot credential: </strong>{settings.botConfigured ? 'Configured (hidden) — use your existing bot.' : 'Not configured'}</p>
      <details open={!settings.botConfigured}>
        <summary>{settings.botConfigured ? 'Manage shared bot credential (optional)' : 'Set up the shared bot'}</summary>
        <BotSetup settings={settings} disabled={busy} save={save} />
      </details>
      <PortfolioOutboundTopic key={`${id}:${settings.botVersion}:${settings.routeVersion}`} id={id} banner={banner}
        settings={settings} disabled={busy} write={query.write} />
      {cloudInbox && <section className="portfolio-ops-section">
        <h3>Run Claw skills from Telegram</h3>
        <p>Only your linked Telegram account can run skills in the saved topics. Nothing typed in General runs a skill.</p>
        {!settings.linked ? <>
          <p>After saving your topics, link once in a private message to the bot. Your saved topics in the same group are kept and enabled.</p>
          <button type="button" className="btn btn-primary" disabled={busy || !settings.chatId} onClick={() => start('owner')}>Link my Telegram account</button>
          {currentChallenge?.kind === 'owner' && <ChallengeInstructions challenge={currentChallenge} onDismiss={() => setChallenge(null)} />}
        </> : <p>{settings.enabled ? 'Ready for commands in this topic.' : 'Commands disabled for this topic.'}</p>}
        <p><code>/ask your question</code> reads the watchlist; <code>/watchlist</code> updates it and sends the result;
          {' '}<code>/paper</code> evaluates paper trades; <code>/schedule</code> reads upcoming windows.
          In a group, address the command to your bot if needed (for example, <code>/watchlist@YourBotName</code>).</p>
      </section>}
      <details className="portfolio-ops-section">
      <summary>Optional: receive commands in Telegram and deliver scheduled notifications</summary>
      <p className="portfolio-ops-help">Only this incoming-command and notification workflow needs a running listener, an owner link and a bound topic.
        Linking or relinking resets the shared bot’s topic bindings.</p>
      <dl className="portfolio-ops-facts">
        <div><dt>Telegram</dt><dd>{settings.enabled && verified ? 'Enabled' : 'Disabled'}</dd></div>
        <div><dt>Bot credential</dt><dd>{settings.botConfigured ? 'Configured (hidden)' : 'Not configured'}</dd></div>
        <div><dt>Listener heartbeat</dt><dd>{settings.heartbeatAt ? displayTime(settings.heartbeatAt) : 'None recorded'}</dd></div>
      </dl>
      {!settings.heartbeatAt && <p className="portfolio-muted">The trusted Claw listener must be running to verify and send messages.</p>}
      {!cloudInbox && <section className="portfolio-ops-section" aria-label="Link Telegram owner">
        <h3>2. Link your Telegram account</h3>
        <p className="portfolio-muted">{settings.linked ? `Linked Telegram user ID: ${settings.senderId}` : 'No Telegram user is linked. The listener verifies the numeric user ID from a private chat.'}</p>
        <div className="portfolio-actions">
          <button className="btn btn-outline" type="button" disabled={busy || !settings.botConfigured} onClick={() => {
            if (!settings.linked || confirm('Generate a code to relink the owner? Completing the link disables this bot’s routes until they are verified again.')) start('owner');
          }}>
            {settings.linked ? 'Generate owner relink code' : 'Generate owner link code'}
          </button>
        </div>
        {currentChallenge?.kind === 'owner' && <ChallengeInstructions challenge={currentChallenge} onDismiss={() => setChallenge(null)} />}
      </section>}
      <section className="portfolio-ops-section" aria-label={`${banner} topic binding`}>
        <h3>3. Verify the {banner} topic</h3>
        <p className="portfolio-muted">{verified ? `Verified group ${settings.chatId}, topic ${settings.messageThreadId}.`
          : 'No verified topic. Only the linked owner can verify a topic; the General topic is not supported.'}</p>
        <div className="portfolio-actions">
          <button className="btn btn-outline" type="button" disabled={busy || !settings.botConfigured || !settings.linked}
            onClick={() => {
              if (!verified || confirm('Generate a code to verify a new topic? Completing verification disables the route until you enable it again.')) start('topic');
            }}>{verified ? 'Generate rebind code' : 'Generate topic verification code'}</button>
        </div>
        {currentChallenge?.kind === 'topic' && <ChallengeInstructions challenge={currentChallenge} onDismiss={() => setChallenge(null)} />}
      </section>
      <TelegramPreferences key={`${settings.botVersion}:${settings.routeVersion}`} settings={settings} verified={verified}
        disabled={busy || !settings.botConfigured} save={save} />
      <PortfolioTelegramDelivery key={`${settings.botVersion}:${settings.routeVersion}`} id={id} canTest={!busy && verified && settings.enabled} />
      </details>
    </>}
  </section>;
}
