import datetime as dt
import http.server
import importlib.util
import json
import io
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch
from zoneinfo import ZoneInfoNotFoundError


SCRIPT = Path(__file__).resolve().parents[2] / "build/scripts/verification/exchange-calendar-differential.py"
SPEC = importlib.util.spec_from_file_location("exchange_calendar_differential", SCRIPT)
calendar = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(calendar)

STATUS = {"sessions": {"timezone": "America/New_York", "regularOpen": "09:30",
                       "regularClose": "16:00", "halfDayClose": "13:00"}}
TRADING_DAYS = {"from": "2026-11-25", "to": "2026-11-27", "totalCalendarDays": 3,
                "tradingDayCount": 2, "tradingDays": [
                    {"date": "2026-11-25", "isHalfDay": False},
                    {"date": "2026-11-27", "isHalfDay": True},
                ]}
START, END = dt.date(2026, 11, 25), dt.date(2026, 11, 27)
EXPECTED = {
    "2026-11-25": {"openUtc": "2026-11-25T14:30:00Z", "closeUtc": "2026-11-25T21:00:00Z"},
    "2026-11-27": {"openUtc": "2026-11-27T14:30:00Z", "closeUtc": "2026-11-27T18:00:00Z"},
}


class ExchangeCalendarDifferentialTests(unittest.TestCase):
    def test_derives_regular_and_early_close_in_utc(self):
        self.assertEqual(calendar.meridian_sessions(TRADING_DAYS, STATUS, START, END), EXPECTED)
        self.assertEqual(calendar.compare(EXPECTED, EXPECTED), [])

    def test_mismatch_reports_both_operands_and_missing_session(self):
        changed = dict(EXPECTED)
        changed["2026-11-27"] = {"openUtc": "2026-11-27T14:30:00Z", "closeUtc": "2026-11-27T21:00:00Z"}
        changed["2026-11-26"] = changed["2026-11-27"]
        differences = calendar.compare(changed, EXPECTED)
        self.assertEqual([row["date"] for row in differences], ["2026-11-26", "2026-11-27"])
        self.assertIsNone(differences[0]["reference"])
        self.assertEqual(differences[1]["reference"]["closeUtc"], "2026-11-27T18:00:00Z")

    def test_rejects_missing_duplicate_and_bad_response_fields(self):
        variants = [
            {**TRADING_DAYS, "tradingDayCount": 3},
            {**TRADING_DAYS, "totalCalendarDays": True},
            {**TRADING_DAYS, "from": "2026-11-24"},
            {**TRADING_DAYS, "tradingDays": [TRADING_DAYS["tradingDays"][0]] * 2},
            {**TRADING_DAYS, "tradingDays": [{"date": "2026-11-24", "isHalfDay": False}] * 2},
            {**TRADING_DAYS, "tradingDays": [{"date": "2026-11-25", "isHalfDay": 0}] * 2},
        ]
        for payload in variants:
            with self.subTest(payload=payload), self.assertRaises(ValueError):
                calendar.meridian_sessions(payload, STATUS, START, END)
        for bad in ({}, {"sessions": {}}, {"sessions": {**STATUS["sessions"], "timezone": "UTC"}},
                    {"sessions": {**STATUS["sessions"], "halfDayClose": "17:00"}}):
            with self.subTest(status=bad), self.assertRaises(ValueError):
                calendar.meridian_sessions(TRADING_DAYS, bad, START, END)
        with self.assertRaises(ValueError):
            json.loads('{"key":1,"key":2}', object_pairs_hook=calendar.unique_object)

    def test_range_and_origin_are_strict(self):
        self.assertEqual(calendar.validate_range("2024-01-01", "2024-12-31"),
                         (dt.date(2024, 1, 1), dt.date(2024, 12, 31)))
        for first, last in [("2026-01-02", "2026-01-01"), ("2024-01-01", "2025-01-01"),
                            ("20260101", "2026-01-02")]:
            with self.subTest(first=first, last=last), self.assertRaises(ValueError):
                calendar.validate_range(first, last)
        for origin in ("http://localhost:80", "http://127.0.0.2:80", "https://127.0.0.1:80",
                       "http://user@127.0.0.1:80", "http://127.0.0.1:80/path",
                       "http://127.0.0.1", "http://127.0.0.1:80?x=1"):
            with self.subTest(origin=origin), self.assertRaises(ValueError):
                calendar.validate_origin(origin)
        self.assertEqual(calendar.validate_origin("http://[::1]:8000/"), "http://[::1]:8000")

    def test_json_response_is_size_bounded_and_validated(self):
        class Response(io.BytesIO):
            status = 200

        class Connection:
            def __init__(self, value):
                self.value = value
                self.sock = object()

            def connect(self):
                pass

            def request(self, method, path, headers):
                self.method, self.path = method, path

            def getresponse(self):
                return Response(self.value)

            def close(self):
                pass

        connection = Connection(b'{"tradingDays":[]}')
        with patch.object(calendar.http.client, "HTTPConnection", return_value=connection) as factory:
            self.assertEqual(calendar.get_json("http://127.0.0.1:1234", "/api/calendar/status"), {"tradingDays": []})
            factory.assert_called_once_with("127.0.0.1", 1234, timeout=5)
            self.assertEqual((connection.method, connection.path), ("GET", "/api/calendar/status"))
        for data in (b" " * (calendar.MAX_BYTES + 1), b'{"a":1,"a":2}', b"\xff"):
            with self.subTest(data=data[:30]), patch.object(calendar.http.client, "HTTPConnection", return_value=Connection(data)), \
                    self.assertRaises(ValueError):
                calendar.get_json("http://127.0.0.1:1234", "/")
        nested = b"[" * 2000 + b"0" + b"]" * 2000
        with patch.object(calendar.http.client, "HTTPConnection", return_value=Connection(nested)), patch("builtins.print"):
            self.assertEqual(calendar.main(["--origin", "http://127.0.0.1:1234", "--from", "2026-01-01", "--to", "2026-01-02"]), 2)

    def test_redirect_is_an_error_and_slow_drip_hits_absolute_deadline(self):
        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, format, *args):
                pass

            def do_GET(self):
                if self.path == "/redirect":
                    self.send_response(302)
                    self.send_header("Location", "http://example.test/")
                    self.end_headers()
                    return
                self.send_response(200)
                self.send_header("Content-Length", "10000")
                self.end_headers()
                try:
                    for _ in range(100):
                        self.wfile.write(b"x")
                        self.wfile.flush()
                        time.sleep(0.02)
                except (BrokenPipeError, ConnectionResetError):
                    pass

        with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
            server.daemon_threads = True
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            origin = f"http://127.0.0.1:{server.server_port}"
            try:
                with self.assertRaisesRegex(ValueError, "HTTP status: 302"):
                    calendar.get_json(origin, "/redirect")
                with patch.object(calendar, "TIMEOUT_SECONDS", 0.2), self.assertRaises(TimeoutError):
                    calendar.get_json(origin, "/slow")
            finally:
                server.shutdown()
                thread.join()

    def test_main_reports_match_mismatch_and_error(self):
        args = ["--origin", "http://127.0.0.1:1234", "--from", "2026-11-25", "--to", "2026-11-27"]
        for reference, expected_exit in ((EXPECTED, 0), ({}, 1)):
            with self.subTest(exit=expected_exit), patch.object(calendar, "get_json", side_effect=[TRADING_DAYS, STATUS]), \
                    patch.object(calendar, "reference_sessions", return_value=reference), \
                    patch("builtins.print"):
                self.assertEqual(calendar.main(args), expected_exit)
        with patch.object(calendar, "get_json", side_effect=ValueError("bad response")), patch("builtins.print"):
            self.assertEqual(calendar.main(args), 2)
        with patch.object(calendar, "get_json", side_effect=ZoneInfoNotFoundError("missing timezone")), patch("builtins.print"):
            self.assertEqual(calendar.main(args), 2)
        with patch.object(calendar, "get_json", side_effect=RecursionError("nested JSON")), patch("builtins.print"):
            self.assertEqual(calendar.main(args), 2)

    def test_optional_reference_missing_or_wrong_version_is_an_error(self):
        with patch.dict("sys.modules", {"exchange_calendars": None}):
            with self.assertRaisesRegex(ValueError, "install optional"):
                calendar.reference_sessions(START, END)
        with patch.dict("sys.modules", {"exchange_calendars": type("Reference", (), {"__version__": "0"})()}):
            with self.assertRaisesRegex(ValueError, "expected exchange_calendars"):
                calendar.reference_sessions(START, END)


if __name__ == "__main__":
    unittest.main()
