namespace MarketEdge.Portfolios.Worker.Execution;

internal sealed partial class IndiaExecution
{
    private sealed partial class AccountFlow
    {
        private async Task<OrderSnapshot?> ObserveAsync(ExecutionOrder order)
        {
            order.BrokerOrderId ??= await _broker.RecoverAsync(_intent.Symbol, order, ct);
            if (order.BrokerOrderId is null) return null;
            var snapshot = await _broker.InspectAsync(_intent.Symbol, order, ct);
            ApplySnapshot(order, snapshot);
            return snapshot;
        }

        private void ApplySnapshot(ExecutionOrder order, OrderSnapshot snapshot)
        {
            var fills = snapshot.Fills;
            if (snapshot.Filled < order.Filled || snapshot.Filled > order.Units ||
                fills.Any(f => f.Units <= 0 || f.Price <= 0 || f.OrderId != order.Id || f.FilledAt > Now ||
                    IndiaDay.Date(f.FilledAt) != approval.SessionDate) ||
                fills.Select(f => f.TradeId).Distinct().Count() != fills.Length ||
                order.Fills.Except(fills).Any() || fills.Sum(f => f.Units) != snapshot.Filled ||
                snapshot.Status is "COMPLETE" or "Completed" && snapshot.Filled != order.Units ||
                snapshot.Status is "REJECTED" or "Rejected" && snapshot.Filled != 0)
                throw new InvalidDataException("Order and trade records have not converged.");

            foreach (var fill in fills.Except(order.Fills).ToArray()) order.Fills.Add(fill);
            order.Status = snapshot.Status;
            order.Filled = snapshot.Filled;
            order.AveragePrice = snapshot.Filled == 0 ? null : fills.Sum(f => f.Units * f.Price) / snapshot.Filled;
        }

        private async Task<ExecutionResult> ReconcileAsync(bool requestExit)
        {
            var entry = _intent.Orders.Single(o => o.Leg == "Entry");
            var buy = _broker is SahiBroker && entry.Status is ("Completed" or "PartialFilled" or "Cancelled") && entry.Filled > 0
                ? new OrderSnapshot(entry.Status, true, entry.Filled, [.. entry.Fills]) : await ObserveAsync(entry);
            if (buy is null) return await SaveAsync("EntryUnknown");
            if (execution._transport is ILiveStop live && (_broker is SahiBroker || !_intent.Orders.Any(o => o.Leg != "Entry")))
            {
                if (!buy.Final && (entry.Filled > 0 || !await live.CurrentAsync(db, ct)) && entry.CancelRequestedAt == null)
                {
                    entry.CancelRequestedAt = Now;
                    await SaveAsync("EntryCancelRequested");
                    try { await _broker.CancelAsync(entry.BrokerOrderId!, ct); }
                    catch (Exception ex) when (Failure(ex, ct) && entry.Filled > 0)
                    {
                        await SaveAsync("EntryCancelUnconfirmed");
                    }
                }
                if (entry.Filled > 0)
                {
                    if (_broker is SahiBroker sahi)
                        return await ReconcileSahiAsync(sahi, live, entry, buy.Final);
                    var result = await ProtectLiveAsync(live, entry, buy.Final);
                    if (result != null) return result;
                }
            }
            if (!buy.Final)
            {
                if (requestExit && entry.CancelRequestedAt is null && execution._policy is not null)
                {
                    entry.CancelRequestedAt = Now;
                    await SaveAsync("EntryCancelRequested");
                    await _broker.CancelAsync(entry.BrokerOrderId!, ct);
                }
                return await SaveAsync(entry.Filled > 0 ? "PartialEntryUnprotected" : "EntryPending");
            }
            if (entry.Filled == 0)
            {
                if (_intent.Protection is not null || _intent.Orders.Count != 1 ||
                    await _broker.NetAsync(_intent.Symbol, ct) != 0) return await SaveAsync("PositionMismatch");
                return await SaveAsync("Unfilled", true);
            }

            var sell = _intent.Orders.SingleOrDefault(o => o.Leg != "Entry");
            if (_intent.Protection is { } protection && !(sell?.Leg == "Exit" &&
                protection.Status is "rejected" or "disabled" or "expired"))
            {
                if (protection.TriggerId is null) return await SaveAsync("ProtectionUnknown");
                var trigger = await ReadTriggerAsync(protection);
                if (trigger.Status == "triggered")
                {
                    if (trigger.ChildOrderId is null) return await SaveAsync("TriggeredUnconfirmed");
                    if (sell is null)
                    {
                        sell = new ExecutionOrder
                        {
                            Leg = "Child", IntentId = _intent.Id, BrokerOrderId = trigger.ChildOrderId,
                            Units = protection.Units, CreatedAt = Now, LimitPrice = trigger.ChildLimit!.Value
                        };
                        _intent.Orders.Add(sell);
                        await SaveAsync("Triggered");
                    }
                    if (sell.Leg != "Child" || sell.BrokerOrderId != trigger.ChildOrderId ||
                        sell.LimitPrice != trigger.ChildLimit) return await SaveAsync("ChildMismatch");
                }
                else if (sell is not null && (sell.Leg == "Child" || !Removed(protection)))
                    return await SaveAsync("ResidualProtection");
            }
            if (sell is not null)
            {
                var sale = await ObserveAsync(sell);
                if (sale is null) return await SaveAsync("ExitUnknown");
                if (sell.Units != entry.Filled || sell.Filled > entry.Filled ||
                    await _broker.NetAsync(_intent.Symbol, ct) != entry.Filled - sell.Filled)
                    return await SaveAsync("PositionMismatch");
                if (!sale.Final || sell.Filled != entry.Filled)
                    return await SaveAsync(sale.Final ? "ResidualExposure" :
                        sell.Filled > 0 ? "PartialExit" : sell.Leg == "Child" ? "TriggeredUnfilled" : "ExitPending");
                _intent.GrossInr = sale.Fills.Sum(f => f.Price * f.Units) - buy.Fills.Sum(f => f.Price * f.Units);
                return await SaveAsync("Flat", true);
            }

            var net = await _broker.NetAsync(_intent.Symbol, ct);
            if (net != entry.Filled)
            {
                if (net == 0 && _intent.Protection is { Status: "active" } residual && execution._policy is not null)
                    await RemoveAsync(residual);
                // A missing position is not confirmed sale evidence. Keep the
                // account fenced until an operator reconciles the external fill.
                return await SaveAsync(net == 0 ? "ExternalClosure" : "PositionMismatch");
            }
            if (requestExit) return await ExitAsync(net);
            if (_intent.Protection is { } existing)
                return await SaveAsync(existing.Status == "active" && existing.CancelRequestedAt is null &&
                    existing.Units == net ? "Protected" : "ProtectionReviewRequired");
            return await ArmAsync(net, entry.AveragePrice!.Value);
        }

