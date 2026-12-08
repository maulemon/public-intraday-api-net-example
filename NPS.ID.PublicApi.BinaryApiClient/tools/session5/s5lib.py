#!/usr/bin/env python3
"""Helpers for session5.sh (R-45): state file, settings, JSON picks, login probes, the summary. Standard library only.

    s5lib.py state <stateFile> init|show|get <key>|set <key> <json>|step <ID> <status> [key=json-or-text ...]
    s5lib.py setting <settingsFile> <dotted.path>            e.g. BinaryApi.Trading.Guard.Portfolios.0
    s5lib.py fake-settings <out> <s5dir> <blackholeScript> <scale> [xbidArea]
    s5lib.py json '<python expression on d>'                 stdin: JSON
    s5lib.py scale <seconds> <scale> [min]                   integer seconds, at least min (default 1)
    s5lib.py pick-contract <LOCAL|XBID> <area> <leadHours>   stdin: contracts array; prints the id or nothing
    s5lib.py buy-price <contract> <pct> <abs> <emptyMax>     stdin: localview reply; BUY price far from the market
    s5lib.py pick-portfolio <area> <guardPortfoliosJson>     stdin: configuration reply (or empty)
    s5lib.py since <iso> <iso>                               seconds between two timestamps
    s5lib.py our-order <contractId>                         stdin: orders array; latest ACTI order not of a colleague
    s5lib.py probe-batch                                     stdin: events reply; prints JSON {cursor, refusals, ...}
    s5lib.py events-all <bapi.sh> after=<seq> [key=value …]   pages 'events' to the current lastSeq
    s5lib.py summary <stateFile> <reportScript> <out.md> [<title>] [<ghost-table.csv>]
    s5lib.py ref-receipts <recordingDir>                     the reference client's DISCONNECT receipts (client.stopped)
    s5lib.py probe-arm <bapi.sh> <saveDir> <conn> <schedule> <scale> <minMs>     before a trigger (R-55)
    s5lib.py probe-watch <bapi.sh> <stopFile> conns=… after=… trigger=… schedule=… maxProbeSec=… [...]   (R-55)
    s5lib.py probe-restore <bapi.sh> <saveDir> <conn>        the back-off saved by probe-arm
"""
import json
import os
import re
import subprocess
import sys
import time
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
    xbid_area = int(args[4]) if len(args) > 4 else 3  # session 5: 3 (FI); session 6: 8 (NO1, R-49)
    settings = {"BinaryApi": {
        "Pmd": {"Host": "ws://127.0.0.1:5099/api/v2/{0}", "PrintFrames": False, "AutoResubscribe": True},
        "Trading": {
            "Host": "ws://127.0.0.1:5099/trd/api/v2/{0}",
            "Guard": {
                "Enabled": True, "RequireTestHost": False,
                "Allowed": [{"Market": "LOCAL", "Area": 33}, {"Market": "XBID", "Area": xbid_area}],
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


# --------------------------------------------------------------------------- probe schedules (R-55)

STATUS_KEY = {"PMD": "pmd", "PMD2": "pmd2", "TRD": "trading", "STOMP": "stomp"}


def bapi(script, *args):
    """Runs bapi.sh; returns the parsed JSON reply (or {} when there is none)."""
    r = subprocess.run(["bash", script, *args], capture_output=True, text=True, encoding="utf-8", timeout=120)
    try:
        return json.loads(r.stdout) if r.stdout.strip() else {}
    except ValueError:
        return {}


def cmd_events_all(args):
    """events-all <bapi.sh> after=<seq> [filter=…]: pages 'events' up to the lastSeq at the call and prints
    {"cursor", "events"}. One call is not enough: with source=auto a range older than memory returns only its disk
    part and stops at oldestSeqInMemory - 1 (session 6 LOC3 saw 2 of 6 STOMP local view messages)."""
    script, kv = args[0], dict(a.split("=", 1) for a in args[1:])
    cursor, end = int(kv.pop("after", 0)), int(bapi(script, "status").get("lastSeq", 0))
    kv.setdefault("limit", "1000")
    events = []
    while cursor < end:
        d = bapi(script, "events", f"after={cursor}", *(f"{k}={v}" for k, v in kv.items()))
        nxt = int(d.get("cursor", cursor))
        events += d.get("events", [])
        if nxt <= cursor:
            break
        cursor = nxt
    print(json.dumps({"cursor": cursor, "events": events}))


def parse_schedule(text, scale, min_ms):
    """'15000;repeat' / '60000,60000,120000,300000;repeat' -> ([ms...], repeat), scaled, at least min_ms each."""
    body, _, rep = text.partition(";")
    values = [int(v) for v in body.split(",") if v.strip()]
    if not values or any(v <= 0 for v in values) or rep not in ("", "repeat"):
        sys.exit(f"bad probe schedule '{text}' (expected <ms>[,<ms>...][;repeat])")
    return [max(int(min_ms), int(v * scale)) for v in values], rep == "repeat"


def schedule_at(values, repeat, k):
    """Delay before attempt k+1 (k = 0 for the first attempt after the trigger); None when the schedule is used up."""
    if k < len(values):
        return values[k]
    return values[-1] if repeat else None


def set_backoff(script, conn, ms):
    return bapi(script, "exec", "conn", conn.lower(), "backoff", f"initial={ms}", f"max={ms}", f"loginonce={ms}", "jitter=0")


def mark(script, text):
    bapi(script, "exec", "mark", text)


def cmd_probe_arm(args):
    """probe-arm <bapi.sh> <saveDir> <conn> <schedule> <scale> <minMs>: saves the conn's back-off (once), sets the first
    delay of the schedule and records the mark 'probe.schedule {conn, schedule}'. Run it before the trigger."""
    script, save_dir, conn, sched, scale, min_ms = args[0], Path(args[1]), args[2].upper(), args[3], float(args[4]), int(args[5])
    values, repeat = parse_schedule(sched, scale, min_ms)
    saved = save_dir / f"backoff-saved-{conn.lower()}.json"
    if not saved.exists():
        hooks = (bapi(script, "status").get(STATUS_KEY[conn]) or {}).get("hooks") or {}
        if hooks.get("backoff"):
            saved.write_text(json.dumps(hooks["backoff"]), encoding="utf-8")
    set_backoff(script, conn, values[0])
    mark(script, "probe.schedule " + json.dumps({"conn": conn, "schedule": sched, "scaledMs": values, "repeat": repeat},
                                                separators=(",", ":")))


def cmd_probe_restore(args):
    """probe-restore <bapi.sh> <saveDir> <conn>: puts back the back-off saved by probe-arm."""
    script, save_dir, conn = args[0], Path(args[1]), args[2].upper()
    saved = save_dir / f"backoff-saved-{conn.lower()}.json"
    if saved.exists():
        b = json.loads(saved.read_text(encoding="utf-8"))
        bapi(script, "exec", "conn", conn.lower(), "backoff", f"initial={b['initialDelayMs']}", f"max={b['maxDelayMs']}",
             f"loginonce={b['loginOnceDelayMs']}", f"jitter={b['jitterPercent']}")
        saved.unlink()


class ProbeWatch:
    """State of one probe-watch run (see cmd_probe_watch)."""

    def __init__(self, script, stop_file, o):
        self.script, self.stop_file = script, Path(stop_file)
        self.conns = [c.upper() for c in o["conns"].split(",")]
        self.cursor = int(o.get("after", 0))
        self.trigger = parse_ts(o["trigger"])
        self.values, self.repeat = parse_schedule(o["schedule"], float(o.get("scale", 1)), int(o.get("minMs", 5000)))
        self.max_probe = float(o["maxProbeSec"])
        self.final_probe = float(o["finalProbeSec"]) if o.get("finalProbeSec") else None
        self.b20s, self.b20m = int(o.get("budget20s", 8)), int(o.get("budget20m", 600))
        self.survive = float(o["surviveSec"]) if o.get("surviveSec") else None
        self.survive_from = parse_ts(o["survivedFrom"]) if o.get("survivedFrom") else self.trigger
        self.r = {c: {"refusals": 0, "refusalTimes": [], "refusalTexts": [], "attempts": [], "waits": 0,
                      "accepted": None, "acceptSeq": None, "acceptSession": None, "otherErrors": [], "budgetWaits": 0,
                      "held": None, "finalProbe": None, "survived": False, "ended": False, "scheduleEnded": False}
                  for c in self.conns}
        self.done = set()
        self.budget_held = set()
        self.capped = False
        self.final_running = False

    def exec(self, *words):
        return bapi(self.script, "exec", *words)

    def hold(self, c):
        self.exec("conn", c.lower(), "hold")
        self.r[c]["held"] = now_iso()

    def since_trigger(self):
        return (datetime.now(timezone.utc) - self.trigger).total_seconds()

    def open_conns(self):
        return [c for c in self.conns if c not in self.done]

    # ---- one loop step each
    def caps(self):
        """False when the watch ends here (cap reached, no final probe)."""
        if not self.capped and self.since_trigger() >= self.max_probe:
            self.capped = True
            for c in self.open_conns():
                self.hold(c)
            if self.final_probe is None:
                return False
        if self.capped and self.final_probe is not None and not self.final_running \
                and self.since_trigger() >= self.final_probe:
            self.final_running = True
            for c in self.open_conns():
                set_backoff(self.script, c, max(self.values) * 4)  # one attempt before the evaluation
                self.exec("conn", c.lower(), "resume")
                self.r[c]["finalProbe"] = {"resumed": now_iso(), "outcome": None}
        return True

    def budget(self):
        logins = bapi(self.script, "status").get("logins") or {}
        n20s, n20m = int(logins.get("last20s", 0)), int(logins.get("last20m", 0))
        if n20s >= self.b20s or n20m >= self.b20m:
            held_by_cap = self.capped and not self.final_running
            for c in self.open_conns():
                if c in self.budget_held or held_by_cap:
                    continue
                self.exec("conn", c.lower(), "hold")
                self.budget_held.add(c)
                self.r[c]["budgetWaits"] += 1
                mark(self.script, "probe.budget-wait " + json.dumps(
                    {"conn": c, "last20s": n20s, "last20m": n20m, "budget20s": self.b20s, "budget20m": self.b20m},
                    separators=(",", ":")))
        elif self.budget_held:
            for c in sorted(self.budget_held):
                set_backoff(self.script, c, schedule_at(self.values, self.repeat, self.r[c]["waits"]) or self.values[-1])
                self.exec("conn", c.lower(), "resume")
            self.budget_held.clear()

    def on_wait(self, c):
        x = self.r[c]
        x["waits"] += 1
        if self.capped:
            return
        ms = schedule_at(self.values, self.repeat, x["waits"])
        if ms is None:
            x["scheduleEnded"] = True
            self.hold(c)
            self.done.add(c)
        else:
            set_backoff(self.script, c, ms)

    def on_error(self, c, e):
        x = self.r[c]
        err = (e.get("frame") or {}).get("error") or {}
        if not isinstance(err, dict):
            err = {}
        text = err.get("message", "")
        if LOGIN_ONCE not in text.lower():
            x["otherErrors"].append(f"{e['ts'][11:19]} {text[:100]} {err.get('code', '')}".strip())
            return
        x["refusals"] += 1
        x["refusalTimes"].append(e["ts"])
        if text[:160] not in x["refusalTexts"]:
            x["refusalTexts"].append(text[:160])
        if x["finalProbe"] and x["finalProbe"]["outcome"] is None:
            x["finalProbe"].update(outcome="refused", at=e["ts"], seq=e["seq"])
            self.done.add(c)

    def on_connected(self, c, e):
        x = self.r[c]
        x["accepted"], x["acceptSeq"], x["acceptSession"] = e["ts"], e["seq"], e.get("wsSession")
        if x["finalProbe"] and x["finalProbe"]["outcome"] is None:
            x["finalProbe"].update(outcome="accepted", at=e["ts"], seq=e["seq"])
        self.done.add(c)

    def events(self):
        d = bapi(self.script, "events", f"after={self.cursor}", "conn=" + ",".join(self.conns),
                 "type=connected,error,ws.connecting,ws.ended,reconnect.wait", "limit=1000", "wait=5")
        if not d:
            time.sleep(2)
            return
        for e in d.get("events", []):
            c = e.get("conn")
            if c not in self.r or c in self.done:
                continue
            typ, inbound = e["type"], e.get("dir") == "in"
            if typ == "ws.connecting":
                self.r[c]["attempts"].append(e["ts"])
            elif typ == "ws.ended":
                self.r[c]["ended"] = True
            elif typ == "reconnect.wait":
                self.on_wait(c)
            elif typ == "error" and inbound:
                self.on_error(c, e)
            elif typ == "connected" and inbound:
                self.on_connected(c, e)
        self.cursor = d.get("cursor", self.cursor)

    def survival(self):
        if self.survive is None or (datetime.now(timezone.utc) - self.survive_from).total_seconds() < self.survive:
            return
        for c in self.open_conns():
            if not self.r[c]["ended"] and not self.r[c]["attempts"]:
                self.r[c]["survived"] = True
                self.done.add(c)

    def run(self):
        while self.open_conns():
            if self.stop_file.exists():
                for c in self.conns:
                    self.r[c]["stopped"] = True
                break
            if not self.caps():
                break
            self.budget()
            self.events()
            self.survival()
        for c in sorted(self.budget_held):
            self.exec("conn", c.lower(), "resume")
        return {"cursor": self.cursor, "capped": self.capped, "conns": {c: self.result(c) for c in self.conns}}

    def result(self, c):
        x = dict(self.r[c])
        times = [parse_ts(a) for a in x["attempts"]]
        refusals = x.pop("refusalTimes")
        x["attempts"] = len(times)
        x["probeGapsSec"] = [round((b - a).total_seconds(), 1) for a, b in zip(times, times[1:])]
        x["firstRefusal"] = refusals[0] if refusals else None
        x["lastRefusal"] = last = refusals[-1] if refusals else None
        if last:
            x["releasedAfterSecLower"] = round((parse_ts(last) - self.trigger).total_seconds(), 1)
        if x["accepted"]:
            acc = parse_ts(x["accepted"])
            x["releasedAfterSecUpper"] = round((acc - self.trigger).total_seconds(), 1)
            # H2: the gap between the last refused attempt and the accepted one
            before = [a for a in times if a < acc]
            x["gapBeforeAcceptSec"] = round((before[-1] - before[-2]).total_seconds(), 1) if last and len(before) >= 2 else None
        return x


def cmd_probe_watch(args):
    """probe-watch <bapi.sh> <stopFile> key=value...: follows the client's reconnect attempts (they are the probes) for
    one or more connections after a trigger, until each is accepted or the caps are reached. Prints JSON per conn.

    conns=pmd,trd after=<cursor> trigger=<iso> schedule=<sched> scale=<f> minMs=<ms> maxProbeSec=<s>
    [finalProbeSec=<s from the trigger>] [budget20s=8] [budget20m=600] [surviveSec=<s>] [survivedFrom=<iso>]

    - After every reconnect.wait the delay of the NEXT attempt is set (the client computes a delay the moment the
      previous attempt ends, so it must be set one wait ahead). A schedule without ';repeat' that is used up holds.
    - Login budget (D-S6-4): at logins.last20s >= budget20s or last20m >= budget20m the connections are held, the mark
      'probe.budget-wait {...}' is written, and they are resumed once both counts are below.
    - maxProbeSec after the trigger: still refused connections are held ('conn <c> hold'). finalProbeSec: one more
      attempt ('conn <c> resume' with a long delay), its outcome is recorded; the connection is then left reconnecting.
    - surviveSec (G1f): a connection whose socket never ended within surviveSec after survivedFrom is 'survived'.
    """
    options = {k: v for k, _, v in (a.partition("=") for a in args[2:])}
    print(json.dumps(ProbeWatch(args[0], args[1], options).run()))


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
    state_path, report_script, out = args[:3]
    title = args[3] if len(args) > 3 else "Session 5 summary"
    csv_out = Path(args[4]) if len(args) > 4 else None
    csv_lines = []
    d = load_state(state_path)
    lines = [f"# {title}", "",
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
            part = Path(out).with_name(f"ghost-{Path(sd).name}.csv.tmp")
            cmd = [sys.executable, "-I", report_script, sd, "--ghost-only"] + (["--ghost-csv", str(part)] if csv_out else [])
            r = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", timeout=600)
            if csv_out and part.exists():
                rows = part.read_text(encoding="utf-8").splitlines()
                csv_lines += rows if not csv_lines else rows[1:]  # one header
                part.unlink()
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
        if s.get("status") in ("ran", "failed") and not sid.endswith(("PRE", "END", "SETUP")):
            sd = s.get("sessionDir") or (d.get("sessionDirs") or ["<session>"])[-1]
            # R-51: the extractor writes <outDir>/<ID>/ itself
            lines.append(f"python3 {here / 'extract_evidence.py'} '{sd}' evidence {sid} --mark")
    lines += ["```", ""]
    o8 = d.get("o8Recording")
    if o8:
        lines += [f"O8 STOMP reference client recording: `{o8}`", ""]
    if csv_out:
        csv_out.write_text("\n".join(csv_lines) + ("\n" if csv_lines else ""), encoding="utf-8")
        lines += [f"Ghost rows as CSV: `{csv_out}`", ""]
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
        "events-all": cmd_events_all, "probe-arm": cmd_probe_arm, "probe-restore": cmd_probe_restore, "probe-watch": cmd_probe_watch,
    }[cmd](args)


if __name__ == "__main__":
    main()
