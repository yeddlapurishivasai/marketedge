using System.Text.Json;
using System.Text.Json.Serialization;

namespace MarketEdge.Api.Services.Scalping;

internal sealed record Observation(DateTimeOffset At, MinuteBar? Bar = null, SpotTick? Tick = null,
    bool Scan = true, string? Alert = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SpotInterrupted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? StopRequestedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MinuteSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Restart = false);
internal sealed record Approval(ScalpSignal Signal, DateTimeOffset SignalAt, DateTimeOffset AnswerAt);
internal sealed record CandidateReview(ScalpSignal Signal, DateTimeOffset Observed);
internal sealed record ScalpPosition(string Source, string Setup, int Direction, DateTimeOffset EntryTime,
    decimal Entry, decimal Stop, decimal Target, bool Funded)
{
    public string Side => Direction == 1 ? "CALL" : "PUT";
}

internal sealed class ScalpSession
{
    public const string Strategy = "intraday_options_scalping";
    internal const string StaleSpot = "NIFTY stream stale; entries paused until fresh quotes.";
    public string Market { get; init; } = "";
    public DateOnly Day { get; init; }
    public DateTimeOffset Open { get; init; }
    public DateTimeOffset Close { get; init; }
    public decimal[] Seed { get; init; } = [];
    // A missing value in earlier checkpoints means exact touches, not today's tolerance.
    public decimal EmaBuffer { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ScalpPullbackRule PullbackRule { get; init; }
    // Missing QQQ rates retain the original scaled limits (0.20% loss, 0.40% profit).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? QqqLossRate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? QqqProfitRate { get; init; }
    // Before TargetRule, only NSE-R2 checkpoints had a positive MinimumTarget.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public decimal MinimumTarget { get; init; }
    private readonly ScalpTargetRule? targetRule;
    public ScalpTargetRule TargetRule
    {
        get => targetRule ?? (MinimumTarget > 0 ? ScalpTargetRule.TwoRWithFloor : ScalpTargetRule.TwoR);
        init => targetRule = value;
    }
    public int Lots { get; init; }
    public decimal? OpeningCash { get; init; }
    public decimal? Cash { get; set; }
    public bool BarOnly { get; init; }
    public List<MinuteBar> Bars { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MinuteSource { get; set; }
    public List<ScalpEvent> Events { get; init; } = [];
    public List<ClosedScalp> Closed { get; init; } = [];
    public List<PaperOption> Options { get; init; } = [];
    public ScalpPosition? Position { get; set; }
    public Approval? Pending { get; set; }
    public CandidateReview? Reviewing { get; set; }
    public int? ScanCount { get; set; }
    public int DailySpent { get; set; }
    public int TapeIndex { get; set; }
    public int Cursor { get; set; }
    public bool DayLocked { get; set; }
    public bool Finished { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StopRequestedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RestartedAt { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LockedBeforeStop { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RemainingReplayRestarts { get; set; }
    [JsonIgnore] public bool Complete => Finished && RemainingReplayRestarts == 0;
    public bool Interrupted { get; set; }
    public bool SpotGapWhileOpen { get; set; }
    public string? LastAlert { get; set; }
    public decimal Points { get; set; }
    public decimal? BreakOpen { get; set; }
    public DateTimeOffset? LastTickAt { get; set; }
    public DateTimeOffset? TickMinute { get; set; }
    public decimal? FirstSpot { get; set; }
    public OptionDepth[] ClosingDepth { get; set; } = [];
    [JsonIgnore] public DateTimeOffset SquareOff => Close.AddMinutes(-20);
    [JsonIgnore] public int Entries => Closed.Count + (Position == null ? 0 : 1);
    [JsonIgnore] public PaperOption? Held => Position?.Funded == true ? Options[^1] : null;
    [JsonIgnore] public int Priced => Options.Count(o => o.ExitPrice.HasValue);
    [JsonIgnore] public int Unsettled => Options.Count - Priced - (Held == null ? 0 : 1);
    private (decimal Loss, decimal Profit) Limits => Bars.Count == 0 ? default :
        ScalpSignals.DailyLimits(Market, Bars[0].Open, QqqLossRate, QqqProfitRate);
    [JsonIgnore] public decimal Loss => Limits.Loss;
    [JsonIgnore] public decimal Profit => Limits.Profit;
    [JsonIgnore] public decimal? Gross => Priced > 0 ? Options.Sum(o => o.Gross) : null;
    [JsonIgnore] public decimal? Net => Gross.HasValue && !Options.Any(o => o.ExitPrice != null && !o.Net.HasValue)
        ? Options.Sum(o => o.Net) : null;
    private decimal Distance(decimal points) => Bars.Count == 0 ? 0 : ScalpSignals.Distance(Market, Bars[0].Open, points);

    public string Save() => JsonSerializer.Serialize(this);
    public static ScalpSession Read(string state) => JsonSerializer.Deserialize<ScalpSession>(state)
        ?? throw new PortfolioError(409, "Scalping checkpoint unavailable.");

    public void Alert(DateTimeOffset at, string reason)
    {
        if (LastAlert == reason) return;
        LastAlert = reason;
        Events.Add(new(at, "alert", reason, Message: reason));
    }

    public void CancelEntry(DateTimeOffset at, string reason)
    {
        if (Pending != null || Reviewing != null) Events.Add(new(at, "skip", reason));
        Reviewing = null;
        Pending = null;
        BreakOpen = null;
    }

    public void Respond(ScalpSignal signal, DateTimeOffset at, DateTimeOffset answered, bool approved, string detail,
        bool? reused = false, string? failure = null)
    {
        Reviewing = null;
        var valid = answered >= at && answered <= at.AddSeconds(30) && answered < SquareOff;
        detail = $"{signal.Detail} | {(answered - at).TotalSeconds:0.###}s | {detail}";
        var decision = failure ?? (!valid ? "expired" : approved ? "approved" : "rejected");
        Events.Add(new(answered, "review", valid || failure != null ? detail : "Review expired. " + detail,
            signal.Direction == 1 ? "CALL" : "PUT", Stop: signal.Stop,
            Message: decision == "failed" ? detail : null, Decision: decision, Reused: reused));
        if (approved && failure == null && valid && !DayLocked && Position == null && Entries < 5)
        {
            Pending = new(signal, at, answered);
            BreakOpen = TickMinute == at ? FirstSpot : null;
        }
    }

    internal string? RestartBlocker(DateTimeOffset now)
    {
        if (!Finished || StopRequestedAt == null || Position != null || Reviewing != null || Pending != null)
            return "Wait for the owner stop to finish and all positions to close.";
        if (Unsettled != 0) return "Reconcile outstanding option exits before restarting.";
        if (Close != default && (now < Open || now >= SquareOff)) return "Today's trading window has closed.";
        // Older stops set DayLocked even when no risk limit was hit. Check the underlying locks.
        if (LockedBeforeStop || SpotGapWhileOpen || Closed.Any(t => t.Reason is "daily_loss" or "daily_profit"))
            return "A daily risk or feed safety lock prevents restarting.";
        if (Bars.Count == 0) return Entries == 0 ? null : "Missing trading history.";
        return PortfolioBlock(Points, Entries, false, false);
    }

    public ScalpSignal? Step(Observation input, OptionMinute? premium = null, string? priceIssue = null)
    {
        var now = input.At;
        if (input.Restart)
        {
            if (RestartBlocker(now) is { } reason) throw new PortfolioError(409, reason);
            if (RemainingReplayRestarts > 0) RemainingReplayRestarts--;
            Finished = DayLocked = Interrupted = false;
            StopRequestedAt = null;
            RestartedAt = now;
            LastAlert = null;
            LastTickAt = TickMinute = null;
            FirstSpot = BreakOpen = null;
            LastDepth = ClosingDepth = [];
            Events.Add(new(now, "restart", "Session restarted by owner. Missed candles update indicators only."));
            return null;
        }
        if (Finished) return null;
        if (input.StopRequestedAt is { } requested)
        {
            if (StopRequestedAt != null) return null;
            StopRequestedAt = requested;
            LockedBeforeStop = DayLocked;
            DayLocked = true;
            CancelEntry(now, "Session stopped by owner.");
            Events.Add(new(now, "stop_requested", Position == null
                ? "Owner requested a stop. No position open."
                : "Owner requested a stop. Waiting for a verified exit price."));
            if (Position == null) Finish(now);
            return null;
        }
        if (input.Alert != null)
        {
            CancelEntry(now, input.Alert);
            if (input.SpotInterrupted || input.Alert == StaleSpot)
            {
                Interrupted = true;
                if (Position != null)
                {
                    SpotGapWhileOpen = true;
                    DayLocked = true;
                }
            }
            Alert(now, input.Alert);
            return null;
        }
        if (!input.Scan) CancelEntry(now, "Entries paused.");
        if (input.Tick is { } tick)
        {
            if (BarOnly || tick.Price <= 0 || !PaperOption.Fresh(now, tick.ReceivedAt, tick.ExchangeAt)
                || tick.ReceivedAt < LastTickAt) return null;
            if (Interrupted)
            {
                Interrupted = false;
                LastAlert = null;
                var message = SpotGapWhileOpen
                    ? "NIFTY feed restored. A gap occurred with an open trade. Verify the gap; entries remain locked today."
                    : "NIFTY feed restored. Fresh spot quotes are available.";
                Events.Add(new(now, "recovery", message, Message: message));
            }
            LastTickAt = tick.ReceivedAt;
            var minute = Open.AddMinutes(Math.Floor((tick.ReceivedAt - Open).TotalMinutes));
            if (minute != TickMinute)
            {
                ClosingDepth = LastDepth;
                TickMinute = minute;
                FirstSpot = tick.Price;
            }
            LastDepth = tick.Depth;
            foreach (var leg in Options.Where(o => o.ExitAt.HasValue && o.Sell == null && o.Buy != null))
            {
                // A delayed frame can contain an earlier book. Never substitute its current price.
                if (!leg.Settle(leg.ExitAt!.Value, tick.Depth)) continue;
                Cash += leg.Credit;
                Events.Add(new(now, "reconciled", leg.Settlement(), Gross: leg.Gross, Net: leg.Net, Cash: Cash,
                    Premium: leg.Evidence(true)));
            }
            if (Pending is { } p && tick.ReceivedAt >= p.SignalAt)
            {
                BreakOpen ??= tick.Price;
                if (tick.ReceivedAt < p.AnswerAt || tick.ExchangeAt < p.AnswerAt)
                {
                    if (p.Signal.Direction * (tick.Price - p.Signal.Stop) <= 0)
                        CancelEntry(p.AnswerAt, "Stop crossed during review.");
                    return null;
                }
                if (now > p.SignalAt.AddSeconds(30)) CancelEntry(now, "No timely spot update.");
                else Enter(p, tick.ReceivedAt, tick.Price, tick.Depth);
            }
            if (Position is { } live && tick.ReceivedAt > live.EntryTime)
            {
                Touch(live, now, tick.Price, tick.Price, tick.Price, tick.Depth);
                if (Position != null && now >= SquareOff) Exit(live, now, tick.Price, "square_off", tick.Depth);
                if (Position != null && StopRequestedAt is { } stop && tick.ReceivedAt >= stop &&
                    (tick.ExchangeAt == null || tick.ExchangeAt >= stop) &&
                    (Held is not { } option || option.ExitQuote(now, tick.Depth) != null))
                    Exit(live, now, tick.Price, "manual_stop", tick.Depth, "tick");
            }
            if ((StopRequestedAt != null || now >= SquareOff) && Position == null) Finish(now);
            return null;
        }
        if (input.Bar is not { } bar) return null;
        var end = bar.Start.AddMinutes(1);
        if (bar.Start != Open.AddMinutes(Bars.Count) || end > Close || end > now || bar.Low <= 0 ||
            bar.High < Math.Max(bar.Open, bar.Close) || bar.Low > Math.Min(bar.Open, bar.Close))
            throw new PortfolioError(409, "Missing, invalid or incomplete minute. Check feed coverage.");
        Bars.Add(bar);
        if (input.MinuteSource is { } source && MinuteSource != source)
        {
            MinuteSource = source;
            Events.Add(new(end, "feed", $"QQQ minute data: {source}", ObservedAt: now));
        }
        if (Pending is { } waiting)
        {
            if (!BarOnly) CancelEntry(now, "No timely spot update.");
            else if (bar.Start == waiting.SignalAt)
            {
                BreakOpen = bar.Open;
                if (!Valid(waiting.Signal, bar.Open) ||
                    (waiting.Signal.Direction == 1 ? bar.Low <= waiting.Signal.Stop : bar.High >= waiting.Signal.Stop))
                    CancelEntry(now, "Setup invalidated before the modeled open.");
            }
            else if (bar.Start == waiting.SignalAt.AddMinutes(1) && bar.Start > waiting.AnswerAt)
                Enter(waiting, bar.Start, bar.Open, [], now, premium, priceIssue);
            else CancelEntry(now, "Modeled entry minute missed.");
        }
        if (Position is { } held && held.EntryTime < end)
        {
            if (BarOnly && held.EntryTime <= bar.Start)
                Touch(held, end, bar.Open, bar.High, bar.Low, [], premium);
            if (Position != null && (held.Source == "breakout" || Bars.Count % 5 == 0) &&
                held.Direction * (bar.Close - held.Target) >= 0)
                Exit(held, end, bar.Close, "target", TickMinute >= end ? ClosingDepth : LastDepth, premium: premium);
            if (Position != null && end >= SquareOff)
                Exit(held, end, bar.Close, "square_off", TickMinute >= end ? ClosingDepth : LastDepth, premium: premium);
            if (Position != null && BarOnly && end > StopRequestedAt)
                Exit(held, end, bar.Close, "manual_stop", [], premium: premium);
        }
        if (StopRequestedAt != null)
        {
            if (Position == null) Finish(now);
            return null;
        }
        if (end >= SquareOff) Finish(end);
        if (Finished || end <= RestartedAt || Bars.Count is < ScalpSignals.FirstMinute or > ScalpSignals.LastBreakMinute)
            return null;
        if (ScanCount is null or 0 && (Seed.Length < 40 || Seed.Any(price => price <= 0) ||
            PortfolioService.RegularHours(Market, Day).Open != Open))
            throw new PortfolioError(409, "Cannot verify the session open or EMA history. Signal scan stopped.");
        ScanCount = (ScanCount ?? 0) + 1;
        var blocked = PortfolioBlock(Points, Entries, Position != null, DayLocked)
            ?? (Interrupted ? "Spot monitoring interrupted." : null)
            ?? (Pending != null || Reviewing != null ? "Another entry is pending."
                : now > end.AddSeconds(30) ? "Signal window elapsed."
                : !input.Scan ? "Entries paused or feed not ready." : null);
        var signal = ScalpSignals.Detect(Market, Seed, Bars, blocked == null ? Closed : null, EmaBuffer, TargetRule,
            QqqLossRate, PullbackRule, QqqProfitRate);
        if (signal == null) return null;
        if (Closed.LastOrDefault()?.ExitTime == end) blocked ??= ExitCloseBlock(signal);
        Events.Add(SetupEvent(bar, signal, now, blocked));
        if (blocked != null) return null;
        Reviewing = new(signal, now);
        return signal;
    }

    private string? PortfolioBlock(decimal points, int entries, bool open, bool locked)
    {
        if (points <= -Loss) return "Daily loss limit reached.";
        if (points >= Profit) return "Daily profit limit reached.";
        if (locked) return SpotGapWhileOpen ? "Spot monitoring gap during an open trade." : "Session locked.";
        if (open) return "Position already open.";
        return entries >= 5 ? "Five-entry limit reached." : null;
    }

    private static string? ExitCloseBlock(ScalpSignal signal) => signal.Source switch
    {
        "ema" => "EMA close already used for an exit.",
        "mean" => "Session average close already used for an exit.",
        _ => null
    };

    private ScalpEvent SetupEvent(MinuteBar bar, ScalpSignal signal, DateTimeOffset observed, string? blocked) =>
        new(bar.Start.AddMinutes(1), "setup", signal.Detail, signal.Direction == 1 ? "CALL" : "PUT",
            bar.Close, signal.Stop, signal.TargetFrom(bar.Close, TargetRule), ObservedAt: observed, NotReviewed: blocked);

    // Old simulation checkpoints stored only setups sent for review. Rebuild the
    // missing observations for display, never changing the recorded decisions or ledger.
    public (ScalpEvent[] Events, int? Scans, bool Reconstructed) Timeline(bool includeHistoricalSignals)
    {
        // Queued runs and failures before history loads have no close from which to calculate square-off.
        if (!includeHistoricalSignals || !Finished || StopRequestedAt != null || RestartedAt != null ||
            Close == default || Seed.Length < 40)
            return ([.. Events], ScanCount, false);

        int last = Math.Min(ScalpSignals.LastBreakMinute, Math.Min(Bars.Count, (int)(SquareOff - Open).TotalMinutes - 1));
        int scans = last - ScalpSignals.FirstMinute + 1;
        if (scans <= 0 || ScanCount == scans)
            return ([.. Events], ScanCount, false);

        var recorded = Events.Where(e => e.Kind == "setup").Select(e => e.At).ToHashSet();
        var timeline = new List<ScalpEvent>(Events);
        var prefix = new List<MinuteBar>(last);
        for (int i = 0; i < last; i++)
        {
            var bar = Bars[i];
            prefix.Add(bar);
            var end = bar.Start.AddMinutes(1);
            if (recorded.Contains(end) || ScalpSignals.Detect(Market, Seed, prefix, emaBuffer: EmaBuffer,
                targetRule: TargetRule, qqqLossRate: QqqLossRate, pullbackRule: PullbackRule,
                qqqProfitRate: QqqProfitRate) is not { } signal) continue;
            var prior = Closed.Where(t => t.ExitTime <= end).ToArray();
            var open = Closed.Any(t => t.EntryTime <= end && end < t.ExitTime);
            var blocked = PortfolioBlock(prior.Sum(t => t.Points), prior.Length, open, false)
                ?? (prior.LastOrDefault()?.ExitTime == end ? ExitCloseBlock(signal) : null)
                ?? "No review recorded in the original run.";
            timeline.Add(SetupEvent(bar, signal, end, blocked));
        }
        return (timeline.OrderBy(e => e.ObservedAt ?? e.At).ToArray(), scans, true);
    }

    // Retain the event-time book, never query a later ATM contract to settle a closing bar.
    public OptionDepth[] LastDepth { get; set; } = [];

    private bool Valid(ScalpSignal signal, decimal price)
    {
        var risk = signal.Direction * (price - signal.Stop);
        return signal.Direction * (price - signal.Mean) > 0 && risk > 0 &&
            (signal.Source != "breakout" || risk >= Distance(2) && risk <= Distance(25));
    }

    private void Enter(Approval approval, DateTimeOffset at, decimal price, OptionDepth[] depth,
        DateTimeOffset? observed = null, OptionMinute? premium = null, string? priceIssue = null)
    {
        var signal = approval.Signal;
        if (at >= SquareOff || !Valid(signal, price) ||
            signal.Source == "breakout" && (BreakOpen == null || !Valid(signal, BreakOpen.Value)))
        {
            CancelEntry(at, "Entry invalidated at the executable price.");
            return;
        }
        Pending = null;
        BreakOpen = null;
        var side = signal.Direction == 1 ? "CALL" : "PUT";
        var target = signal.TargetFrom(price, TargetRule);
        PaperOption? option = null;
        string? unpriced = null;
        var detail = signal.Detail;
        if (Cash is { } available)
        {
            var purchase = BarOnly
                ? PaperOption.EnterHistorical(Day, at, side, Lots, available, premium, priceIssue)
                : PaperOption.Enter(Day, at, price, side, Lots, available, depth);
            detail += ". " + purchase.Detail;
            option = purchase.Leg;
            if (option != null)
            {
                Options.Add(option);
                Cash -= option.Debit;
            }
            else unpriced = purchase.Detail;
        }
        Position = new(signal.Source, signal.Setup, signal.Direction, at, price, signal.Stop, target, option != null);
        var message = ScalpTelegram.Entry(Market, Position, option, unpriced);
        Events.Add(new(at, "entry", detail, side, price, signal.Stop, target, Message: message, Cash: Cash,
            ObservedAt: observed, Premium: option?.Evidence(false), SignalAt: approval.SignalAt));
    }

    private void Touch(ScalpPosition p, DateTimeOffset at, decimal open, decimal high, decimal low, OptionDepth[] depth,
        OptionMinute? premium = null)
    {
        int d = p.Direction;
        var budget = Loss + Points;
        var daily = budget <= d * (p.Entry - p.Stop);
        var stop = daily ? p.Entry - d * budget : p.Stop;
        var profit = p.Entry + d * (Profit - Points);
        bool hitStop = d == 1 ? low <= stop : high >= stop;
        bool hitProfit = d == 1 ? high >= profit : low <= profit;
        if (!hitStop && !hitProfit) return;
        bool win = hitProfit && (!hitStop || d * (open - profit) >= 0);
        var level = win ? profit : stop;
        var gap = d * (open - level) * (win ? 1 : -1) > 0;
        var ambiguous = hitStop && hitProfit && d * (open - stop) > 0 && d * (open - profit) < 0;
        DayLocked |= win || daily;
        Exit(p, at, gap ? open : level, win ? "daily_profit" : daily ? "daily_loss" : "stop",
            depth, ambiguous ? "ambiguous; stop first" : gap ? "gap" : "touch", premium);
    }

    private void Exit(ScalpPosition p, DateTimeOffset at, decimal price, string reason, OptionDepth[] depth, string mode = "close",
        OptionMinute? premium = null)
    {
        var result = p.Direction * (price - p.Entry);
        Points += result;
        DayLocked |= Points <= -Loss || Points >= Profit;
        var trade = new ClosedScalp(p.Source, p.Side, p.EntryTime, at, result, reason);
        Closed.Add(trade);
        var detail = $"{reason} ({mode})";
        var option = Held;
        if (option is { } leg)
        {
            if (leg.Settle(at, depth, premium, mode == "gap")) Cash += leg.Credit;
            detail += ". " + leg.Settlement();
        }
        else if (Cash != null) detail += ". Points only; option P&L unavailable.";
        Position = null;
        var message = ScalpTelegram.Exit(this, p, option, price, trade, mode);
        Events.Add(new(at, "exit", detail, p.Side, price, p.Stop, p.Target, result,
            option?.Gross, option?.Net, message, Cash, Premium: option?.Evidence(true)));
        if (option is { ExitPrice: null }) Alert(at, "Missing option exit price. Reconciliation required.");
    }

    public void Finish(DateTimeOffset at)
    {
        if (Finished || Position != null) return;
        CancelEntry(at, "Session ended.");
        Finished = true;
        var setups = Events.Count(e => e.Kind == "setup");
        var blocked = Events.Count(e => e.Kind == "setup" && e.NotReviewed != null);
        int Count(string decision) => Events.Count(e => e.Decision == decision);
        var reviews = FormattableString.Invariant(
            $"Reviews: {Count("approved")} approved, {Count("rejected")} rejected, {Count("failed")} failed, {Count("expired")} expired, {Count("blocked")} blocked.");
        var text = FormattableString.Invariant($"Session summary: {ScanCount ?? 0} scans, {setups} technical setups, {blocked} ineligible. {reviews} Entries: {Entries}. {Points:0.##} pts.");
        if (StopRequestedAt != null) text += " Stopped by owner.";
        if (SpotGapWhileOpen) text += " Spot monitoring gap during an open trade; verify the interval.";
        if (Cash != null)
        {
            text += FormattableString.Invariant(
                $" Priced {Priced}/{Entries}; {Unsettled} unsettled. Cash INR {Cash:0.00}.");
            if (Options.Any(o => o.EntryMinute != null)) text += " Estimated from 1m option candles.";
            if (Gross != null) text += FormattableString.Invariant($" Gross INR {Gross:0.00}.");
            if (Net != null) text += FormattableString.Invariant($" Estimated net INR {Net:0.00}.");
        }
        Events.Add(new(at, "summary", text, Points: Points,
            Message: ScalpTelegram.Summary(this, setups, blocked, reviews), Cash: Cash));
    }
}
