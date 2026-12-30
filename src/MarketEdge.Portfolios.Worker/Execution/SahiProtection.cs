using Microsoft.EntityFrameworkCore;

namespace MarketEdge.Portfolios.Worker.Execution;

internal sealed partial class IndiaExecution
{
    private sealed partial class AccountFlow
    {
        private async Task<ExecutionResult> ReconcileSahiAsync(SahiBroker sahi, ILiveStop live, ExecutionOrder entry, bool final)
        {
            if (IndiaDay.Date(Now) != approval.SessionDate) return await SaveAsync("ManualReconciliationRequired");
            var child = _intent.Orders.SingleOrDefault(o => o.Leg == "Child");
            var placing = child == null;
            var emergency = _intent.Orders.SingleOrDefault(o => o.Leg == "Exit");
            var stop = _intent.Protection;
            if (emergency != null)
            {
                var sale = await ObserveAsync(emergency);
                if (sale == null) return await SaveAsync("ExitUnknown");
                if (!sale.Final) return await SaveAsync("ExitPending");
                if (await sahi.NetAsync(_intent.Symbol, ct) != 0) return await SaveAsync("ResidualExposure");
                return await SahiFlatAsync(live, entry);
            }
            var average = entry.AveragePrice!.Value;
            if (!SahiBroker.Prices(approval, average, _intent.TickSize, out var prices))
                return stop == null ? await EmergencyAsync(live, entry.Filled, final) : await SaveAsync("ProtectionReviewRequired");
            if (child == null)
            {
                if (stop != null) return await SaveAsync("ProtectionUnknown");
                if (await sahi.NetAsync(_intent.Symbol, ct) != entry.Filled) return await SaveAsync("PositionMismatch");
                stop = _intent.Protection = new Protection
                {
                    IntentId = _intent.Id, CreatedAt = Now, Units = entry.Filled, LastPrice = decimal.Round(average, 4),
                    StopTrigger = prices.Trigger, StopLimit = prices.Limit, TargetTrigger = prices.Target, TargetLimit = prices.Target
                };
                // Sahi order IDs are strings and may exceed the numeric Kite GTT ID column.
                child = new ExecutionOrder { IntentId = _intent.Id, Leg = "Child", Units = entry.Filled,
                    LimitPrice = prices.Limit, CreatedAt = Now };
                _intent.Orders.Add(child);
                await SaveAsync("ProtectionSubmitting");
                try
                {
                    child.BrokerOrderId = await sahi.PlaceStopAsync(_intent.Symbol, child.Units, prices, ct);
                }
                catch (BrokerRejection)
                {
                    child.Status = "Rejected";
                    stop.Status = "rejected";
                    await SaveAsync("StopRejected");
                    return await EmergencyAsync(live, entry.Filled, final);
                }
                child.Status = "Acknowledged";
                await SaveAsync("ProtectionAcknowledged");
            }
            if (stop == null) return await SaveAsync("ProtectionUnknown");
            if (child.BrokerOrderId == null)
                return child.Status == "Rejected" ? await EmergencyAsync(live, entry.Filled, final) : await SaveAsync("ProtectionUnknown");

            var sell = await sahi.ReadAsync(_intent.Symbol, child, ct);
            var isTarget = sell.Type == "LMT" && sell.Price == stop.TargetLimit && sell.Trigger == 0;
            var isStop = sell.Type == "SL-LMT" && sell.Price == stop.StopLimit && sell.Trigger == stop.StopTrigger;
            var triggered = sell.Type == "LMT" && sell.Price == stop.StopLimit;
            if ((!isTarget && !isStop && !triggered) || sell.Units != child.Units)
                return await SaveAsync("ProtectionMismatch");
            child.LimitPrice = sell.Price;
            ApplySnapshot(child, sell.Snapshot);
            var net = await sahi.NetAsync(_intent.Symbol, ct);
            if (net < 0 || net > entry.Filled - child.Filled) return await SaveAsync("PositionMismatch");
            if (sell.Snapshot.Final)
            {
                stop.Status = child.Status == "Rejected" ? "rejected" : child.Status == "Cancelled" ? "cancelled" : child.Status;
                if (!final) return await SaveAsync("CheckTriggeredPartial");
                if (net == 0) return await SahiFlatAsync(live, entry);
                if (child.Status is "Rejected" or "Cancelled" && net == entry.Filled - child.Filled)
                    return await EmergencyAsync(live, net, final);
                return await SaveAsync("ResidualExposure");
            }
            if (net == 0)
            {
                if (child.CancelRequestedAt == null)
                {
                    child.CancelRequestedAt = Now;
                    await SaveAsync("ResidualStopCancelRequested");
                    await sahi.CancelAsync(child.BrokerOrderId, ct);
                }
                return await SaveAsync("ResidualStopCancelRequested");
            }
            if (!sell.Placed) return await SaveAsync("ProtectionAwaitingExchange");
            if (stop.Status == "TargetRequested" && !isTarget || stop.Status == "StopRequested" && !isStop)
                return await SaveAsync("ModificationUnconfirmed");
            if (net < entry.Filled - child.Filled && await live.ExternalSalesAsync(_intent, entry, net, ct) == null)
                return await SaveAsync("PositionMismatch");
            if (triggered || isStop && child.Filled > 0 && stop.Status != "StopRequested")
            {
                stop.Status = "triggered";
                return await SaveAsync("TriggeredUnfilled");
            }

            var total = checked(net + child.Filled);
            if (isTarget)
            {
                // A limit that did not fill at the target must not silently replace downside protection.
                stop.Status = "TargetWorking";
                return await ChangeSahiExitAsync(sahi, child, stop, total, average, prices, false);
            }
            stop.Status = "active";
            if (total != child.Units || prices.Trigger != stop.StopTrigger || prices.Target != stop.TargetTrigger)
                return await ChangeSahiExitAsync(sahi, child, stop, total, average, prices, false);
            if (!final) return await SaveAsync("PartialEntryProtected");
            // Entry preflight already consumed this second's Sahi quote budget.
            if (placing || approval.RevokedAt != null || approval.ExpiresAt <= Now || approval.SessionVersion != _route.SessionVersion)
                return await SaveAsync("Protected");
            var quote = await sahi.QuoteAsync(_intent.InstrumentId, execution._clock, ct);
            if (quote.Last <= prices.Trigger) return await SaveAsync("CheckStopExecution");
            if (quote.Last < prices.Target || quote.Bid < prices.Target || quote.BidUnits < net)
                return await SaveAsync("Protected");
            if (!await sahi.OnlySellAsync(_intent.Symbol, child, prices, ct) ||
                await sahi.NetAsync(_intent.Symbol, ct) != net ||
                !await db.Approved(approval.Day).AnyAsync(a => a.Id == approval.Id && a.Version == approval.Version &&
                    a.RevokedAt == null && a.ExpiresAt > Now, ct) || !Fresh(quote.At))
                return await SaveAsync("TargetBlocked");
            return await ChangeSahiExitAsync(sahi, child, stop, total, average, prices, true);
        }

