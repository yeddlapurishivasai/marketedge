"""NIFTY spot signals and paper execution. No broker or model dependencies."""
from collections.abc import Callable, Iterator
from dataclasses import dataclass
from decimal import Decimal as D
from typing import NamedTuple

from patterns import candle_patterns, chart_patterns, scale

Bar = tuple[D, D, D, D]
Emas = tuple[D, D, D]
PERIODS = (9, 21, 40)
FIRST, EMA_LAST, LAST, SQUARE_OFF = 15, 225, 255, 355  # Minutes after 09:15 IST.
MAX_ENTRIES, DAILY_LOSS, DAILY_PROFIT = 5, 50, 100
EMA_BUFFER = D(3)
MINIMUM_TARGET = D(60)


def stamp(n: int) -> str:
    h, m = divmod(555 + n, 60)
    return f"{h:02}:{m:02}"


def seed_emas(closes: list[D]) -> Emas:
    if len(closes) < 40:
        raise ValueError("Supply at least 40 completed five-minute closes before the first test day")

    def seed(period):
        value = sum(closes[:period]) / period
        for close in closes[period:]:
            value += 2 * (close - value) / (period + 1)
        return value

    return seed(9), seed(21), seed(40)


class Frame(NamedTuple):
    bar: Bar
    mean: D
    emas: Emas


