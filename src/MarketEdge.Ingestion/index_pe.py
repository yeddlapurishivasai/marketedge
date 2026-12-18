"""Point-in-time official index P/E and closing levels; gaps are never estimates."""
from __future__ import annotations

import csv
import io
import logging
import re
import time
from dataclasses import dataclass
from datetime import date, datetime, timedelta, timezone
from decimal import Decimal

import requests

import index_pricing

logger = logging.getLogger("ingestion.index_pe")
ARCHIVES = {
    "NIFTY50": "https://nsearchives.nseindia.com/content/indices/ind_close_all_{day}.csv",
    "SENSEX": "https://www.bseindia.com/Downloads/AllIndices/AllIndices_{day}.csv",
}
IST = timezone(timedelta(hours=5, minutes=30))
NA_MARKERS = {"", "-", "--", "NA", "N/A", "N.A.", "NOT AVAILABLE"}
REQUEST_INTERVAL = 0.25
MAX_ATTEMPTS = 2
MAX_CONSECUTIVE_FAILURES = 3


@dataclass(frozen=True)
class Observation:
    trade_date: date
    pe: Decimal | None
    unavailable_reason: str | None
    source_url: str
    captured_at: datetime
    close: Decimal | None = None
    dividend_percent: Decimal | None = None


class ProviderError(Exception):
    pass


class CircuitOpen(ProviderError):
    pass


def _utc_now():
    return datetime.now(timezone.utc).replace(tzinfo=None)


def archive_url(index_code, day):
    return ARCHIVES[index_code].format(day=day.strftime("%d%m%Y"))


def _reported_amount(raw, index_code, label, precision):
    if not re.fullmatch(r"[0-9]+(?:\.[0-9]+)?", raw):
        raise ValueError(f"{index_code}: malformed reported {label} {raw!r}")
    amount = Decimal(raw)
    if not amount.is_finite() or not 0 < amount < Decimal(10) ** (precision - 6):
        raise ValueError(f"{index_code}: reported {label} outside DECIMAL({precision},6)")
    if amount != amount.quantize(Decimal("0.000001")):
        raise ValueError(f"{index_code}: reported {label} exceeds six decimal places")
    return amount


def parse_report(text, index_code, requested_date, *, today=None):
    """Return (P/E, unavailable reason, close) from one identified, dated official row."""
    return _parse_valuation(text, index_code, requested_date, today=today)[:3]


def _parse_valuation(text, index_code, requested_date, *, today=None):
    today = today or datetime.now(IST).date()
    if requested_date > today:
        raise ValueError("Future archive dates are not observations")
    if index_code not in ARCHIVES:
        raise ValueError(f"Unsupported index: {index_code}")
    if len(text) > 1_000_000 or re.search(r"<\s*(?:!doctype|html|head|body)\b", text, re.I):
        raise ValueError("Official archive returned HTML or an oversized response")
    reader = csv.reader(io.StringIO(text.lstrip("\ufeff")), strict=True)
    try:
        headers = [h.strip().lower() for h in next(reader)]
        required = ({"index name", "index date", "p/e", "closing index value"}
                    if index_code == "NIFTY50" else
                    {"date", "index code", "index id", "index name", "p/e", "close"})
        if not required.issubset(headers) or len(headers) != len(set(headers)):
            raise ValueError("Official archive has missing or duplicate CSV columns")
        targets = []
        for values in reader:
            if not values:
                continue
            if len(values) != len(headers):
                raise ValueError("Official archive has a malformed CSV row")
            row = dict(zip(headers, (v.strip() for v in values)))
            if index_code == "NIFTY50":
                candidate = row["index name"] == "Nifty 50"
            else:
                candidate = (row["index code"] == "SENSEX" or row["index id"] == "1"
                             or row["index name"] in {"BSE SENSEX", "S&P BSE SENSEX"})
            if candidate:
                targets.append(row)
    except (StopIteration, csv.Error) as exc:
        raise ValueError("Official archive is not a valid CSV report") from exc
    if len(targets) != 1:
        raise ValueError(f"{index_code}: expected exactly one identified target, got {len(targets)}")
    row = targets[0]
    if index_code == "SENSEX" and not (
        row["index code"] == "SENSEX" and row["index id"] == "1"
        and row["index name"] in {"BSE SENSEX", "S&P BSE SENSEX"}
    ):
        raise ValueError("SENSEX archive identity does not match code, ID and name")
    observed_date = datetime.strptime(
        row["index date"] if index_code == "NIFTY50" else row["date"],
        "%d-%m-%Y" if index_code == "NIFTY50" else "%m/%d/%Y",
    ).date()
    if observed_date != requested_date or observed_date > today:
        raise ValueError(f"{index_code}: report date {observed_date} differs from archive {requested_date}")
    close = _reported_amount(
        row["closing index value"] if index_code == "NIFTY50" else row["close"],
        index_code, "close", 20,
    )
    raw = row["p/e"]
    dividend = index_pricing.dividend_percent(row.get("div yield"))
    if raw.upper() in NA_MARKERS:
        return None, f"Official report P/E unavailable ({raw or 'blank'})", close, dividend
    return _reported_amount(raw, index_code, "P/E", 18), None, close, dividend


