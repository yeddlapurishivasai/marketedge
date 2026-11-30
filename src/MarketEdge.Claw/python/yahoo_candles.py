"""Fixed single-symbol Yahoo candle protocol; invoked in an isolated Python 3.12 venv."""

import json
import logging
import re
import sys
from decimal import Decimal, InvalidOperation
from importlib.metadata import PackageNotFoundError, version

VERSION = 1
YFINANCE_VERSION = "0.2.66"
MAX_INPUT = 512
MAX_ROWS = 60
LOOKBACK = 7 * 86400
FIELDS = ("Open", "High", "Low", "Close", "Volume")
SYMBOL = {
    "india": re.compile(r"[A-Z0-9](?:[A-Z0-9&-]{0,18}[A-Z0-9])?\.NS"),
    "us": re.compile(r"[A-Z0-9](?:[A-Z0-9-]{0,18}[A-Z0-9])?"),
}


def fail(reason):
    return {"version": VERSION, "error": reason}


def parse_request(raw):
    if not 0 < len(raw) <= MAX_INPUT:
        raise ValueError
    data = json.loads(raw)
    if not isinstance(data, dict) or set(data) != {
        "version", "symbol", "market", "start", "end", "limit"
    }:
        raise ValueError
    market, symbol = data["market"], data["symbol"]
    start, end, limit = data["start"], data["end"], data["limit"]
    if (
        type(data["version"]) is not int
        or data["version"] != VERSION
        or not isinstance(market, str)
        or market not in SYMBOL
        or not isinstance(symbol, str)
        or not SYMBOL[market].fullmatch(symbol)
        or any(type(n) is not int for n in (start, end, limit))
        or not (0 <= start < end <= 4_102_444_800 and end - start == LOOKBACK)
        or not 1 <= limit <= MAX_ROWS
    ):
        raise ValueError
    return data


def prices(open_, high, low, close, volume):
    try:
        o, h, l, c, v = (Decimal(str(n)) for n in (open_, high, low, close, volume))
    except InvalidOperation:
        return None
    if (
        not all(n.is_finite() for n in (o, h, l, c, v))
        or not 0 < l <= min(o, c) <= max(o, c) <= h
        or not 0 <= v <= 2**64 - 1
        or v != v.to_integral_value()
        or any(n.adjusted() > 19 or n.adjusted() < -20 for n in (o, h, l, c))
    ):
        return None
    fields = [format(n, "f") for n in (o, h, l, c)]
    if any(len(field) > 30 for field in fields):
        return None
    return [*fields, int(v)]


def normalize(frame, data):
    if frame.empty:
        return fail("no_completed_candle")
    if len(frame) > LOOKBACK // 300 or frame.index.tz is None:
        return fail("invalid_response")
    if frame.columns.nlevels == 2:
        frame = frame.xs(data["symbol"], axis=1, level=1)
    if frame.columns.nlevels != 1 or not frame.columns.is_unique:
        return fail("invalid_response")
    rows = {}
    for stamp, *values in frame[list(FIELDS)].itertuples(name=None):
        seconds = stamp.timestamp()
        if not (data["start"] <= seconds <= data["end"] - 300) or seconds % 300:
            continue
        if seconds in rows:
            return fail("invalid_response")
        values = prices(*values)
        if values is not None:
            rows[seconds] = [int(seconds), *values]
    if not rows:
        return fail("no_completed_candle")
    return {
        "version": VERSION,
        "symbol": data["symbol"],
        "rows": [rows[key] for key in sorted(rows)[-data["limit"]:]],
    }


def download(data):
    try:
        if (
            sys.version_info[:2] != (3, 12)
            or sys.prefix == sys.base_prefix
            or version("yfinance") != YFINANCE_VERSION
        ):
            return fail("not_configured")
        import yfinance as yf
        from curl_cffi.requests.exceptions import Timeout
        from yfinance import cache
        from yfinance.exceptions import YFPricesMissingError, YFRateLimitError
    except (ImportError, PackageNotFoundError):
        return fail("not_configured")

    # yfinance 0.2.66's cache module exposes these cache interfaces. Skip its disk-backed
    # cookie/timezone databases rather than letting an isolated read write user cache state.
    class NoCache:
        def lookup(self, key):
            return None

        def store(self, key, value):
            pass

    cache.get_tz_cache = cache.get_cookie_cache = cache.get_isin_cache = NoCache
    logging.getLogger("yfinance").disabled = True
    try:
        frame = yf.Ticker(data["symbol"]).history(
            period=None,
            start=data["start"],
            end=data["end"],
            interval="5m",
            prepost=False,
            actions=False,
            auto_adjust=False,
            back_adjust=False,
            repair=False,
            keepna=False,
            rounding=False,
            timeout=5,
            raise_errors=True,
        )
    except YFRateLimitError:
        return fail("rate_limited")
    except (Timeout, TimeoutError):
        return fail("timeout")
    except YFPricesMissingError:
        return fail("no_completed_candle")
    except Exception:
        return fail("unavailable")

    try:
        return normalize(frame, data)
    except (AttributeError, ArithmeticError, KeyError, TypeError, ValueError):
        return fail("invalid_response")


def main():
    try:
        request = parse_request(sys.stdin.buffer.read(MAX_INPUT + 1))
    except (UnicodeError, ValueError):
        result = fail("invalid_request")
    else:
        try:
            result = download(request)
        except Exception:
            # Never include upstream messages, URLs, response bodies, or a traceback.
            result = fail("unavailable")
    print(json.dumps(result, allow_nan=False, separators=(",", ":")))


if __name__ == "__main__":
    main()
