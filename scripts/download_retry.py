"""Download one file, asking again after HTTP 429, HTTP 5xx, a timeout or a broken connection.

Any other answer and a wrong SHA-256 fail at once. LiteDB.Tests/Utils/ArtifactFixtures.cs
and scripts/download-retry.ps1 follow the same rules.
"""
import datetime
import email.utils
import hashlib
import http.client
import time
import urllib.error
import urllib.request

PAUSE_SECONDS = (3, 9, 27)  # four attempts in all
MAX_RETRY_AFTER_SECONDS = 30
ATTEMPT_TIMEOUT_SECONDS = 60
# A retry gets the time left in the budget, but enough to be of use after the last pause.
MIN_RETRY_TIMEOUT_SECONDS = 10
# Waiting and asking again, for all downloads of this process: a script that reads
# 57 files must not multiply the waiting time by 57.
RETRY_BUDGET_SECONDS = 120

_budget = RETRY_BUDGET_SECONDS


class DownloadError(RuntimeError):
    """The file could not be fetched, or it is not the pinned file."""


def retry_after(value):
    """Seconds asked for by a Retry-After header (a number or an HTTP date), else 0."""
    try:
        return int(value)
    except (TypeError, ValueError):
        pass
    try:
        when = email.utils.parsedate_to_datetime(value)
        return (when - datetime.datetime.now(datetime.timezone.utc)).total_seconds()
    except (TypeError, ValueError, OverflowError):
        return 0


def read(url, timeout):
    """The bytes at url. The timeout of urlopen limits each wait, so the whole body is timed here."""
    started = time.monotonic()
    with urllib.request.urlopen(url, timeout=timeout) as response:
        data = b""
        while chunk := response.read1():
            data += chunk
            if time.monotonic() - started > timeout:
                raise TimeoutError(f"not complete within {timeout:.0f} s")
        if response.length:  # read1 does not report a cut body
            raise http.client.IncompleteRead(data, response.length)
        return data


def fetch(url, sha256):
    """The bytes at url. Pass sha256=None only for an index whose content changes."""
    global _budget
    attempts, timeout = [], ATTEMPT_TIMEOUT_SECONDS
    while True:
        started, asked = time.monotonic(), 0
        try:
            data = read(url, timeout)
        except urllib.error.HTTPError as error:
            with error:
                attempts.append(f"HTTP {error.code}")
                retry = error.code == 429 or error.code >= 500
                asked = retry_after(error.headers.get("Retry-After"))
        except (OSError, http.client.HTTPException) as error:
            attempts.append(str(getattr(error, "reason", "") or error) or type(error).__name__)
            retry = True
        else:
            attempts.append("success")
            break
        finally:
            if len(attempts) > 1:  # the first attempt is not a retry
                _budget -= time.monotonic() - started
        if not retry or len(attempts) > len(PAUSE_SECONDS) or _budget <= 0:
            used = f" The {RETRY_BUDGET_SECONDS} s for retries are used up." if retry and _budget <= 0 else ""
            raise DownloadError(f"Downloading {url} failed. Attempts: {'; '.join(attempts)}.{used}")
        pause = min(max(PAUSE_SECONDS[len(attempts) - 1], min(asked, MAX_RETRY_AFTER_SECONDS)), _budget)
        print(f"{url}: {attempts[-1]}, next attempt in {pause:.0f} s", flush=True)
        _budget -= pause
        time.sleep(pause)
        timeout = min(ATTEMPT_TIMEOUT_SECONDS, max(MIN_RETRY_TIMEOUT_SECONDS, _budget))
    actual = hashlib.sha256(data).hexdigest()
    if sha256 is not None and actual != sha256:
        raise DownloadError(f"{url} has SHA-256 {actual}, pinned {sha256}.")
    return data
