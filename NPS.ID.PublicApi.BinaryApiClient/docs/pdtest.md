# Binary API client: PowerDesk feature testing

Driving the Brady TEST company with orders: safety rules, recipe, guard order of checks.

## PowerDesk feature testing

A local client on member test drives the **Brady TEST company** like PowerDesk does, to test PowerDesk's reaction to order flows (batches, rejections, foreign actions, crosses). Everything here is trading: only when the user asked, and only after the user's "safe to run".

### Safety rules

1. **Test host only.** `force`, `foreign=yes` and `cross` check the test host themselves, also with `RequireTestHost` false and `cross` also with the guard off. `status.warnings` shows `"not a test host"` otherwise.
2. **Only the Brady TEST company and its `Guard:Portfolios`** (N03263-16, -24, -25 in the profile). Never another company's orders or portfolios.
3. **`trading cleanup` at the end of every run**, then check `stillActive` in `guard.cleanup`. A `no-ack:` entry is not deactivated: look it up by hand.
4. **Never act on other companies' orders.** `foreign=yes` and `cross` are for orders of the Brady TEST company. `cross` is an ordinary IOC order at the target's price, matched by price-time priority against **any** resting order at that price or better, not necessarily the named target, so it can trade with another company: check the `[CROSS]` output (contract, side, price) against the book (`localview area=<a> contract=<c>`) before you rely on it.
5. **A fill of a `cross` order does not trip the guard; any other fill of ours does** (`guard.tripped`, then every order is refused until restart). Do not restart to get round a trip: report it.
6. **`ca-binapi-mt` must be Stopped before a local pdtest run** (`binapi-az.sh status mt`: `runningStatus` Stopped, empty replica list). It uses the same users; one session per user, never both at once. `status.warnings` shows `"<CONN> refused: can login only once …"` when the user is active elsewhere: stop and report.
7. **`cross` only on Brady TEST orders.** With the guard on, a foreign target whose portfolio is unknown (found only in the local view) is refused as `portfolio`, and `force` does not bypass it: subscribe `oersub`, so the target shows in `orders`, and its portfolio must be in `Guard:Portfolios`. Our own orders as targets are unaffected. With the guard off there is no portfolio check and no `AllowForeign` is needed (the test host still applies). A cached target must be active: an inactive one (state not ACTI) fails the command, guard on or off, and `force` does not bypass it.
8. **Invalid orders need `force`.** A `batch` with `invalid=…` (default override `qty=0`) is refused by the guard as `quantity` (other invalid values may pass it), and one refusal refuses the whole batch. With `force` the batch goes out, and `force` then bypasses every rule except `tripped` and the test host **for every order of that batch**. Keep such batches small, on a Brady TEST portfolio and area from the profile.
9. `force` and `foreign=yes` are for the cases the user names. Do not add them to get a refused command through.

### Start (human)

```bash
export BINARY_API_SETTINGS=<path>/NPS.ID.PublicApi.BinaryApiClient/appsettings.pdtest.example.json
export BINARY_API_CONTROL_DIR=D:/TestFolder/binary-api-pdtest
dotnet run --project NPS.ID.PublicApi.BinaryApiClient
```

Credentials stay in `appsettings.local.json`. The control folder `D:\TestFolder\binary-api-pdtest` keeps these runs apart from the others.

### Recipe

```bash
B=D:/TestFolder/binary-api-pdtest/bapi.sh
$B status                                  # connected? warnings empty? lastSeq, wsSessions
$B exec cfgsub ; $B exec oersub ; $B exec ptsub ; $B exec csub ; $B exec lvsub 8 9
$B exec mark PDT1 start: <goal>
$B localview area=8 contract=<id>         # the book of the contract: <p> comes from here, at a distance that meets the guard
$B exec order side=buy qty=100 price=<p> contract=<id> tif=GTD expire=30 portfolio=N03263-16 area=8 market=xbid 'clientOrderId=T1-a/b#c'     # verbatim; use a new id every time
$B exec batch n=20 invalid=10% force clientOrderId=T1 qty=100 price=<p> contract=<id> tif=GTD expire=30 portfolio=N03263-16 area=8 market=xbid
$B exec deac <foreignOrderId> portfolio=N03263-24 market=xbid foreign=yes
$B exec cross <targetOrderId>               # check the [CROSS] line against the book first
$B events after=<cursor> clientOrderId=T1-003 wait=10     # the frames of one order
$B exec trading cleanup
$B exec mark PDT1 end
$B evidence PDT1                          # evidence/PDT1/trading.json: request, ack, reports per requestId
```

- Subscribe `cfgsub`, `oersub`, `ptsub`, `csub` and `lvsub <areas>` first: the guard needs the contract and the local view (`book-unknown` otherwise), and `cross` needs the order cache or the book of the target.
- `<foreignOrderId>` and `<targetOrderId>` are different orders: the first is deactivated, the second must still be active (an inactive cached target is refused).
- The examples pass the pdtest guard as written (qty <= 1000, GTD with `expire` <= 60 or IOC, areas 8 / 9, listed portfolios, a `price` that satisfies the distance rule); the invalid-order batches carry `force`.
- Under the pdtest profile a plain `order` (qty 3000, GFS) is refused. Give `qty<=1000 tif=GTD expire=<min>` (`expire` <= 60) or `force`.
- Correlate with `sent[].requestId`, `sent[].clientOrderIds` / `orderIds` and `events clientOrderId=` / `orderId=` / `requestId=`. `sent[].sentAt` is the send time.
- `events clientOrderId=` is an exact string match. `orderId=` of a `cross` target finds the target's reports, not the cross request.

