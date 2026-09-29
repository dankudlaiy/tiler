<#
Builds a release into dist\:
  Tiler.exe       one file with .NET inside: runs on any Windows 10/11 x64. The updater downloads this one.
  Tiler-net.exe   small, needs the .NET 10 Desktop Runtime installed.
  SHA256SUMS.txt  checksums of both.
  winget\         manifests for the winget-pkgs repository, pointing at the GitHub release.

The version comes from src\Tiler\Tiler.csproj; the GitHub release must be tagged v<version>, with Tiler.exe attached.
#>
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'dist'
$version = ([xml](Get-Content (Join-Path $root 'src\Tiler\Tiler.csproj'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw 'No <Version> in src\Tiler\Tiler.csproj' }

if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
$common = @('-c', 'Release', '-r', 'win-x64', '-p:PublishSingleFile=true', '-p:DebugType=none')

dotnet publish (Join-Path $root 'src\Tiler') @common --self-contained `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o (Join-Path $dist 'full')
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet publish (Join-Path $root 'src\Tiler') @common --no-self-contained -o (Join-Path $dist 'net')
if ($LASTEXITCODE) { exit $LASTEXITCODE }

Move-Item (Join-Path $dist 'full\Tiler.exe') (Join-Path $dist 'Tiler.exe')
Move-Item (Join-Path $dist 'net\Tiler.exe') (Join-Path $dist 'Tiler-net.exe')
Remove-Item (Join-Path $dist 'full'), (Join-Path $dist 'net') -Recurse -Force

$sums = foreach ($name in 'Tiler.exe', 'Tiler-net.exe') {
    '{0}  {1}' -f (Get-FileHash (Join-Path $dist $name) -Algorithm SHA256).Hash.ToLowerInvariant(), $name
}
Set-Content (Join-Path $dist 'SHA256SUMS.txt') $sums -Encoding ascii
$hash = (Get-FileHash (Join-Path $dist 'Tiler.exe') -Algorithm SHA256).Hash

# winget-pkgs layout: manifests\<first letter>\<publisher>\<name>\<version>\
$id = 'dankudlaiy.Tiler'
$manifests = Join-Path $dist "winget\manifests\d\dankudlaiy\Tiler\$version"
New-Item -ItemType Directory -Force $manifests | Out-Null
Set-Content (Join-Path $manifests "$id.yaml") -Encoding utf8 @"
PackageIdentifier: $id
PackageVersion: $version
DefaultLocale: ru-RU
ManifestType: version
ManifestVersion: 1.6.0
"@
Set-Content (Join-Path $manifests "$id.installer.yaml") -Encoding utf8 @"
PackageIdentifier: $id
PackageVersion: $version
InstallerType: portable
Commands:
  - tiler
Installers:
  - Architecture: x64
    InstallerUrl: https://github.com/dankudlaiy/tiler/releases/download/v$version/Tiler.exe
    InstallerSha256: $hash
ManifestType: installer
ManifestVersion: 1.6.0
"@
Set-Content (Join-Path $manifests "$id.locale.ru-RU.yaml") -Encoding utf8 @"
PackageIdentifier: $id
PackageVersion: $version
PackageLocale: ru-RU
Publisher: Dan Kudlai
PackageName: Tiler
PackageUrl: https://github.com/dankudlaiy/tiler
License: TODO
ShortDescription: Раскладка окон для Windows мышью, без настройки. Куда встанет окно, решает место, где его отпустили.
Tags:
  - tiling
  - window-manager
ManifestType: defaultLocale
ManifestVersion: 1.6.0
"@

Get-ChildItem $dist -File | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } } | Format-Table -AutoSize
"Version $version. Release: tag v$version, attach dist\Tiler.exe (and Tiler-net.exe)."
