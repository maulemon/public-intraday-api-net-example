namespace NPS.ID.PublicApi.BinaryApiClient;

public class BinaryApiSettings
{
    /// <summary>Public market data (PMD) endpoint settings.</summary>
    public PmdSettings Pmd { get; set; } = new();

    /// <summary>Trading endpoint settings.</summary>
    public TradingSettings Trading { get; set; } = new();

    /// <summary>Which Nord Pool environment this run is for: <c>MemberTest</c> (default) or <c>Production</c>. Production refuses trading.</summary>
    public string Environment { get; set; } = "MemberTest";

    /// <summary>
    /// The startup rules, pure so tests can call them. Returns every violated rule (empty = valid):
    /// required hosts and credentials, a known <see cref="Environment"/>, and no trading in Production.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Pmd.Host))
            errors.Add("BinaryApi:Pmd:Host must be set in appsettings.json");
        if (Trading.Enabled && string.IsNullOrWhiteSpace(Trading.Host))
            errors.Add("BinaryApi:Trading:Host must be set in appsettings.json");
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
            errors.Add("BinaryApi:Username and BinaryApi:Password must be set in appsettings.json or appsettings.local.json");
        if (string.IsNullOrWhiteSpace(Stomp.Username) != string.IsNullOrWhiteSpace(Stomp.Password))
            errors.Add("BinaryApi:Stomp:Username and BinaryApi:Stomp:Password must be set together (or both empty = the main user)");
        var production = string.Equals(Environment, "Production", StringComparison.OrdinalIgnoreCase);
        if (!production && !string.Equals(Environment, "MemberTest", StringComparison.OrdinalIgnoreCase))
            errors.Add($"BinaryApi:Environment must be MemberTest or Production, not '{Environment}'");
        if (production && Trading.Enabled)
            errors.Add("Trading must be disabled in Production (set BinaryApi:Trading:Enabled=false)");
        var up = Recording.Upload;
        if (up.Enabled)
        {
            if (Recording.CompressClosedSegments)
                errors.Add("BinaryApi:Recording:Upload:Enabled cannot be combined with Recording:CompressClosedSegments (the uploader reads the plain .ndjson files)");
            if (string.IsNullOrWhiteSpace(up.AccountUrl))
                errors.Add("BinaryApi:Recording:Upload:AccountUrl must be set when Upload:Enabled is true");
            if (string.IsNullOrWhiteSpace(up.Prefix))
                errors.Add("BinaryApi:Recording:Upload:Prefix must be set when Upload:Enabled is true");
            if (up.IntervalSeconds < 2)
                errors.Add("BinaryApi:Recording:Upload:IntervalSeconds must be at least 2");
        }
        errors.AddRange(Connection.StartupLines.Validate("BinaryApi:Pmd:StartupCommands", Pmd.StartupCommands, stomp: false));
        errors.AddRange(Connection.StartupLines.Validate("BinaryApi:Stomp:StartupCommands", Stomp.StartupCommands, stomp: true));
        return errors;
    }

    /// <summary>The STOMP login name: <c>Stomp:Username</c>, or the main <see cref="Username"/> when that is empty.</summary>
    public string StompUsername => string.IsNullOrWhiteSpace(Stomp.Username) ? Username : Stomp.Username;

    /// <summary>The STOMP password, matching <see cref="StompUsername"/>.</summary>
    public string StompPassword => string.IsNullOrWhiteSpace(Stomp.Username) ? Password : Stomp.Password;

    /// <summary>True when STOMP logs in with its own user (set and different from the main one).</summary>
    public bool StompSeparateUser =>
        !string.IsNullOrWhiteSpace(Stomp.Username) && !string.Equals(Stomp.Username, Username, StringComparison.OrdinalIgnoreCase);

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

    /// <summary>Silent network cut of one flow (<c>conn &lt;c&gt; cut</c>, R-44). Disabled unless <c>Script</c> is set.</summary>
    public BlackholeSettings Blackhole { get; set; } = new();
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

    /// <summary>Copies the session directory to an Azure append blob (off by default).</summary>
    public UploadSettings Upload { get; set; } = new();
}

public class UploadSettings
{
    /// <summary>Off by default: nothing runs and no Azure SDK call is made.</summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds between appends (min 2). Failures back off 2x up to 5 min.</summary>
    public int IntervalSeconds { get; set; } = 10;

    /// <summary>Storage account blob endpoint, e.g. <c>https://&lt;account&gt;.blob.core.windows.net</c>. Credentials: <c>DefaultAzureCredential</c>.</summary>
    public string AccountUrl { get; set; } = "";

    public string Container { get; set; } = "recordings";

    /// <summary>Blob path before <c>session=&lt;name&gt;/</c>, e.g. <c>recordings/env=mt/host=azure</c>. Required when enabled.</summary>
    public string Prefix { get; set; } = "";

    /// <summary>Deletes a rotated segment locally once every byte of it is uploaded (needs <c>RotateMinutes</c> &gt; 0).</summary>
    public bool DeleteLocalAfterUpload { get; set; }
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

    /// <summary>
    /// STOMP's own user (login and <c>/user/&lt;user&gt;/…</c> topics). Empty = the main <c>BinaryApi:Username</c>.
    /// Set together with <see cref="Password"/>. Never written to <c>session.json</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Username { get; set; } = "";

    /// <summary>Password of <see cref="Username"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string Password { get; set; } = "";

    /// <summary>Optional separate token endpoint for STOMP; empty = the BinaryApi SsoUrl.</summary>
    public string SsoUrl { get; set; } = "";

    /// <summary>After a reconnect, subscribe to the topics the operator had subscribed to (R-31). Off by default.</summary>
    public bool AutoResubscribe { get; set; }

