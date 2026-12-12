using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TriSend.Api.Services;

const string callback = "https://assetforge-preview.example.test/api/auth/callback";
const string oldCallback = "https://legacy.example.test/after-sign-in";
const string nonce = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
const string verifier = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
const string otherVerifier = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
const string buyer = "AssetForgeBuyer";
const string seller = "AssetForgeSeller";
const string app = "assetforge";
string challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
    .TrimEnd('=').Replace('+', '-').Replace('/', '_');

var dbConnection = Environment.GetEnvironmentVariable("ASSETFORGE_TEST_DB");
var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ConnectionStrings:Postgres"] = dbConnection,
    ["Auth:AssetForge:AllowedRedirectUris:0"] = callback,
    ["Auth:AllowedRedirectUris:0"] = oldCallback,
    ["Auth:AllowedRedirectUris:1"] = callback, // AssetForge exact callback must still be blocked for legacy apps.
    ["Auth:PublicBaseUrl"] = "https://trisend.example.test",
    ["Auth:Google:ClientId"] = "test-google-client",
    ["Auth:Google:ClientSecret"] = "dummy-google-secret",
    ["Auth:Microsoft:ClientId"] = "test-ms-client",
    ["Auth:Microsoft:ClientSecret"] = "dummy-ms-secret",
    ["Auth:Jwt:Audience"] = "local-oauth-tests",
    ["Auth:Jwt:Issuer"] = "local-oauth-test-issuer",
    ["Auth:Jwt:SigningKey"] = new string('t', 64)
}).Build();
var provider = new TestProvider();
var service = new AuthService(config, provider);

Task<string> Start(string providerName = "google", string appId = app, string role = buyer,
    string redirect = callback, string? state = nonce, string? codeChallenge = null) =>
    service.CreateLoginUrlAsync(providerName, appId, role, redirect, default, state, codeChallenge ?? challenge);

await Reject("invalid_role", () => Start(role: seller));
await Reject("invalid_role", () => Start(role: "Admin"));
await Reject("invalid_role", () => Start(appId: "AssetForge"));
await Reject("invalid_redirect_uri", () => Start(redirect: callback + "?other=value"));
await Reject("invalid_redirect_uri", () => Start(redirect: "https://unregistered.example.test/api/auth/callback"));
await Reject("invalid_redirect_uri", () => Start(appId: "legacy", role: "JobSeeker"));
await Reject("invalid_app_binding", () => Start(state: null));
await Reject("invalid_app_binding", () => Start(codeChallenge: "bad"));
await Reject("unsupported_provider", () => Start(providerName: "github"));
await Reject("invalid_app", () => service.LoginWithPasswordAsync("buyer@example.test", "unused", app, false, null, null, default));
await Reject("invalid_app", () => service.RegisterWithPasswordAsync("buyer@example.test", "unused", null, app, "Employer", false, null, null, default));
Console.WriteLine("11 AssetForge and legacy request-boundary checks passed.");

if (string.IsNullOrEmpty(dbConnection))
{
    Console.WriteLine("No ASSETFORGE_TEST_DB specified. Database cases not run.");
    return;
}

var database = new NpgsqlConnectionStringBuilder(dbConnection);
if (database.Host is not ("127.0.0.1" or "localhost") || database.Database != "trisend_auth_checks")
    throw new InvalidOperationException("The integration checks may only use the disposable local trisend_auth_checks database.");
await using var db = new NpgsqlConnection(dbConnection);
await db.OpenAsync();
foreach (var path in Directory.GetFiles("database/migrations", "*.sql").Order())
{
    await using var migration = new NpgsqlCommand(await File.ReadAllTextAsync(path), db);
    await migration.ExecuteNonQueryAsync();
}

var google = await Start();
Check(new Uri(google).Host == "accounts.google.com" && Query(google, "code_challenge_method") == "S256", "Google provider and PKCE");
var googleState = Query(google, "state");
await Reject("invalid_state", () => service.CompleteOAuthAsync("microsoft", "test-code", googleState, default));
var googleReturn = await service.CompleteOAuthAsync("google", "test-code", googleState, default);
Check(googleReturn.StartsWith(callback + "?", StringComparison.Ordinal) && Query(googleReturn, "app_state") == nonce, "AssetForge redirect state");
await Reject("invalid_state", () => service.CompleteOAuthAsync("google", "test-code", googleState, default));
string code = Query(googleReturn, "auth_code");
await Reject("invalid_code", () => service.ExchangeCodeAsync(code, false, null, null, default));
await Reject("invalid_code", () => Exchange(code, "legacy"));
await Reject("invalid_code", () => Exchange(code, nonceOverride: otherVerifier));
await Reject("invalid_code", () => Exchange(code, verifierOverride: otherVerifier));
await Reject("invalid_code", () => Exchange(code, replace: true));

