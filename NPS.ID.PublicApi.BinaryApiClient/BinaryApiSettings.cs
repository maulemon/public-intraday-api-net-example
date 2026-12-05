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

    /// <summary>File-based control API used by agents / scripts to drive the client.</summary>
    public ControlSettings Control { get; set; } = new();

    /// <summary>Unattended long-run protections (auto print off, disk watchdog, periodic checks snapshot).</summary>
    public GuardSettings Guards { get; set; } = new();

    /// <summary>Optional market-data-only STOMP (legacy PMD) connection, recorded side by side with BPMD.</summary>
    public StompSettings Stomp { get; set; } = new();

    /// <summary>Global reconnect back-off settings (R-32); <c>Pmd</c>, <c>Trading</c> and <c>Stomp</c> can override key by key.</summary>
    public ReconnectSettings Reconnect { get; set; } = new();

    /// <summary>Silence check: records when an open socket receives nothing for too long (R-33).</summary>
    public SilenceSettings Silence { get; set; } = new();
}

/// <summary>Silence check (R-33): no inbound message of any kind (data, heartbeat, error, SockJS <c>h</c>) for too long.</summary>
public class SilenceSettings
{
    /// <summary>Record <c>check.silence</c> events. Record-only: it does not change what the client sends.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>PMD, PMD2, TRD: threshold = Multiplier × the <c>heartbeat_interval_ms</c> of the <c>connected</c> frame (30000 if 0 or missing).</summary>
    public double Multiplier { get; set; } = 2.0;

    /// <summary>STOMP threshold (the server's heart-beat is 0,0; SockJS <c>h</c> frames, about every 25 s, count as frames).</summary>
    public int StompSilenceMs { get; set; } = 60000;

    /// <summary>When true a detected silence aborts the socket and reconnects through the normal back-off (<c>reason: silence</c>).</summary>
    public bool Reconnect { get; set; }
}

/// <summary>
/// Reconnect back-off (R-32). Every key is optional; an unset key falls back to the global section
/// (<c>BinaryApi:Reconnect</c>) and then to the value the client always used (1 s doubling to 30 s, never give up).
/// </summary>
public class ReconnectSettings
{
    /// <summary>First back-off delay (default 1000).</summary>
    public int? InitialDelayMs { get; set; }

    /// <summary>Cap for the doubling (default 30000).</summary>
    public int? MaxDelayMs { get; set; }

    /// <summary>A connection that stayed open at least this long resets the delay and the attempt counter (default 60000).</summary>
    public int? ResetAfterMs { get; set; }

    /// <summary>Give up after this many consecutive failed attempts; 0 = never (default).</summary>
    public int? MaxAttempts { get; set; }

    /// <summary>± random percentage applied to each delay, 0-50 (default 0).</summary>
    public int? JitterPercent { get; set; }

    /// <summary>Minimum next delay after a "Login Throttling limit reached" text; 0 = off (default).</summary>
    public int? ThrottledDelayMs { get; set; }

    /// <summary>Minimum next delay after a "can login only once" text; 0 = off (default).</summary>
    public int? LoginOnceDelayMs { get; set; }

    /// <summary>Login counter warning threshold, last 20 s (global only; default 8). Record-only.</summary>
    public int? LoginWarn20s { get; set; }

    /// <summary>Login counter warning threshold, last 20 min (global only; default 18). Record-only.</summary>
    public int? LoginWarn20m { get; set; }
}

public class RecordingSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Root folder for session recordings; relative paths resolve against the working directory.</summary>
    public string Directory { get; set; } = "sessions";

    /// <summary>Number of most recent events kept in memory for <c>events</c> (older ones are read from disk).</summary>
    public int MemoryCapacity { get; set; } = 20000;

    /// <summary>Also store the exact wire bytes of each frame (base64 <c>raw</c> field) — needed for byte-exact replay.</summary>
    public bool IncludeRaw { get; set; } = true;

    /// <summary>
    /// Redacts personal data before it is recorded or returned by the control API: the configuration frame's
    /// <c>companyUsers</c> map becomes a count (and that frame's <c>raw</c> is dropped), and the configured username
    /// is replaced with <c>&lt;username&gt;</c> everywhere.
    /// </summary>
    public bool Redact { get; set; } = true;

    /// <summary>Starts a new file segment (<c>pmd-0002.ndjson</c> …) every N minutes; 0 = one file per connection.</summary>
    public int RotateMinutes { get; set; } = 60;

    /// <summary>Gzips closed segments (<c>pmd-0001.ndjson.gz</c>). The client and the bundled tools read them transparently.</summary>
    public bool CompressClosedSegments { get; set; }

    /// <summary>
    /// For incoming snapshot/delta payloads with <c>isSnapshot=false</c>, write only <c>raw</c> on disk and omit the
    /// <c>frame</c> JSON (it can be rebuilt from <c>raw</c> and <c>schema/schema.pb</c>). Memory keeps the full event.
    /// </summary>
    public bool CompactDeltas { get; set; }

    /// <summary>Every N lines per file, the seq → file offset is indexed for disk reads.</summary>
    public int IndexInterval { get; set; } = 1000;
}

