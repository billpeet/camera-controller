# Optional local helper for installations where the controller service cannot
# reach Cloudflare over HTTPS. Only the two fixed operations below are accepted.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Request-GuestCloud($Config, [int]$Ttl) {
    if ($Ttl -eq 0) {
        $url = "https://$($Config.team).cloudflareaccess.com/cdn-cgi/access/certs"
        return Invoke-RestMethod -Uri $url -MaximumRedirection 0 -TimeoutSec 7
    }
    if ($Ttl -lt 60 -or $Ttl -gt 7215) { throw 'Invalid lifetime' }
    $url = "https://rtc.live.cloudflare.com/v1/turn/keys/$($Config.turnId)/credentials/generate-ice-servers"
    Invoke-RestMethod -Uri $url -Method Post -Headers @{Authorization="Bearer $($Config.turnSecret)"} `
        -Body (@{ttl=$Ttl} | ConvertTo-Json -Compress) -ContentType 'application/json' -MaximumRedirection 0 -TimeoutSec 7
}

function Start-GuestCloud($ServiceSid, $Name, $Config) {
    $acl = New-Object IO.Pipes.PipeSecurity
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl.SetOwner($user)
    $network = [Security.Principal.SecurityIdentifier]::new('S-1-5-2')
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($network,'FullControl','Deny'))
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($user,'FullControl','Allow'))
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($ServiceSid,'ReadWrite,ReadPermissions','Allow'))
    $pipe = [IO.Pipes.NamedPipeServerStream]::new($Name,'InOut',1,'Byte','None',1024,65536,$acl)
    $utf8 = [Text.UTF8Encoding]::new($false)
    try {
        while ($true) {
            $pipe.WaitForConnection()
            try {
                $reader = [IO.StreamReader]::new($pipe,$utf8,$false,1024,$true)
                try {
                    $request = $reader.ReadLine() | ConvertFrom-Json
                    if ($null -eq $request.ttl) { throw 'Missing lifetime' }
                    $result = Request-GuestCloud $Config $request.ttl
                    $json = ConvertTo-Json -InputObject $result -Depth 10 -Compress
                } catch {
                    $json = '{}'
                } finally { $reader.Dispose() }
                $bytes = $utf8.GetBytes($json + [char]10)
                $pipe.Write($bytes,0,$bytes.Length)
                $pipe.WaitForPipeDrain()
            } catch [IO.IOException] {
                # The client may disconnect during a request.
            } finally { $pipe.Disconnect() }
        }
    } finally { $pipe.Dispose() }
}

if ($MyInvocation.InvocationName -ne '.') {
    $config = Get-Content -LiteralPath "$PSScriptRoot\cloud.json" -Raw | ConvertFrom-Json
    if ($config.team -notmatch '\A[a-z0-9-]+\z' -or $config.turnId -notmatch '\A[a-f0-9]{32}\z' -or !$config.turnSecret) {
        throw 'Invalid Cloudflare settings'
    }
    $service = [Security.Principal.NTAccount]::new('NT SERVICE','CameraController')
    Start-GuestCloud ($service.Translate([Security.Principal.SecurityIdentifier])) 'CameraController.GuestCloud' $config
}
