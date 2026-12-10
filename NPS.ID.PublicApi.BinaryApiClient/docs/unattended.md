# Binary API client: unattended sessions 5 and 6

The runners `tools/session5.sh` and `tools/session6.sh`: setup, steps, stop.

## Unattended session 5 (humans)

`tools/session5.sh` runs session 5 (PLAN-client-R41-R45, R-45) without anyone at the keyboard: it builds and starts the client detached, runs the steps, and survives a client kill. It runs in **WSL2 / Linux** (the silent cut needs `iptables`).

**One-time setup (WSL2 Ubuntu):**

1. Install the tools: `sudo apt-get install -y iptables python3 curl dotnet-sdk-10.0` (or the .NET SDK from the Microsoft feed if the package isn't there).
2. Use a clone **inside WSL** (e.g. `~/src/public-intraday-api-net-example`), not `/mnt/d`: the build's `obj/` folders must not be shared with Windows builds.
3. Install a **root-owned copy** of the cut script; never point sudo at a file your user can write (that would be a privilege escalation):
   ```bash
   sudo install -o root -g root -m 0755 NPS.ID.PublicApi.BinaryApiClient/tools/blackhole.sh /usr/local/sbin/bapi-blackhole.sh
   echo "$USER ALL=(root) NOPASSWD: /usr/local/sbin/bapi-blackhole.sh" | sudo tee /etc/sudoers.d/bapi-blackhole
   sudo chmod 0440 /etc/sudoers.d/bapi-blackhole
   sudo -n /usr/local/sbin/bapi-blackhole.sh status      # must work without a password prompt
   ```
4. Settings: copy `appsettings.session5.example.json` to `~/bapi-session5/appsettings.session5.json` and put the **portfolio ids** (GB LOCAL area 33, FI XBID area 3) into `Trading:Guard:Portfolios`. Area 3 is **FI**, NO1 is area 8 (R-49); session 5's XMOD2 ran in FI. Credentials: in the client's `appsettings.local.json` (copied into the build) or in this file. `Blackhole:Script` = `/usr/local/sbin/bapi-blackhole.sh`. The runner passes the file as `BINARY_API_SETTINGS`, so it wins over `appsettings.local.json`.
5. O8 runs the STOMP reference client (`NPS.ID.PublicApi.Client`) read-only with its own `appsettings.local.json`. Its command line wins over that file (since R-50), so the runner's `Demo:SendOrders=false`, `Demo:TradingSubscriptions:0=throttlingLimits` and `Recording:Directory=$S5_DIR/o8-recordings` apply; the runner still checks the client's `session.json` and stops it at once if it runs with anything else than `throttlingLimits` and no demo orders. It stops the client with SIGTERM and reads the DISCONNECT receipts from its `client.stopped` event (R-47). **The reference client needs (R-46):**
   - the **.NET 8 runtime** (`net8.0`): `sudo apt-get install -y dotnet-runtime-8.0`; check with `dotnet --list-runtimes` (`Microsoft.NETCore.App 8.…`);
   - NP's NuGet package **`NPS.ID.PublicApi.Models`** from the GitHub feed `https://nuget.pkg.github.com/NordPool/index.json` (the repo's `nuget.Config` holds placeholder credentials, and Linux does not find it under that case). Either add the feed with a GitHub token (`dotnet nuget add source https://nuget.pkg.github.com/NordPool/index.json -n NordPool -u <github-user> -p <token> --store-password-in-clear-text`), or copy the `.nupkg` from the Windows NuGet cache (`%USERPROFILE%\.nuget\packages\nps.id.publicapi.models\<version>\`) into a folder and add it as a local source (`dotnet nuget add source ~/nuget-local -n local`).
   - The runner keeps the build output (`o8-build.log`, session 6: `s6pre-refclient-build.log`) and logs its last lines on failure.
6. Try it offline first: `tools/session5.sh run --fake --time-scale 0.05` (builds the fake servers, uses a copy of the client **without** `appsettings.local.json`, about 10 minutes). It works in `~/bapi-session5-fake`, so its state never mixes with the real run's.

**Run and stop:**

```bash
cd ~/src/public-intraday-api-net-example/NPS.ID.PublicApi.BinaryApiClient
nohup tools/session5.sh run > ~/bapi-session5/runner.out 2>&1 &     # walk away
tools/session5.sh status                                            # steps so far, client, logins, guard
tools/session5.sh stop                                              # control/STOP: guard trips, cleanup, S5END
```

- `run [--from <ID>] [--skip <ID,…>] [--new] [--no-build]`. A new `run` resumes after the last finished step (`session5.state.json`); `--new` starts over. `S5_DIR` (default `~/bapi-session5`) holds `control/`, the state, `session5.log`, `client-session5.out` and the client build.
- Steps: `S5PRE` (preconditions; the only step whose failure stops the run: no other client process, first PMD login accepted, guard enabled with portfolios, free disk ≥ 10 GB; without a working `sudo -n … status` only G1a/G1d are skipped), `S5SETUP` and `A7d` (`tools/session5/*.scn`), `LOC2`, `XMOD2`, `O8`, `G1c`, `G1b`, `G1a`, `G1d`, `G1e` (runner logic: they pick contracts and portfolios, resolve order ids, follow the reconnect probes), `S5END` (always: `trading cleanup`, `quit`, `blackhole.sh clear`), then `session5-summary.md` in the last session directory (written after S5END, R-51).
- G1 probe interval after "can login only once": `S5_PROBE_MS` (all steps) or `S5_PROBE_MS_<ID>` (one step), default 15000 (R-52; session 5 ran with 90000).
- A failed step is recorded and the run moves on. Probing respects the login budget: at `logins.last20m` ≥ 16 the connection is held until the count is below 12 (`S5_LOGIN_HOLD` / `S5_LOGIN_RESUME`).
- **Kill switch:** creating `control/STOP` (what `stop` does) trips the order guard within 5 s: our orders are deactivated and every further order is refused. The runner then skips the remaining steps and runs `S5END`.
- G1b kills the client with `kill -9` and restarts it: the steps after it record into a **new** session directory; the summary lists both.

## Unattended session 6 (humans)

`tools/session6.sh` runs session 6 (PLAN-session-6, R-57) like `session5.sh`: it builds and starts the client detached in **WSL2 / Linux**, runs the steps, keeps a state file and resumes. Both runners share `tools/session-lib.sh` (log, state, `x`, `mark`, `zz`, `start_client`, `watch_login`, `run_scn`, `order_cycle`, `g1_cut`, `run_step`) and `tools/session5/s5lib.py`.

**Setup delta since session 5** (otherwise as [unattended](#unattended-session-5-humans)):

1. **Re-copy the root-owned `blackhole.sh`** (R-53 added `on-many`, `off-many`, `outage`): the same `sudo install …` line as in [unattended](#unattended-session-5-humans) step 3. The sudoers entry stays. Check: `sudo -n /usr/local/sbin/bapi-blackhole.sh status` ends with `outage: off`.
2. The reference client (S6PRE P4 builds it only to check it; a failure does not stop the run): .NET 8 runtime and the NuGet package, see [unattended](#unattended-session-5-humans) step 5.
3. Settings: copy `appsettings.session6.example.json` to `~/bapi-session6/appsettings.session6.json` and fill in the portfolio ids (GB LOCAL area 33; NO1 XBID area **8**). S6PRE refuses an XBID area other than 8 and `AbortExisting: true` anywhere.

**Run and stop:**

```bash
cd ~/src/public-intraday-api-net-example/NPS.ID.PublicApi.BinaryApiClient
tools/session6.sh run --fake --time-scale 0.05                       # optional dry run first (~20 min, ~/bapi-session6-fake)
nohup tools/session6.sh run > ~/bapi-session6/session6.out 2>&1 &    # walk away
tools/session6.sh status                                             # steps so far, client, logins, blackhole.sh status
tools/session6.sh stop                                               # control/STOP: guard trips, cleanup, S6END
```

- `run [--from <ID>] [--skip <ID,…>] [--new] [--fake] [--time-scale <x>] [--no-build]`; `S6_DIR` (default `~/bapi-session6`). `--skip G1f,G1f2` or `--skip G1h-T,G1h-P` if a decision (D-S6-2, D-S6-3) is vetoed.
- Steps (PLAN-session-6 §3): `S6PRE` (P1–P6; only its failure stops the run; P6 = one `conn stomp open`: accepted → it stays open for LOC3, refused → the text is recorded), `S6SETUP` (`tools/session6/S6SETUP.scn`: `csub`, `dasub`, `lvsub 8 33`, `cfgsub`, `oersub`, `ptsub`, `resub on`), `LOC3` (only after P6 accepted: STOMP `streaming/contracts` + `streaming/localview/33`, the guarded GB LOCAL order cycle, our order ids as `I<n>` in the STOMP local view, `conn stomp stop` → receipt), `G1a-1…3` / `G1e-1…3` (cut the PMD / TRD flow, 60 s, drop; probe `15000;repeat`; after 10 min hold, final probe at +20 min), `G1g` (`net cut pmd,trd on`, 60 s, both dropped; `60000;repeat`, 25 min), `G1f` (`net outage 20`, `S6_OUTAGE_S`; the sockets are left alone; `60000;repeat`, 25 min; a socket that never ends within 3 min after the restore counts as "survived"), `G1f2` (only when G1f or G1g took > 8 min: the longer one again with `180000,300000;repeat`, 30 min), `G1h-T` / `G1h-P` (cut, 60 s, `conn <c> abortexisting once`, drop: the first reconnect carries `abortExisting=true`; then `15000;repeat`, 10 min), `S6END` (`trading cleanup`, `conn stomp stop`, `blackhole.sh clear` and an empty `status`, `quit`).
- Before every G1 step the runner waits until PMD and TRD are connected with unchanged sessions for 2 min. After every cut or outage step, and on any exit of the runner, it runs `blackhole.sh clear`. It never starts an outage longer than 60 s. Past 4 h it skips G1f2, G1e-3 and G1a-3 (whichever is still ahead).
- Probing (R-55): `probe_schedule <conn> "<ms>[,<ms>…][;repeat]"` before the trigger, then `s5lib.py probe-watch`, which sets the delay of each next attempt with `conn <c> backoff initial=max=loginonce=<ms> jitter=0`, holds at the cap, runs the final probe, and holds while `logins.last20s` ≥ 8 or `last20m` ≥ 600 (`S6_BUDGET_20S` / `S6_BUDGET_20M`, mark `probe.budget-wait`). The saved back-off is put back after each step.
- Outputs in the last session directory: `session6-summary.md` (steps with the probe results per connection, the ghost table with min / median / max per scenario, guard events, evidence commands), `ghost-table.csv`, `session6.log`, `session6.state.json`; copies in `D:\TestFolder\binary-api-session6\` (`S6_COPY_DIR`).
- `--fake`: FakePmdServer with `--ghost-seconds 60 --abort-existing trd` (PMD ignores `abortExisting`, to show that path) and FakeStompServer; G1f is simulated by `net cut` of both flows plus drops (loopback cannot be outaged); time scale applies to waits and caps (caps at least 90 s, above the fake's 60 s ghost), not to the 4 h limit.