var redemption1 = Redeem(code);
var redemption2 = Redeem(code);
var redemptions = await Task.WhenAll(redemption1, redemption2);
Check(redemptions.Count(result => result is not null) == 1, "Ticket must only be redeemable once");
var googleSession = redemptions.OfType<AuthTokenResponse>().Single();
var googleUser = User(googleSession);
Check(googleUser.GetProperty("role").GetString() == buyer && googleUser.GetProperty("appId").GetString() == app, "Google receives app-scoped buyer role");

var microsoft = await Start(providerName: "microsoft");
Check(new Uri(microsoft).Host == "login.microsoftonline.com", "Microsoft provider");
var msReturn = await service.CompleteOAuthAsync("microsoft", "test-code", Query(microsoft, "state"), default);
var msUser = User(await Exchange(Query(msReturn, "auth_code")));
Check(msUser.GetProperty("id").GetGuid() != googleUser.GetProperty("id").GetGuid(), "Identical email across providers does not link accounts");
Check(msUser.GetProperty("email").GetString() == googleUser.GetProperty("email").GetString(), "Both mock responses carry the same email");

await using (var grant = new NpgsqlCommand("update auth_user_roles set role='AssetForgeSeller' where app_id='assetforge' and user_id=@id", db))
{
    grant.Parameters.AddWithValue("id", googleUser.GetProperty("id").GetGuid());
    await grant.ExecuteNonQueryAsync();
}
provider.GoogleEmail = null;
var followup = await service.CompleteOAuthAsync("google", "test-code", Query(await Start(), "state"), default);
var sellerUser = User(await Exchange(Query(followup, "auth_code")));
Check(sellerUser.GetProperty("id").GetGuid() == googleUser.GetProperty("id").GetGuid(), "Same provider subject retains identity after contact change");
Check(sellerUser.GetProperty("role").GetString() == seller && sellerUser.GetProperty("email").ValueKind == JsonValueKind.Null, "Pre-provisioned seller works with no provider email");

provider.GoogleEmail = "shared@example.test";
var legacy = await service.CreateLoginUrlAsync("google", "legacy", "JobSeeker", oldCallback, default);
var legacyReturn = await service.CompleteOAuthAsync("google", "test-code", Query(legacy, "state"), default);
var legacyCode = Query(legacyReturn, "auth_code");
await Reject("invalid_code", () => Exchange(legacyCode));
var legacyUser = User(await service.ExchangeCodeAsync(legacyCode, false, null, null, default));
Check(legacyUser.GetProperty("id").GetGuid() != googleUser.GetProperty("id").GetGuid(), "Legacy OAuth is separate and remains compatible.");
Console.WriteLine("AssetForge Google, Microsoft, immutable identity, pre-provisioned Seller, proof-of-possession, replay, and legacy OAuth checks passed using disposable PostgreSQL and simulated providers.");

Task<AuthTokenResponse> Exchange(string authCode, string appId = app, string nonceOverride = nonce, string verifierOverride = verifier, bool replace = false)
    => service.ExchangeCodeAsync(authCode, replace, null, null, default, appId, nonceOverride, verifierOverride);
async Task<AuthTokenResponse?> Redeem(string authCode)
{
    try { return await Exchange(authCode); }
    catch (AuthException ex) when (ex.Code == "invalid_code") { return null; }
}
static string Query(string url, string key) => QueryHelpers.ParseQuery(new Uri(url).Query)[key].Single()!;
static JsonElement User(AuthTokenResponse session) => JsonSerializer.SerializeToElement(session.User);
static void Check(bool condition, string check) { if (!condition) throw new Exception(check); }
static async Task Reject(string error, Func<Task> call)
{
    try { await call(); }
    catch (AuthException ex) when (ex.Code == error) { return; }
    throw new Exception($"Expected rejection {error}.");
}

sealed class TestProvider : IHttpClientFactory
{
    private readonly HttpClient _client;
    public string? GoogleEmail { get; set; } = "shared@example.test";

    public TestProvider() => _client = new HttpClient(new Handler(this));

    public HttpClient CreateClient(string name) => _client;

    private sealed class Handler(TestProvider owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string payload;
            if (request.Method == HttpMethod.Post)
            {
                if (request.RequestUri?.Host != "oauth2.googleapis.com" && request.RequestUri?.Host != "login.microsoftonline.com")
                    throw new InvalidOperationException("Wrong provider exchange.");
                string fields = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (!fields.Contains("code_verifier=", StringComparison.Ordinal))
                    throw new InvalidOperationException("Missing provider PKCE verifier.");
                payload = "{\"access_token\":\"dummy-provider-token\"}";
            }
            else
            {
                if (request.Headers.Authorization?.Parameter != "dummy-provider-token")
                    throw new InvalidOperationException("Unexpected provider access token.");
                payload = request.RequestUri?.Host switch
                {
                    "openidconnect.googleapis.com" => JsonSerializer.Serialize(new { sub = "google-1", name = "Test Google", email = owner.GoogleEmail }),
                    "graph.microsoft.com" => JsonSerializer.Serialize(new { sub = "microsoft-1", name = "Test Microsoft", email = "shared@example.test" }),
                    _ => throw new InvalidOperationException("Wrong provider profile endpoint.")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
    }
}
