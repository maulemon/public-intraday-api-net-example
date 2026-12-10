# Binary API client: recordings and analysis

What the session recording holds and the tools that read it.

## Recordings and analysis

`status.sessionDirectory`, e.g. `D:\TestFolder\binary-api\sessions\20261204-062815Z\`, contains:

| File | Content |
|---|---|
| `pmd-0001.ndjson`, `trd-0001.ndjson`, `pmd2-…`, `stomp-…` | Every event, one JSON per line, the same shape as `events`. A new segment every hour (`Recording:RotateMinutes`; `pmd.ndjson` when 0); closed segments optionally `.gz`. Markers appear in every connection file |
| `console.log` | Console output with timestamps |
| `session.json` | Start time, versions, settings (secrets and the username redacted) |
| `schema/` | The exact `.proto` files plus `schema.pb` (FileDescriptorSet) |
| `exports/` | `export-replay` files |

**Evidence per scenario.** `bapi.sh evidence <ID>` finds the last `<ID> start` mark and the next `<ID> end` mark and writes `evidence/<ID>/` in the control folder (`out=` to change): `requests.ndjson`, `responses.ndjson` (snapshots and errors complete, deltas capped at 30 per connection/type/area), `lifecycle.ndjson`, `heartbeats.json`, `trading.json`, `manifest.json`. `trading.json` has one item per TRD request (`requestId`, `sentAt`, `request`, `ack`, `error`, `reports`) and `unmatched`; a report that names ids of several requests appears under each; it is never capped. Same as `python3 extract_evidence.py <sessionDirectory> <outDir> <ID> --mark`, which also takes explicit seq ranges.

**Summary report.** Standard-library Python, safe to run at any time, including while the client is running:

```bash
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> > report.md
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --conn PMD --timeline-limit 200
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --npq    # + NPQ facts
python3 D:/TestFolder/binary-api/session_report.py <sessionDirectory> --ghost-only   # only the ghost table
```

The report contains:
- the timeline (lifecycle, markers, subscribe, connected, error);
- frame statistics (snapshot/delta, bytes, fragments, unknown fields);
- per-subscription latency and snapshot burst;
- heartbeat cadence;
- local view per area;
- contract transitions;
- check findings;
- with `--npq`: the facts behind each Nord Pool question (snapshot frames per subscribe, revision gaps, `created_at_ms = 0`, N_11 contracts, unknown fields, error texts, cross-area identity, STOMP id overlap, …), to set next to NP's e-mail replies;
- with `--ghost` (NPQ33): for every `ws.drop`, `abort` (`client.action`), `net.cut on` and scenario mark `… kill … at <ISO time>`, the refused logins ("can login only once"), the first accepted `connected` per connection, and `releasedAfterSec` with a lower bound (last refusal) and an upper bound (first accept).

**Bronze preview.** `bapi.sh bronze seq=<n>` translates one recorded `contract` or `local_view` frame into the `ContractRow` / `LocalViewRow` the PowerDesk connector would write (BPMD-impact-analysis Appendix A) and shows which B24 filter drops each row. `bapi.sh bronze contract=<id> area=<id>` does the same for the current state. S-C5 and S-L3 need the connector's stream state and are not evaluated.

**Replay export.** `bapi.sh export-replay from=<seq> to=<seq> [dir=in]` writes a header line and one line per frame: `{seq, t (ms since the first event), conn, dir, type, wsSession, raw}`, plus lifecycle lines (`ws.open`, `ws.close`, `scenario.mark`, …). This is the simulator's input.

**Ad-hoc queries:**

```bash
grep -h '"type":"scenario.mark"' pmd-*.ndjson                    # find scenario boundaries (seq)
zcat pmd-0001.ndjson.gz | grep … ; python3 -c "import gzip,json; …"   # compressed segments
```

**Decoding `raw` bytes:**

```bash
echo <raw> | base64 -d | protoc --decode=nps.intraday.pmd.v2.ServerFrame --descriptor_set_in=schema/schema.pb
```

TRD frames use `nps.intraday.trading.v2`. Outgoing frames are `ClientFrame`.

**WebSocket ping/pong.** .NET `ClientWebSocket` answers server pings and sends its own keep-alive pongs internally, so control frames never reach the recording. To see them, capture TCP traffic for a diagnostic session:
1. Set `SSLKEYLOGFILE=<path>` for the client process and start it. .NET can write TLS keys there only where it uses OpenSSL (Linux, WSL), and recent .NET versions need an extra opt-in switch; check the documentation for the installed version and confirm the file fills up. On Windows (SChannel) no key log is written, so run diagnostic sessions from WSL or Linux.
2. Capture with Wireshark or `tcpdump -i any -w bpmd.pcap host <pmd host>`.
3. In Wireshark, set *TLS → (Pre)-Master-Secret log filename* to the key log, then filter `websocket.opcode == 9 || websocket.opcode == 10` (ping, pong). Correlate by time with `ws.open` in the recording.
