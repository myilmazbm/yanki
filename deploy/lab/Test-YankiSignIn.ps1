<#
.SYNOPSIS
    M1 lab acceptance driver: Windows sign-in (Kerberos), the LDAP form, administrator revocation
    with the WebSocket close time on one and two nodes, a user disabled in the directory, and the
    results of the signin-probe tool.

.DESCRIPTION
    Runs against one or two real Yanki nodes that share a database and an Active Directory
    identity source. Every name, address, account and path is a parameter; the script contains
    none. Each check prints one line, PASS or FAIL (or SKIP with the reason), with the measured
    value; the script exits 1 when any check failed.

    Sections, each run when its parameters are given:
      Negotiate  (default; -SkipNegotiate turns it off). Signs in with the caller's Windows
                 identity (Invoke-WebRequest -UseDefaultCredentials, HTTP/1.1), then proves the
                 method: a ticket for HTTP/<node host> in the caller's ticket cache (klist) and
                 the session's authMethod "kerberos" in the admin API. -NodeAddressUrl repeats
                 the sign-in against an address with no SPN, where Windows falls back to NTLM:
                 refused with 403 unless the node allows NTLM.
      Revocation Opens a WebSocket (Hello/Welcome, its own client), revokes the session through
                 DELETE /api/v1/admin/sessions/{id} and measures the time from sending the
                 revoke to receiving the close, -Iterations times. With -SecondNodeUrl the
                 WebSocket is on the second node and the revoke on the first (two-node variant);
                 Welcome.nodeId must differ between the nodes.
      LDAP form  -LdapCredential: a non-admin directory user. Sign-in 200 with a Bearer token,
                 and 403 on an admin endpoint.
      Rate limit -RateLimitUserName: a user principal name that the run may lock out of sign-in
                 for the failure window. Sends -MaxFailuresPerUser wrong passwords (generated,
                 never shown) and expects the same 401 body each time, then 429 with Retry-After.
      Disabled   -DisableAccountDn with -LdapCredential (the same account) and
                 -IdentitySourceId: connects that user, disables the account with the caller's
                 directory rights (ADSI), triggers a sync and waits for the close
                 (Error UNAUTHENTICATED + 1008). With -SqlConnectionString it also estimates the
                 time from the session's revoked_at to the close: revoked_at is stamped by the
                 database server's clock, so the same query reads SYSUTCDATETIME() and the offset
                 to this machine is taken at the midpoint of the round trip (uncertainty: half the
                 round trip plus one clock tick). The account is enabled again at the end.
      Probe      -ProbeResultPath: output files of clients/tools/signin-probe; each must end
                 with result ok, and a measured revoke or sign-out must close within -MaxCloseMs.

    Administrator calls (session list, revoke, sync) use -AdminCredential over the LDAP form when
    it is given, otherwise the caller's own Negotiate session (the caller must be org_admin).

    Self-signed node certificate: -TrustedCertificateThumbprint pins it for this process only;
    nothing is imported into a certificate store.

    What makes each check fail: see docs/operations.md "Kimlik kurulumu" (lab acceptance).
    Passwords and tokens are never printed, logged or written to a file.

.PARAMETER NodeUrl
    Origin of the first node by its DNS name (Kerberos needs the name the SPN carries),
    e.g. https://node1.corp.example:8443.

.PARAMETER SecondNodeUrl
    Origin of the second node (same database) for the two-node revocation.

.PARAMETER NodeAddressUrl
    Origin of the first node by IP address, for the NTLM refusal check.

.PARAMETER ExpectNtlmAllowed
    The node runs with Yanki:Identity:Negotiate:AllowNtlm=true: the address sign-in must succeed
    with authMethod "ntlm" instead of being refused.

.PARAMETER WindowsCredential
    Negotiate with this domain account instead of the caller's logon. For a lab whose only domain
    member is the node: Windows answers a default-credential request to the local machine with NTLM
    (loopback), while an explicit credential makes SSPI fetch a Kerberos ticket for HTTP/<host>.
    That ticket stays in the credential handle, not in the logon session's cache, so the ticket
    check is skipped and the proof is the session's authMethod (and the node's event 2411).

.PARAMETER TrustedCertificateThumbprint
    SHA-1 thumbprint of the node certificate to accept when it does not chain to a trusted root.

.PARAMETER AdminCredential
    An org_admin directory account for the administrator calls, signed in over the LDAP form.

.PARAMETER LdapCredential
    A non-admin directory account for the LDAP form section (and the disabled-user section).

.PARAMETER RateLimitUserName
    User principal name whose sign-in the rate-limit section may block for the failure window.

.PARAMETER MaxFailuresPerUser
    The node's Yanki:Identity:Ldap:MaxFailuresPerUser (default 3).

.PARAMETER DisableAccountDn
    Distinguished name of the -LdapCredential account, to disable it for the disabled-user section.

.PARAMETER IdentitySourceId
    Id of the Active Directory identity source whose sync the disabled-user section triggers.

.PARAMETER SqlConnectionString
    Read-only access to the node database with Windows authentication (Integrated Security=true):
    sessions.revoked_at for the disabled-user timing, audit_logs for the NTLM refusal reason. A
    connection string with a password (Password= or Pwd=) is refused, since it would sit on the
    command line.

