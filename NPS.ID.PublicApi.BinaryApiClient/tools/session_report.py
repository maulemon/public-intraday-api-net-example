#!/usr/bin/env python3
"""Summarise a recorded Binary API session folder as a markdown dataflow report.

Usage:  python session_report.py <session-dir> [--conn PMD|TRD|PMD2|STOMP] [--timeline-limit N] [--npq] [--ghost [--ghost-only]] > report.md

Sections: session manifest, connection/flow timeline (lifecycle events, markers, subscribe/unsubscribe,
connected/error frames), frame statistics, subscription responses (latency to first frame, snapshot burst),
heartbeat cadence, local view, contracts (lifecycle transitions), consistency checks.
--npq adds "NPQ facts": the observations behind each Nord Pool question (NP-QUESTIONS.md), computed from this
session, to set next to NP's e-mail replies. --ghost adds "Ghost sessions" (NPQ33, R-45): for every ws.drop, abort,
kill mark and net.cut, the refused logins and the first accepted connect; --ghost-only prints only that section.
Reads plain, rotated and gzipped files. Standard library only.
"""
import argparse
import gzip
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


FILE_RE = re.compile(r"^(pmd|trd|pmd2|stomp)(-\d+)?\.ndjson(\.gz)?$")


def session_files(session: Path):
    """Connection files: <conn>.ndjson, or rotated <conn>-NNNN.ndjson[.gz]."""
    return sorted(p for p in session.iterdir() if FILE_RE.match(p.name))


def load(session: Path, conn_filter):
    events = {}
    for path in session_files(session):
        opener = (lambda p: gzip.open(p, "rt", encoding="utf-8")) if path.suffix == ".gz" \
            else (lambda p: p.open(encoding="utf-8"))
        with opener(path) as f:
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


