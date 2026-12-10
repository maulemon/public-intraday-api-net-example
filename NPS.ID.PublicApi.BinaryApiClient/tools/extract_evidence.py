"""Extract per-scenario evidence from a Binary API client recording (read-only on the session).

usage:
  python -I extract_evidence.py <sessionDir> <outDir> <ID> [<seqFrom> <seqTo>] [--mark] [--delta-cap N]
                                [--extra a-b,c-d] [--username NAME] [--types t1,t2]

With --mark (or when no seq range is given) the range is taken from the scenario marks
"<ID> start…" and "<ID> end…" (the last start mark, and the first end mark after it).

Writes <outDir>/<ID>/:
  requests.ndjson   client->server frames (dir=out), control requests and scenario marks
  responses.ndjson  server->client frames (dir=in), except heartbeats. Snapshots and errors are complete;
                    deltas are capped at N per (conn, type, area) (default 30), the rest only counted
  lifecycle.ndjson  ctl events: ws.*, sso.*, reconnect.*, connection.*, contract.*, check.*, guard.*, token.*
                    (check.* capped like deltas)
  trading.json      per TRD request: requestId, sentAt, request, ack, error, reports (order_execution_report /
                    private_trade naming its order or client order ids); plus unmatched TRD frames. Never capped
  heartbeats.json   count, first/last ts, and intervals in ms
  manifest.json     ranges, wsSessions, per-type/area counts, truncation counts, redactions, source files
Events keep the recorder's exact shape (seq, ts, conn, dir, type, requestId, wsSession, frame/data, bytes, raw, ...).
Reads every connection file: pmd/trd/pmd2/stomp, plain or rotated (<conn>-NNNN.ndjson), optionally .gz.
Redaction (needed for recordings made before the client redacted itself): configuration.companyUsers is replaced
with a count, and --username is replaced with "<username>". For redacted frames "raw" is removed and
"rawRemoved": true is added.
"""
import argparse
import collections
import datetime as dt
import gzip
import json
import os
import re
import sys

FILE_RE = re.compile(r"^(pmd|trd|pmd2|stomp)(-\d+)?\.ndjson(\.gz)?$")


def session_files(session):
    files = [f for f in os.listdir(session) if FILE_RE.match(f)]
    return sorted(os.path.join(session, f) for f in files)


def open_text(path):
    return gzip.open(path, "rt", encoding="utf-8") if path.endswith(".gz") else open(path, encoding="utf-8")


def seq_of(line):
    # lines start with {"seq":N,  -> cheap pre-filter without a full JSON parse
    i = line.find(",")
    try:
        return int(line[7:i])
    except ValueError:
        return json.loads(line)["seq"]


def find_marks(session, scenario_id):
    """(start seq, end seq) from 'mark <ID> start…' / 'mark <ID> end…'."""
    starts, ends = [], []
    prefix = scenario_id + " "
    for path in session_files(session):
        with open_text(path) as f:
            for line in f:
                if '"scenario.mark"' not in line[:200]:
                    continue
                e = json.loads(line)
                text = (e.get("data") or {}).get("text", "")
                if not text.startswith(prefix):
                    continue
                rest = text[len(prefix):]
                if rest.startswith("start"):
                    starts.append(e["seq"])
                elif rest.startswith("end"):
                    ends.append(e["seq"])
    if not starts:
        sys.exit(f"no '{scenario_id} start' mark found in {session}")
    lo = max(starts)
    later = sorted(s for s in set(ends) if s > lo)
    if not later:
        sys.exit(f"no '{scenario_id} end' mark after seq {lo} (scenario still running?)")
    return lo, later[0]


# refOrderId: private trade legs; previousOrderId / originalOrderId: reports after a modify
ID_KEYS = ("orderId", "clientOrderId", "refOrderId", "previousOrderId", "originalOrderId")


def frame_ids(obj, out=None):
    """Every non-empty order id / client order id anywhere in a frame (strings; protobuf JSON writes int64 as strings)."""
    out = set() if out is None else out
    if isinstance(obj, dict):
        for k, v in obj.items():
            if k in ID_KEYS and v not in ("", None) and not (k != "clientOrderId" and str(v) == "0"):  # numeric id 0 = unset (TradingIds.cs)
                out.add(str(v))
            else:
                frame_ids(v, out)
    elif isinstance(obj, list):
        for v in obj:
            frame_ids(v, out)
    return out


