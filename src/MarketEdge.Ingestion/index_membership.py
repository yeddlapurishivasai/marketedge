"""Observed official index membership, independent of weights and stock mapping."""
import csv
import io
import logging
import re
from datetime import datetime, timezone

import requests
from lxml import etree, html

import db

logger = logging.getLogger("ingestion.membership")
COUNTS = {"NIFTY50": 50, "SENSEX": 30}
NIFTY_URLS = (
    "https://www.niftyindices.com/IndexConstituent/ind_nifty50list.csv",
    "https://nsearchives.nseindia.com/content/indices/ind_nifty50list.csv",
)
SENSEX_URLS = (
    "https://www.bseindia.com/sensex/IndicesWatch_Weight?iname=BSE30&index_Code=16",
    "https://beta.bseindia.com/sensex/IndicesWatch_Weight.aspx?iname=BSE30&index_Code=16",
    "https://api.bseindia.com/BseIndiaAPI/api/IndicesWatch_Weight/w?iname=BSE30&index_Code=16",
)
EQUITY_URL = "https://nsearchives.nseindia.com/content/equities/EQUITY_L.csv"


def _key(value):
    return re.sub(r"[^a-z0-9]", "", str(value).lower())


def _records(text):
    return [{_key(k): (v or "").strip() for k, v in row.items() if k}
            for row in csv.DictReader(io.StringIO(text.lstrip("\ufeff")))]


def _member(row):
    r = {_key(k): str(v).strip() if v is not None else "" for k, v in row.items()}

    def first(*keys):
        return next((r[k] for k in keys if r.get(k)), "")

    return {
        "isin": first("isincode", "isinnumber", "isinno", "isin").upper(),
        "symbol": first("nsesymbol", "symbol").upper() or None,
        "company_name": first("companyname", "nameofcompany", "scripname", "securityname", "company"),
    }


def validate(index_code, members):
    expected = COUNTS[index_code]
    if len(members) != expected:
        raise ValueError(f"{index_code}: expected {expected} members, received {len(members)}")
    isins = [m["isin"] for m in members]
    if len(set(isins)) != expected or any(not re.fullmatch(r"IN[A-Z0-9]{10}", i) for i in isins):
        raise ValueError(f"{index_code}: missing, invalid or duplicate ISIN identities")
    if any(not m.get("company_name") or len(m["company_name"]) > 300 for m in members):
        raise ValueError(f"{index_code}: missing/oversized company name")
    stock_ids = [m["stock_id"] for m in members if m.get("stock_id") is not None]
    if len(stock_ids) != len(set(stock_ids)):
        raise ValueError(f"{index_code}: duplicate mapped StockIds")
    return members


def parse_nifty(text):
    return validate("NIFTY50", [_member(r) for r in _records(text)])


def _sensex_tables(doc):
    for table in doc.xpath("//table"):
        # Only direct rows: Web Forms wraps the grid in layout tables and nests
        # its pager inside a final row; neither is constituent data.
        trs = table.xpath("./tr | ./thead/tr | ./tbody/tr")
        header = next((tr for tr in trs if tr.xpath("./th")), None)
        if header is None:
            continue
        headers = [_key(c.text_content()) for c in header.xpath("./th")]
        if not {"isin", "isinno", "isincode", "isinnumber"}.intersection(headers):
            continue
        rows = []
        for tr in trs:
            cells = tr.xpath("./td")
            if len(cells) == len(headers) and all(c.get("colspan", "1") == "1" for c in cells):
                rows.append(_member(dict(zip(headers, [c.text_content().strip() for c in cells]))))
        yield table, rows


def parse_sensex(response):
    """Accept only a full identified table; a 200 HTML/Angular shell is not data."""
    candidates = []
    try:
        payload = response.json()
    except ValueError:
        payload = None
    if isinstance(payload, list):
        candidates.append(payload)
    elif isinstance(payload, dict):
        candidates.extend(v for v in payload.values() if isinstance(v, list))
    for rows in candidates:
        try:
            return validate("SENSEX", [_member(r) for r in rows if isinstance(r, dict)])
        except ValueError:
            continue
    doc = html.fromstring(response.content)
    for _, rows in _sensex_tables(doc):
        try:
            return validate("SENSEX", rows)
        except ValueError:
            continue
    raise ValueError("SENSEX official candidate contains no validated 30-member ISIN table")


