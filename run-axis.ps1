param(
    [string]$ModelName = "qwen3.5:4b",
    [string]$ModelEndpoint = "http://127.0.0.1:11434/v1/chat/completions",
    [switch]$WithSearch,
    [switch]$InstallDependencies
)

$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
$modelUri = $null
if (-not [Uri]::TryCreate($ModelEndpoint, [UriKind]::Absolute, [ref]$modelUri) -or $modelUri.Scheme -notin @("http", "https") -or -not $modelUri.IsLoopback) {
    Write-Host "The model endpoint must be an HTTP(S) loopback URL." -ForegroundColor Red
    exit 2
}

$env:AXIS_MODEL_ENDPOINT = $ModelEndpoint
$env:AXIS_MODEL_NAME = $ModelName
$env:AXIS_SEARCH_ENABLED = "false"
Remove-Item Env:AXIS_SEARXNG_ENDPOINT -ErrorAction SilentlyContinue

$dotnet = $null
$workspaceDotnet = Join-Path $repoRoot ".tools\dotnet\dotnet.exe"
$userDotnet = Join-Path $env:LOCALAPPDATA "Axis\dotnet\dotnet.exe"
$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if (Test-Path -LiteralPath $workspaceDotnet) { $dotnet = $workspaceDotnet }
elseif (Test-Path -LiteralPath $userDotnet) { $dotnet = $userDotnet }
elseif ($dotnetCommand -and ((& $dotnetCommand.Source --list-sdks) -match '(^|\s)10\.\d+\.\d+')) { $dotnet = $dotnetCommand.Source }
if (-not $dotnet) {
    if (-not $InstallDependencies) { Write-Host ".NET 10 SDK not found. Run .\install-windows.ps1 to install prerequisites." -ForegroundColor Red; exit 1 }
    $answer = Read-Host "Install .NET 10 SDK using the official dotnet-install script? Type YES to continue"
    if ($answer -cne "YES") { exit 1 }
    $installScript = Join-Path ([IO.Path]::GetTempPath()) "axis-dotnet-install.ps1"
    Invoke-WebRequest https://dot.net/v1/dotnet-install.ps1 -OutFile $installScript
    & $installScript -Channel 10.0 -InstallDir (Join-Path $env:LOCALAPPDATA "Axis\dotnet")
    if (-not (Test-Path -LiteralPath $userDotnet)) {
        Write-Host ".NET 10 SDK installation did not produce '$userDotnet'." -ForegroundColor Red
        exit 1
    }
    $dotnet = $userDotnet
}

$ollamaCommand = Get-Command ollama.exe -ErrorAction SilentlyContinue
if (-not $ollamaCommand) {
    if (-not $InstallDependencies) { Write-Host "Ollama not found. Run .\install-windows.ps1 to install prerequisites." -ForegroundColor Red; exit 1 }
    $answer = Read-Host "Install Ollama for Windows? This downloads and installs Ollama. Type YES to continue"
    if ($answer -cne "YES") { exit 1 }
    $installer = Join-Path ([IO.Path]::GetTempPath()) "OllamaSetup.exe"
    Invoke-WebRequest https://ollama.com/download/OllamaSetup.exe -OutFile $installer
    $installerProcess = Start-Process -FilePath $installer -PassThru
    $installerProcess.WaitForExit()
    if ($installerProcess.ExitCode -ne 0) { Write-Host "Ollama installer failed with exit code $($installerProcess.ExitCode)." -ForegroundColor Red; exit $installerProcess.ExitCode }
    $candidate = Join-Path $env:LOCALAPPDATA "Programs\Ollama\ollama.exe"
    if (Test-Path $candidate) { $env:PATH = "$(Split-Path $candidate -Parent);$env:PATH" }
    $ollamaCommand = Get-Command ollama.exe -ErrorAction SilentlyContinue
    if (-not $ollamaCommand) { Write-Host "Ollama installation was not found. Retry after installation." -ForegroundColor Red; exit 1 }
}
if (-not (Get-Process ollama -ErrorAction SilentlyContinue)) { Start-Process -FilePath $ollamaCommand.Source -ArgumentList "serve" -WindowStyle Hidden }

$tagsUri = $modelUri.GetLeftPart([UriPartial]::Authority) + "/api/tags"
$ollama = $null
for ($attempt = 0; $attempt -lt 30; $attempt++) {
    try { $ollama = Invoke-RestMethod -Uri $tagsUri -Method Get -TimeoutSec 3; break }
    catch { Start-Sleep -Seconds 2 }
}
if ($null -eq $ollama) { Write-Host "Ollama is not responding at $tagsUri. Start Ollama and retry." -ForegroundColor Red; exit 1 }
if ($ModelName -notin @($ollama.models | ForEach-Object { $_.name })) {
    if (-not $InstallDependencies) { Write-Host "Model '$ModelName' is not installed. Run .\install-windows.ps1 to install prerequisites." -ForegroundColor Red; exit 1 }
    $answer = Read-Host "Download model '$ModelName' using Ollama? Model downloads can be several gigabytes. Type YES to continue"
    if ($answer -cne "YES") { exit 1 }
    & $ollamaCommand.Source pull $ModelName
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($WithSearch) {
    $answer = Read-Host "Enable optional web search? This starts Docker SearXNG (Docker Desktop must already be installed and running) and forwards queries to configured upstream engines. Type YES to continue"
    if ($answer -ceq "YES") {
        try {
            & (Join-Path $repoRoot "searxng\start.ps1")
            if ($LASTEXITCODE -notin @(0, $null)) { throw "SearXNG startup failed." }
            $env:AXIS_SEARCH_ENABLED = "true"
            $env:AXIS_SEARXNG_ENDPOINT = "http://127.0.0.1:8888/"
        } catch { Write-Host "Optional search could not start: $_. Continuing without search." -ForegroundColor Yellow }
    } else { Write-Host "Continuing without web search." }
}

$originalReasoningEffort = [Environment]::GetEnvironmentVariable("AXIS_MODEL_REASONING_EFFORT", "Process")
$setDefaultReasoningEffort = [string]::IsNullOrWhiteSpace($originalReasoningEffort) -and $env:AXIS_MODEL_THINKING -notin @("true", "TRUE", "True")
if ($setDefaultReasoningEffort) { $env:AXIS_MODEL_REASONING_EFFORT = "none" }
Push-Location $repoRoot
try {
    & $dotnet build (Join-Path $repoRoot "Axis.sln") --verbosity:minimal /m:1 /p:UseSharedCompilation=false
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $dotnet run --project (Join-Path $repoRoot "src\Axis.Cli\Axis.Cli.csproj") --no-build
    exit $LASTEXITCODE
} finally {
    Pop-Location
    if ($setDefaultReasoningEffort) {
        if ($null -eq $originalReasoningEffort) { Remove-Item Env:AXIS_MODEL_REASONING_EFFORT -ErrorAction SilentlyContinue }
        else { $env:AXIS_MODEL_REASONING_EFFORT = $originalReasoningEffort }
    }
}
