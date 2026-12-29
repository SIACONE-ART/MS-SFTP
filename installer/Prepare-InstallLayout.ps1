[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
$publish = (Resolve-Path -LiteralPath $PublishDir).Path
$dest = [IO.Path]::GetFullPath($Destination)
$root = Split-Path $PSScriptRoot -Parent
if (Test-Path -LiteralPath $dest) { throw 'Layout destination must not exist.' }
$prefix = $publish.TrimEnd([char[]]@([char]92,[char]47)) + [IO.Path]::DirectorySeparatorChar
if ($dest.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Layout destination must be outside the publish directory.'
}
foreach ($file in @('MS-SFTP.exe','MS-SFTP.dll','MS-SFTP-MTSG-QUIC.exe','cli/MS-SFTP-cli.exe','cli/MS-SFTP-cli.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publish $file) -PathType Leaf)) {
        throw "Missing published file: $file"
    }
}
New-Item -ItemType Directory -Path $dest | Out-Null
foreach ($folder in @('core','bin','data','i18n')) {
    New-Item -ItemType Directory -Path (Join-Path $dest $folder) | Out-Null
}
# Keep each apphost with its complete self-contained runtime. Never modify
# the portable publish directory or copy user state into the installer.
foreach ($item in Get-ChildItem -LiteralPath $publish -Force) {
    if ($item.Name -in @('cli','MS-SFTP-MTSG-QUIC.exe')) { continue }
    Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $dest 'core') -Recurse -Force
}
Copy-Item -LiteralPath (Join-Path $publish 'MS-SFTP-MTSG-QUIC.exe') -Destination (Join-Path $dest 'bin')
Copy-Item -LiteralPath (Join-Path $publish 'cli') -Destination (Join-Path $dest 'bin') -Recurse
Copy-Item -LiteralPath (Join-Path $root 'transfer-limits.example.json') -Destination (Join-Path $dest 'data')
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $dest
Set-Content -LiteralPath (Join-Path $dest 'core/.ms-sftp-layout') -Value 'MS-SFTP-layout-v1' -Encoding ASCII
Set-Content -LiteralPath (Join-Path $dest 'i18n/README.txt') -Value 'Language resources remain embedded in the application. External packs are not loaded.' -Encoding ASCII
