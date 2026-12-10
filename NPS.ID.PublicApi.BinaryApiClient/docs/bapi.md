# Binary API client: bapi.sh reference

The `bapi.sh` commands, their parameters, and the `events` filter keys.

## bapi.sh reference

```text
bapi.sh exec <console command line…>      run a console command (table in [commands](commands.md))
bapi.sh run <file.scn> [name=value …]     run a scenario script ([scenarios](scenarios.md#scenario-scripts))
bapi.sh evidence <ID> [out=<dir>]         export evidence for the scenario marked <ID> ([recordings](recordings.md))
bapi.sh <command> [key=value …]           everything else
```

- stdout: the response body, JSON or text. stderr: `STATUS:<code>`.
- **Exit codes:** `0` = 2xx, `1` = 400/404/500, `2` = timeout (client not running, or watching another folder).
- Needs `python3` or `python`.

| Command | Parameters | Returns |
|---|---|---|
| `status` | none | connections (incl. `pmd2`, `stomp`), `wsSession`s, cache sizes, frames/s, test-hook state (`hooks`: back-off, silence, auto-resubscribe and the desired subscriptions), the login counter (`logins`), `warnings` ([events](events.md#gotchas)), `lastSeq`, directories |
| `exec` | the command line | `{ok, line, error, cursor, sent[], output[], quit}`; status 400 when `ok` is false. Each `sent[]` entry is `{seq, conn, type, requestId}` plus `sentAt` (UTC ISO-8601, the recorded event's `ts`; absent only for `ws.injected`) and, for TRD requests that carry them, `clientOrderIds` (one per order, repeats and `""` kept) and `orderIds` (one per modify / deac ref; `cross` adds its target) |
| `events` | `after` `conn` `type` `dir` `requestId` `limit` `wait` `source` | `{cursor, oldestSeqInMemory, source, count, events[]}` |
| `localview` | `area` (filter), `conn=pmd2` | per-area frame counts, cross-area duplication (`sameAs`), rates, plus a per-book summary |
| `localview` | `area` + `contract` | the full rebuilt book (bids high→low, asks low→high); 404 if unknown |
| `rates` | `area`, `conn=pmd2` | frames, bytes and books per second per frame type and area, over 1 and 5 minutes |
| `checks` | none | consistency-finding counters (`session` = current WebSocket, `total`), for PMD and PMD2 |
| `contracts` | `tradable=true` | cached contracts (protobuf JSON array) |
| `orders` | none | latest execution report per order (TRD, needs `oersub`) |
| `configuration` | none | user profile and portfolios (TRD, needs `cfgsub`); `companyUsers` redacted |
| `run` | `file` or `script`, `keepGoing=true`, `timeout` (s, default 3600), variables | per-step results; status 400 when a step failed |
| `bronze` | `seq=<n>`, or `contract=<id>` [`area=<id>`]; `pdAreas` (default `8,9,10,11`) | the bronze rows the PowerDesk connector would write, with filter verdicts |
| `export-replay` | `from`, `to`, `dir=in\|out`, `conn`, `gzip=true` | writes `<session>/exports/replay-<from>-<to>.ndjson[.gz]` |
| `help` | none | full text reference, including every console command |

### `events` parameters

| Key | Meaning | Default |
|---|---|---|
| `after` | Return only events with `seq` greater than this. Use the `cursor` you got back | `0` |
| `conn` | `PMD`, `TRD`, `PMD2`, `STOMP`, comma-separated. Markers (`conn` `ALL`) always match | all |
| `type` | Comma list of event types ([events](events.md)), e.g. `local_view,contract` | all **except heartbeat** |
| `dir` | `in` (server→client), `out` (client→server), `ctl` (lifecycle and analysis) | all |
| `requestId` | Only events carrying this request id (TRD only) | none |
| `clientOrderId` | TRD frames that carry this client order id, exact string; an empty value matches only `""` (`bapi.sh events 'clientOrderId='`). Matches per frame: out entries, modify / deac refs, acks, reports, private-trade legs. Without `conn=` a disk read scans TRD only | none |
| `orderId` | TRD frames that carry this numeric order id (also `previousOrderId`, `originalOrderId`, `refOrderId`). A `cross` request carries no id of its target: it is only in `sent[].orderIds` | none |
| `limit` | 1–1000 | 100 |
| `wait` | Seconds (≤60) to wait **until at least one match** arrives (memory only) | 0 |
| `source` | `auto`: memory, and the recording for what memory no longer holds. `memory`. `disk`: the recording only | `auto` |

**Paging:** call `events after=<cursor>` repeatedly, passing back the returned `cursor`. When nothing matches, `cursor` still advances past what was scanned. Memory holds the last 20,000 events (`oldestSeqInMemory`). With `source=auto`, an `after` older than that is served from the recording (`"source":"disk"` in the reply) and paging continues seamlessly into memory.

**Large payloads:** a contract snapshot frame is over 1 MB. Use `limit=1` and extract fields with Python instead of reading the whole JSON:

```bash
$B events after=26 type=contract limit=1 wait=15 | python3 -c "
import json,sys; e=json.load(sys.stdin)['events'][0]; c=e['frame']['contract']
print(e['seq'], e['bytes'], e.get('fragments'), c['isSnapshot'], len(c['contracts']))"
```
