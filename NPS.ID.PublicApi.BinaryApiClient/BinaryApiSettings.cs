namespace NPS.ID.PublicApi.BinaryApiClient;

public class BinaryApiSettings
{
    /// <summary>Public market data (PMD) endpoint settings.</summary>
    public PmdSettings Pmd { get; set; } = new();

    /// <summary>Trading endpoint settings.</summary>
    public TradingSettings Trading { get; set; } = new();

    /// <summary>SSO token endpoint URL.</summary>
    public string SsoUrl { get; set; } = "";

    /// <summary>Username for SSO authentication.</summary>
    public string Username { get; set; } = "";

    /// <summary>Password for SSO authentication.</summary>
    public string Password { get; set; } = "";

    /// <summary>OAuth client ID for Basic auth header.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>OAuth client secret for Basic auth header.</summary>
    public string ClientSecret { get; set; } = "";

    /// <summary>Persistence of sent/received frames and console output.</summary>
    public RecordingSettings Recording { get; set; } = new();

    /// <summary>Local HTTP control API used by agents / scripts to drive the client.</summary>
    public ControlSettings Control { get; set; } = new();
}

public class RecordingSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Root folder for session recordings; relative paths resolve against the working directory.</summary>
    public string Directory { get; set; } = "sessions";

    /// <summary>Number of most recent frames kept in memory for the <c>/events</c> endpoint.</summary>
    public int MemoryCapacity { get; set; } = 5000;

    /// <summary>Also store the exact wire bytes of each frame (base64 <c>raw</c> field) — needed for byte-exact replay.</summary>
    public bool IncludeRaw { get; set; } = true;
}

public class ControlSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Folder watched for <c>requests/*.json</c>; responses go to <c>responses/</c>. Relative paths resolve against the
    /// working directory. The BINARY_API_CONTROL_DIR environment variable overrides it.
    /// </summary>
    public string Directory { get; set; } = "control";

    /// <summary>How often the requests folder is scanned.</summary>
    public int PollIntervalMs { get; set; } = 200;
}

public class PmdSettings
{
    /// <summary>WebSocket URL template with a {0} placeholder for the session id, e.g. wss://host/api/v2/{0}</summary>
    public string Host { get; set; } = "";

    /// <summary>Print market data frames to the console (they are always recorded). Toggle at runtime with 'print'.</summary>
    public bool PrintFrames { get; set; } = true;
}

public class TradingSettings
{
    /// <summary>WebSocket URL template with a {0} placeholder for the session id, e.g. wss://host/api/v2/{0}</summary>
    public string Host { get; set; } = "";

    /// <summary>
    /// Appends <c>?autoHibe=true</c> to the connection URL: orders are automatically deactivated
    /// if client heartbeats stop for 10 s or the connection is lost without a graceful close.
    /// When enabled the client MUST send a Heartbeat frame every second — this client does so automatically.
    /// </summary>
    public bool AutoHibe { get; set; }

    /// <summary>
    /// Appends <c>abortExisting=true</c> on reconnect attempts, asking the server to abort a stale
    /// previous session instead of rejecting the new connection.
    /// </summary>
    public bool AbortExisting { get; set; }
}
