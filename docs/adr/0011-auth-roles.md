# ADR 0011: Separate authentication from authorization, roles decide which endpoints can be used; connect Cloudflare Access

## Decision

- **Authentication (who it is)**: ASP.NET Core's authentication with three schemes, each accepting only its own header. The default scheme looks at which header the request carries
  and forwards to the matching one (`Cf-Access-Jwt-Assertion` → `X-Admin-Token` → everything else to `ApiKey`). A request has only one identity and is authenticated only once:

  | scheme             | Looks at                                                                                     | Resulting identity                |
  | ------------------ | -------------------------------------------------------------------------------------------- | --------------------------------- |
  | `ApiKey`           | `Authorization: Bearer tgw_…` or `X-Api-Key`                                                 | The key's id and name, role `api` |
  | `AdminToken`       | `X-Admin-Token` equals `Gateway:AdminToken` (off when that is not set)                       | Role `admin`                      |
  | `CloudflareAccess` | `Cf-Access-Jwt-Assertion` (not registered when `Gateway:CloudflareAccess:Issuer` is not set) | `email`, no role given            |

- **The user of this request**: after authentication, a middleware fills in the scoped `CurrentUser`, which the authorization handler and the endpoints all inject.
- **Authorization (what it may do)**: an endpoint only requires a role (`RequireAuthorization("admin")`, `RequireAuthorization("api")`), whichever scheme the identity comes from. No identity is 401; an identity without the role is 403.
- **Where roles come from**: what a scheme gives directly (API key, admin token) is used as it is. For an identity with only an email, `IRoleDirectory` is asked only when it does not have the role the endpoint requires yet (for now: an email in `Gateway:SuperAdmins` → `admin`). This step is in the authorization handler and goes through `CurrentUser`, and is asked only once per request.
- `Gateway:SuperAdmins` is independent of how someone signs in: Cloudflare Access (and the same for another OIDC later) is only responsible for establishing who it is.
- Cloudflare Access' JWT is verified with JwtBearer: it only reads `Cf-Access-Jwt-Assertion`; verifies the signature, issuer, audience, and expiry; fetches the public keys from `{Issuer}/cdn-cgi/access/certs` and leaves caching them to JwtBearer's ConfigurationManager (refreshed every hour; an unknown kid fetches them again early, at most once a minute). Once `Issuer` is set, `Audience` must be set too; without it the gateway does not start.
- `/admin` no longer has to be called from inside the deployment only: behind Cloudflare Access, it can be used from outside with a super admin's identity. The admin token is kept for internal use (bootstrap).
- Corrects "Do not expose `/admin`" in the README.

## Background

- `/admin` can create API keys and import login cookies, which is as good as the whole Teams account, so at first it could only be called from inside the deployment.
- Relying on Cloudflare Access' policy alone (allowing only your own email) would work too, but then authorization is scattered in Cloudflare's settings: the gateway does not see who it is, and does not know when the Access policy has been widened. With Cloudflare only responsible for authentication and the list going with the gateway's settings, changing the IdP does not touch authorization either.
- Roles are not added in `IClaimsTransformation`: it runs for every authenticated request, so if the list moves to the DB later, requests that only need `api` would do an extra lookup too. In the authorization handler, it is only looked up when the endpoint requires a role the identity does not have yet.
- Without verifying the audience, a JWT signed for any Access app in the same Zero Trust team would be accepted, so the audience is required.
- Before, `/v1` used an endpoint filter, `/mcp` a middleware, and `/admin` another filter, each verifying its own. Unified as schemes + roles, another way to sign in is just one more scheme.

## Costs and caveats

- A request has only one identity: with both a JWT and an API key, only the JWT counts. They were never meant to be sent together.
- Authentication comes before authorization and runs for every request: calling a public endpoint (such as `/health`) with an API key looks the key up too.
- When neither way to be admin is set, `/admin` returns 401 (it used to be 503 "disabled"): no scheme can give an admin identity.
- Authorization comes after routing: a request with the wrong content type (for example sending something other than JSON to `/mcp`) already gets a 415 when the endpoint is picked, before a 401 could come up.
- A webhook belongs to the API key that created it, so only the identity of an API key can register one; another identity with `api` (there is none for now) would be refused.
- The gateway only verifies the JWT itself: let there be no way in from outside other than through Cloudflare. Otherwise someone who gets hold of a valid JWT can go around Access and replay it until it expires.
- It only accepts Cloudflare Access' format (the header and the certs path). Connecting another IdP later takes one more scheme (for example a standard OIDC JwtBearer), and the roles and the list do not change.
