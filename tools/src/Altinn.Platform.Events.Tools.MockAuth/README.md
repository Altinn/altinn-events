# MockAuth

A local token issuer in place of the Altinn test token generator, so the Events API can be called without at22 or tt02 credentials. The [Aspire app host](../../aspire/README.md) starts it as `mock-auth` and points the API to its OpenID configuration (`GeneralSettings:OpenIdWellKnownEndpoint`), so the API trusts its tokens.

The token endpoints take Basic auth and the same query parameters as the test token generator, so the Bruno requests in `test/bruno/Token generator` work unchanged. The user is `mock`. The app host generates the password for the checkout, see [Tokens](../../aspire/README.md#tokens).

| Endpoint | Token |
| :--- | :--- |
| `GET /api/GetEnterpriseToken?org=&orgNo=&scopes=` | Service owner token: `urn:altinn:org`, `urn:altinn:orgNumber`, the scopes space-separated in `urn:altinn:scope` |
| `GET /api/GetPersonalToken?userId=&partyId=&pid=&authLvl=&scopes=` | End user token: `urn:altinn:userid`, `urn:altinn:partyid`, `pid`, the scopes in `scope` |
| `GET /api/GetSelfRegisteredEmailUserToken?userId=&partyId=&email=&scopes=` | End user token without `pid`, with `email` |
| `GET /api/GetPlatformAccessToken?org=&app=` | Platform access token with issuer `org` (default `platform`, or `ttd`) and `urn:altinn:app` |
| `GET /authentication/api/v1/openid/.well-known/openid-configuration`, `/jwks` | OpenID discovery and the public key the tokens are signed with |

Scopes may be separated by commas or spaces.

The bearer tokens are signed with an RSA key that only exists in memory. The app host makes one per run (`MockAuthSettings:SigningKey`), so tokens stay valid when only the issuer restarts. Without it, the issuer makes a new key each time it starts.

Platform access tokens are signed with the test certificates `platform-org.pfx` (issuer `platform`) and `ttd-org.pfx` (issuer `ttd`) from `test/Altinn.Platform.Events.Tests`, linked into the output. The API checks them against `<issuer>-access-token-public-cert` in Key Vault, where the app host puts the public part.

## Run on its own

```bash
cd tools/src/Altinn.Platform.Events.Tools.MockAuth
dotnet user-secrets set MockAuthSettings:Username mock
dotnet user-secrets set MockAuthSettings:Password <a password>
dotnet run
```

It listens on `http://localhost:5081` (`MockAuthSettings:Port`).
