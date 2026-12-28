# scripts/build-windows.ps1 - Convenience wrapper for building WPF EXE and win-x64 self-contained package on Windows.
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
& "$PSScriptRoot\..\Packaging\Publish.ps1" -Configuration $Configuration -Runtime "win-x64" -OutputDir "$PSScriptRoot\..\publish\win-x64"
