using System.Net.Http.Headers;
using System.Text.Json;

namespace TriSend.Api.Services;

// Server-side PKCE exchange. Only the GitHub profile reader receives this token.
internal static class GitHubOAuthCode
{
    private static readonly Uri AuthorizationEndpoint = new("https://github.com/login/oauth/authorize");
    private static readonly Uri TokenEndpoint = new("https://github.com/login/oauth/access_token");

    public static Uri CreateAuthorizationUri(string clientId, Uri callbackUri, string state, string challenge)
    {
        RequireHttpsCallback(callbackUri);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(state) || string.IsNullOrWhiteSpace(challenge))
            throw new ArgumentException("OAuth client, state, and PKCE challenge must be supplied.");

        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = callbackUri.AbsoluteUri,
            ["scope"] = "user:email",
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256"
        };
        return new UriBuilder(AuthorizationEndpoint)
        {
            Query = string.Join("&", query.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"))
        }.Uri;
    }

    public static async Task<string> ExchangeAsync(HttpClient client, string clientId, string clientSecret,
        Uri callbackUri, string code, string verifier, CancellationToken ct)
    {
        RequireHttpsCallback(callbackUri);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret) ||
            string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(verifier))
            throw new ArgumentException("OAuth credentials, code, and PKCE verifier must be supplied.");

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["redirect_uri"] = callbackUri.AbsoluteUri,
                ["code"] = code,
                ["code_verifier"] = verifier
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw Rejected();

        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) ||
                !root.TryGetProperty("access_token", out var token) || token.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(token.GetString()) ||
                !root.TryGetProperty("token_type", out var type) || type.ValueKind != JsonValueKind.String ||
                !string.Equals(type.GetString(), "bearer", StringComparison.OrdinalIgnoreCase))
                throw Rejected();

            return token.GetString()!;
        }
        catch (JsonException) { throw Rejected(); }
    }

    private static void RequireHttpsCallback(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(uri.AbsolutePath, "/auth/github/callback", StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(uri.Query))
            throw new ArgumentException("An exact HTTPS TriSend GitHub callback URL is required.", nameof(uri));
    }

    private static AuthException Rejected() =>
        new("oauth_token_exchange_failed", "GitHub did not accept the sign-in request.", 502);
}
