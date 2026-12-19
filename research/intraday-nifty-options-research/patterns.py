"""One-minute candle context and confirmed chart formations used by the NIFTY pilot."""
from decimal import Decimal as D
from statistics import median


def scale(bars):
    return max(D("0.05"), median(h-l for _, h, l, _ in bars[-15:-1]))


def orient(bar, side):
    o, h, l, c = bar
    return bar if side == 1 else (-o, -l, -h, -c)


def candle_patterns(bars, side):
    """Mirror PUT prices so the same tests cover both directions."""
    if len(bars) < 6:
        return []
    a, b, c, x, y, z = [orient(bar, side) for bar in bars[-6:]]
    up = side == 1
    hits = []
    unit = scale(bars)

    def add(condition, bullish, bearish):
        if condition:
            hits.append(bullish if up else bearish)

    def strong(bar):
        o, h, l, close = bar
        return close-o >= max((h-l)*D("0.6"), unit/3)

    o, h, l, close = z
    if close <= o:
        return []
    yo, yh, yl, yc = y
    body, spread = abs(yc-yo), yh-yl
    lower, upper = min(yo,yc)-yl, yh-max(yo,yc)
    decline = x[3] < b[3] and yc < x[3]
    prior_decline = x[3] < b[3] and x[3] < c[3]
    add(decline and yc < yo and o <= yc and close >= yo and close-o > body and body >= unit/5,
        "Bullish engulfing", "Bearish engulfing")
    add(decline and yc < yo and o <= yc and (yc+yo)/2 < close < yo and body >= unit/2,
        "Piercing line", "Dark cloud cover")
    add(decline and yc < yo and abs(yl-l) <= unit/5 and close > yh and body >= unit/3,
        "Tweezer bottom", "Tweezer top")
    add(strong(z) and close-o >= (h-l)*D("0.9") and close-o >= unit
        and close > max(bar[1] for bar in (c,x,y)), "Bullish marubozu breakout", "Bearish marubozu breakdown")

    if close > yh and spread >= unit/2:
        pin = lower >= 2*body and upper <= spread/5 and lower >= spread*D("0.6")
        inverted = upper >= 2*body and lower <= spread/5 and upper >= spread*D("0.6")
        if prior_decline and yl < min(c[2],x[2]):
            if body <= spread/10:
                add(pin, "Dragonfly doji confirmed", "Gravestone doji confirmed")
                add(not pin and lower >= spread/3 and upper >= spread/3,
                    "Bullish long-legged doji confirmed", "Bearish long-legged doji confirmed")
            else:
                add(pin, "Hammer confirmed", "Shooting star confirmed")
                add(inverted, "Inverted hammer confirmed", "Hanging man confirmed")
                add(not pin and not inverted and body <= spread/3 and min(upper,lower) >= spread/4,
                    "Bullish spinning top confirmed", "Bearish spinning top confirmed")

    xo, xh, xl, xc = x
    down_body = xo-xc
    if xc < b[3] and down_body >= max(unit/2,(xh-xl)/2):
        inside = xc < yo < yc < xo and body < down_body/2
        add(inside and close > xh, "Three inside up", "Three inside down")
        add(body <= down_body/3 and max(yo,yc) <= xc+down_body/3
            and strong(z) and close > (xo+xc)/2 and close > yh, "Morning star", "Evening star")
    add(prior_decline and xc < xo and yo <= xc and yc >= xo and yc-yo > xo-xc
        and strong(y) and close > yh, "Three outside up", "Three outside down")
    add(c[3] < a[3] and all(strong(t) for t in (x,y,z)) and xo <= yo <= xc < yc < close
        and yo <= o <= yc, "Three white soldiers", "Three black crows")
    add(yc < c[3] and body >= unit/2 and yc < yo and yc < o < close < yo and close-o < body/2,
        "Bullish harami", "Bearish harami")
    return hits


def pivots(bars):
    """Require two completed bars on either side. Ignore ambiguous outside bars."""
    points = []
    for i in range(max(2, len(bars)-46), len(bars)-2):
        others = bars[i-2:i]+bars[i+1:i+3]
        high = bars[i][1] > max(b[1] for b in others)
        low = bars[i][2] < min(b[2] for b in others)
        if high == low:
            continue
        d = 1 if high else -1
        value = bars[i][1 if high else 2]
        if points and points[-1][1] == d:
            if d*(value-points[-1][2]) > 0:
                points[-1] = (i,d,value)
        else:
            points.append((i,d,value))
    return points


def line(points, index):
    first, last = points[0], points[-1]
    return first[2]+(last[2]-first[2])*(index-first[0])/(last[0]-first[0])


def chart_patterns(bars, side):
    points = pivots(bars)
    if len(points) < 3:
        return []
    unit = scale(bars)
    tol = unit/2
    now = len(bars)-1
    hits = []

    def breakout(start, edge):
        return (side*(bars[now][3]-edge(now)) > 0 and
                all(side*(bars[k][3]-edge(k)) <= 0 for k in range(start, now)))

    # Classify before shortlisting: the newest matching neckline takes precedence.
    for end in range(len(points), max(2,len(points)-3), -1):
        node = points[end-1]
        if node[1] != -side or now-node[0] > 14:
            continue
        for size in (5,3):
            if end < size:
                continue
            seq = points[end-size:end]
            extrema = [p[2]*side for p in seq[::2]]
            neck = seq[1::2]
            if min(p[2]*side for p in neck)-max(extrema) < unit:
                continue
            if len(neck) == 2 and abs(neck[0][2]-neck[1][2]) > unit:
                continue
            if abs(extrema[0]-extrema[-1]) > tol:
                continue
            if size == 3:
                name = "Double bottom" if side == 1 else "Double top"
            elif max(extrema)-min(extrema) <= tol:
                name = "Triple bottom" if side == 1 else "Triple top"
            elif extrema[1] < min(extrema[0],extrema[-1])-tol:
                name = "Inverse head and shoulders" if side == 1 else "Head and shoulders"
            else:
                continue

            def neckline(i):
                return neck[0][2] if len(neck) == 1 else line(neck,i)

            if side*(neckline(now)-node[2]) >= unit/2 and breakout(node[0],neckline):
                hits.append((name,neckline(now),seq[0][0]))
                break
        if hits:
            break

    if side != 1 or len(points) < 6:
        return hits
    seq = points[-6:]
    first = seq[0][0]
    highs = [p for p in seq if p[1] == 1]
    lows = [p for p in seq if p[1] == -1]
    if any(abs(line(group,group[1][0])-group[1][2]) > tol for group in (highs,lows)):
        return hits

    def upper(i):
        return line(highs,i)

    def lower(i):
        return line(lows,i)

    width = upper(first)-lower(first)
    final = upper(now)-lower(now)
    if min(width,final) <= 0 or max(width,final) < unit:
        return hits
    u, l = upper(now)-upper(first), lower(now)-lower(first)
    if width-final > tol and u < l < -tol and breakout(first,upper):
        if all(bars[i][1] <= upper(i)+tol and bars[i][2] >= lower(i)-tol for i in range(first,now)):
            hits.append(("Falling wedge",upper(now),first))
    return hits
