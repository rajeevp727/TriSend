using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TriSend.Api.Services;

// Provider-specific client. It does not create or link TriSend identities.
internal static class GitHubOAuthProfile
{
    public static async Task<Identity> ReadAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        using var profile = await ReadJsonAsync(client, "https://api.github.com/user", accessToken, ct);
        using var emails = await ReadJsonAsync(client, "https://api.github.com/user/emails", accessToken, ct);

        var root = profile.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
            !id.TryGetInt64(out var subject) || subject <= 0)
            throw new AuthException("oauth_profile_invalid", "GitHub did not return a valid user identity.", 502);

        if (emails.RootElement.ValueKind != JsonValueKind.Array)
            throw new AuthException("oauth_profile_invalid", "GitHub returned an invalid email response.", 502);

        var primary = emails.RootElement.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("verified", out var verified) && verified.ValueKind == JsonValueKind.True &&
                item.TryGetProperty("primary", out var isPrimary) && isPrimary.ValueKind == JsonValueKind.True)
            .Select(item => ReadString(item, "email")?.Trim().ToLowerInvariant())
            .ToArray();
        if (primary.Length != 1 || string.IsNullOrWhiteSpace(primary[0]) || primary[0]!.Length > 320)
            throw new AuthException("oauth_email_required", "GitHub must provide one verified primary email address.", 400);

        return new Identity(subject.ToString(CultureInfo.InvariantCulture), primary[0]!,
            ReadString(root, "name") ?? ReadString(root, "login"));
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpClient client, string url, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("TriSend-OAuth/1.0");
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new AuthException("oauth_profile_failed", "Unable to retrieve the GitHub OAuth profile.", 502);

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new AuthException("oauth_profile_invalid", "GitHub returned invalid profile data.", 502);
        }
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;

    public sealed record Identity(string Subject, string VerifiedEmail, string? Name);
}
