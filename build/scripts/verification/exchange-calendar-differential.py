#!/usr/bin/env python3
"""Compare Meridian's US trading sessions with an optional XNYS reference."""

import argparse
import datetime as dt
import http.client
import json
import re
import socket
import sys
import threading
import urllib.parse
from zoneinfo import ZoneInfo


VERSION = "4.13.4"
MAX_BYTES = 256 * 1024
TIMEOUT_SECONDS = 5


def parse_date(value):
    try:
        result = dt.date.fromisoformat(value)
    except (TypeError, ValueError) as error:
        raise ValueError(f"invalid ISO date: {value!r}") from error
    if result.isoformat() != value:
        raise ValueError(f"invalid ISO date: {value!r}")
    return result


def validate_range(first, last):
    start, end = parse_date(first), parse_date(last)
    if start > end or (end - start).days >= 366:
        raise ValueError("range must be inclusive, ordered, and at most 366 days")
    return start, end


def validate_origin(origin):
    try:
        url = urllib.parse.urlsplit(origin)
        port = url.port
    except ValueError as error:
        raise ValueError("invalid loopback origin") from error
    if (url.scheme != "http" or url.hostname not in ("127.0.0.1", "::1")
            or port is None or not 1 <= port <= 65535
            or url.username is not None or url.password is not None
            or url.path not in ("", "/") or url.query or url.fragment):
        raise ValueError("origin must be an explicit HTTP loopback IP and port")
    return origin.rstrip("/")


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def get_json(origin, path):
    endpoint = urllib.parse.urlsplit(origin)
    connection = http.client.HTTPConnection(endpoint.hostname, endpoint.port, timeout=TIMEOUT_SECONDS)
    connection.connect()
    sock = connection.sock
    if sock is None:
        raise ValueError("connection has no socket")
    expired = threading.Event()

    def interrupt():
        expired.set()
        try:
            sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass

    timer = threading.Timer(TIMEOUT_SECONDS, interrupt)
    timer.daemon = True
    timer.start()
    try:
        connection.request("GET", path, headers={"Accept": "application/json"})
        response = connection.getresponse()
        if response.status != 200:
            raise ValueError(f"unexpected HTTP status: {response.status}")
        data = response.read(MAX_BYTES + 1)
        if expired.is_set():
            raise TimeoutError("calendar response deadline exceeded")
    except (OSError, http.client.HTTPException) as error:
        if expired.is_set():
            raise TimeoutError("calendar response deadline exceeded") from error
        raise
    finally:
        timer.cancel()
        connection.close()
    if len(data) > MAX_BYTES:
        raise ValueError("response exceeds size limit")
    return json.loads(data.decode("utf-8"), object_pairs_hook=unique_object)


def parse_time(value):
    if not isinstance(value, str) or not re.fullmatch(r"\d{2}:\d{2}", value):
        raise ValueError("invalid session time")
    try:
        return dt.time.fromisoformat(value)
    except ValueError as error:
        raise ValueError("invalid session time") from error


def utc_instant(day, time):
    return dt.datetime.combine(day, time, ZoneInfo("America/New_York")).astimezone(
        dt.timezone.utc
    ).isoformat().replace("+00:00", "Z")


