# Secrets to create in the AWS console

**Before you start:** create the database in Supabase's SQL editor: `create database homebase;`

AWS console → **Systems Manager → Parameter Store → Create parameter**. Region (top right): **us-west-2**, the database's region.
Type: **String**. A SecureString costs a KMS call per value on every Lambda cold start.

- [ ] `/homebase/config/ConnectionStrings/Homebase` (String)
      `Host=<pooler-host>;Port=6543;Database=homebase;Username=postgres.<project-ref>;Password=<password>;SSL Mode=Require;Maximum Pool Size=3;Max Auto Prepare=0;No Reset On Close=true`
      From Supabase → Connect → **Transaction pooler**.
- [ ] `/homebase/assistant/ANTHROPIC_API_KEY` (String): `sk-ant-…`

The Claude key is the same as in `%USERPROFILE%\.homebase\mine.env`.

## Already created (leave as they are)

- `/homebase/config/Auth/JwtSecret`
- `/homebase/config/Push/VapidPublicKey`
- `/homebase/config/Push/VapidPrivateKey`
- `/homebase/config/Push/Subject`
- `/homebase/config/Auth/Google/ClientId`
- `/homebase/config/Auth/Google/ClientSecret`
- `/homebase/config/Auth/SignupCode`

## After the deploy

- [ ] Google Cloud console → your OAuth client → add the authorized redirect URI from the deploy output
      (`https://<id>.cloudfront.net/api/auth/google/callback`).
