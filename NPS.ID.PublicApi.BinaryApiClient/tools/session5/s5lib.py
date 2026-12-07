#!/usr/bin/env python3
"""Helpers for session5.sh (R-45): state file, settings, JSON picks, login probes, the summary. Standard library only.

    s5lib.py state <stateFile> init|show|get <key>|set <key> <json>|step <ID> <status> [key=json-or-text ...]
    s5lib.py setting <settingsFile> <dotted.path>            e.g. BinaryApi.Trading.Guard.Portfolios.0
    s5lib.py fake-settings <out> <s5dir> <blackholeScript> <scale>
    s5lib.py json '<python expression on d>'                 stdin: JSON
    s5lib.py scale <seconds> <scale> [min]                   integer seconds, at least min (default 1)
    s5lib.py pick-contract <LOCAL|XBID> <area> <leadHours>   stdin: contracts array; prints the id or nothing
    s5lib.py buy-price <contract> <pct> <abs> <emptyMax>     stdin: localview reply; BUY price far from the market
    s5lib.py pick-portfolio <area> <guardPortfoliosJson>     stdin: configuration reply (or empty)
    s5lib.py since <iso> <iso>                               seconds between two timestamps
    s5lib.py our-order <contractId>                         stdin: orders array; latest ACTI order not of a colleague
    s5lib.py probe-batch                                     stdin: events reply; prints JSON {cursor, refusals, ...}
    s5lib.py summary <stateFile> <reportScript> <out.md>
    s5lib.py ref-receipts <recordingDir>                     the reference client's DISCONNECT receipts (client.stopped)
"""
import json
import os
import re
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path

LOGIN_ONCE = "can login only once"


def now_iso():
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ")


def parse_ts(ts):
    m = re.match(r"(.*T\d\d:\d\d:\d\d)(\.\d+)?(.*)$", ts)
    frac = (m.group(2) or ".0")[:7]
    tz = (m.group(3) or "").replace("Z", "+00:00") or "+00:00"
    return datetime.fromisoformat(m.group(1) + frac + tz)


def value(text):
    try:
        return json.loads(text)
    except (ValueError, TypeError):
        return text


# --------------------------------------------------------------------------- state

def load_state(path):
    p = Path(path)
    if p.exists():
        return json.loads(p.read_text(encoding="utf-8"))
    return {"created": now_iso(), "steps": {}, "sessionDirs": [], "events": []}


def save_state(path, d):
    p = Path(path)
    tmp = p.with_suffix(".tmp")
    tmp.write_text(json.dumps(d, indent=1), encoding="utf-8")
    os.replace(tmp, p)


def cmd_state(args):
    path, op, rest = args[0], args[1], args[2:]
    d = load_state(path)
    if op == "init":
        save_state(path, d)
    elif op == "show":
        print(f"state: {path}  created {d.get('created')}  current {d.get('current') or '-'}  mode {d.get('mode') or '-'}")
        for sid, s in d["steps"].items():
            extra = {k: v for k, v in s.items() if k not in ("status", "start", "end", "startSeq", "endSeq")}
            print(f"  {sid:8} {s.get('status', '-'):8} {s.get('start', '')[:19]} → {(s.get('end') or '')[:19]}  "
                  f"seq {s.get('startSeq', '-')}–{s.get('endSeq', '-')}  {json.dumps(extra)[:300]}")
        for sd in d.get("sessionDirs", []):
            print(f"  session dir: {sd}")
    elif op == "get":
        cur = d
        for k in rest[0].split("."):
            cur = cur.get(k) if isinstance(cur, dict) else None
        if cur is None:
            print("")
        elif isinstance(cur, (dict, list)):
            print(json.dumps(cur))
        else:
            print(cur)
    elif op == "set":
        d[rest[0]] = value(rest[1])
        save_state(path, d)
    elif op == "append":
        d.setdefault(rest[0], [])
        v = value(rest[1])
        if v not in d[rest[0]]:
            d[rest[0]].append(v)
        save_state(path, d)
    elif op == "step":
        sid, status = rest[0], rest[1]
        if status == "running":
            d["steps"].pop(sid, None)  # R-48: a rerun starts from an empty entry (no stale fields of an earlier attempt)
        s = d["steps"].setdefault(sid, {})
        s["status"] = status
        for kv in rest[2:]:
            k, _, v = kv.partition("=")
            s[k] = value(v)
        if status == "running":
            s["start"] = now_iso()
            d["current"] = sid
        else:
            s["end"] = now_iso()
            if d.get("current") == sid:
                d["current"] = None
        save_state(path, d)
    else:
        sys.exit(f"unknown state op {op}")