        private async Task<ExecutionResult> ArmAsync(int units, decimal average)
        {
            var terms = execution._policy?.Protection(_route, approval.PolicyVersion, _intent, units, average);
            if (terms is null || !_broker.SupportsProtection || !Fresh(terms.AsOf) ||
                units % _intent.LotSize != 0 || terms.LastPrice <= 0)
                return await SaveAsync("Unprotected");
            decimal Round(decimal price, MidpointRounding mode) =>
                decimal.Round(price / _intent.TickSize, 0, mode) * _intent.TickSize;
            var oco = new Protection
            {
                IntentId = _intent.Id, Units = units, CreatedAt = Now, LastPrice = terms.LastPrice,
                StopTrigger = Round(terms.StopTrigger, terms.TriggerRounding),
                StopLimit = Round(terms.StopLimit, terms.LimitRounding),
                TargetTrigger = Round(terms.TargetTrigger, terms.TriggerRounding),
                TargetLimit = Round(terms.TargetLimit, terms.LimitRounding)
            };
            if (oco.StopTrigger <= 0 || oco.StopTrigger >= oco.LastPrice || oco.TargetTrigger <= oco.LastPrice ||
                oco.StopLimit <= 0 || oco.TargetLimit <= 0) return await SaveAsync("Unprotected");
            _intent.Protection = oco;
            await SaveAsync("ProtectionSubmitting");
            oco.TriggerId = await _broker.ProtectAsync(_intent.Symbol, oco, ct);
            await SaveAsync("ProtectionAcknowledged");
            var trigger = await ReadTriggerAsync(oco);
            return await SaveAsync(trigger.Status == "active" ? "Protected" : "ProtectionReviewRequired");
        }

        private async Task<TriggerSnapshot> ReadTriggerAsync(Protection oco)
        {
            var result = await _broker.TriggerAsync(_intent.Symbol, oco, ct);
            oco.Status = result.Status;
            return result;
        }

        private static bool Removed(Protection oco) => oco.Status is "deleted" or "cancelled";

        private async Task RemoveAsync(Protection oco)
        {
            if (oco.CancelRequestedAt is not null) return;
            oco.CancelRequestedAt = Now;
            await SaveAsync("ProtectionCancelRequested");
            await _broker.CancelTriggerAsync(oco.TriggerId!.Value, ct);
            await ReadTriggerAsync(oco);
        }

        private async Task<ExecutionResult> ExitAsync(int units)
        {
            var price = execution._policy?.ExitLimit(_route, approval.PolicyVersion, _intent, units);
            if (price is null or <= 0 || price.Value % _intent.TickSize != 0)
                return await SaveAsync("ExitPolicyRequired");
            if (_intent.Protection is { } oco)
            {
                if (oco.Status == "active") await RemoveAsync(oco);
                if (!Removed(oco)) return await SaveAsync("ResidualProtection");
            }
            if (await _broker.NetAsync(_intent.Symbol, ct) != units)
                return await SaveAsync("PositionMismatch");
            await SubmitAsync("Exit", units, price.Value);
            return await SaveAsync("ExitPending");
        }
    }
}
