[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Zip,
    [switch]$Deploy
)

$ErrorActionPreference = 'Stop'
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'mod/meitou.json') -Raw | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $manifest.version
}
if ($Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw 'Use a three-part version such as 0.2.0.'
}

$release = Join-Path $PSScriptRoot "bin/Release/$Version"
$mod = Join-Path $release 'Kenshi40K'
$project = Join-Path $PSScriptRoot 'Kenshi40K.csproj'
dotnet build $project --configuration Release --output $mod --nologo "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) {
    throw "The Release build failed with exit code $LASTEXITCODE."
}

$manifest.version = $Version
[IO.File]::WriteAllText((Join-Path $mod 'meitou.json'), ($manifest | ConvertTo-Json -Depth 8),
    [Text.UTF8Encoding]::new($false))
Write-Host "Mod folder: $mod"

if ($Deploy) {
    $destination = 'C:\Portable\Kenshi\mods\Kenshi40K'
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    $assets = Get-ChildItem -LiteralPath $mod |
        Where-Object { $_.Name -notin 'Kenshi40K.dll', 'Kenshi40K.pdb', 'Kenshi40K.deps.json' }
    foreach ($asset in $assets) {
        Copy-Item -LiteralPath $asset.FullName -Destination $destination -Recurse -Force
    }
    $dll = Join-Path $mod 'Kenshi40K.dll'
    $installedDll = Join-Path $destination 'Kenshi40K.dll'
    Copy-Item -LiteralPath $dll -Destination $installedDll -Force
    if ((Get-FileHash -LiteralPath $dll).Hash -ne (Get-FileHash -LiteralPath $installedDll).Hash) {
        throw 'The deployed DLL does not match the local build.'
    }
    Write-Host "Deployed to: $destination"
}

if ($Zip) {
    $archive = Join-Path $release "Kenshi40K-$Version.zip"
    Compress-Archive -LiteralPath $mod -DestinationPath $archive -CompressionLevel Optimal -Force
    Write-Host "ZIP: $archive"
}