# --------------------------------------------------------------------------- settings

def cmd_setting(args):
    path, dotted = args
    cur = json.loads(Path(path).read_text(encoding="utf-8-sig"))
    for k in dotted.split("."):
        if isinstance(cur, list):
            cur = cur[int(k)] if k.isdigit() and int(k) < len(cur) else None
        elif isinstance(cur, dict):
            cur = next((v for kk, v in cur.items() if kk.lower() == k.lower()), None)
        else:
            cur = None
    if cur is None:
        print("")
    elif isinstance(cur, (dict, list)):
        print(json.dumps(cur))
    elif isinstance(cur, bool):
        print("true" if cur else "false")
    else:
        print(cur)


def cmd_fake_settings(args):
    out, s5dir, blackhole, scale = args[0], args[1], args[2], float(args[3])
    settings = {"BinaryApi": {
        "Pmd": {"Host": "ws://127.0.0.1:5099/api/v2/{0}", "PrintFrames": False, "AutoResubscribe": True},
        "Trading": {
            "Host": "ws://127.0.0.1:5099/trd/api/v2/{0}",
            "Guard": {
                "Enabled": True, "RequireTestHost": False,
                "Allowed": [{"Market": "LOCAL", "Area": 33}, {"Market": "XBID", "Area": 3}],
                "Portfolios": ["FAKE-PF"], "MinLeadHours": {"LOCAL": 12, "XBID": 3},
                "MaxQuantity": 1000, "MinDistancePercent": 20, "MinDistanceAbs": 50,
                "EmptyBookMaxBuy": 10, "EmptyBookMinSell": 50000, "AllowedTif": ["GTD"], "MaxExpireMinutes": 60,
                "MaxActiveOrders": 3, "MaxEntriesPerRun": 20, "MaxModifiesPerRun": 20}},
        "SsoUrl": "http://127.0.0.1:5099/connect/token",
        "Username": "fake-user", "Password": "fake-password", "ClientId": "fake", "ClientSecret": "fake",
        "Stomp": {"Enabled": False, "Host": "ws://127.0.0.1:5098/user", "SsoUrl": "http://127.0.0.1:5098/connect/token",
                  "AutoResubscribe": True},
        "Blackhole": {"Script": blackhole, "Sudo": False, "DryRun": True},
        "Recording": {"Directory": str(Path(s5dir) / "sessions"), "RotateMinutes": 60},
        "Control": {"Directory": str(Path(s5dir) / "control")},
        "Silence": {"Enabled": True, "Multiplier": 2.0}}}
    Path(out).write_text(json.dumps(settings, indent=1), encoding="utf-8")


# --------------------------------------------------------------------------- picks

def cmd_json(args):
    d = json.load(sys.stdin)
    r = eval(args[0], {"d": d, "len": len, "any": any, "all": all, "max": max, "min": min})  # noqa: S307 (own scripts only)
    print(json.dumps(r) if isinstance(r, (dict, list, bool)) or r is None else r)


def cmd_scale(args):
    seconds, scale = float(args[0]), float(args[1])
    minimum = float(args[2]) if len(args) > 2 else 1
    print(int(round(max(minimum, seconds * scale))))