class _ArchiveClient:
    def __init__(self, session):
        self.session = session
        self.last_request = None

    def fetch(self, url):
        for attempt in range(MAX_ATTEMPTS):
            if self.last_request is not None:
                delay = REQUEST_INTERVAL - (time.monotonic() - self.last_request)
                if delay > 0:
                    time.sleep(delay)
            self.last_request = time.monotonic()
            try:
                response = self.session.get(url, timeout=(5, 20), allow_redirects=False)
                if response.status_code == 404:
                    return None
                if response.status_code in (401, 403, 429):
                    raise CircuitOpen(f"Official archive HTTP {response.status_code}: {url}")
                if response.status_code == 200:
                    response.encoding = "utf-8-sig"
                    return response.text
                error = f"Official archive HTTP {response.status_code}: {url}"
                retryable = response.status_code >= 500
            except requests.RequestException as exc:
                error = f"Official archive request failed: {url}: {exc}"
                retryable = True
            if not retryable or attempt == MAX_ATTEMPTS - 1:
                raise ProviderError(error)
            time.sleep(2 ** attempt)
        raise AssertionError("Unreachable retry state")


def _require_schema(conn):
    cursor = conn.cursor()
    try:
        cursor.execute("""SELECT TOP (0) IndexCode, TradeDate, Pe, UnavailableReason,
                          SourceUrl, CapturedAt FROM [options].[IndexPeHistory]""")
        cursor.execute("""SELECT TOP (0) IndexCode, LastAttemptAt, LastSuccessAt,
                          LastError, SourceUrl FROM [options].[IndexPeSources]""")
        cursor.execute("""SELECT TOP (0) IndexCode, TradeDate, CapturedAt, Pe,
                          UnavailableReason, [Close], SourceUrl
                          FROM [options].[IndexValuationObservations]""")
    finally:
        cursor.close()


def _read_scope(conn, code, today, backfill):
    cursor = conn.cursor()
    try:
        latest = cursor.execute(
            "SELECT MAX(TradeDate) FROM [options].[IndexPeHistory] WHERE IndexCode = ?", code
        ).fetchone()[0]
        if latest and latest > today:
            raise ValueError(f"{code}: stored history contains a future trade date")
        try:
            lower = today.replace(year=today.year - 1)
        except ValueError:
            lower = today.replace(year=today.year - 1, day=28)
        start = lower if backfill or latest is None else max(lower, latest - timedelta(days=7))
        sessions = cursor.execute("""
            SELECT SessionDate, IsTradingDay, CloseTime FROM [options].[ExchangeSessions]
            WHERE IndexCode = ? AND SessionDate >= ? AND SessionDate <= ?
        """, code, start, today).fetchall()
        # Release calendar/history reads before any slow network requests.
        conn.commit()
        return start, {row[0]: (bool(row[1]), row[2]) for row in sessions}
    finally:
        cursor.close()


