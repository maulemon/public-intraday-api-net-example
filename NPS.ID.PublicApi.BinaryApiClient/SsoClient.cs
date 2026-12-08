using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

namespace NPS.ID.PublicApi.BinaryApiClient;

/// <summary>Token endpoint response (the access token itself must never be logged).</summary>
public sealed record SsoToken(string AccessToken, string? TokenType, int? ExpiresIn, string? Scope, int HttpStatus);

/// <summary>Non-success response from the token endpoint; keeps status and body for diagnostics.</summary>
public sealed class SsoException(HttpStatusCode status, string body)
    : Exception($"SSO token request failed: {(int)status} {status}: {body}")
{
    public HttpStatusCode Status { get; } = status;
    public string Body { get; } = body;
}

public class SsoClient
{
    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _username;
    private readonly string _password;

    /// <param name="url">Token endpoint; null = <see cref="BinaryApiSettings.SsoUrl"/>.</param>
    /// <param name="username">Login name; null = <see cref="BinaryApiSettings.Username"/>.</param>
    /// <param name="password">Password; used with <paramref name="username"/>.</param>
    public SsoClient(BinaryApiSettings settings, string? url = null, string? username = null, string? password = null)
    {
        _username = username ?? settings.Username;
        _password = password ?? settings.Password;
        _url = string.IsNullOrWhiteSpace(url) ? settings.SsoUrl : url;
        _http = new HttpClient();
        var credentials = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{settings.ClientId}:{settings.ClientSecret}"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<SsoToken> GetToken(CancellationToken ct = default)
    {
        var content = new FormUrlEncodedContent(new List<KeyValuePair<string, string>>
        {
            new("grant_type", "password"),
            new("scope", "intraday_api"),
            new("username", _username),
            new("password", _password)
        });

        using var response = await _http.PostAsync(_url, content, ct);

        if (!response.IsSuccessStatusCode)
            throw new SsoException(response.StatusCode, await response.Content.ReadAsStringAsync(ct));

        var body = await response.Content.ReadFromJsonAsync<SsoResponse>(ct)
            ?? throw new InvalidOperationException("Empty SSO response.");
        return new SsoToken(body.AccessToken, body.TokenType, body.ExpiresIn, body.Scope, (int)response.StatusCode);
    }

    private sealed class SsoResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("token_type")] public string? TokenType { get; set; }
        [JsonPropertyName("expires_in")] public int? ExpiresIn { get; set; }
        [JsonPropertyName("scope")] public string? Scope { get; set; }
    }
}
