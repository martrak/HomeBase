# Homebase (Family Playbook)

## Running it: the app in use vs. development

- **The app in use is the Docker instance** (`docker compose --profile mine up -d --build`, container
  `homebase-mine`): a release build on port 5300, database `homebase_mine`, volume `homebase-mine-data`, secrets in
  `%USERPROFILE%\.homebase\mine.env` (outside the repo, shared by all worktrees), reached through `tailscale serve`
  at `https://stev-pc.tail48e030.ts.net:5300`. Google sign-in only (it runs as Production).
- **Rebuild or restart it only when the user asks**, and back up its database first
  (`docker exec homebase-postgres pg_dump -U homebase -d homebase_mine -Fc -f /tmp/x.dump`, then `docker cp` it to
  `%USERPROFILE%\.homebase`).
- **Development runs from the debug project on port 5290** (`dotnet run --project src/Homebase.Host`; data folder
  `%LOCALAPPDATA%\FamilyPlaybook-dev`, database `homebase`), with the Vite dev server proxying to it. Never point
  development at the instance's port, database or volume.
- The old self-hosted SQLite app (port 5280) is retired: tag `family-pc-sqlite`, data archived in
  `%USERPROFILE%\.homebase\old-sqlite-app-archive.zip` and imported into the instance.

## Database (local mode)

- Postgres runs in Docker (`docker compose up -d`, port 5433). EF Core migrations are always scaffolded with
  `.\build-and-migrate.ps1 <Name>`, never written by hand; one `IEntityTypeConfiguration` file per entity.
