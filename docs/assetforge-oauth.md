# AssetForge Google and Microsoft sign-in via TriSend

Apply database migration 005 before deploying this TriSend revision. Set
`Auth__AssetForge__AllowedRedirectUris__0` to the exact AssetForge HTTPS
`/api/auth/callback` endpoint, adding additional explicitly approved callback
URIs as indexed values. Do not add these to the shared `Auth:AllowedRedirectUris`
list. An empty AssetForge allowlist disables this flow. The Google and Microsoft
clients must continue to register the **TriSend** OAuth callback URL appropriate
to that environment, as in the existing provider setup.

The AssetForge backend creates separate random 32-byte base64url values for
state and verifier, stores both in its protected browser transaction, and
sends `appState` and `appChallenge` (SHA-256 of verifier, base64url) with
`appId=assetforge`, `role=AssetForgeBuyer` and the configured `redirectUri` to
`GET /auth/{google|microsoft}/login`.

The provider callback returns to the exact AssetForge URI with `auth_code`
and `app_state` only. After checking its browser transaction against
`app_state`, the AssetForge backend POSTs
`{code, appId:"assetforge", appState, appVerifier, replaceOldest:false}` to
`/auth/exchange`. Only this app and verifier can redeem its two-minute
single-use ticket. One account cannot force replacement of another session
through this exchange. Session profile email is optional metadata, not an
identity or authorization check.

AssetForge identities are scoped to immutable provider subjects, not shared by
email. New public accounts are Buyers. Pre-provision a Seller through a
trusted operation on that provider-associated account in
`auth_user_roles` (`app_id=assetforge`); public login cannot request Seller or
administrator access. Existing stored roles other than Buyer or Seller fail
closed. Password and email-OTP flows cannot issue AssetForge accounts.

Run from the repository root:
`dotnet run --project backend/TriSend.AssetForgeChecks`.
By default only application request validation runs; CI also supplies an
isolated local PostgreSQL connection in `ASSETFORGE_TEST_DB` and tests the
entire service handshake against simulated providers. It never uses live
credentials or a production database.
