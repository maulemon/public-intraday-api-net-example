using NPS.ID.PublicApi.BinaryApiClient.Pmd;
using NPS.Intraday.Edge.Trading.V2;
using PmdMarketType = NPS.Intraday.Edge.PMD.V2.MarketType;
using PmdContract = NPS.Intraday.Edge.PMD.V2.Contract;
using PmdContractState = NPS.Intraday.Edge.PMD.V2.ContractState;

namespace NPS.ID.PublicApi.BinaryApiClient.Trading;

/// <summary>Raised when a console command cannot be turned into a valid request; the message is shown to the user.</summary>
public sealed class CommandException(string message) : Exception(message);

/// <summary>
/// Builds trading requests from cached market data / configuration / order state plus optional
/// <c>key=value</c> overrides typed on the console.
/// </summary>
public sealed class OrderBuilder(ContractCache contracts, ConfigurationCache configuration, OrderCache orders)
{
    // Defaults mirror the STOMP example: a resting SELL LIMIT order that is unlikely to match.
    private const long DefaultQuantity = 3000;
    private const long DefaultUnitPrice = 2500;
    private const int DefaultGtdExpiryMinutes = 360;
    /// <summary>Text of an order without <c>text=</c> until the request id exists: <see cref="StampMarkers"/> replaces it (a NUL cannot be typed, so a typed text never matches).</summary>
    private const string MarkerPlaceholder = "\0bapi";

    /// <summary>Last line of defence before the frame goes out: an order whose text still holds the placeholder was never stamped.</summary>
    public static void RejectUnstamped(OrderEntry entry)
    {
        if (entry.Orders.Any(o => o.Text.Contains(MarkerPlaceholder, StringComparison.Ordinal)))
            throw new CommandException("internal: unstamped label");
    }

    /// <summary>Keys of <c>order</c> (also each order of <c>batch</c> and the generator's <c>invalid.&lt;key&gt;</c>).</summary>
    public static readonly string[] OrderKeys = ["side", "qty", "price", "contract", "portfolio", "area", "market", "tif", "expire", "expireAt", "state", "text", "clientOrderId"];

    /// <summary>Keys of <c>modify</c>: the typed fields, <c>foreign</c>, and what an order not in the cache needs.</summary>
    public static readonly string[] ModifyKeys = ["qty", "price", "tif", "expire", "expireAt", "text", "foreign", "contract", "portfolio", "market", "area", "side"];

    /// <summary>Refuses a key that is not in <paramref name="allowed"/> (a typo would otherwise send the default, e.g. <c>qtty=50</c> sends qty 3000).</summary>
    public static void RejectUnknownKeys(IEnumerable<string> keys, IEnumerable<string> allowed, string command)
    {
        var allowedList = allowed.ToList();
        foreach (var k in keys)
            if (!allowedList.Contains(k, StringComparer.OrdinalIgnoreCase))
                throw new CommandException($"{command}: unknown key '{k}='; allowed: {string.Join("= ", allowedList)}= (and force).");
    }

    /// <summary>
    /// Gives every order without <c>text=</c> its label <c>[bapi &lt;first 8 of requestId&gt;.&lt;index&gt;]</c> (the report echoes it, so a report is matched
    /// to its order even without client order id). Returns the marker per order, null where the user typed <c>text=</c> (sent verbatim).
    /// </summary>
    public static IReadOnlyList<string?> StampMarkers(OrderEntry entry, string requestId)
    {
        var markers = new string?[entry.Orders.Count];
        for (var i = 0; i < markers.Length; i++)
            if (entry.Orders[i].Text == MarkerPlaceholder)
                entry.Orders[i].Text = markers[i] = $"[bapi {requestId[..Math.Min(8, requestId.Length)]}.{i}]";
        return markers;
    }

