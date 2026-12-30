namespace MarketEdge.Portfolios.Worker.Execution;

internal sealed partial class IndiaExecution
{
    private sealed partial class AccountFlow
    {
        private async Task<ExecutionResult?> ProtectLiveAsync(ILiveStop live, ExecutionOrder entry, bool final)
        {
            var stop = _intent.Protection;
            if (stop != null)
            {
                if (stop.TriggerId == null)
                {
                    if (stop.Status == "rejected") return await EmergencyAsync(live, entry.Filled, final);
                    return await SaveAsync("ProtectionUnknown");
                }
                var trigger = await ReadTriggerAsync(stop);
                if (trigger.Status == "triggered") return final ? null : await SaveAsync("CheckTriggeredPartial");
                if (trigger.Status != "active" && !Removed(stop) && trigger.Status is not ("rejected" or "disabled" or "expired"))
                    return await SaveAsync("ProtectionReviewRequired");
            }
            var net = await _broker.NetAsync(_intent.Symbol, ct);
            if (net != entry.Filled)
            {
                if (!final || await live.ExternalSalesAsync(_intent, entry, net, ct) is not decimal credit)
                    return await SaveAsync("PositionMismatch");
                if (net == 0)
                {
                    if (stop?.Status == "active") await RemoveAsync(stop);
                    if (stop != null && !Removed(stop)) return await SaveAsync("ResidualProtection");
                    _intent.GrossInr = credit - entry.Fills.Sum(f => f.Price * f.Units);
                    return await SaveAsync("Flat", true);
                }
            }
            if (stop != null && stop.Status != "active")
                return await EmergencyAsync(live, net, final);
            if (!LiveAccount.StopPrices(approval, entry.AveragePrice!.Value, _intent.TickSize, out var triggerPrice, out var limit)
                || net % _intent.LotSize != 0)
                return await EmergencyAsync(live, net, final);
            if (stop != null && stop.Units == net && stop.StopTrigger == triggerPrice && stop.StopLimit == limit)
                return await SaveAsync(final ? "Protected" : "PartialEntryProtected");
            var last = await live.LastAsync(_intent.Symbol, ct);
            if (last <= triggerPrice) return await EmergencyAsync(live, net, final);
            stop ??= _intent.Protection = new Protection { IntentId = _intent.Id, CreatedAt = Now };
            stop.Units = net;
            stop.LastPrice = last;
            stop.StopTrigger = triggerPrice;
            stop.StopLimit = limit;
            stop.Status = "Submitting";
            await SaveAsync("ProtectionSubmitting");
            try
            {
                stop.TriggerId = await _broker.ProtectAsync(_intent.Symbol, stop, ct);
            }
            catch (BrokerRejection)
            {
                if (stop.TriggerId.HasValue) return await SaveAsync("ProtectionResizeRejected");
                stop.Status = "rejected";
                await SaveAsync("StopRejected");
                return await EmergencyAsync(live, net, final);
            }
            await SaveAsync("ProtectionAcknowledged");
            var verified = await ReadTriggerAsync(stop);
            if (verified.Status == "active") return await SaveAsync(final ? "Protected" : "PartialEntryProtected");
            if (verified.Status is "disabled" or "rejected" or "expired" || Removed(stop))
                return await EmergencyAsync(live, net, final);
            return await SaveAsync("ProtectionReviewRequired");
        }

        private async Task<ExecutionResult> EmergencyAsync(ILiveStop live, int units, bool final)
        {
            if (!final) return await SaveAsync("EmergencyAwaitingCancel");
            var stop = _intent.Protection;
            if (stop?.Status == "active") await RemoveAsync(stop);
            if (stop != null && !Removed(stop) && stop.Status is not ("rejected" or "disabled" or "expired"))
                return await SaveAsync("ResidualProtection");
            var limit = await live.EmergencyLimitAsync(_intent, ct);
            if (limit <= 0 || !await live.ClearToExitAsync(_intent.Symbol, ct) || await _broker.NetAsync(_intent.Symbol, ct) != units)
                return await SaveAsync("EmergencyReviewRequired");
            await SubmitAsync("Exit", units, limit);
            return await SaveAsync("ExitPending");
        }
    }
}