        private async Task<ExecutionResult> ChangeSahiExitAsync(SahiBroker broker, ExecutionOrder sell, Protection stop,
            int total, decimal average, SahiBroker.Levels prices, bool target)
        {
            if (total <= sell.Filled || total % _intent.LotSize != 0) return await SaveAsync("PositionMismatch");
            stop.Status = target ? "TargetRequested" : "StopRequested";
            stop.Units = sell.Units = total;
            stop.LastPrice = decimal.Round(average, 4);
            stop.StopTrigger = prices.Trigger;
            stop.StopLimit = prices.Limit;
            stop.TargetTrigger = stop.TargetLimit = prices.Target;
            var result = await SaveAsync(stop.Status);
            await broker.ModifySellAsync(sell.BrokerOrderId!, total, prices, target, ct);
            // Keep the request pending until a new order-book snapshot verifies the change.
            return result;
        }

        private async Task<ExecutionResult> SahiFlatAsync(ILiveStop live, ExecutionOrder entry)
        {
            var sells = _intent.Orders.Where(o => o.Leg != "Entry").ToArray();
            var sold = sells.Sum(o => o.Filled);
            if (sold > entry.Filled) return await SaveAsync("PositionMismatch");
            var external = sold == entry.Filled ? 0m : await live.ExternalSalesAsync(_intent, entry, 0, ct);
            if (!external.HasValue) return await SaveAsync("ExternalClosure");
            _intent.GrossInr = external.Value + sells.SelectMany(o => o.Fills).Sum(f => f.Units * f.Price)
                - entry.Fills.Sum(f => f.Units * f.Price);
            return await SaveAsync("Flat", true);
        }
    }
}
