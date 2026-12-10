# Binary API client: scenarios

How to run a scenario, the `.scn` scripts and catalogue, and the reporting template.

## Scenario procedure

Run every scenario like this:

1. `status` → note `lastSeq` and both `wsSession` values.
2. `exec mark <ID> start: <one-line goal>`
3. Run the actions. After each `exec`, check `sent`, then `events after=<cursor> type=… wait=…`.
4. Watch long enough to see the effect. Use `checks`, `rates` and `localview` for state.
5. `exec mark <ID> end`
6. `bapi.sh evidence <ID>`, then write the findings using the template in [scenarios](#reporting-template).

### Scenario scripts

`bapi.sh run <file.scn> [name=value …]` runs steps 2–5 from a file, one step per line. `${name}` is replaced by the parameter of that name. The reply lists every step with `ok`, duration and detail; status 400 when a step failed. The run stops at the first failure unless `keepGoing=true`, and always writes the end mark (`<ID> end (failed)` on failure).

```text
# L1 as a script
id: L1
title: local view burst for area ${area}
exec print off
exec lvsub ${area}
wait-for type=local_view conn=PMD count=1 timeout=15
sleep 60
assert check localview.revision-gap == 0
assert events type=local_view conn=PMD >= 1
assert connected pmd
```

| Step | Meaning |
|---|---|
| `exec <line>` | Runs a console command. Fails when it fails or a frame was dropped |
| `wait-for <filter> [count=N] timeout=S [optional=true]` | Waits for N events after the last `exec`. Filter keys as for `events`: `type`, `conn`, `dir`, `requestId`, `clientOrderId`, `orderId`. Values may be quoted (`clientOrderId=""` is the empty id) |
| `sleep S` / `mark <text>` | Wait / extra marker |
| `assert check <area.kind> <op> N` | Count in the current wsSession (PMD + PMD2) |
| `assert events <filter> <op> N` | Events since the scenario start (in memory) |
| `assert connected <c>` | The connection is open |

Operators: `==` `!=` `<` `<=` `>` `>=`. The same files are meant to become simulator test cases.

**Speed.** A step costs about 0 ms inside the client (measured against the offline fake: 10 × `exec print off` all took 0 ms); the whole script costs one `bapi.sh` round trip (about 4–6 s in that test). A separate `bapi.sh` call per step costs that round trip each time, so put bursts (for example NPQ26's more than 10 refreshes in 20 s) into a script, or use `conn <c> refresh burst`.

### Catalogue: contracts, local view, connection flows

| ID | Do | Answer these questions |
|---|---|---|
| **C1** | `csub` | Snapshot frames/bytes/fragments, latency to the first frame, when do deltas start? |
| **C2** | Stay subscribed across a delivery-period boundary | `contract.state-change` sequence (ACTI→HIBE→IACT…), `contract.added`, `updatedAt` behaviour |
| **C3** | `cunsub`, then `csub` | Is the full snapshot sent again? Is it identical? |
| **C4** | `csub` twice, without `cunsub` | Error, a second snapshot, or nothing? |
| **L1** | `print off`, `lvsub <area>` | Snapshot burst size and span, delta cadence, revision behaviour (`checks`) |
| **L2** | `lvsub <a> <b> <c>` | One snapshot per area, or interleaved? Ordering? |
| **L3** | L1 active, then `lvsub <other>` | Is the existing area re-snapshotted? |
| **L4** | `lvunsub <one>`, then `lvunsub` | Do frames stop? Any confirmation frame? |
| **L5** | `lvsub 99999` | Error frame, close, or silence? |
| **L6** | Keep L1 running, sample `localview area= contract=` | `crossed-book`, `delete-unknown-order`, `order-on-both-sides`; updates in place vs delete+add |
| **F1** | `conn pmd close` | Server close frame? New `wsSession`? Subscriptions gone (no frames until resubscribe)? |
| **F2** | `conn pmd abort` | Same as F1; compare `ws.ended` and `ws.error` |
| **F3** | `conn pmd hold`, wait N min, `conn pmd resume`, resubscribe | Re-snapshot differences (`contract.state-change` with `viaSnapshot`) |
| **F4** | `conn pmd refresh` | Any server response? Is the stream uninterrupted? |
| **F5** | Subscribe and never send `hb` | Does the server ever close? Advertised vs actual heartbeat (30 s observed) |
| **F6** | Run past the token lifetime | Automatic refresh 5 min before `validTo`. Any disruption? |
| **F7** | `conn pmd refresh bad` | Error frame, close (code, text), or silence? Does the stream continue? |
| **F8** | `conn pmd refresh skip`, wait past `validTo` | Does the server enforce `validTo` on an open socket (`token.expired`, then close?) |
| **A5** | `conn pmd2 open`, `pmd2 csub`, both running | Are both sessions kept? Is one closed (code, text)? (NPQ14) |
| **A6** | `conn stomp open`, `stomp sub conflated/contracts streaming/localview/<area>`, plus `csub` / `lvsub <area>` | Side-by-side STOMP vs BPMD ids, names, `updatedAt` (NPQ1, NPQ4, NPQ10, NPQ11) |
| **A7** | `conn pmd rcvbuf 65536`, `conn pmd deflate off`, `conn pmd close` (check `ws.open` `receiveBufferBytes`), resubscribe many areas, then `conn pmd slow <ms>` (or `pause <s>`) | When does the server give up? Close code and text (`SLOW_CONSUMER`?), frames lost? Without a fixed buffer the OS absorbed 7.6 MB for 10 min (2026-12-04) |
| **I1** | `send pmd json …`: unknown subscribe type, empty subscribe, duplicate area, `send pmd size 2000000`, `send pmd text hello` | The real server's reaction to malformed or unusual client frames (simulator M2) |

**F1–F3 (and any scenario that tests silence after a reconnect) need `AutoResubscribe` off** (R-31): with it on, the client resubscribes by itself and "nothing arrives until the operator resubscribes" cannot be observed. Check `status` `hooks.autoResubscribe`, or switch it with `conn <c> resub off` before the scenario.

Find area ids with `exec dasub`, then `events type=delivery_area limit=1 wait=10`.

## Reporting template

```markdown
### <ID> <title>  (wsSession <8 chars>, seq <from>–<to>)
**Did:** exec csub at seq 27 (ts …)
**Observed:**
- <fact> — evidence: seq 28, bytes 1,120,515, fragments 18, 2,112 contracts
- checks: <none | kind × count, first seq>
**Answer to the scenario questions:** …
**Deviation from documentation / assumptions:** <none | what, evidence>
**Open questions / follow-ups:** …
```

Keep observations (what the data shows) separate from interpretation (what it probably means).
