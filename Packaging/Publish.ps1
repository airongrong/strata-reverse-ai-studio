# Module 34: Packaging/Publish.ps1 - Builds Windows x64 self-contained release package and runs offline self-check.
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputDir = ".\publish\win-x64"
)
$ErrorActionPreference = "Stop"

Write-Host "=== [1/4] Restore & Build Solution ===" -ForegroundColor Cyan
dotnet restore StrataWorkbench.sln
dotnet build StrataWorkbench.sln -c $Configuration

Write-Host "=== [2/4] Run Offline Unit & Integration Tests ===" -ForegroundColor Cyan
dotnet test tests\StrataWorkbench.Tests\StrataWorkbench.Tests.csproj -c $Configuration --no-build

Write-Host "=== [3/4] Publish Windows x64 Self-Contained Desktop App & CLI ===" -ForegroundColor Cyan
$appOut = Join-Path $OutputDir "app"
$cliOut = Join-Path $OutputDir "cli"
dotnet publish src\StrataWorkbench.App\StrataWorkbench.App.csproj -c $Configuration -r $Runtime --self-contained true -p:PublishSingleFile=false -o $appOut
dotnet publish src\StrataWorkbench.Cli\StrataWorkbench.Cli.csproj -c $Configuration -r $Runtime --self-contained true -p:PublishSingleFile=true -o $cliOut

Write-Host "=== [4/4] Clean-Environment Offline Self-Check ===" -ForegroundColor Cyan
& (Join-Path $cliOut "StrataWorkbench.Cli.exe") self-check
Write-Host "Publish complete! Desktop EXE: $appOut\StrataReverseAIStudio.exe" -ForegroundColor Green
