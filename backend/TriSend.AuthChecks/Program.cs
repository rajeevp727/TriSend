using System.Net;
using TriSend.Api.Services;

const string ValidProfile = """{"id":123,"login":"example","email":"never-trust-profile@example.test"}""";
const string ValidEmails = """[{"email":"Verified@example.test","primary":true,"verified":true}]""";

using (var client = new HttpClient(new FakeGitHub(ValidProfile, ValidEmails)))
{
    var result = await GitHubOAuthProfile.ReadAsync(client, "test-token", CancellationToken.None);
    if (result.Subject != "123" || result.VerifiedEmail != "verified@example.test" || result.Name != "example")
        throw new Exception("Expected immutable GitHub ID and verified primary email.");
}

await Reject(ValidProfile, """[{"email":"a@example.test","primary":true,"verified":false}]""", "oauth_email_required");
await Reject(ValidProfile, """[{"email":"a@example.test","primary":false,"verified":true}]""", "oauth_email_required");
await Reject(ValidProfile, """[{"email":"a@example.test","primary":true,"verified":true},{"email":"b@example.test","primary":true,"verified":true}]""", "oauth_email_required");
await Reject("""{"login":"example"}""", ValidEmails, "oauth_profile_invalid");
await Reject(ValidProfile, "{", "oauth_profile_invalid");
await Reject(ValidProfile, ValidEmails, "oauth_profile_failed", HttpStatusCode.Unauthorized);
Console.WriteLine("7 GitHub OAuth profile checks passed.");

var callback = new Uri("https://auth.example.test/auth/github/callback");
var authorization = GitHubOAuthCode.CreateAuthorizationUri("test-id", callback, "state&value", "test-challenge");
if (authorization.Host != "github.com" || authorization.AbsolutePath != "/login/oauth/authorize" ||
    !authorization.Query.Contains("state=state%26value") || !authorization.Query.Contains("scope=user%3Aemail") ||
    !authorization.Query.Contains("code_challenge_method=S256"))
    throw new Exception("Expected GitHub endpoint, narrow scope, and escaped state with S256.");

try
{
    GitHubOAuthCode.CreateAuthorizationUri("test-id", new Uri("http://auth.example.test/auth/github/callback"), "state", "test-challenge");
    throw new Exception("HTTP callback must be rejected.");
}
catch (ArgumentException) { }

using (var client = new HttpClient(new FakeExchange("""{"access_token":"sample-token","token_type":"bearer"}""")))
{
    var result = await GitHubOAuthCode.ExchangeAsync(client, "test-id", "test-secret", callback, "test-code", "test-verifier", CancellationToken.None);
    if (result != "sample-token") throw new Exception("Valid exchange was not accepted.");
}

foreach (var result in new[] { """{"error":"bad_verification_code"}""", """{"access_token":"value","token_type":"other"}""", "not-json" })
{
    using var client = new HttpClient(new FakeExchange(result));
    try
    {
        await GitHubOAuthCode.ExchangeAsync(client, "test-id", "test-secret", callback, "test-code", "test-verifier", CancellationToken.None);
        throw new Exception("Invalid provider response was accepted.");
    }
    catch (AuthException error) when (error.Code == "oauth_token_exchange_failed") { }
}
Console.WriteLine("6 GitHub OAuth code and PKCE checks passed.");

static async Task Reject(string profile, string emails, string errorCode, HttpStatusCode status = HttpStatusCode.OK)
{
    using var client = new HttpClient(new FakeGitHub(profile, emails, status));
    try { await GitHubOAuthProfile.ReadAsync(client, "test-token", CancellationToken.None); }
    catch (AuthException e) when (e.Code == errorCode) { return; }
    throw new Exception($"Expected {errorCode}.");
}

sealed class FakeGitHub(string profile, string emails, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.Host != "api.github.com" || request.Headers.Authorization?.Parameter != "test-token")
            throw new Exception("Unexpected provider request.");
        return Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(request.RequestUri.AbsolutePath switch
            {
                "/user" => profile,
                "/user/emails" => emails,
                _ => throw new Exception("Unexpected provider route.")
            })
        });
    }
}


sealed class FakeExchange(string message) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = await (request.Content?.ReadAsStringAsync(ct) ?? Task.FromResult(""));
        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://github.com/login/oauth/access_token" ||
            !form.Contains("code_verifier=test-verifier") || !form.Contains("client_secret=test-secret") ||
            !form.Contains("redirect_uri=https%3A%2F%2Fauth.example.test%2Fauth%2Fgithub%2Fcallback"))
            throw new Exception("Expected server-side token exchange with the original callback and verifier.");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(message) };
    }
}
