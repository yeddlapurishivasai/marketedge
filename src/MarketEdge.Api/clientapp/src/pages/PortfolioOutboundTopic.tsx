import { useEffect, useState } from 'react';
import type { FormEvent } from 'react';
import { clearOutboundTopic, confirmOutboundTopic, testOutboundTopic } from '../portfolioOperationsApi';
import type { OutboundTopicDestination, TelegramSettings, TopicTestReceipt } from '../portfolioOperationsApi';
import type { PortfolioId } from '../portfoliosApi';

import { parseTopicLink } from '../telegramTopicLink';

type Props = {
  id: PortfolioId; banner: string; settings: TelegramSettings; disabled: boolean;
  write: <T>(action: () => Promise<T>, success: string, after?: (result: T) => void) => Promise<boolean>;
};

export function PortfolioOutboundTopic({ id, banner, settings, disabled, write }: Props) {
  const [link, setLink] = useState('');
  const [test, setTest] = useState<{ dest: OutboundTopicDestination; proof: TopicTestReceipt } | null>(null);
  const [expired, setExpired] = useState(false);
  useEffect(() => {
    if (!test) return;
    const timer = setTimeout(() => setExpired(true), Math.max(0, Date.parse(test.proof.expiresAt) - Date.now()));
    return () => clearTimeout(timer);
  }, [test]);
  const parsed = parseTopicLink(link);
  function send(event: FormEvent) {
    event.preventDefault();
    if (!parsed || disabled || !settings.botConfigured || settings.linked) return;
    const dest = { ...parsed, botVersion: settings.botVersion, routeVersion: settings.routeVersion };
    setTest(null);
    setExpired(false);
    void write(() => testOutboundTopic(id, dest),
      'Telegram accepted the test. Check that it appeared in the intended topic before saving.',
      proof => setTest({ dest, proof }));
  }
  return <section className="portfolio-ops-section" aria-label="Outbound Telegram topic">
    <h3>Send from Claw to a Telegram topic</h3>
    <p className="portfolio-ops-help">Choose where {banner} messages should go. Outbound setup needs no listener,
      webhook, account linking or schedule. Group members can read posts in the topic.</p>
    <p><strong>Saved destination: </strong>{settings.chatId && settings.messageThreadId
      ? `Group ${settings.chatId} · topic ${settings.messageThreadId}` : 'Not set'}</p>
    {settings.linked ? <p className="portfolio-muted">This bot already has an inbound account link. Manage its verified topic under optional inbound settings below.</p> : <>
      {settings.chatId && <button className="btn btn-outline btn-sm" type="button" disabled={disabled}
        onClick={() => { if (!disabled && confirm(`Remove the saved ${banner} outbound topic?`))
          void write(() => clearOutboundTopic(id, settings), 'Outbound destination removed.'); }}>Remove destination</button>}
      <ol>
        <li>Add your existing bot to a private Telegram group with Topics enabled. Give it permission to send messages.</li>
        <li>Open the {banner} topic (not General). Copy its topic link, or a message link that includes the topic ID.</li>
        <li>Paste the link below and send a plain test. Once you see it in the right topic, save the destination.</li>
      </ol>
      <form className="portfolio-fields" onSubmit={send}>
        <label className="portfolio-field portfolio-field-wide">
          <span className="form-label">{banner} topic link</span>
          <input type="url" className="form-input" placeholder="https://t.me/c/1234567890/42"
            autoComplete="off" maxLength={160} value={link} disabled={disabled || !settings.botConfigured}
            onChange={event => { setLink(event.target.value); setTest(null); setExpired(false); }} />
          {link && !parsed && <small role="alert">Use a private t.me/c/ topic link with a numeric topic ID greater than 1.</small>}
        </label>
        <button type="submit" className="btn btn-outline" disabled={disabled || !settings.botConfigured || !parsed}>Send test message</button>
      </form>
      {test && <div className="portfolio-ops-help">
        <p>{expired ? 'This test expired. Send another test before saving.'
          : `Did the test arrive in ${banner}? Saving will use group ${test.dest.chatId}, topic ${test.dest.messageThreadId} for this portfolio.`}</p>
        <button type="button" className="btn btn-primary" disabled={disabled || expired}
          onClick={() => { if (!disabled && !expired) void write(
            () => confirmOutboundTopic(id, test.dest, test.proof.receipt), 'Outbound topic saved.', () => setTest(null)); }}>
          I saw the test — save topic
        </button>
      </div>}
    </>}
    <p className="portfolio-muted">In the paired {banner} chat, send <strong>Force run again</strong> to update the watchlist.
      A successful run sends the resulting list to this topic, even when there are no new picks.
      To send the existing list without running the skill, ask “Send my current watchlist to my Telegram topic.”
      Saving a topic never runs a skill or forwards your conversation.</p>
  </section>;
}