    // -------------------------------------------------------------------------
    // Order entry
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds an <see cref="OrderEntry"/>. Without overrides a random tradable contract / portfolio /
    /// area is picked from the caches (requires <c>csub</c> and <c>cfgsub</c> to have delivered data).
    /// Supported keys: <see cref="OrderKeys"/> (expire in minutes, clientOrderId sent verbatim); any other key is refused.
    /// Without <c>text=</c> the text is a placeholder until <see cref="StampMarkers"/> runs (the request id is created at send).
    /// </summary>
    public OrderEntry BuildOrderEntry(IReadOnlyDictionary<string, string> o, out string clientOrderId, bool force = false)
    {
        RejectUnknownKeys(o.Keys, OrderKeys, "order");
        var (contractId, portfolioId, areaId, market) = ResolveContractPortfolioArea(o);

        var side = o.TryGetValue("side", out var s) ? ParseEnum<OrderSide>(s, "ORDER_SIDE") : OrderSide.Sell;
        var tif  = o.TryGetValue("tif", out var t) ? ParseEnum<OrderTimeInForce>(t, "ORDER_TIME_IN_FORCE")
                 : HasExpiry(o) ? OrderTimeInForce.Gtd
                 : OrderTimeInForce.Gfs;
        var state = o.TryGetValue("state", out var st) ? ParseEnum<OrderEntryState>(st, "ORDER_ENTRY_STATE") : OrderEntryState.Acti;

        clientOrderId = o.TryGetValue("clientOrderId", out var cid) ? cid : Guid.NewGuid().ToString(); // verbatim, no checks

        var order = new Order
        {
            PortfolioId = portfolioId,
            ClientOrderId = clientOrderId,
            DeliveryAreaId = areaId,
            ContractIds = { contractId },
            Type = OrderType.Limit,
            Side = side,
            Quantity = ParseLong(o, "qty", DefaultQuantity),
            UnitPrice = ParseLong(o, "price", DefaultUnitPrice),
            State = state,
            TimeInForce = tif,
            Text = o.GetValueOrDefault("text", MarkerPlaceholder),
        };

        if (tif == OrderTimeInForce.Gtd)
            order.ExpireTimeMs = ResolveExpiry(o, force);

        return new OrderEntry { MarketType = market, RejectPartially = false, Orders = { order } };
    }

    /// <summary>
    /// Builds one <see cref="OrderEntry"/> with every order of <paramref name="spec"/>, each through <see cref="BuildOrderEntry"/>.
    /// Orders without <c>contract=</c> share the contract/portfolio/area/market resolved once per distinct (portfolio, area, market) override. One market type only.
    /// <see cref="OrderEntry.RejectPartially"/> is set only when typed. <paramref name="clientOrderIds"/> is in order.
    /// </summary>
    public OrderEntry BuildBatch(BatchSpec spec, out List<string> clientOrderIds, bool force = false)
    {
        var shared = new Dictionary<(string?, string?, string?), (long ContractId, string PortfolioId, int AreaId, MarketType Market)>();
        var entry = new OrderEntry();
        clientOrderIds = [];
        MarketType? market = null;
        foreach (var bo in spec.Orders)
        {
            var o = bo.Overrides;
            if (!o.ContainsKey("contract"))
            {
                var key = (o.GetValueOrDefault("portfolio"), o.GetValueOrDefault("area"), o.GetValueOrDefault("market"));
                if (!shared.TryGetValue(key, out var r)) shared[key] = r = ResolveContractPortfolioArea(o);
                var (c, p, a, m) = r;
                o = new Dictionary<string, string>(o, StringComparer.OrdinalIgnoreCase);
                o["contract"] = c.ToString();
                o.TryAdd("portfolio", p);
                o.TryAdd("area", a.ToString());
                o.TryAdd("market", m.ToString());
            }
            var one = BuildOrderEntry(o, out var cid, force);
            if (market is { } mk && mk != one.MarketType)
                throw new CommandException($"batch: mixed market types ({mk} and {one.MarketType}); one entry has one market.");
            market = one.MarketType;
            entry.Orders.Add(one.Orders[0]);
            clientOrderIds.Add(cid);
        }
        entry.MarketType = market!.Value;
        if (spec.RejectPartially is { } rp) entry.RejectPartially = rp;
        return entry;
    }

