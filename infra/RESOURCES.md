# What the stack deploys

One CloudFormation stack, `HomebaseStack`, in us-west-2 (next to the Supabase database).

## Addresses

- **App:** https://d3dgj66tfijtyn.cloudfront.net
- **Google OAuth client** (Google Cloud console → APIs & Services → Credentials):
  - Authorized redirect URI: `https://d3dgj66tfijtyn.cloudfront.net/api/auth/google/callback`
  - Authorized JavaScript origin: `https://d3dgj66tfijtyn.cloudfront.net`
  - Keep the tailnet entries for the Docker instance.

The address stays the same on future deploys. It changes only if the stack is deleted and created again.

## Front door

- **CloudFront distribution:** the `https://xxxx.cloudfront.net` address.
- **Two CloudFront functions:**
  - one passes the viewer's host and IP address to the API;
  - one sends app URLs to `index.html`.
- **Response headers policy:** the security headers (CSP, HSTS and so on).

## Storage

- **S3 bucket for the web app:** private, read only by CloudFront.
- **S3 bucket for imports and attachments:** private. Files expire after 90 days. It's **kept if the stack is deleted**.

## API

- **HTTP API (API Gateway):** passes requests to the API Lambda.
- **API Lambda:** the ASP.NET app.

## Background work

- **SQS queue for assistant turns**, plus a dead-letter queue for messages that fail.
- **Turn worker Lambda:** calls Claude.
- **Sweep Lambda:** run every 10 minutes by an EventBridge rule.
- **Notifications Lambda:** run every minute by an EventBridge rule.
- **Migrate Lambda:** run during each deploy by a CDK trigger.

## Realtime

- **AppSync Events API:** `households` and `users` channels.
- **Authorizer Lambda:** checks the sign-in token before a browser can connect or subscribe.

## Supporting pieces

- **An IAM role for each Lambda**, each allowed only what that function needs.
- **A CloudWatch log group for each Lambda**, keeping logs for one month.
- **One SSM parameter**, `Auth/PublicBaseUrl`, holding the CloudFront address. The other settings are created by hand
  (see `SECRETS.md`).
- **Helper Lambdas the CDK adds itself:** uploading the web app to S3, and running the trigger.

## Cost

At family scale everything is pay-per-use, so it should stay near the free tier. The Postgres database and the Claude
API are the real costs.
