param(
    [Parameter(Mandatory = $true)][string]$OldZip,
    [Parameter(Mandatory = $true)][string]$NewZip,
    [string]$OldVersion = "",
    [string]$NewVersion = "",
    [string]$OutputDir = ""
)

$ErrorActionPreference = 'Stop'

function Resolve-Version([string]$path, [string]$given) {
    if (-not [string]::IsNullOrWhiteSpace($given)) { return $given.Trim().TrimStart('v', 'V') }
    $name = [IO.Path]::GetFileName($path)
    $m = [regex]::Match($name, '^HubSMX-v(\d+(?:\.\d+){1,3})-win-x64\.zip$', 'IgnoreCase')
    if (-not $m.Success) { throw "Cannot infer version from $name; pass -OldVersion / -NewVersion explicitly." }
    return $m.Groups[1].Value
}

function Find-AppRoot([string]$root) {
    if (Test-Path -LiteralPath (Join-Path $root 'HubSMX.exe')) { return $root }
    foreach ($d in Get-ChildItem -LiteralPath $root -Directory) {
        if (Test-Path -LiteralPath (Join-Path $d.FullName 'HubSMX.exe')) { return $d.FullName }
    }
    throw "HubSMX.exe not found in extracted package: $root"
}

function Get-FileSha256([string]$path) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [IO.File]::OpenRead($path)
        try { return [BitConverter]::ToString($sha.ComputeHash($fs)).Replace('-', '').ToUpperInvariant() }
        finally { $fs.Dispose() }
    }
    finally { $sha.Dispose() }
}

$OldZip = (Resolve-Path -LiteralPath $OldZip).Path
$NewZip = (Resolve-Path -LiteralPath $NewZip).Path
$OldVersion = Resolve-Version $OldZip $OldVersion
$NewVersion = Resolve-Version $NewZip $NewVersion
if ($OldVersion -eq $NewVersion) { throw "Old and new version are identical: $OldVersion" }
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Split-Path -Parent $NewZip
} else {
    if (-not (Test-Path -LiteralPath $OutputDir)) { [IO.Directory]::CreateDirectory($OutputDir) | Out-Null }
    $OutputDir = (Resolve-Path -LiteralPath $OutputDir).Path
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("hubsmx-delta-" + [Guid]::NewGuid().ToString('N'))
$oldExtract = Join-Path $tempRoot 'old'
$newExtract = Join-Path $tempRoot 'new'
$stage = Join-Path $tempRoot 'delta'

try {
    [IO.Directory]::CreateDirectory($oldExtract) | Out-Null
    [IO.Directory]::CreateDirectory($newExtract) | Out-Null
    [IO.Directory]::CreateDirectory($stage) | Out-Null

    Expand-Archive -LiteralPath $OldZip -DestinationPath $oldExtract -Force
    Expand-Archive -LiteralPath $NewZip -DestinationPath $newExtract -Force
    $oldRoot = Find-AppRoot $oldExtract
    $newRoot = Find-AppRoot $newExtract

    $oldMap = @{}
    foreach ($f in Get-ChildItem -LiteralPath $oldRoot -Recurse -File) {
        $rel = $f.FullName.Substring($oldRoot.Length).TrimStart('\', '/')
        $oldMap[$rel.ToLowerInvariant()] = @{ Rel = $rel; Length = $f.Length; FullName = $f.FullName }
    }

    $changed = New-Object System.Collections.Generic.List[string]
    $deleted = New-Object System.Collections.Generic.List[string]
    $newKeys = @{}

    foreach ($f in Get-ChildItem -LiteralPath $newRoot -Recurse -File) {
        $rel = $f.FullName.Substring($newRoot.Length).TrimStart('\', '/')
        $key = $rel.ToLowerInvariant()
        $newKeys[$key] = $true
        $need = $true
        if ($oldMap.ContainsKey($key)) {
            $old = $oldMap[$key]
            if ($old.Length -eq $f.Length) {
                $h1 = Get-FileSha256 $old.FullName
                $h2 = Get-FileSha256 $f.FullName
                if ($h1 -eq $h2) { $need = $false }
            }
        }
        if ($need) {
            $dest = Join-Path $stage $rel
            $destDir = Split-Path -Parent $dest
            if (-not (Test-Path -LiteralPath $destDir)) { [IO.Directory]::CreateDirectory($destDir) | Out-Null }
            Copy-Item -LiteralPath $f.FullName -Destination $dest -Force
            $changed.Add(($rel -replace '\\', '/'))
        }
    }

    foreach ($kv in $oldMap.GetEnumerator()) {
        if (-not $newKeys.ContainsKey($kv.Key)) {
            $deleted.Add(($kv.Value.Rel -replace '\\', '/'))
        }
    }

    if ($changed.Count -eq 0) { throw 'No changed files found between the two packages.' }

    $manifest = [ordered]@{
        schema      = 1
        fromVersion = $OldVersion
        toVersion   = $NewVersion
        generatedAt = (Get-Date).ToString('o')
        files       = @($changed)
        deleted     = @($deleted)
    }
    $manifestJson = $manifest | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText(
        (Join-Path $stage 'hubsmx-delta.json'),
        $manifestJson,
        (New-Object System.Text.UTF8Encoding($false))
    )

    $outZip = Join-Path $OutputDir ("HubSMX-delta-v{0}-to-v{1}-win-x64.zip" -f $OldVersion, $NewVersion)
    if (Test-Path -LiteralPath $outZip) { Remove-Item -LiteralPath $outZip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $outZip -CompressionLevel Optimal -Force

    $hash = Get-FileSha256 $outZip
    $sizeKb = [Math]::Round((Get-Item -LiteralPath $outZip).Length / 1KB, 1)
    Write-Output ("Delta package: {0}" -f $outZip)
    Write-Output ("Changed files: {0}, deleted files: {1}" -f $changed.Count, $deleted.Count)
    Write-Output ("Size: {0} KB" -f $sizeKb)
    Write-Output ("SHA256: {0}" -f $hash)
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