    /// <summary>An entry that is missing almost every required field — demonstrates TradingAck validation errors.</summary>
    public OrderEntry BuildInvalidOrderEntry(out string clientOrderId)
    {
        clientOrderId = Guid.NewGuid().ToString();
        var portfolioId = configuration.GetTradablePortfolios().FirstOrDefault()?.Id ?? "INVALID";

        return new OrderEntry
        {
            MarketType = MarketType.Local,
            Orders = { new Order { PortfolioId = portfolioId, ClientOrderId = clientOrderId } }
        };
    }

    // -------------------------------------------------------------------------
    // Modification
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds a <c>modify</c> for an order known from the OER cache. Unchanged fields are restated from
    /// the cached report. Supported keys: qty, price, tif, expire (minutes), text.
    /// </summary>
    public OrderModification BuildModify(string idOrAlias, IReadOnlyDictionary<string, string> o, bool force = false, bool foreign = false)
    {
        RejectUnknownKeys(o.Keys, ModifyKeys, "modify");
        var oer = foreign ? TryResolve(idOrAlias) : ResolveOrder(idOrAlias);
        if (oer is null) return BuildUncachedModify(idOrAlias, o, force);

        var tif = o.TryGetValue("tif", out var t) ? ParseEnum<OrderTimeInForce>(t, "ORDER_TIME_IN_FORCE")
                : HasExpiry(o) ? OrderTimeInForce.Gtd
                : oer.TimeInForce;

        var payload = new ModifyOrder
        {
            ContractId = oer.ContractId,
            Type = oer.OrderType,
            Quantity = ParseLong(o, "qty", oer.Quantity),
            UnitPrice = ParseLong(o, "price", oer.UnitPrice),
            TimeInForce = tif,
        };

        if (oer.OrderType == OrderType.Iceberg)
        {
            if (oer.HasClipSize) payload.ClipSize = oer.ClipSize;
            if (oer.HasClipPriceChange) payload.ClipPriceChange = oer.ClipPriceChange;
        }

        if (tif == OrderTimeInForce.Gtd)
            payload.ExpireTimeMs = HasExpiry(o) ? ResolveExpiry(o, force)
                                 : oer.HasExpireTimeMs ? oer.ExpireTimeMs
                                 : ResolveExpiry(o, force);

        if (o.TryGetValue("text", out var text)) payload.Text = text;
        else if (oer.HasText) payload.Text = oer.Text;

        return new OrderModification
        {
            MarketType = oer.MarketType,
            Modify = new Modify
            {
                Items =
                {
                    new ModifyItem
                    {
                        Ref = new OrderRef { OrderId = oer.OrderId, PortfolioId = oer.PortfolioId, Revision = oer.RevisionNo },
                        Payload = payload
                    }
                }
            }
        };
    }

    /// <summary>Builds a <c>deactivate</c> for an order known from the OER cache (revision omitted → server uses latest).</summary>
    public OrderModification BuildDeactivate(string? idOrAlias, IReadOnlyDictionary<string, string>? o = null, bool foreign = false)
    {
        var clientId = o is not null && o.TryGetValue("clientOrderId", out var cid) ? cid : null;
        if (idOrAlias is null && clientId is null) throw new CommandException("Usage: deac <orderId|clientOrderId|last> | deac clientOrderId=<id> portfolio=<id> market=<local|xbid> foreign=yes");
        OrderExecutionReport? oer;
        if (idOrAlias is not null) oer = foreign ? TryResolve(idOrAlias) : ResolveOrder(idOrAlias);
        else
        {
            oer = string.IsNullOrEmpty(clientId) ? null : orders.All.FirstOrDefault(x => x.ClientOrderId == clientId); // "" never matches a cached order
            if (oer is null && !foreign)
                throw new CommandException($"No cached order with clientOrderId=[{clientId}]; for an order not in the cache add portfolio=, market= and foreign=yes.");
        }
        if (oer is null)
        {
            // foreign, not in the cache: the ref comes from the typed id, portfolio= and market= (revision unset).
            OrderRef reference;
            if (idOrAlias is null) reference = new OrderRef { ClientOrderId = clientId! };
            else if (long.TryParse(idOrAlias, out var orderId)) reference = new OrderRef { OrderId = orderId };
            else throw new CommandException($"Order '{idOrAlias}' is not in the cache: pass a numeric order id or clientOrderId=<id>, with portfolio= and market=.");
            reference.PortfolioId = Require(o, "portfolio", "deac of an order not in the cache");
            return new OrderModification
            {
                MarketType = ParseEnum<MarketType>(Require(o, "market", "deac of an order not in the cache"), "MARKET_TYPE"),
                Deactivate = new Deactivate { Refs = { reference } },
            };
        }

        return new OrderModification
        {
            MarketType = oer.MarketType,
            Deactivate = new Deactivate
            {
                Refs = { new OrderRef { OrderId = oer.OrderId, PortfolioId = oer.PortfolioId } }
            }
        };
    }

