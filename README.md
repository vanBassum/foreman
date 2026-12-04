# Foreman

One repository, three parts that belong together:

| Folder | What | Image |
| --- | --- | --- |
| `api/` | ASP.NET Core API (.NET 10, EF Core, PostgreSQL), sign-in through Authentik | `ghcr.io/babaprojects/foreman-api` |
| `ui/` | React UI (Vite, TypeScript, Tailwind, shadcn/ui), served by nginx | `ghcr.io/babaprojects/foreman-ui` |
| `daemon/` | Background service in .NET. Not set up yet. | none yet |

UI and API share one origin: the UI image serves only the static files, and the reverse proxy in front routes `/api` (and `/.well-known/oauth-*`) to the API. The session cookie is then first-party and `SameSite=Strict`, and no CORS is needed. The API and UI started from Curio and Relic, stripped down to sign-in, user management and the MCP plumbing.

## Local development

Every developer sets up their own environment: `appsettings.Development.json` and `docker-compose*.yml` in `api/` are ignored. The API needs:

- **PostgreSQL**, wherever you like to run it.
- `api/Foreman.Api/appsettings.Development.json` with at least:

  ```json
  {
    "ConnectionStrings": { "Foreman": "Host=…;Port=…;Database=foreman;Username=…;Password=…" },
    "Database": { "MigrateOnStartup": true },
    "Auth": { "PublicOrigin": "http://localhost:5177" }
  }
  ```

- The sign-in provider and the first admin, as user secrets in `api/Foreman.Api/`. Locally, use a provider of your own rather than production's Authentik: a local Authentik, or [mock-oauth2-server](https://github.com/navikt/mock-oauth2-server). Give it a client whose redirect URI is `http://localhost:5177/api/auth/callback/oidc` and whose post-logout redirect URI is `http://localhost:5177/login?signedOut`. In Development the provider may be plain http.

  ```powershell
  dotnet user-secrets set "Auth:Oidc:Authority" "http://localhost:18090/default"
  dotnet user-secrets set "Auth:Oidc:ClientId" "foreman-dev"
  dotnet user-secrets set "Auth:Oidc:ClientSecret" "dev-only"
  dotnet user-secrets set "Auth:BootstrapAdminEmail" "<the address your provider signs in>"
  ```

Run the API in `api/Foreman.Api/` with `dotnet run --launch-profile http` (http://localhost:5200). Run the UI in `ui/` with `pnpm install` and `pnpm dev`. Then open http://localhost:5177: the UI's dev server forwards `/api` to the API.

- New migration: `dotnet ef migrations add <Name> --project Foreman.Api --output-dir Data/Migrations` (in `api/`).
- API tests: `dotnet test` in `api/` (SQLite in memory, no Docker needed).
- UI checks: `pnpm lint` and `pnpm build` in `ui/`.

## Sign-in and security model

- **Access in Authentik, rights in Foreman.** Foreman signs people in through one OpenID Connect provider, Authentik (`Auth:Oidc`). Authentik decides who may open Foreman at all. Foreman decides what they may do in it: admin or not, blocked or not. Someone Authentik lets through and Foreman does not know yet becomes a regular user. `Auth:BootstrapAdminEmail` becomes admin while no active admin exists. A new user needs a *verified* e-mail address.
- **Identity is issuer + subject.** A user is recognised by the ID token's `iss` and `sub` together, never by e-mail. An address that already belongs to a user is never linked to a new identity: that sign-in is refused (`email_in_use`).
- **Backend-for-frontend.** The API runs the OpenID Connect code flow with PKCE as a confidential client. The browser gets only an HttpOnly session cookie (`__Host-foreman-session` outside Development). No token reaches the browser. Logout also signs out at the provider (OIDC RP-Initiated Logout, back to `/login?signedOut`).
- **Server-side sessions** (`Sessions` table, only a hash of the key is stored). Sessions expire after 8 hours idle and 7 days absolute. The user is reloaded on every request, so a role change or block applies at once.
- **CSRF.** Every non-GET request needs the header `X-Foreman-Csrf: 1`; `Origin` and `Sec-Fetch-Site` are checked when present. GET endpoints must never change state.
- **Other measures.** Every endpoint requires a signed-in user unless marked otherwise; admin endpoints require the admin role; rate limiting per client IP; security headers and `Cache-Control: no-store`; an audit log (`AuditEvents`).

## AI clients (MCP)

AI clients connect on `/api/mcp` (streamable HTTP, stateless) with an OAuth 2.1 token, never with the session cookie. They register themselves (`POST /api/oauth/register`), the user allows them on `/connect` in the UI, and they get a token for `Mcp:TokenLifetime` (90 days). Users see and revoke their connections under **Settings → Your AI**.

For now there is one tool, `who_am_i`. Foreman's own tools go in `api/Foreman.Api/Mcp/ForemanTools.cs`.

## Configuration (API)

| Key | Meaning |
| --- | --- |
| `ConnectionStrings:Foreman` | PostgreSQL |
| `Database:MigrateOnStartup` | Apply migrations at startup |
| `Auth:PublicOrigin` | The origin the browser sees, e.g. `https://foreman.example.nl` |
| `Auth:Oidc:Authority`, `Auth:Oidc:ClientId`, `Auth:Oidc:ClientSecret` | The OpenID Connect provider (Authentik): issuer URL and confidential client |
| `Auth:BootstrapAdminEmail` | First admin |
| `Mcp:TokenLifetime` | How long an AI connection lasts |
| `ReverseProxy:KnownProxies`, `ReverseProxy:KnownNetworks` | Proxies trusted for `X-Forwarded-*` |

In Docker these are environment variables with `__` for `:`, e.g. `ConnectionStrings__Foreman`, `Auth__Oidc__Authority`. Both images listen on port 8080; the API's health check is `GET /api/health`.

In Authentik, create an OAuth2/OpenID provider (confidential client) with redirect URI `https://<host>/api/auth/callback/oidc` and post-logout redirect URI `https://<host>/login?signedOut`. The `Authority` is the provider's issuer, e.g. `https://login.example.nl/application/o/foreman/`.

## Build and images

GitHub Actions builds each part in Docker on the self-hosted `strato` runners, only when its folder changes:

- `.github/workflows/api.yml`: tests (Dockerfile stage `test`), then on `main` publishes `ghcr.io/babaprojects/foreman-api:sha-<12 hex>` and `:main`.
- `.github/workflows/ui.yml`: lint and build (stage `build`), then on `main` publishes `ghcr.io/babaprojects/foreman-ui:sha-<12 hex>` and `:main`.
