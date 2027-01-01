# /// script
# requires-python = ">=3.12"
# dependencies = ["websockets>=13"]
# ///
"""Spike: forces the web client to get its tokens again and records the whole authentication flow (Workers included).

    uv run token_capture.py skypetoken   # deletes only the skypetoken cookie → how a skypetoken is obtained
    uv run token_capture.py msal         # also clears teams.live.com's storage (MSAL cache) → silent authorization

Each run copies the teams skill's profile again, so the original sign-in isn't affected.
The full record goes to spike/.local/token_<mode>.jsonl.
"""

import asyncio
import contextlib
import json
import re
import shutil
import sys
from urllib.parse import parse_qsl, urlsplit

from cdp import LOCAL, Chrome, copy_profile

TOKEN_RE = re.compile(r"(eyJ[\w-]{10,}\.[\w-]+\.[\w-]+|[A-Za-z0-9_\-*!$+/=.]{100,})")
AUTH_HINTS = ("login.", "/authz", "skypetoken", "oauth2", "/auth/", "authorize", "/token")
SAFE_PARAMS = {
    "client_id",
    "grant_type",
    "scope",
    "redirect_uri",
    "response_type",
    "prompt",
    "response_mode",
    "code_challenge_method",
    "nonce",
    "state",
}


def redact(s: str) -> str:
    return TOKEN_RE.sub("<TOKEN>", s)


def params_summary(text: str) -> dict:
    return {k: (v if k in SAFE_PARAMS else f"<len {len(v)}>") for k, v in parse_qsl(text)}


async def main(mode: str) -> None:
    profile = copy_profile(refresh=True)
    if mode == "msal":
        # The MSAL cache and the skypetoken the web client caches are both in these storages;
        # only the cookies stay (with login.live.com's sign-in)
        for sub in ("Local Storage", "Session Storage", "IndexedDB", "Service Worker", "File System"):
            shutil.rmtree(profile / "Default" / sub, ignore_errors=True)
    out = (LOCAL / f"token_{mode}.jsonl").open("w")
    kinds: dict[str, str] = {}
    async with Chrome() as chrome:
        page = await chrome.new_page()
        kinds[page] = "page"

        async def enable(session: str) -> None:
            await chrome.send("Network.enable", {}, session)
            await chrome.send(
                "Target.setAutoAttach", {"autoAttach": True, "waitForDebuggerOnStart": False, "flatten": True}, session
            )

        await enable(page)
        await chrome.send("Network.deleteCookies", {"name": "skypetoken", "domain": "teams.live.com"}, page)
        await chrome.send("Network.deleteCookies", {"name": "skypetoken", "domain": ".teams.live.com"}, page)
        await chrome.send("Page.navigate", {"url": "https://teams.live.com/v2/"}, page)

        loop = asyncio.get_running_loop()
        start = loop.time()
        requests: dict[str, dict] = {}
        while loop.time() - start < 60:
            try:
                msg = await asyncio.wait_for(chrome.events.get(), timeout=1)
            except TimeoutError:
                continue
            out.write(json.dumps(msg) + "\n")
            method, params, session = msg.get("method"), msg.get("params", {}), msg.get("sessionId")
            t = f"[{loop.time() - start:5.1f}s]"
            if method == "Target.attachedToTarget":
                kinds[params["sessionId"]] = params["targetInfo"]["type"]
                with contextlib.suppress(RuntimeError):
                    await enable(params["sessionId"])
            elif method == "Network.requestWillBeSent":
                req = params["request"]
                if (
                    req["method"] == "OPTIONS"
                    or not any(h in req["url"] for h in AUTH_HINTS)
                    or "imageauth" in req["url"]
                ):
                    continue
                requests[params["requestId"]] = req
                body = ""
                if req.get("hasPostData"):
                    try:
                        body = (
                            await chrome.send("Network.getRequestPostData", {"requestId": params["requestId"]}, session)
                        )["postData"]
                    except RuntimeError:
                        body = req.get("postData", "")
                    out.write(json.dumps({"post_for": params["requestId"], "body": body}) + "\n")
                u = urlsplit(req["url"])
                summary = params_summary(body) if "=" in body and not body.startswith("{") else redact(body)[:200]
                print(
                    t,
                    f"[{kinds.get(session, '?')}]",
                    req["method"],
                    f"{u.netloc}{u.path}",
                    params_summary(u.query) or "",
                    summary or "",
                )
            elif method == "Network.responseReceived" and params["requestId"] in requests:
                resp = params["response"]
                loc = resp.get("headers", {}).get("location") or resp.get("headers", {}).get("Location") or ""
                print(t, "   ->", resp["status"], redact(urlsplit(loc).path)[:80] if loc else "")
            elif method == "Network.loadingFinished" and params["requestId"] in requests:
                try:
                    body = (await chrome.send("Network.getResponseBody", {"requestId": params["requestId"]}, session))[
                        "body"
                    ]
                    out.write(json.dumps({"body_for": params["requestId"], "body": body}) + "\n")
                    keys = list(json.loads(body)) if body.startswith("{") else body[:80]
                    print(t, "   body keys:", redact(str(keys))[:200])
                except (RuntimeError, json.JSONDecodeError):
                    pass
        cookies = (await chrome.send("Network.getAllCookies", {}, page))["cookies"]
        print("skypetoken cookie after:", any(c["name"] == "skypetoken" for c in cookies))
    out.close()


if __name__ == "__main__":
    asyncio.run(main(sys.argv[1] if len(sys.argv) > 1 else "skypetoken"))
