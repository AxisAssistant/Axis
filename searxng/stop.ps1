$ErrorActionPreference = "Stop"
$dockerCommand = Get-Command docker.exe -ErrorAction SilentlyContinue
$docker = if ($dockerCommand) { $dockerCommand.Source } else { $null }
if (-not $docker) {
    $dockerCandidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\DockerDesktop\resources\bin\docker.exe"),
        (Join-Path $env:ProgramFiles "Docker\Docker\resources\bin\docker.exe")
    )
    $docker = $dockerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $docker) {
    Write-Host "Docker CLI was not found." -ForegroundColor Red
    exit 1
}
$dockerDirectory = Split-Path -Parent $docker
if (($env:PATH -split ';') -notcontains $dockerDirectory) {
    $env:PATH = "$dockerDirectory;$env:PATH"
}

Push-Location $PSScriptRoot
try {
    & $docker compose down
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
