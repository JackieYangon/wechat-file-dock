[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    & dotnet run --project 'tests/WeChatFileDock.Core.Tests/WeChatFileDock.Core.Tests.csproj' -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Core tests failed (exit $LASTEXITCODE)." }
    if ($env:OS -eq 'Windows_NT') {
        & dotnet run --project 'tests/WeChatFileDock.Services.Tests/WeChatFileDock.Services.Tests.csproj' -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw "Services tests failed (exit $LASTEXITCODE)." }
        & dotnet run --project 'tests/WeChatFileDock.Native.Tests/WeChatFileDock.Native.Tests.csproj' -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw "Native tests failed (exit $LASTEXITCODE)." }
    } else { Write-Host 'SKIP services/native tests: Windows required.' }
} finally { Pop-Location }