def cmd_pick_contract(args):
    market, area, lead = args[0].upper(), int(args[1]), float(args[2])
    now_ms = datetime.now(timezone.utc).timestamp() * 1000
    best = None
    for c in json.load(sys.stdin):
        if not str(c.get("marketType", "")).upper().endswith(market):
            continue
        if not c.get("predefined"):
            continue
        start = int(c.get("deliveryStartMs") or 0)
        if start < now_ms + lead * 3600 * 1000:
            continue
        if not any(int(s.get("deliveryAreaId") or 0) == area and s.get("state") == "CONTRACT_STATE_ACTI"
                   for s in c.get("deliveryAreaStates") or []):
            continue
        if best is None or start < best[0]:
            best = (start, c["contractId"])
    print(best[1] if best else "")


def cmd_buy_price(args):
    """A BUY price well inside the guard: 2 x the guard distance below the best ask and below the best bid."""
    contract, pct, absolute, empty_max = int(args[0]), float(args[1]), int(args[2]), int(args[3])
    book = next((b for b in json.load(sys.stdin).get("books", []) if int(b.get("contractId") or 0) == contract), {})
    ask, bid = book.get("bestAsk"), book.get("bestBid")

    def below(p):
        return p - 2 * max(absolute, int(abs(p) * pct / 100 + 0.999))

    price = below(ask) if ask is not None else empty_max
    if bid is not None:
        price = min(price, below(bid))
    print(price)


def cmd_pick_portfolio(args):
    """First guard portfolio whose configuration covers the area; else the first guard portfolio."""
    area, allowed = int(args[0]), [p for p in value(args[1]) or [] if p]
    raw = sys.stdin.read().strip()
    cfg = value(raw) if raw else None

    def portfolios(node):
        if isinstance(node, dict):
            if isinstance(node.get("portfolios"), list):
                yield from node["portfolios"]
            for v in node.values():
                if isinstance(v, (dict, list)):
                    yield from portfolios(v)
        elif isinstance(node, list):
            for v in node:
                yield from portfolios(v)

    for p in portfolios(cfg):
        if p.get("id") in allowed and any(int(a.get("areaId") or 0) == area for a in p.get("areas") or []):
            print(p["id"])
            return
    print(allowed[0] if allowed else "")


def cmd_since(args):
    print(f"{(parse_ts(args[1]) - parse_ts(args[0])).total_seconds():.1f}")


def cmd_our_order(args):
    contract = str(args[0])
    mine = [o for o in json.load(sys.stdin)
            if str(o.get("contractId")) == contract and o.get("state") == "ORDER_STATE_ACTI"
            and o.get("userId") != "<company-user>"]
    mine.sort(key=lambda o: int(o.get("orderId") or 0))
    print(mine[-1]["orderId"] if mine else "")


def cmd_probe_batch(args):
    d = json.load(sys.stdin)
    out = {"cursor": d.get("cursor"), "refusals": 0, "first": None, "last": None, "accept": None, "acceptSeq": None,
           "acceptSession": None, "otherErrors": []}
    for e in d.get("events", []):
        if e.get("dir") != "in":
            continue
        if e["type"] == "error":
            err = (e.get("frame") or {}).get("error") or {}
            text = err.get("message", "") if isinstance(err, dict) else ""
            if LOGIN_ONCE in text.lower():
                out["refusals"] += 1
                out["first"] = out["first"] or e["ts"]
                out["last"] = e["ts"]
            else:
                out["otherErrors"].append(text[:120])
        elif e["type"] == "connected" and out["accept"] is None:
            out["accept"], out["acceptSeq"], out["acceptSession"] = e["ts"], e["seq"], e.get("wsSession")
            out["cursor"] = e["seq"]
            break
    print(json.dumps(out))


def cmd_ref_receipts(args):
    """R-47: the reference client's client.stopped event (its DISCONNECT receipts per connection), as JSON, or ''."""
    found = None
    for p in sorted(Path(args[0]).glob("*.ndjson")):
        with open(p, encoding="utf-8") as f:
            for line in f:
                if '"client.stopped"' in line:
                    e = json.loads(line)
                    found = (e.get("data") or {}).get("receipts", e.get("data"))
    print(json.dumps(found) if found is not None else "")


# --------------------------------------------------------------------------- summary