### Empty and odd client order ids

The tokenizer and `bapi.sh` quoting are in [commands](commands.md) (Quoting). In Git Bash the shell removes double quotes, so quote the whole token with single quotes:

| Client order id | `bapi.sh` | `.scn` |
|---|---|---|
| empty `""` (needs `force`) | `$B exec order 'clientOrderId=""' force …` | `exec order clientOrderId="" force …` |
| two spaces (needs `force`) | `$B exec order 'clientOrderId="  "' force …` | `exec order clientOrderId="  " force …` |
| `abc/1#x` | `$B exec order 'clientOrderId=abc/1#x' …` | `exec order clientOrderId=abc/1#x …` |
| find the empty id | `$B events 'clientOrderId='` | `wait-for conn=TRD clientOrderId="" timeout=10` |
| find `abc/1#x` | `$B events 'clientOrderId=abc/1#x'` | `assert events conn=TRD clientOrderId=abc/1#x >= 1` |

Under the guard an empty or whitespace-only id is refused as `client-order-id` unless `force`, because NP wants a unique, always populated id. With `force` NP TEST rejects both (`MISSING_REQUIRED_FIELD`, "Missing client order id"), so the forced id is only for testing that answer. NP accepts `/ # ? \` in an id and echoes it exactly, refuses non-ASCII (`NON_ASCII_CHARACTERS_NOT_ALLOWED`) and more than 40 characters (`FIELD_LENGTH_INVALID`). `text` may be at most 125 characters (`FIELD_OUT_OF_RANGE` "Text field out of range" from 126). `bapi.sh events` takes `key=value` arguments: `clientOrderId=` (empty) is the empty id. `text=` sends an empty text.

Scenario example:

```text
id: PDT2
title: batch with 10 percent invalid orders, then cleanup
exec batch n=10 invalid=10% force clientOrderId=${prefix} qty=100 price=${price} contract=${contract} tif=GTD expire=30 portfolio=N03263-16 area=8 market=xbid
wait-for conn=TRD type=trading_ack count=1 timeout=15
assert events conn=TRD clientOrderId=${prefix}-000 >= 1
exec trading cleanup
```

Our orders carry `[bapi <request id>.<index>]` in their label (`text`) unless `text=` is given. On NP (a PENDING ack without an order id) ownership comes from the execution report: by that label, a unique client order id, or the order fields ([commands](commands.md)). NP echoes the label in the report and enforces unique, non-empty client order ids for the user across portfolios (also against hibernated and deleted orders), so on NP an order of ours is recognised by its client order id. A reused id gets a PENDING ack and then a second ack REJECTED `ILLEGAL_FIELD`; use a new id every time.

Seen on NP TEST (PDT4): `qty=10` (0.01 MW) is rejected ("Lot size (quantity) out of range"); `qty=100` (0.1 MW) works. A batch without `rejectPartially` behaves as `false` (all REJECTED); a 100-order entry is answered in one ack frame, in entry order. A deactivate may name the order by `clientOrderId` alone (hand-built ref); deactivating a HIBE order gives a new HIBE revision, a deleted one `ITEM_NOT_FOUND`.

### Reading the result

- `guard.order-refused` `rule`, `guard.order-forced` `bypassed`, `guard.foreign-action`, `guard.cross-fill`, `guard.tripped`, `guard.cleanup` ([events](events.md)).
- `trading.json` in the evidence folder: one item per request, with its ack, errors and the reports that name its order ids. The fake server's rejections (`tools/FakePmdServer/README.md`) give `ILLEGAL_FIELD` to the good orders of a batch without `rejectPartially=true`; that is the fake only.

### Guard order of checks (pdtest)

- Per order the guard checks, in this order: `tripped`, `test-host`, `not-ours`, `market-area`, `portfolio`, `client-order-id` (an empty or whitespace-only id of an `order` or batch order, which NP rejects as `MISSING_REQUIRED_FIELD`; `force` bypasses it), `contract-state`, `lead-time`, `quantity`, `tif`, `expire`, `book-unknown`, `distance`, `self-cross`, then the limits. The first failing rule is reported.
- A `batch` checks its orders one after another and stops at the first refusal. A valid first order that would cross one of our resting opposite orders therefore refuses the whole batch as `self-cross`, before the invalid order's `quantity` is reached. Run `trading cleanup` between such tests, or pick the side and price accordingly.
- With an empty opposite side the bounds apply instead of the distance rule. The pdtest profile sets neither, so the defaults hold: a buy needs `price <= EmptyBookMaxBuy` (0), and a sell is refused (`EmptyBookMinSell` is `long.MaxValue`).
- `cross` without `portfolio=` takes the portfolio from the configuration: `cfgsub` must have answered first.
