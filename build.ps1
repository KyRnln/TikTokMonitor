param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [switch]$Publish)
$ErrorActionPreference = 'Stop'
$localDotnet = Join-Path $PSScriptRoot '.dotnet\dotnet.exe'
$dotnet = if (Test-Path $localDotnet) { $localDotnet } else { 'dotnet' }
$project = Join-Path $PSScriptRoot 'TikTokMonitor.csproj'
if ($Publish) {
    & $dotnet publish $project -c $Configuration -p:Platform=x64 -o (Join-Path $PSScriptRoot 'artifacts\publish')
} else {
    & $dotnet build $project -c $Configuration -p:Platform=x64
}
if ($LASTEXITCODE -ne 0) { throw "Build failed (exit $LASTEXITCODE). Install .NET 8 SDK or inspect the build diagnostics." }