def frames(bars: list[Bar], initial: Emas) -> list[Frame]:
    result = []
    total = D(0)
    emas = initial
    for end in range(5, len(bars) + 1, 5):
        block = bars[end-5:end]
        h, l, c = max(b[1] for b in block), min(b[2] for b in block), block[-1][3]
        total += h + l + c
        emas = tuple(v + 2 * (c - v) / (period + 1) for v, period in zip(emas, PERIODS))
        result.append(Frame((block[0][0], h, l, c), total / (3 * (end // 5)), emas))
    return result


class Break(NamedTuple):
    name: str
    level: D
    start: int
    minute: int


@dataclass(frozen=True)
class Signal:
    minute: int
    source: str
    setup: str
    direction: int
    mean: D
    stop: D
    charts: tuple[Break, ...] = ()

    @property
    def side(self):
        return "CALL" if self.direction == 1 else "PUT"

    def valid_breakout(self, price: D) -> bool:
        risk = self.direction * (price - self.stop)
        return self.direction * (price - self.mean) > 0 and 2 <= risk <= 25


def pullback(previous: Frame, current: Frame, d: int, ema_buffer: D = EMA_BUFFER) -> str:
    a, b, c = current.emas
    prior = previous.bar[3]
    if d * (a - b) <= 0 or d * (b - c) <= 0 or d * (prior - previous.mean) <= 0:
        return ""
    _, high, low, close = current.bar
    levels = (("EMA9", previous.emas[0], a), ("EMA21", previous.emas[1], b),
              ("VWAP", previous.mean, current.mean))
    hits = []
    for name, old, now in levels:
        if d * (prior - old) <= 0 or d * (close - now) <= 0:
            continue
        gap = low - now if d == 1 else now - high
        if gap <= 0:
            hits.append(name)
        elif name != "VWAP" and gap <= ema_buffer:
            hits.append(f"{name} (near {gap:.2f} pts)")
    return "+".join(hits)


def signals(bars: list[Bar], five: list[Frame], *, ema_buffer: D = EMA_BUFFER) -> Iterator[Signal]:
    pending = []
    for n in range(FIRST, min(len(bars), LAST) + 1):
        k = n // 5
        frame = five[k-1]
        close = frame.bar[3]
        if close >= frame.mean:
            pending.clear()
        if close == frame.mean:
            continue
        d = 1 if close > frame.mean else -1
        past = bars[:n]
        pending = [p for p in pending if n - p.minute <= 2]
        hits = []
        for name, level, start in chart_patterns(past, d):
            event = Break(name, level, start, n)
            if name == "Double top":
                pending.append(event)
            elif name in ("Triple top", "Triple bottom", "Falling wedge"):
                hits.append(event)
        if pending and candle_patterns(past, d):
            hits = pending + hits
            pending = []
        if hits:
            anchor = past[-1][2 if d == 1 else 1]
            setup = "; ".join(dict.fromkeys(p.name for p in hits))
            signal = Signal(n, "breakout", setup, d, frame.mean, anchor - 2*d, tuple(hits))
            if signal.valid_breakout(past[-1][3]):
                yield signal
                continue
        if n % 5 == 0 and n <= EMA_LAST:
            setup = pullback(five[k-2], frame, d, ema_buffer)
            if setup:
                yield Signal(n, "ema", setup, d, frame.mean, frame.mean - 2*d)


@dataclass(frozen=True)
class Trade:
    source: str
    setup: str
    side: str
    entry_ist: str
    entry: D
    stop: D
    target: D
    exit_ist: str
    exit_price: D
    reason: str
    execution: str
    points: D
    daily_points: D
    ambiguous: bool


def target_from(signal: Signal, entry: D, minimum_target: D) -> D:
    return entry + signal.direction * max(2 * abs(entry - signal.stop), minimum_target)


def settle(signal: Signal, entry: D, bars: list[Bar], net: D, *, minimum_target: D = MINIMUM_TARGET) -> Trade:
    """Process bars starting with the entry minute, never the signal candle."""
    d = signal.direction
    risk = d * (entry - signal.stop)
    if risk <= 0 or not -DAILY_LOSS < net < DAILY_PROFIT:
        raise ValueError("Invalid trade risk or session already locked")
    target = target_from(signal, entry, minimum_target)
    budget = DAILY_LOSS + net
    stop = entry - d * budget if budget <= risk else signal.stop
    profit = entry + d * (DAILY_PROFIT - net)
    step = 5 if signal.source == "ema" else 1
    for end in range(signal.minute + 1, SQUARE_OFF + 1):
        o, h, l, c = bars[end-1]
        stop_hit = l <= stop if d == 1 else h >= stop
        profit_hit = h >= profit if d == 1 else l <= profit
        ambiguous = False
        if stop_hit or profit_hit:
            # Open is first. Otherwise, if both extremes qualify, assume the stop came first.
            ambiguous = stop_hit and profit_hit and d*(o-stop) > 0 and d*(o-profit) < 0
            take_profit = profit_hit and (not stop_hit or d*(o-profit) >= 0)
            level = profit if take_profit else stop
            gap = d*(o-level) > 0 if take_profit else d*(o-level) < 0
            price = o if gap else level
            execution = "gap_open" if gap else "touch"
            reason = "daily_profit" if take_profit else ("daily_loss" if budget <= risk else "stop")
        elif end % step == 0 and d*(c-target) >= 0:
            price, execution, reason = c, "close", "target"
        elif end == SQUARE_OFF:
            price, execution, reason = c, "close", "square_off"
        else:
            continue
        points = d * (price - entry)
        return Trade(signal.source, signal.setup, signal.side, stamp(signal.minute), entry, signal.stop,
                     target, stamp(end), price, reason, execution, points, net + points, ambiguous)
    raise ValueError("Missing square-off")


def snapshot(signal: Signal, past: list[Bar], five: list[Frame], prior: list[Trade],
             *, minimum_target: D = MINIMUM_TARGET) -> dict:
    """Build the shifted payload from completed prefixes, preserving NSE-R1 for legacy audits."""
    n = signal.minute
    k = n - n % 5
    if len(past) != n or len(five) * 5 != k or any(t.exit_ist > stamp(n) for t in prior):
        raise ValueError("Snapshot time mismatch")
    shift = past[0][0] - 25000
    net = sum((t.points for t in prior), D(0))
    ref = past[-1][3]
    risk = signal.direction * (ref - signal.stop)
    effective = min(risk, DAILY_LOSS + net)
    noise = scale(past)

    def price(value, digits=3):
        return round(float(value - shift), digits)

    def encode(bar):
        return [price(v, 2) for v in bar]

    def points(value):
        return round(float(value), 3)

    history = [[encode(row.bar), encode(row.emas), [encode(v) for v in past[i*5:i*5+5]]]
               for i, row in enumerate(five)]
    previous = [dict(source=t.source, side=t.side, entry_time=t.entry_ist, exit_bar_end=t.exit_ist,
                     points=points(t.points), reason=t.reason) for t in prior]
    charts = [dict(name=p.name, level=price(p.level), start=stamp(p.start), broke=stamp(p.minute))
              for p in signal.charts]
    payload = dict(
        opening_range_high=price(max(row.bar[1] for row in five[:3]), 2),
        opening_range_low=price(min(row.bar[2] for row in five[:3]), 2),
        history=history, asof_ist=stamp(n), session_mean=price(signal.mean, 2),
        last_close=price(ref), eligible=signal.side, entries_so_far=len(prior), closed_points=points(net),
        bias_asof_ist=stamp(k), trailing_1m=[[price(x) for x in bar] for bar in past[k:]],
        previous_closed=previous, source=signal.source, setup=signal.setup, chart_breaks=charts,
        candle_patterns=candle_patterns(past, signal.direction), entry_reference=price(ref),
        stop=price(signal.stop), target_2r_reference=price(target_from(signal, ref, D(0))),
        risk_at_close=points(risk), median_prior_14_ranges=points(noise),
        effective_stop_distance=points(effective), stop_inside_noise=effective < noise,
        already_down_25=net <= -25, daily_loss_room=points(DAILY_LOSS+net),
        daily_profit_room=points(DAILY_PROFIT-net))
    if minimum_target > 0:
        payload["minimum_target_points"] = points(minimum_target)
        payload["target_reference"] = price(target_from(signal, ref, minimum_target))
    return payload


def replay(bars: list[Bar], five: list[Frame], approve: Callable[[dict], bool] | None = None,
           *, ema_buffer: D = EMA_BUFFER, minimum_target: D = MINIMUM_TARGET) -> list[Trade]:
    if len(bars) != 375 or len(five) != 75:
        raise ValueError("Expected a complete regular NIFTY session")
    trades = []
    net = D(0)
    for signal in signals(bars, five, ema_buffer=ema_buffer):
        n = signal.minute
        if trades:
            last = trades[-1].exit_ist
            if stamp(n) < last or (signal.source == "ema" and stamp(n) == last):
                continue
        if approve is not None and not approve(snapshot(signal, bars[:n], five[:n//5], trades, minimum_target=minimum_target)):
            continue
        entry = bars[n-1][3]
        if signal.source == "breakout":
            entry = bars[n][0]
            if not signal.valid_breakout(entry):
                continue
        trade = settle(signal, entry, bars, net, minimum_target=minimum_target)
        trades.append(trade)
        net = trade.daily_points
        if len(trades) == MAX_ENTRIES or net <= -DAILY_LOSS or net >= DAILY_PROFIT:
            break
    return trades
