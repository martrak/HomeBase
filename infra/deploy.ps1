# Builds Homebase and deploys it to AWS with the CDK.
#
#   .\infra\deploy.ps1                 # build the web app and the Lambda package, then cdk deploy
#   .\infra\deploy.ps1 -SynthOnly      # build and synthesize only (no AWS changes)
#   .\infra\deploy.ps1 -Prefix homebase-test
#
# Needs: Node 22+, the .NET 10 SDK, AWS credentials for the target account (aws configure / aws sso login), and the
# account bootstrapped once for the CDK: npx aws-cdk@2 bootstrap. Settings and secrets go in SSM first: infra/README.md.
#   .\infra\deploy.ps1 -Region us-west-2 -Yes   # another region; -Yes skips the security-change approval prompt
#
# Deploy in the database's region: every query crosses the distance between the functions and Postgres.
param(
    [string]$Prefix = "homebase",
    [string]$Region = "us-west-2",
    [switch]$SynthOnly,
    [switch]$Yes
)
$ErrorActionPreference = "Stop"
$env:AWS_REGION = $Region; $env:AWS_DEFAULT_REGION = $Region; $env:CDK_DEFAULT_REGION = $Region
$repo = Split-Path -Parent $PSScriptRoot

Write-Host "== web app" -ForegroundColor Cyan
Push-Location "$repo\web"
try {
    # Only when missing: a running Vite dev server holds node_modules open.
    if (-not (Test-Path node_modules)) { npm ci --no-audit --no-fund; if ($LASTEXITCODE) { throw "npm ci failed" } }
    npm run build; if ($LASTEXITCODE) { throw "web build failed" }   # into src/Homebase.Host/wwwroot
} finally { Pop-Location }

Write-Host "== Lambda package" -ForegroundColor Cyan
$out = "$repo\artifacts\lambda"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
# Framework-dependent for the managed dotnet10 runtime, on ARM (Graviton). The web app isn't part of it: S3 serves that.
# ReadyToRun: compiled ahead of time, so a cold start doesn't spend seconds JIT-compiling its first request.
dotnet publish "$repo\src\Homebase.Host" -c Release -r linux-arm64 --self-contained false -o $out --nologo -p:GenerateDocumentationFile=false -p:PublishReadyToRun=true
if ($LASTEXITCODE) { throw "dotnet publish failed" }
if (Test-Path "$out\wwwroot") { Remove-Item -Recurse -Force "$out\wwwroot" }

Write-Host "== CDK" -ForegroundColor Cyan
Push-Location $PSScriptRoot
# npx writes notices to stderr; Windows PowerShell would stop on them. The exit code decides instead.
$ErrorActionPreference = "Continue"
try {
    if ($SynthOnly) { npx -y aws-cdk@2 synth -c prefix=$Prefix --quiet }
    elseif ($Yes) { npx -y aws-cdk@2 deploy -c prefix=$Prefix --require-approval never }
    else { npx -y aws-cdk@2 deploy -c prefix=$Prefix }
    if ($LASTEXITCODE) { throw "cdk failed" }
} finally { Pop-Location }
