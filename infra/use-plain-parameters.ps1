# Turns Homebase's SecureString settings in SSM Parameter Store into plain Strings, so a Lambda cold start makes no
# KMS Decrypt calls for them. Holds no secrets itself, and never prints one.
#
#   .\infra\use-plain-parameters.ps1           # lists what would change
#   .\infra\use-plain-parameters.ps1 -Apply    # changes it
#
# SSM can't change a parameter's type in place: each one is deleted and created again, and AWS asks for 30 seconds in
# between. A function that cold-starts in that gap misses its settings. The values are first saved to a file in
# %USERPROFILE%\.homebase, which is removed only once every new parameter has been read back and matches.
# To finish an interrupted run: -Apply -Restore <that file>.
#
# Left alone: {prefix}/dataprotection, which the API writes itself, always as SecureString.
param(
    [switch]$Apply,
    [string]$Restore,
    [string]$Prefix = "homebase",
    [string]$Region = "us-west-2"
)
$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
$utf8 = New-Object Text.UTF8Encoding $false

function Get-Settings {
    foreach ($path in "/$Prefix/config", "/$Prefix/assistant") {
        $json = aws ssm get-parameters-by-path --region $Region --path $path --recursive --with-decryption --output json
        if ($LASTEXITCODE) { throw "couldn't read $path" }
        (($json -join "`n") | ConvertFrom-Json).Parameters | ForEach-Object { $_ }
    }
}

if ($Restore) {
    $saved = @([IO.File]::ReadAllText($Restore, $utf8) | ConvertFrom-Json | ForEach-Object { $_ })
} else {
    $saved = @(Get-Settings | Where-Object { $_.Type -eq "SecureString" } | Select-Object Name, Value)
}
if (-not $saved.Count) { Write-Host "Nothing to change: no SecureStrings."; return }
$saved | ForEach-Object { Write-Host "SecureString -> String: $($_.Name)" }
if (-not $Apply) { Write-Host "Dry run. Add -Apply to change them."; return }
if ($saved | Where-Object { [string]::IsNullOrEmpty($_.Value) }) { throw "a value came back empty; nothing was changed" }

$backup = $Restore
if (-not $backup) {
    $backup = Join-Path $env:USERPROFILE ".homebase\ssm-backup-$(Get-Date -Format yyyyMMdd-HHmmss).json"
    [IO.File]::WriteAllText($backup, (ConvertTo-Json -InputObject $saved), $utf8)
    $check = @([IO.File]::ReadAllText($backup, $utf8) | ConvertFrom-Json | ForEach-Object { $_ })
    if ($check.Count -ne $saved.Count) { throw "the backup didn't read back; nothing was changed" }
}
Write-Host "Values saved to $backup"

# Only what is still a SecureString, so a restore never deletes what's already done.
$secure = @(Get-Settings | Where-Object { $_.Type -eq "SecureString" -and $saved.Name -contains $_.Name } | ForEach-Object { $_.Name })
if ($secure.Count) {
    Write-Host "Deleting at $((Get-Date).ToUniversalTime().ToString('HH:mm:ss')) UTC, then waiting 30 seconds"
    aws ssm delete-parameters --region $Region --names $secure --output text | Out-Null
    $deleteFailed = $LASTEXITCODE
    Start-Sleep -Seconds 31
    if ($deleteFailed) { Write-Host "The delete reported an error; carrying on, so nothing is left missing." -ForegroundColor Yellow }
}

$request = [IO.Path]::GetTempFileName()
try {
    foreach ($s in $saved) {
        # Through a file, so the value is never on a command line.
        [IO.File]::WriteAllText($request, (@{ Name = $s.Name; Value = $s.Value; Type = "String"; Overwrite = $true } | ConvertTo-Json), $utf8)
        for ($try = 1; $try -le 10; $try++) {
            aws ssm put-parameter --region $Region --cli-input-json "file://$request" --output text | Out-Null
            if (-not $LASTEXITCODE) { Write-Host "set: $($s.Name)" -ForegroundColor Green; break }
            Start-Sleep -Seconds 5
        }
    }
} finally { Remove-Item $request -Force }
Write-Host "Done writing at $((Get-Date).ToUniversalTime().ToString('HH:mm:ss')) UTC"

$now = @{}
Get-Settings | ForEach-Object { $now[$_.Name] = $_ }
$bad = @($saved | Where-Object { -not $now[$_.Name] -or $now[$_.Name].Type -ne "String" -or $now[$_.Name].Value -cne $_.Value })
if ($bad.Count) {
    throw "not right: $($bad.Name -join ', '). The values are in $backup; run again with -Apply -Restore `"$backup`""
}
Remove-Item $backup -Force
Write-Host "All $($saved.Count) read back as String with the same value; the saved file was removed." -ForegroundColor Green