def section_npq(events):
    """Facts per Nord Pool question, computed from this session (R-20)."""
    rows = []

    def add(npq, fact, value, evidence=""):
        rows.append((npq, fact, value, evidence))

    pmd = [e for e in events if e["conn"] in ("PMD", "PMD2")]
    frames_in = [e for e in pmd if e["dir"] == "in"]

    # NPQ2 / NPQ5: snapshot frames per subscribe, and snapshots not directly answering a subscribe.
    bursts, unsolicited, last_target_state = [], [], {}
    for e in pmd:
        key = (e["conn"], e.get("wsSession"))
        if e["dir"] == "out" and e["type"] == "subscribe":
            target, args = target_of(e)
            areas = args.get("deliveryAreas") if isinstance(args, dict) else None
            for a in (areas or [None]):
                last_target_state[(key, target, a)] = "subscribed"
            continue
        if e["dir"] != "in" or e["type"] not in ("contract", "local_view"):
            continue
        p = payload(e)
        area = p.get("deliveryAreaId") if e["type"] == "local_view" else None
        k = (key, e["type"], area)
        state = last_target_state.get(k)
        if p.get("isSnapshot"):
            if state == "subscribed":
                bursts.append([e])
                last_target_state[k] = ("burst", len(bursts) - 1)
            elif isinstance(state, tuple) and state[0] == "burst":
                bursts[state[1]].append(e)
            else:
                unsolicited.append(e)
        else:
            last_target_state[k] = "streaming"
    single = sum(1 for b in bursts if len(b) == 1)
    add("NPQ2", "snapshot bursts answered with exactly one frame", f"{single}/{len(bursts)}",
        ", ".join(f"seq {b[0]['seq']} ({len(b)} frames)" for b in bursts if len(b) != 1)[:200] or
        (f"first seq {bursts[0][0]['seq']}" if bursts else ""))
    add("NPQ5", "snapshot frames not directly after a subscribe (mid-stream)", len(unsolicited),
        ", ".join(str(e["seq"]) for e in unsolicited[:10]))

    # NPQ8: revisions per (conn, wsSession, area, market, contract).
    rev, ok, gaps, back, max_orders = {}, 0, [], [], 0
    for e in frames_in:
        if e["type"] != "local_view":
            continue
        p = payload(e)
        for lv in p.get("localViews", []):
            k = (e["conn"], e.get("wsSession"), p.get("deliveryAreaId"), lv.get("marketType"), lv.get("contractId"))
            r = int(lv.get("revisionNo", 0))
            if not p.get("isSnapshot") and k in rev:
                if r == rev[k] + 1:
                    ok += 1
                elif r > rev[k] + 1:
                    gaps.append(e["seq"])
                else:
                    back.append(e["seq"])
                max_orders = max(max_orders, len(lv.get("buyOrders", [])) + len(lv.get("sellOrders", [])))
            rev[k] = r
    add("NPQ8", "delta books with revision +1 / gap / not increasing", f"{ok:,} / {len(gaps)} / {len(back)}",
        f"first gap seq {gaps[0]}" if gaps else (f"first non-increasing seq {back[0]}" if back else ""))
    add("NPQ8", "max orders in one delta book", max_orders)

    # NPQ10: created_at_ms = 0, by market type; NPQ19: empty books in snapshots.
    zero, total_orders, empty, snap_books = Counter(), Counter(), 0, 0
    first_zero = None
    for e in frames_in:
        if e["type"] != "local_view":
            continue
        p = payload(e)
        for lv in p.get("localViews", []):
            orders = lv.get("buyOrders", []) + lv.get("sellOrders", [])
            if p.get("isSnapshot"):
                snap_books += 1
                empty += 0 if orders else 1
            for o in orders:
                m = lv.get("marketType")
                total_orders[m] += 1
                if int(o.get("createdAtMs", 0)) == 0:
                    zero[m] += 1
                    first_zero = first_zero or e["seq"]
    add("NPQ10", "orders with created_at_ms = 0, per market type",
        ", ".join(f"{m}: {zero[m]:,}/{n:,}" for m, n in total_orders.items()) or "no orders",
        f"first seq {first_zero}" if first_zero else "")
    add("NPQ19", "empty books in snapshots", f"{empty:,}/{snap_books:,}" + (f" ({empty / snap_books:.0%})" if snap_books else ""))

    # NPQ11 / NPQ12: contracts.
    updated_zero, markets, n11 = 0, Counter(), set()
    for e in frames_in:
        if e["type"] != "contract":
            continue
        p = payload(e)
        for c in p.get("contracts", []):
            if int(c.get("updatedAtMs", 0)) == 0:
                updated_zero += 1
            if p.get("isSnapshot"):
                markets[(c.get("marketId"), c.get("marketType"))] += 1
            if c.get("marketId") == "N_11":
                n11.add(c.get("contractId"))
    add("NPQ11", "contract rows with updated_at_ms = 0", updated_zero)
    add("NPQ12", "distinct N_11 contracts seen", len(n11))
    add("NPQ12", "snapshot contract rows per (marketId, marketType)",
        ", ".join(f"{k[0]}/{k[1]}: {v:,}" for k, v in sorted(markets.items(), key=str)) or "-")

    # NPQ13 / NPQ15: unknown fields and unknown enum values (written as numbers).
    unknown = [e for e in events if e.get("unknownFields")]
    add("NPQ13/15", "frames with fields not in our .proto", len(unknown),
        ", ".join(f"{e['conn']} {e['type']} seq {e['seq']}" for e in unknown[:5]))
    numeric_enums = 0
    for e in frames_in:
        if e["type"] == "contract":
            for c in payload(e).get("contracts", []):
                numeric_enums += sum(1 for f in ("productType", "marketType") if isinstance(c.get(f), int))
                numeric_enums += sum(1 for s in c.get("deliveryAreaStates", []) if isinstance(s.get("state"), int))
    add("NPQ15", "unknown enum values in contract frames", numeric_enums)

    # NPQ16: error texts.
    errors = Counter(payload(e).get("message", json.dumps(payload(e))) for e in events if e["dir"] == "in" and e["type"] == "error")
    add("NPQ16", "error frames (text × count)", "; ".join(f"'{t}' × {n}" for t, n in errors.most_common(5)) or "none")

    # NPQ17 / NPQ18: check findings.
    checks = Counter(f"{e['type'][6:]}.{e['data'].get('kind')}" for e in events if e["type"].startswith("check."))
    gaps_ms = [e["data"]["details"].get("gapMs") for e in events
               if e["type"] == "check.cross" and e["data"].get("kind") == "book-before-contract"]
    add("NPQ17", "books before their contract (recorded) / median gap ms",
        f"{checks.get('cross.book-before-contract', 0)} / {statistics.median(gaps_ms) if gaps_ms else '-'}",
        f"unknown-contract (never arrived): {checks.get('localview.unknown-contract', 0)}")
    add("NPQ18", "crossed predefined books (recorded findings)", checks.get("localview.crossed-book", 0),
        "custom blocks are counted only: see 'bapi.sh checks' (localview.crossed-book-custom-block)")

    # NPQ20: identical delta sets per minute, each area vs the area with most deltas.
    sig = defaultdict(set)
    per_area = Counter()
    for e in frames_in:
        if e["type"] != "local_view" or payload(e).get("isSnapshot"):
            continue
        p = payload(e)
        a = p.get("deliveryAreaId")
        per_area[a] += 1
        for lv in p.get("localViews", []):
            sig[(e["ts"][:16], a)].add((lv.get("marketType"), lv.get("contractId"), tuple(
                (o.get("orderId"), o.get("price"), o.get("quantity")) for o in lv.get("buyOrders", []) + lv.get("sellOrders", []))))
    if len(per_area) > 1:
        ref = per_area.most_common(1)[0][0]
        minutes = sorted({m for m, _ in sig})[1:-1] or sorted({m for m, _ in sig})
        same = {a: sum(1 for m in minutes if sig.get((m, a)) == sig.get((m, ref))) for a in per_area if a != ref}
        add("NPQ20", f"minutes with identical delta sets vs area {ref}",
            ", ".join(f"{a}: {n}/{len(minutes)}" for a, n in sorted(same.items(), key=lambda kv: str(kv[0]))))

    # NPQ21: anything after an unsubscribe / token_refresh (within 5 s, same connection).
    def followers(kind):
        out = []
        for i, e in enumerate(events):
            if e["dir"] != "out" or e["type"] != kind:
                continue
            n = 0
            for f in events[i + 1:]:
                if (f["_t"] - e["_t"]).total_seconds() >= 5:
                    break
                n += f["conn"] == e["conn"] and f["dir"] == "in" and f["type"] == "error"
            out.append((e["seq"], n))
        return out
    unsubs, refreshes = followers("unsubscribe"), followers("token_refresh")
    add("NPQ21", "unsubscribe frames / with an error within 5 s", f"{len(unsubs)} / {sum(1 for _, n in unsubs if n)}")
    bad = [e["seq"] for e in events if e["type"] == "token.bad-refresh"]
    add("NPQ21", "token_refresh frames / with an error within 5 s", f"{len(refreshes)} / {sum(1 for _, n in refreshes if n)}",
        f"invalid-token refreshes sent at seq {bad}" if bad else "no invalid-token refresh sent (conn … refresh bad)")
    closes = [e for e in events if e["type"] == "ws.close" and (e.get("data") or {}).get("initiator") == "server"]
    add("NPQ21/24", "server-initiated closes (status, text)",
        "; ".join(f"{e['conn']} seq {e['seq']}: {e['data'].get('status')} '{e['data'].get('description')}'" for e in closes[:5]) or "none")

    # NPQ14: second session with the same user.
    pmd2 = [e for e in events if e["conn"] == "PMD2"]
    if pmd2:
        opens = [e for e in events if e["type"] == "ws.open" and e["conn"] in ("PMD", "PMD2")]
        add("NPQ14", "PMD/PMD2 sessions opened", ", ".join(f"{e['conn']} {short(e.get('wsSession'))} seq {e['seq']}" for e in opens[:6]))

    # NPQ1: STOMP side by side.
    stomp_ids = set()
    for e in events:
        if e["conn"] == "STOMP" and e["dir"] == "in" and e["type"] == "contracts":
            body = (e.get("frame") or {}).get("body")
            for c in (body if isinstance(body, list) else [body] if isinstance(body, dict) else []):
                if isinstance(c, dict) and c.get("contractId"):
                    stomp_ids.add(str(c["contractId"]))
    if stomp_ids:
        bpmd_ids = set()
        for e in frames_in:
            if e["type"] == "contract":
                for c in payload(e).get("contracts", []):
                    bpmd_ids.add(("NX_" if c.get("marketType") == "MARKET_TYPE_XBID" else "NI_") + str(c.get("contractId")))
        add("NPQ1", "STOMP contract ids / found in BPMD via NI_/NX_ mapping / BPMD-only",
            f"{len(stomp_ids):,} / {len(stomp_ids & bpmd_ids):,} / {len(bpmd_ids - stomp_ids):,}")

    out = ["## NPQ facts", "",
           "Computed from this session only. Set next to NP's e-mail replies in NP-QUESTIONS.md; observations, not rules.", "",
           "| NPQ | fact | value | evidence |", "|---|---|---|---|"]
    for npq, fact, value, evidence in rows:
        out.append(f"| {npq} | {fact} | {str(value).replace('|', '/')} | {str(evidence).replace('|', '/')} |")
    return out + [""]


