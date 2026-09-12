param([Parameter(Mandatory=$true)][string]$Dotnet, [string]$Python='python', [switch]$StageOnly)
# Compatibility entry point. The customer build now uses native components.
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'NativeRuntime\publish.ps1') -Dotnet $Dotnet -StageOnly:$StageOnly