def guard_events(session_dir):
    rows = []
    for p in sorted(Path(session_dir).glob("pmd*.ndjson*")):
        import gzip
        opener = gzip.open if p.suffix == ".gz" else open
        with opener(p, "rt", encoding="utf-8") as f:
            for line in f:
                if '"guard.' not in line:
                    continue
                e = json.loads(line)
                if e.get("type", "").startswith("guard."):
                    rows.append(e)
    return rows


def cmd_summary(args):
    state_path, report_script, out = args
    d = load_state(state_path)
    lines = ["# Session 5 summary", "",
             f"State file: `{state_path}`  mode: {d.get('mode', '-')}  time scale: {d.get('timeScale', 1)}  "
             f"written {now_iso()[:19]}Z", "",
             "## Steps", "", "| step | outcome | start | end | seq range | key numbers |", "|---|---|---|---|---|---|"]
    for sid, s in d["steps"].items():
        extra = {k: v for k, v in s.items() if k not in ("status", "start", "end", "startSeq", "endSeq")}
        key = "; ".join(f"{k}={json.dumps(v) if isinstance(v, (dict, list)) else v}" for k, v in extra.items())
        lines.append(f"| {sid} | {s.get('status', '-')} | {(s.get('start') or '')[11:19]} | {(s.get('end') or '')[11:19]} | "
                     f"{s.get('startSeq', '-')}–{s.get('endSeq', '-')} | {key.replace('|', '/')[:600]} |")
    lines += ["", "Seq numbers belong to the session directory the step ran in (G1b restarts the client: a new directory).", ""]

    lines += ["## Ghost table", ""]
    for sd in d.get("sessionDirs", []):
        lines.append(f"### `{sd}`")
        lines.append("")
        try:
            r = subprocess.run([sys.executable, "-I", report_script, sd, "--ghost-only"], capture_output=True, text=True,
                               encoding="utf-8", timeout=600)
            body = r.stdout.strip().splitlines()
            lines += [l for l in body if not l.startswith("## ")] if r.returncode == 0 else [f"(report failed: {r.stderr[-300:]})"]
        except (OSError, subprocess.SubprocessError) as ex:
            lines.append(f"(report failed: {ex})")
        lines.append("")

    lines += ["## Guard events", "", "| session | seq | ts | type | details |", "|---|---|---|---|---|"]
    for sd in d.get("sessionDirs", []):
        for e in guard_events(sd):
            data = e.get("data") or {}
            lines.append(f"| {Path(sd).name} | {e['seq']} | {e['ts'][11:23]} | {e['type']} | "
                         f"{json.dumps(data, separators=(',', ':')).replace('|', '/')[:400]} |")
    lines += ["", "## Evidence to extract", "", "```bash"]
    here = Path(report_script).parent
    for sid, s in d["steps"].items():
        if s.get("status") in ("ran", "failed") and not sid.endswith(("PRE", "END")):
            sd = s.get("sessionDir") or (d.get("sessionDirs") or ["<session>"])[-1]
            # R-51: the extractor writes <outDir>/<ID>/ itself
            lines.append(f"python3 {here / 'extract_evidence.py'} '{sd}' evidence {sid} --mark")
    lines += ["```", ""]
    o8 = d.get("o8Recording")
    if o8:
        lines += [f"O8 STOMP reference client recording: `{o8}`", ""]
    text = "\n".join(lines)
    Path(out).write_text(text, encoding="utf-8")
    print(out)


def main():
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    cmd, args = sys.argv[1], sys.argv[2:]
    {
        "state": cmd_state, "setting": cmd_setting, "fake-settings": cmd_fake_settings, "json": cmd_json,
        "scale": cmd_scale, "pick-contract": cmd_pick_contract, "our-order": cmd_our_order, "buy-price": cmd_buy_price,
        "pick-portfolio": cmd_pick_portfolio, "since": cmd_since,
        "probe-batch": cmd_probe_batch, "summary": cmd_summary, "ref-receipts": cmd_ref_receipts,
    }[cmd](args)


if __name__ == "__main__":
    main()
