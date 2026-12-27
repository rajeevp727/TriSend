using Microsoft.Extensions.Configuration;
using TriSend.Api.Services;

var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Cors:AllowedOrigins:0"] = "http://localhost:5173",
    ["Auth:Applications:sample:Origins:0"] = "https://sample.example.com",
    ["Auth:Applications:other:Origins:0"] = "https://other.example.com",
    ["Auth:EmailOtp:AllowedApps:0"] = "bullioniq",
    ["Auth:AllowedRedirectUris:0"] = "https://legacy.example.com/",
    ["Auth:Applications:sample:DisplayName"] = "Sample App",
    ["Auth:Applications:sample:EmailOtpEnabled"] = "true",
    ["Auth:Applications:sample:DefaultRole"] = "Member",
    ["Auth:Applications:sample:PublicRoles:0"] = "Member",
    ["Auth:Applications:sample:RedirectUris:0"] = "https://sample.example.com/",
    ["Auth:Applications:other:DisplayName"] = "Other App",
    ["Auth:Applications:other:EmailOtpEnabled"] = "true",
    ["Auth:Applications:other:DefaultRole"] = "Customer",
    ["Auth:Applications:other:PublicRoles:0"] = "Customer",
    ["Auth:Applications:other:RedirectUris:0"] = "https://other.example.com/",
    ["Auth:Applications:disabled:EmailOtpEnabled"] = "false"
}).Build();
var passed = 0;
void Check(bool valid) { if (!valid) throw new Exception("Assertion failed."); passed++; }
void Reject(Action callback, string code)
{
    try { callback(); } catch (AuthException ex) when (ex.Code == code) { passed++; return; }
    throw new Exception($"Expected {code}.");
}
var a = AuthApplicationPolicy.ResolveEmailOtp(configuration, "sample");
Check(a.DisplayName == "Sample App" && a.DefaultRole == "Member");
var b = AuthApplicationPolicy.ResolveEmailOtp(configuration, "other");
Check(b.DisplayName == "Other App" && b.DefaultRole == "Customer");
Check(AuthApplicationPolicy.ResolveEmailOtp(configuration, "bullioniq").DefaultRole == "BullionIQ");
Reject(() => AuthApplicationPolicy.ResolveEmailOtp(configuration, "unknown"), "invalid_app");
Reject(() => AuthApplicationPolicy.ResolveEmailOtp(configuration, "disabled"), "invalid_app");
Reject(() => AuthApplicationPolicy.ResolveEmailOtp(configuration, "SAMPLE"), "invalid_app");
AuthApplicationPolicy.ValidateRole(configuration, "sample", "Member"); passed++;
Reject(() => AuthApplicationPolicy.ValidateRole(configuration, "sample", "Customer"), "invalid_role");
Reject(() => AuthApplicationPolicy.ValidateRole(configuration, "sample", "Admin"), "invalid_role");
AuthApplicationPolicy.ValidateRedirect(configuration, "sample", "https://sample.example.com/"); passed++;
Reject(() => AuthApplicationPolicy.ValidateRedirect(configuration, "sample", "https://other.example.com/"), "invalid_redirect_uri");
Reject(() => AuthApplicationPolicy.ValidateRedirect(configuration, "sample", "https://legacy.example.com/"), "invalid_redirect_uri");
AuthApplicationPolicy.ValidateRole(configuration, "legacy", "JobSeeker"); passed++;
AuthApplicationPolicy.ValidateRedirect(configuration, "legacy", "https://legacy.example.com/"); passed++;
var origins = AuthApplicationPolicy.AllowedOrigins(configuration);
Check(origins.ToHashSet().SetEquals(new[] { "http://localhost:5173", "https://other.example.com", "https://sample.example.com" }));
var badOrigin = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:Applications:sample:Origins:0"] = "https://*.example.com" }).Build();
try { AuthApplicationPolicy.AllowedOrigins(badOrigin); throw new Exception("Wildcard origin accepted."); }
catch (InvalidOperationException) { passed++; }
Console.WriteLine($"Auth application policy: {passed} checks passed.");

await GitHubStoreTests.Run();
