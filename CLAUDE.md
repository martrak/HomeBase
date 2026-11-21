# Homebase (Family Playbook)

## Running it: installed app vs. development

- **The installed app is what the family uses.** It's a release build in `%LOCALAPPDATA%\Programs\Homebase`
  (its `RELEASE.txt` says which ref and commit), serving on **port 5280** with its data in `%LOCALAPPDATA%\Homebase`.
  `tailscale serve` points `https://stev-pc.tail48e030.ts.net:8443` (and `:5280` on the tailnet) at it.
- **Never serve the family from a debug build**, and never point development at the installed app's port or data.
- **Development runs from the debug project on port 5290** (`dotnet run --project src/Homebase.Host`; the branch's
  default port and data folder `%LOCALAPPDATA%\FamilyPlaybook-dev`), with the Vite dev server proxying to it.
- **Updating the installed app: only on request.** Once there are production releases, the installed app only gets
  those. Until then, push to it only when the user asks, with `.\publish-local.ps1` (defaults to `main`;
  `-Ref <tag or branch>` for anything else). The script builds a clean checkout of the ref, backs up the data to
  `%LOCALAPPDATA%\Homebase-backups\<timestamp>`, stops only the installed copy (matched by its path, never a debug
  run), swaps the files and starts it again.
- Stop or restart the installed app only when the user says so, and back up its data folder first.
- **The user's own instance** runs in Docker (`docker compose --profile mine up -d --build`, container
  `homebase-mine`): port 5300, database `homebase_mine`, volume `homebase-mine-data`, secrets in `%USERPROFILE%\.homebase\mine.env` (outside the repo, shared by all worktrees),
  `tailscale serve` on `https://stev-pc.tail48e030.ts.net:5300`. Separate from both dev and the family's app.

## Database (local mode)

- Postgres runs in Docker (`docker compose up -d`, port 5433). EF Core migrations are always scaffolded with
  `.\build-and-migrate.ps1 <Name>`, never written by hand; one `IEntityTypeConfiguration` file per entity.
