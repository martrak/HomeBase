# Security review — 2026-11-22

A review of the whole app (host, data layer, assistant, web UI, Docker setup), done by reading the code and
checking the live ports on the PC. The running instance was not attacked or tested from another device.

## Status

| # | Finding | Severity | Status |
| --- | --- | --- | --- |
| 1 | Postgres reachable from the LAN and the tailnet | Critical | **Fixed** (`b60f16e`); the leftover about the database user is still open |
| 2 | Anyone who can reach the instance can sign up | High | **Fixed in code**: starting a household needs `Auth:SignupCode`; without one (outside Development) only invites let anyone new in |
| 3 | Owners can't remove members or change roles | Medium | **Fixed in code**: the owner can remove people or make them adult/view-only; invites work once |
| 4 | Old family PC files can be read from any household | Medium | **Fixed in code**: the route is deleted and the importer no longer copies those files. The files already in the instance's `/data/imports` are still there |
| 5 | Dev build: mock sign-in lets anyone become any account | Medium (dev only) | **Fixed in code**: the stand-in only takes `@getfamilyplaybook.com` addresses |
| 6 | `/api/free-time` has no date-range limit | Low | **Fixed in code**: one year at most (the endpoint and the assistant's tool) |
| 7 | Refresh token rotation isn't atomic | Low | **Fixed in code**: one conditional update; a tab that loses the race within 15 s gets 409 and asks again |
| 8 | 500 errors return raw exception messages | Low | **Fixed in code**: a generic message and a trace ID; the exception is logged on the server |
| 9 | Realtime stream only checked when it opens | Low | **Fixed in code**: ends when its token runs out (`reauth`), and checks the membership every heartbeat |
| 10 | No rate limiting on public endpoints | Low | **Fixed in code**: 30 a minute per device on sign-in, the invite lookup and joining by code |
| 11 | Invite links and sign-in error text can mislead people | Low | **Fixed in code**: errors come back as fixed codes only; the invite screen names the household it joins, warns to go ahead only if you know the sender, and can be turned down |
| 12 | No HSTS; CSP allows inline styles | Low | **Fixed in code**: HSTS on https; `style-src 'self'` |

"Fixed in code" means it's in the working tree and the tests pass. The Docker instance runs the old build until it's
rebuilt.
| — | Ollama open on `0.0.0.0:11434` | Outside the app | Open |
| — | Apple callback blocked by the origin check | Bug, not security | Open |

## Critical

### 1. Postgres reachable from the LAN and the tailnet — fixed

`docker-compose.yml` published `"5433:5432"` on every interface. Port 5433 was open on the LAN IP and the
Tailscale IP. Windows has an inbound allow rule for "Docker Desktop Backend" on the Public profile, so other
devices could very likely connect. The `homebase` role is a superuser, and its password (`homebase-local`) is
in the repo. Anyone on the Wi-Fi or the tailnet could have read or changed every household in `homebase_mine`,
added themselves as an owner, and used `COPY … TO PROGRAM` to run commands in the container.

**Fixed:** the port is now `"127.0.0.1:5433:5432"` (commit `b60f16e`) and the container was recreated. The LAN
and Tailscale IPs now refuse connections. The database was backed up first, to
`%USERPROFILE%\.homebase\mine-20261122-155334.dump`.

**Leftover:** the database user is still a superuser, and its password is still the one in the repo (in
`docker-compose.yml`, `appsettings.Development.json`, `DesignTimeDbContextFactory` and the test setup). Only
programs on this PC can connect now, so this matters much less. The clean fix is a separate, non-superuser
database user for `homebase_mine` with its password in `mine.env`. That needs a restart of the instance.

## High

### 2. Anyone who can reach the instance can sign up

Sign-in has no allowlist. `Accounts.JoinAsync` gives any new Google account its own household as owner, and
each household gets a $25/month assistant ceiling (`AssistantOptions.DefaultCeilingUsd`) charged to
`ANTHROPIC_API_KEY`. Today only devices on the tailnet can reach the instance, which limits this. Sharing the
machine through Tailscale, turning on Funnel, or moving to the cloud plan would open it up.

**Fix:** a list of allowed emails, or only let an invite create an account.

## Medium

### 3. Owners can't remove members or change roles

A membership only ends when someone leaves on their own (`Accounts.LeaveAsync`). There's no endpoint to remove
someone, change their role, or disable their account. Invites can be used by any number of people for 7 days
(`TimesUsed` is counted but never limited). A leaked link or QR code gives permanent adult access that only a
database edit can take away.

**Fix:** an owner-only "remove member" endpoint (and changing roles), and a use limit on invites (single use by
default).

### 4. Old family PC files can be read from any household

`GET /api/imports/{name}` (`src/Homebase.Host/Web/WebApi.cs`) serves files from `{data}/imports` without
checking which household is asking. Anyone signed in, in any household, can fetch them if they know or guess a
file name. Combined with #2, that's anyone on the tailnet.

**Fix:** record which household owns each file and check it, or move the files under
`households/{id}/` keys like new attachments.

### 5. Dev build: mock sign-in lets anyone become any account

`devauth/config.json` marks every email as verified (`email_verified: true`), and `Accounts.SignInAsync` links
a sign-in to an existing account with the same verified email. Anyone who can open the dev build on the tailnet
(`tailscale serve` on 5173 and 8443) can type the owner's email and be signed in as that account. This matters
only while those serve entries are on and the dev database holds real data. Production refuses the mock
(`AuthOptions.MockAuthority`).

**Fix:** turn off the serve entries when not in use, or have the mock-provider path skip email linking.

## Low

### 6. `/api/free-time` has no date-range limit

The endpoint never calls `Range()`, so `From` and `To` can be anything. Recurrence expansion stops only at 60
years (`Recurrence.Starts`). A viewer (who is allowed this endpoint) can tie up CPU and memory on the single
host. The assistant's `find_free_time` tool has the same gap.

**Fix:** apply the same 400-day limit as `/api/agenda`.

### 7. Refresh token rotation isn't atomic

`RefreshTokens.RotateAsync` reads the token, then marks it used in a separate step. Two refreshes at the same
moment can both succeed, giving two valid tokens and getting around reuse detection. Two tabs refreshing one
after the other can trigger reuse detection and sign out every device.

**Fix:** a conditional update (`WHERE RevokedAtUtc IS NULL`) that only one request can win, and possibly a
short grace period for the token that was just replaced.

### 8. 500 errors return raw exception messages

`MapErrors` sends `ex.Message` for every error, including unexpected 500s, which can carry database or internal
details. (Seen during the fix: a Postgres error came back from the invite lookup.)

**Fix:** a generic message for 500s; keep the detail in the logs.

### 9. Realtime stream only checked when it opens

`/api/realtime` checks the token when it connects and then stays open. It keeps running after the token expires,
after the user leaves the household, and after the device is signed out. It mostly carries change signals and
the user's own assistant stream, so the exposure is small.

**Fix:** end the stream when the token expires (the client reconnects with a fresh one).

### 10. No rate limiting on public endpoints

The invite lookup, the auth start and refresh endpoints, and joining by code have no rate limits. Invite codes
are 50 bits, too many to guess, so this is extra protection only.

**Fix:** ASP.NET Core's rate limiter on `/api/auth/*`, `/api/invites/*` and the join endpoint.

### 11. Invite links and sign-in error text can mislead people

- A `/?invite=…` link shows the sign-in screen, and signing in joins that household. Someone could be led into
  a household that isn't theirs; only the household's name (which its owner chooses) is shown.
- `?signin_error=` text appears on the sign-in page exactly as written in the URL. It's rendered as plain text,
  so it can't run code, but it can say anything.

**Fix:** have the person confirm before joining, and show only known error codes, not free text from the URL.

### 12. No HSTS; CSP allows inline styles

Both are acceptable behind `tailscale serve`. Worth fixing before the cloud plan.

## Outside the app

- **Ollama** is published on `0.0.0.0:11434` with no authentication: the same LAN and tailnet exposure Postgres
  had. Bind it to `127.0.0.1` unless other devices need it.

## Not security, but it will break

- **Apple sign-in:** `GuardOrigin` refuses state-changing requests from other origins, and Apple's callback is a
  form POST from `https://appleid.apple.com`. Exempt `/api/auth/apple/callback` before turning Apple on.

## What's done well

- **Keeping households apart:** a query filter on every household table, a save interceptor that refuses writes
  to another household's rows, and explicit household IDs in `EfDocPersistence`. Conversations are per user.
- **Tokens:** access tokens accept only HS256 with a fixed issuer and audience. Refresh tokens are stored
  hashed, kept in HttpOnly cookies limited to `/api/auth`, and replaced on every use, with reuse detection.
- **Sign-in:** state and nonce checks, PKCE, an encrypted state cookie, and redirect URIs built from
  `PublicBaseUrl`, never the Host header.
- **Requests and pages:** writes need a matching Origin header; the content security policy blocks outside
  scripts and framing; viewers are held to read-only in the middleware.
- **File uploads:** the server decides the content type; upload and download links are HMAC-signed and expire;
  storage keys must match a strict pattern; files are served with `sandbox` and `nosniff`.
- **Assistant:** it can't apply changes without review, except event notes and the "important" flag when the
  household trusts those, which limits what instructions hidden in an attached file can do. It has a monthly
  cost ceiling and a per-user hourly limit.
- **Dependencies and secrets:** `npm audit` found 0 vulnerabilities; `dotnet list package --vulnerable` found
  none; git history has no Anthropic or Google secrets.

## Not covered

Not every calendar-store change and frontend component was read line by line, and the live instance wasn't
tested from another device.