.PARAMETER AllowInsecureHttp
    Accept http:// origins for the LDAP-form calls (-AdminCredential, -LdapCredential,
    -RateLimitUserName). Without it the script refuses to send a password to a non-https origin,
    because the node's 403 https_required arrives only after the password crossed the network.

.PARAMETER ProbeResultPath
    One or more files with the JSON-lines output of signin-probe.

.PARAMETER Iterations
    Revocations per variant. Default 5.

.PARAMETER MaxCloseMs
    Upper bound for revoke-to-close. Default 1000 (the M1 exit criterion).

.PARAMETER SyncTimeoutSeconds
    How long the disabled-user section waits for the close after the sync is requested. Default 180.

.PARAMETER SkipNegotiate
    Run without Windows sign-in (requires -AdminCredential for the administrator calls).

.EXAMPLE
    .\Test-YankiSignIn.ps1 -NodeUrl https://node1.corp.example:8443 -SecondNodeUrl https://node1.corp.example:9443

.NOTES
    Windows PowerShell 5.1. Lab tooling: it signs in, revokes sessions and (with -DisableAccountDn)
    changes a directory account; run it only against a lab.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $NodeUrl,
    [string] $SecondNodeUrl,
    [string] $NodeAddressUrl,
    [switch] $ExpectNtlmAllowed,
    [System.Management.Automation.PSCredential] $WindowsCredential,
    [string] $TrustedCertificateThumbprint,
    [System.Management.Automation.PSCredential] $AdminCredential,
    [System.Management.Automation.PSCredential] $LdapCredential,
    [string] $RateLimitUserName,
    [ValidateRange(1, 10)]
    [int] $MaxFailuresPerUser = 3,
    [string] $DisableAccountDn,
    [string] $IdentitySourceId,
    [string] $SqlConnectionString,
    [string[]] $ProbeResultPath,
    [ValidateRange(1, 100)]
    [int] $Iterations = 5,
    [ValidateRange(1, 60000)]
    [int] $MaxCloseMs = 1000,
    [ValidateRange(10, 3600)]
    [int] $SyncTimeoutSeconds = 180,
    [switch] $SkipNegotiate,
    [switch] $AllowInsecureHttp
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Failures = 0
$script:Passes = 0
$DeliveryHeader = @{ 'X-Yanki-Session-Delivery' = 'bearer' }

function Write-Check {
    param(
        [Parameter(Mandatory = $true)][string] $Name,
        [Parameter(Mandatory = $true)][bool] $Condition,
        [Parameter(Mandatory = $true)][string] $Detail
    )
    if ($Condition) { $script:Passes++; Write-Host ("PASS  {0,-26} {1}" -f $Name, $Detail) }
    else { $script:Failures++; Write-Host ("FAIL  {0,-26} {1}" -f $Name, $Detail) }
}

function Write-Skip {
    param([string] $Name, [string] $Reason)
    Write-Host ("SKIP  {0,-26} {1}" -f $Name, $Reason)
}

function Get-Origin {
    param([string] $Url, [string] $ParameterName)
    $uri = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref] $uri) -or $uri.Scheme -notin 'http', 'https') {
        throw "-$ParameterName must be an absolute http(s) URL."
    }
    return $uri.GetLeftPart([UriPartial]::Authority)
}

