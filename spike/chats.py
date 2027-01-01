# /// script
# requires-python = ">=3.12"
# dependencies = ["requests"]
# ///
"""Spike: lists the chats (groups included) with their number of members, to find one without anyone else."""

import html

from teams_api import VIEW, get, hours_left, skypetoken

print("skypetoken has", hours_left(skypetoken()), "hours left")
data = get("/conversations", view=VIEW, pageSize=500)
for c in sorted(data["conversations"], key=lambda c: int(c.get("version") or 0), reverse=True):
    tp = c.get("threadProperties") or {}
    title = html.unescape(tp.get("topic") or tp.get("displayname") or "")
    kind = tp.get("productThreadType") or ""
    print(f"{c['id'][:58]:58s} {kind:16s} members={tp.get('membercount') or '-':>4} {title[:40]}")
