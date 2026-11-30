param(
    [string]$ModelName = "qwen3.5:4b",
    [string]$ModelEndpoint = "http://127.0.0.1:11434/v1/chat/completions"
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
$modelUri = $null

if (-not [Uri]::TryCreate($ModelEndpoint, [UriKind]::Absolute, [ref]$modelUri) -or
    $modelUri.Scheme -notin @("http", "https") -or
    -not $modelUri.IsLoopback) {
    Write-Host "The model endpoint must be an HTTP(S) loopback URL." -ForegroundColor Red
    exit 2
}

$env:AXIS_MODEL_ENDPOINT = $ModelEndpoint
$env:AXIS_MODEL_NAME = $ModelName
$env:AXIS_SEARXNG_ENDPOINT = "http://127.0.0.1:8888/"

$tagsUri = $modelUri.GetLeftPart([UriPartial]::Authority) + "/api/tags"
try {
    $ollama = Invoke-RestMethod -Uri $tagsUri -Method Get -TimeoutSec 3
} catch {
    Write-Host "Ollama is not responding at $tagsUri. Start the Ollama app (or run 'ollama serve') and retry." -ForegroundColor Red
    exit 1
}

$installedModels = @($ollama.models | ForEach-Object { $_.name })
if ($ModelName -notin $installedModels) {
    $available = if ($installedModels.Count -gt 0) { $installedModels -join ", " } else { "none found" }
    Write-Host "Model '$ModelName' is not installed. Available models: $available. Install it with 'ollama pull $ModelName'." -ForegroundColor Red
    exit 1
}

$searxDirectory = Join-Path $repoRoot "searxng"
try {
    & (Join-Path $searxDirectory "start.ps1")
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

$dotnet = Join-Path $repoRoot ".tools\dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $dotnetCommand) {
        Write-Host "The .NET 10 SDK was not found. Install it or restore the workspace-local SDK under .tools\dotnet." -ForegroundColor Red
        exit 1
    }
    $dotnet = $dotnetCommand.Source
}

$solution = Join-Path $repoRoot "Axis.sln"
$cliProject = Join-Path $repoRoot "src\Axis.Cli\Axis.Cli.csproj"
Push-Location $repoRoot
try {
    Write-Host "Building Axis..."
    & $dotnet build $solution --verbosity:minimal /m:1 /p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }

    $originalReasoningEffort = [Environment]::GetEnvironmentVariable("AXIS_MODEL_REASONING_EFFORT", "Process")
    $setDefaultReasoningEffort = [string]::IsNullOrWhiteSpace($originalReasoningEffort) -and $env:AXIS_MODEL_THINKING -ne "true"
    if ($setDefaultReasoningEffort) {
        $env:AXIS_MODEL_REASONING_EFFORT = "none"
    }

    Write-Host "Starting Axis with local model '$ModelName' and local SearXNG at $env:AXIS_SEARXNG_ENDPOINT."
    & $dotnet run --project $cliProject --no-build
    exit $LASTEXITCODE
} finally {
    Pop-Location
    if ($setDefaultReasoningEffort) {
        if ($null -eq $originalReasoningEffort) {
            Remove-Item Env:AXIS_MODEL_REASONING_EFFORT -ErrorAction SilentlyContinue
        } else {
            $env:AXIS_MODEL_REASONING_EFFORT = $originalReasoningEffort
        }
    }
}
