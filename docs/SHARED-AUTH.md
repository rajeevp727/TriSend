# Shared TriSend identity API

Use the same authentication endpoints for every application. No app-specific controller or API is required.

- POST /auth/email-otp/request — email and appId
- POST /auth/email-otp/verify — email, appId and otp; exchange the returned authCode
- GET /auth/{provider}/login — appId, role and redirectUri for Google/Microsoft
- POST /auth/exchange — code
- GET /auth/me — bearer access token
- POST /auth/refresh — refreshToken
- POST /auth/logout — bearer access token
- POST /auth/logout-all — revoke all sessions

## Onboard an application via server configuration

Register its exact ID in Auth:Applications. For example, these are Render environment-variable keys for BullionIQ:

| Key | Value |
| --- | --- |
| Auth__Applications__bullioniq__DisplayName | BullionIQ |
| Auth__Applications__bullioniq__EmailOtpEnabled | true |
| Auth__Applications__bullioniq__DefaultRole | BullionIQ |
| Auth__Applications__bullioniq__PublicRoles__0 | BullionIQ |
| Auth__Applications__bullioniq__RedirectUris__0 | https://zealous-glacier-0da209200.4.azurestaticapps.net/ |
| Auth__Applications__bullioniq__Origins__0 | https://zealous-glacier-0da209200.4.azurestaticapps.net |

The public BullionIQ registration is included in appsettings.json. Supply equivalent app-specific settings for additional applications in the existing hosting environment. Registered origins augment the legacy Cors:AllowedOrigins list, not replace it. Never replace other apps' origin entries. Only configure self-registration roles; privileged roles must not be public. The OTP default role must be in PublicRoles, and cannot be selected by the caller. Existing stored roles are preserved and used when issuing tickets. For configured apps, OAuth redirect and requested roles are checked against app-specific lists.

Legacy applications continue to use the existing global roles and redirect URI configuration until explicitly migrated. Legacy BullionIQ OTP continues to work when explicitly enabled in Auth:EmailOtp:AllowedApps. Other OTP applications must register explicit settings rather than inheriting BullionIQ branding or its role.

Retain deployment secrets in the provider's environment (not Git): the existing OTP HMAC pepper, JWT settings, verified Resend sender and API key, OAuth public base URL, and enabled provider client credentials. Do not rotate existing secrets merely to onboard an app. Configuration changes require the existing TriSend hosting service to reload its settings. No new service is required.

The application should validate the token's app claim and account identity before using it. Logout revokes the refresh session; an already-issued access token expires according to its configured lifetime. Each application must clear its local session on logout.

## Checks

Run `dotnet run --project tests/TriSend.AuthPolicy.Tests/TriSend.AuthPolicy.Tests.csproj --configuration Release`. This is a configuration-policy regression harness, not an external OTP delivery or database integration check.
