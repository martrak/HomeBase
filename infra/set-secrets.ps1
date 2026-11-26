# Puts Homebase's secrets in SSM Parameter Store for the AWS deploy. Holds no secrets itself, so it's safe to commit:
#   - the database connection string is passed in (or asked for);
#   - the Google client, signup code and Claude key are read from the Docker instance's env file (mine.env).
#
#   .\infra\set-secrets.ps1 -ConnectionString "Host=aws-0-us-east-1.pooler.supabase.com;Port=6543;Database=homebase;Username=postgres.<ref>;Password=<password>;SSL Mode=Require;Maximum Pool Size=3;Max Auto Prepare=0;No Reset On Close=true"
#   .\infra\set-secrets.ps1            # asks for the connection string; leave it empty to keep the one already set
#
# Not handled here (already set once, see infra/README.md): Auth/JwtSecret, Push/VapidPublicKey, Push/VapidPrivateKey,
# Push/Subject. Running it again overwrites the values it sets.
param(
    [string]$ConnectionString,
    [string]$EnvFile = "$env:USERPROFILE\.homebase\mine.env",
    [string]$Prefix = "homebase"
)
$ErrorActionPreference = "Stop"

$vars = @{}
if (Test-Path $EnvFile) {
    Get-Content $EnvFile | Where-Object { $_ -match '^\s*([A-Za-z0-9_]+)\s*=(.*)$' } |
        ForEach-Object { $vars[$Matches[1]] = $Matches[2].Trim().Trim('"') }
} else { Write-Host "No ${EnvFile}: only the connection string will be set." -ForegroundColor Yellow }

if (-not $PSBoundParameters.ContainsKey('ConnectionString')) {
    $ConnectionString = Read-Host "Postgres connection string (Npgsql key=value form; empty keeps the current one)"
}

function Set-Param($Name, $Type, $Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { Write-Host "skipped: $Name (no value)" -ForegroundColor Yellow; return }
    aws ssm put-parameter --name $Name --type $Type --value $Value --overwrite --output text --query Version | Out-Null
    if ($LASTEXITCODE) { throw "failed: $Name" }
    Write-Host "set: $Name" -ForegroundColor Green
}

$p = "/$Prefix/config"
Set-Param "$p/ConnectionStrings/Homebase"  SecureString $ConnectionString
Set-Param "$p/Auth/Google/ClientId"        String       $vars['Auth__Google__ClientId']
Set-Param "$p/Auth/Google/ClientSecret"    SecureString $vars['Auth__Google__ClientSecret']
Set-Param "$p/Auth/SignupCode"             SecureString $vars['Auth__SignupCode']
# Its own folder: only the turn worker's role can read it.
Set-Param "/$Prefix/assistant/ANTHROPIC_API_KEY" SecureString $vars['ANTHROPIC_API_KEY']
