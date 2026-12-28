# scripts/run-benchmarks.ps1 - Runs the 3-model capability & performance benchmark against local Strata on Windows (RTX 4080).
param(
    [string]$BaseUrl = "http://127.0.0.1:13196/v1/",
    [string]$Models = "Qwen4-35B-A3B-GSQ-RCO-Q4_K_S-ABLITERATED,NemoChonk-Nano-95B-A7B-GSQ-RCO-IQ3_S,Muse-Glimmer-1.5-30B-GSQ-RCO-IQ3_XXS",
    [string]$OutDir = ".\bench-results"
)
$ErrorActionPreference = "Stop"
dotnet run --project src\StrataWorkbench.Cli\StrataWorkbench.Cli.csproj -c Release -- bench --url $BaseUrl --models $Models --out $OutDir
