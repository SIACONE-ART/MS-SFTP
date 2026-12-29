[CmdletBinding()]
param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'
$helper = (Resolve-Path -LiteralPath $Path).Path
# The local helper preserves its existing MTSG-DIAG stderr contract.
function Assert-HelperFailure([string]$InputLine, [string]$Diagnostic, [string]$Description) {
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $helper
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.StandardInputEncoding = New-Object System.Text.UTF8Encoding($false)
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $p = [System.Diagnostics.Process]::Start($start)
    try {
        $p.StandardInput.WriteLine($InputLine)
        $p.StandardInput.Close()
        if (-not $p.WaitForExit(10000)) { $p.Kill(); throw 'Invalid helper fixture timed out' }
        $err = $p.StandardError.ReadToEnd().Trim() -replace "`r`n", "`n"
        $expect = "MTSG-DIAG $Diagnostic`n$Description"
        if ($p.ExitCode -ne 1 -or $p.StandardOutput.ReadToEnd() -ne '' -or $err -ne $expect) {
            throw "Unexpected helper failure contract for $Diagnostic"
        }
    } finally { $p.Dispose() }
}
Assert-HelperFailure 'not-json-sensitive-fixture' 'REQUEST_FORMAT' 'Expected one UTF-8 JSON request line (maximum 8191 bytes).'
Assert-HelperFailure '{"Pin":"sensitive-fixture"}' 'REQUEST_PIN' 'Expected a 64-digit hexadecimal certificate fingerprint.'
Assert-HelperFailure (([string][char]0xFEFF) + '{"Pin":"sensitive-fixture"}') 'REQUEST_PIN' 'Expected a 64-digit hexadecimal certificate fingerprint.'
$pin = '0' * 64
Assert-HelperFailure ('{"Pin":"' + $pin + '","URL":"http://invalid.example"}') 'REQUEST_URL' 'Expected an HTTPS URL for a supported MTSG API.'
Assert-HelperFailure ('{"Pin":"' + $pin + '","URL":"https://invalid.example/v1/probe","Method":"GET","Token":"invalid-token-fixture"}') 'REQUEST_TOKEN' 'Expected a 64-digit hexadecimal Data Token.'
Assert-HelperFailure ('{"Pin":"' + $pin + '","Token":"' + $pin + '","URL":"https://invalid.example/v1/admin/status","Method":"GET"}') 'REQUEST_ROUTE' 'The method or API route is unsupported by this helper.'
Write-Host 'PASS helper bounded diagnostics, BOM and credential isolation'
