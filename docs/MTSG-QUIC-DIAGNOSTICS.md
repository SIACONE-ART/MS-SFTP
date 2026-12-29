# MTSG QUIC helper diagnostics (1.9.0.1)

The Go helper is used for HTTP/3 when native Windows QUIC is unavailable, and for HTTPS pairing on older Windows. Each bridge verifies the helper's exact application version and protocol before the first request. Do not substitute an older helper or disable certificate checks. The native Windows QUIC path is unchanged.

Installed path: `bin/MS-SFTP-MTSG-QUIC.exe`. Portable path: beside `MS-SFTP.exe`.

```powershell
& 'D:\MS SFTP (x64)\bin\MS-SFTP-MTSG-QUIC.exe' --version
# MS-SFTP-MTSG-QUIC 1.9.0.1 IPC=1 API=v1,v2 DIAG=1
```

The existing IPC protocol is preserved. On failure the helper returns exit code 1 and stderr begins with `MTSG-DIAG <CODE>`, followed by a fixed explanation. Stdout remains reserved for HTTP response framing. The GUI accepts only known codes and translates the explanation.

| Diagnostic | Meaning |
| --- | --- |
| REQUEST_FORMAT | Invalid or incomplete UTF-8 JSON request |
| REQUEST_URL | Invalid HTTPS endpoint |
| REQUEST_PIN | Invalid certificate pin format |
| REQUEST_TOKEN | Invalid token format, not an authentication decision |
| REQUEST_ROUTE | Unsupported method or route |
| REQUEST_BODY | Invalid request body, digest, range or length |
| DNS_FAILED | Name resolution failure |
| QUIC_HANDSHAKE_TIMEOUT | QUIC handshake timed out |
| QUIC_TIMEOUT | QUIC operation timed out |
| QUIC_VERSION | Incompatible QUIC version |
| QUIC_TRANSPORT | Other QUIC transport failure |
| UDP_REFUSED | UDP endpoint refused connection |
| TLS_FAILED | TLS handshake failure |
| TLS_NO_CERT | No peer certificate |
| TLS_CERT_DATE | Certificate not yet valid or expired |
| TLS_PIN_MISMATCH | Presented certificate does not match trusted pin |
| TCP_REFUSED | TCP pairing refused |
| TCP_TIMEOUT | TCP pairing timed out |
| TCP_TRANSPORT | Other TCP pairing failure |
| RESPONSE_PROTOCOL | Invalid response protocol or encoding |
| RESPONSE_SIZE | Response exceeded its size limit |
| RESPONSE_RANGE | Invalid byte interval |
| RESPONSE_STREAM | I/O or response length failure |

The GUI also reports HELPER_MISSING, HELPER_START_FAILED, HELPER_ARCHITECTURE, HELPER_ACCESS_DENIED, HELPER_VERSION_MISMATCH and UNKNOWN_FAILURE. Do not replace the pin until verified by a trusted channel. No raw transport error, endpoint, fingerprint, token, or filename is printed by these diagnostics. A handshake timeout is not proof of UDP blocking.

A read-only transport probe can be run directly using a deliberately invalid token (no secrets are needed except a previously verified fingerprint; do not share the real token). The server's HTTP 401 demonstrates an authenticated TLS connection to an HTTP endpoint, not successful login.

```powershell
$helper = 'D:\MS SFTP (x64)\bin\MS-SFTP-MTSG-QUIC.exe'
$origin = (Read-Host 'MTSG HTTPS origin').TrimEnd('/')
$pin = (Read-Host 'Certificate fingerprint').Trim()
if ($origin -notmatch '^https://' -or $pin -notmatch '^[0-9a-fA-F]{64}$') {
    throw 'Enter a valid HTTPS origin and certificate fingerprint.'
}
foreach ($route in @('/v1/probe','/v2/capabilities')) {
    $request = @{URL="$origin$route";Method='GET';Token=('0'*64);Pin=$pin;Digest='';Length=0;Range=''} | ConvertTo-Json -Compress
    $result = $request | & $helper
    $code = $LASTEXITCODE
    Write-Host "$route : ExitCode=$code"
    $result | Select-Object -First 1
}
```

If using IPv6, enclose literal addresses in brackets. Verify the server's TCP/QUIC readiness on its local GUI, then test its direct IP from the client; a local readiness success does not prove external UDP reachability. MTSG data has no TCP downgrade. The helper diagnostics do not change routes, firewall or DNS.