_OBSERVATION_APPEND = """
    DECLARE @IndexCode NVARCHAR(20) = ?, @TradeDate DATE = ?,
            @Pe DECIMAL(18,6) = ?, @Reason NVARCHAR(200) = ?,
            @Close DECIMAL(20,6) = ?, @SourceUrl NVARCHAR(500) = ?,
            @CapturedAt DATETIME2 = ?;
    DECLARE @LegacyCapturedAt DATETIME2, @LegacyPe DECIMAL(18,6),
            @LegacyReason NVARCHAR(200), @LegacySourceUrl NVARCHAR(500),
            @LatestCapturedAt DATETIME2;

    -- Lock the legacy key first, including its gap, in every overlapping job.
    SELECT @LegacyCapturedAt = CapturedAt, @LegacyPe = Pe,
           @LegacyReason = UnavailableReason, @LegacySourceUrl = SourceUrl
    FROM [options].[IndexPeHistory] WITH (UPDLOCK, HOLDLOCK)
    WHERE IndexCode = @IndexCode AND TradeDate = @TradeDate;
    SELECT @LatestCapturedAt = MAX(CapturedAt)
    FROM [options].[IndexValuationObservations] WITH (UPDLOCK, HOLDLOCK)
    WHERE IndexCode = @IndexCode AND TradeDate = @TradeDate;

    IF @LegacyCapturedAt IS NOT NULL
    BEGIN
        IF EXISTS (
            SELECT 1 FROM [options].[IndexValuationObservations] AS o
            WHERE o.IndexCode = @IndexCode AND o.TradeDate = @TradeDate
              AND o.CapturedAt = @LegacyCapturedAt AND EXISTS (
                SELECT @LegacyPe, @LegacyReason COLLATE Latin1_General_100_BIN2,
                       @LegacySourceUrl COLLATE Latin1_General_100_BIN2
                EXCEPT SELECT o.Pe, o.UnavailableReason COLLATE Latin1_General_100_BIN2,
                              o.SourceUrl COLLATE Latin1_General_100_BIN2)
        )
            THROW 50001, 'Legacy P/E conflicts with the existing observation timestamp', 1;

        -- Never attach a newly fetched price to the old P/E capture timestamp.
        INSERT INTO [options].[IndexValuationObservations]
            (IndexCode, TradeDate, CapturedAt, Pe, UnavailableReason, [Close], SourceUrl)
        SELECT h.IndexCode, h.TradeDate, h.CapturedAt, h.Pe, h.UnavailableReason,
               NULL, h.SourceUrl
        FROM [options].[IndexPeHistory] AS h
        WHERE h.IndexCode = @IndexCode AND h.TradeDate = @TradeDate
          AND NOT EXISTS (
              SELECT 1 FROM [options].[IndexValuationObservations] AS o
              WHERE o.IndexCode = h.IndexCode AND o.TradeDate = h.TradeDate
                AND o.CapturedAt = h.CapturedAt);
    END;

    IF EXISTS (
        SELECT 1 FROM [options].[IndexValuationObservations] AS o
        WHERE o.IndexCode = @IndexCode AND o.TradeDate = @TradeDate
          AND o.CapturedAt = @CapturedAt AND EXISTS (
            SELECT @Pe, @Reason COLLATE Latin1_General_100_BIN2, @Close,
                   @SourceUrl COLLATE Latin1_General_100_BIN2
            EXCEPT SELECT o.Pe, o.UnavailableReason COLLATE Latin1_General_100_BIN2,
                          o.[Close], o.SourceUrl COLLATE Latin1_General_100_BIN2)
    )
        THROW 50002, 'Conflicting index valuation at the same capture timestamp', 1;

    IF @LegacyCapturedAt > @CapturedAt AND EXISTS (
        SELECT @Pe, @Reason COLLATE Latin1_General_100_BIN2,
               @SourceUrl COLLATE Latin1_General_100_BIN2
        EXCEPT SELECT @LegacyPe, @LegacyReason COLLATE Latin1_General_100_BIN2,
                      @LegacySourceUrl COLLATE Latin1_General_100_BIN2)
        THROW 50003, 'Stale capture cannot replace newer legacy P/E values', 1;

    -- Compare only the latest paired capture, not any matching earlier revision.
    IF EXISTS (
        SELECT @Pe, @Reason COLLATE Latin1_General_100_BIN2, @Close,
               @SourceUrl COLLATE Latin1_General_100_BIN2
        EXCEPT
        SELECT latest.Pe, latest.UnavailableReason COLLATE Latin1_General_100_BIN2,
               latest.[Close], latest.SourceUrl COLLATE Latin1_General_100_BIN2
        FROM (
            SELECT TOP (1) Pe, UnavailableReason, [Close], SourceUrl
            FROM [options].[IndexValuationObservations]
            WHERE IndexCode = @IndexCode AND TradeDate = @TradeDate AND [Close] IS NOT NULL
            ORDER BY CapturedAt DESC
        ) AS latest
    )
    BEGIN
        IF @CapturedAt <= @LatestCapturedAt OR @CapturedAt <= @LegacyCapturedAt
            THROW 50004, 'Stale capture cannot revise newer index valuations', 1;

        INSERT INTO [options].[IndexValuationObservations]
            (IndexCode, TradeDate, CapturedAt, Pe, UnavailableReason, [Close], SourceUrl)
        VALUES (@IndexCode, @TradeDate, @CapturedAt, @Pe, @Reason, @Close, @SourceUrl);
    END;
"""
_HISTORY_MERGE = """
    MERGE [options].[IndexPeHistory] WITH (HOLDLOCK) AS t
    USING (SELECT CAST(? AS NVARCHAR(20)) AS IndexCode, CAST(? AS DATE) AS TradeDate,
                  CAST(? AS DECIMAL(18,6)) AS Pe, CAST(? AS NVARCHAR(200)) AS UnavailableReason,
                  CAST(? AS NVARCHAR(500)) AS SourceUrl, CAST(? AS DATETIME2) AS CapturedAt) s
    ON t.IndexCode = s.IndexCode AND t.TradeDate = s.TradeDate
    WHEN MATCHED AND EXISTS (
        SELECT s.Pe, s.UnavailableReason COLLATE Latin1_General_100_BIN2,
               s.SourceUrl COLLATE Latin1_General_100_BIN2
        EXCEPT SELECT t.Pe, t.UnavailableReason COLLATE Latin1_General_100_BIN2,
                      t.SourceUrl COLLATE Latin1_General_100_BIN2)
    THEN UPDATE SET Pe = s.Pe, UnavailableReason = s.UnavailableReason,
                    SourceUrl = s.SourceUrl, CapturedAt = s.CapturedAt
    WHEN NOT MATCHED THEN INSERT (IndexCode, TradeDate, Pe, UnavailableReason, SourceUrl, CapturedAt)
        VALUES (s.IndexCode, s.TradeDate, s.Pe, s.UnavailableReason, s.SourceUrl, s.CapturedAt);
"""
_SOURCE_MERGE = """
    MERGE [options].[IndexPeSources] WITH (HOLDLOCK) AS t
    USING (SELECT CAST(? AS NVARCHAR(20)) AS IndexCode, CAST(? AS DATETIME2) AS LastAttemptAt,
                  CAST(? AS DATETIME2) AS LastSuccessAt, CAST(? AS NVARCHAR(2000)) AS LastError,
                  CAST(? AS NVARCHAR(500)) AS SourceUrl) s
    ON t.IndexCode = s.IndexCode
    WHEN MATCHED THEN UPDATE SET LastAttemptAt = s.LastAttemptAt,
        LastSuccessAt = COALESCE(s.LastSuccessAt, t.LastSuccessAt),
        LastError = s.LastError, SourceUrl = s.SourceUrl
    WHEN NOT MATCHED THEN INSERT (IndexCode, LastAttemptAt, LastSuccessAt, LastError, SourceUrl)
        VALUES (s.IndexCode, s.LastAttemptAt, s.LastSuccessAt, s.LastError, s.SourceUrl);
"""