def _fetch_sensex(session, response, url):
    try:
        return parse_sensex(response)
    except ValueError:
        doc = html.fromstring(response.content)
    for table, first_page in _sensex_tables(doc):
        if not 0 < len(first_page) < COUNTS["SENSEX"]:
            continue
        pages = {}
        for href in table.xpath(".//a/@href"):
            match = re.fullmatch(r"javascript:__doPostBack\('([^']+)','Page\$(\d+)'\)", href)
            if match:
                page = int(match[2])
                if 1 < page <= 4:
                    pages[page] = match[1]
        if not pages:
            continue
        members = list(first_page)
        current_doc = doc
        for page, target in sorted(pages.items()):
            fields = {
                el.get("name"): el.get("value", "")
                for el in current_doc.xpath('//form//input[@type="hidden"]') if el.get("name")
            }
            if "__VIEWSTATE" not in fields:
                raise ValueError("SENSEX pager has no public Web Forms state")
            fields.update({"__EVENTTARGET": target, "__EVENTARGUMENT": f"Page${page}"})
            # Follow the public grid's ordinary pagination action, using exactly
            # the hidden fields supplied to any unauthenticated page visitor.
            following = session.post(url, data=fields, timeout=20)
            following.raise_for_status()
            current_doc = html.fromstring(following.content)
            grids = [(grid, rows) for grid, rows in _sensex_tables(current_doc)
                     if grid.get("id") == table.get("id")]
            if len(grids) != 1:
                raise ValueError("SENSEX pager did not return the same constituent grid")
            members.extend(grids[0][1])
        return validate("SENSEX", members)
    raise ValueError("SENSEX official candidate contains no complete 30-member ISIN table")


def parse_crosswalk(text):
    result = {}
    for row in _records(text):
        member = _member(row)
        isin, symbol = member["isin"], member["symbol"]
        if not re.fullmatch(r"IN[A-Z0-9]{10}", isin) or not symbol:
            continue
        if isin in result and result[isin] != symbol:
            raise ValueError(f"Ambiguous official NSE ISIN crosswalk: {isin}")
        result[isin] = symbol
    if not result:
        raise ValueError("Official NSE equity crosswalk is empty")
    return result


def fetch_members(session, index_code):
    errors = []
    urls = NIFTY_URLS if index_code == "NIFTY50" else SENSEX_URLS
    for url in urls:
        try:
            response = session.get(url, timeout=20)
            response.raise_for_status()
            members = parse_nifty(response.text) if index_code == "NIFTY50" else _fetch_sensex(
                session, response, url)
            return members, url
        except (requests.RequestException, ValueError, TypeError, etree.LxmlError) as exc:
            errors.append(f"{url}: {exc}")
    raise ValueError("; ".join(errors))


def refresh(conn, *, force=False):
    """Keep the last complete snapshot on failure; never invent an effective date."""
    session = requests.Session()
    session.headers.update({"User-Agent": "Mozilla/5.0", "Accept-Language": "en-IN,en;q=0.9",
                            "Referer": "https://www.bseindia.com/"})
    catalogue = db.get_indian_stock_catalogue(conn)
    crosswalk = None
    had_error = False
    try:
        for code in COUNTS:
            now = datetime.now(timezone.utc).replace(tzinfo=None)
            cached = db.get_latest_index_members(conn, code)
            if not force and cached and cached[0]["snapshot_date"] == now.date():
                try:
                    validate(code, cached)
                    logger.info("%s: using validated same-day membership captured at %s",
                                code, cached[0]["captured_at"])
                    if cached[0].get("source_error"):
                        had_error = True
                        logger.error("%s: cached membership retains source failure: %s",
                                     code, cached[0]["source_error"])
                    for member in cached:
                        if member.get("stock_id") is None:
                            logger.warning("%s cached mapping gap: ISIN=%s NSE=%s company=%s",
                                           code, member["isin"], member.get("symbol"),
                                           member["company_name"])
                    continue
                except ValueError:
                    pass
            try:
                members, source_url = fetch_members(session, code)
                captured_at = datetime.now(timezone.utc).replace(tzinfo=None)
                if crosswalk is None:
                    try:
                        response = session.get(EQUITY_URL, timeout=20)
                        response.raise_for_status()
                        crosswalk = parse_crosswalk(response.text)
                    except (requests.RequestException, ValueError) as exc:
                        crosswalk = {}
                        logger.error("Official NSE ISIN crosswalk unavailable: %s", exc)
                for m in members:
                    # The Nifty constituent CSV itself is an official ISIN/NSE crosswalk.
                    symbol = crosswalk.get(m["isin"]) or (m["symbol"] if code == "NIFTY50" else None)
                    m["symbol"] = symbol
                    m["stock_id"] = catalogue.get(symbol) if symbol else None
                    if m["stock_id"] is None:
                        logger.warning("%s mapping gap: ISIN=%s NSE=%s company=%s",
                                       code, m["isin"], symbol, m["company_name"])
                validate(code, members)
                db.save_index_members(conn, code, members, source_url, captured_at)
                logger.info("%s: persisted complete %s-member observed snapshot", code, len(members))
            except Exception as exc:  # best effort between independent official sources
                conn.rollback()
                had_error = True
                logger.error("%s membership refresh failed; retaining last successful snapshot: %s",
                             code, exc)
                db.record_index_membership_error(conn, code, now, str(exc))
        return not had_error
    finally:
        session.close()
