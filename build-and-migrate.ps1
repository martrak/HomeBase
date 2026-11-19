# Builds the solution and applies EF Core migrations to the local database.
# Migrations are always scaffolded by this script (dotnet ef migrations add), never written by hand.
#
#   .\build-and-migrate.ps1                 # build, then apply existing migrations
#   .\build-and-migrate.ps1 AddSomething    # build, scaffold a new migration, refresh the compiled model, apply
#
# Uses HOMEBASE_DB if set, otherwise the Docker database from docker-compose.yml (start it with: docker compose up -d).

param([string]$MigrationName)

$ErrorActionPreference = "Stop"
$data = "src/Homebase.Data"
$ef = @("--project", $data, "--startup-project", $data, "--context", "HomebaseDbContext")

function Step($name, [scriptblock]$run) {
    Write-Host "== $name"
    & $run
    if ($LASTEXITCODE -ne 0) { Write-Host "FAILED: $name"; exit 1 }
}

Push-Location $PSScriptRoot
try {
    Step "Build" { dotnet build --nologo -v q }

    if ($MigrationName) {
        Step "Scaffold migration $MigrationName" { dotnet ef migrations add $MigrationName @ef --output-dir Migrations }
        Step "Refresh compiled model" { dotnet ef dbcontext optimize @ef --output-dir CompiledModels --namespace Homebase.Data.CompiledModels }
        Step "Rebuild" { dotnet build --nologo -v q }
    }

    Step "Apply migrations" { dotnet ef database update @ef }
    Write-Host "Done."
}
finally {
    Pop-Location
}
