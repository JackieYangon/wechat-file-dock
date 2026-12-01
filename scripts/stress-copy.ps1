[CmdletBinding()]
param(
    [ValidateRange(64, 512)][int]$SizeMiB = 256,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$runId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$outputDirectory = Join-Path $repoRoot ('artifacts/recovery-' + $runId)
Push-Location $repoRoot
try {
    Write-Host "Optional real-copy termination test: $SizeMiB MiB; result directory: $outputDirectory"
    & dotnet run --project 'tests/WeChatFileDock.Recovery.Tests/WeChatFileDock.Recovery.Tests.csproj' -c $Configuration -- --run $outputDirectory $SizeMiB
    $code = $LASTEXITCODE
    switch ($code) {
        0 { Write-Host 'PASS: interrupted real copy recovered; source and archive hashes match.' }
        2 { Write-Host 'NOT_HIT: no incomplete copy remained after termination. This run did not verify crash recovery.' }
        default { Write-Host "FAIL: inspect result.json in $outputDirectory" }
    }
} finally { Pop-Location }
exit $code
