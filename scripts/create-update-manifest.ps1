[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$ZipPath,
    [Parameter(Mandatory=$true)][string]$Tag,
    [Parameter(Mandatory=$true)][string[]]$StableVersions,
    [Parameter(Mandatory=$true)][string]$OutputPath
)
$ErrorActionPreference = 'Stop'
$tagPattern = '^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*))?$'
function Get-StableVersion([string]$Value) {
    if ($Value -notmatch $tagPattern) { throw "Invalid stable version tag: $Value" }
    $parsed = [Version]::Parse($Value.Substring(1))
    return New-Object Version($parsed.Major, $parsed.Minor, [Math]::Max(0, $parsed.Build), [Math]::Max(0, $parsed.Revision))
}
$targetVersion = Get-StableVersion $Tag
$zip = Get-Item -LiteralPath (Resolve-Path -LiteralPath $ZipPath).Path
$expectedName = 'WeChatFileDock-' + $Tag + '-win-x64.zip'
if ($zip.PSIsContainer -or $zip.Name -cne $expectedName -or $zip.Length -le 0 -or $zip.Length -gt 512MB) {
    throw 'The portable ZIP name or size does not match this stable release.'
}
if ($StableVersions.Count -eq 0 -or $StableVersions.Count -gt 10000) { throw 'Stable release history is empty or too large.' }
$history = @{}
foreach ($stableTag in $StableVersions) {
    $version = Get-StableVersion $stableTag
    if ($version -gt $targetVersion) { throw 'Stable release history contains a version newer than the target.' }
    $history[$version.ToString()] = $stableTag
}
if (-not $history.ContainsKey($targetVersion.ToString())) { throw 'Stable release history must include the release being published.' }
$history[$targetVersion.ToString()] = $Tag
$document = [ordered]@{
    schemaVersion = 1
    repository = 'JackieYangon/wechat-file-dock'
    channel = 'stable'
    version = $Tag.Substring(1)
    tag = $Tag
    asset = [ordered]@{
        name = $expectedName
        size = [long]$zip.Length
        sha256 = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    stableVersions = @($history.Keys | Sort-Object { [Version]$_ } | ForEach-Object { $history[$_] })
}
$utf8 = New-Object Text.UTF8Encoding($false)
$bytes = $utf8.GetBytes(($document | ConvertTo-Json -Depth 5))
if ($bytes.Length -gt 256KB) { throw 'Update metadata exceeds the client limit.' }
$destination = [IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $destination) { throw 'Update metadata already exists; inspect it before generating another copy.' }
$directory = [IO.Path]::GetDirectoryName($destination)
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$temporary = $destination + '.tmp-' + [Guid]::NewGuid().ToString('N')
try {
    $stream = New-Object IO.FileStream($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    [IO.File]::Move($temporary, $destination)
} finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force } }
Write-Output ('Update metadata: ' + $destination)