public class GuardSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Turns console printing off when PMD exceeds this many frames/s (1-min average). 0 = never.</summary>
    public int AutoPrintOffFramesPerSecond { get; set; } = 50;

    /// <summary>Below this free space on the recording drive a <c>guard.disk-low</c> event is written (once per hour).</summary>
    public long MinFreeDiskMb { get; set; } = 5120;

    /// <summary>Below this free space <c>raw</c> recording is switched off to slow growth (<c>guard.disk-critical</c>).</summary>
    public long CriticalFreeDiskMb { get; set; } = 1024;

    /// <summary>Writes a <c>checks.snapshot</c> ctl event with all check counters every N minutes. 0 = never.</summary>
    public int ChecksSnapshotMinutes { get; set; } = 60;
}

public class StompSettings
{
    /// <summary>Connect at startup. Otherwise use <c>conn stomp open</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>SockJS base URL, e.g. wss://intraday-pmd-api-ws-nordpool.test.nordpoolgroup.com/user (ws:// also allowed).</summary>
    public string Host { get; set; } = "wss://intraday-pmd-api-ws-nordpool.test.nordpoolgroup.com/user";

    /// <summary>API version used in destinations (<c>/user/&lt;user&gt;/v1/…</c>).</summary>
    public string Version { get; set; } = "v1";

    /// <summary>Client heartbeat interval announced in CONNECT and sent while connected.</summary>
    public int HeartbeatOutgoingMs { get; set; } = 10000;

    /// <summary>Optional separate token endpoint for STOMP; empty = the BinaryApi SsoUrl.</summary>
    public string SsoUrl { get; set; } = "";

    /// <summary>After a reconnect, subscribe to the topics the operator had subscribed to (R-31). Off by default.</summary>
    public bool AutoResubscribe { get; set; }

    /// <summary>Reconnect back-off override for STOMP (R-32).</summary>
    public ReconnectSettings Reconnect { get; set; } = new();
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
    /// <summary>Open the second PMD connection (PMD2, same user) at startup. Otherwise use <c>conn pmd2 open</c>.</summary>
    public bool SecondConnection { get; set; }

    /// <summary>
    /// After a reconnect, send the subscriptions the operator had made on that connection again (PMD and PMD2, each with
    /// its own set; R-31). Off by default: the client then sends nothing after a reconnect. Runtime: <c>conn &lt;c&gt; resub on|off</c>.
    /// </summary>
    public bool AutoResubscribe { get; set; }

    /// <summary>Reconnect back-off override for PMD and PMD2 (R-32).</summary>
    public ReconnectSettings Reconnect { get; set; } = new();

    /// <summary>WebSocket URL template with a {0} placeholder for the session id, e.g. wss://host/api/v2/{0}</summary>
    public string Host { get; set; } = "";

    /// <summary>Print market data frames to the console (they are always recorded). Toggle at runtime with 'print'.</summary>
    public bool PrintFrames { get; set; } = true;

    /// <summary>
    /// Fixed TCP receive buffer (<c>SO_RCVBUF</c>) for PMD and PMD2 sockets, set before connecting; 0 = OS default
    /// (auto-tuning). A small value lets a slow consumer fill the server's send queue. Change at runtime with
    /// <c>conn &lt;c&gt; rcvbuf &lt;bytes&gt;</c> (effective from the next connection).
    /// </summary>
    public int ReceiveBufferBytes { get; set; }

    /// <summary>Offer permessage-deflate on PMD and PMD2 (spec recommendation). Runtime: <c>conn &lt;c&gt; deflate on|off</c>.</summary>
    public bool Deflate { get; set; } = true;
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

    /// <summary>Reconnect back-off override for TRD (R-32).</summary>
    public ReconnectSettings Reconnect { get; set; } = new();
}
