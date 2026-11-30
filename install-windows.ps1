param([string]$ModelName = "qwen3.5:4b", [string]$ModelEndpoint = "http://127.0.0.1:11434/v1/chat/completions", [switch]$WithSearch)
$ErrorActionPreference = "Stop"
$repoRoot = $PSScriptRoot
$answer = Read-Host "Continue with setup? Each software install and model download will be confirmed separately. Type YES to continue"
if ($answer -cne "YES") { Write-Host "Installation cancelled."; exit 1 }
& (Join-Path $repoRoot "run-axis.ps1") -ModelName $ModelName -ModelEndpoint $ModelEndpoint -InstallDependencies -WithSearch:$WithSearch
exit $LASTEXITCODE