LOGIN_ONCE = "can login only once"
KILL_RE = re.compile(r"\bkill\b.*\bat (\S+)")


def error_text(e):
    err = (e.get("frame") or {}).get("error") or {}
    if isinstance(err, dict):
        return err.get("message") or ""
    return ""


def ghost_triggers(events):
    """(time, conn, kind, seq, wsSession) for every event after which a ghost session may block logins."""
    out = []
    for e in events:
        t, d = e["type"], e.get("data") or {}
        if e["dir"] != "ctl":
            continue
        if t == "ws.drop":
            out.append((e["_t"], e["conn"], "drop" + (" (cut)" if d.get("cut") else ""), e["seq"], e.get("wsSession")))
        elif t == "client.action" and d.get("action") == "abort":
            out.append((e["_t"], e["conn"], "abort", e["seq"], e.get("wsSession")))
        elif t == "net.cut" and d.get("state") == "on":
            out.append((e["_t"], e["conn"], "cut on", e["seq"], e.get("wsSession")))
        elif t == "scenario.mark":
            m = KILL_RE.search(d.get("text") or "")
            if m:
                try:
                    at = parse_ts(m.group(1))
                except (ValueError, AttributeError):
                    continue
                for conn in ("PMD", "TRD"):
                    out.append((at, conn, "kill", e["seq"], None))
    return sorted(out, key=lambda x: x[0])


