# Homebase (Family Playbook)

A family calendar with a Claude assistant beside it, becoming a multi-household web app (see `CLOUD_PWA_PLAN.md`).
This branch runs the whole cloud design locally: Postgres in Docker, Google/Apple sign-in, the assistant on the
server, live updates and file storage, with local stand-ins for the AWS services.

## Layout

| Path | What |
| --- | --- |
| `src/Homebase.Core` | Calendar rules: recurrence, planner (free time, travel, conflicts, care and ride gaps), proposals, the assistant's tools, ICS export. Storage goes through `IDocPersistence` |
| `src/Homebase.Data` | EF Core + Postgres: entities, one configuration file each, scaffolded migrations, the household session |
| `src/Homebase.Host` | Kestrel host: the API, sign-in, the assistant's turn worker, realtime (SSE locally), file store |
| `web` | React + TypeScript + Vite; builds into `src/Homebase.Host/wwwroot` |
| `tests` | Core tests (fast), host tests, and Postgres tests (Testcontainers; need Docker) |

## Local development

Needs the .NET 10 SDK, Node 20+ and Docker.

```
docker compose up -d                       # Postgres on port 5433
.\build-and-migrate.ps1                    # build and apply migrations
dotnet user-secrets set ANTHROPIC_API_KEY "sk-ant-…" --project src\Homebase.Host
cd web; npm install; npm run build; cd ..
dotnet run --project src\Homebase.Host     # http://localhost:5290, data in %LOCALAPPDATA%\FamilyPlaybook-dev
```

Open http://localhost:5290 and use **Dev sign-in (this PC)**. It signs in as the seeded local user and household,
and only works in Development, from this PC (not through `tailscale serve`).

For frontend work: `dotnet run --project src\Homebase.Host -- --dev`, then `cd web; npm run dev` (http://localhost:5173,
proxying `/api` to 5290). Tests: `dotnet test` (Docker running for the Postgres tests).

Without `ANTHROPIC_API_KEY` the calendar works and the chat says the assistant isn't set up.

A conversation ends after 15 idle minutes. To try that without waiting, in Development only:
`dotnet user-secrets set Assistant:IdleEndMinutes 2 --project src\Homebase.Host` (remove it to go back to 15 minutes).

### Real Google and Apple sign-in locally

Use separate dev registrations, never the production ones. Settings go in user secrets
(`dotnet user-secrets set <name> <value> --project src\Homebase.Host`):

| Setting | What |
| --- | --- |
| `Auth:PublicBaseUrl` | The address you sign in through: `http://localhost:5290` (default), `http://localhost:5173` with Vite, or the Tailscale `https://….ts.net` name |
| `Auth:Google:ClientId`, `Auth:Google:ClientSecret` | A "Web application" OAuth client. Redirect URI: `<PublicBaseUrl>/api/auth/google/callback` |
| `Auth:SignupCode` | What someone must type to start a new household (joining by invite doesn't need it). Unset: anyone may in Development, and no one may anywhere else |
| `Auth:Apple:ServicesId`, `Auth:Apple:TeamId`, `Auth:Apple:KeyId`, `Auth:Apple:PrivateKeyPath` | A Services ID with Sign in with Apple, and the `.p8` key's path. Return URL: `https://<pc>.ts.net…/api/auth/apple/callback` (Apple refuses localhost and http) |

The buttons appear on the sign-in screen once a provider is configured. A first sign-in without an invite creates
a household (with the sign-up code, if one is set); others join it with an invite from Settings → Account. An invite
is for one person: it works once, within 7 days. The owner can remove people, or make them view-only, there too.

### Signing in to the dev build from the tailnet

Dev sign-in only works on this PC. From another device on the tailnet, a mock OpenID provider stands in for Google
(`devauth/`: mock-oauth2-server with a login page that asks for an email and a name; the email identifies the account).

```powershell
docker compose --profile devauth up -d
tailscale serve --bg --https=8443 http://127.0.0.1:8080   # the mock's login page
tailscale serve --bg --https=5173 http://127.0.0.1:5173   # Vite
$p = "src/Homebase.Host"
dotnet user-secrets set "Auth:PublicBaseUrl" "https://stev-pc.tail48e030.ts.net:5173" --project $p
dotnet user-secrets set "Auth:Google:Authority" "http://127.0.0.1:8080/google" --project $p
dotnet user-secrets set "Auth:Google:PublicAuthority" "https://stev-pc.tail48e030.ts.net:8443/google" --project $p
dotnet user-secrets set "Auth:Google:ClientId" "homebase-dev" --project $p
dotnet user-secrets set "Auth:Google:ClientSecret" "devauth-not-a-secret" --project $p
```

Then open `https://stev-pc.tail48e030.ts.net:5173` and choose "Continue with Google". The stand-in only takes made-up
`@getfamilyplaybook.com` addresses (anything else is refused), so it can never sign in as a real person's account.
`Auth:Google:Authority` is refused outside Development. Remove these secrets to go back to real Google.

### Bringing a family PC's data across

```
dotnet run --project src\Homebase.Host -- --import-sqlite <copy of the old Homebase folder>
dotnet run --project src\Homebase.Host -- --import-sqlite <copy> --into <email> --replace
```

Without `--into` it fills the seeded local household, which must be empty. `--into` targets a signed-in account's
household, and `--replace` swaps out a new household's starter calendar. Use a copy, never a live folder. Into the
Docker instance: `docker compose --profile mine run --rm --no-deps -v "<copy>:/import" mine --import-sqlite /import --into <email> --replace`.

## The app in use: Docker instance (until the cloud version is ready)

A release build of this branch for one person, in a container next to the dev Postgres: its own database
(`homebase_mine`) and data volume, on `127.0.0.1:5300`, reached at `https://stev-pc.tail48e030.ts.net:5300`.

```
mkdir $env:USERPROFILE\.homebase; copy mine.env.example $env:USERPROFILE\.homebase\mine.env   # once; fill it in
docker compose --profile mine up -d --build          # build and (re)start it; rerun after pulling changes
tailscale serve --bg --https=5300 http://127.0.0.1:5300   # once
docker logs -f homebase-mine
```

It runs as Production, so there's no dev sign-in: sign in with Google (redirect URI
`https://stev-pc.tail48e030.ts.net:5300/api/auth/google/callback`). Starting a new household there needs
`Auth__SignupCode` from `mine.env`, typed under "Starting a new household?" on the sign-in screen; without it set, only
invites let anyone new in.

The old self-hosted SQLite app is retired; tag `family-pc-sqlite` is its last build.
