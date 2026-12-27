using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using TriSend.Api.Data;
using TriSend.Api.Services;

namespace TriSend.Api.Controllers;

// Reuses the existing TriSend JWT/session authority, not a new login API.
// App-specific schemas are explicitly allowlisted; no arbitrary repo operations.
[ApiController]
[Route("auth/account-data")]
public sealed class AccountDataController(IConfiguration config, GitHubAccountStore store) : ControllerBase
{
    const string Frontend = "https://zealous-glacier-0da209200.4.azurestaticapps.net";
    public static (Guid User, Guid Session)? ValidateIdentity(string authorization, IConfiguration configuration)
    {
        if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal) || authorization.Length > 8200) return null;
        var key = configuration["Auth:Jwt:SigningKey"];
        var issuer = configuration["Auth:Jwt:Issuer"];
        var audience = configuration["Auth:Jwt:Audience"];
        if (key is null || key.Length < 32 || string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience)) return null;
        try
        {
            var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(authorization[7..],
                new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidIssuer = issuer, ValidateAudience = true, ValidAudience = audience,
                    ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                    ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true,
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256], ClockSkew = TimeSpan.FromSeconds(30)
                }, out _);
            if (principal.FindFirstValue("app") != "bullioniq" || principal.FindFirstValue("role") != "BullionIQ" ||
                !Guid.TryParseExact(principal.FindFirstValue(JwtRegisteredClaimNames.Sub), "D", out var user) ||
                !Guid.TryParseExact(principal.FindFirstValue("sid"), "D", out var session)) return null;
            return (user, session);
        }
        catch { return null; }
    }
    async Task<bool> Active(Guid user, Guid session, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(PostgresConnectionFactory.GetConnectionString(config));
        await connection.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            select exists(select 1 from auth_sessions where id=@session and user_id=@user
              and app_id='bullioniq' and role='BullionIQ' and revoked_at_utc is null and expires_at_utc > now())
            """, connection) { CommandTimeout = 5 };
        cmd.Parameters.AddWithValue("session", session);
        cmd.Parameters.AddWithValue("user", user);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    IActionResult Reply(int status, string message) => StatusCode(status, new { message });

    [HttpGet]
    [HttpPut]
    [RequestSizeLimit(750_000)]
    public async Task<IActionResult> Account(CancellationToken requestAborted)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        if (Request.Headers.Origin.ToString() != Frontend || Request.QueryString.HasValue)
            return Reply(403, "Origin or request not allowed.");
        var identity = ValidateIdentity(Request.Headers.Authorization.ToString(), config);
        if (identity is null) return Reply(401, "Sign in with TriSend.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        var ct=timeout.Token;
        try
        {
            if (!config.GetValue<bool>("AccountStore:Enabled")) return Reply(503, "Private account storage unavailable.");
            if (!await Active(identity.Value.User, identity.Value.Session, ct)) return Reply(401, "TriSend session expired.");
            if (HttpMethods.IsGet(Request.Method))
            {
                var current = await store.Read(identity.Value.User, ct);
                return Ok(new { revision=current?.Revision, document=current?.Document });
            }
            if (Request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
                return Reply(415, "JSON required.");
            JsonDocument body;
            try { body=await JsonDocument.ParseAsync(Request.Body, new JsonDocumentOptions { MaxDepth=32 }, ct); }
            catch (JsonException) { return Reply(400, "Invalid account JSON."); }
            using var ownedBody=body;
            var root = body.RootElement;
            if (!GitHubAccountStore.Exact(root,"expectedRevision","document")) return Reply(400, "Invalid account write.");
            var revision = root.GetProperty("expectedRevision");
            if (revision.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) return Reply(400, "Invalid account write.");
            // Session state is checked again immediately before the storage write.
            if (!await Active(identity.Value.User, identity.Value.Session, ct)) return Reply(401, "TriSend session expired.");
            var saved = await store.Write(identity.Value.User,revision.GetString(),root.GetProperty("document"),ct);
            return Ok(new { revision=saved.Revision, document=saved.Document });
        }
        catch (GitHubAccountStore.InvalidDocument) { return Reply(400, "Invalid or oversized account JSON. No changes saved."); }
        catch (GitHubAccountStore.Conflict) { return Reply(409, "Account changed on another device. Refresh before retrying."); }
        catch { return Reply(503, "Private storage unavailable or write confirmation uncertain. Refresh before retrying."); }
    }
}