def build_trading(trd):
    """trading.json body from scrubbed TRD events (seq order): one item per request, plus unmatched frames.

    A request owns its ack/error frames (same requestId) and the order_execution_report / private_trade frames
    sharing an order id or non-empty client order id with the request or its acks. A report can sit in several items.
    """
    items = collections.OrderedDict()
    for e in trd:
        if e["dir"] == "out" and e.get("requestId"):
            items[e["requestId"]] = {"requestId": e["requestId"], "sentAt": e["ts"], "seq": e["seq"],
                                     "request": e.get("frame"), "ack": [], "error": [], "reports": [], "_ids": frame_ids(e.get("frame"))}
    unmatched = []
    for e in trd:
        it = items.get(e.get("requestId"))
        if it is not None and e["dir"] == "in" and e["type"] in ("trading_ack", "error"):
            it["ack" if e["type"] == "trading_ack" else "error"].append({"seq": e["seq"], "ts": e["ts"], "frame": e.get("frame")})
            it["_ids"] |= frame_ids(e.get("frame"))
    for e in trd:
        if e["type"] not in ("order_execution_report", "private_trade"):
            if e.get("requestId") not in items:
                unmatched.append(e)
            continue
        ids = frame_ids(e.get("frame"))
        hit = [it for it in items.values() if it["_ids"] & ids]
        for it in hit:
            it["reports"].append({"seq": e["seq"], "ts": e["ts"], "type": e["type"], "frame": e.get("frame")})
        if not hit:
            unmatched.append(e)
    for it in items.values():
        del it["_ids"]
    return {"requests": list(items.values()),
            "unmatched": [{"seq": e["seq"], "ts": e["ts"], "dir": e["dir"], "type": e["type"],
                           "requestId": e.get("requestId"), "frame": e.get("frame")} for e in unmatched]}


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session")
    ap.add_argument("out")
    ap.add_argument("id")
    ap.add_argument("lo", type=int, nargs="?")
    ap.add_argument("hi", type=int, nargs="?")
    ap.add_argument("--mark", action="store_true", help="take the seq range from the <ID> start/end marks")
    ap.add_argument("--delta-cap", type=int, default=30)
    ap.add_argument("--extra", default="", help="additional seq ranges a-b,c-d (inclusive)")
    ap.add_argument("--username", default=None)
    ap.add_argument("--types", default="", help="comma list of event types to keep (marks and control requests are always kept)")
    a = ap.parse_args()

    if a.mark or a.lo is None or a.hi is None:
        a.lo, a.hi = find_marks(a.session, a.id)

    ranges = [(a.lo, a.hi)] + [tuple(int(x) for x in r.split("-")) for r in a.extra.split(",") if r]
    lo_all, hi_all = min(r[0] for r in ranges), max(r[1] for r in ranges)

    def inrange(s):
        return any(l <= s <= h for l, h in ranges)

    keep = set(t for t in a.types.split(",") if t)
    events = {}
    sources = session_files(a.session)
    for p in sources:
        with open_text(p) as f:
            for line in f:
                s = seq_of(line)
                if s < lo_all or s > hi_all or not inrange(s) or s in events:
                    continue
                ev = json.loads(line)
                if keep and ev["type"] not in keep and ev["type"] not in ("scenario.mark", "control.request"):
                    continue
                events[s] = ev

    username = a.username
    manifest = os.path.join(a.session, "session.json")
    if username is None and os.path.exists(manifest):
        # Older recordings carry the username; newer ones are already redacted ("<username>").
        with open(manifest, encoding="utf-8") as f:
            user = (json.load(f).get("settings") or {}).get("username")
        username = user if user and user != "<username>" else None
    redactions = collections.Counter()

    def scrub(obj):
        if isinstance(obj, dict):
            return {k: scrub(v) for k, v in obj.items()}
        if isinstance(obj, list):
            return [scrub(v) for v in obj]
        if username and isinstance(obj, str) and username.lower() in obj.lower():
            redactions["username"] += 1
            return re.sub(re.escape(username), "<username>", obj, flags=re.IGNORECASE)
        return obj

    def area_of(e):
        fr = e.get("frame") or {}
        for v in fr.values():
            if isinstance(v, dict) and "deliveryAreaId" in v:
                return v["deliveryAreaId"]
        d = e.get("data") or {}
        det = d.get("details") or {}
        w = det.get("where") or {}
        return w.get("area", det.get("area", d.get("area")))

    def is_snapshot(e):
        fr = e.get("frame") or {}
        if e["conn"] == "STOMP":
            return ((fr.get("headers") or {}).get("x-nps-snapshot") == "true")
        return any(isinstance(v, dict) and v.get("isSnapshot") for v in fr.values())

    out_dir = os.path.join(a.out, a.id)
    os.makedirs(out_dir, exist_ok=True)
    fh = {k: open(os.path.join(out_dir, k + ".ndjson"), "w", encoding="utf-8", newline="\n")
          for k in ("requests", "responses", "lifecycle")}
    counts = collections.Counter()
    written = collections.Counter()
    truncated = collections.Counter()
    per_key = collections.Counter()
    ws = set()
    hb = collections.defaultdict(list)
    trd = []
    ts_first = ts_last = None
    for s in sorted(events):
        e = events[s]
        ts_first = ts_first or e["ts"]
        ts_last = e["ts"]
        if e.get("wsSession"):
            ws.add((e["conn"], e["wsSession"]))
        key = (e["conn"], e["dir"], e["type"], area_of(e))
        counts["|".join(str(k) for k in key)] += 1
        if e["type"] == "heartbeat" and e["dir"] == "in":
            hb[e["conn"]].append(e["ts"])
            continue
        fr = e.get("frame")
        if fr and "configuration" in fr:
            for c in fr["configuration"].get("configurations", []):
                users = c.get("companyUsers") or {}
                if users and "<redacted>" not in users:
                    c["companyUsers"] = {"<redacted>": f"{len(users)} entries"}
                    redactions["companyUsers"] += 1
                    e.pop("raw", None)
                    e["rawRemoved"] = True
        before = json.dumps(e)
        e = scrub(e)
        if username and json.dumps(e) != before and "raw" in e:
            e.pop("raw", None)
            e["rawRemoved"] = True
        if e["conn"] == "TRD" and e["dir"] in ("in", "out") and e["type"] not in ("heartbeat", "connected"):
            trd.append(e)  # before the delta cap: trading.json keeps every TRD frame
        if e["dir"] == "out" or e["type"] in ("control.request", "scenario.mark"):
            tgt = "requests"
        elif e["dir"] == "in":
            tgt = "responses"
        else:
            tgt = "lifecycle"
        capped = (tgt == "responses" and not is_snapshot(e) and e["type"] not in ("error", "connected")) \
            or e["type"].startswith("check.")
        if capped:
            per_key[key] += 1
            if per_key[key] > a.delta_cap:
                truncated["|".join(str(k) for k in key)] += 1
                continue
        fh[tgt].write(json.dumps(e, ensure_ascii=False) + "\n")
        written[tgt] += 1
    for f in fh.values():
        f.close()

    def intervals(ts):
        t = [dt.datetime.fromisoformat(x[:26].rstrip("Z")) for x in ts]
        d = [round((b - a).total_seconds() * 1000) for a, b in zip(t, t[1:])]
        return {"count": len(ts), "first": ts[0] if ts else None, "last": ts[-1] if ts else None,
                "intervalMs": {"min": min(d), "max": max(d), "n": len(d)} if d else None}

    trading = build_trading(trd)
    with open(os.path.join(out_dir, "trading.json"), "w", encoding="utf-8") as f:
        json.dump(trading, f, indent=1, ensure_ascii=False)
    with open(os.path.join(out_dir, "heartbeats.json"), "w") as f:
        json.dump({c: intervals(v) for c, v in hb.items()}, f, indent=1)
    with open(os.path.join(out_dir, "manifest.json"), "w") as f:
        json.dump({
            "id": a.id, "seqRanges": ranges, "tsFirst": ts_first, "tsLast": ts_last,
            "wsSessions": sorted(f"{c}:{w}" for c, w in ws),
            "source": sources,
            "deltaCap": a.delta_cap, "written": written,
            "trading": {"file": "trading.json", "requests": len(trading["requests"]),
                        "unmatched": len(trading["unmatched"])},
            "countsByConnDirTypeArea": dict(sorted(counts.items())),
            "truncatedByConnDirTypeArea": dict(sorted(truncated.items())), "redactions": redactions,
        }, f, indent=1)
    print(json.dumps({"id": a.id, "seq": [a.lo, a.hi], "out": out_dir, "written": written,
                      "truncated": sum(truncated.values()), "redactions": redactions}))


if __name__ == "__main__":
    main()
