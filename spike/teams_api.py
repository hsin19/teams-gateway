"""Shared by the spikes: REST calls to chatsvc (personal Teams, teams.live.com).

Borrows the skypetoken the teams skill has cached, or else the one http_refresh.py got.
"""

import base64
import json
import time
from pathlib import Path

import requests

BASE = "https://teams.live.com/api/chatsvc/consumer/v1/users/ME"
VIEW = "msnp24Equivalent|supportsMessageProperties|supportsExtendedHistory"
LOCAL = Path(__file__).resolve().parent / ".local"


def skypetoken() -> str:
    for path in (Path.home() / ".claude/teams/session.json", LOCAL / "http_skypetoken.json"):
        if path.exists():
            return json.loads(path.read_text())["token"]
    raise SystemExit("No skypetoken: run uv run http_refresh.py first")


def claims(token: str) -> dict:
    return json.loads(base64.urlsafe_b64decode(token.split(".")[1] + "==="))


def headers(token: str) -> dict:
    # With only the token chatsvc returns just 1:1 chats; groups need the web client's identifying headers
    return {
        "x-skypetoken": token,
        "authentication": f"skypetoken={token}",
        "x-ms-client-type": "cdlworker",
        "x-ms-client-version": "1415/26082021043",
        "x-ms-user-type": "real-user",
        "ms-ic3-product": "tfl",
        "ms-ic3-additional-product": "Sfl",
        "accept": "application/json",
        "user-agent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) "
        "Chrome/149.0.0.0 Safari/537.36",
    }


def get(path: str, **params) -> dict:
    r = requests.get(f"{BASE}{path}", headers=headers(skypetoken()), params=params, timeout=30)
    r.raise_for_status()
    return r.json()


def hours_left(token: str) -> float:
    return round((claims(token)["exp"] - time.time()) / 3600, 1)


# The id of the test group the spikes created and the like, kept on this machine (gitignored)
LOCAL_STATE = LOCAL / "state.json"
