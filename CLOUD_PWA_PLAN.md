# Plan: Homebase in the cloud, as an installable web app (Family Playbook)

Status: local mode in progress on branch `family-playbook-local`. Done locally: phase 1 (M1), phase 2 (M2), phase 2b (M3: attachments through signed URLs to a local file store) phase 2c (M4: the assistant runs on the server, through the channel queue and the turn worker) and phase 3 (M5: Google/Apple redirect sign-in, households and invites; real provider sign-in still needs dev registrations to try). Next: phase 4 (M6, PWA).

**Changed while building (M1–M5):**
- **No EF compiled models.** EF Core 10 can't compile a model that has query filters, and the household filter matters more. Cold starts in phase 6 use ReadyToRun or SnapStart instead.
- **Devices sync by household version, not change-log sequence.** Proposal updates (and expiry) aren't in the change log, so a change-log number can't tell a device about them. Every committed write bumps `Households.Version` and adds a `HouseholdWrites (HouseholdId, Version, Entities, AtUtc)` row. The push is `{ version, entities }`, and devices read `GET /api/sync?since=<version>` (`/api/changes` stays the history list). Rows older than 7 days are pruned by the sweep; a device further behind reloads everything.
- **Display tools** go out as `ui` events on the user's turn channel, and only the browser tab that sent the message applies them, so other open calendars (the family's, or the same person's other devices) don't jump.
- **Read requests don't lock.** Proposal expiry worked out while reading is shown but not saved (the sweep saves it); any other write in a read request is refused.
- **Turn events** on `/users/{id}/turns`: `turn`, `text` (batched every 250 ms), `tool` (start and done, with the call's ID), `proposals`, `ui`, and one `done` carrying the status (`done`, `stopped`, `failed`), the error to show and the cost. A tab that reconnects, or another tab of the same person's, reloads the conversation from `GET /api/assistant/conversations/current`.
- **Turn records:** an `AssistantTurns` table holds each turn's status, its stop flag, its cost and the error shown. It backs the "one turn at a time" check, the hourly limit and the stop button; turns left queued or running when the host stops are marked failed on the next start.
- **History rules:** a failed turn (refusal, API error) is left out of later requests whole; a stopped one keeps what completed, followed by a note that the user stopped it, so Claude doesn't carry on with the stopped request. Attachments are notes after their turn. That edits an earlier message, which on Haiku 5.5 invalidates the replayed thinking blocks before it; nothing fails, and only the current turn's thinking is needed.
- **No server-side refusal fallback:** Haiku 5.5 has none, so a refusal ends the turn with "Claude declined to answer that.", as before.
- **The household ceiling** is a nullable `Households.AssistantCeilingUsd` (null means the $25 default). The operator alert and the ceiling being reached are logged as warnings for now; the CloudWatch metric and alarms come with phase 6.
- **Time zone from the browser** is set when a household is created at first sign-in (an unknown zone becomes UTC), and an unknown zone in stored settings is now an error instead of quietly using the server's zone.
- **Sign-in is a server-side redirect**, as planned here (not Contactify's popup): the state, nonce and Google's PKCE verifier ride in a 10-minute encrypted cookie (ASP.NET Data Protection; keys in the data folder locally, which the cloud will need to share). The cookie is `SameSite=None; Secure` on https, so Apple's form-post return carries it, and `Lax` on plain-http localhost, where only Google's GET return happens.
- **The refresh cookie is `Secure` only on https.** Plain http is only ever this PC (localhost); through `tailscale serve` or CloudFront it's https and the cookie is `Secure`.
- **One household per account for now.** An invite can't move someone who already belongs to another household (they're told so); invites are reusable for 7 days and owners can turn them off.
- **Memberships and invites aren't household-filtered tables**: they're how the household is decided, so they're read by user or by invite token, always explicitly.
- **The access token carries the device's session ID** (`sid`), so the devices list can mark "this device"; the refresh cookie is only sent to `/api/auth`.
- **Links a page can't authenticate** (an `<img>`, a new tab, a download) are fetched first: `GET /api/imports/{id}` returns a short-lived signed link as JSON, and family-PC files and the `.ics` export are fetched with the token and handed over as object URLs.
- **The app in use and development are separate**: the app in use is a release build in Docker on port 5300 (compose profile `mine`; the old SQLite install on 5280 is retired), development runs from the debug project on 5290. See `CLAUDE.md`.

## Goal

Move Homebase from one family PC reached over Tailscale to one hosted service that holds many households. It runs on **AWS Lambda with Postgres**. Users sign in with Google or Apple and install it as an app (a PWA) on phones and desktops.

Port these from Contactify, adapted where noted:
- the **auth model**;
- the **audit entity model**: `EntityBase`/`IEntityBase` plus `AuditableEntitySaveChangesInterceptor`, which fills in audit fields from `ICurrentUserService`;
- the **logging and user-context setup**: `ICallSiteLogger<T>`, JSON console logs, and `CurrentUserMiddleware` adding the user to every log line's scope;
- the **Lambda hosting pattern**: an HTTP API with an `APIGatewayHttpApiV2ProxyFunction` entry point, extra handlers built from the same package (like `SqsExtractionEntryPoint`), the frontend on S3 + CloudFront, and settings in SSM.

Reference: `Contactify/OAUTH_PLAN.md` (branch `oauth-plan`) covers the sign-in design. This plan builds on it and notes where Homebase differs.

**The app always runs locally, and the local version comes first.** One machine with no AWS account must be able to run the whole app, assistant included: Postgres in Docker, `dotnet run` and `npm run dev`, with the Claude key in an environment variable. Every phase is built and working in local mode before its AWS parts are written. See decision 11 and "Local mode" below.

## What changes and why

| Today | Cloud |
| --- | --- |
| One long-running process per household; `CalendarStore` loads one SQLite file into memory under a single lock | Stateless Lambdas serving many households. Each request loads its household from Postgres; writes lock the household's row |
| JSON documents in SQLite (`docs`, `changes`) | Postgres through EF Core, which the audit interceptor needs |
| One shared token per household, swapped for a cookie via `/?token=`; QR pairing | Google/Apple sign-in, per-device sessions, households with invites |
| `Actor { User, Assistant }` on each change; no record of *which* person | Audit fields hold the user's ID; `Actor` still says whether the person or the assistant made the change |
| Live updates: the `/api/stream` stream fed by the in-process `EventHub`, which also refreshes the app after its own edits and broadcasts the assistant's display commands | **Push through AppSync Events**: after a write, the household's channel gets `{ seq }`, and devices then fetch `GET /api/changes?since=<seq>`. Polling is only a fallback. The app refreshes itself after its own edits. Display commands go only to the user who asked, on their own turn channel. `EventHub` is removed |
| The Claude API key lives in each browser, which calls Claude directly and keeps the chat in memory | The key lives only on the server (SSM). An assistant worker Lambda runs each turn from SQS, streams text over AppSync Events, and saves chats in Postgres (phase 2c) |
| Proposal expiry sweep on a `System.Threading.Timer` | An EventBridge Scheduler rule calling a separate Lambda handler every 10 minutes |
| Imports up to 30 MB sent in a multipart POST, originals kept forever, text files inlined with no limit | The browser shrinks images, then uploads straight to S3 with a presigned URL (Lambda rejects request bodies over 6 MB). At most 10 MB of attachments per message and 1 GB stored per household. Files are deleted 30 days after their proposals are settled. `.docx` and `.xlsx` are accepted, with limits on the text sent to Claude |
| `ILogger` with simple console output, warnings and above | `ICallSiteLogger<T>`, JSON console logs to CloudWatch, user, household and Lambda request ID in each log line's scope |
| `net10.0-windows`, WinForms tray icon, Kestrel on loopback | `net10.0` Lambda package, no tray |
| Manifest only, no service worker, SVG icon only | Full PWA: service worker, PNG and maskable icons, iOS home-screen icon |
| Time zone defaults to `TimeZoneInfo.Local` | On Lambda, Local is UTC, so the zone comes from the browser when a household is created |

## Decisions (recommended, change if needed)

1. **Postgres + EF Core, keeping the document shape at first.** Use a `CalendarDocs` table (`HouseholdId, Kind, Id, Json jsonb` plus audit fields) and a `ChangeLog` table, rather than redesigning everything as relational tables right away. This keeps `Planner`, `Recurrence`, `Proposals` and `AssistantTools` unchanged. Splitting into proper tables can come later, one entity at a time.
2. **Google and Apple only, no passwords.** That drops password reset, verification emails, lockout and Contactify's lockout problem. Passwords can be added later following Contactify's design.
3. **Redirect sign-in, not popups.** This differs from the Contactify plan. Popups are unreliable inside an installed iPhone app, and redirects work there. That brings back Apple's cross-site POST callback, so the short-lived `state`/PKCE cookie must be `SameSite=None; Secure; HttpOnly`, with a 10-minute lifetime.
4. **No guest accounts.** A family calendar is useless before you have a household. Contactify's anonymous-user code isn't ported.
5. **Copy the code from Contactify, don't share a library.** The two apps' entities and lifetimes differ, so a shared package would get in the way. Copy the files and adapt them.
6. **Lambda, everything on one origin.** CloudFront serves the app from S3 and sends `/api/*` to the HTTP API.
   - This differs from Contactify, where the API is on a separate `execute-api` domain.
   - With one origin, the refresh cookie is first-party, CORS isn't needed, and `GuardOrigin` keeps working.
   - The `/api/*` route uses `CachingDisabled` and forwards cookies, `Authorization` and the query string. It allows all methods, which the Apple callback POST needs.
7. **Push a signal over WebSockets (AppSync Events), with polling as a fallback.**
   - **Why push:** polling costs grow with every device-hour the app is open, even when nothing changes. That matters across many households, especially for a kitchen tablet left on all day. Push only costs while connected and when something changes, and updates arrive right away.
   - **The message is only a signal.** After a write commits, the server publishes `{ seq }` to the household's channel `/households/{id}`. Each device then fetches `GET /api/changes?since=<seq>`, the one path for reading changes. A missed message only delays an update; it can't make the data wrong.
   - **Why AppSync Events rather than an API Gateway WebSocket API:** AWS keeps track of the connections and sends messages out to them. There's no connection table, no `$connect`/`$disconnect` handlers, no loop calling `PostToConnection` and cleaning up after 410 errors, and no keep-alive pings.
   - **Polling is the fallback.** An installed iPhone app is suspended in the background, which kills the socket. The app also has to handle the socket dropping or failing to connect. So devices still:
     - poll right away when the app becomes visible, gets focus, comes back online, or reconnects;
     - poll every 5 minutes as a safety net while visible;
     - poll every 20 seconds while visible but the socket is down.
   - Web push (phase 4, later) reaches people when the app is closed.
8. **The store doesn't depend on an in-memory cache.** Every request loads its household's documents in one query by `HouseholdId`. Households are small (hundreds of documents), so this is cheap. Writes run in a transaction that first runs `SELECT … FOR UPDATE` on the `Households` row. That makes writes within one household take turns, as `CalendarStore`'s lock does today, while different households still run in parallel.
9. **Postgres hosting: the same as Contactify.** The connection string comes from SSM and Lambda runs outside a VPC, so no NAT gateway or VPC endpoints are needed. Keep Npgsql pool sizes small (`Maximum Pool Size=2`) and use the provider's connection pooler, because each Lambda instance holds its own connections. Running RDS inside a VPC would add RDS Proxy plus NAT or VPC endpoints to reach Google, Apple and S3. That costs more than the app needs.
10. **The Claude API key never reaches the browser; the assistant runs on the server.** Today each device keeps the key in the browser (`dangerouslyAllowBrowser`). Any script on the page or any browser extension could read it, and in a hosted multi-family service it would also mean handing every family a key. In the cloud:
    - **One service-owned key**, stored as an SSM SecureString and read only by the assistant worker Lambda. Locally it comes from the `ANTHROPIC_API_KEY` environment variable ("Local mode").
    - **Each turn runs as a background job**, the same shape as Contactify's SQS extraction job. A turn can take minutes with tool rounds, well past the API gateway's 30-second limit. The .NET managed runtime also doesn't support Lambda response streaming, so streaming straight back over HTTP isn't an option.
    - **Text streams back over AppSync Events**, which the app already uses for live updates (decision 7).
    - The details are in phase 2c.
11. **Every AWS service sits behind an interface with a local implementation.** `Homebase.Core` and the request handlers never know which mode they're in; the host picks the implementations at startup (cloud when running on Lambda, local otherwise). The SQS queue becomes an in-process channel, AppSync becomes an in-process hub served over SSE, S3 becomes a folder, SSM becomes environment variables and user secrets, and the scheduled Lambda becomes a timer. The table is in "Local mode".

## Work

### Local mode (build this first, keep it working)

**What stands in for each AWS piece:**

| Cloud | Interface | Local |
| --- | --- | --- |
| SQS turn queue + `AssistantTurnEntryPoint` Lambda | `ITurnQueue` | `ChannelTurnQueue`: a bounded `System.Threading.Channels` channel read by a `BackgroundService` in the host. It calls the same `AssistantTurnProcessor` the Lambda handler calls, so the turn loop has one implementation. A single reader runs turns one at a time. Queued turns are lost if the host stops, which is fine locally; the turn is marked failed on the next start |
| AppSync Events publishing | `IRealtimePublisher`, used by `IChangeNotifier` and the assistant worker | `LocalRealtimeHub`: in-process, served to the browser over SSE at `GET /api/realtime?channel=…`. It checks the same JWT and the same channel rules as the realtime authorizer (`/households/{own id}`, `/users/{own id}/turns`) |
| AppSync subscription in the browser | `web/src/realtime` client | Chosen from `GET /api/config`: the AppSync WebSocket in the cloud, `EventSource` on `/api/realtime` locally. Same channel names and message shapes, so `useHouseholdChanges` and the chat don't care which |
| S3 imports bucket + presigned URLs | `IFileStore` | `LocalFileStore` under the data folder (`--data`). `upload-url` returns a short-lived signed URL to `/api/local/files/{key}` that accepts the PUT with the same 10 MB check, so the browser's upload code is the same |
| PDFs sent to Claude as a presigned S3 link | `IFileStore.ClaudeSource` | Anthropic's servers can't reach localhost, so locally the worker reads the file from disk and sends it as base64. The phone still uploads it only once; the re-sending happens from the host |
| EventBridge Scheduler + `ExpirySweepEntryPoint` | `ExpirySweep` | A hosted timer every 10 minutes calling the same class (today's `System.Threading.Timer`) |
| EventBridge Scheduler (every minute) + a notifications Lambda | `NotificationWorker.RunAsync` | A hosted timer every minute (built already; see "Web push" in phase 4) |
| SSM parameters | `IConfiguration` | Environment variables and `dotnet user-secrets` |
| Google/Apple sign-in | — | Real Google and Apple sign-in work locally (see "Signing in locally"). A dev sign-in is there too for everyday work and tests |
| Managed Postgres | — | Postgres in a local Docker container, from a `docker-compose.yml` in the repo (`postgres:16`, port 5432, a named volume so data survives restarts). The connection string is in `appsettings.Development.json`; the host applies pending migrations at startup |
| CloudFront on one origin | — | The Vite dev server proxying `/api`, as today, or Kestrel serving the built `wwwroot` |

**Signing in locally:**
- **OAuth redirects pass through the user's browser, not from Google's or Apple's servers to ours.** So the provider never needs to reach the host. The only server-to-provider calls are outbound: exchanging the code and fetching signing keys. A host on localhost or on the tailnet works as long as the browser can reach it.
- **Use separate dev registrations:** a "Family Playbook (dev)" Google OAuth client and a dev Apple Services ID, so dev redirect addresses never sit on the production clients. Their IDs and secrets go in user secrets, like the Claude key.
- **Google on this PC:** Google allows plain `http://localhost` redirect URIs. Register `http://localhost:5173/api/auth/google/callback` (through the Vite proxy) and `http://localhost:5280/api/auth/google/callback` (Kestrel serving the build). Chrome and Firefox accept `Secure` cookies on `localhost`, so the `SameSite=None; Secure` state cookie still works.
- **Google from a phone, and Apple anywhere:** use the Tailscale HTTPS address that `tailscale serve` already gives the PC, for example `https://stev-pc.tail48e030.ts.net:8443/api/auth/{google|apple}/callback`.
  - Apple rejects `localhost`, IP addresses and plain http in Return URLs, but a real https domain on the tailnet is fine. Google accepts it because `ts.net` is a public domain.
  - It can stay tailnet-only (`serve`, not `funnel`): Apple's `form_post` callback is a form the browser submits, so only the user's device has to reach it.
  - If Apple's console asks to verify the domain by fetching a file from it, turn on `tailscale funnel` for that check, then turn it off.
  - This is also how the installed iPhone and Android apps get tested against a local host (phase 4).
- Apple needs a paid Apple Developer account, a Services ID with Sign in with Apple enabled, and a `.p8` key. Locally the `.p8` path, key ID and team ID come from user secrets.
- The host builds redirect URIs from a configured `PublicBaseUrl`, not from the request's `Host` header. Set it to whichever address you sign in through: localhost, or the Tailscale name.
- **Dev sign-in** (`POST /api/auth/dev`, only when `ASPNETCORE_ENVIRONMENT=Development`, and refused unless the request comes from loopback) signs in as a seeded user and household. It issues the same JWT and refresh cookie as real sign-in, for everyday work, tests and the CI smoke test.

**The Claude key locally:**
- Set `ANTHROPIC_API_KEY` before starting the host: `$env:ANTHROPIC_API_KEY = "sk-ant-…"` for one PowerShell session, `setx ANTHROPIC_API_KEY "sk-ant-…"` to keep it for the user, or `dotnet user-secrets set ANTHROPIC_API_KEY "sk-ant-…" --project src/Homebase.Host`.
- It's the name the C# SDK reads by default. In the cloud, the worker loads the SSM parameter into the same setting at startup, so the code reads one setting in both modes.
- If it's missing, the host still starts and the calendar works. Assistant turns are refused with "The assistant isn't set up: set ANTHROPIC_API_KEY and restart", shown in the chat pane. The key is never logged and never sent to the browser in either mode.
- The Settings → Assistant key screen goes away (phase 2c), so this is the only way to give the local host a key.

**Order of work:**
1. Get the local version running end to end first: phases 1–3 against the local implementations above (Postgres in Docker, the channel queue, the local hub, files on disk, dev sign-in, the key from the environment), and the phase 4 PWA pieces that don't need a public address.
2. Only then write the AWS implementations (`SqsTurnQueue`, `AppSyncRealtimePublisher`, `S3FileStore`, SSM loading, the Lambda entry points) and the CDK stack, in phase 6.
3. Keep local mode working afterwards. CI runs the tests and a local smoke test: start the host, dev sign-in, create an event, and run an assistant turn against a fake Claude client through the channel queue and the local hub.

### Phase 1: cloud host foundation

- Retarget `Homebase.Host` to `net10.0` and add `Amazon.Lambda.AspNetCoreServer`.
  - Add `LambdaEntryPoint : APIGatewayHttpApiV2ProxyFunction`, as in Contactify.
  - Keep a Kestrel `Program` for running locally.
  - Remove `TrayContext`, the `UseWindowsForms` setting, loopback-only binding, `--no-tray`/`--no-browser`, the token and pairing code, and `HouseholdSettings.PublicUrl`. Keep `--data`: in local mode it's where `LocalFileStore` keeps imports.
- Add EF Core with Npgsql, and a `HomebaseDbContext`. (Compiled models were dropped; see "Changed while building".)
- **Migrations are always scaffolded, never written by hand** (the same rule as Contactify):
  - Create every migration with `dotnet ef migrations add <Name> --context HomebaseDbContext --output-dir Migrations`, through a `build-and-migrate.ps1` script like Contactify's (build, optionally add a migration, then `database update`).
  - Never create a migration `.cs` file by hand. The `[Migration("…")]` attribute lives in the generated Designer file; without it `database update` silently skips the migration, and the model snapshot drifts.
  - To add custom SQL (for example a `jsonb` GIN index, or the `Seq` sequence), edit the generated `Up`/`Down` with `migrationBuilder.Sql(…)`. Don't start a fresh file.
  - **One configuration file per entity:** each entity gets its own `IEntityTypeConfiguration<T>` class in its own file, named after it (`Data/Configurations/CalendarDocConfiguration.cs`, `HouseholdConfiguration.cs`, …). Keys, indexes, column types, query filters and constraints go there, not in attributes on the entity and not inline in `OnModelCreating`. `OnModelCreating` only calls `ApplyConfigurationsFromAssembly`. When an entity changes, update its configuration file in the same change, before scaffolding the migration.
  - Locally the host applies pending migrations at startup. In the cloud they run as a deploy step, never from a Lambda cold start.
- **Register services once.** Contactify registers its services in three separate startup files (`Program.cs`, `Startup.cs`, `SqsStartup.cs`), and the worker's copy has gone missing dependencies at runtime. Here every entry point (the Kestrel `Program`, the API Lambda, the turn worker, the sweep, the realtime authorizer) and the local `BackgroundService` call one `AddHomebaseServices(mode)`. A test resolves each handler's dependency graph in both modes.
- **Audit model**, ported from Contactify:
  - `Data/Shared/Entities/IEntityBase.cs` and `EntityBase.cs`: `CreatedByUserId`, `CreatedAtUtc`, `UpdatedByUserId`, `UpdatedAtUtc`.
  - `ISoftDeletableEntity` if needed. Calendar deletes currently go through the change log and undo, so soft delete probably isn't needed.
  - `AuditableEntitySaveChangesInterceptor`, registered as scoped and added in `AddDbContext`.
  - **Adaptation:** add `IHouseholdEntity { long HouseholdId }`. The interceptor fills in `HouseholdId` for added rows from the current user's household, and **throws** if a modified row's `HouseholdId` doesn't match. Add a global query filter on `HouseholdId` too. Together these stop one household's data leaking into another's.
  - Don't port Contactify's `.HasMaxLength(450)` on the `CreatedByUserId`/`UpdatedByUserId` number columns. It's a leftover from when they were strings.
- **Current user:**
  - `ICurrentUserService`: `UserId`, `HouseholdId`, `Role`, `IsAuthenticated`, `User`, `Principal`, `SetUser`.
  - `CurrentUserService` reads these from the request's claims.
  - `SystemCurrentUserService` (the counterpart of Contactify's `SqsCurrentUserService`) is for the scheduled sweep and the import job. `UserId = null` means "system", and `HouseholdId` is set for each household as it's processed.
- **Logging:**
  - Port `ICallSiteLogger<T>`/`CallSiteLogger<T>`, registered as `AddTransient(typeof(ICallSiteLogger<>), typeof(CallSiteLogger<>))`.
  - Use `builder.Logging.AddJsonConsole()`; Lambda sends console output to CloudWatch.
  - Port `CurrentUserMiddleware`: load the user, return 403 if the account is inactive, call `SetUser`, and open a log scope with `UserId`, **`HouseholdId`** and the Lambda `AwsRequestId`.
  - **Privacy rule:** never log calendar content (event titles, notes, children's names, imported files) or emails above Debug. Contactify logs emails at Information; don't carry that over.
  - Read the client IP from CloudFront's `CloudFront-Viewer-Address` header, or from the API Gateway request context. Don't trust the first `X-Forwarded-For` value as sent, which is what Contactify does and clients can fake.

### Phase 2: move the store to EF Core, without the in-memory cache

- Entities, each with `EntityBase` and `IHouseholdEntity`:
  - `Household`, whose row is the per-household write lock;
  - `CalendarDoc (HouseholdId, Kind, DocId, Json)`, unique on `(HouseholdId, Kind, DocId)`;
  - `ChangeLogEntry (HouseholdId, Seq, Json)`.
  
  `notes.md` becomes a `CalendarDoc` of kind `notes`.
- Add **`UserId` to `ChangeEntry`** next to `Actor`. The history and Review tab can then say "Sarah's assistant moved swim practice". When the assistant makes a change through the tools endpoint, it runs under that user's session, so the audit fields hold the user's ID and `Actor` = `Assistant`.
- Split `CalendarStore` into:
  - a **loader**: one query that builds the existing in-memory dictionaries for a household, scoped to the request;
  - a **unit of work**: start a transaction, lock the household row, reload, apply the change, write the changed docs and the change log entry, then commit.
  
  Reads skip the lock.
- Replace `EventHub` and `CalendarStore.Changed` with an **`IChangeNotifier.Notify(householdId, seq)`**. The unit of work calls it **after the commit**, outside the row lock, so a slow publish can't hold up other writes. If the publish fails, log a warning and carry on: devices catch up when they next poll.
  - The notifier publishes through `IRealtimePublisher` (decision 11). In the cloud that's `AppSyncRealtimePublisher`: one HTTP POST to the AppSync Events publish endpoint, signed with IAM credentials. Locally it's `LocalRealtimeHub`, so local devices get updates right away too.
  - Tests use an in-memory publisher that records what was sent.
  - How devices find out about changes is in phase 3, "Seeing other people's changes".
- **The assistant's display tools** (`show_date`, `set_filter`, `highlight`):
  - Stop using `AssistantTools.UiCommand`.
  - The tool returns the command, for example `{ "ok": true, "ui": { "type": "show_date", "payload": { … } } }`. The assistant worker publishes it on the user's turn channel (phase 2c), and the browser applies it.
  - Today these commands go to every open calendar. In the cloud that would let one parent's assistant move the other parent's view, so they must reach only the user who asked.
  - Also remove the unused `tool` event, which `ToolRunner.ToolCalled` publishes but nothing listens to.
- **Undo and history use the `ChangeLog`, which is the user-facing record. The audit fields are the row-level record.** Keep both.
- **Imports and attached documents.** See "Attached documents" below.
- Proposal expiry: add an `ExpirySweepEntryPoint` handler built from the same package, run every 10 minutes by EventBridge Scheduler. It finds households with open proposals (`ChangeLog`/`CalendarDocs` of kind `proposal`), runs `ProposalService.ExpireStale()` for each under `SystemCurrentUserService`, and writes the expiries to the `ChangeLog`. It then calls `IChangeNotifier` so open devices update. It also settles and deletes import files (phase 2b, "Retention").
- Time zone: when a household is created, use the browser's `Intl.DateTimeFormat().resolvedOptions().timeZone`. Make `HouseholdTime.FindZone` log a warning and fail rather than quietly falling back to Local, which is UTC on Lambda. Don't enable `InvariantGlobalization`, so that existing Windows zone IDs still convert to IANA IDs through ICU.
- Tests: run `Homebase.Core.Tests` against Postgres in Testcontainers. Add tests that:
  - one household can't read or write another's data;
  - two simultaneous writes to the same household are applied one after the other;
  - a request starting from a fresh instance with nothing cached returns the same results.

### Phase 2b: attached documents (imports)

Today every attached file is saved to `imports/` forever, and the original goes up uncompressed. Images and PDFs go to Claude inline as base64 from the browser and stay in the chat history.

**Which files are accepted**

| Type | How Claude gets it | Stored copy |
| --- | --- | --- |
| Images (png, jpg, gif, webp) | Shrunk by `shrinkImage`, sent as an image block | The shrunk copy |
| HEIC | Can't be decoded outside Safari. Uploaded as-is, and the user is told Claude can't read it (iPhones usually convert to JPEG when picking a photo) | Original |
| PDF | A base64 `document` block, after the checks below | Original |
| **Word `.docx` (new)** | Converted to HTML in the browser with `mammoth.js` and sent as text, the way `.ics`/`.txt`/`.csv` are today. Text and tables survive; embedded images and exact layout don't, so the user can export to PDF if those matter | Original |
| Word `.doc` (old format) | Refused with "Save it as PDF or .docx and try again". There's no good converter that runs in the browser | Not uploaded |
| **Excel `.xlsx`/`.xls` (new)** | Converted to CSV in the browser with SheetJS, one block per non-empty visible sheet, and sent as text. Read with `cellDates: true` so date cells arrive as dates, not Excel serial numbers. Formulas are sent as their last calculated values | Original |
| `.ics`, `.txt`, `.csv`, `.eml` | Inlined as text, as today | Original |

- Add `.docx`, `.xlsx` and `.xls` to `accept` in `Composer.tsx` and to `ImportExtensions`.
- Load `mammoth.js` and SheetJS only when such a file is attached, and run the conversion in a web worker so a large file doesn't freeze the page. Install SheetJS from `cdn.sheetjs.com`; the npm registry copy (`xlsx@0.18.5`) is old and has known security issues.

**Size limits for files sent as text** (Word, Excel, `.txt`, `.csv`, `.eml`, `.ics`). Today `userContent` inlines text files with no limit (`apiChat.ts:257`). Text costs tokens on every tool round (up to `MAX_ROUNDS` = 25 per turn), and a huge file can freeze or crash the browser while it's converted. Two checks, both in the browser:

| Check | Limit | Why |
| --- | --- | --- |
| File size, before conversion | `.docx` 10 MB (mostly embedded images, which are dropped); `.xlsx`/`.xls` 5 MB (SheetJS holds the whole workbook in memory, many times the file size); text files 1 MB | Stops parsing a file that would freeze the page |
| Converted text, per file | 100,000 characters (about 25,000 tokens) | Keeps each round's cost and the context reasonable. A family schedule is far smaller than this |
| Converted text, per message | 200,000 characters across all attachments | Several files at once can't add up past the long-prompt price threshold |

- Clean the text before measuring it:
  - Excel: drop empty rows and columns, hidden sheets, and sheets with no data.
  - Word: send `mammoth`'s HTML with images and styling attributes removed, keeping only table and heading tags.
- **Over a limit, refuse; never cut the text off quietly.** A truncated schedule would make Claude miss events without anyone noticing. Nothing is uploaded, and the user is told what to do:
  - Word: "This document is too long for the assistant. Send the pages you need as a PDF or a screenshot."
  - Excel: name each sheet with its size: "This workbook is too large. Save just the sheet you need (Fall schedule: 8,000 characters; Rosters: 240,000) and try again."
- Later, if workbooks with several sheets turn out to be common, a sheet picker could replace the message.
- Converting Word files to PDF on the server (for example LibreOffice in a Lambda container) would keep the layout. It's a heavy addition for this one need, so leave it unless text-only conversion turns out not to be good enough.

**Images:** shrink in the browser before uploading with one `shrinkImage` helper: 2576 px long edge, PNG kept for screenshots, JPEG for photos. The same output goes to Claude. This is still required, because the Claude API allows at most 10 MB of base64 (about 7.5 MB of raw file) and 8000 px per side per image, and a 48 MP phone photo breaks both. Contactify's `browser-image-compression` approach is deliberately not ported; the reasons are in `IMAGE_SHRINKING_DECISION.md`.

**Each turn sends the attachments again on every tool round.** One import turn often takes several rounds: read the calendar, check members, propose events. Today every round re-sends the whole history, base64 attachments included. A 30 MB PDF becomes about 40 MB of base64 per round; over 8 rounds that's roughly 320 MB uploaded from a phone, and 30–60 seconds of uploading per round on mobile data. Prompt caching lowers the token cost of rounds after the first, but not the bytes sent. Three changes fix this.

1. **Send PDFs to Claude as a link to the S3 copy, not inline.** The phone uploads each file **once in total**: to S3, which it does anyway for storage.
   - Each round sends `{ type: "document", source: { type: "url", url } }`, where `url` is a presigned S3 GET valid for about an hour. Anthropic's servers fetch the file from S3; the phone sends only the link.
   - No copy of the file is kept at Anthropic and nothing needs cleaning up there. The link simply expires.
   - Images stay inline: after `shrinkImage` they're about 0.5–1.5 MB. Text and `.docx` stay inline as text.
   - The PDF docs confirm that every active model supports PDFs passed by URL on the first-party Claude API. Bedrock and Google Cloud accept base64 only, so this would need revisiting if Homebase moved to Bedrock.
   - **Check before building:** that presigned S3 URLs fetch reliably, including Anthropic's servers reaching them before the link expires. If not, fall back to the **Files API**: upload once per file with `client.files.upload`, send `source: { type: "file", file_id }` on every round, and delete the file when the chat is cleared or closed (not at the end of each turn). On startup, delete any leftover `homebase-`-prefixed files older than a day. This still means one upload per file, but a second one from the phone in addition to S3.
2. **Attachment size limits.** See "Attachment size limits" below.
3. **Remove attachments from the history once the turn ends.** Replace each attachment block with a short note: `[imported earlier: <name>, import <id>]`. Claude already has the extracted proposals by then. This applies to images, PDFs and inlined `.docx`/text alike. Later turns then don't re-send the file, or pay for it again, and a long PDF can't push every later round past Haiku 5.5's 100K-token long-prompt price. If a later question needs the file again, the worker can re-attach it with a fresh presigned link, which uploads nothing from the phone. Since the assistant now runs on the server (phase 2c), the worker applies all three of these.

**Attachment size limits.** Homebase isn't a file store: files are only kept so Claude can read them and the reviewer can see the source. So one set of limits covers both, replacing today's 30 MB limit per file.

| Limit | Value | Measured on |
| --- | --- | --- |
| **Per message** | **10 MB in total** | What's uploaded, after `shrinkImage`. That's about 8–15 phone photos, or one large PDF |
| Per file | 10 MB | The same |
| PDF pages | 50 per PDF, with a warning above 20 | The page count from `pdf.js`, loaded only when a PDF is attached. Every page is billed as both text and an image |
| Text sent to Claude | See the Word/Excel/text table above | The converted text |
| **Per household, stored** | **1 GB** across imports not yet deleted | The sum of `Import.SizeBytes` |

- The browser checks the per-message, per-file and page limits as files are attached and greys out Send while over: "Attachments are 14 MB; the limit is 10 MB per message. Remove some or send them separately."
- The server enforces the same per-file limit in the presigned upload (`content-length-range`). `upload-url` refuses once the household's quota is used: "Your household's stored files are full. Older sources are removed 30 days after they're reviewed." With 30-day retention, a family would need to upload several hundred MB a month to reach it. Mostly the quota stops one account filling the bucket.
- **No limit per chat.** Once a turn ends, its attachments become a note in the history, so earlier files cost nothing in later rounds (point 3 above), and each file is uploaded only once. A chat-wide total would also be easy to get around by starting a new chat. The per-message limit is what bounds each round, and the household quota bounds storage.
- **Over a limit, nothing is uploaded.** Real school and club PDFs, schedules and newsletters are almost always well under these limits. Otherwise the user is told how to shrink it: send the pages they need, a screenshot, or one sheet.

**Upload flow:**
- `POST /api/imports/upload-url` creates an `Import` row with status `pending` and returns a presigned S3 PUT for `households/{id}/imports/{importId}{ext}`. It checks the extension against `ImportExtensions`, the household's 1 GB quota, and limits the size to 10 MB with a `content-length-range` condition on the presigned upload. The key uses the import ID, not the user's file name.
- `POST /api/imports/complete` checks the object exists, records its size and sets the status to `uploaded`.
- New entity `Import`, with `EntityBase` and `IHouseholdEntity`: `ImportId, HouseholdId, S3Key, OriginalName, ContentType, SizeBytes, Status [pending|uploaded|settled|deleted], SettledAtUtc`.
- Proposals and events refer to the import by ID in `SourceRef` (today it's the path `imports/<name>`).
- `GET /api/imports/{id}` returns a short-lived presigned GET (or redirects to one) after checking the import belongs to the user's household. Files are never served from a public bucket.

**Retention.** This differs on purpose from Contactify, which deletes each file as soon as extraction finishes (`ExtractionJobProcessor.cs`, plus a 24-hour S3 lifecycle rule). Homebase can't do that, because the person reviewing a proposal needs the source next to it in `ProposalCard`. These files are school letters, medical appointment cards and children's schedules, though, so they shouldn't be kept indefinitely either.
- **Settled:** the expiry sweep marks an import `settled` once no pending proposal refers to it, meaning all its proposals were accepted, rejected or expired. An import that produced no proposals is settled one day after upload.
- **Deleted:** the sweep deletes settled imports from S3 **30 days** after `SettledAtUtc` and sets the status to `deleted`. The row stays as a record of where events came from.
- **Lifecycle backstop:** an S3 lifecycle rule expires anything under `households/*/imports/` after **90 days**. That covers presigned uploads that were never completed, and anything the sweep misses. The sweep also marks `pending` rows older than a day as `deleted`.
- **Missing files in the UI:** `SourceThumb` in `ProposalCard` and the "Added by" line in the event sheet show "source file no longer kept" instead of a broken image or link.
- **Deleting a household** deletes everything under `households/{id}/` as well as its rows.
- The 30- and 90-day periods are starting guesses; see open questions.

**Tests:**
- a user can't fetch another household's import;
- settling, deleting and the "no longer kept" display;
- the checks for `.doc`, oversized files and too many PDF pages;
- the Word, Excel and text-file limits: a file over the size limit isn't parsed, converted text over 100,000 characters (or 200,000 per message) is refused rather than cut off, and the Excel message names each sheet's size;
- Excel date cells arrive as dates;
- the 10 MB per-message total (after shrinking) and per-file limits, in the browser and in the presigned upload;
- `upload-url` refusing once the household's 1 GB quota is reached;
- the history note replacing an attachment;
- a PDF goes to Claude as a presigned link, and the phone uploads it only once (to S3).

### Phase 2c: the assistant runs on the server

Today `web/src/assistant/apiChat.ts` holds the key, calls Claude from the browser, keeps the chat history in memory, and runs tools through `POST /api/assistant/tools`. All of that moves to the server, so no key, and no way to call Claude directly, ever reaches the browser.

**How a turn runs:**
1. The browser sends `POST /api/assistant/turns` with:
   - the text;
   - the import IDs of attached files (already uploaded to S3, phase 2b);
   - the converted text of Word, Excel and text files (at most 200,000 characters, well under Lambda's 6 MB limit).
2. The API Lambda:
   - checks the attachment limits, the user's turn rate limit and the household's hard ceiling (below);
   - refuses if the user already has a turn running;
   - saves the user's message;
   - queues a job through `ITurnQueue` (SQS in the cloud, the in-process channel locally) and returns `{ turnId }` straight away.
3. The **assistant worker** runs the tool loop now in `apiChat.runTurn`. The loop lives in `AssistantTurnProcessor`; in the cloud it's called by a new `AssistantTurnEntryPoint` Lambda handler built from the same package with a 15-minute timeout, and locally by the `BackgroundService` reading the channel:
   - It uses the official C# SDK (`Anthropic` NuGet package, `client.Messages.CreateStreaming`).
   - It keeps today's settings: model `claude-haiku-5-5`, adaptive thinking, `effort: medium`, prompt caching, `MAX_ROUNDS` = 25, and the server-side refusal fallback.
   - Tools run **in-process** through `ToolRunner` under that user's `ICurrentUserService`. The audit fields therefore hold the user's ID with `Actor` = `Assistant`, and `POST /api/assistant/tools` is removed.
   - Images and PDFs go to Claude as presigned S3 links (`source: { type: "url" }`), so the worker never handles file bytes. Locally they go as base64 from disk, since Anthropic can't fetch from localhost.
4. **Streaming to the browser:** the worker publishes events to the AppSync channel `/users/{userId}/turns`:
   - text deltas, batched every ~250 ms so as not to send one message per token;
   - tool-call status lines;
   - display commands (`show_date`, `set_filter`, `highlight`), which now reach only the user who asked (phase 2's per-browser rule);
   - `done` or `error` with the turn's cost.
   
   The realtime authorizer allows subscribing to `/users/{own id}/…` as well as the household channel.
5. **Reconnecting:** an installed iPhone app can be suspended mid-turn. The turn keeps running on the server and every message is saved, so when the app comes back it loads the conversation with `GET /api/assistant/conversations/current` and resubscribes.
6. **Stop button:** `POST /api/assistant/turns/{id}/cancel` sets a flag. The worker checks it between stream events and tool rounds.

**Chat history moves to Postgres:**
- `Conversations (ConversationId, HouseholdId, UserId, …)` and `ConversationMessages (ConversationId, Seq, Role, ContentJson jsonb, Usage)`, with `EntityBase` and `IHouseholdEntity`. Each person's conversations are their own; other household members can't read them.
- The phase 2b rule of replacing attachments with a note after their turn is applied by the worker when it saves the turn. Messages store import IDs, and links are signed fresh for each request.
- "New chat" starts a new conversation. Delete conversations after 30 days without activity, like import files.
- Thinking blocks are saved exactly as returned and sent back unchanged in later rounds of the same turn.

**Who pays, and limits:**
- **Decided: one service key, and no budget per household.** Households don't bring their own keys, and there's no monthly cost limit for users to run into.
- **Why no budget:** on Haiku 5.5 (from `apiCost.ts`: $0.10 input, $0.50 output, $0.01 cache read per million tokens) a typical turn costs well under a cent:
  - ~15–30K prompt tokens per round, mostly cache reads;
  - ~1K output tokens per round;
  - a few rounds per turn;
  - about $0.003–0.005 a turn, or ~$0.01 with a 20-page PDF.
  
  Reaching $2.50 a month would take ~500 turns, about 17 every day, which a family won't do.
- **What still applies:** these protect against bugs and abuse, not normal use. A free Claude endpoint is worth abusing as a general chatbot. The worst case per turn is bounded by `max_tokens` × 25 rounds, plus the 5× long-prompt price above 100K tokens.
  - **A turn rate limit per user** (for example 30 turns an hour), refused with a clear message.
  - **Usage tracking:** `HouseholdUsage (HouseholdId, Month, CostUsd, InputTokens, OutputTokens, CacheReadTokens, Turns)`, updated by the worker after every Claude call, with costs calculated by the prices from `apiCost.ts`, which moves to C#.
  - **An alert to the operator, not the family,** when a household's month passes a threshold such as $2.50 (a CloudWatch metric from the worker plus an alarm), so unusual use gets looked at.
  - **Lower `max_tokens`** from today's 64,000 to about 8,000–16,000. A calendar assistant never needs 64K of output in one round, and this caps the worst case per round.
  - **A hidden hard ceiling of $25 per household per month**, about 10× the alert threshold and far above anything a family reaches by normal use. It's not shown in the app and not a budget; it stops a hijacked or scripted account automatically instead of waiting for someone to act on the alert.
    - It's checked before a turn starts and again before each tool round, against `HouseholdUsage.CostUsd`. A turn that crosses it mid-way finishes its current round, then stops.
    - The message is "The assistant is paused for your household; we've been notified", without mentioning a cost limit. A second CloudWatch alarm notifies the operator when any household hits the ceiling.
    - The ceiling is a per-household setting with $25 as the default, so it can be raised for a household without a deploy. It resets on the 1st, UTC.
  - **A monthly spend limit in the Anthropic Console** as the backstop for the whole service.
- The cost counter in the chat can stay as information, fed from the `done` event, or be removed now that families don't pay.

**Privacy and logging:**
- The worker now sees everything sent to Claude, so the phase 1 logging rule applies: log turn IDs, token counts, cost, tool names and timings, never message text, tool inputs or file contents.
- No message content in CloudWatch above Debug.

**Frontend changes:**
- `apiChat.ts` becomes a thin client: send the turn, subscribe to `/users/{id}/turns`, render events.
- Remove `@anthropic-ai/sdk` from the web bundle, along with the key entry screen and any key in local storage.
- Converting Word and Excel files and shrinking images stay in the browser (phase 2b).

**Tests:**
- the worker loop against a fake Claude client: tool rounds, refusal fallback, cancel, the 25-round cap;
- a turn whose app disconnects mid-way finishes and can be reloaded;
- the turn rate limit, usage counting toward the right month, and the operator alert firing past the threshold;
- the $25 ceiling: a new turn is refused once it's reached, a turn crossing it mid-way stops after its current round, a household's own setting overrides the default, and it resets with the new month;
- one user can't subscribe to another's turn channel;
- no `x-api-key` or SDK code in the built web bundle.

### Phase 3: authentication and seeing other people's changes

- Tables:
  - `Users`, with audit fields;
  - `UserLogins (UserId, Provider, Subject)`, unique on `(Provider, Subject)`;
  - `RefreshTokens`, a straight port: stored hashed, rotated on every use, with reuse detection;
  - `HouseholdMemberships (UserId, HouseholdId, Role [owner|adult], MemberId?)`, where `MemberId` optionally links the account to a calendar `Member`;
  - `HouseholdInvites (HouseholdId, TokenHash, ExpiresAt, CreatedByUserId)`.
- Endpoints:
  - `GET /api/auth/{google|apple}/start` creates the state, nonce and PKCE values.
  - `GET /api/auth/google/callback` and `POST /api/auth/apple/callback` swap the code, check the ID token (signature against the provider's published keys, `iss`, `aud`, `exp`, `nonce`), then find, link or create the user.
  - Also `POST /api/auth/refresh` and `POST /api/auth/logout`, and `GET /api/auth/sessions` plus `DELETE` to list and sign out devices.
- Cache Google's and Apple's signing keys in a static field so they survive between requests on a warm Lambda. A cold start fetches them again, which is fine.
- Rules for finding, linking or creating the user: same as the Contactify plan, item 4. Apple sends the user's name only on the first sign-in, so save it then.
- Access token: an HS256 JWT with `sub`, `household_id` and `role`, valid 15 minutes, kept in memory in the frontend. The signing key comes from SSM, as in Contactify. Refresh token: an `HttpOnly; Secure; SameSite=Lax` cookie on the same origin. When the installed app opens, it calls `/api/auth/refresh` to get a fresh access token.
- **Seeing other people's changes (push signal plus polling fallback, decision 7):**
  - `GET /api/sync?since=<version>` returns `{ version, entities: [...], all }`: the entity kinds that changed since `version`, such as `event`, `member` or `proposal` (built in M2; see "Changed while building").
    - It answers from the `HouseholdWrites` key `(HouseholdId, Version)`; when nothing changed, it's one cheap query.
    - It doesn't return the changes themselves. The client refetches what it's showing, as it does today.
  - Every save response includes the new `latestSeq`, so a device doesn't fetch its own changes back.
  - **Subscribing:**
    - The AppSync Events API uses a **Lambda authorizer**. It checks our access JWT and allows a subscription only to `/households/{household_id}` and `/users/{sub}/turns` from the token's claims (the second carries the assistant's streamed turns, phase 2c).
    - The browser's `WebSocket` can't set headers, so the AppSync client sends the token in the connection's auth payload, as AppSync expects. It's the same 15-minute access token. AppSync checks it at connect and subscribe time, so the device reconnects with a fresh token after refreshing.
    - Only the server can publish. The publish path allows IAM auth only, and the API Lambda's role has permission to publish.
  - The frontend replaces `useLiveUpdates` with a `useHouseholdChanges` hook that:
    - subscribes while the app is visible and closes the socket when it's hidden;
    - on a `{ seq }` message newer than its own, fetches `/api/changes?since=`;
    - fetches **immediately** on `visibilitychange` to visible, window `focus`, `online` and every (re)subscribe, to catch up on anything missed;
    - polls every **5 minutes** while visible, as a safety net;
    - polls every **20 seconds** while visible but the socket is down, and reconnects with backoff;
    - bumps `version` when any entity changed, and also calls `reloadBoot` when a member, place, settings or proposal changed. That matches today's behavior and debounce.
  - **After its own edits**, the `api.ts` wrapper bumps `version` (and calls `reloadBoot` for boot entities) once the save succeeds. Today the app relies on the stream for this, so without it the screen wouldn't update after the user's own edit.
  - After an assistant turn that created proposals, fetch changes right away so the pinned proposals and Review tab update without waiting.
  - Rough cost per device-hour visible:
    - push: about 60 connection-minutes plus a few messages, much less than a cent;
    - safety polls: 12 requests;
    - compare 180 requests per device-hour for 20-second polling.
    
    Check current AppSync Events pricing when sizing.
- Keep `GuardOrigin` (reject state-changing requests from other origins) as extra CSRF protection on top of the cookie.
- Households:
  - The first sign-in creates a household and an owner membership, then onboarding runs.
  - The owner creates an invite link; whoever signs in through it joins as an adult.
  - Settings shows the household's people and devices.
- Frontend:
  - A sign-in screen with "Continue with Google/Apple".
  - In `api.ts`, retry once after refreshing if a request returns 401.
  - Replace `useLiveUpdates` (`EventSource`) with the polling hook, and apply display commands from tool results.
  - Upload imports to S3 with the presigned URL.
  - Remove the "Connect phone" QR.

### Phase 4: PWA

- **Name: Family Playbook.** The cloud version is renamed from Homebase, which is already a well-known staff-scheduling app (joinhomebase.com) and a likely trademark and app-store conflict.
  - Manifest `name` and store listing: **"Family Playbook: Family Calendar"**. The descriptor helps people searching for "family calendar".
  - Manifest `short_name` and iOS `apple-mobile-web-app-title`: **"Playbook"**. "Family Playbook" is 15 characters and would be cut off on the iOS home screen, which allows about 12.
  - Update the `<title>`, the sign-in screen, the app name and logo on the Google and Apple sign-in consent screens (set in their consoles), and the README.
  - Register the domain and handles once chosen (for example `familyplaybook.app`). Before launch, do a proper trademark search, beyond the availability check already done.
  - The code, repository and namespaces (`Homebase.*`) can keep their names for now. Renaming them is optional and separate from the product name.

- Icons:
  - PNGs at 192 and 512, plus a 512 maskable icon, in the manifest;
  - `apple-touch-icon` at 180;
  - `apple-mobile-web-app-capable` and status-bar meta tags.
- Service worker:
  - Cache only the app shell (built JS, CSS and fonts), refreshed on each new deploy.
  - **Never cache `/api/*`**, so calendar data and tokens never sit in the browser's cache.
  - Show an offline page when there's no connection. Read-only offline viewing of the calendar can come later.
- An install prompt, plus iOS instructions ("Share → Add to Home Screen").
- **Test on a real device**: Google and Apple sign-in starting inside the installed iPhone and Android apps, and returning to the app signed in. Also check that an installed iOS app resubscribes and catches up immediately when it comes back from the background.
- **Web push: built already in local mode; adjust it when converting.** Each person can turn on a morning summary
  of today and a reminder before leave-by time (Settings > Account > Notifications). Where it lives:
  `Homebase.Core/Notifications.cs` (what's due), `Homebase.Host/Notifications/` (`WebPushSender`: VAPID and
  aes128gcm with no library; `PushService`; `NotificationWorker`; `PushEndpoints`), `web/public/sw.js`, and the
  `PushSubscriptions` and `NotificationsSent` tables plus two columns on `HouseholdMemberships`. To change for the
  cloud:
  - **Scheduling:** `NotificationWorker` is a hosted timer. Run `RunAsync` from a Lambda on an EventBridge Scheduler
    rule every minute instead. A `NotificationsSent` row is written before each send, so overlapping runs don't send
    twice (the second insert fails on the key; catch that rather than logging a failed run).
  - **VAPID keys:** locally they're generated into `<data folder>/push/vapid.json`. In the cloud, put them in SSM
    (`Push:VapidPublicKey`, `Push:VapidPrivateKey`). Copy the existing keys across, or every device has to turn
    notifications on again.
  - **`Push:Subject`:** set it to the product's real contact (for example `mailto:support@<domain>`). Apple wants a
    working one; the default is a placeholder.
  - **Outbound access:** the notifications Lambda must reach the push services (`*.push.apple.com`,
    `fcm.googleapis.com`, Mozilla, Windows), so it needs a NAT if it runs in the VPC.
    `WebPushSender.IsPushEndpoint` only allows those hosts.
  - **One service worker:** the app-shell caching worker above and `sw.js` must be the same file (one worker per
    scope). Keep the `push` and `notificationclick` handlers.
  - **Icons and name:** notifications use `/icon-192.png` (part of the icons above), and the test notification is
    titled "Homebase". Rename it along with the rest.
  - Still to add: proposals waiting for review, and important-date reminders.

### Phase 5: bring existing households across

- The old host gets an "Export for Homebase cloud" option that downloads a bundle: the `docs` and `changes` rows, `notes.md` and `imports/`.
- The cloud gets "Import from family PC" during onboarding:
  - The bundle is uploaded to S3 with a presigned URL; it's too big to send to Lambda directly.
  - A Lambda then replays it into the new household, setting the import user as creator in the audit fields and keeping the `ChangeEntry` timestamps.
  - If replaying could take longer than 30 seconds, queue it on SQS, following Contactify's extraction-queue pattern.

### Phase 6: deployment

- A CDK stack modeled on `Contactify/infrastructure/lib/contactify-lambda-stack.ts`, with these resources:

| Resource | Details |
| --- | --- |
| S3 + CloudFront | The frontend, with SPA routing, and the `/api/*` route (decision 6) |
| HTTP API + API Lambda | `LambdaEntryPoint`; 1024–2048 MB; 30-second timeout |
| Imports bucket | Private S3 bucket (all public access blocked), keys under `households/{id}/imports/…`, with CORS for presigned PUT/GET from the app's origin. Lifecycle rule: expire `households/*/imports/` objects after 90 days, and clean up unfinished multipart uploads. The API and sweep Lambdas may read, write and delete under `households/*` |
| `ExpirySweepEntryPoint` Lambda | Run by an EventBridge Scheduler rule |
| Notifications Lambda | `NotificationWorker.RunAsync`, run every minute by an EventBridge Scheduler rule; reads the VAPID keys from SSM; needs outbound HTTPS to the push services |
| Assistant turn queue + `AssistantTurnEntryPoint` Lambda | SQS queue with a dead-letter queue and `maxReceiveCount` 1, so a failed turn isn't run twice and tools aren't applied twice. Lambda timeout 15 minutes, queue visibility timeout longer than that. Reserved concurrency caps the number of turns running at once. Only this Lambda can read the Claude key, and it may publish to AppSync |
| AppSync Events API | A `households` channel namespace. Subscribing uses the JWT Lambda authorizer; publishing is IAM-only, and the API and sweep Lambdas get permission to publish. Optionally a custom domain such as `realtime.<domain>` |
| Realtime authorizer Lambda | Checks the access JWT and limits subscriptions to the user's own household channel. A small handler built from the same package |
| SSM SecureString parameters | DB connection string, JWT signing key (also read by the realtime authorizer), Google client secret, Apple .p8 key, Apple key ID and team ID, **Claude API key** (readable only by the assistant worker) |
| CloudWatch | Log groups with a set retention period. Alarms on the worker's per-household cost metric: one at $2.50 a month (look into it) and one when a household hits the $25 ceiling (assistant paused) |

- Cold starts: turn on SnapStart for the API Lambda if the .NET 10 managed runtime supports it. If not, publish ReadyToRun. Avoid costly work in `Program` startup, and load keys and settings lazily.
- Set reserved concurrency on the API Lambda. That caps cost and also caps Postgres connections.
- Write the AWS implementations of the local-mode interfaces: `SqsTurnQueue`, `AppSyncRealtimePublisher`, `S3FileStore` (presigned PUT/GET, URL sources for Claude), loading SSM parameters into configuration, and the Lambda entry points. Local mode stays the default when not running on Lambda.
- Update the README: remove the Tailscale, tray and phone-pairing sections, and describe local development: `docker compose up` for Postgres, `ANTHROPIC_API_KEY` in the environment, Kestrel + Vite, and dev sign-in.

## Open questions

- How long to keep import files: 30 days after settling, with a 90-day S3 backstop, are starting guesses. Should a household be able to "keep this source" on an event, or turn retention off?
- Is text-only `.docx` conversion good enough, or will layout-heavy Word documents (tables of dates with merged cells, embedded images) need conversion to PDF on the server?
- Should a household be able to have more than one owner, and can an owner leave?
- The turn rate limit (30 an hour is a placeholder) and the operator alert threshold ($2.50 a household per month).
- Local mode is kept for development (decision 11). Should it also be offered to families who want to self-host, which would need a real sign-in that works without Google/Apple, or stay a developer tool?
- Which Postgres provider to use, and whether its pooler supports the prepared statements EF Core/Npgsql use (if not, set `No Reset On Close`/`Max Auto Prepare=0`).
- Contactify plan, item 5 (signing in with a login that already belongs to another account) doesn't apply, since there are no guests. The household equivalent does: someone opens an invite while already in another household.
