namespace TriSend.Api.Services;

/// <summary>Configuration-owned application onboarding; callers cannot assign OTP roles.</summary>
public static class AuthApplicationPolicy
{
    public sealed record EmailOtpApplication(string DisplayName, string DefaultRole);

    private static IConfigurationSection? Find(IConfiguration configuration, string appId)
    {
        if (string.IsNullOrWhiteSpace(appId))
            throw new AuthException("invalid_app", "Application id is required.", 400);
        var section = configuration.GetSection("Auth:Applications").GetChildren()
            .FirstOrDefault(x => string.Equals(x.Key, appId, StringComparison.OrdinalIgnoreCase));
        if (section is not null && !string.Equals(section.Key, appId, StringComparison.Ordinal))
            throw new AuthException("invalid_app", "Application id is not registered.", 400);
        return section;
    }

    public static EmailOtpApplication ResolveEmailOtp(IConfiguration configuration, string appId)
    {
        var app = Find(configuration, appId);
        if (app is null)
        {
            // Preserve the original, explicitly enabled BullionIQ deployment only.
            var legacy = configuration.GetSection("Auth:EmailOtp:AllowedApps").Get<string[]>() ?? [];
            if (appId == "bullioniq" && legacy.Contains(appId, StringComparer.Ordinal))
                return new("BullionIQ", "BullionIQ");
            throw new AuthException("invalid_app", "Email OTP is not enabled for this application.", 400);
        }
        if (!app.GetValue<bool>("EmailOtpEnabled"))
            throw new AuthException("invalid_app", "Email OTP is not enabled for this application.", 400);
        var name = app["DisplayName"];
        var role = app["DefaultRole"];
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(role))
            throw new InvalidOperationException("The application email OTP configuration is incomplete.");
        ValidateRole(configuration, appId, role);
        return new(name, role);
    }

    public static void ValidateRole(IConfiguration configuration, string appId, string role)
    {
        var app = Find(configuration, appId);
        var allowed = app is null
            ? new[] { "JobSeeker", "Employer", "Driver", "Rider", "BullionIQ" }
            : (app.GetSection("PublicRoles").Get<string[]>() ?? []);
        if (string.IsNullOrWhiteSpace(role) || role.Length > 50 || role.Any(char.IsControl) ||
            !allowed.Contains(role, StringComparer.Ordinal))
            throw new AuthException("invalid_role", "The role is not enabled for this application.", 400);
    }

    public static string[] AllowedOrigins(IConfiguration configuration)
    {
        var legacy = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        var registered = configuration.GetSection("Auth:Applications").GetChildren()
            .SelectMany(app => app.GetSection("Origins").Get<string[]>() ?? []);
        var validated = registered.Select(origin =>
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
                !string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(uri.UserInfo) || origin.Contains('*'))
                throw new InvalidOperationException("Authentication frontend origins must be explicit HTTPS origins or HTTP loopback origins.");
            return origin;
        });
        return legacy.Concat(validated).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static void ValidateRedirect(IConfiguration configuration, string appId, string redirectUri)
    {
        var app = Find(configuration, appId);
        var allowed = (app is null ? configuration.GetSection("Auth:AllowedRedirectUris")
            : app.GetSection("RedirectUris")).Get<string[]>() ?? [];
        if (!allowed.Contains(redirectUri, StringComparer.Ordinal))
            throw new AuthException("invalid_redirect_uri", "The redirect URI is not registered for this application.", 400);
    }
}
