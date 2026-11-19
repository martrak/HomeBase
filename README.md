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

### Real Google and Apple sign-in locally

Use separate dev registrations, never the production ones. Settings go in user secrets
(`dotnet user-secrets set <name> <value> --project src\Homebase.Host`):

| Setting | What |
| --- | --- |
| `Auth:PublicBaseUrl` | The address you sign in through: `http://localhost:5290` (default), `http://localhost:5173` with Vite, or the Tailscale `https://….ts.net` name |
| `Auth:Google:ClientId`, `Auth:Google:ClientSecret` | A "Web application" OAuth client. Redirect URI: `<PublicBaseUrl>/api/auth/google/callback` |
| `Auth:Apple:ServicesId`, `Auth:Apple:TeamId`, `Auth:Apple:KeyId`, `Auth:Apple:PrivateKeyPath` | A Services ID with Sign in with Apple, and the `.p8` key's path. Return URL: `https://<pc>.ts.net…/api/auth/apple/callback` (Apple refuses localhost and http) |

The buttons appear on the sign-in screen once a provider is configured. The first sign-in creates a household;
others join it with an invite link from Settings → Account.

### Bringing a family PC's data across

```
dotnet run --project src\Homebase.Host -- --import-sqlite <copy of %LOCALAPPDATA%\Homebase>
```

It fills the seeded local household, which must be empty. Use a copy, never the live folder.

## The installed app

The family's app is a release build installed with `.\publish-local.ps1` (see `CLAUDE.md`), on port 5280 behind
`tailscale serve`. Development never uses that port or its data.
