"""The bounded download retry of scripts/, against a local listener. The PowerShell cases need pwsh."""
import datetime
import email.utils
import hashlib
import http.server
import importlib.util
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
sys.path.append(str(SCRIPTS))
import download_retry  # noqa: E402

BODY = b"pinned fixture"
SHA256 = hashlib.sha256(BODY).hexdigest()
OK = (200, {}, BODY)
DROP = None  # the listener closes the connection without an answer
CUT = (200, {"Content-Length": "99"}, BODY)  # it closes before the announced end of the body
STALL = (200, {"Content-Length": "99"}, b"abc")  # the listener sends this and then nothing
TRICKLE = (200, {"Content-Length": "999"}, b"")  # it sends one byte every 0.1 s


class Listener:
    """Answers each request with the next (status, headers, body); the last one repeats."""

    def __init__(self, *answers):
        self.requests = 0
        self.stopped = threading.Event()
        listener = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                answer = answers[min(listener.requests, len(answers) - 1)]
                listener.requests += 1
                if answer is DROP:
                    self.close_connection = True
                    return
                status, headers, body = answer
                self.send_response(status)
                for name, value in {"Content-Length": str(len(body)), **headers}.items():
                    self.send_header(name, value)
                self.end_headers()
                if answer is TRICKLE:
                    try:
                        while not listener.stopped.wait(0.1):
                            self.wfile.write(b"x")
                    except OSError:
                        self.close_connection = True  # the client gave up
                    return
                self.wfile.write(body)
                if answer is STALL:
                    self.wfile.flush()
                    listener.stopped.wait(60)

            def log_message(self, *args):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_port}/fixture.zip"

    def __enter__(self):
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        return self

    def __exit__(self, *_):
        self.stopped.set()
        self.server.shutdown()
        self.server.server_close()


class PythonDownloadTests(unittest.TestCase):
    def setUp(self):
        self.pauses = []
        for name, value in (("_budget", download_retry.RETRY_BUDGET_SECONDS), ("print", lambda *a, **k: None)):
            patcher = patch.object(download_retry, name, value, create=True)
            patcher.start()
            self.addCleanup(patcher.stop)
        patcher = patch.object(download_retry.time, "sleep", self.pauses.append)
        patcher.start()
        self.addCleanup(patcher.stop)

    def fetch(self, *answers, sha256=SHA256, requests, pauses):
        with Listener(*answers) as listener:
            try:
                return download_retry.fetch(listener.url, sha256)
            finally:
                self.assertEqual(requests, listener.requests)
                self.assertEqual(pauses, [round(pause) for pause in self.pauses])

    def test_429_without_retry_after_waits_longer_each_time(self):
        busy = (429, {}, b"")
        self.assertEqual(BODY, self.fetch(busy, busy, busy, OK, requests=4, pauses=[3, 9, 27]))

    def test_429_waits_as_long_as_retry_after_asks(self):
        self.assertEqual(BODY, self.fetch((429, {"Retry-After": "12"}, b""), OK, requests=2, pauses=[12]))

    def test_retry_after_is_limited_and_never_shortens_the_pause(self):
        for value, pause in (("3600", 30), ("0", 3), ("-5", 3), ("soon", 3),
                             ("Fri, 01 Jan 2100 00:00:00 +99999999999999", 3)):
            with self.subTest(value=value):
                self.pauses.clear()
                self.fetch((429, {"Retry-After": value}, b""), OK, requests=2, pauses=[pause])

    def test_retry_after_may_be_a_date(self):
        when = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(seconds=20)
        self.fetch((429, {"Retry-After": email.utils.format_datetime(when, usegmt=True)}, b""), OK,
                   requests=2, pauses=[unittest.mock.ANY])
        self.assertTrue(15 < self.pauses[0] <= 20, self.pauses)

    def test_503_broken_connection_and_cut_body_are_asked_again(self):
        for failure in ((503, {}, b""), DROP, CUT):
            with self.subTest(failure=failure):
                self.pauses.clear()
                self.assertEqual(BODY, self.fetch(failure, OK, requests=2, pauses=[3]))

    def test_a_stalled_or_trickling_body_is_asked_again(self):
        for failure in (STALL, TRICKLE):
            with self.subTest(failure=failure), patch.object(download_retry, "ATTEMPT_TIMEOUT_SECONDS", 0.5):
                self.pauses.clear()
                self.assertEqual(BODY, self.fetch(failure, OK, requests=2, pauses=[3]))

    def test_a_stalled_retry_is_limited_when_the_budget_is_used_up(self):
        with patch.object(download_retry, "_budget", 3), patch.object(download_retry, "MIN_RETRY_TIMEOUT_SECONDS", 0.5):
            started = time.monotonic()
            with self.assertRaisesRegex(download_retry.DownloadError, "Attempts: HTTP 429; .*timed out.*used up"):
                self.fetch((429, {}, b""), STALL, requests=2, pauses=[3])
            self.assertLess(time.monotonic() - started, 30)

    def test_404_fails_at_once(self):
        with self.assertRaisesRegex(download_retry.DownloadError, "Attempts: HTTP 404"):
            self.fetch((404, {}, b""), OK, requests=1, pauses=[])

    def test_wrong_hash_fails_at_once(self):
        with self.assertRaisesRegex(download_retry.DownloadError, "pinned " + "0" * 64):
            self.fetch(OK, sha256="0" * 64, requests=1, pauses=[])

    def test_last_failure_names_the_status_of_each_attempt(self):
        with self.assertRaisesRegex(download_retry.DownloadError, "HTTP 429; HTTP 503; HTTP 500; HTTP 429"):
            self.fetch((429, {}, b""), (503, {}, b""), (500, {}, b""), (429, {}, b""), OK,
                       requests=4, pauses=[3, 9, 27])

    def test_all_downloads_share_one_retry_budget(self):
        with Listener((503, {"Retry-After": "30"}, b"")) as listener:
            for _ in range(3):
                with self.assertRaises(download_retry.DownloadError):
                    download_retry.fetch(listener.url, SHA256)
            self.assertLessEqual(sum(self.pauses), download_retry.RETRY_BUDGET_SECONDS)
            with self.assertRaisesRegex(download_retry.DownloadError, "Attempts: HTTP 503.*used up"):
                download_retry.fetch(listener.url, SHA256)

    def test_5021_fixture_failure_names_the_fixture_and_caches_nothing(self):
        spec = importlib.util.spec_from_file_location("t5021", SCRIPTS / "test-5021-regression-compatibility.py")
        script = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(script)
        with tempfile.TemporaryDirectory() as temporary, Listener((200, {}, b"other content")) as listener, \
                patch.object(script, "RAW_BASE_URL", listener.url), \
                patch.object(script.tempfile, "gettempdir", return_value=temporary), \
                patch.dict(os.environ):
            os.environ.pop("LITEDB_ARTIFACTS_DIR", None)
            with self.assertRaisesRegex(SystemExit, "WalCrash_5_0_21.zip: .* pinned "):
                script.artifact(SCRIPTS.parent, "WalCrash_5_0_21.zip")
            self.assertEqual(1, listener.requests)
            self.assertEqual([], [path for path in Path(temporary).rglob("*") if path.is_file()])


