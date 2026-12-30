param(
    [string]$Version = "",
    [string]$IsccPath = "E:\Program Files\Inno Setup 6\ISCC.exe"
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$csproj = Join-Path $root 'src\HubSMX\HubSMX.csproj'
$iss = Join-Path $PSScriptRoot 'installer\HubSMX.iss'
$dist = Join-Path $root 'dist-installer'
$app = Join-Path $dist 'app'

if ([string]::IsNullOrWhiteSpace($Version)) {
    $xml = [xml](Get-Content -LiteralPath $csproj -Encoding UTF8 -Raw)
    $Version = $xml.Project.PropertyGroup.Version | Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($Version)) { throw 'Cannot determine version from csproj.' }
if (-not (Test-Path -LiteralPath $IsccPath)) {
    throw "Inno Setup compiler not found: $IsccPath"
}

if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
New-Item -ItemType Directory -Path $app -Force | Out-Null

$dotnet = 'E:\Program Files\dotnet-sdk-8\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }

& $dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $app /p:DebugType=None /p:DebugSymbols=false --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$guide = Join-Path $root 'docs\使用说明.md'
if (Test-Path -LiteralPath $guide) { Copy-Item -LiteralPath $guide -Destination (Join-Path $app '使用说明.md') -Force }

& $IsccPath "/DMyAppVersion=$Version" $iss
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

$setup = Join-Path $dist ("HubSMX-Setup-v{0}-win-x64.exe" -f $Version)
$hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
$sizeMb = [Math]::Round((Get-Item -LiteralPath $setup).Length / 1MB, 2)
Write-Output ("Installer: {0}" -f $setup)
Write-Output ("Size: {0} MB" -f $sizeMb)
Write-Output ("SHA256: {0}" -f $hash)