    /// <summary>A modify addressing a non-existent order — demonstrates ITEM_NOT_FOUND on the TradingAck.</summary>
    public OrderModification BuildInvalidModify()
    {
        var portfolioId = configuration.GetTradablePortfolios().FirstOrDefault()?.Id ?? "INVALID";

        return new OrderModification
        {
            MarketType = MarketType.Local,
            Modify = new Modify
            {
                Items =
                {
                    new ModifyItem
                    {
                        Ref = new OrderRef { OrderId = 1, PortfolioId = portfolioId, Revision = 1 },
                        Payload = new ModifyOrder
                        {
                            ContractId = 1,
                            Type = OrderType.Limit,
                            Quantity = DefaultQuantity,
                            UnitPrice = DefaultUnitPrice,
                            TimeInForce = OrderTimeInForce.Gfs
                        }
                    }
                }
            }
        };
    }

    // -------------------------------------------------------------------------
    // Resolution helpers
    // -------------------------------------------------------------------------

    /// <summary>The <c>foreign=yes</c> key: <c>yes</c> = true, <c>no</c> or absent = false, anything else is an error.</summary>
    public static bool ParseForeign(IReadOnlyDictionary<string, string> o) =>
        !o.TryGetValue("foreign", out var v) ? false
        : v.Equals("yes", StringComparison.OrdinalIgnoreCase) ? true
        : v.Equals("no", StringComparison.OrdinalIgnoreCase) ? false
        : throw new CommandException($"Invalid foreign '{v}' (yes|no).");

    /// <summary>Area and side typed for an uncached modify (the proto's ModifyOrder has no side; the guard needs it for <c>distance</c>).</summary>
    public static (int? Area, OrderSide? Side) TypedTarget(IReadOnlyDictionary<string, string> o) =>
        (o.TryGetValue("area", out var a) && int.TryParse(a, out var area) ? area : null,
         o.TryGetValue("side", out var s) ? ParseEnum<OrderSide>(s, "ORDER_SIDE") : null);

    private static string Require(IReadOnlyDictionary<string, string>? o, string key, string what) =>
        o is not null && o.TryGetValue(key, out var v) ? v : throw new CommandException($"{what} needs {key}=.");

    private OrderExecutionReport? TryResolve(string idOrAlias) => orders.Count == 0 ? null : orders.Resolve(idOrAlias);

