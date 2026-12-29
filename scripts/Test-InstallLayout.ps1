[CmdletBinding()]
param([Parameter(Mandatory)][string]$PublishDir)
$ErrorActionPreference = 'Stop'
$publish = (Resolve-Path -LiteralPath $PublishDir).Path
$stage = Join-Path ([IO.Path]::GetTempPath()) ('MS-SFTP-layout-test-' + [Guid]::NewGuid().ToString('N'))
function Assert-SameFile([string]$Source, [string]$Destination) {
    if (-not (Test-Path -LiteralPath $Destination -PathType Leaf)) { throw "Missing layout file: $Destination" }
    if ((Get-FileHash -LiteralPath $Source).Hash -ne (Get-FileHash -LiteralPath $Destination).Hash) {
        throw "Layout file differs: $Destination"
    }
}
try {
    & (Join-Path (Split-Path $PSScriptRoot -Parent) 'installer/Prepare-InstallLayout.ps1') -PublishDir $publish -Destination $stage
    foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse -Force) {
        $relative = $file.FullName.Substring($publish.TrimEnd([char[]]@([char]92,[char]47)).Length + 1)
        $target = if ($relative -eq 'MS-SFTP-MTSG-QUIC.exe') { 'bin/MS-SFTP-MTSG-QUIC.exe' }
                  elseif ($relative -match '^cli[\\/]') { 'bin/' + $relative }
                  else { 'core/' + $relative }
        Assert-SameFile $file.FullName (Join-Path $stage $target)
    }
    foreach ($file in @('core/.ms-sftp-layout','data/transfer-limits.example.json','i18n/README.txt','LICENSE')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $file) -PathType Leaf)) { throw "Missing $file" }
    }
    foreach ($file in @('MS-SFTP.exe','MS-SFTP-MTSG-QUIC.exe','cli','core/cli','core/MS-SFTP-MTSG-QUIC.exe')) {
        if (Test-Path -LiteralPath (Join-Path $stage $file)) { throw "Unexpected old-layout entry: $file" }
    }
    Write-Host 'PASS structured installer layout and portable payload preservation'
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
