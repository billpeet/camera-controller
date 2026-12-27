param([string]$Name)
. "$PSScriptRoot\..\scripts\controller\GuestCloud.ps1"

# Replace HTTPS at the process boundary. CI never contacts a live account.
function Invoke-RestMethod($Uri, $Method, $Headers, $Body) {
    if ($Uri -ceq 'https://example.cloudflareaccess.com/cdn-cgi/access/certs' -and !$Headers) {
        return @{keys=@(@{kid='test-key'})}
    }
    if ($Uri -ceq 'https://rtc.live.cloudflare.com/v1/turn/keys/example/credentials/generate-ice-servers' -and
        $Method -ceq 'Post' -and $Headers.Authorization -ceq 'Bearer sample' -and ($Body | ConvertFrom-Json).ttl -eq 120) {
        return @{iceServers=@(@{username='test-relay';credential='sample'})}
    }
    throw 'Unexpected request'
}
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
Start-GuestCloud $sid $Name @{team='example';turnId='example';turnSecret='sample'}
