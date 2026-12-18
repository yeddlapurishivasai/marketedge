"""Append public pricing inputs as published percentages, with UTC knowledge times."""
from __future__ import annotations

import logging
import re
from datetime import date, datetime, timezone
from decimal import Decimal

from lxml import html

logger = logging.getLogger("ingestion.index_pricing")
RELEASES = "https://www.rbi.org.in/Scripts/BS_PressReleaseDisplay.aspx"
TITLE = "91-Day, 182-Day and 364-Day T-Bill Auction Result: Cut-off"
_MONTHS = "Jan Feb Mar Apr May Jun Jul Aug Sep Oct Nov Dec".split()


def dividend_percent(raw):
    # A missing or withdrawn yield is not zero and must not invalidate P/E.
    if raw and re.fullmatch(r"(?:[0-9]{1,3}(?:\.[0-9]{1,6})?|\.[0-9]{1,6})", raw):
        value = Decimal(raw)
        if value <= 100:
            return value
    return None


def _page(text):
    if not text or len(text) > 1_000_000:
        raise ValueError("Missing or oversized RBI release page")
    return html.fromstring(text)


def _text(node):
    return " ".join(node.text_content().split())


def _date(raw):
    match = re.fullmatch(r"([A-Z][a-z]{2}) ([0-9]{2}), ([0-9]{4})", raw)
    if not match:
        raise ValueError("Missing RBI publication date")
    return date(int(match[3]), _MONTHS.index(match[1]) + 1, int(match[2]))


def discover_release(text, today):
    """Use only dated exact-title links from the official press index, not guessed IDs."""
    releases = []
    for link in _page(text).xpath("//a[@href]"):
        if _text(link) != TITLE:
            continue
        match = re.fullmatch(r"BS_PressReleaseDisplay\.aspx\?prid=([1-9][0-9]{0,9})", link.get("href"))
        headers = link.xpath("ancestor::tr[1]/preceding-sibling::tr[td[@class='tableheader']][1]/td")
        if not match or len(headers) != 1:
            raise ValueError("Unverified RBI release link or publication date")
        published = _date(_text(headers[0]))
        if 0 <= (today - published).days <= 14:
            releases.append((published, f"{RELEASES}?prid={match[1]}"))
    if not releases:
        raise ValueError("No recent verified RBI T-bill release listed")
    latest = max(releases)
    if sum(day == latest[0] for day, _ in releases) != 1:
        raise ValueError("Ambiguous RBI release")
    return latest


def parse_release(text, published):
    page = _page(text)
    headers = [_text(node) for node in page.xpath("//td[@class='tableheader']")]
    dates = [_date(h.removeprefix("Date : ")) for h in headers if h.startswith("Date : ")]
    if dates != [published] or headers.count(TITLE) != 1:
        raise ValueError("RBI publication date or auction title mismatch")
    tables = page.xpath("//table[tr[1]/td[2][normalize-space(.)='T-Bill']]")
    if len(tables) != 1:
        raise ValueError("Missing or ambiguous RBI auction table")
    rows = [[_text(cell) for cell in row.xpath("./td")] for row in tables[0].xpath("./tr")]
    if rows[0] != ["", "T-Bill", "91-Day", "182-Day", "364-Day"]:
        raise ValueError("Unverified RBI 91-day tenor")
    cutoffs = [r for r in rows if len(r) == 5 and r[0] == "II."
               and r[1] == "Cut-off Price (₹) and Implicit Yield at Cut-Off Price"]
    if len(cutoffs) != 1:
        raise ValueError("Missing or ambiguous RBI cut-off yield")
    match = re.fullmatch(r"([0-9]{1,3}\.[0-9]{4})\s*\(YTM: ([0-9]{1,3}\.[0-9]{4})%\)", cutoffs[0][2])
    if not match:
        raise ValueError("Unverified RBI 91-day YTM units")
    price, percent = map(Decimal, match.groups())
    # A 91-day simple ACT/365 yield must reprice the bill to the published
    # cut-off, within rounding of both price and percentage to four places.
    implied = 100 / (1 + percent * 91 / 36500)
    if percent > 100 or abs(implied - price) > Decimal("0.000063"):
        raise ValueError("RBI price and 91-day simple ACT/365 yield disagree")
    return percent


_APPEND = """
    DECLARE @Series NVARCHAR(20) = ?, @Date DATE = ?, @CapturedAt DATETIME2 = ?,
            @Value DECIMAL(9,6) = ?, @Url NVARCHAR(500) = ?,
            @Latest DATETIME2, @OldValue DECIMAL(9,6), @OldUrl NVARCHAR(500);
    SELECT TOP (1) @Latest = CapturedAt, @OldValue = PercentValue, @OldUrl = SourceUrl
    FROM [options].[IndexPricingObservations] WITH (UPDLOCK, HOLDLOCK)
    WHERE Series = @Series AND ObservationDate = @Date
    ORDER BY CapturedAt DESC;
    IF @Latest IS NULL OR EXISTS (
        SELECT @Value, @Url COLLATE Latin1_General_100_BIN2
        EXCEPT SELECT @OldValue, @OldUrl COLLATE Latin1_General_100_BIN2)
    BEGIN
        IF @CapturedAt <= @Latest
            THROW 50005, 'Stale or conflicting index pricing revision', 1;
        INSERT INTO [options].[IndexPricingObservations]
            (Series, ObservationDate, CapturedAt, PercentValue, SourceUrl)
        VALUES (@Series, @Date, @CapturedAt, @Value, @Url);
    END;
"""


def append(conn, series, observations):
    """Separate transaction: an unpublished pricing table cannot roll back P/E."""
    cursor = conn.cursor()
    try:
        for day, captured, value, url in sorted(observations, key=lambda row: row[:2]):
            cursor.execute(_APPEND, series, day, captured, str(value) if value is not None else None, url)
            while cursor.nextset():
                pass
        conn.commit()
        if series != "INR91D" and observations and observations[0][2] is None:
            logger.warning("%s: latest official Div Yield unavailable", series)
    except Exception:
        conn.rollback()
        raise
    finally:
        cursor.close()


def refresh_rate(conn, fetch, today):
    published, url = discover_release(fetch(RELEASES), today)
    value = parse_release(fetch(url), published)
    captured = datetime.now(timezone.utc).replace(tzinfo=None)
    append(conn, "INR91D", [(published, captured, value, url)])
    logger.info("Verified RBI 91-day cut-off YTM published %s: %s", published, url)