def section_ghost(events):
    """Refused logins ('can login only once') and the first accepted connect after each trigger, per connection."""
    lines = ["## Ghost sessions (NPQ33)", ""]
    triggers = ghost_triggers(events)
    if not triggers:
        return lines + ["No ws.drop, abort, kill mark or net.cut in this session.", ""]
    lines += ["| trigger | conn | at | seq | old wsSession | refusals | first refusal | last refusal | first accept (seq) "
              "| releasedAfterSec lower | upper |",
              "|---|---|---|---|---|---|---|---|---|---|---|"]
    logins = [e for e in events if e["dir"] == "in" and e["type"] in ("connected", "error")]
    for i, (at, conn, kind, seq, ws) in enumerate(triggers):
        nxt = next((t[0] for t in triggers[i + 1:] if t[1] == conn and t[0] > at and t[2] != "cut on"), None)
        refused, accept = [], None
        for e in logins:
            if e["conn"] != conn or e["_t"] < at or (nxt is not None and e["_t"] >= nxt):
                continue
            if e["type"] == "error" and LOGIN_ONCE in error_text(e).lower():
                refused.append(e)
            elif e["type"] == "connected":
                if kind == "cut on" and e.get("wsSession") == ws:
                    continue
                accept = e
                break
        def rel(x):
            return f"{(x - at).total_seconds():.1f}"
        last = refused[-1]["_t"] if refused else None
        lines.append(
            f"| {kind} | {conn} | {at:%H:%M:%S}Z | {seq} | {short(ws)} | {len(refused)} | "
            f"{refused[0]['_t']:%H:%M:%S}Z | " if refused else
            f"| {kind} | {conn} | {at:%H:%M:%S}Z | {seq} | {short(ws)} | 0 | - | ")
        lines[-1] += (f"{last:%H:%M:%S}Z | " if last else "- | ")
        lines[-1] += (f"{accept['_t']:%H:%M:%S}Z ({accept['seq']}) | " if accept else "not in this recording | ")
        lines[-1] += (f"{rel(last) if last else '0.0'} | {rel(accept['_t'])} |" if accept else f"{rel(last) if last else '-'} | - |")
    lines += ["", "lower = last refusal after the trigger (0 when none), upper = first accepted `connected`: the ghost was "
              "released in between. A kill mark covers PMD and TRD; logins before the restarted client's first event are "
              "not recorded.", ""]
    return lines


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session", type=Path)
    ap.add_argument("--conn", choices=["PMD", "TRD", "PMD2", "STOMP"])
    ap.add_argument("--timeline-limit", type=int, default=500)
    ap.add_argument("--npq", action="store_true", help="add the NPQ facts section")
    ap.add_argument("--ghost", action="store_true", help="add the ghost-session section (NPQ33)")
    ap.add_argument("--ghost-only", action="store_true", help="print only the ghost-session section")
    a = ap.parse_args()

    events = load(a.session, a.conn)
    if a.ghost_only:
        sys.stdout.reconfigure(encoding="utf-8")
        print("\n".join(section_ghost(events)))
        return
    lines = [f"# Session report: {a.session.name}", "", f"{len(events):,} events", ""]
    lines += section_manifest(a.session)
    lines += section_timeline(events, a.timeline_limit)
    lines += section_frame_stats(events)
    lines += section_subscriptions(events)
    lines += section_heartbeats(events)
    lines += section_localview(events)
    lines += section_contracts(events)
    lines += section_checks(events)
    if a.npq:
        lines += section_npq(events)
    if a.ghost:
        lines += section_ghost(events)
    text = "\n".join(lines)
    # Recordings made before the client redacted itself carry the username (e.g. in error texts).
    manifest = a.session / "session.json"
    if manifest.exists():
        user = (json.loads(manifest.read_text(encoding="utf-8")).get("settings") or {}).get("username")
        if user and user != "<username>":
            text = re.sub(re.escape(user), "<username>", text, flags=re.IGNORECASE)
    lines = [text]
    sys.stdout.reconfigure(encoding="utf-8")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
