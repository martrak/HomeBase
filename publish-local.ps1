# Publishes a release build to the local installation and restarts it. The installed app is the one the family
# uses over Tailscale (port 5280, behind `tailscale serve`); development runs from the debug project on 5290.
#
#   .\publish-local.ps1              # publish main
#   .\publish-local.ps1 -Ref v1.2    # publish a tag or branch
#
# Only run this when asked: the installation gets production releases once there are any, and on-demand pushes
# until then. The app's data (%LOCALAPPDATA%\Homebase) is never touched; it's backed up before the swap.

param(
    [string]$Ref = "main",
    [string]$InstallDir = "$env:LOCALAPPDATA\Programs\Homebase",
    [string]$DataDir = "$env:LOCALAPPDATA\Homebase",
    [int]$Port = 5280
)

$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$build = Join-Path $env:TEMP "homebase-release-$stamp"
$staging = Join-Path $env:TEMP "homebase-publish-$stamp"

function Step($name, [scriptblock]$run) {
    Write-Host "== $name"
    # Native tools write progress to stderr; judge them by exit code, not by stderr (Windows PowerShell 5.1).
    $saved = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { & $run 2>&1 | ForEach-Object { "$_" } } finally { $ErrorActionPreference = $saved }
    if ($LASTEXITCODE -ne 0) { throw "FAILED: $name" }
}

try {
    # A clean checkout of the ref, so local edits never ship.
    Step "Check out $Ref" { git -C $repo worktree add --detach $build $Ref }
    Push-Location (Join-Path $build "web")
    try {
        Step "Install web packages" { npm ci --no-audit --no-fund }
        Step "Build web" { npm run build }
    } finally { Pop-Location }
    Step "Publish" { dotnet publish (Join-Path $build "src/Homebase.Host") -c Release -o $staging --nologo }

    # Back up the data before stopping anything.
    if (Test-Path $DataDir) {
        $backup = Join-Path "$env:LOCALAPPDATA\Homebase-backups" $stamp
        Write-Host "== Back up data to $backup"
        New-Item -ItemType Directory -Force $backup | Out-Null
        Copy-Item -Recurse -Force (Join-Path $DataDir "*") $backup
    }

    # Stop only the installed copy (matched by path), never a debug run.
    if (Test-Path $InstallDir) {
        $installed = (Resolve-Path -LiteralPath $InstallDir).Path
        Get-Process -Name Homebase -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path.StartsWith($installed, [StringComparison]::OrdinalIgnoreCase) } |
            ForEach-Object { Write-Host "== Stop installed app (PID $($_.Id))"; Stop-Process -Id $_.Id -Force; $_.WaitForExit(10000) | Out-Null }
    }

    Write-Host "== Install to $InstallDir"
    if (Test-Path $InstallDir) { Remove-Item -Recurse -Force $InstallDir }
    New-Item -ItemType Directory -Force (Split-Path $InstallDir) | Out-Null
    Move-Item $staging $InstallDir
    Set-Content -Path (Join-Path $InstallDir "RELEASE.txt") -Value "$Ref $(git -C $repo rev-parse $Ref) published $stamp"

    Write-Host "== Start on port $Port"
    Start-Process -FilePath (Join-Path $InstallDir "Homebase.exe") -ArgumentList "--port", $Port, "--data", "`"$DataDir`"", "--no-browser" -WorkingDirectory $InstallDir
    Write-Host "Done. Installed $Ref; serving on 127.0.0.1:$Port (tailscale serve points https://<pc>.ts.net:8443 at it)."
}
finally {
    if (Test-Path $build) { git -C $repo worktree remove --force $build | Out-Null }
    if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
}
