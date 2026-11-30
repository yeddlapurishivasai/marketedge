import { useCallback, useRef, useState } from 'react';
import { fetchTelegramDeliveries, queueTelegramTest } from '../portfolioOperationsApi';
import type { TelegramTestReceipt } from '../portfolioOperationsApi';
import type { PortfolioId } from '../portfoliosApi';
import { displayTime } from '../portfolioDisplay';
import { OperationsStatus } from './PortfolioOperationsStatus';
import { useOwnerOperations } from './portfolioOperationsState';

const testStatus: Record<TelegramTestReceipt['status'], string> = {
  pending: 'Queued',
  claimed: 'Picked up by the listener',
  sending: 'Sending',
  sent: 'Sent successfully',
  failed: 'Failed',
  uncertain: 'Uncertain — check the topic before sending again',
  canceled: 'Canceled',
};

export function PortfolioTelegramDelivery({ id, canTest }: {
  id: PortfolioId; canTest: boolean;
}) {
  const load = useCallback((signal: AbortSignal) => fetchTelegramDeliveries(id, signal), [id]);
  const query = useOwnerOperations(load);
  const request = useRef<string | null>(null);
  const [test, setTest] = useState<{ requestId: string; receipt: TelegramTestReceipt } | null>(null);
  const data = query.data;
  const actionsDisabled = !canTest || query.loading || query.pending;

  function submitTest() {
    if (actionsDisabled) return;
    void query.write(async () => {
      const requestId = request.current ??= crypto.randomUUID();
      return { requestId, receipt: await queueTelegramTest(id, requestId) };
    }, 'Test request accepted. Check its status to confirm delivery.', result => {
      request.current = null;
      setTest(result);
    });
  }

  function checkTest() {
    if (!test || actionsDisabled) return;
    const { requestId } = test;
    void query.write(() => queueTelegramTest(id, requestId), '', receipt => setTest({ requestId, receipt }));
  }

  return <section className="portfolio-ops-section" aria-label="Telegram delivery">
    <div className="portfolio-ops-header">
      <div><h3>Delivery and test message</h3><p className="portfolio-muted">Sending is separate from the paper run.</p></div>
      <button className="btn btn-outline btn-sm" type="button" disabled={query.loading || query.pending}
        onClick={query.refresh} aria-label="Refresh Telegram delivery">Refresh</button>
    </div>
    <OperationsStatus {...query} />
    {data && <>
      <dl className="portfolio-ops-facts">
        <div><dt>Pending</dt><dd>{data.pending}</dd></div>
        <div><dt>Failed</dt><dd>{data.failed}</dd></div>
        <div><dt>Uncertain</dt><dd>{data.uncertain}</dd></div>
        <div><dt>Last success (any notification)</dt><dd>{data.lastSuccessAt ? displayTime(data.lastSuccessAt) : 'None recorded'}</dd></div>
      </dl>
      {data.uncertain > 0 && <p className="portfolio-muted">An uncertain send may have reached Telegram. Check the topic before sending again.</p>}
      {!canTest && <p className="portfolio-muted">Enable a verified topic before queuing a test.</p>}
      {test && <p className="portfolio-muted" role="status">Test status: {testStatus[test.receipt.status]} · {test.receipt.deliveryId}</p>}
      <div className="portfolio-actions">
        <button className="btn btn-outline" type="button" disabled={actionsDisabled} onClick={submitTest}>Queue test message</button>
        {test && <button className="btn btn-outline" type="button" disabled={actionsDisabled} onClick={checkTest}>Check test status</button>}
      </div>
    </>}
  </section>;
}