def meridian_sessions(payload, status, start, end):
    if not isinstance(payload, dict) or not isinstance(status, dict):
        raise ValueError("calendar responses must be objects")
    sessions = status.get("sessions")
    if not isinstance(sessions, dict) or sessions.get("timezone") != "America/New_York":
        raise ValueError("missing or unexpected Meridian session timezone")
    opening = parse_time(sessions.get("regularOpen"))
    closing = parse_time(sessions.get("regularClose"))
    early = parse_time(sessions.get("halfDayClose"))
    if not opening < early < closing:
        raise ValueError("invalid Meridian session ordering")
    rows = payload.get("tradingDays")
    count = payload.get("tradingDayCount")
    days = (end - start).days + 1
    if (payload.get("from") != start.isoformat() or payload.get("to") != end.isoformat()
            or type(payload.get("totalCalendarDays")) is not int
            or payload["totalCalendarDays"] != days or type(count) is not int
            or not isinstance(rows, list) or count != len(rows) or count > days):
        raise ValueError("inconsistent Meridian range or counts")
    result = {}
    for row in rows:
        if not isinstance(row, dict) or type(row.get("isHalfDay")) is not bool:
            raise ValueError("invalid Meridian trading-day row")
        day = parse_date(row.get("date"))
        if day < start or day > end or day.isoformat() in result:
            raise ValueError("duplicate or out-of-range Meridian trading day")
        result[day.isoformat()] = {
            "openUtc": utc_instant(day, opening),
            "closeUtc": utc_instant(day, early if row["isHalfDay"] else closing),
        }
    return dict(sorted(result.items()))


def reference_sessions(start, end):
    try:
        import exchange_calendars
    except ImportError as error:
        raise ValueError(f"install optional exchange_calendars=={VERSION}") from error
    if exchange_calendars.__version__ != VERSION:
        raise ValueError(f"expected exchange_calendars=={VERSION}, got {exchange_calendars.__version__}")
    calendar = exchange_calendars.get_calendar(
        "XNYS", start=(start - dt.timedelta(days=14)).isoformat(),
        end=(end + dt.timedelta(days=14)).isoformat(),
    )
    schedule = calendar.schedule.loc[start.isoformat():end.isoformat()]
    result = {}
    for index, row in schedule.iterrows():
        day = index.date()
        opening, closing = row["open"], row["close"]
        if (day < start or day > end or day.isoformat() in result
                or not isinstance(opening, dt.datetime) or not isinstance(closing, dt.datetime)
                or opening.utcoffset() != dt.timedelta(0) or closing.utcoffset() != dt.timedelta(0)
                or not opening < closing):
            raise ValueError("invalid reference session")
        result[day.isoformat()] = {
            "openUtc": opening.isoformat().replace("+00:00", "Z"),
            "closeUtc": closing.isoformat().replace("+00:00", "Z"),
        }
    return result


def compare(actual, reference):
    return [
        {"date": day, "meridian": actual.get(day), "reference": reference.get(day)}
        for day in sorted(actual.keys() | reference.keys())
        if actual.get(day) != reference.get(day)
    ]


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--origin", required=True, help="explicit local HTTP origin, e.g. http://127.0.0.1:8080")
    parser.add_argument("--from", dest="first", required=True, help="inclusive YYYY-MM-DD")
    parser.add_argument("--to", dest="last", required=True, help="inclusive YYYY-MM-DD")
    args = parser.parse_args(argv)
    try:
        start, end = validate_range(args.first, args.last)
        origin = validate_origin(args.origin)
        query = urllib.parse.urlencode({"from": start.isoformat(), "to": end.isoformat()})
        days = get_json(origin, f"/api/calendar/trading-days?{query}")
        status = get_json(origin, "/api/calendar/status")
        actual = meridian_sessions(days, status, start, end)
        reference = reference_sessions(start, end)
        differences = compare(actual, reference)
        print(json.dumps({
            "scope": "XNYS regular sessions only; comparison is not authoritative or a settlement calendar",
            "reference": f"exchange_calendars=={VERSION}",
            "origin": origin,
            "meridianTimeDerivation": "trading-day half-day flag and current status session constants in America/New_York",
            "meridianSessionPolicy": status["sessions"],
            "from": start.isoformat(), "to": end.isoformat(),
            "meridian": actual, "referenceSessions": reference, "differences": differences,
        }, indent=2))
        return 1 if differences else 0
    except (ValueError, OverflowError, OSError, http.client.HTTPException,
            RecursionError, KeyError) as error:
        print(f"calendar comparison failed: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
