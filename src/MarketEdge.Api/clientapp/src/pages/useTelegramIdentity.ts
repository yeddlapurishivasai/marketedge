import { useEffect, useState } from 'react';
import { fetchTelegramIdentity, type CatalogDestination, type PortfolioCatalog, type TelegramIdentity } from '../portfolioCatalogApi';

export function useTelegramIdentity(catalog?: PortfolioCatalog) {
  const [result, setResult] = useState<{ catalog: PortfolioCatalog; identity?: TelegramIdentity }>();

  useEffect(() => {
    if (!catalog?.botConfigured) return;
    const controller = new AbortController();
    const { signal } = controller;
    void fetchTelegramIdentity(signal).then(identity => {
      if (!signal.aborted) setResult({ catalog, identity: identity.botVersion === catalog.botVersion ? identity : undefined });
    }, () => { if (!signal.aborted) setResult({ catalog }); });
    return () => controller.abort();
  }, [catalog]);

  const loaded = result && result.catalog === catalog;
  const identity = loaded ? result.identity : undefined;
  const bot = !loaded ? 'Loading bot details…'
    : !identity ? 'Bot details unavailable. Refresh to try again.'
    : identity.name && identity.username ? `${identity.name} (@${identity.username}) · Bot ID ${identity.botId}`
    : `Bot ID ${identity.botId} · Telegram could not verify this bot. Check the saved token.`;

  function group(topic: CatalogDestination) {
    if (topic.botVersion !== catalog?.botVersion) return 'Re-test this topic with the current bot';
    if (!loaded) return 'Loading group name…';
    return identity?.groupTitles[topic.chatId] ?? 'Group name unavailable';
  }
  return { bot, group };
}
