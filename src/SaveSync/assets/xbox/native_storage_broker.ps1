# Own-user protected IPC. Native credentials stay inside the Xbox package process.
# Signs and sends only: GETs of this account's Title Hub history, and requests under the game's Connected Storage for this
# account. Exits when Save Garage closes the pipe, or after a minute if nothing connects.
param([Parameter(Mandatory=$true)][ValidatePattern('^[^"\r\n]+$')][string]$Metadata,
      [Parameter(Mandatory=$true)][ValidatePattern('^XboxSaveTransfer-[0-9a-f]{32}$')][string]$PipeName,
      [Parameter(Mandatory=$true)][ValidatePattern('^[^"\r\n]+$')][string]$ReadyFile)
$ErrorActionPreference = 'Stop'
$state = [ordered]@{ ready = $false; complete = $false; source = 'Xbox-app-native-broker' }
$manager = $null
$pipe = $null
$client = $null
function Save-State { $script:state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReadyFile -Encoding UTF8 }
# The game's title (0x7952987A): every Xbox SCID ends in its title ID. The all-zero SCID is the sign-in session's, which
# reaches no storage at all.
$titleScidSuffix = '7952987a'
$zeroScid = '00000000-0000-0000-0000-000000000000'
function Test-BrokerUrl([string]$url) {
    # Raw checks first: [Uri] would quietly resolve '..' segments and decode escapes before any prefix comparison.
    if ($url -match '[\\#\s]') { return $false }
    $pathPart = $url.Split('?')[0]
    if ($pathPart -match '\.\.|%2e|%2f|%5c|%00' -or $pathPart.Substring([Math]::Min(8, $pathPart.Length)).Contains('//')) { return $false }
    $parsed = $null
    if (-not [Uri]::TryCreate($url, [UriKind]::Absolute, [ref]$parsed)) { return $false }
    return $parsed.Scheme -eq 'https' -and $parsed.IsDefaultPort -and [string]::IsNullOrEmpty($parsed.UserInfo)
}
function Await-Native($operation, $resultType) {
    $pending = $asTask.MakeGenericMethod($resultType).Invoke($null, @($operation))
    if (-not $pending.Wait(30000)) { throw 'Native authentication timed out' }
    return $pending.Result
}
function Get-Credentials([string]$method, [string]$url, [byte[]]$body) {
    $request = [Activator]::CreateInstance($requestType, [object[]]@($method, $url))
    $request.IgnoreTitleIdentity = $true
    if ($null -ne $body -and $body.Length -gt 0) {
        $buffer = [System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions]::AsBuffer($body)
        $requestType.GetProperty('Body').SetValue($request, $buffer, $null)
    }
    # Credentials are generated natively for this method, URL and body; headers are sent below.
    return Await-Native ($user.GetTokenAndSignatureAsync($request)) $tokenType
}
function Send-Native([string]$method, [string]$url, $headers, [byte[]]$body) {
    $script:requestStage = 'GetNativeCredentials'
    $credentials = Get-Credentials $method $url $body
    $message = New-Object System.Net.Http.HttpRequestMessage ([System.Net.Http.HttpMethod]::new($method)), $url
    try {
        if ($null -ne $body -and $body.Length -gt 0) { $message.Content = [System.Net.Http.ByteArrayContent]::new($body) }
        foreach ($property in $headers.PSObject.Properties) {
            $name = [string]$property.Name
            if ($name -in @('authorization', 'signature', 'host', 'content-length', 'cookie')) { continue }
            if ($name -eq 'content-type' -and $null -ne $message.Content) {
                $message.Content.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse([string]$property.Value)
            } else { $null = $message.Headers.TryAddWithoutValidation($name, [string]$property.Value) }
        }
        $null = $message.Headers.TryAddWithoutValidation('Authorization', [string]$credentials.Token)
        if ($credentials.Signature) { $null = $message.Headers.TryAddWithoutValidation('Signature', [string]$credentials.Signature) }
        $script:requestStage = 'HttpSend'
        $response = $client.SendAsync($message).GetAwaiter().GetResult()
        try {
            $bytes = $response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
            $kept = @{}
            foreach ($header in $response.Headers) {
                if ($header.Key.ToLowerInvariant() -in @('etag', 'x-xbl-lock-ext', 'retry-after', 'x-err', 'x-ms-error-code', 'date', 'ms-cv')) {
                    $kept[$header.Key.ToLowerInvariant()] = $header.Value -join ','
                }
            }
            if ($response.Content.Headers.ContentType) { $kept['content-type'] = [string]$response.Content.Headers.ContentType }
            return @{ status = [int]$response.StatusCode; headers = $kept; body_base64 = [Convert]::ToBase64String($bytes) }
        } finally { $response.Dispose() }
    } finally { $message.Dispose() }
}
try {
    $target = Get-Content -LiteralPath $Metadata -Raw | ConvertFrom-Json
    $scid = ([string]$target.scid).ToLowerInvariant()
    if ($scid -notmatch '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$') { throw 'Invalid SCID' }
    if ($scid -ne $zeroScid -and -not $scid.EndsWith($titleScidSuffix)) { throw 'Only the game''s own cloud storage is permitted' }
    if ($target.xuid -and [string]$target.xuid -notmatch '^[0-9]{1,20}$') { throw 'Invalid XUID' }
    $target.scid = $scid
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    Add-Type -AssemblyName System.Net.Http
    $initType = [Type]::GetType('Microsoft.GamePlatform.Services.Identity.XboxAuthInitializationArgs, Microsoft.GamePlatform.Services, ContentType=WindowsRuntime', $true)
    $managerType = [Type]::GetType('Microsoft.GamePlatform.Services.Identity.XboxAuthManager, Microsoft.GamePlatform.Services, ContentType=WindowsRuntime', $true)
    $userType = [Type]::GetType('Microsoft.GamePlatform.Services.Identity.User, Microsoft.GamePlatform.Services, ContentType=WindowsRuntime', $true)
    $requestType = [Type]::GetType('Microsoft.GamePlatform.Services.Identity.TokenRequest, Microsoft.GamePlatform.Services, ContentType=WindowsRuntime', $true)
    $tokenType = [Type]::GetType('Microsoft.GamePlatform.Services.Identity.TokenRequestResult, Microsoft.GamePlatform.Services, ContentType=WindowsRuntime', $true)
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetGenericArguments().Count -eq 1 -and $_.GetParameters().Count -eq 1 } | Select-Object -First 1
    $init = [Activator]::CreateInstance($initType, [object[]]@('000000004424da1f', [uint32]704208617))
    $manager = [Activator]::CreateInstance($managerType, [object[]]@($init))
    $user = Await-Native ($manager.TryAddDefaultUserSilentlyAsync()) $userType
    if ($null -eq $user -or -not [string]$user.XuidStr) { throw 'No Xbox app account is signed in' }
    if ($target.xuid -and [string]$user.XuidStr -ne [string]$target.xuid) { throw 'Selected Xbox app account mismatch' }
    $target.xuid = [string]$user.XuidStr
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $handler.UseProxy = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $profileUrl = 'https://profile.xboxlive.com/users/me/profile/settings?settings=Gamertag'
    $profile = Send-Native 'GET' $profileUrl ([pscustomobject]@{ 'x-xbl-contract-version' = '2' }) $null
    if ($profile.status -ne 200) { throw 'Native server profile verification failed' }
    $profileJson = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($profile.body_base64)) | ConvertFrom-Json
    if ([string]$profileJson.profileUsers[0].id -ne [string]$target.xuid) { throw 'Native profile identity mismatch' }
    $storagePrefix = 'https://titlestorage.xboxlive.com/connectedstorage/users/xuid(' + $target.xuid + ')/scids/' + $target.scid
    $titlePrefix = 'https://titlehub.xboxlive.com/users/xuid(' + $target.xuid + ')/titles/titlehistory/'
    $security = [System.IO.Pipes.PipeSecurity]::new()
    $ownerSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
    $security.SetAccessRuleProtection($true, $false)
    $rule = [System.IO.Pipes.PipeAccessRule]::new($ownerSid, [System.IO.Pipes.PipeAccessRights]::FullControl, [System.Security.AccessControl.AccessControlType]::Allow)
    $security.AddAccessRule($rule)
    $pipe = [System.IO.Pipes.NamedPipeServerStream]::new($PipeName, [System.IO.Pipes.PipeDirection]::InOut, 1, [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous, 65536, 65536, $security)
    $state.ready = $true
    $state.xuid = [string]$target.xuid
    $state.gamertag = [string]$user.Gamertag
    $state.server_profile_verified = $true
    Save-State
    # Never wait forever: if Save Garage stopped before connecting, stop too.
    $connecting = $pipe.WaitForConnectionAsync()
    if (-not $connecting.Wait(60000)) { throw 'Save Garage did not connect to the broker' }
    $reader = [IO.StreamReader]::new($pipe, [Text.UTF8Encoding]::new($false), $false, 65536, $true)
    $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 65536, $true)
    $writer.AutoFlush = $true
    while ($pipe.IsConnected) {
        $line = $reader.ReadLine()
        if ($null -eq $line) { break }
        $command = $line | ConvertFrom-Json
        if ($command.command -eq 'close') { $writer.WriteLine('{"closed":true}'); break }
        try {
            $url = [string]$command.url
            $method = ([string]$command.method).ToUpperInvariant()
            if (-not (Test-BrokerUrl $url)) { throw 'Broker target outside confirmed account/title' }
            $isDiscovery = $method -eq 'GET' -and $url.StartsWith($titlePrefix, [StringComparison]::Ordinal)
            $isStorage = $scid -ne $zeroScid -and ($url -eq $storagePrefix -or $url.StartsWith($storagePrefix + '/', [StringComparison]::Ordinal) -or $url.StartsWith($storagePrefix + '?', [StringComparison]::Ordinal))
            if (-not ($isDiscovery -or $isStorage)) { throw 'Broker target outside confirmed account/title' }
            if ($method -notin @('GET', 'POST', 'PUT', 'DELETE')) { throw 'Unsupported broker HTTP method' }
            if ($method -eq 'DELETE' -and -not $url.StartsWith($storagePrefix + '/lock?', [StringComparison]::Ordinal)) { throw 'Only lock release DELETE is permitted' }
            $body = [Convert]::FromBase64String([string]$command.body_base64)
            $reply = Send-Native $method $url $command.headers $body
        } catch {
            $deep = $_.Exception
            while ($null -ne $deep.InnerException) { $deep = $deep.InnerException }
            $safeMessage = [string]$deep.Message
            $safeMessage = [regex]::Replace($safeMessage, 'https?://\S+|eyJ[A-Za-z0-9_.-]+|[A-Za-z0-9_+/=-]{48,}', '[redacted]')
            if ($safeMessage.Length -gt 240) { $safeMessage = $safeMessage.Substring(0, 240) }
            $reply = @{ native_error = $deep.GetType().FullName; hresult = ('0x{0:X8}' -f ($deep.HResult -band 0xffffffffL)); stage = $script:requestStage; diagnostic = $safeMessage }
        }
        $writer.WriteLine(($reply | ConvertTo-Json -Depth 8 -Compress))
    }
} catch {
    $deep = $_.Exception
    while ($null -ne $deep.InnerException) { $deep = $deep.InnerException }
    $state.errorType = $deep.GetType().FullName
    $state.hresult = ('0x{0:X8}' -f ($deep.HResult -band 0xffffffffL))
    $state.errorLine = $_.InvocationInfo.ScriptLineNumber
    # Only this script's own reasons are copied (they name no account), so Save Garage can say what to do.
    $knownReasons = @('No Xbox app account is signed in', 'Native server profile verification failed', 'Selected Xbox app account mismatch',
                      'Native profile identity mismatch', 'Native authentication timed out')
    if ($knownReasons -contains [string]$deep.Message) { $state.reason = [string]$deep.Message }
} finally {
    if ($null -ne $pipe) { $pipe.Dispose() }
    if ($null -ne $client) { $client.Dispose() }
    if ($null -ne $manager) { try { $manager.Dispose() } catch {} }
    $state.complete = $true
    try { Save-State } catch {}   # Save Garage may already have removed the session folder
}
