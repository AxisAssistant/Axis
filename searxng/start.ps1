$ErrorActionPreference = "Stop"
$searxDirectory = $PSScriptRoot
$envFile = Join-Path $searxDirectory ".env"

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
    throw "Docker CLI was not found. Install Docker Desktop to run local SearXNG."
}
$dockerDirectory = Split-Path -Parent $docker
if (($env:PATH -split ';') -notcontains $dockerDirectory) {
    $env:PATH = "$dockerDirectory;$env:PATH"
}

$previousErrorActionPreference = $ErrorActionPreference
try {
    $ErrorActionPreference = "Continue"
    & $docker info 2>$null
} finally {
    $ErrorActionPreference = $previousErrorActionPreference
}
if ($LASTEXITCODE -ne 0) {
    throw "Docker Desktop is installed, but its engine is not running. Start Docker Desktop and retry."
}

if (-not (Test-Path -LiteralPath $envFile)) {
    $secretBytes = New-Object byte[] 32
    $generator = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $generator.GetBytes($secretBytes) } finally { $generator.Dispose() }
    $secret = [BitConverter]::ToString($secretBytes).Replace("-", "").ToLowerInvariant()
    @("SEARXNG_SECRET=$secret", "SEARXNG_VERSION=latest") | Set-Content -LiteralPath $envFile -Encoding ascii
}

Push-Location $searxDirectory
try {
    Write-Host "Starting local SearXNG and Valkey containers..."
    & $docker compose up -d
    if ($LASTEXITCODE -ne 0) {
        throw "Docker Compose could not start SearXNG (exit code $LASTEXITCODE)."
    }
} finally {
    Pop-Location
}

$searxReady = $false
$lastHealthError = $null
for ($attempt = 0; $attempt -lt 30; $attempt++) {
    try {
        $health = Invoke-WebRequest -Uri "http://127.0.0.1:8888/" -Method Get -TimeoutSec 3 -UseBasicParsing
        if ($health.StatusCode -eq 200) { $searxReady = $true; break }
    } catch {
        $lastHealthError = $_.Exception.Message
    }
    Start-Sleep -Seconds 2
}
if (-not $searxReady) {
    Write-Host "Local SearXNG did not become ready. Container logs follow:" -ForegroundColor Red
    Push-Location $searxDirectory
    try { & $docker compose logs --tail 40 searxng } finally { Pop-Location }
    $failureMessage = "Local SearXNG did not become ready at http://127.0.0.1:8888/."
    if ($lastHealthError) { $failureMessage += " Last health check error: $lastHealthError" }
    throw $failureMessage
}

Write-Host "Local SearXNG is ready at http://127.0.0.1:8888/"
