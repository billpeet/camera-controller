[CmdletBinding()]
param(
    [string]$Server = 'https://127.0.0.1:52742',
    [string]$TokenFile,
    [string]$Certificate,
    [ValidateSet('state','health','updates','activate','release','nudge','stop','zoom','home','recall','save')][string]$Action = 'state',
    [int]$Pan, [int]$Tilt, [int]$Value, [int]$Slot, [int]$ConfirmSlot
)
$ErrorActionPreference = 'Stop'
if (-not $TokenFile) { $TokenFile = Join-Path $PSScriptRoot 'private\token.txt' }
if (-not $Certificate) { $Certificate = Join-Path $PSScriptRoot 'server.cer' }
$uri = [Uri]$Server
if ($uri.Scheme -ne 'https' -or $uri.AbsolutePath -ne '/' -or $uri.Query -or $uri.UserInfo -or $uri.Fragment) { throw 'Provide an HTTPS origin only.' }
# Pin the exact DER certificate. Never install a global certificate validation override.
Add-Type -AssemblyName System.Net.Http
if (-not ('RallyPinnedClient' -as [type])) {
    $references = if ($PSVersionTable.PSEdition -eq 'Desktop') { @('System.Net.Http.dll','System.dll') } else { @('System.Net.Http','System.Net.Security','System.Security.Cryptography','System.Net.Primitives','System.Security.Cryptography.X509Certificates') }
    Add-Type -ReferencedAssemblies $references -TypeDefinition @'
using System;
using System.Net.Http;
public static class RallyPinnedClient {
    public static HttpClient Create(byte[] certificate) {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        var pin = Convert.ToBase64String(certificate);
        handler.ServerCertificateCustomValidationCallback = (req, cert, chain, errors) =>
            cert != null && cert.NotAfter.ToUniversalTime() > DateTime.UtcNow &&
            cert.NotBefore.ToUniversalTime() <= DateTime.UtcNow && Convert.ToBase64String(cert.RawData) == pin;
        return new HttpClient(handler);
    }
}
'@
}
$client = [RallyPinnedClient]::Create([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Certificate).Path))
try {
    $client.Timeout = [TimeSpan]::FromSeconds(20)
    $client.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',(Get-Content -LiteralPath $TokenFile -Raw).Trim())
    $path = '/api/camera'
    $body = @{}
    switch ($Action) {
        'state' {}
        'health' { $path = '/health' }
        'updates' { $path = '/api/updates' }
        'zoom' { $path += '/zoom'; $body = @{value=$Value} }
        'nudge' { $path += '/nudge'; $body = @{pan=$Pan;tilt=$Tilt} }
        'recall' { $path += "/presets/$Slot/recall" }
        'save' { $path += "/presets/$Slot/save"; $body = @{confirmSlot=$ConfirmSlot} }
        default { $path += "/$Action" }
    }
    $url = [Uri]::new($uri,$path)
    if ($Action -in 'state','health','updates') { $response = $client.GetAsync($url).GetAwaiter().GetResult() }
    else {
        $content = [Net.Http.StringContent]::new(($body | ConvertTo-Json -Compress),[Text.Encoding]::UTF8,'application/json')
        $response = $client.PostAsync($url,$content).GetAwaiter().GetResult()
    }
    $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) { throw "HTTP $([int]$response.StatusCode) $text" }
    $text | ConvertFrom-Json
} finally { $client.Dispose() }