    /// <summary>
    /// Console lines (<c>stomp sub …</c> only) run on the first <c>CONNECTED</c> this process sees, again on the next one
    /// until a run has every line ok, never after that (<see cref="AutoResubscribe"/> covers later reconnects). Empty = none.
    /// </summary>
    public string[] StartupCommands { get; set; } = [];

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

    /// <summary>
    /// Console lines (<c>csub dasub lvsub tsub pssub h2hsub atcsub</c> only) run on the first <c>connected</c> frame of PMD
    /// this process sees, again on the next one until a run has every line ok, never after that. Not PMD2. Empty = none.
    /// </summary>
    public string[] StartupCommands { get; set; } = [];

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

    /// <summary>
    /// Appends <c>abortExisting=true</c> to PMD (and PMD2) reconnect URLs, like <c>Trading:AbortExisting</c> (R-54).
    /// Not documented by Nord Pool for BPMD. Default false. Runtime: <c>conn &lt;c&gt; abortexisting on|off|once</c>.
    /// </summary>
    public bool AbortExisting { get; set; }
}

public class TradingSettings
{
    /// <summary>
    /// False = no TRD connection and no order guard; trading commands are refused with "Trading is disabled".
    /// <c>Trading:Host</c> is then not required. Must be false when <c>Environment</c> is <c>Production</c>.
    /// </summary>
    public bool Enabled { get; set; } = true;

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

    /// <summary>Order guard for unattended trading (R-42). Off by default: <c>order</c>/<c>modify</c> behave as before.</summary>
    public TradingGuardSettings Guard { get; set; } = new();
}

/// <summary>
/// Order guard (R-42): every <c>order</c> and <c>modify</c> is checked before it is sent; refused commands fail.
/// Prices and quantities are in the API's units (prices in cents of the area currency). Lists have no default items:
/// configuration binding appends array items to an existing list.
/// </summary>
public class TradingGuardSettings
{
    /// <summary>Off = no checks, no cleanup, no trip (the client behaves as before).</summary>
    public bool Enabled { get; set; }

    /// <summary>Refuse every order when the Trading host does not contain <c>.test.</c>.</summary>
    public bool RequireTestHost { get; set; } = true;

    /// <summary>Allow the per-command <c>force</c> flag, which bypasses every rule except <c>tripped</c> and <c>test-host</c> (the test-host check then runs even when <see cref="RequireTestHost"/> is false). Default false.</summary>
    public bool AllowForce { get; set; }

    /// <summary>Allow <c>foreign=yes</c> on <c>deac</c> / <c>modify</c> of an order this process did not enter. The test host is then checked even when <see cref="RequireTestHost"/> is false, and the target's portfolio must be in <see cref="Portfolios"/>. Default false.</summary>
    public bool AllowForeign { get; set; }

    /// <summary>Allowed (market, delivery area) pairs, e.g. <c>{"market":"LOCAL","area":33}</c>. Empty = refuse all.</summary>
    public List<GuardMarketArea> Allowed { get; set; } = [];

    /// <summary>Allowed portfolio ids (from local configuration only). Empty = refuse all.</summary>
    public List<string> Portfolios { get; set; } = [];

    /// <summary>Minimum hours from now to the contract's delivery start, per market (<c>LOCAL</c>, <c>XBID</c>). A missing market = 0.</summary>
    public Dictionary<string, double> MinLeadHours { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Maximum quantity per order, in the API's quantity unit.</summary>
    public long MaxQuantity { get; set; }

    /// <summary>Minimum distance from the best opposite price, in percent of that price.</summary>
    public double MinDistancePercent { get; set; } = 20;

    /// <summary>Minimum distance from the best opposite price, in price units; the larger of the two applies.</summary>
    public long MinDistanceAbs { get; set; } = 50;

    /// <summary>Highest buy price when the opposite (sell) side of the book is empty.</summary>
    public long EmptyBookMaxBuy { get; set; }

    /// <summary>Lowest sell price when the opposite (buy) side of the book is empty.</summary>
    public long EmptyBookMinSell { get; set; } = long.MaxValue;

    /// <summary>Allowed time-in-force values (<c>GTD</c>, <c>GFS</c>, <c>IOC</c>, <c>FOK</c>). Empty = refuse all.</summary>
    public List<string> AllowedTif { get; set; } = [];

    /// <summary>Every order must carry an expiry at most this many minutes ahead.</summary>
    public int MaxExpireMinutes { get; set; } = 60;

    /// <summary>Orders entered by this process that are active (or sent and not yet reported) at the same time.</summary>
    public int MaxActiveOrders { get; set; }

    /// <summary>Order entries sent by this process.</summary>
    public int MaxEntriesPerRun { get; set; }

    /// <summary>Modifications sent by this process.</summary>
    public int MaxModifiesPerRun { get; set; }
}

public class GuardMarketArea
{
    /// <summary><c>LOCAL</c> or <c>XBID</c>.</summary>
    public string Market { get; set; } = "";

    public int Area { get; set; }
}

/// <summary>Silent network cut of one TCP flow through <c>tools/blackhole.sh</c> (R-44, Linux only).</summary>
public class BlackholeSettings
{
    /// <summary>Full path of <c>blackhole.sh</c>. Empty = <c>conn &lt;c&gt; cut</c> is disabled.</summary>
    public string Script { get; set; } = "";

    /// <summary>Run the script through <c>sudo -n</c> (the script needs root).</summary>
    public bool Sudo { get; set; } = true;

    /// <summary>Pass <c>--dry-run</c>: the script prints the iptables commands instead of running them (offline tests).</summary>
    public bool DryRun { get; set; }
}
