# Homebase on AWS

A C# CDK app (`src/Homebase.Infra`) that deploys Homebase serverless, with no domain of its own.

```
browser ──https──▶ CloudFront  https://dxxxx.cloudfront.net
                     ├─ /*      ▶ S3 (the built web app)
                     └─ /api/*  ▶ HTTP API ▶ API Lambda (the ASP.NET app)
browser ──wss────▶ AppSync Events (realtime: household changes, streamed assistant replies)
API Lambda ─▶ SQS ─▶ turn worker Lambda ─▶ Claude, reply published to AppSync
EventBridge ─▶ sweep Lambda (every 10 min), notifications Lambda (every minute)
deploy ─▶ migrate Lambda (EF Core migrations, before the API is updated)
```

Every function runs the same package, `src/Homebase.Host` published for Lambda. Each one picks its job from
`HOMEBASE_ROLE` (see `src/Homebase.Host/Cloud/LambdaHost.cs`). Outside Lambda the host still runs in local mode,
exactly as before.

## How HTTPS works without a domain

- **CloudFront provides it.** Every distribution gets a `dxxxx.cloudfront.net` name with AWS's own certificate, free and
  renewed automatically. The page and its API share that one https origin, so the refresh cookie is first-party, no
  CORS is needed, and the same-origin check on writes keeps working.
- **CloudFront to API Gateway is https too.** API Gateway's `execute-api` name has its own AWS certificate.
- **API Gateway's address stays public, but direct requests are refused.** It can't be switched off without a custom
  domain, so CloudFront adds a secret `X-Origin-Verify` header (the stack's UUID) and the API rejects anything without
  it.
- **AppSync realtime uses its own AWS address and certificate** (`wss://…appsync-realtime-api…`).
- **Imports use S3's own https address**, through presigned URLs.
- **Adding a domain later:** an ACM certificate in us-east-1 plus `DomainNames` on the distribution. Then change
  `Auth/PublicBaseUrl` and the Google/Apple redirect URIs.

## One-time setup

1. **AWS CLI credentials** for the account, then bootstrap it for the CDK once: `npx aws-cdk@2 bootstrap`.
2. **Postgres.** Any managed Postgres reachable from the internet over TLS (Neon, Supabase, RDS with public access, …).
   - The functions run outside a VPC, so there's no NAT cost.
   - Every Lambda instance holds its own connections, so keep the pool small. Use the provider's pooler if it has
     one, with `No Reset On Close=true;Max Auto Prepare=0` if that pooler doesn't support prepared statements.
3. **Settings in SSM Parameter Store**, under `/homebase/config/…`. The path maps to the setting:
   `/homebase/config/Auth/JwtSecret` becomes `Auth:JwtSecret`. Use plain `String`: a `SecureString` costs a KMS call per value on every cold start (`use-plain-parameters.ps1` converts existing ones).

   ```powershell
   $p = "/homebase/config"
   aws ssm put-parameter --type String       --name "$p/ConnectionStrings/Homebase" --value "Host=…;Database=…;Username=…;Password=…;SSL Mode=Require;Maximum Pool Size=3"
   aws ssm put-parameter --type String       --name "$p/Auth/JwtSecret"            --value "<48+ random characters>"
   aws ssm put-parameter --type String       --name "$p/Auth/Google/ClientId"      --value "….apps.googleusercontent.com"
   aws ssm put-parameter --type String       --name "$p/Auth/Google/ClientSecret"  --value "…"
   aws ssm put-parameter --type String       --name "$p/Auth/SignupCode"           --value "…"   # optional: without it, invites only
   aws ssm put-parameter --type String       --name "$p/Push/Subject"              --value "mailto:you@example.com"
   aws ssm put-parameter --type String       --name "$p/Push/VapidPublicKey"       --value "…"   # base64url
   aws ssm put-parameter --type String       --name "$p/Push/VapidPrivateKey"      --value "…"
   # Sign in with Apple (optional): Auth/Apple/ServicesId, Auth/Apple/TeamId, Auth/Apple/KeyId, and the .p8 itself:
   #   aws ssm put-parameter --type String       --name "$p/Auth/Apple/PrivateKey" --value (Get-Content AuthKey_XXXX.p8 -Raw)

   # The Claude key goes in its own folder. Only the turn worker can read it.
   aws ssm put-parameter --type String       --name "/homebase/assistant/ANTHROPIC_API_KEY" --value "sk-ant-…"
   ```

   - **Shortcut:** `.\infra\set-secrets.ps1 -ConnectionString "…"` sets the connection string and copies the Google
     client, signup code and Claude key from `%USERPROFILE%\.homebase\mine.env`.
   - **JWT secret:** for example `[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(48))`.
   - **VAPID keys:** to keep the phones already subscribed to the Docker instance, copy the pair from its
     `/data/push/vapid.json` (`docker exec homebase-mine cat /data/push/vapid.json`). New keys mean every device
     turns notifications on again.
   - **Don't create `Auth/PublicBaseUrl`.** The stack creates it, because it's the CloudFront address.
   - **Data Protection keys** go under `/homebase/dataprotection`. The API writes them itself.

## Deploy

```powershell
.\infra\deploy.ps1              # npm build, dotnet publish (linux-arm64), cdk deploy
.\infra\deploy.ps1 -SynthOnly   # build and synthesize only
```

The outputs give the app URL, plus the redirect URIs to register:
- **Google:** an authorized redirect URI, `https://dxxxx.cloudfront.net/api/auth/google/callback`.
- **Apple:** a return URL on the Services ID.

Migrations run during the deploy through a CDK trigger, before the API function is updated. A failed migration fails
the deploy.

`-c prefix=…` (or `-Prefix`) deploys a second, separate copy, for example `homebase-test`. Its settings go under
`/homebase-test/…`.

## Moving the Docker instance's data

Point a local `pg_dump` of `homebase_mine` at the new database with `pg_restore --no-owner`. Then deploy, so the
migrate function brings the schema up to date. The data folder's files (`/data/files`) go into the imports bucket under
the same keys: `aws s3 sync`.

## Running costs (one family)

- **Mostly free tier:** Lambda, API Gateway, SQS, EventBridge, AppSync Events (about $1 per million operations plus
  connection minutes) and CloudFront all stay near zero at this size.
- **The real costs** are Postgres (often a free tier with Neon or Supabase) and the Claude API.
- **The every-minute notifications run** is about 43,000 small invocations a month, inside Lambda's free tier.

## Not done here

- **No CloudWatch alarms yet.** The plan has alarms on the per-household assistant cost.
- **No reserved concurrency.** An account at the default concurrency quota can't reserve any. Once the quota is
  raised, cap the API and the turn worker to limit cost and Postgres connections.
- **No SnapStart or ReadyToRun.** Cold starts are about 1–2 s on the API.
