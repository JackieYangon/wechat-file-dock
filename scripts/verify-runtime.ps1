[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$PublishDirectory)
$ErrorActionPreference = 'Stop'
$publishRoot = (Resolve-Path -LiteralPath $PublishDirectory).Path

function Get-PeImports([string]$FilePath) {
    $bytes = [IO.File]::ReadAllBytes($FilePath)
    if ($bytes.Length -lt 64 -or [BitConverter]::ToUInt16($bytes, 0) -ne 0x5A4D) { return }
    $pe = [BitConverter]::ToInt32($bytes, 0x3c)
    if ($pe -lt 0 -or $pe + 24 -ge $bytes.Length -or [BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550) { throw "Invalid PE header: $FilePath" }
    $sectionCount = [BitConverter]::ToUInt16($bytes, $pe + 6)
    $optionalSize = [BitConverter]::ToUInt16($bytes, $pe + 20)
    $optional = $pe + 24
    $magic = [BitConverter]::ToUInt16($bytes, $optional)
    if ($magic -eq 0x20b) {
        $dataDirectories = $optional + 112
        $directoryCount = [BitConverter]::ToUInt32($bytes, $optional + 108)
        $imageBase = [BitConverter]::ToUInt64($bytes, $optional + 24)
    } elseif ($magic -eq 0x10b) {
        $dataDirectories = $optional + 96
        $directoryCount = [BitConverter]::ToUInt32($bytes, $optional + 92)
        $imageBase = [BitConverter]::ToUInt32($bytes, $optional + 28)
    } else { throw "Unsupported PE optional header: $FilePath" }
    $headerSize = [BitConverter]::ToUInt32($bytes, $optional + 60)
    $sections = @()
    for ($i = 0; $i -lt $sectionCount; $i++) {
        $entry = $optional + $optionalSize + 40 * $i
        $sections += ,@{
            Rva = [BitConverter]::ToUInt32($bytes, $entry + 12)
            Size = [Math]::Max([BitConverter]::ToUInt32($bytes, $entry + 8), [BitConverter]::ToUInt32($bytes, $entry + 16))
            Raw = [BitConverter]::ToUInt32($bytes, $entry + 20)
        }
    }
    $resolveRva = {
        param([uint64]$rva)
        if ($rva -lt $headerSize) { return [int]$rva }
        foreach ($section in $sections) {
            if ($rva -ge $section.Rva -and $rva -lt ($section.Rva + $section.Size)) {
                return [int]($section.Raw + $rva - $section.Rva)
            }
        }
        throw "Unmapped PE RVA in $FilePath"
    }
    # PE import directory (1) and delay-import directory (13).
    foreach ($directory in @(1, 13)) {
        if ($directoryCount -le $directory) { continue }
        $rva = [BitConverter]::ToUInt32($bytes, $dataDirectories + $directory * 8)
        if ($rva -eq 0) { continue }
        $offset = & $resolveRva $rva
        $stride = if ($directory -eq 1) { 20 } else { 32 }
        for ($descriptor = 0; $descriptor -lt 4096; $descriptor++) {
            if ($offset + $stride -gt $bytes.Length) { throw "Invalid PE import table: $FilePath" }
            $nameField = if ($directory -eq 1) { $offset + 12 } else { $offset + 4 }
            [uint64]$nameRva = [BitConverter]::ToUInt32($bytes, $nameField)
            if ($nameRva -eq 0) { break }
            if ($directory -eq 13 -and (([BitConverter]::ToUInt32($bytes, $offset) -band 1) -eq 0)) { $nameRva -= $imageBase }
            $nameOffset = & $resolveRva $nameRva
            $end = $nameOffset
            while ($end -lt $bytes.Length -and $bytes[$end] -ne 0) { $end++ }
            if ($end -ge $bytes.Length) { throw "Unterminated PE import name: $FilePath" }
            [PSCustomObject]@{
                File = [IO.Path]::GetFileName($FilePath)
                Import = [Text.Encoding]::ASCII.GetString($bytes, $nameOffset, $end - $nameOffset)
                Kind = if ($directory -eq 1) { 'import' } else { 'delay import' }
            }
            $offset += $stride
        }
    }
}

$files = @(Get-ChildItem -LiteralPath $publishRoot -Recurse -File | Where-Object { $_.Extension -in @('.dll', '.exe') })
$imports = @($files | ForEach-Object { Get-PeImports $_.FullName })
$crtImports = @($imports | Where-Object { $_.Import -match '^(vcruntime|msvcp|concrt|vcomp)[0-9_].*\.dll$' })
$missing = @($crtImports | Where-Object { -not ($files.Name -contains $_.Import) })
if ($missing.Count) {
    $detail = ($missing | ForEach-Object { $_.File + ' -> ' + $_.Import + ' (' + $_.Kind + ')' } | Sort-Object -Unique) -join [Environment]::NewLine
    throw "App-local Visual C++ runtime files are missing:$([Environment]::NewLine)$detail"
}
Write-Host "PE runtime check: $($files.Count) DLL/EXE files; $($imports.Count) regular/delayed import entries."
if ($crtImports.Count) { Write-Host 'All imported Visual C++ runtime DLLs are present in the output.' }
else { Write-Host 'No external MSVCP/VCRUNTIME/CONCRT/VCOMP imports found.' }
Write-Host 'Windows API-set/UCRT imports are supplied by the target Windows OS. This static check does not replace clean-machine startup.'