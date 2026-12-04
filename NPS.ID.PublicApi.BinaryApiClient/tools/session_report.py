#!/usr/bin/env python3
"""Summarise a recorded Binary API session folder as a markdown dataflow report.

Usage:  python session_report.py <session-dir> [--conn PMD|TRD] [--timeline-limit N] > report.md

Sections: session manifest, connection/flow timeline (lifecycle events, markers, subscribe/unsubscribe,
connected/error frames), frame statistics, subscription responses (latency to first frame, snapshot burst),
heartbeat cadence, local view, contracts (lifecycle transitions), consistency checks.
Standard library only.
"""
import argparse
import json
import re
import statistics
import sys
from collections import Counter, defaultdict
from datetime import datetime
from pathlib import Path

FLOW_FRAME_TYPES = {"connected", "error", "subscribe", "unsubscribe", "token_refresh"}
NOISY_CTL_PREFIXES = ("check.", "contract.")


# --------------------------------------------------------------------------- loading

def parse_ts(ts: str) -> datetime:
    # .NET writes 7 fractional digits; Python accepts at most 6.
    m = re.match(r"(.*T\d\d:\d\d:\d\d)(\.\d+)?(.*)$", ts)
    frac = (m.group(2) or ".0")[:7]
    tz = m.group(3).replace("Z", "+00:00") or "+00:00"
    return datetime.fromisoformat(m.group(1) + frac + tz)


