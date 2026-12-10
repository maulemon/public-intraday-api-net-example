using System.Text.Json.Serialization;

namespace NPS.ID.PublicApi.BinaryApiClient.Cli;

/// <summary>
/// Collects console lines and outgoing frames produced while one command executes, so that a caller
/// (e.g. the HTTP control API) can return them. Flows with the async context via <see cref="AsyncLocal{T}"/>,
/// so frames received on the connections' receive loops are not captured.
/// </summary>
public sealed class CommandCapture : IDisposable
{
    private static readonly AsyncLocal<CommandCapture?> CurrentCapture = new();

    private readonly CommandCapture? _previous;
    private readonly List<string> _lines = [];
    private readonly List<SentFrame> _sent = [];

    public static CommandCapture? Current => CurrentCapture.Value;

    public CommandCapture()
    {
        _previous = CurrentCapture.Value;
        CurrentCapture.Value = this;
    }

    /// <summary>Set by a command that did part of its job without failing (<c>stomp sub</c> with an unsent topic). Internal: never in a reply (P4 startup runs read it).</summary>
    public bool Incomplete { get; set; }

    public IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToList(); } }
    public IReadOnlyList<SentFrame> Sent { get { lock (_sent) return _sent.ToList(); } }

    public void AddLine(string line) { lock (_lines) _lines.Add(line); }
    public void AddSent(SentFrame frame) { lock (_sent) _sent.Add(frame); }

    /// <summary>Adds an order id the last sent TRD request acts on without carrying it (the <c>cross</c> target).</summary>
    public void AddTargetOrderId(long orderId)
    {
        lock (_sent)
        {
            var i = _sent.FindLastIndex(f => f.Conn == "TRD" && f.Type == "trading_request");
            if (i >= 0) _sent[i] = _sent[i] with { OrderIds = [.. _sent[i].OrderIds ?? [], orderId] };
        }
    }

    public void Dispose() => CurrentCapture.Value = _previous;
}

/// <summary>
/// Summary of a frame sent while a command executed. <c>ClientOrderIds</c> / <c>OrderIds</c> (TRD requests that carry
/// any; a client order id of <c>""</c> stays <c>""</c>) and <c>SentAt</c> (the recorded event's <c>ts</c>, UTC ISO-8601)
/// are omitted from the JSON when null, so replies of non-trading commands are unchanged.
/// </summary>
public sealed record SentFrame(long Seq, string Conn, string Type, string? RequestId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ClientOrderIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<long>? OrderIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SentAt = null);
