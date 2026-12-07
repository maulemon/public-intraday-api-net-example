using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NPS.ID.PublicApi.Client.Connection.Enums;
using NPS.ID.PublicApi.Client.Security.Options;

namespace NPS.ID.PublicApi.Client.Recording;

/// <summary>
/// Process-wide recorder. One NDJSON file per connection (<c>stomp-trading.ndjson</c>, <c>stomp-md.ndjson</c>) in
/// <c>&lt;Directory&gt;/&lt;yyyyMMdd-HHmmssZ&gt;/</c>, plus <c>session.json</c>. Every line is flushed when written.
/// Tokens and the password are never written. With <see cref="RecordingOptions.Redact"/> the username, other users'
/// ids and free text, and company users are replaced too.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private const string TokenPlaceholder = "<token>";
    private const string UsernamePlaceholder = "<username>";
    private const string CompanyUserPlaceholder = "<company-user>";
    private const string RedactedPlaceholder = "<redacted>";

    private static readonly string[] TokenPropertyNames =
        ["newToken", "oldToken", "token", "access_token", "accessToken", "refreshToken"];
    private static readonly string[] TokenHeaderNames = ["X-AUTH-TOKEN", "Authorization"];

    private readonly RecordingOptions _options;
    private readonly string _userName;
    private readonly ILogger<SessionRecorder> _logger;

    private readonly ConcurrentDictionary<string, byte> _secrets = new();
    private readonly ConcurrentDictionary<string, byte> _ownIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<WebSocketClientTarget, ConnectionRecorder> _connections = new();

    private long _seq;
    private string _directory;

    public SessionRecorder(IOptions<RecordingOptions> options, IOptions<CredentialsOptions> credentials,
        ILogger<SessionRecorder> logger)
    {
        _options = options.Value;
        _userName = credentials.Value.UserName;
        _logger = logger;
        if (!string.IsNullOrEmpty(credentials.Value.Password))
        {
            _secrets[credentials.Value.Password] = 0;
        }
    }

    public bool Enabled => _options.Enabled;
    public string SessionDirectory => _directory;

    /// <summary>Creates the run folder and writes session.json. Call once, before connecting.</summary>
    public void Start(JsonObject sessionInfo)
    {
        if (!_options.Enabled || _directory is not null)
        {
            return;
        }

        var parent = Path.GetFullPath(string.IsNullOrWhiteSpace(_options.Directory) ? "recordings" : _options.Directory);
        _directory = Path.Combine(parent, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss'Z'"));
        Directory.CreateDirectory(_directory);

        var info = new JsonObject
        {
            ["startTimeUtc"] = Timestamp(),
            ["toolVersion"] = Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
            ["redact"] = _options.Redact,
        };
        foreach (var (key, value) in sessionInfo)
        {
            info[key] = value?.DeepClone();
        }

        File.WriteAllText(Path.Combine(_directory, "session.json"), Sanitize(info.ToJsonString(IndentedOptions)));
        _logger.LogInformation("Recording to {Directory}", _directory);
    }

    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly JsonSerializerOptions LineOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public ConnectionRecorder ForConnection(WebSocketClientTarget target)
    {
        return _connections.GetOrAdd(target, t => new ConnectionRecorder(this, t,
            t == WebSocketClientTarget.TRADING ? "stomp-trading.ndjson" : "stomp-md.ndjson"));
    }

    /// <summary>Registers a secret (token) that must never appear in the recording.</summary>
    public void AddSecret(string secret)
    {
        if (!string.IsNullOrEmpty(secret))
        {
            _secrets[secret] = 0;
        }
    }

    /// <summary>Writes a lifecycle event to every connection file (process-level events such as client.stopping).</summary>
    public void CtlAll(string type, object data = null)
    {
        foreach (var connection in _connections.Values)
        {
            connection.Ctl(type, data);
        }
    }

    internal bool Active => _options.Enabled && _directory is not null;
    internal string FilePath(string name) => Path.Combine(_directory, name);
    internal long NextSeq() => Interlocked.Increment(ref _seq);
    internal static string Timestamp() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    /// <summary>Final text of a line: secrets and, when Redact is on, the username are replaced.</summary>
    internal string Sanitize(string text)
    {
        foreach (var secret in _secrets.Keys)
        {
            foreach (var variant in Variants(secret))
            {
                text = ReplaceAll(text, variant, TokenPlaceholder);
            }
        }

        if (_options.Redact && !string.IsNullOrEmpty(_userName))
        {
            foreach (var variant in Variants(_userName))
            {
                text = ReplaceAll(text, variant, UsernamePlaceholder);
            }
        }

        return text;
    }

    // The value as written raw and as JSON-escaped by the default and by the relaxed encoder
    private static IEnumerable<string> Variants(string value)
    {
        return new[]
        {
            value,
            JsonSerializer.Serialize(value)[1..^1],
            JsonSerializer.Serialize(value, LineOptions)[1..^1]
        }.Distinct();
    }

    private static string ReplaceAll(string text, string value, string replacement)
    {
        return string.IsNullOrEmpty(value) ? text : text.Replace(value, replacement, StringComparison.OrdinalIgnoreCase);
    }

    internal bool IsTokenHeader(string name) =>
        TokenHeaderNames.Any(h => string.Equals(h, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Removes tokens from a body tree and, with Redact on, other users' data. Learns the own user id first.</summary>
    internal void ProcessBody(JsonNode node)
    {
        LearnOwnIds(node);
        RedactNode(node);
    }

    private void LearnOwnIds(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (string.Equals(key, "userUUID", StringComparison.OrdinalIgnoreCase)
                        && value is JsonValue v && v.TryGetValue<string>(out var id) && !string.IsNullOrEmpty(id))
                    {
                        _ownIds[id] = 0;
                    }
                    else if (value is not null)
                    {
                        LearnOwnIds(value);
                    }
                }
                break;
            case JsonArray arr:
                foreach (var item in arr.Where(i => i is not null))
                {
                    LearnOwnIds(item);
                }
                break;
        }
    }

    private bool IsOwn(string id) =>
        string.Equals(id, _userName, StringComparison.OrdinalIgnoreCase) || _ownIds.ContainsKey(id);

    private void RedactNode(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                RedactObject(obj);
                break;
            case JsonArray arr:
                foreach (var item in arr.Where(i => i is not null))
                {
                    RedactNode(item);
                }
                break;
        }
    }

    private void RedactObject(JsonObject obj)
    {
        foreach (var key in obj.Select(p => p.Key).ToList())
        {
            if (obj[key] is JsonValue && TokenPropertyNames.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                obj[key] = TokenPlaceholder;
            }
            else if (_options.Redact && string.Equals(key, "companyUsers", StringComparison.OrdinalIgnoreCase)
                     && obj[key] is JsonArray or JsonObject)
            {
                obj[key] = obj[key] is JsonArray users ? users.Count : ((JsonObject)obj[key]).Count;
            }
            else if (obj[key] is { } child)
            {
                RedactNode(child);
            }
        }

        if (!_options.Redact)
        {
            return;
        }

        var userKey = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, "userId", StringComparison.OrdinalIgnoreCase));
        if (userKey is null || obj[userKey] is not JsonValue userValue || !userValue.TryGetValue<string>(out var userId)
            || IsOwn(userId))
        {
            return;
        }

        // A row of another user: hide who, and the free text.
        obj[userKey] = CompanyUserPlaceholder;
        var textKey = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, "text", StringComparison.OrdinalIgnoreCase));
        if (textKey is not null && obj[textKey] is JsonValue)
        {
            obj[textKey] = RedactedPlaceholder;
        }
    }

    public void Dispose()
    {
        foreach (var connection in _connections.Values)
        {
            connection.Dispose();
        }
    }
}