def load(session: Path, conn_filter):
    events = {}
    for name in ("pmd.ndjson", "trd.ndjson"):
        path = session / name
        if not path.exists():
            continue
        with path.open(encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                e = json.loads(line)
                if conn_filter and e["conn"] not in (conn_filter, "ALL"):
                    continue
                e["_t"] = parse_ts(e["ts"])
                events[e["seq"]] = e  # markers appear in both files with one seq
    return [events[k] for k in sorted(events)]


def camel_to_snake(name: str) -> str:
    return re.sub(r"([a-z0-9])([A-Z])", r"\1_\2", name).lower()


def payload(e):
    """The payload object of a frame (e.g. frame.localView)."""
    frame = e.get("frame") or {}
    key = re.sub(r"_([a-z0-9])", lambda m: m.group(1).upper(), e["type"])
    return frame.get(key) or {}


def target_of(e):
    """Subscription target of a subscribe/unsubscribe frame, as the in-frame type name, plus its arguments."""
    body = payload(e)
    for k, v in body.items():
        return camel_to_snake(k), v
    return "?", {}


def short(ws):
    return (ws or "-")[:8]


def fmt_ms(v):
    return "-" if v is None else f"{v:,.0f}"


# --------------------------------------------------------------------------- sections

def section_manifest(session: Path):
    out = ["## Session", ""]
    manifest = session / "session.json"
    if manifest.exists():
        m = json.loads(manifest.read_text(encoding="utf-8"))
        s = m.get("settings", {})
        out += [
            f"- Started: {m.get('startedAt')}",
            f"- Tool: {m.get('tool')}",
            f"- PMD host: `{(s.get('pmd') or {}).get('host')}`",
            f"- Trading host: `{(s.get('trading') or {}).get('host')}` "
            f"(autoHibe={(s.get('trading') or {}).get('autoHibe')}, abortExisting={(s.get('trading') or {}).get('abortExisting')})",
            f"- Schema: {', '.join(p['file'] + ' (' + p['package'] + ')' for p in m.get('schema', {}).get('packages', []))}",
        ]
    else:
        out.append("- (no session.json)")
    return out + [""]


def describe_ctl(e):
    d = e.get("data") or {}
    t = e["type"]
    if t == "ws.connecting":
        return f"attempt {d.get('attempt')} {d.get('url')}"
    if t == "ws.open":
        headers = d.get("responseHeaders") or {}
        ext = headers.get("Sec-WebSocket-Extensions") or headers.get("sec-websocket-extensions")
        return f"HTTP {d.get('httpStatus')} in {d.get('durationMs')} ms; extensions={ext}"
    if t == "ws.handshake-failed":
        return f"HTTP {d.get('httpStatus')}: {(d.get('error') or {}).get('message')}"
    if t in ("ws.close", "ws.close-sent"):
        return f"{d.get('initiator', 'client')} {d.get('status')} {d.get('statusName')} '{d.get('description') or d.get('reason')}'"
    if t == "ws.ended":
        return f"by {d.get('endedBy')} after {fmt_ms(d.get('connectedForMs'))} ms, close={d.get('closeStatus')} {d.get('error') or ''}"
    if t in ("ws.error", "sso.error"):
        err = d.get("error", d)
        return f"{err.get('type')}: {err.get('message')}"
    if t == "reconnect.wait":
        return f"{d.get('delayMs')} ms before attempt {d.get('nextAttempt')}"
    if t == "sso.token":
        return f"{d.get('reason')}: {d.get('durationMs')} ms, expires_in={d.get('expiresIn')}s, validTo={d.get('validTo')}"
    if t == "scenario.mark":
        return f"**{d.get('text')}**"
    if t == "client.action":
        return d.get("action")
    return json.dumps(d)[:160]


def describe_frame(e):
    t = e["type"]
    body = payload(e)
    if t in ("subscribe", "unsubscribe"):
        target, args = target_of(e)
        return f"{target} {json.dumps(args)}"
    if t == "error":
        return json.dumps(body)
    if t == "connected":
        return json.dumps(body)
    return ""


def section_timeline(events, limit):
    out = ["## Connection & flow timeline", "",
           "Lifecycle events, scenario markers and flow-relevant frames. `t` is seconds since the first event.", "",
           "| seq | t (s) | conn | wsSession | dir | type | details |", "|---|---|---|---|---|---|---|"]
    t0 = events[0]["_t"] if events else None
    rows = 0
    for e in events:
        is_ctl = e["dir"] == "ctl" and not e["type"].startswith(NOISY_CTL_PREFIXES)
        is_flow_frame = e["dir"] in ("in", "out") and e["type"] in FLOW_FRAME_TYPES
        if not (is_ctl or is_flow_frame):
            continue
        rows += 1
        if rows > limit:
            out.append(f"| … | | | | | | timeline truncated at {limit} rows (--timeline-limit) |")
            break
        details = describe_ctl(e) if e["dir"] == "ctl" else describe_frame(e)
        details = details.replace("|", "\\|")
        out.append(f"| {e['seq']} | {(e['_t'] - t0).total_seconds():.3f} | {e['conn']} | {short(e.get('wsSession'))} "
                   f"| {e['dir']} | {e['type']} | {details} |")
    return out + [""]


def section_frame_stats(events):
    stats = defaultdict(lambda: {"n": 0, "snap": 0, "streamed": 0, "bytes": [], "frag": 0, "unknown": 0})
    for e in events:
        if e["dir"] not in ("in", "out"):
            continue
        s = stats[(e["conn"], e["dir"], e["type"])]
        s["n"] += 1
        s["bytes"].append(e.get("bytes", 0))
        p = payload(e)
        if "isSnapshot" in p:
            s["streamed"] += 1
            s["snap"] += 1 if p["isSnapshot"] else 0
        if e.get("fragments", 1) > 1:
            s["frag"] += 1
        if e.get("unknownFields"):
            s["unknown"] += 1

    out = ["## Frame statistics", "",
           "| conn | dir | type | frames | snapshot | delta | bytes total | avg | max | multi-fragment | unknownFields |",
           "|---|---|---|---|---|---|---|---|---|---|---|"]
    for (conn, d, t), s in sorted(stats.items()):
        b = s["bytes"]
        snap, delta = (f"{s['snap']:,}", f"{s['streamed'] - s['snap']:,}") if s["streamed"] else ("-", "-")
        out.append(f"| {conn} | {d} | {t} | {s['n']:,} | {snap} | {delta} | {sum(b):,} "
                   f"| {sum(b) / len(b):,.0f} | {max(b):,} | {s['frag']:,} | {s['unknown']:,} |")
    return out + [""]


def section_subscriptions(events):
    out = ["## Subscription responses", "",
           "For every subscribe frame: time to the first matching frame and the snapshot burst that follows "
           "(consecutive snapshot frames before the first delta), per delivery area where the payload has one.", "",
           "| sub seq | conn | target | args | area | first frame after (ms) | snapshot frames | snapshot bytes "
           "| snapshot span (ms) | first delta after (ms) |", "|---|---|---|---|---|---|---|---|---|---|"]
    subs = [e for e in events if e["dir"] == "out" and e["type"] == "subscribe"]
    for i, sub in enumerate(subs):
        target, args = target_of(sub)
        # Frames answering this subscription: same connection and WebSocket session, until the next subscribe
        # for the same target.
        nxt = next((s["seq"] for s in subs[i + 1:] if s["conn"] == sub["conn"] and target_of(s)[0] == target), None)
        frames = [e for e in events
                  if e["dir"] == "in" and e["type"] == target and e["conn"] == sub["conn"]
                  and e.get("wsSession") == sub.get("wsSession") and e["seq"] > sub["seq"]
                  and (nxt is None or e["seq"] < nxt)]
        errors = [e for e in events if e["dir"] == "in" and e["type"] == "error" and e["conn"] == sub["conn"]
                  and e["seq"] > sub["seq"] and (nxt is None or e["seq"] < nxt)
                  and (e.get("requestId") is None or e.get("requestId") == sub.get("requestId"))][:1]
        by_area = defaultdict(list)
        for f in frames:
            by_area[payload(f).get("deliveryAreaId", "-")].append(f)
        if not by_area:
            note = f"no frames; error: {describe_frame(errors[0])}" if errors else "no frames"
            out.append(f"| {sub['seq']} | {sub['conn']} | {target} | `{json.dumps(args)}` | - | {note} | | | | |")
            continue
        for area, fs in sorted(by_area.items(), key=lambda kv: str(kv[0])):
            burst = []
            for f in fs:
                if not payload(f).get("isSnapshot"):
                    break
                burst.append(f)
            first_delta = next((f for f in fs if not payload(f).get("isSnapshot")), None)
            ms = lambda e: (e["_t"] - sub["_t"]).total_seconds() * 1000
            span = (burst[-1]["_t"] - burst[0]["_t"]).total_seconds() * 1000 if burst else None
            out.append(f"| {sub['seq']} | {sub['conn']} | {target} | `{json.dumps(args)}` | {area} | {fmt_ms(ms(fs[0]))} "
                       f"| {len(burst)} | {sum(f.get('bytes', 0) for f in burst):,} | {fmt_ms(span)} "
                       f"| {fmt_ms(ms(first_delta) if first_delta else None)} |")
    return out + [""]


def section_heartbeats(events):
    out = ["## Heartbeats", "",
           "| conn | wsSession | advertised interval (ms) | received | interval min / avg / max (ms) | sent by client |",
           "|---|---|---|---|---|---|"]
    advertised, received, sent = {}, defaultdict(list), Counter()
    for e in events:
        key = (e["conn"], e.get("wsSession"))
        if e["dir"] == "in" and e["type"] == "connected":
            advertised[key] = payload(e).get("heartbeatIntervalMs")
        elif e["type"] == "heartbeat" and e["dir"] == "in":
            received[key].append(e["_t"])
        elif e["type"] == "heartbeat" and e["dir"] == "out":
            sent[key] += 1
    for key in sorted(set(advertised) | set(received) | set(sent), key=lambda k: (k[0], str(k[1]))):
        ts = received.get(key, [])
        gaps = [(b - a).total_seconds() * 1000 for a, b in zip(ts, ts[1:])]
        g = f"{min(gaps):,.0f} / {statistics.mean(gaps):,.0f} / {max(gaps):,.0f}" if gaps else "-"
        out.append(f"| {key[0]} | {short(key[1])} | {advertised.get(key, '-')} | {len(ts)} | {g} | {sent.get(key, 0)} |")
    return out + [""]


def section_localview(events):
    per_area = defaultdict(lambda: {"snap": 0, "delta": 0, "views": [], "orders": [], "contracts": set(),
                                    "deletes": 0, "markets": Counter()})
    for e in events:
        if e["dir"] != "in" or e["type"] != "local_view":
            continue
        p = payload(e)
        a = per_area[p.get("deliveryAreaId")]
        a["snap" if p.get("isSnapshot") else "delta"] += 1
        views = p.get("localViews", [])
        a["views"].append(len(views))
        n = 0
        for lv in views:
            a["contracts"].add(lv.get("contractId"))
            a["markets"][lv.get("marketType")] += 1
            for o in lv.get("buyOrders", []) + lv.get("sellOrders", []):
                n += 1
                if int(o.get("quantity", 0)) == 0:
                    a["deletes"] += 1
        a["orders"].append(n)
    out = ["## Local view", "",
           "| area | snapshot frames | delta frames | contracts | books/frame avg (max) | orders/frame avg (max) "
           "| delete rows | market types |", "|---|---|---|---|---|---|---|---|"]
    for area, a in sorted(per_area.items(), key=lambda kv: kv[0] or 0):
        out.append(f"| {area} | {a['snap']:,} | {a['delta']:,} | {len(a['contracts']):,} "
                   f"| {statistics.mean(a['views']):.1f} ({max(a['views'])}) | {statistics.mean(a['orders']):.1f} ({max(a['orders'])}) "
                   f"| {a['deletes']:,} | {dict(a['markets'])} |")
    if not per_area:
        out.append("| (no local view frames) | | | | | | | |")
    return out + [""]


def section_contracts(events):
    snapshots, deltas, products, added = Counter(), 0, Counter(), 0
    transitions, via_snapshot = Counter(), Counter()
    for e in events:
        if e["dir"] == "in" and e["type"] == "contract":
            p = payload(e)
            if p.get("isSnapshot"):
                snapshots[short(e.get("wsSession"))] += len(p.get("contracts", []))
                for c in p.get("contracts", []):
                    products[c.get("productType")] += 1
            else:
                deltas += 1
        elif e["type"] == "contract.added":
            added += 1
        elif e["type"] == "contract.state-change":
            d = e["data"]
            (via_snapshot if d.get("viaSnapshot") else transitions)[(d["from"], d["to"])] += 1
    out = ["## Contracts", "",
           f"- Contracts in snapshots per wsSession: {dict(snapshots) or '-'}",
           f"- Delta frames: {deltas:,}; contracts created while subscribed (`contract.added`): {added:,}",
           f"- Product types in snapshots: {dict(products) or '-'}", "",
           "| from | to | live transitions | detected via re-snapshot |", "|---|---|---|---|"]
    for key in sorted(set(transitions) | set(via_snapshot)):
        out.append(f"| {key[0]} | {key[1]} | {transitions.get(key, 0):,} | {via_snapshot.get(key, 0):,} |")
    return out + [""]


def section_checks(events):
    counts, examples = Counter(), {}
    for e in events:
        if e["dir"] == "ctl" and e["type"].startswith("check."):
            key = f"{e['type'][6:]}.{e['data'].get('kind')}"
            counts[key] += 1
            examples.setdefault(key, e)
    out = ["## Consistency checks", "",
           "Recorded findings (each kind is capped per WebSocket session; live totals are on `GET /checks`).", "",
           "| check | recorded | first seq | first example |", "|---|---|---|---|"]
    for key, n in counts.most_common():
        ex = examples[key]
        out.append(f"| {key} | {n:,} | {ex['seq']} | `{json.dumps(ex['data'].get('details'))[:200]}` |")
    if not counts:
        out.append("| (none) | | | |")
    return out + [""]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session", type=Path)
    ap.add_argument("--conn", choices=["PMD", "TRD"])
    ap.add_argument("--timeline-limit", type=int, default=500)
    a = ap.parse_args()

    events = load(a.session, a.conn)
    lines = [f"# Session report: {a.session.name}", "", f"{len(events):,} events", ""]
    lines += section_manifest(a.session)
    lines += section_timeline(events, a.timeline_limit)
    lines += section_frame_stats(events)
    lines += section_subscriptions(events)
    lines += section_heartbeats(events)
    lines += section_localview(events)
    lines += section_contracts(events)
    lines += section_checks(events)
    sys.stdout.reconfigure(encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
