[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ExePath,
    [string]$DataDirectory,
    [ValidateRange(10, 300)][int]$TimeoutSeconds = 60
)
$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath $ExePath).Path
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'ExePath must name the built WeChatFileDock.exe.' }
if ([string]::IsNullOrWhiteSpace($DataDirectory)) {
    $DataDirectory = Join-Path ([IO.Path]::GetTempPath()) ('WeChatFileDock-smoke-' + [Guid]::NewGuid().ToString('N'))
}
$isolatedData = [IO.Path]::GetFullPath($DataDirectory)
if ($isolatedData.Contains('"')) { throw 'DataDirectory contains an invalid quote.' }
if (Test-Path -LiteralPath $isolatedData) { throw 'Smoke testing requires a new, non-existing data directory. Existing directories are never reused.' }
New-Item -ItemType Directory -Path $isolatedData | Out-Null
Write-Host "Isolated smoke data: $isolatedData"
$arguments = @('--smoke-test', '--data-dir', ('"' + $isolatedData + '"'))
$process = Start-Process -FilePath $executable -ArgumentList $arguments -PassThru -WindowStyle Hidden
$null = $process.Handle # Keep a process handle so ExitCode remains available after termination.
try {
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        $process.Kill()
        $process.WaitForExit()
        throw "Smoke test timed out after $TimeoutSeconds seconds. Only the process started by this script was stopped."
    }
    $code = $process.ExitCode
    $resultPath = Join-Path $isolatedData 'smoke-result.json'
    if (Test-Path -LiteralPath $resultPath) { Get-Content -LiteralPath $resultPath -Raw }
    Write-Host "Diagnostics are retained in: $isolatedData"
    switch ($code) {
        0 {
            if (-not (Test-Path -LiteralPath $resultPath)) { throw 'Process returned success without its smoke-result.json.' }
            Write-Host 'PASS: automated initialization/archive/StorageItems checks. Visual appearance and cross-app drag were not tested.'
            exit 0
        }
        2 { Write-Host 'SKIP: no interactive Windows desktop. GUI startup has not been verified.'; exit 2 }
        default { Write-Error "FAIL: smoke process exited with $code. Inspect the retained log/result files."; exit 1 }
    }
} finally { $process.Dispose() }