def _persist(conn, code, observations, attempted_at, error):
    """Append revisions and update the legacy cache/status in one transaction."""
    cursor = conn.cursor()
    try:
        for o in sorted(observations, key=lambda o: (o.trade_date, o.captured_at)):
            if o.close is None:
                raise ValueError("New index valuation captures require an official closing level")
            close = _reported_amount(str(o.close), code, "close", 20)
            amount = str(o.pe) if o.pe is not None else None
            cursor.execute(
                _OBSERVATION_APPEND, code, o.trade_date, amount, o.unavailable_reason,
                str(close), o.source_url, o.captured_at,
            )
            # SQL Server may report a later statement's error while advancing results.
            while cursor.nextset():
                pass
            cursor.execute(
                _HISTORY_MERGE, code, o.trade_date, amount,
                o.unavailable_reason, o.source_url, o.captured_at,
            )
        cursor.execute(
            _SOURCE_MERGE, code, attempted_at, None if error else _utc_now(),
            error[:2000] if error else None,
            ARCHIVES[code].rsplit("/", 1)[0] + "/",
        )
        conn.commit()
    except Exception:
        conn.rollback()
        raise
    finally:
        cursor.close()


def refresh(conn, *, now=None, backfill=False) -> bool:
    """Bootstrap one calendar year, then recheck a seven-day overlap on the existing job.

    ``now`` anchors coverage/session completion (naive values mean UTC). Audit times
    always use the actual UTC capture clock, not the requested historical date.
    """
    clock = now or datetime.now(timezone.utc)
    if clock.tzinfo is None:
        clock = clock.replace(tzinfo=timezone.utc)
    local_now = clock.astimezone(IST)
    try:
        _require_schema(conn)
    except Exception:
        conn.rollback()
        logger.exception("Index P/E schema unavailable; publish the additive dacpac")
        return False
    session = requests.Session()
    session.headers.update({
        "User-Agent": "MarketEdge/1.0 (personal stock research)",
        "Referer": "https://www.bseindia.com/",
    })
    client = _ArchiveClient(session)
    all_ok = True
    try:
        for code in ARCHIVES:
            attempted_at = _utc_now()
            observations, errors, missing = [], [], []
            skipped = failures = requested = 0
            start = None
            try:
                start, sessions = _read_scope(conn, code, local_now.date(), backfill)
                day = local_now.date()
                while day >= start:
                    verified = sessions.get(day)
                    completed = False
                    if verified:
                        trading, close_time = verified
                        completed = trading and close_time is not None and (
                            datetime.combine(day, close_time, tzinfo=IST) <= local_now)
                        if not trading or (close_time is not None and not completed):
                            skipped += 1
                            day -= timedelta(days=1)
                            continue
                    url = archive_url(code, day)
                    requested += 1
                    try:
                        text = client.fetch(url)
                        if text is None:
                            missing.append(day)
                            logger.debug("%s: no published archive at %s (verified completed session=%s)",
                                         code, url, completed)
                            if completed:
                                errors.append(f"{day}: expected completed trading-session archive missing (404)")
                        else:
                            pe, reason, close, dividend = _parse_valuation(text, code, day, today=local_now.date())
                            observations.append(Observation(day, pe, reason, url, _utc_now(), close, dividend))
                        failures = 0
                    except (ProviderError, ValueError) as exc:
                        errors.append(f"{day}: {exc}")
                        logger.error("%s P/E: %s", code, errors[-1])
                        failures += 1
                        if isinstance(exc, CircuitOpen) or failures >= MAX_CONSECUTIVE_FAILURES:
                            errors.append(f"Circuit stopped coverage at {day}; earlier dates were not attempted")
                            break
                    day -= timedelta(days=1)
                if not observations:
                    errors.append("No usable official daily observations returned in this refresh")
            except Exception as exc:
                conn.rollback()
                errors.append(f"History/calendar read or refresh failed: {exc}")
                logger.exception("%s P/E refresh failed", code)
            error = "; ".join(errors) if errors else None
            try:
                _persist(conn, code, observations, attempted_at, error)
            except Exception as exc:
                all_ok = False
                logger.exception("%s P/E history/status write failed", code)
                try:
                    _persist(conn, code, [], attempted_at, f"History/status write failed: {exc}")
                except Exception:
                    logger.exception("%s P/E failure status could not be persisted", code)
            if observations:
                try:
                    index_pricing.append(conn, code, [
                        (o.trade_date, o.captured_at, o.dividend_percent, o.source_url) for o in observations
                    ])
                except Exception:
                    logger.exception("%s dividend history unavailable; P/E refresh unaffected", code)
            if error:
                all_ok = False
                logger.error("%s P/E refresh incomplete: %s", code, error)
            logger.info(
                "%s P/E coverage %s..%s: requested=%s observed=%s missing404=%s "
                "calendar-skipped=%s errors=%s (missing dates remain gaps)",
                code, start, local_now.date(), requested, len(observations),
                len(missing), skipped, len(errors),
            )
        session.headers["Referer"] = index_pricing.RELEASES
        try:
            index_pricing.refresh_rate(conn, client.fetch, local_now.date())
        except Exception:
            logger.exception("RBI 91-day rate refresh unavailable; P/E refresh unaffected")
    finally:
        session.close()
    return all_ok