class PowerShellDownloadTests(unittest.TestCase):
    def save(self, *answers, requests, timeout=60):
        """(exit code, output, saved bytes or None), with no growing pause and Retry-After limited to 1 s."""
        with tempfile.TemporaryDirectory() as temporary, Listener(*answers) as listener:
            target = Path(temporary) / "file"
            command = (f". '{SCRIPTS / 'download-retry.ps1'}'; try {{ Save-Download '{listener.url}' '{target}' "
                       "-PauseSeconds 0,0,0 -MaxRetryAfterSeconds 1 "
                       f"-TimeoutSeconds {timeout} }} catch {{ $_.Exception.Message; exit 1 }}")
            run = subprocess.run(["pwsh", "-NoProfile", "-Command", command], capture_output=True, text=True,
                                 timeout=45)
            self.assertEqual(requests, listener.requests, run.stdout + run.stderr)
            return run.returncode, run.stdout + run.stderr, target.read_bytes() if target.exists() else None

    def test_429_503_and_a_broken_connection_are_asked_again(self):
        code, output, saved = self.save((429, {"Retry-After": "99999999999"}, b"busy"), (503, {}, b"down"), CUT, OK, requests=4)
        self.assertEqual((0, BODY), (code, saved), output)
        self.assertIn("HTTP 429, next attempt in 1 s", output)
        self.assertIn("HTTP 503, next attempt in 0 s", output)
        self.assertEqual(3, output.count("next attempt"), output)

    def test_a_stalled_body_is_asked_again(self):
        code, output, saved = self.save(STALL, OK, requests=2, timeout=2)
        self.assertEqual((0, BODY), (code, saved), output)

    def test_404_fails_at_once_and_leaves_no_file(self):
        code, output, saved = self.save((404, {}, b"not found"), OK, requests=1)
        self.assertNotEqual(0, code)
        self.assertIn("Attempts: HTTP 404", output)
        self.assertIsNone(saved)

    def test_last_failure_names_the_status_of_each_attempt(self):
        code, output, saved = self.save((429, {}, b""), (503, {}, b""), requests=4)
        self.assertNotEqual(0, code)
        self.assertIn("HTTP 429; HTTP 503; HTTP 503; HTTP 503", output)
        self.assertIsNone(saved)


if __name__ == "__main__":
    unittest.main()
