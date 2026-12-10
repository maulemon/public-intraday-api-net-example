using System.Text.Json;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>
/// Finds the order ids and client order ids inside a TRD frame's protobuf JSON (camelCase names, int64 as strings), for the
/// <c>events clientOrderId=</c> / <c>orderId=</c> filters (R6) and the <c>sent</c> reply fields.
/// <list type="bullet">
/// <item>out: <c>tradingRequest.entry.orders[].clientOrderId</c>; <c>modification.modify.items[].ref</c> and
///   <c>modification.activate|deactivate|delete.refs[]</c> (<c>orderId</c> or <c>clientOrderId</c>).</item>
/// <item>in: <c>tradingAck.acks[]</c>; <c>orderExecutionReport.orderExecutionReports[]</c> (<c>orderId</c>,
///   <c>clientOrderId</c>, <c>previousOrderId</c>, <c>originalOrderId</c>); <c>privateTrade.privateTrades[].legs[]</c>
///   (<c>refOrderId</c>, <c>clientOrderId</c>).</item>
/// </list>
/// An order id of <c>0</c> (the written default of an unset id) is not an id. Client order ids are exact strings, so
/// <c>""</c> is a value like any other: an empty filter value matches only an event that carries <c>""</c>.
/// <para>
/// Shell form to search for the empty client order id: <c>bapi.sh events 'clientOrderId='</c> (or <c>clientOrderId=""</c>
/// in double quotes: the shell removes the quotes, <c>bapi.sh</c> receives <c>clientOrderId=</c> and sends an empty
/// string). In a <c>.scn</c> step write <c>wait-for conn=TRD clientOrderId="" timeout=10</c>.
/// </para>
/// </summary>
public static class TradingIds
{
    /// <summary>Ids found in one frame, in frame order, repeats kept (one per order or ref).</summary>
    public sealed record Ids(IReadOnlyList<string> ClientOrderIds, IReadOnlyList<long> OrderIds);

    public static readonly Ids None = new([], []);

    /// <summary>Ids of a bare frame JSON (the value of an event's <c>frame</c> property).</summary>
    public static Ids Extract(string frameJson)
    {
        using var doc = JsonDocument.Parse(frameJson);
        return Extract(doc.RootElement);
    }

    public static Ids Extract(JsonElement frame)
    {
        var clients = new List<string>();
        var orders = new List<long>();

        void Client(JsonElement e, string name)
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                && v.GetString() is { } s) clients.Add(s);
        }
        void Order(JsonElement e, string name)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return;
            var id = v.ValueKind switch
            {
                JsonValueKind.String when long.TryParse(v.GetString(), out var n) => n,
                JsonValueKind.Number when v.TryGetInt64(out var n) => n,
                _ => 0L,
            };
            if (id != 0) orders.Add(id);
        }
        static IEnumerable<JsonElement> Items(JsonElement e, params string[] path)
        {
            foreach (var p in path)
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return [];
            }
            return e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : [];
        }
        void Ref(JsonElement r) { Order(r, "orderId"); Client(r, "clientOrderId"); }

        foreach (var o in Items(frame, "tradingRequest", "entry", "orders")) Client(o, "clientOrderId");
        foreach (var i in Items(frame, "tradingRequest", "modification", "modify", "items"))
            if (i.ValueKind == JsonValueKind.Object && i.TryGetProperty("ref", out var r)) Ref(r);
        foreach (var op in new[] { "activate", "deactivate", "delete" })
            foreach (var r in Items(frame, "tradingRequest", "modification", op, "refs")) Ref(r);

        foreach (var a in Items(frame, "tradingAck", "acks")) { Order(a, "orderId"); Client(a, "clientOrderId"); }
        foreach (var o in Items(frame, "orderExecutionReport", "orderExecutionReports"))
        {
            Order(o, "orderId"); Client(o, "clientOrderId"); Order(o, "previousOrderId"); Order(o, "originalOrderId");
        }
        foreach (var t in Items(frame, "privateTrade", "privateTrades"))
            if (t.ValueKind == JsonValueKind.Object && t.TryGetProperty("legs", out var legs) && legs.ValueKind == JsonValueKind.Array)
                foreach (var l in legs.EnumerateArray()) { Order(l, "refOrderId"); Client(l, "clientOrderId"); }

        return clients.Count == 0 && orders.Count == 0 ? None : new Ids(clients, orders);
    }

    /// <summary>The <c>orderId=</c> filter value; null when not given.</summary>
    public static long? ParseOrderId(string? text) =>
        text is null ? null : long.TryParse(text, out var n) ? n : throw new ArgumentException($"orderId must be a number, not '{text}'.");

    /// <summary>
    /// True for a TRD event line (<c>conn</c> TRD, with a <c>frame</c>) whose frame carries every given id
    /// (null = not filtered). A compact line (no <c>frame</c>) or a non-TRD event never matches an id filter.
    /// Recordings made before CompactDeltas stopped compacting TRD frames may hold compact TRD lines without
    /// <c>frame</c>, which the id filters cannot match.
    /// </summary>
    public static bool Matches(string conn, string eventJson, string? clientOrderId, long? orderId)
    {
        if (clientOrderId is null && orderId is null) return true;
        if (conn != "TRD") return false;
        try
        {
            using var doc = JsonDocument.Parse(eventJson);
            if (!doc.RootElement.TryGetProperty("frame", out var frame)) return false;
            var ids = Extract(frame);
            return (clientOrderId is null || ids.ClientOrderIds.Contains(clientOrderId))
                && (orderId is null || ids.OrderIds.Contains(orderId.Value));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
