[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$artifactRoot = Join-Path $repoRoot 'artifacts'
$buildId = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,6)
$packageName = 'WeChatFileDock-win-x64-' + $buildId
$publishDirectory = Join-Path $artifactRoot $packageName
$zipPath = Join-Path $artifactRoot ($packageName + '.zip')
$createdPublishDirectory = $false
Push-Location $repoRoot
try {
    New-Item -ItemType Directory -Path $artifactRoot -Force | Out-Null
    if ((Get-Item -LiteralPath $artifactRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Artifact root must not be a directory link.' }
    foreach ($output in @($publishDirectory, $zipPath, ($zipPath + '.sha256'))) {
        if (Test-Path -LiteralPath $output) { throw "Output already exists: $output" }
    }
    New-Item -ItemType Directory -Path $publishDirectory | Out-Null
    $createdPublishDirectory = $true
    & dotnet publish 'src/WeChatFileDock.App/WeChatFileDock.App.csproj' -c $Configuration -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -p:PublishSingleFile=false -p:PublishTrimmed=false -o $publishDirectory
    if ($LASTEXITCODE -ne 0) { throw "Publish failed (exit $LASTEXITCODE)." }
    # Both managed and native runtimes must travel with the EXE.
    foreach ($required in @('WeChatFileDock.exe','hostfxr.dll','coreclr.dll','Microsoft.UI.Xaml.dll','e_sqlite3.dll')) {
        if (-not (Get-ChildItem -LiteralPath $publishDirectory -Recurse -File -Filter $required | Select-Object -First 1)) {
            throw "Published output is missing $required. ZIP was not created."
        }
    }
    & (Join-Path $PSScriptRoot 'verify-runtime.ps1') -PublishDirectory $publishDirectory
    # XAML binaries are embedded in the app PRI, not in WeChatFileDock.dll.
    $appPri = Join-Path $publishDirectory 'WeChatFileDock.pri'
    if (-not (Test-Path -LiteralPath $appPri -PathType Leaf) -or (Get-Item -LiteralPath $appPri).Length -eq 0) {
        throw 'Published output is missing the application XAML resource index WeChatFileDock.pri. ZIP was not created.'
    }
    foreach ($document in @('README.md','README.en.md','LICENSE')) {
        if (Test-Path -LiteralPath (Join-Path $repoRoot $document)) {
            Copy-Item -LiteralPath (Join-Path $repoRoot $document) -Destination $publishDirectory
        }
    }
    Copy-Item -LiteralPath (Join-Path $repoRoot 'docs') -Destination (Join-Path $publishDirectory 'docs') -Recurse
    $packageScripts = Join-Path $publishDirectory 'scripts'
    New-Item -ItemType Directory -Path $packageScripts -Force | Out-Null
    foreach ($utility in @('smoke.ps1', 'verify-runtime.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $utility) -Destination $packageScripts
    }
    Compress-Archive -Path (Join-Path $publishDirectory '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $checksum = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText(($zipPath + '.sha256'), ($checksum + '  ' + [IO.Path]::GetFileName($zipPath) + [Environment]::NewLine), (New-Object Text.UTF8Encoding($false)))
    Write-Host "ZIP: $zipPath"
    Write-Host "SHA256: $checksum"
    Write-Host 'Package creation does not replace clean Windows startup or desktop interaction acceptance tests.'
} catch {
    $packageFailure = $_
    if ($createdPublishDirectory) {
        # These unique outputs belong only to this invocation. Failed publications
        # should not leave hundreds of megabytes of unusable files behind.
        foreach ($output in @($zipPath, ($zipPath + '.sha256'), $publishDirectory)) {
            try {
                if (-not (Test-Path -LiteralPath $output)) { continue }
                if ((Get-Item -LiteralPath $artifactRoot).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Artifact root became a directory link.' }
                $resolved = (Resolve-Path -LiteralPath $output).Path
                $allowed = [IO.Path]::GetFullPath($artifactRoot).TrimEnd('\') + '\'
                if (-not $resolved.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) { throw 'Cleanup path escaped the artifact root.' }
                $item = Get-Item -LiteralPath $resolved -Force
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Cleanup refused a linked output.' }
                if ($item.PSIsContainer -and (Get-ChildItem -LiteralPath $resolved -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1)) {
                    throw 'Cleanup refused an output containing a directory link.'
                }
                Remove-Item -LiteralPath $resolved -Recurse -Force
            } catch { Write-Warning "Could not clean failed package output: $output. $($_.Exception.Message)" }
        }
    }
    throw $packageFailure
} finally { Pop-Location }
