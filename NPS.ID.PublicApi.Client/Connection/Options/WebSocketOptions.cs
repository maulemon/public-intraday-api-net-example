namespace NPS.ID.PublicApi.Client.Connection.Options;

public record WebSocketOptions
{
    /// <summary>When false the worker does not open this connection and skips its subscriptions.</summary>
    public bool Enabled { get; set; } = true;
    public int SslPort { get; set; } = 443;
    /// <summary>When false, connects with plain ws:// (local fake servers only). The port still comes from SslPort.</summary>
    public bool UseTls { get; set; } = true;
    public string Host { get; set; }
    public string Uri { get; set; } = "/user";
    public int HeartbeatOutgoingInterval { get; set; } = 1000;
    public bool EnablePermessageDeflate { get; set; } = false;
}