    /// <summary>A modify of an order that is not in the cache: nothing can be restated, so everything is typed (revision unset).</summary>
    private static OrderModification BuildUncachedModify(string idOrAlias, IReadOnlyDictionary<string, string> o, bool force)
    {
        const string what = "modify of an order not in the cache";
        if (!long.TryParse(idOrAlias, out var orderId))
            throw new CommandException($"Order '{idOrAlias}' is not in the cache: pass a numeric order id; {what} needs contract= qty= price= tif= (and expire=/expireAt= for GTD), portfolio=, market=, area= and side=.");
        foreach (var key in new[] { "contract", "qty", "price", "tif", "portfolio", "market", "area", "side" })
            if (!o.ContainsKey(key))
                throw new CommandException($"{what} needs contract= qty= price= tif= (and expire=/expireAt= for GTD), portfolio=, market=, area= and side=buy|sell (area and side are used by the guard only); missing {key}=.");
        if (!int.TryParse(o["area"], out _)) throw new CommandException($"Invalid area id '{o["area"]}'.");
        ParseEnum<OrderSide>(o["side"], "ORDER_SIDE");
        var tif = ParseEnum<OrderTimeInForce>(o["tif"], "ORDER_TIME_IN_FORCE");
        if (tif == OrderTimeInForce.Gtd && !HasExpiry(o)) throw new CommandException($"{what} with tif=gtd needs expire=<min> or expireAt=.");
        var payload = new ModifyOrder
        {
            ContractId = ParseLong(o, "contract", 0),
            Type = OrderType.Limit,
            Quantity = ParseLong(o, "qty", 0),
            UnitPrice = ParseLong(o, "price", 0),
            TimeInForce = tif,
        };
        if (tif == OrderTimeInForce.Gtd) payload.ExpireTimeMs = ResolveExpiry(o, force);
        if (o.TryGetValue("text", out var text)) payload.Text = text;
        return new OrderModification
        {
            MarketType = ParseEnum<MarketType>(o["market"], "MARKET_TYPE"),
            Modify = new Modify { Items = { new ModifyItem { Ref = new OrderRef { OrderId = orderId, PortfolioId = o["portfolio"] }, Payload = payload } } },
        };
    }

    private OrderExecutionReport ResolveOrder(string idOrAlias)
    {
        if (orders.Count == 0)
            throw new CommandException("No orders in cache — subscribe with 'oersub' first so order state can be resolved.");

        return orders.Resolve(idOrAlias)
               ?? throw new CommandException($"Order '{idOrAlias}' not found in cache (use an order_id, client_order_id or 'last').");
    }

    private (long ContractId, string PortfolioId, int AreaId, MarketType Market) ResolveContractPortfolioArea(
        IReadOnlyDictionary<string, string> o)
    {
        PmdContract? contract = null;

        // 1. Contract — explicit or random tradable one from the PMD contract cache.
        long contractId;
        if (o.TryGetValue("contract", out var c))
        {
            contractId = long.TryParse(c, out var parsed) ? parsed : throw new CommandException($"Invalid contract id '{c}'.");
            contract = contracts.Get(contractId);
        }
        else
        {
            var tradable = contracts.GetTradable();
            if (tradable.Count == 0)
                throw new CommandException("No tradable contract in cache — subscribe with 'csub' first, or pass contract=<id> market=<local|xbid>.");
            contract = tradable[Random.Shared.Next(tradable.Count)];
            contractId = contract.ContractId;
        }

        // 2. Market — explicit, or derived from the contract.
        MarketType market;
        if (o.TryGetValue("market", out var m))
            market = ParseEnum<MarketType>(m, "MARKET_TYPE");
        else if (contract is not null)
            market = MapMarket(contract.MarketType);
        else
            throw new CommandException($"Contract {contractId} is not in the PMD cache — pass market=<local|xbid> explicitly.");

        var activeAreas = contract?.DeliveryAreaStates
            .Where(s => s.State == PmdContractState.Acti)
            .Select(s => s.DeliveryAreaId)
            .ToHashSet() ?? [];

        // 3. Portfolio — explicit, or one with WRITE access to an area where the contract is active.
        Portfolio? portfolio;
        string portfolioId;
        if (o.TryGetValue("portfolio", out var p))
        {
            portfolioId = p;
            portfolio = configuration.GetPortfolio(p);
        }
        else
        {
            var candidates = configuration.GetTradablePortfolios()
                .Where(pf => activeAreas.Count == 0 || pf.Areas.Any(a => activeAreas.Contains(a.AreaId)))
                .ToList();
            if (candidates.Count == 0)
                throw new CommandException(configuration.HasData
                    ? $"No writable portfolio covers an active delivery area of contract {contractId} — pass portfolio=<id> area=<id>."
                    : "No configuration in cache — subscribe with 'cfgsub' first, or pass portfolio=<id> area=<id>.");
            portfolio = candidates[Random.Shared.Next(candidates.Count)];
            portfolioId = portfolio.Id;
        }

        // 4. Area — explicit, or the first portfolio area where the contract is active.
        int areaId;
        if (o.TryGetValue("area", out var a))
        {
            areaId = int.TryParse(a, out var parsedArea) ? parsedArea : throw new CommandException($"Invalid area id '{a}'.");
        }
        else
        {
            var portfolioAreas = portfolio?.Areas.Select(x => x.AreaId).ToList() ?? [];
            areaId = portfolioAreas.FirstOrDefault(x => activeAreas.Contains(x), 0);
            if (areaId == 0) areaId = activeAreas.FirstOrDefault();
            if (areaId == 0)
                throw new CommandException($"Could not determine a delivery area for contract {contractId} / portfolio {portfolioId} — pass area=<id>.");
        }

        return (contractId, portfolioId, areaId, market);
    }

