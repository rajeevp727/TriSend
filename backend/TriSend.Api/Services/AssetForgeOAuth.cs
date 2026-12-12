using System.Security.Cryptography;
using System.Text;

namespace TriSend.Api.Services;

internal static class AssetForgeOAuth
{
    internal const string AppId = "assetforge";
    internal const string Buyer = "AssetForgeBuyer";
    internal const string Seller = "AssetForgeSeller";
    internal const string InternalEmailSuffix = "@assetforge-identity.invalid";

    internal static bool IsApp(string? appId) =>
        string.Equals(appId, AppId, StringComparison.OrdinalIgnoreCase);

    internal static bool IsInternalEmail(string? email) =>
        email?.Trim().EndsWith(InternalEmailSuffix, StringComparison.OrdinalIgnoreCase) == true;

    internal static void ValidateStart(string appId, string role, string redirectUri,
        string? state, string? challenge, IReadOnlyCollection<string> registered)
    {
        if (appId != AppId || role != Buyer)
            throw new AuthException("invalid_role", "Public AssetForge sign-in can only request the Buyer role.", 400);
        if (!registered.Contains(redirectUri, StringComparer.Ordinal) ||
            !Uri.TryCreate(redirectUri, UriKind.Absolute, out var callback) ||
            callback.Scheme != Uri.UriSchemeHttps || !callback.IsDefaultPort ||
            callback.HostNameType != UriHostNameType.Dns || callback.IsLoopback ||
            callback.AbsolutePath != "/api/auth/callback" || callback.UserInfo.Length != 0 ||
            callback.Query.Length != 0 || callback.Fragment.Length != 0)
            throw new AuthException("invalid_redirect_uri", "The AssetForge callback URI is not registered.", 400);
        if (!ValidNonce(state) || !ValidNonce(challenge))
            throw new AuthException("invalid_app_binding", "AssetForge requires app state and an S256 challenge.", 400);
    }

    internal static void ValidateExchange(string ticketApp, string? ticketState, string? ticketChallenge,
        string? appId, string? state, string? verifier, bool replaceOldest)
    {
        if (!IsApp(ticketApp))
        {
            if (IsApp(appId) || state is not null || verifier is not null ||
                (appId is not null && !string.Equals(appId, ticketApp, StringComparison.Ordinal)))
                throw InvalidTicket();
            return;
        }
        if (ticketApp != AppId || appId != AppId || replaceOldest ||
            !ValidNonce(ticketState) || !ValidNonce(ticketChallenge) ||
            !ValidNonce(state) || !ValidNonce(verifier) ||
            !FixedEquals(ticketState!, state!) ||
            !FixedEquals(ticketChallenge!, Challenge(verifier!)))
            throw InvalidTicket();
    }

    internal static string ResolveStoredRole(string? role) =>
        role is Buyer or Seller ? role :
        throw new AuthException("invalid_role", "This AssetForge account does not have an eligible role.", 403);

    internal static string Challenge(string verifier) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool ValidNonce(string? value) =>
        value?.Length == 43 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool FixedEquals(string expected, string supplied) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(supplied));

    private static AuthException InvalidTicket() =>
        new("invalid_code", "The authentication code is invalid or expired.", 400);
}