# --- TLS pinning and the WebSocket client (compiled once per process) ---------------------
# The validation callback runs on I/O threads, where a PowerShell script block has no runspace,
# so both helpers are C#.
if (-not ('YankiLab.Tls' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace YankiLab
{
    public static class Tls
    {
        private static string pinned;

        public static void Install(string thumbprint)
        {
            pinned = string.IsNullOrEmpty(thumbprint) ? null : thumbprint.Replace(" ", string.Empty);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            ServicePointManager.ServerCertificateValidationCallback = Validate;
        }

        private static bool Validate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) { return true; }
            if (pinned == null || certificate == null) { return false; }
            using (var concrete = new X509Certificate2(certificate))
            {
                return string.Equals(concrete.Thumbprint, pinned, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public static class Logon
    {
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

        // AuthenticationId of the calling thread's token (the impersonated one when impersonating),
        // which names the logon session whose ticket cache SSPI uses.
        public static string CurrentLogonId()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                IntPtr buffer = Marshal.AllocHGlobal(256);
                try
                {
                    int returned;
                    if (!GetTokenInformation(identity.Token, 10, buffer, 256, out returned)) { return null; }
                    uint low = (uint)Marshal.ReadInt32(buffer, 8);
                    long high = Marshal.ReadInt32(buffer, 12);
                    return string.Format("0x{0:x}", (high << 32) | low);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
    }

    public sealed class Socket : IDisposable
    {
        private readonly ClientWebSocket ws = new ClientWebSocket();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private Task receiver;
        private Timer pinger;
        private string lastError;
        private long closedAt;
        private int closeCode = -1;

        public string Welcome { get; private set; }
        public string LastError { get { return lastError; } }
        public long ClosedAtTimestamp { get { return Interlocked.Read(ref closedAt); } }
        public int CloseCode { get { return closeCode; } }

        public void Open(string url, string helloJson, int timeoutMs)
        {
            if (!ws.ConnectAsync(new Uri(url), stop.Token).Wait(timeoutMs)) { throw new TimeoutException("WebSocket connect timed out."); }
            Send(helloJson);
            string first = ReceiveText(timeoutMs);
            if (first == null || first.IndexOf("\"welcome\"", StringComparison.Ordinal) < 0)
            {
                lastError = first;
                throw new InvalidOperationException("The first server frame is not a Welcome.");
            }
            Welcome = first;
            receiver = Task.Run(new Action(ReceiveLoop));
            pinger = new Timer(_ => { try { Send("{\"ping\":{\"ts\":\"1\"}}"); } catch (Exception) { } }, null, 10000, 10000);
        }

        public bool WaitClosed(int timeoutMs)
        {
            return receiver != null && receiver.Wait(timeoutMs) && closeCode >= 0;
        }

        private void Send(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            lock (ws) { ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, stop.Token).Wait(); }
        }

        private string ReceiveText(int timeoutMs)
        {
            var buffer = new byte[65536];
            var builder = new StringBuilder();
            while (true)
            {
                Task<WebSocketReceiveResult> pending = ws.ReceiveAsync(new ArraySegment<byte>(buffer), stop.Token);
                if (timeoutMs > 0 && !pending.Wait(timeoutMs)) { throw new TimeoutException("No server frame in time."); }
                WebSocketReceiveResult result = pending.Result;
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Interlocked.Exchange(ref closedAt, Stopwatch.GetTimestamp());
                    closeCode = result.CloseStatus.HasValue ? (int)result.CloseStatus.Value : 1005;
                    return null;
                }
                builder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (result.EndOfMessage) { return builder.ToString(); }
            }
        }

        private void ReceiveLoop()
        {
            try
            {
                while (true)
                {
                    string text = ReceiveText(0);
                    if (text == null) { return; }
                    if (text.IndexOf("\"error\"", StringComparison.Ordinal) >= 0) { lastError = text; }
                }
            }
            catch (Exception)
            {
                if (closeCode < 0) { Interlocked.Exchange(ref closedAt, Stopwatch.GetTimestamp()); closeCode = 1006; }
            }
        }

        public void Dispose()
        {
            if (pinger != null) { pinger.Dispose(); }
            stop.Cancel();
            ws.Dispose();
        }
    }
}
'@
}
[YankiLab.Tls]::Install($TrustedCertificateThumbprint)

$NodeUrl = Get-Origin $NodeUrl 'NodeUrl'
if ($SecondNodeUrl) { $SecondNodeUrl = Get-Origin $SecondNodeUrl 'SecondNodeUrl' }
# Pin the Kerberos target to HTTP/<host>, the SPN a node carries (docs/operations.md), whatever the
# port: a target name the directory does not know makes Negotiate fall back to NTLM.
foreach ($origin in @($NodeUrl, $SecondNodeUrl) | Where-Object { $_ }) {
    [Net.AuthenticationManager]::CustomTargetNameDictionary[$origin + '/'] = 'HTTP/' + ([Uri]$origin).Host
}
if ($NodeAddressUrl) { $NodeAddressUrl = Get-Origin $NodeAddressUrl 'NodeAddressUrl' }
$script:PasswordOverHttp = [bool]$AllowInsecureHttp
if (($AdminCredential -or $LdapCredential -or $RateLimitUserName) -and ([Uri]$NodeUrl).Scheme -ne 'https' -and -not $script:PasswordOverHttp) {
    throw '-NodeUrl is http: the LDAP-form calls would send passwords in clear text. Use https, or -AllowInsecureHttp for a lab node.'
}
if ($SqlConnectionString) {
    $sqlBuilder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder $SqlConnectionString
    if ($sqlBuilder.Password -or -not $sqlBuilder.IntegratedSecurity) {
        throw '-SqlConnectionString must use Integrated Security=true and carry no password.'
    }
}
if ($SkipNegotiate -and -not $AdminCredential -and ($Iterations -gt 0) -and -not $LdapCredential) {
    Write-Warning 'Without Negotiate and without -AdminCredential no administrator call is possible.'
}

# --- HTTP helpers -----------------------------------------------------------------------
# Invoke-WebRequest on Windows PowerShell throws on 4xx/5xx; the response is read from the error.
function Invoke-Yanki {
    param(
        [Parameter(Mandatory = $true)][string] $Method,
        [Parameter(Mandatory = $true)][string] $Url,
        [hashtable] $Headers = @{},
        [string] $Body,
        [switch] $Windows,
        [System.Management.Automation.PSCredential] $Credential
    )
    $arguments = @{ Method = $Method; Uri = $Url; Headers = $Headers; UseBasicParsing = $true; TimeoutSec = 60 }
    if ($Body) { $arguments.Body = [Text.Encoding]::UTF8.GetBytes($Body); $arguments.ContentType = 'application/json' }
    if ($Windows) { $arguments.UseDefaultCredentials = $true }
    if ($Credential) { $arguments.Credential = $Credential }
    try {
        $response = Invoke-WebRequest @arguments
        return [pscustomobject]@{ Status = [int]$response.StatusCode; Body = $response.Content; RetryAfter = $response.Headers['Retry-After'] }
    }
    catch [System.Net.WebException] {
        $failed = $_.Exception.Response
        if (-not $failed) { throw }
        $reader = New-Object IO.StreamReader($failed.GetResponseStream())
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        return [pscustomobject]@{ Status = [int]$failed.StatusCode; Body = $text; RetryAfter = $failed.Headers['Retry-After'] }
    }
}

function ConvertFrom-YankiJson {
    param([string] $Text)
    if (-not $Text) { return $null }
    try { return $Text | ConvertFrom-Json } catch { return $null }
}

# Windows PowerShell's ConvertFrom-Json emits a JSON array as one object; this yields its items.
function Get-JsonArray {
    param([string] $Text)
    foreach ($item in @(ConvertFrom-YankiJson $Text)) { foreach ($inner in $item) { $inner } }
}

function Get-JsonValue {
    param($Object, [string] $Name)
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}

function New-WindowsSession {
    param([string] $Origin)
    if ($WindowsCredential) {
        $r = Invoke-Yanki -Method Post -Url "$Origin/api/v1/auth/negotiate" -Headers $DeliveryHeader -Credential $WindowsCredential
    }
    else { $r = Invoke-Yanki -Method Post -Url "$Origin/api/v1/auth/negotiate" -Headers $DeliveryHeader -Windows }
    return [pscustomobject]@{ Response = $r; Body = (ConvertFrom-YankiJson $r.Body) }
}

function New-LdapSession {
    param([string] $Origin, [System.Management.Automation.PSCredential] $Credential)
    # The node refuses plain HTTP with 403, but only after the password crossed the network.
    if (([Uri]$Origin).Scheme -ne 'https' -and -not $script:PasswordOverHttp) {
        throw "Refusing to send a password to $Origin over plain HTTP (use https, or -AllowInsecureHttp for a lab node)."
    }
    $body = @{ userName = $Credential.UserName; password = $Credential.GetNetworkCredential().Password } | ConvertTo-Json -Compress
    $r = Invoke-Yanki -Method Post -Url "$Origin/api/v1/auth/ldap" -Headers $DeliveryHeader -Body $body
    return [pscustomobject]@{ Response = $r; Body = (ConvertFrom-YankiJson $r.Body) }
}

# A credential with a random wrong password; the value exists only in this process.
function New-WrongCredential {
    param([string] $UserName)
    $secure = New-Object Security.SecureString
    foreach ($c in ([guid]::NewGuid().ToString('N') + 'Aa1!').ToCharArray()) { $secure.AppendChar($c) }
    $secure.MakeReadOnly()
    return (New-Object System.Management.Automation.PSCredential($UserName, $secure))
}

# First row of a query against the node database, as an object[] (null when there is no row).
function Get-SqlRow {
    param([string] $Query, [hashtable] $Parameters = @{})
    $cn = New-Object System.Data.SqlClient.SqlConnection $SqlConnectionString
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = $Query
        foreach ($key in $Parameters.Keys) { [void]$cmd.Parameters.AddWithValue($key, $Parameters[$key]) }
        $reader = $cmd.ExecuteReader()
        try {
            if (-not $reader.Read()) { return $null }
            $values = New-Object object[] $reader.FieldCount
            [void]$reader.GetValues($values)
            return , $values
        }
        finally { $reader.Dispose() }
    }
    finally { $cn.Close() }
}

function Get-Bearer {
    param([string] $Token)
    return @{ Authorization = "Bearer $Token" }
}

function New-HelloJson {
    param([string] $Token)
    $hello = [ordered]@{
        rid   = [guid]::NewGuid().ToString()
        hello = [ordered]@{
            protoVersion = 1
            token        = $Token
            deviceId     = [guid]::NewGuid().ToString()
            client       = [ordered]@{ platform = 'desktop'; appVersion = 'lab-driver'; os = 'windows'; locale = 'en-US' }
        }
    }
    return ($hello | ConvertTo-Json -Depth 5 -Compress)
}

function Open-YankiSocket {
    param([string] $Origin, [string] $Token)
    $socket = New-Object YankiLab.Socket
    $wsUrl = ($Origin -replace '^http', 'ws') + '/ws'
    $socket.Open($wsUrl, (New-HelloJson $Token), 15000)
    $welcome = Get-JsonValue (ConvertFrom-YankiJson $socket.Welcome) 'welcome'
    return [pscustomobject]@{ Socket = $socket; Welcome = $welcome }
}

function Get-ErrorCodeName {
    param([string] $FrameText)
    $frame = ConvertFrom-YankiJson $FrameText
    $err = Get-JsonValue $frame 'error'
    $code = Get-JsonValue $err 'code'
    $rid = Get-JsonValue $err 'rid'
    if ($null -eq $code) { return '<none>' }
    if ($rid) { return "$code(rid)" }
    return [string]$code
}

function ConvertTo-Millisecond {
    param([long] $From, [long] $To)
    return [math]::Round(($To - $From) * 1000.0 / [Diagnostics.Stopwatch]::Frequency, 1)
}

# Session factory for the revocation runs: a fresh session each time, by the section's method.
function New-TargetSession {
    if (-not $SkipNegotiate) { return (New-WindowsSession $NodeUrl) }
    return (New-LdapSession $NodeUrl $LdapCredential)
}

function Measure-Revocation {
    param([string] $Name, [string] $SocketOrigin, [string] $RevokeOrigin, [string] $AdminToken)
    $samples = New-Object System.Collections.Generic.List[double]
    $problems = New-Object System.Collections.Generic.List[string]
    $nodes = @{}
    for ($i = 1; $i -le $Iterations; $i++) {
        $target = New-TargetSession
        if ($target.Response.Status -ne 200 -or -not (Get-JsonValue $target.Body 'token')) {
            $problems.Add("sign-in $i answered $($target.Response.Status)"); continue
        }
        $sessionId = [string](Get-JsonValue $target.Body 'sessionId')
        $opened = $null
        try {
            $opened = Open-YankiSocket $SocketOrigin ([string](Get-JsonValue $target.Body 'token'))
            $nodes[[string](Get-JsonValue $opened.Welcome 'nodeId')] = $true
            # Welcome.sessionId is the connection's own id (docs/protocol.md); the user must match.
            if ([string](Get-JsonValue $opened.Welcome 'userId') -ne [string](Get-JsonValue $target.Body 'userId')) { $problems.Add("Welcome $i names another user") }
            Start-Sleep -Milliseconds 700   # the session is cached and polled on both nodes
            $start = [Diagnostics.Stopwatch]::GetTimestamp()
            $revoke = Invoke-Yanki -Method Delete -Url "$RevokeOrigin/api/v1/admin/sessions/$sessionId" -Headers (Get-Bearer $AdminToken)
            $answered = [Diagnostics.Stopwatch]::GetTimestamp()
            if ($revoke.Status -ne 204) { $problems.Add("revoke $i answered $($revoke.Status)"); continue }
            if (-not $opened.Socket.WaitClosed(10000)) { $problems.Add("socket $i still open after 10 s"); continue }
            $ms = ConvertTo-Millisecond $start $opened.Socket.ClosedAtTimestamp
            # A close before the revoke was sent says nothing about revocation.
            if ($ms -lt 0) { $problems.Add("socket $i closed $(-$ms) ms before the revoke was sent"); continue }
            $samples.Add($ms)
            $code = Get-ErrorCodeName $opened.Socket.LastError
            if ($opened.Socket.CloseCode -ne 1008 -or $code -ne 'ERROR_CODE_UNAUTHENTICATED') {
                $problems.Add("close $i was $($opened.Socket.CloseCode) / $code")
            }
            Write-Verbose ("{0} #{1}: revoke answered in {2} ms, close after {3} ms" -f $Name, $i, (ConvertTo-Millisecond $start $answered), $ms)
        }
        catch {
            $problems.Add("run $i failed: $($_.Exception.GetType().Name): $($_.Exception.Message)")
        }
        finally {
            if ($opened) { $opened.Socket.Dispose() }
        }
    }
    $sorted = @($samples | Sort-Object)
    $max = if ($sorted.Count) { $sorted[-1] } else { -1 }
    $median = if ($sorted.Count) { $sorted[[int][math]::Floor(($sorted.Count - 1) / 2)] } else { -1 }
    $detail = "n=$($sorted.Count)/$Iterations revoke->close median $median ms, max $max ms (bound $MaxCloseMs); close 1008 + UNAUTHENTICATED"
    if ($problems.Count) { $detail += '; ' + ($problems -join '; ') }
    Write-Check $Name ($problems.Count -eq 0 -and $sorted.Count -eq $Iterations -and $max -le $MaxCloseMs) $detail
    return @($nodes.Keys)
}

# --- Negotiate (Kerberos) ---------------------------------------------------------------
Write-Host "Yanki M1 sign-in acceptance against $NodeUrl$(if ($SecondNodeUrl) { " and $SecondNodeUrl" })"
$adminToken = $null
if (-not $SkipNegotiate) {
    $nodeHost = ([Uri]$NodeUrl).Host
    $first = New-WindowsSession $NodeUrl
    $token = [string](Get-JsonValue $first.Body 'token')
    $who = if ($WindowsCredential) { 'with -WindowsCredential' } else { 'as the caller' }
    Write-Check 'negotiate-sign-in' ($first.Response.Status -eq 200 -and $token.Length -gt 0) (
        "POST /api/v1/auth/negotiate $who -> $($first.Response.Status)$(if ($token) { ', token in body' })")
    if ($token) {
        # The ticket cache of the logon session SSPI used: the caller's, also when the caller is an
        # impersonated logon (klist -li needs administrator rights; otherwise the own cache is read).
        $logonId = [YankiLab.Logon]::CurrentLogonId()
        # A child process needs a working directory the impersonated user can read.
        Push-Location -LiteralPath $env:SystemRoot
        try {
            $tickets = (& klist.exe -li $logonId 2>&1 | Out-String)
            if ($LASTEXITCODE -ne 0 -or $tickets -notmatch 'Server:') { $tickets = (& klist.exe 2>&1 | Out-String) }
        }
        finally { Pop-Location }
        $hasTicket = $tickets -match ('(?im)Server:\s*HTTP/' + [regex]::Escape($nodeHost) + '\s*@')
        if ($WindowsCredential -and -not $hasTicket) {
            Write-Skip 'kerberos-ticket' "explicit credential: no HTTP/$nodeHost ticket in the caller's cache (expected); see session-auth-method"
        }
        else {
            Write-Check 'kerberos-ticket' $hasTicket "klist shows a service ticket for HTTP/$nodeHost$(if (-not $hasTicket) { ' (none: the sign-in used NTLM or another name)' })"
        }

        $current = Invoke-Yanki -Method Get -Url "$NodeUrl/api/v1/auth/session" -Headers (Get-Bearer $token)
        $currentBody = ConvertFrom-YankiJson $current.Body
        Write-Check 'session-info' ($current.Status -eq 200 -and (Get-JsonValue $currentBody 'sessionId') -eq (Get-JsonValue $first.Body 'sessionId')) (
            "GET /api/v1/auth/session -> $($current.Status), org_admin=$(Get-JsonValue $currentBody 'isOrgAdmin')")
        if (-not $AdminCredential) { $adminToken = $token }
    }
}
if ($AdminCredential) {
    $admin = New-LdapSession $NodeUrl $AdminCredential
    $adminToken = [string](Get-JsonValue $admin.Body 'token')
    Write-Check 'admin-sign-in' ($admin.Response.Status -eq 200 -and $adminToken.Length -gt 0) "administrator over the LDAP form -> $($admin.Response.Status)"
}

if (-not $SkipNegotiate -and $first.Response.Status -eq 200 -and $adminToken) {
    $userId = [string](Get-JsonValue $first.Body 'userId')
    $list = Invoke-Yanki -Method Get -Url "$NodeUrl/api/v1/admin/users/$userId/sessions" -Headers (Get-Bearer $adminToken)
    $entry = @(Get-JsonArray $list.Body) | Where-Object { $_ -and (Get-JsonValue $_ 'id') -eq (Get-JsonValue $first.Body 'sessionId') }
    $method = if ($entry) { [string](Get-JsonValue $entry 'authMethod') } else { '<not listed>' }
    Write-Check 'session-auth-method' ($list.Status -eq 200 -and $method -eq 'kerberos') "admin session list -> $($list.Status), authMethod $method"
}

if (-not $SkipNegotiate -and $NodeAddressUrl) {
    # The refusal rows that exist before the request, so the reason check below can tell a row this
    # request wrote from an older one. audit_logs.at is the node's clock, not the database's, so the
    # rows are told apart by id, without comparing any clock.
    $knownRefusals = $null
    if ($SqlConnectionString -and -not $ExpectNtlmAllowed) {
        $known = Get-SqlRow "SELECT STRING_AGG(CAST(id AS nvarchar(max)), ',') FROM audit_logs WHERE action = 'sign_in.negotiate.refused';"
        $knownRefusals = if ($known -and $known[0] -isnot [DBNull]) { [string]$known[0] } else { '' }
    }
    $byAddress = New-WindowsSession $NodeAddressUrl
    if ($ExpectNtlmAllowed) {
        $ok = $byAddress.Response.Status -eq 200
        $detail = "sign-in by address -> $($byAddress.Response.Status)"
        if ($ok -and $adminToken) {
            $uid = [string](Get-JsonValue $byAddress.Body 'userId')
            $list = Invoke-Yanki -Method Get -Url "$NodeUrl/api/v1/admin/users/$uid/sessions" -Headers (Get-Bearer $adminToken)
            $entry = @(Get-JsonArray $list.Body) | Where-Object { $_ -and (Get-JsonValue $_ 'id') -eq (Get-JsonValue $byAddress.Body 'sessionId') }
            $m = if ($entry) { [string](Get-JsonValue $entry 'authMethod') } else { '<not listed>' }
            $ok = $m -eq 'ntlm'; $detail += ", authMethod $m"
        }
        Write-Check 'ntlm-allowed' $ok $detail
    }
    else {
        # The 403 body (sign_in_refused) is shared with other Negotiate refusals; the reason is in
        # the audit. The audit gate writes the 1st, 10th, 100th ... refusal of an address per window,
        # so this request may have written no row: then only an older row can give the reason, and
        # the detail says that the reason is not tied to this request.
        $code = Get-JsonValue $byAddress.Body 'code'
        $ok = $byAddress.Response.Status -eq 403
        $detail = "sign-in by address (no SPN, NTLM) -> $($byAddress.Response.Status) $code"
        if ($SqlConnectionString) {
            $select = "SELECT TOP 1 JSON_VALUE(CAST(data AS nvarchar(max)), '$.outcome') FROM audit_logs WHERE action = 'sign_in.negotiate.refused'"
            $row = Get-SqlRow ($select + " AND id NOT IN (SELECT TRY_CAST(value AS uniqueidentifier) FROM STRING_SPLIT(@known, ',') WHERE value <> '') ORDER BY at DESC;") @{ '@known' = $knownRefusals }
            if ($row) {
                $outcome = [string]$row[0]
                $detail += ", audit row written since the request started: outcome $outcome"
            }
            else {
                $row = Get-SqlRow ($select + ' ORDER BY at DESC;')
                $outcome = if ($row) { [string]$row[0] } else { '<no row>' }
                $detail += ", no audit row written for this request (audit gate); newest older row: outcome $outcome (reason NOT tied to this request)"
            }
            $ok = $ok -and $outcome -eq 'ntlm_not_allowed'
        }
        else { $detail += ' (reason not checked: no -SqlConnectionString)' }
        Write-Check 'ntlm-refused' $ok $detail
    }
}

# --- LDAP form ---------------------------------------------------------------------------
$ldapToken = $null
if ($LdapCredential) {
    $ldap = New-LdapSession $NodeUrl $LdapCredential
    $ldapToken = [string](Get-JsonValue $ldap.Body 'token')
    Write-Check 'ldap-sign-in' ($ldap.Response.Status -eq 200 -and $ldapToken.Length -gt 0) "POST /api/v1/auth/ldap -> $($ldap.Response.Status)"
    if ($ldapToken) {
        $forbidden = Invoke-Yanki -Method Get -Url "$NodeUrl/api/v1/admin/identity-sources" -Headers (Get-Bearer $ldapToken)
        Write-Check 'non-admin-forbidden' ($forbidden.Status -eq 403) "non-admin GET /api/v1/admin/identity-sources -> $($forbidden.Status)"
        $out = Invoke-Yanki -Method Post -Url "$NodeUrl/api/v1/auth/signout" -Headers (Get-Bearer $ldapToken)
        $after = Invoke-Yanki -Method Get -Url "$NodeUrl/api/v1/auth/session" -Headers (Get-Bearer $ldapToken)
        Write-Check 'sign-out' ($out.Status -eq 204 -and $after.Status -eq 401) "POST /api/v1/auth/signout -> $($out.Status), the token afterwards -> $($after.Status)"
    }
}

# --- Revocation, one node and two nodes ---------------------------------------------------
$canRevoke = $adminToken -and (-not $SkipNegotiate -or $LdapCredential)
if ($canRevoke) {
    $oneNode = @(Measure-Revocation 'revoke-one-node' $NodeUrl $NodeUrl $adminToken)
    if ($SecondNodeUrl) {
        $twoNode = @(Measure-Revocation 'revoke-two-nodes' $SecondNodeUrl $NodeUrl $adminToken)
        $distinct = $oneNode.Count -eq 1 -and $twoNode.Count -eq 1 -and $oneNode[0] -ne $twoNode[0]
        Write-Check 'two-distinct-nodes' $distinct "Welcome.nodeId first '$($oneNode -join ',')', second '$($twoNode -join ',')'"
    }
    else { Write-Skip 'revoke-two-nodes' 'no -SecondNodeUrl' }
}
else { Write-Skip 'revoke-one-node' 'no administrator session (org_admin caller or -AdminCredential) or no session to revoke' }

# --- Rate limit ----------------------------------------------------------------------------
if ($RateLimitUserName) {
    $bodies = New-Object System.Collections.Generic.List[string]
    $statuses = New-Object System.Collections.Generic.List[int]
    for ($i = 0; $i -lt $MaxFailuresPerUser; $i++) {
        $r = New-LdapSession $NodeUrl (New-WrongCredential $RateLimitUserName)
        $statuses.Add($r.Response.Status); $bodies.Add($r.Response.Body)
    }
    $same = @($bodies | Sort-Object -Unique).Count -eq 1
    Write-Check 'ldap-wrong-password' ((@($statuses | Where-Object { $_ -ne 401 }).Count -eq 0) -and $same) (
        "$MaxFailuresPerUser wrong passwords -> $($statuses -join ','), identical bodies: $same, code $(Get-JsonValue (ConvertFrom-YankiJson $bodies[0]) 'code')")
    $limited = New-LdapSession $NodeUrl (New-WrongCredential $RateLimitUserName)
    Write-Check 'ldap-rate-limit' ($limited.Response.Status -eq 429 -and $limited.Response.RetryAfter) (
        "attempt $($MaxFailuresPerUser + 1) -> $($limited.Response.Status) $(Get-JsonValue $limited.Body 'code'), Retry-After $($limited.Response.RetryAfter)")
}

# --- Disabled in the directory ---------------------------------------------------------------
if ($DisableAccountDn) {
    if (-not $LdapCredential -or -not $IdentitySourceId -or -not $adminToken) {
        Write-Check 'disabled-user' $false '-DisableAccountDn needs -LdapCredential (that account), -IdentitySourceId and an administrator session'
    }
    else {
        $account = [ADSI]"LDAP://$DisableAccountDn"
        $flags = [int]$account.Properties['userAccountControl'].Value
        $opened = $null
        try {
            $victim = New-LdapSession $NodeUrl $LdapCredential
            $victimToken = [string](Get-JsonValue $victim.Body 'token')
            if ($victim.Response.Status -ne 200) { throw "sign-in of the account answered $($victim.Response.Status)" }
            $opened = Open-YankiSocket $NodeUrl $victimToken
            $account.Properties['userAccountControl'].Value = $flags -bor 2
            $account.CommitChanges()
            $requested = [Diagnostics.Stopwatch]::GetTimestamp()
            $sync = Invoke-Yanki -Method Post -Url "$NodeUrl/api/v1/admin/identity-sources/$IdentitySourceId/sync" -Headers (Get-Bearer $adminToken)
            $closed = $opened.Socket.WaitClosed($SyncTimeoutSeconds * 1000)
            $code = Get-ErrorCodeName $opened.Socket.LastError
            $detail = "sync request -> $($sync.Status); "
            if ($closed) { $detail += "closed $($opened.Socket.CloseCode) / $code, $(ConvertTo-Millisecond $requested $opened.Socket.ClosedAtTimestamp) ms after the sync request" }
            else { $detail += "still open after $SyncTimeoutSeconds s" }
            $ok = $sync.Status -eq 202 -and $closed -and $opened.Socket.CloseCode -eq 1008 -and $code -eq 'ERROR_CODE_UNAUTHENTICATED'
            if ($closed -and $SqlConnectionString) {
                # revoked_at is the database server's clock (SYSUTCDATETIME), which may be another
                # machine: read that clock in the same query and place it at the round trip's midpoint
                # on this machine's Stopwatch, so no two wall clocks are compared.
                $cn = New-Object System.Data.SqlClient.SqlConnection $SqlConnectionString
                $cn.Open()
                try {
                    $cmd = $cn.CreateCommand()
                    $cmd.CommandText = 'SELECT revoked_at, SYSUTCDATETIME() FROM sessions WHERE id = @id;'
                    [void]$cmd.Parameters.AddWithValue('@id', [guid](Get-JsonValue $victim.Body 'sessionId'))
                    $sent = [Diagnostics.Stopwatch]::GetTimestamp()
                    $reader = $cmd.ExecuteReader()
                    try {
                        $revokedAt = $null; $dbNow = $null
                        if ($reader.Read()) { $revokedAt = $reader.GetValue(0); $dbNow = $reader.GetDateTime(1) }
                    }
                    finally { $reader.Dispose() }
                    $received = [Diagnostics.Stopwatch]::GetTimestamp()
                }
                finally { $cn.Close() }
                if ($revokedAt -is [DateTime]) {
                    $halfTrip = (ConvertTo-Millisecond $sent $received) / 2
                    $midpoint = $sent + [long](($received - $sent) / 2)
                    # Both database values come from the same clock; 16 ms covers one default Windows tick.
                    $tolerance = [math]::Round($halfTrip + 16, 1)
                    $lag = [math]::Round((ConvertTo-Millisecond $midpoint $opened.Socket.ClosedAtTimestamp) + ($dbNow - $revokedAt).TotalMilliseconds, 1)
                    $detail += "; revoked_at -> close $lag ms +/- $tolerance ms (database clock read in the same query; bound $MaxCloseMs)"
                    if ($lag -lt -$tolerance) { $detail += '; the close precedes revoked_at'; $ok = $false }
                    $ok = $ok -and $lag -le $MaxCloseMs
                }
                else { $detail += '; revoked_at is not set'; $ok = $false }
            }
            Write-Check 'disabled-user' $ok $detail
        }
        catch {
            Write-Check 'disabled-user' $false "failed: $($_.Exception.GetType().Name): $($_.Exception.Message)"
        }
        finally {
            if ($opened) { $opened.Socket.Dispose() }
            $account.Properties['userAccountControl'].Value = $flags
            $account.CommitChanges()
        }
    }
}

# --- signin-probe results ------------------------------------------------------------------
foreach ($path in @($ProbeResultPath | Where-Object { $_ })) {
    $events = @(Get-Content -LiteralPath $path | ForEach-Object { ConvertFrom-YankiJson $_ } | Where-Object { $_ })
    $byName = @{}
    foreach ($e in $events) { $byName[[string](Get-JsonValue $e 'event')] = $e }
    $result = $byName['result']; $closed = $byName['closed']; $welcome = $byName['welcome']
    $name = 'probe ' + [IO.Path]::GetFileNameWithoutExtension($path)
    if (-not $result) { Write-Check $name $false 'no result line'; continue }
    $sinceEnd = Get-JsonValue $closed 'sinceEndRequestMs'
    $detail = "Welcome node $(Get-JsonValue $welcome 'nodeId'); close $(Get-JsonValue $closed 'closeCode') / $(Get-JsonValue $closed 'errorCode')"
    if ($null -ne $sinceEnd) { $detail += ", $sinceEnd ms after the request (bound $MaxCloseMs)" }
    $ok = [bool](Get-JsonValue $result 'ok') -and ($null -eq $sinceEnd -or ([double]$sinceEnd -ge 0 -and [double]$sinceEnd -le $MaxCloseMs))
    if ($null -ne $sinceEnd -and [double]$sinceEnd -lt 0) { $detail += '; closed before the request was sent' }
    # Two-node variant (the probe's --revoke-url differs from --url): the node that took the revoke
    # (its /api/v1/ping nodeId) must not be the Welcome node.
    $revoked = $byName['revoked']
    if ($revoked -and (Get-JsonValue $revoked 'twoNode')) {
        $revokeNode = [string](Get-JsonValue $revoked 'nodeId')
        $distinctNodes = $revokeNode -and $revokeNode -ne [string](Get-JsonValue $welcome 'nodeId')
        $detail += ", revoke on node $(if ($revokeNode) { $revokeNode } else { '<unknown>' })"
        $ok = $ok -and $distinctNodes
    }
    if (-not $ok -and (Get-JsonValue $result 'message')) { $detail += "; $(Get-JsonValue $result 'message')" }
    Write-Check $name $ok $detail
}

Write-Host ("Result: {0} passed, {1} failed." -f $script:Passes, $script:Failures)
if ($script:Failures -gt 0) { exit 1 }
exit 0