    private static MarketType MapMarket(PmdMarketType pmd) => pmd switch
    {
        PmdMarketType.Local => MarketType.Local,
        PmdMarketType.Xbid => MarketType.Xbid,
        _ => throw new CommandException("Contract has no market type in the PMD cache — pass market=<local|xbid>.")
    };

    /// <summary>GTD expiry: now + <c>expire</c> minutes (default 6h), rounded down to a 5-minute boundary as required by the API.</summary>
    private static bool HasExpiry(IReadOnlyDictionary<string, string> o) => o.ContainsKey("expire") || o.ContainsKey("expireAt");

    /// <summary>
    /// <c>expireAt=&lt;ISO-8601 UTC | unix ms&gt;</c> is used exactly (no rounding, past values allowed); it wins over <c>expire</c>.
    /// <c>expire</c> must be positive unless <paramref name="force"/>.
    /// </summary>
    private static long ResolveExpiry(IReadOnlyDictionary<string, string> o, bool force = false)
    {
        if (o.TryGetValue("expireAt", out var at))
            return long.TryParse(at, out var unixMs) ? unixMs
                : DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var iso)
                    ? iso.ToUnixTimeMilliseconds()
                    : throw new CommandException($"Invalid expireAt '{at}' (ISO-8601 UTC or unix ms).");
        var minutes = o.TryGetValue("expire", out var e)
            ? int.TryParse(e, out var parsed) && (parsed > 0 || force) ? parsed : throw new CommandException($"Invalid expire minutes '{e}'.")
            : DefaultGtdExpiryMinutes;

        var target = DateTimeOffset.UtcNow.AddMinutes(minutes);
        var fiveMinutesMs = 5 * 60 * 1000L;
        var ms = target.ToUnixTimeMilliseconds();
        return ms - ms % fiveMinutesMs;
    }

    private static long ParseLong(IReadOnlyDictionary<string, string> o, string key, long fallback) =>
        o.TryGetValue(key, out var v)
            ? long.TryParse(v, out var parsed) ? parsed : throw new CommandException($"Invalid value for {key}: '{v}'.")
            : fallback;

    /// <summary>Parses a short enum token (e.g. "buy", "gtd", "xbid") against the proto enum names.</summary>
    private static TEnum ParseEnum<TEnum>(string token, string protoPrefix) where TEnum : struct, Enum
    {
        // Proto enums generate as PascalCase without the prefix, e.g. ORDER_SIDE_BUY → Buy.
        if (Enum.TryParse<TEnum>(token, ignoreCase: true, out var value) && !value.Equals(default(TEnum)))
            return value;

        var valid = string.Join("|", Enum.GetNames<TEnum>().Where(n => !n.EndsWith("Unspecified")).Select(n => n.ToLowerInvariant()));
        throw new CommandException($"Invalid {protoPrefix.ToLowerInvariant()} '{token}' — expected one of: {valid}.");
    }
}
