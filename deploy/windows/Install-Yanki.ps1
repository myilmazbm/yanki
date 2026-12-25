<#
.SYNOPSIS
    Installs or upgrades a Yanki node on Windows Server: folders, ACLs, configuration,
    the "Yanki" Windows service, firewall rules, and a final `yanki doctor` run.

.DESCRIPTION
    Idempotent. Running it again on an installed node stops the service, refreshes the
    binaries and service registration and starts it back up; nothing is duplicated. An
    existing DataDir\appsettings.json is kept unless -ConfigOnly or -Force is given, and
    the logon account of an existing service changes only when -ServiceAccount is passed.

    What it does, in order:

      1. verifies elevation and the role list; when the service does not run as LocalSystem, finds the
         private key files of the certificates it is given (-CertificateThumbprint,
         -MeshCertificateThumbprint, a relay's -RelayCertificateThumbprint) and grants the service
         account Read on each. A grant that cannot be made stops the script here, before a folder,
         a file or the service is touched (-SkipKeyGrant when that grant was made by hand);
      2. creates InstallDir, DataDir and DataDir\logs, and DataDir\index (the search index
         of the rendered configuration) with a protected ACL: the service account, SYSTEM
         and Administrators only, no inheritance, because the index holds message text
         (the same ACL the node gives a directory it creates itself; `yanki doctor`
         reports wider read access as an error);
      3. grants the service account Read & Execute on InstallDir and Modify on DataDir
         (skipped for LocalSystem, which already has both) and creates the Windows
         Event Log source "Yanki" in the Application log;
      4. copies the publish output into InstallDir (service stopped first), without
         msalruntime.dll (no redistribution grant, as in the MSI), and the project's
         licence (LICENSE.txt) and THIRD-PARTY-NOTICES.md next to it, taken from
         SourceDir or else from the repository root; stops before changing anything
         when neither has them;
      5. renders deploy\windows\appsettings.template.json into DataDir\appsettings.json
         when the file does not exist yet (or with -Force), keeping a timestamped backup;
      6. applies the database schema with `yanki migrate` (skip with -SkipMigrate);
      7. registers or updates the "Yanki" service: DisplayName "Yanki",
         Automatic (Delayed Start), recovery restart after 5 s / 10 s / 30 s, and the
         failure flag, so that the restart also follows a stop with a non-zero exit code
         (the node ends with 4 when a background service fails), not only a crash;
      8. adds the firewall rules through Set-YankiFirewall.ps1;
      9. starts the service, waits up to -ReadyTimeoutSeconds until the node's /readyz answers
         ready and runs `yanki doctor`.

    Exit codes: 0 installed (and, unless -NoStart, ready); 2 installed and running but NOT
    ready (the script prints the failing readiness checks as the node reported them); 1 (an
    error, thrown) anything else, including a service that did not start. The script grants
    nothing in SQL Server: the database permissions are the DBA's (docs/operations.md 4.1).

    Service identity: use a gMSA (passwordless) in production, LocalSystem in a lab. A push relay
    (-Roles push-relay, M5) is usually not a domain member: it runs as NT AUTHORITY\LocalService
    unless -ServiceAccount says otherwise, renders appsettings.relay.template.json (no SQL section)
    and runs no migrate.
    The script deliberately accepts no password: a Yanki node must never run under a
    standing user account with a stored secret. The gMSA must already be installed on
    the host (Install-ADServiceAccount) and hold "Log on as a service"; both are
    reported by Test-YankiPrerequisites.ps1.

    Every state change honours -WhatIf.

.PARAMETER InstallDir
    Program directory. Default C:\Program Files\Yanki. A relative path is resolved against
    the current PowerShell location before it is used anywhere (the service is registered
    with the full path), and the script says the path it took; it must be a folder on a
    local drive (C:\...), never a share or a drive letter mapped to one. -DataDir is resolved
    the same way. Every parameter is named: a value without its name is refused (several
    roles are written -Roles api,worker, not -Roles api worker).

.PARAMETER DataDir
    Data directory holding appsettings.json, logs and the Lucene index.
    Default %ProgramData%\Yanki for a new node; when the Yanki service already exists, the
    --data-dir of its command line. A -DataDir that differs from that one is refused,
    except with -ConfigOnly, which only warns and renders into the given directory.

.PARAMETER ServiceAccount
    'LocalSystem' (lab) or a gMSA written as 'CORP\yanki$'. Default LocalSystem for a
    new service; an existing service keeps its account unless this is passed.

.PARAMETER Roles
    One or more of api, worker, search, push-relay, all. Default all. Written to the
    configuration file, which is the single source for roles.

.PARAMETER Urls
    Kestrel endpoints, separated by ';'. Default https://+:8443, which needs
    -CertificateThumbprint. A list of http:// URLs only (for example http://+:8080) is a
    lab node and is rendered with AllowInsecureHttp=true. A mix of http and https is
    refused: for a TLS-terminating load balancer edit the rendered file by hand
    (docs/operations.md).

.PARAMETER PublicUrl
    The address users open in the browser, as the load balancer exposes it, for example
    https://yanki.corp.example (Yanki:Server:PublicUrl). Its origin is the only one the
    session cookie is accepted from, and OIDC sign-in needs it (https). Without it an api
    node serves the web application but no browser can sign in; the script warns. Not
    needed on a node without the api role.

.PARAMETER SqlConnectionString
    Connection string written to Yanki:Database:ConnectionString.

.PARAMETER CertificateThumbprint
    Thumbprint of the TLS certificate in LocalMachine\My that Kestrel binds. Required
    when -Urls contains an https URL. The service account is granted read access to its private key
    (LocalSystem needs no grant; -ConfigOnly grants nothing).

.PARAMETER SourceDir
    Publish output to install from. Default <repo>\artifacts\publish, i.e. the result of
    dotnet publish server/src/Yanki.Server -c Release -r win-x64 --self-contained
    -p:PublishSingleFile=true -o artifacts/publish.
    LICENSE.txt and THIRD-PARTY-NOTICES.md are taken from here when present (a server
    that received only this folder and the deploy scripts: copy the repository's LICENSE
    as LICENSE.txt and THIRD-PARTY-NOTICES.md into it), otherwise from the repository root.

.PARAMETER NodeId
    Node identity used in logs and by the cluster mesh. Default: the machine name, lowercased.

.PARAMETER FileShare
    UNC path of the SMB/DFS share used for file storage.

.PARAMETER EnableHttp
    Also open TCP 8080 in the firewall.

.PARAMETER EnableMesh
    Join the node-to-node mesh of a multi-node deployment (Yanki:Cluster:Enabled). Only
    nodes with the api role (or all) join; needs -MeshCertificateThumbprint and at least
    one -MeshPeerThumbprints or -MeshPeerSubjects entry. Also opens the mesh port in the
    firewall to -MeshRemoteAddress.

.PARAMETER ClusterId
    Deployment identifier every mesh node shares (Yanki:Cluster:ClusterId). Default yanki.

.PARAMETER MeshPort
    Mesh port (Yanki:Cluster:MeshPort). Default 9443.

.PARAMETER MeshCertificateThumbprint
    Thumbprint of this node's mesh certificate in LocalMachine\My. It must allow both TLS
    client and server authentication (for example the auto-enrolled Computer template);
    the HTTPS certificate of -CertificateThumbprint usually does not. The service account is
    granted read access to its private key, as for -CertificateThumbprint.

.PARAMETER MeshPeerThumbprints
    Thumbprints of the peer certificates this node accepts (pinning; works without a CA).

.PARAMETER MeshPeerSubjects
    Exact subjects of the peer certificates this node accepts, e.g. 'CN=node2.corp.example'.
    Counts only with a chain that validates on this node.

.PARAMETER MeshRemoteAddress
    Addresses allowed through the firewall to the mesh port. Default LocalSubnet.

.PARAMETER RelayCertificateThumbprint
    Push relay only (M5, -Roles push-relay): thumbprint of the relay's certificate in
    LocalMachine\My, for TLS server authentication; the inner nodes pin it
    (Yanki:Push:Relay:AllowedThumbprints). The service account is granted read access to its
    private key.

.PARAMETER RelayClientThumbprints
    Push relay only: thumbprints of the inner nodes' certificates (their Yanki:Cluster:Certificate)
    the relay accepts. The script accepts pins only: a subject counts only with a known revocation
    status, and the relay's firewall (below) lets yanki.exe out on TCP 443 only, so it cannot fetch
    a revocation list (usually http://, port 80). Subjects are set by hand, with a revocation path
    opened by hand (docs/operations.md section 21.1).

.PARAMETER RelayPort
    Push relay only: the relay port (Yanki:Push:Relay:Port). Default 9445.

.PARAMETER RelayListenAddress
    Push relay only: the one address of this machine the relay port listens on (the network card
    that faces the inner nodes). Default: every address.

.PARAMETER RelayRemoteAddress
    Push relay only: the inner nodes' addresses, the only ones the firewall lets reach the relay port.
    Required unless -SkipFirewall.

.PARAMETER PushAllowedHosts
    Push relay only: the push services' host suffixes the relay forwards to (Yanki:Push:AllowedHosts).
    Default notify.windows.com (Edge, Microsoft's push service) and fcm.googleapis.com (Chrome).

.PARAMETER SkipKeyGrant
    Skip a private key the script cannot grant, with a warning that names its certificate, instead of
    stopping. For a key that has no file of its own on this machine (a hardware module, a TPM): make
    that grant by hand first (docs/operations.md section 3, step 2), then run with this switch. The
    keys of the other given certificates are granted as usual.

.PARAMETER SkipFirewall
    Do not touch the firewall.

.PARAMETER SkipDoctor
    Do not run `yanki doctor` at the end. On a push relay doctor's push-relay row reaches the
    internet (a name lookup and a TLS handshake on TCP 443 with each allowed push host, nothing
    sent): give -SkipDoctor where that egress is not granted yet.

.PARAMETER SkipMigrate
    Do not run `yanki migrate`. For sites where a DBA applies the schema.

.PARAMETER NoStart
    Register the service but leave it stopped (no readiness wait).

.PARAMETER ReadyTimeoutSeconds
    How long to wait, after the start, for GET /readyz to answer HTTP 200 with status Healthy or
    Degraded. Default 120. The node is asked on this machine: the first http URL of its Urls (else
    the first https one), with 127.0.0.1 for a wildcard or a host name, and without checking the
    certificate for that one request (nothing is sent). Each probe waits up to 15 s for its answer and
    is not shortened near the end, so the wait may run one probe past this time. When the node does
    not answer ready in time the script prints the failing checks of the last answer the node gave
    (and says so when the last probe got no answer) and ends with exit code 2.

.PARAMETER AclOnly
    Only (re-)apply the folder ACLs (the index directory's protected ACL included), grant the
    service account read on the private keys of the certificates given with it, and create the
    event log source. Used after an MSI install.

.PARAMETER ConfigOnly
    Only (re-)render DataDir\appsettings.json, keeping a timestamped backup of an
    existing file.

.PARAMETER Force
    Re-render an existing DataDir\appsettings.json during a full install instead of
    keeping it. A timestamped backup is kept.

.EXAMPLE
    .\Install-Yanki.ps1 -Urls http://+:8080 -WhatIf
    Dry run of a single-node lab install without a certificate.

.EXAMPLE
    .\Install-Yanki.ps1 -ServiceAccount 'CORP\yanki$' `
        -Roles api,worker `
        -SqlConnectionString 'Server=sql-ag.corp;Database=Yanki;Integrated Security=true;Encrypt=true;TrustServerCertificate=false' `
        -CertificateThumbprint 9A1B2C... `
        -FileShare \\corp\dfs\yanki\files

.EXAMPLE
    .\Install-Yanki.ps1 -ServiceAccount 'CORP\yanki$' -Roles api `
        -SqlConnectionString 'Server=sql-ag.corp.example;Database=Yanki;Integrated Security=true;Encrypt=true' `
        -CertificateThumbprint 9A1B2C... -EnableMesh -MeshCertificateThumbprint 4D5E6F... `
        -MeshPeerSubjects 'CN=api-02.corp.example', 'CN=api-03.corp.example' `
        -MeshRemoteAddress 10.20.0.22, 10.20.0.23
    One api node of a three-node deployment.

.EXAMPLE
    .\Install-Yanki.ps1 -Roles push-relay -RelayCertificateThumbprint 7A8B9C... `
        -RelayClientThumbprints 4D5E6F..., 1A2B3C... -RelayRemoteAddress 10.20.0.21, 10.20.0.22
    A push relay in the DMZ (docs/operations.md section 21): no SQL, no migrate, service account
    NT AUTHORITY\LocalService, health on http://127.0.0.1:9446 only, the relay port open to the
    two api nodes only, yanki.exe allowed out on TCP 443 only.

.EXAMPLE
    .\Install-Yanki.ps1 -AclOnly -ServiceAccount 'CORP\yanki$' -CertificateThumbprint 9A1B2C...
    Apply the ACLs, the private key grant and the event log source after an MSI install.

.NOTES
    Requires an elevated session. PowerShell 5.1 compatible.
    Related: Test-YankiPrerequisites.ps1, Set-YankiFirewall.ps1, Uninstall-Yanki.ps1.
#>
# These are read by Write-YankiConfig from the script scope, which PSScriptAnalyzer
# cannot follow.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'SqlConnectionString',
    Justification = 'Read from the script scope by Write-YankiConfig.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'CertificateThumbprint',
    Justification = 'Read from the script scope by Write-YankiConfig.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'PublicUrl',
    Justification = 'Read from the script scope by Write-YankiConfig.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'FileShare',
    Justification = 'Read from the script scope by Write-YankiConfig.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'ClusterId',
    Justification = 'Read from the script scope by Write-YankiConfig.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'RelayListenAddress',
    Justification = 'Read from the script scope by Write-YankiConfig.')]
# Every parameter is named (m4-lab2-findings): a stray argument, such as the laboratory's "-Roles api worker"
# through powershell.exe -File where 'worker' bound to -InstallDir by position, is refused before anything runs.
[CmdletBinding(SupportsShouldProcess = $true, PositionalBinding = $false)]
param(
    [string] $InstallDir = (Join-Path $env:ProgramFiles 'Yanki'),
    [string] $DataDir = (Join-Path $env:ProgramData 'Yanki'),
    [string] $ServiceAccount = 'LocalSystem',
    [string[]] $Roles = @('all'),
    [string[]] $Urls = @('https://+:8443'),
    [string] $PublicUrl = '',
    [string] $SqlConnectionString = 'Server=localhost;Database=Yanki;Integrated Security=true;Encrypt=true;TrustServerCertificate=true',
    [string] $CertificateThumbprint = '',
    [string] $SourceDir,
    [string] $NodeId = $env:COMPUTERNAME.ToLowerInvariant(),
    [string] $FileShare = '',
    [switch] $EnableHttp,
    [switch] $EnableMesh,
    [ValidatePattern('^[A-Za-z0-9._-]{1,64}$')][string] $ClusterId = 'yanki',
    [ValidateRange(1, 65535)][int] $MeshPort = 9443,
    [string] $MeshCertificateThumbprint = '',
    [string[]] $MeshPeerThumbprints = @(),
    [string[]] $MeshPeerSubjects = @(),
    [string[]] $MeshRemoteAddress = @('LocalSubnet'),
    [string] $RelayCertificateThumbprint = '',
    [string[]] $RelayClientThumbprints = @(),
    [ValidateRange(1, 65535)][int] $RelayPort = 9445,
    [string] $RelayListenAddress = '',
    [string[]] $RelayRemoteAddress = @(),
    [string[]] $PushAllowedHosts = @('notify.windows.com', 'fcm.googleapis.com'),
    [switch] $SkipKeyGrant,
    [switch] $SkipFirewall,
    [switch] $SkipMigrate,
    [switch] $SkipDoctor,
    [switch] $NoStart,
    [ValidateRange(10, 3600)][int] $ReadyTimeoutSeconds = 120,
    [switch] $AclOnly,
    [switch] $ConfigOnly,
    [switch] $Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# M4 (m4-lab2-findings): a relative folder is resolved against the current PowerShell location before
# it is used anywhere, and the script says which path it took. In the laboratory a stray second role
# ("-Roles api worker" through powershell.exe -File) was bound by position to -InstallDir: the
# program was copied under the working folder and the service registered as "worker\yanki.exe",
# which the service manager cannot find (7000). Such a stray argument is now refused at binding
# (PositionalBinding = $false, above); this resolution is for a relative path that was meant as one.
function Resolve-YankiFolder {
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][AllowEmptyString()][string] $Path,
        [switch] $LocalDrive
    )
    if (-not $Path.Trim()) { throw "-$Name is empty." }
    $provider = $null
    $drive = $null
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path, [ref] $provider, [ref] $drive)
    if ($provider.Name -ne 'FileSystem') {
        throw "-$Name '$Path' is not a folder path (it resolves on the $($provider.Name) provider). Pass a full path such as C:\Yanki."
    }
    $notLocal = "-$Name '$Path' resolves to '$full', which is not on a local drive; the service runs yanki.exe from a local folder such as C:\Program Files\Yanki."
    if ($LocalDrive -and $full -notmatch '^[A-Za-z]:\\') {
        throw $notLocal
    }
    # A drive letter mapped to a share exists only for the installing session, never for the service account.
    if ($LocalDrive -and [System.IO.DriveInfo]::new([System.IO.Path]::GetPathRoot($full)).DriveType -eq [System.IO.DriveType]::Network) {
        throw $notLocal
    }
    if ($full -ne $Path) {
        Write-Host "-$Name '$Path' is not a full path: using $full"
    }
    return $full
}

$InstallDir = Resolve-YankiFolder -Name 'InstallDir' -Path $InstallDir -LocalDrive
$DataDir = Resolve-YankiFolder -Name 'DataDir' -Path $DataDir

# A trailing backslash (tab completion adds one) would escape the closing quote of
# --data-dir "<DataDir>" on the service command line.
$DataDir = $DataDir.TrimEnd('\')

$ServiceName = 'Yanki'
$ServiceDisplayName = 'Yanki'
$ServiceDescription = 'Yanki server node (chat, calls, meetings, files).'

# Returns the --data-dir value of a service command line, or $null when there is none.
# Both writers quote it: this script ("<DataDir>") and the MSI ("<DATADIR>\.", the trailing
# dot keeps the backslash from escaping the closing quote).
function Get-YankiDataDirFromCommandLine {
    param([AllowEmptyString()][AllowNull()][string] $CommandLine)
    if ("$CommandLine" -notmatch '--data-dir\s+"([^"]+)"') { return $null }
    $value = $Matches[1]
    if ($value.EndsWith('\.')) { $value = $value.Substring(0, $value.Length - 2) }
    $value = $value.TrimEnd('\')
    if (-not $value) { return $null }
    return $value
}

# An installed node keeps its data directory: without -DataDir it is taken from the existing
# service, and a -DataDir that points elsewhere is refused instead of silently installing a
# second configuration next to the real one.
$installedService = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'"
if ($installedService) {
    $installedDataDir = Get-YankiDataDirFromCommandLine $installedService.PathName
    if (-not $installedDataDir) {
        throw ("Cannot read --data-dir ""..."" from the existing $ServiceName service command line: " +
            "$($installedService.PathName). This run would use DataDir $DataDir. Fix the service " +
            "command line or remove the service (Uninstall-Yanki.ps1) and run again.")
    }
    if ($PSBoundParameters.ContainsKey('DataDir')) {
        if ($DataDir -ne $installedDataDir -and $ConfigOnly) {
            # -ConfigOnly never touches the service, so rendering elsewhere (a preview) is allowed.
            Write-Warning ("-DataDir $DataDir differs from the data directory of the existing $ServiceName " +
                "service, $installedDataDir. -ConfigOnly renders into $DataDir; the service keeps reading $installedDataDir.")
        }
        elseif ($DataDir -ne $installedDataDir) {
            throw ("-DataDir $DataDir differs from the data directory of the existing $ServiceName " +
                "service, $installedDataDir. Pass -DataDir $installedDataDir, or remove the service first " +
                "(Uninstall-Yanki.ps1) to move the node.")
        }
    }
    else {
        $DataDir = $installedDataDir
    }
}

$TemplatePath = Join-Path $PSScriptRoot 'appsettings.template.json'
$FirewallScript = Join-Path $PSScriptRoot 'Set-YankiFirewall.ps1'
$LogsDir = Join-Path $DataDir 'logs'
$IndexDir = Join-Path $DataDir 'index'
$ConfigPath = Join-Path $DataDir 'appsettings.json'
$ExeName = 'yanki.exe'

# --- helpers --------------------------------------------------------------------------

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# The address the node's /readyz is asked on, from this machine. The first http URL of the list is
# preferred (no certificate involved), else the first https one. A wildcard host (+, *, 0.0.0.0, [::])
# or a host name is asked on 127.0.0.1: Kestrel listens on every address for those, and no name has to
# resolve; a literal IP address is asked on itself.
function Get-YankiReadyUrl {
    param([string[]] $NodeUrls)
    $candidates = @($NodeUrls | Where-Object { $_ -like 'http://*' }) + @($NodeUrls | Where-Object { $_ -like 'https://*' })
    foreach ($candidate in $candidates) {
        if ($candidate -notmatch '^(?<scheme>https?)://(?<host>\[[^\]]*\]|[^:/]+)(:(?<port>\d+))?') { continue }
        $scheme = $Matches['scheme']
        $hostPart = $Matches['host']
        $port = if ($Matches['port']) { [int]$Matches['port'] } elseif ($scheme -eq 'https') { 443 } else { 80 }
        $address = $null
        $literal = $hostPart.Trim('[', ']')
        if ([System.Net.IPAddress]::TryParse($literal, [ref] $address) -and
            -not $address.Equals([System.Net.IPAddress]::Any) -and -not $address.Equals([System.Net.IPAddress]::IPv6Any)) {
            $target = $hostPart
        }
        else {
            $target = '127.0.0.1'
        }
        return '{0}://{1}:{2}/readyz' -f $scheme, $target, $port
    }
    return $null
}

# The Urls the node binds, as the service will read them: DataDir\appsettings.Local.json over
# DataDir\appsettings.json, else the node's default. Only these two files are read: a node that takes
# its Urls from elsewhere (an environment variable, --urls) is asked on the default.
function Get-YankiConfiguredUrlList {
    param([string] $Directory)
    foreach ($name in @('appsettings.Local.json', 'appsettings.json')) {
        $path = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        try {
            $json = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        catch {
            continue
        }
        $yanki = $json.PSObject.Properties['Yanki']
        if (-not $yanki) { continue }
        $server = $yanki.Value.PSObject.Properties['Server']
        if (-not $server) { continue }
        $urls = $server.Value.PSObject.Properties['Urls']
        if ($urls -and @($urls.Value).Count -gt 0) { return @($urls.Value | ForEach-Object { [string]$_ }) }
    }
    return @('https://+:8443')
}

# One GET of the node's /readyz. The certificate is not checked for this request only (the node may
# serve a certificate for its public name or a self-signed one, and 127.0.0.1 matches neither); the
# answer is read for readiness and nothing is sent. Returns the HTTP status (0 when no answer) and the
# parsed body (null when it is not the readiness JSON).
function Invoke-YankiReadyProbe {
    param([Parameter(Mandatory)][string] $Url, [Parameter(Mandatory)][int] $TimeoutSeconds)
    if ($PSVersionTable.PSVersion.Major -ge 6) {
        # PowerShell 7: its web cmdlet skips the check per request; a script block as the validation
        # callback would run on a thread without a runspace there.
        try {
            $answer = Invoke-WebRequest -Uri $Url -UseBasicParsing -SkipCertificateCheck -SkipHttpErrorCheck `
                -MaximumRedirection 0 -TimeoutSec $TimeoutSeconds -NoProxy -ErrorAction Stop
        }
        catch {
            return [pscustomobject]@{ Status = 0; Body = $null; Error = $_.Exception.Message }
        }
        $content = $answer.Content
        if ($content -is [byte[]]) { $content = [System.Text.Encoding]::UTF8.GetString($content) }
        $body = $null
        try { $body = $content | ConvertFrom-Json } catch { $body = $null }
        return [pscustomobject]@{ Status = [int]$answer.StatusCode; Body = $body; Error = $null }
    }

    # Windows PowerShell 5.1: the synchronous request runs the validation callback on this thread.
    $request = [System.Net.HttpWebRequest]::Create($Url)
    $request.Method = 'GET'
    $request.Timeout = $TimeoutSeconds * 1000
    $request.ReadWriteTimeout = $TimeoutSeconds * 1000
    $request.AllowAutoRedirect = $false
    $request.UseDefaultCredentials = $false
    $request.Proxy = $null
    if ($Url -like 'https://*') { $request.ServerCertificateValidationCallback = { $true } }
    $response = $null
    try {
        try {
            $response = $request.GetResponse()
        }
        catch [System.Net.WebException] {
            $response = $_.Exception.Response
            if (-not $response) { return [pscustomobject]@{ Status = 0; Body = $null; Error = $_.Exception.Message } }
        }
        $reader = New-Object System.IO.StreamReader($response.GetResponseStream())
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $body = $null
        try { $body = $text | ConvertFrom-Json } catch { $body = $null }
        return [pscustomobject]@{ Status = [int]$response.StatusCode; Body = $body; Error = $null }
    }
    finally {
        if ($response) { $response.Close() }
    }
}

# Asks /readyz until it answers ready or the time is up. Ready means HTTP 200 with the readiness JSON
# whose status is Healthy or Degraded (the load balancer's rule); any other answer is not ready.
# Every probe gets the full ProbeTimeoutSeconds, not the time left: an unhealthy answer can take a few
# seconds (the node's SQL check alone may take about 4 s while SQL Server is unreachable), and a probe cut
# short would turn the node's reason into a timeout. The wait therefore ends at most one probe after the
# deadline. When it ends not ready, the answer reported is the last one the node actually gave; when the
# last probe got no answer after an earlier one did, that is reported too (LastProbe), so a node that
# stopped answering is not hidden behind its older answer.
function Wait-YankiReady {
    param(
        [Parameter(Mandatory)][string] $Url,
        [Parameter(Mandatory)][int] $TimeoutSeconds,
        [int] $ProbeTimeoutSeconds = 15
    )
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $lastAnswered = $null
    $last = $null
    while ($true) {
        $last = Invoke-YankiReadyProbe -Url $Url -TimeoutSeconds $ProbeTimeoutSeconds
        $status = if ($last.Body -and $last.Body.PSObject.Properties['status']) { [string]$last.Body.status } else { '' }
        if ($last.Status -eq 200 -and ($status -eq 'Healthy' -or $status -eq 'Degraded')) {
            return [pscustomobject]@{ Ready = $true; Answer = $last }
        }
        if ($last.Status -ne 0) { $lastAnswered = $last }
        if ([DateTime]::UtcNow -ge $deadline) {
            if (-not $lastAnswered) { return [pscustomobject]@{ Ready = $false; Answer = $last; LastProbe = $null } }
            $lastProbe = if ($last.Status -eq 0) { $last } else { $null }
            return [pscustomobject]@{ Ready = $false; Answer = $lastAnswered; LastProbe = $lastProbe }
        }
        Start-Sleep -Seconds 3
    }
}

# The lines that say why the node is not ready: every check that is not Healthy, as the node wrote it.
function Format-YankiReadyAnswer {
    param([Parameter(Mandatory)] $Answer)
    if ($Answer.Status -eq 0) { return @("no answer: $($Answer.Error)") }
    if (-not $Answer.Body -or -not $Answer.Body.PSObject.Properties['checks']) {
        return @("HTTP $($Answer.Status), not the readiness answer")
    }
    $lines = @("HTTP $($Answer.Status), status $($Answer.Body.status)")
    foreach ($check in @($Answer.Body.checks)) {
        if ($check.status -ne 'Healthy') { $lines += "  $($check.name): $($check.status): $($check.description)" }
    }
    return $lines
}

# Runs sc.exe and throws on a non-zero exit code, honouring -WhatIf.
function Invoke-Sc {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string[]] $Arguments,
        [Parameter(Mandatory)][string] $Target,
        [Parameter(Mandatory)][string] $Action
    )
    if (-not $PSCmdlet.ShouldProcess($Target, $Action)) { return }
    $output = & "$env:SystemRoot\System32\sc.exe" @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) {
        throw "sc.exe $($Arguments -join ' ') failed with exit code ${LASTEXITCODE}: $output"
    }
    Write-Verbose $output.Trim()
}

# Changes the service through the SCM (Win32_Service.Change), honouring -WhatIf. Used for
# values that sc.exe would need embedded quotes or an empty argument for, which Windows
# PowerShell 5.1 and PowerShell 7 pass to native commands differently.
function Set-YankiService {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][hashtable] $Change,
        [Parameter(Mandatory)][string] $Action
    )
    if (-not $PSCmdlet.ShouldProcess($ServiceName, $Action)) { return }
    $result = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" |
        Invoke-CimMethod -MethodName Change -Arguments $Change
    if ($null -eq $result -or $result.ReturnValue -ne 0) {
        $code = if ($null -eq $result) { 'no result' } else { $result.ReturnValue }
        throw "Win32_Service.Change ($Action) failed: $code."
    }
    Write-Host "service  $Action"
}

function New-YankiDirectory {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory)][string] $Path)
    if (Test-Path -LiteralPath $Path) {
        Write-Host "exists   $Path"
        return
    }
    if (-not $PSCmdlet.ShouldProcess($Path, 'Create directory')) { return }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    Write-Host "created  $Path"
}

# Adds (or refreshes) a single inheriting ACE for $Identity on $Path. Existing ACEs for the
# same identity are removed first, so re-running does not pile up entries. Inheritance from
# the parent is left alone.
function Grant-YankiAccess {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][string] $Identity,
        [Parameter(Mandatory)][ValidateSet('ReadAndExecute', 'Modify')][string] $Rights
    )

    if (-not $PSCmdlet.ShouldProcess($Path, "Grant $Rights to $Identity")) { return }
    if (-not (Test-Path -LiteralPath $Path)) {
        Write-Verbose "skip ACL, missing path: $Path"
        return
    }

    $acl = Get-Acl -LiteralPath $Path
    $stale = @($acl.Access | Where-Object {
            $_.IdentityReference.Value -eq $Identity -and -not $_.IsInherited
        })
    foreach ($ace in $stale) { $null = $acl.RemoveAccessRule($ace) }

    $rule = New-Object Security.AccessControl.FileSystemAccessRule(
        $Identity,
        [Security.AccessControl.FileSystemRights]$Rights,
        ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
         [Security.AccessControl.InheritanceFlags]::ObjectInherit),
        [Security.AccessControl.PropagationFlags]::None,
        [Security.AccessControl.AccessControlType]::Allow)
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
    Write-Host "acl      $Identity : $Rights on $Path"
}

# The search index holds message text. Like the node does for an index directory it creates
# itself, the directory gets a protected ACL: full control for the service account, SYSTEM and
# Administrators, nothing inherited (under %ProgramData% the inherited ACL lets BUILTIN\Users
# read, which `yanki doctor` reports as an error). Applied on every run, so a directory an
# earlier version of this script created with the inherited ACL is corrected too.
function Protect-YankiIndexDirectory {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][string] $Account
    )

    if (-not $PSCmdlet.ShouldProcess($Path, 'Create if missing; protected ACL for the service account, SYSTEM and Administrators')) { return }
    if (-not (Test-Path -LiteralPath $Path)) {
        New-Item -ItemType Directory -Path $Path -Force | Out-Null
        Write-Host "created  $Path"
    }

    $principals = @(
        (New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::LocalSystemSid, $null)),
        (New-Object Security.Principal.SecurityIdentifier([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)))
    if ($Account -ne 'LocalSystem') {
        $principals += New-Object Security.Principal.NTAccount($Account)
    }

    # A new descriptor that holds only the DACL: protected, nothing inherited, exactly the three
    # entries below. Only the DACL is written. Get-Acl/Set-Acl would write the owner back as well,
    # which fails ("not allowed to be the owner") when the node created the directory and the
    # service account owns it.
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($principal in $principals) {
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule(
                    $principal,
                    [Security.AccessControl.FileSystemRights]::FullControl,
                    ([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
                     [Security.AccessControl.InheritanceFlags]::ObjectInherit),
                    [Security.AccessControl.PropagationFlags]::None,
                    [Security.AccessControl.AccessControlType]::Allow)))
    }
    $dir = New-Object IO.DirectoryInfo($Path)
    if ($PSVersionTable.PSEdition -eq 'Core') {
        # On .NET (PowerShell 7) SetAccessControl is an extension method, not an instance method.
        [IO.FileSystemAclExtensions]::SetAccessControl($dir, $acl)
    }
    else {
        $dir.SetAccessControl($acl)
    }
    Write-Host "acl      $Path : protected (service account, SYSTEM, Administrators)"
}

# The private key of a LocalMachine\My certificate is a file; its ACL says who may use the key. The four
# functions below find that file and grant the service account Read on it (scripts\Test-InstallKeyGrant.ps1
# runs them against stand-ins, and against real keys on the CI runner).

# The key's file name, from whichever of the two properties the key object has: a legacy CSP object names its
# container's file, a CNG object its unique name.
function Get-YankiKeyName {
    param([Parameter(Mandatory)][object] $Key)
    foreach ($source in @(@('CspKeyContainerInfo', 'UniqueKeyContainerName'), @('Key', 'UniqueName'))) {
        $holder = $Key.PSObject.Properties[$source[0]]
        if (-not $holder -or $null -eq $holder.Value) { continue }
        $name = $holder.Value.PSObject.Properties[$source[1]]
        if ($name -and $name.Value) { return [string]$name.Value }
    }
    return $null
}

# The key's file, or $null. The type of the key object does not say which folder holds it (Windows usually
# opens a legacy CSP key through CNG as well), so both machine key folders are asked. Only a file counts: a name
# that is empty or is a path would otherwise end at a folder or outside the two.
function Find-YankiKeyFile {
    param(
        [AllowNull()][AllowEmptyString()][string] $Name,
        [string] $CryptoDir = (Join-Path $env:ProgramData 'Microsoft\Crypto')
    )
    if (-not $Name -or $Name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) { return $null }
    foreach ($folder in 'Keys', 'RSA\MachineKeys') {
        $path = Join-Path (Join-Path $CryptoDir $folder) $Name
        if (Test-Path -LiteralPath $path -PathType Leaf) { return $path }
    }
    return $null
}

# The key file of a certificate, or an error that says why there is none. Reads only.
function Get-YankiCertificateKeyFile {
    param([Parameter(Mandatory)][AllowEmptyString()][string] $Thumbprint)
    if ($Thumbprint.Length -ne 40) { throw 'the thumbprint is not 40 hex digits.' }
    $cert = Get-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint" -ErrorAction SilentlyContinue
    if (-not $cert) { throw 'it is not in LocalMachine\My on this machine.' }
    if (-not $cert.HasPrivateKey) { throw 'it has no private key on this machine.' }
    $key = $null
    try {
        $key = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
        if (-not $key) { $key = [Security.Cryptography.X509Certificates.ECDsaCertificateExtensions]::GetECDsaPrivateKey($cert) }
        $name = if ($key) { Get-YankiKeyName -Key $key } else { $null }
    }
    catch {
        throw "its private key cannot be opened by the account that runs this script ($($_.Exception.GetBaseException().Message.Trim()))."
    }
    finally {
        if ($key -is [IDisposable]) { $key.Dispose() }
    }
    $path = Find-YankiKeyFile -Name $name
    if (-not $path) {
        throw 'its private key has no file in the two machine key folders of Windows (the key may be in a hardware module or a TPM).'
    }
    return $path
}

# Grants $Identity Read on one existing file, and nothing else to anybody: one entry is added to the file's access
# list, and every other entry, their order, the inheritance flags and the owner stay as they are. An account that can
# already read is left as it is, so a second run changes nothing. The result is read back: a grant that a Deny entry
# overrides is an error, not a success.
#
# The list goes through Get/SetFileSecurityW, which store it as given. Set-Acl, .NET's SetAccessControl and icacls
# go through SetNamedSecurityInfo, which also works out inheritance again: on the file of a CNG key it turns the entry
# for CREATOR OWNER (S-1-3-0, a placeholder that gives nobody access) into full control for the file's owner.
function Grant-YankiKeyRead {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string] $Path,
        [Parameter(Mandatory)][string] $Identity,
        [Parameter(Mandatory)][string] $Description
    )
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "$Path is not a file." }
    if (-not ('YankiFileDacl' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class YankiFileDacl
{
    private const uint DaclSecurityInformation = 4;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetFileSecurityW(string path, uint information, byte[] descriptor, uint length, out uint needed);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool SetFileSecurityW(string path, uint information, byte[] descriptor);

    public static byte[] Read(string path)
    {
        uint needed;
        byte[] descriptor = new byte[0];
        while (!GetFileSecurityW(path, DaclSecurityInformation, descriptor, (uint)descriptor.Length, out needed))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 122 || needed <= descriptor.Length) { throw new Win32Exception(error); } // 122: buffer too small
            descriptor = new byte[needed];
        }
        return descriptor;
    }

    public static void Write(string path, byte[] descriptor)
    {
        if (!SetFileSecurityW(path, DaclSecurityInformation, descriptor)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
    }
}
'@
    }
    $sid = (New-Object Security.Principal.NTAccount($Identity)).Translate([Security.Principal.SecurityIdentifier])
    $read = [int][Security.AccessControl.FileSystemRights]'Read, Synchronize'

    foreach ($attempt in 'before', 'after') {
        $descriptor = New-Object Security.AccessControl.RawSecurityDescriptor([YankiFileDacl]::Read($Path), 0)
        # Without a list everybody has full access; a list with one entry would take that from all others.
        if ($null -eq $descriptor.DiscretionaryAcl) { throw "$Path has no access list, so everybody can read it; give it one first." }
        $allowed = 0
        $denied = 0
        $position = 0
        foreach ($ace in $descriptor.DiscretionaryAcl) {
            # The new entry goes behind the file's own entries (Deny comes first there) and before the inherited ones.
            if (-not $ace.IsInherited) { $position++ }
            if ($ace -isnot [Security.AccessControl.QualifiedAce] -or $ace.SecurityIdentifier -ne $sid) { continue }
            if ($ace.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) { continue }
            if ($ace.AceQualifier -eq 'AccessDenied') { $denied = $denied -bor $ace.AccessMask }
            elseif ($ace.AceType -eq 'AccessAllowed') { $allowed = $allowed -bor $ace.AccessMask }
        }
        if ($denied -band $read) { throw "$Path has a Deny entry for $Identity, which overrides any grant; remove it first." }
        if (($allowed -band $read) -eq $read) {
            $verb = if ($attempt -eq 'before') { 'already has Read' } else { 'granted Read' }
            Write-Host "key      $Identity : $verb on $Path ($Description)"
            return
        }
        if ($attempt -eq 'after') { throw "the grant to $Identity did not take effect on $Path." }

        if (-not $PSCmdlet.ShouldProcess($Path, "Grant Read to $Identity (private key, $Description)")) { return }
        $descriptor.DiscretionaryAcl.InsertAce($position, (New-Object Security.AccessControl.CommonAce(
                    [Security.AccessControl.AceFlags]::None, [Security.AccessControl.AceQualifier]::AccessAllowed, $read, $sid, $false, $null)))
        # Windows stores the flag "auto-inherited" only when the request for it is set as well.
        if ($descriptor.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclAutoInherited) {
            $descriptor.SetFlags($descriptor.ControlFlags -bor [Security.AccessControl.ControlFlags]::DiscretionaryAclAutoInheritRequired)
        }
        $bytes = New-Object byte[] $descriptor.BinaryLength
        $descriptor.GetBinaryForm($bytes, 0)
        [YankiFileDacl]::Write($Path, $bytes)
    }
}

function ConvertTo-JsonScalar {
    <# Escapes a value for embedding in a JSON string literal. #>
    param([AllowEmptyString()][string] $Value)
    return $Value.Replace('\', '\\').Replace('"', '\"')
}

function ConvertTo-JsonArrayList {
    <# Renders values as the comma separated items of a JSON array (empty for none). #>
    param([AllowEmptyCollection()][string[]] $Values)
    return (@($Values | Where-Object { $_ }) | ForEach-Object { '"' + (ConvertTo-JsonScalar $_) + '"' }) -join ', '
}

function Write-YankiConfig {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string] $TemplatePath,
        [Parameter(Mandatory)][string] $Destination
    )

    if (-not (Test-Path -LiteralPath $TemplatePath)) {
        throw "Configuration template not found: $TemplatePath"
    }

    # Yanki:Server:Urls is a JSON array; the template carries the placeholder between the brackets.
    $urlsJson = ($Urls | ForEach-Object { '"' + (ConvertTo-JsonScalar $_) + '"' }) -join ', '

    $rendered = Get-Content -LiteralPath $TemplatePath -Raw
    $rendered = $rendered.Replace('__URLS__', $urlsJson)
    $rendered = $rendered.Replace('__SQL_CONNECTION_STRING__', (ConvertTo-JsonScalar $SqlConnectionString))
    $rendered = $rendered.Replace('__CERT_THUMBPRINT__', (ConvertTo-JsonScalar $CertificateThumbprint))
    $rendered = $rendered.Replace('__PUBLIC_URL__', (ConvertTo-JsonScalar $PublicUrl))
    $rendered = $rendered.Replace('__ROLES__', (ConvertTo-JsonScalar ($Roles -join ',')))
    $rendered = $rendered.Replace('__DATA_DIR__', (ConvertTo-JsonScalar $DataDir))
    $rendered = $rendered.Replace('__NODE_ID__', (ConvertTo-JsonScalar $NodeId))

    # Yanki:Cluster. Without -EnableMesh the section is rendered switched off; its certificate is then
    # never read (DevCert is refused only when the mesh is on).
    $rendered = $rendered.Replace('__CLUSTER_ENABLED__', $(if ($EnableMesh) { 'true' } else { 'false' }))
    $rendered = $rendered.Replace('__CLUSTER_ID__', (ConvertTo-JsonScalar $ClusterId))
    $rendered = $rendered.Replace('__MESH_PORT__', [string]$MeshPort)
    $rendered = $rendered.Replace('__MESH_CERT_SOURCE__', $(if ($EnableMesh) { 'Store' } else { 'DevCert' }))
    $rendered = $rendered.Replace('__MESH_CERT_THUMBPRINT__', (ConvertTo-JsonScalar $MeshCertificateThumbprint))
    $rendered = $rendered.Replace('__MESH_PEER_THUMBPRINTS__', (ConvertTo-JsonArrayList $MeshPeerThumbprints))
    $rendered = $rendered.Replace('__MESH_PEER_SUBJECTS__', (ConvertTo-JsonArrayList $MeshPeerSubjects))

    # Yanki:Push of a relay (appsettings.relay.template.json; the other template has none of these).
    $rendered = $rendered.Replace('__PUSH_ALLOWED_HOSTS__', (ConvertTo-JsonArrayList $PushAllowedHosts))
    $rendered = $rendered.Replace('__RELAY_PORT__', [string]$RelayPort)
    $rendered = $rendered.Replace('__RELAY_LISTEN_ADDRESS__', $(if ($RelayListenAddress) { '"' + (ConvertTo-JsonScalar $RelayListenAddress) + '"' } else { 'null' }))
    $rendered = $rendered.Replace('__RELAY_CERT_THUMBPRINT__', (ConvertTo-JsonScalar $RelayCertificateThumbprint))
    $rendered = $rendered.Replace('__RELAY_CLIENT_THUMBPRINTS__', (ConvertTo-JsonArrayList $RelayClientThumbprints))
    if ($FileShare) {
        $rendered = $rendered -replace '"ShareUnc":\s*""', ('"ShareUnc": "' + (ConvertTo-JsonScalar $FileShare) + '"')
    }
    if ($httpOnly -and -not $relayOnly) {
        # Lab node without TLS (checked before anything was written). Without a thumbprint the
        # certificate section is never used, but it must still validate.
        Write-Warning 'Only http:// URLs: rendering AllowInsecureHttp=true (lab use only).'
        $rendered = $rendered -replace '"AllowInsecureHttp":\s*false', '"AllowInsecureHttp": true'
        if (-not $CertificateThumbprint) {
            $rendered = $rendered -replace '"Source":\s*"Store"', '"Source": "DevCert"'
        }
    }

    # Fail before writing rather than leaving a node with unparsable configuration.
    try { $null = $rendered | ConvertFrom-Json }
    catch { throw "Rendered configuration is not valid JSON: $($_.Exception.Message)" }
    if ($rendered -match '__[A-Z_]+__') {
        throw "Rendered configuration still contains placeholders: $($Matches[0])"
    }

    if (Test-Path -LiteralPath $Destination) {
        $backup = "$Destination.$(Get-Date -Format 'yyyyMMdd-HHmmss').bak"
        if ($PSCmdlet.ShouldProcess($Destination, "Back up to $(Split-Path -Leaf $backup) and rewrite")) {
            Copy-Item -LiteralPath $Destination -Destination $backup -Force
            Write-Host "backup   $backup"
        }
    }

    if ($PSCmdlet.ShouldProcess($Destination, 'Write appsettings.json')) {
        # UTF-8 without BOM: Microsoft.Extensions.Configuration.Json copes with a BOM, but
        # the file is also read by operators and by git.
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [IO.File]::WriteAllText($Destination, $rendered, $utf8)
        Write-Host "config   $Destination"
    }
}

# --- preconditions --------------------------------------------------------------------

if (-not (Test-Elevated)) {
    # A dry run only reads, and -ConfigOnly only writes inside DataDir, so both stay
    # usable from an unelevated shell (rendering config into a staging folder, for example).
    if ($WhatIfPreference) {
        Write-Warning 'Not elevated. Continuing because -WhatIf was given; a real install needs an elevated session.'
    }
    elseif ($ConfigOnly) {
        Write-Warning 'Not elevated. -ConfigOnly only writes inside DataDir; the write fails if that path needs administrator rights.'
    }
    else {
        throw 'Install-Yanki.ps1 must run in an elevated PowerShell session.'
    }
}
if ($AclOnly -and $ConfigOnly) {
    throw 'Use either -AclOnly or -ConfigOnly, not both.'
}

# Accept both -Roles api,worker (from a PowerShell session) and -Roles "api,worker"
# (powershell.exe -File, which cannot split arrays itself).
function Split-List {
    param([string[]] $Value, [string] $Separators = ',;')
    return @($Value |
        ForEach-Object { $_ -split "[$Separators]" } |
        ForEach-Object { $_.Trim() } |
        Where-Object { $_ })
}

$Roles = Split-List -Value $Roles -Separators ','
$Urls = Split-List -Value $Urls -Separators ';'
# A comma is not a separator here: 'https://+:8443,http://127.0.0.1:8080' would be written as one URL
# and the service would then fail to start with an unrelated-looking path-base error.
foreach ($url in $Urls) {
    if ($url.Contains(',')) {
        throw "-Urls '$url' contains a comma. Separate Kestrel endpoints with ';' (for example -Urls 'https://+:8443;https://+:9443')."
    }
}
$PublicUrl = $PublicUrl.Trim()

$validRoles = @('api', 'worker', 'search', 'push-relay', 'all')
foreach ($role in $Roles) {
    if ($validRoles -notcontains $role) {
        throw "Unknown role '$role'. Valid roles: $($validRoles -join ', ')."
    }
}
if ($Roles.Count -eq 0) { throw 'At least one role is required.' }
if ($Roles -contains 'all' -and $Roles.Count -gt 1) {
    throw "Role 'all' cannot be combined with other roles."
}
# Thumbprints are hex: any separator splits them. A subject contains commas itself, so only ';' does.
$MeshPeerThumbprints = @(Split-List -Value $MeshPeerThumbprints -Separators ',;' |
    ForEach-Object { ($_ -replace '[^0-9A-Fa-f]', '').ToUpperInvariant() })
$MeshPeerSubjects = @(Split-List -Value $MeshPeerSubjects -Separators ';')
$MeshCertificateThumbprint = ($MeshCertificateThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
$MeshRemoteAddress = @(Split-List -Value $MeshRemoteAddress -Separators ',;')

if ($EnableMesh) {
    # The mesh joins api nodes only (Yanki:Cluster); the same checks yanki.exe makes at start, made
    # before anything is written.
    if (-not ($Roles -contains 'all' -or $Roles -contains 'api')) {
        throw "-EnableMesh needs the api role (or all): only api nodes join the mesh. Roles: $($Roles -join ',')."
    }
    foreach ($url in $Urls) {
        if ($url -match ':(\d+)/?$' -and [int]$Matches[1] -eq $MeshPort) {
            throw "-MeshPort $MeshPort is also a client port (-Urls $url); the mesh needs a port of its own."
        }
    }
}

# M5: a push relay (push-relay as the only role) is its own kind of node: no SQL, no migrate, its own
# template, health on loopback only, a service account that needs no domain.
$relayOnly = ($Roles.Count -eq 1 -and $Roles[0] -eq 'push-relay')
$RelayClientThumbprints = @(Split-List -Value $RelayClientThumbprints -Separators ',;' |
    ForEach-Object { ($_ -replace '[^0-9A-Fa-f]', '').ToUpperInvariant() })
$RelayCertificateThumbprint = ($RelayCertificateThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
$RelayRemoteAddress = @(Split-List -Value $RelayRemoteAddress -Separators ',;')
$PushAllowedHosts = @(Split-List -Value $PushAllowedHosts -Separators ',;' | ForEach-Object { $_.ToLowerInvariant() })
$RelayListenAddress = $RelayListenAddress.Trim()
if ($relayOnly) {
    if (-not $PSBoundParameters.ContainsKey('Urls')) { $Urls = @('http://127.0.0.1:9446') }
    foreach ($url in $Urls) {
        if ($url -notmatch '^http://(127\.0\.0\.1|localhost|\[::1\])(:\d+)?/?$') {
            throw "A push relay serves only its health on this machine: -Urls must be http:// on 127.0.0.1, localhost or [::1] (got $url). The relay's own port is -RelayPort."
        }
        if ($url -match ':(\d+)/?$' -and [int]$Matches[1] -eq $RelayPort) {
            throw "-RelayPort $RelayPort is also the health url's port ($url); the relay needs a port of its own."
        }
    }
    if (-not $PSBoundParameters.ContainsKey('ServiceAccount') -and -not $installedService) {
        $ServiceAccount = 'NT AUTHORITY\LocalService'
    }
    if (-not $SkipFirewall -and $RelayRemoteAddress.Count -eq 0 -and -not $AclOnly -and -not $ConfigOnly) {
        throw '-Roles push-relay needs -RelayRemoteAddress (the inner nodes allowed to reach the relay port), or -SkipFirewall.'
    }
}
elseif ($PSBoundParameters.ContainsKey('RelayCertificateThumbprint') -or $RelayClientThumbprints.Count -gt 0) {
    Write-Warning ('The -Relay* parameters render a push relay only with -Roles push-relay; on a combined node set Yanki:Push:Relay ' +
        'in appsettings.json by hand (docs/operations.md section 21). Without that role the private key of ' +
        '-RelayCertificateThumbprint is not granted to the service account either.')
}

if ($ServiceAccount -ne 'LocalSystem' -and $ServiceAccount -notmatch '\\') {
    throw "ServiceAccount must be 'LocalSystem', 'NT AUTHORITY\LocalService' (a push relay) or a domain account such as 'CORP\yanki$'."
}

$isGmsa = ($ServiceAccount -ne 'LocalSystem')

# An existing appsettings.json is the node's configuration: keep it (hand edits such as
# KnownProxies or PublicUrl included) unless the operator asks for a re-render.
$configExists = Test-Path -LiteralPath $ConfigPath
$renderConfig = (-not $AclOnly) -and ($ConfigOnly -or $Force -or -not $configExists)

$httpsUrls = @($Urls | Where-Object { $_ -like 'https://*' })
$httpOnly = ($Urls.Count -gt 0) -and ($httpsUrls.Count -eq 0)
if ($renderConfig) {
    # Stop before anything is written rather than render a configuration that cannot start.
    if ($httpsUrls.Count -gt 0 -and -not $CertificateThumbprint) {
        throw ("-Urls contains an https URL but no -CertificateThumbprint was given. Pass " +
            "-CertificateThumbprint <thumbprint of a LocalMachine\My certificate>, or use an http-only " +
            "lab URL list such as -Urls http://+:8080.")
    }
    if ($httpsUrls.Count -gt 0 -and $httpsUrls.Count -ne $Urls.Count) {
        throw ("-Urls mixes http and https. The installer renders AllowInsecureHttp=true only for an " +
            "http-only lab node; for a TLS-terminating load balancer set Urls, AllowInsecureHttp and " +
            "KnownProxies in appsettings.json by hand (docs/operations.md).")
    }
    if ($PublicUrl) {
        $publicUri = $null
        if (-not [Uri]::TryCreate($PublicUrl, [UriKind]::Absolute, [ref] $publicUri) -or
            ($publicUri.Scheme -ne 'https' -and $publicUri.Scheme -ne 'http')) {
            throw "-PublicUrl '$PublicUrl' must be an absolute http or https URL, such as https://yanki.corp.example."
        }
    }
    elseif ($Roles -contains 'all' -or $Roles -contains 'api') {
        Write-Warning ('No -PublicUrl: the node serves the web application, but no browser can sign in or keep a ' +
            'session until Yanki:Server:PublicUrl is set (docs/configuration.md).')
    }
    if ($relayOnly) {
        if ($RelayCertificateThumbprint.Length -ne 40) {
            throw '-Roles push-relay needs -RelayCertificateThumbprint (40 hex digits): a LocalMachine\My certificate for TLS server authentication.'
        }
        if ($RelayClientThumbprints.Count -eq 0) {
            throw '-Roles push-relay needs -RelayClientThumbprints: the inner nodes it serves (pins: the relay cannot fetch revocation lists, docs/operations.md section 21.1).'
        }
        foreach ($thumb in $RelayClientThumbprints) {
            if ($thumb.Length -ne 40) { throw "-RelayClientThumbprints entry '$thumb' is not a 40-hex-digit SHA-1 thumbprint." }
        }
        if ($PushAllowedHosts.Count -eq 0) { throw '-Roles push-relay needs -PushAllowedHosts.' }
        foreach ($suffix in $PushAllowedHosts) {
            if ($suffix -notmatch '^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$' -or $suffix -match '^[0-9.]+$') {
                throw "-PushAllowedHosts entry '$suffix' is not a host suffix of whole labels (no scheme, port, path, wildcard or IP address)."
            }
        }
    }
    if ($EnableMesh) {
        if ($MeshCertificateThumbprint.Length -ne 40) {
            throw '-EnableMesh needs -MeshCertificateThumbprint (40 hex digits): a LocalMachine\My certificate for TLS client and server authentication.'
        }
        if ($MeshPeerThumbprints.Count -eq 0 -and $MeshPeerSubjects.Count -eq 0) {
            throw '-EnableMesh needs -MeshPeerThumbprints or -MeshPeerSubjects: the peers this node accepts.'
        }
        foreach ($thumb in $MeshPeerThumbprints) {
            if ($thumb.Length -ne 40) { throw "-MeshPeerThumbprints entry '$thumb' is not a 40-hex-digit SHA-1 thumbprint." }
        }
    }
}

Write-Host "Yanki install"
Write-Host "  InstallDir      $InstallDir"
Write-Host "  DataDir         $DataDir"
Write-Host "  ServiceAccount  $ServiceAccount"
# These come from the parameters, so they are shown only when they are going to be written.
if ($renderConfig) {
    Write-Host "  Roles           $($Roles -join ',')"
    Write-Host "  Urls            $($Urls -join ';')"
    Write-Host "  PublicUrl       $(if ($PublicUrl) { $PublicUrl } else { '(not set)' })"
    Write-Host "  NodeId          $NodeId"
    if ($EnableMesh) {
        Write-Host "  Mesh            port $MeshPort, cluster $ClusterId, $($MeshPeerThumbprints.Count) pinned peer(s), $($MeshPeerSubjects.Count) peer subject(s)"
    }
    if ($relayOnly) {
        Write-Host "  Push relay      port $RelayPort on $(if ($RelayListenAddress) { $RelayListenAddress } else { 'every address' }), $($RelayClientThumbprints.Count) pinned inner node(s); push hosts $($PushAllowedHosts -join ', ')"
    }
}
Write-Host ''

# --- private keys of the certificates ---------------------------------------------------

# An existing service keeps its account unless -ServiceAccount is passed: the keys and the index
# belong to the account the service really runs as.
$nodeAccount = $ServiceAccount
if ($installedService -and -not $PSBoundParameters.ContainsKey('ServiceAccount')) { $nodeAccount = $installedService.StartName }
if ($nodeAccount -eq 'NT AUTHORITY\SYSTEM' -or $nodeAccount -eq '.\LocalSystem') { $nodeAccount = 'LocalSystem' }

# Without this right the service does not start (yanki.exe makes a trial signature and ends with 3), so
# it comes before everything else: every key file is found first, then the grants are made, and a grant
# that cannot be made stops the script while nothing is installed and a running node still runs.
$keyCertificates = @()
foreach ($name in $(if ($relayOnly) { 'RelayCertificateThumbprint' } else { 'CertificateThumbprint', 'MeshCertificateThumbprint' })) {
    if (-not $PSBoundParameters[$name]) { continue }
    $keyCertificates += @{ Parameter = "-$name"; Thumbprint = ($PSBoundParameters[$name] -replace '[^0-9A-Fa-f]', '').ToUpperInvariant(); Path = $null }
}

if ($keyCertificates.Count -eq 0) {
    Write-Verbose 'No private key to grant: no certificate given.'
}
elseif ($nodeAccount -eq 'LocalSystem') {
    Write-Host ("key      nothing granted: the account is LocalSystem, which needs no grant. If the service is to run as another account, " +
        "name it: -ServiceAccount '<account>'.")
}
elseif ($ConfigOnly) {
    # The whole command: without the role a relay's certificate is not looked at, and without the account a
    # machine that has no service yet would be treated as LocalSystem.
    $grantCommand = @('.\Install-Yanki.ps1 -AclOnly')
    if ($relayOnly) { $grantCommand += '-Roles push-relay' }
    if ($nodeAccount -match '\\') { $grantCommand += "-ServiceAccount '$nodeAccount'" }
    if ($PSBoundParameters.ContainsKey('InstallDir')) { $grantCommand += "-InstallDir '$InstallDir'" }
    if ($PSBoundParameters.ContainsKey('DataDir')) { $grantCommand += "-DataDir '$DataDir'" }
    foreach ($entry in $keyCertificates) { $grantCommand += "$($entry.Parameter) $($entry.Thumbprint)" }
    Write-Host ("key      not granted (-ConfigOnly): the service does not start unless $nodeAccount can read the private keys. " +
        "Unless done already, run: $($grantCommand -join ' ')")
}
else {
    foreach ($step in 'find', 'grant') {
        foreach ($entry in $keyCertificates) {
            $description = "certificate $($entry.Thumbprint), $($entry.Parameter)"
            try {
                if ($step -eq 'find') { $entry.Path = Get-YankiCertificateKeyFile -Thumbprint $entry.Thumbprint }
                elseif ($entry.Path) { Grant-YankiKeyRead -Path $entry.Path -Identity $nodeAccount -Description $description }
            }
            catch {
                $entry.Path = $null
                $failure = "Cannot grant $nodeAccount read access to the private key of $description`: $($_.Exception.GetBaseException().Message)"
                if ($WhatIfPreference) {
                    # A dry run may be unelevated, or on a machine that does not hold the certificate yet.
                    Write-Warning "$failure A real installation $(if ($SkipKeyGrant) { 'skips this key (-SkipKeyGrant)' } else { 'stops here' })."
                    continue
                }
                if ($SkipKeyGrant) {
                    Write-Warning "$failure Skipped (-SkipKeyGrant): the service does not start unless this right was granted by hand (docs/operations.md section 3, step 2)."
                    continue
                }
                throw ("$failure The script stopped before it touched a folder, the program or the service, which does not start without this right. " +
                    'Fix the cause and run again; or grant the right on this key by hand (docs/operations.md section 3, step 2) and run again with -SkipKeyGrant, ' +
                    'which skips only the keys that cannot be granted.')
            }
        }
    }
}

# --- 1. folders -----------------------------------------------------------------------

if ($ConfigOnly) {
    # Rendering into a new folder (a preview) must not fail on the missing directory.
    New-YankiDirectory -Path $DataDir
}
else {
    foreach ($dir in @($InstallDir, $DataDir, $LogsDir)) {
        New-YankiDirectory -Path $dir
    }
}

# --- 2. ACLs and event log source -----------------------------------------------------

if (-not $ConfigOnly) {
    if ($isGmsa) {
        Grant-YankiAccess -Path $InstallDir -Identity $ServiceAccount -Rights ReadAndExecute
        Grant-YankiAccess -Path $DataDir -Identity $ServiceAccount -Rights Modify
        # logs inherits from DataDir, but it is granted explicitly so the node keeps
        # working if an operator later breaks inheritance on it.
        Grant-YankiAccess -Path $LogsDir -Identity $ServiceAccount -Rights Modify
    }
    else {
        Write-Host 'acl      skipped: LocalSystem already has full access.'
    }

    # A relay keeps no index.
    if (-not $relayOnly) { Protect-YankiIndexDirectory -Path $IndexDir -Account $nodeAccount }

    # The host does not create its event log source (a gMSA cannot), so the installer does.
    if ($PSCmdlet.ShouldProcess("Application log", "Create event log source $ServiceName if missing")) {
        if ([System.Diagnostics.EventLog]::SourceExists($ServiceName)) {
            Write-Host "exists   event log source $ServiceName"
        }
        else {
            [System.Diagnostics.EventLog]::CreateEventSource($ServiceName, 'Application')
            Write-Host "created  event log source $ServiceName (Application log)"
        }
    }
}

if ($AclOnly) {
    Write-Host ''
    Write-Host 'ACLs and event log source applied (-AclOnly). Nothing else was changed.'
    return
}

# --- 3. payload -----------------------------------------------------------------------

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$exePath = Join-Path $InstallDir $ExeName

if (-not $ConfigOnly) {
    if (-not $SourceDir) {
        $SourceDir = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path 'artifacts\publish'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $SourceDir $ExeName))) {
        throw "No $ExeName in $SourceDir. Publish first, or pass -SourceDir."
    }

    # The project's licence and the third-party notices travel with the program, as in the MSI;
    # the licences of the distributed packages require it. They are looked up in -SourceDir first
    # (a server that received only the publish folder and the deploy scripts), then at the
    # repository root. Resolved before anything is stopped or copied, so a missing file changes
    # nothing.
    $repoRoot = Join-Path $PSScriptRoot '..\..'
    $noticeFiles = @()
    foreach ($notice in @(
            @{ Target = 'LICENSE.txt'; Candidates = @((Join-Path $SourceDir 'LICENSE.txt'), (Join-Path $repoRoot 'LICENSE')) },
            @{ Target = 'THIRD-PARTY-NOTICES.md'; Candidates = @((Join-Path $SourceDir 'THIRD-PARTY-NOTICES.md'), (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md')) })) {
        $from = $notice.Candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        if (-not $from) {
            throw "$($notice.Target) not found (looked in: $($notice.Candidates -join ', ')). Copy the repository's LICENSE (as LICENSE.txt) and THIRD-PARTY-NOTICES.md into $SourceDir."
        }
        $noticeFiles += @{ From = $from; Target = $notice.Target }
    }

    if ($service -and $service.Status -ne 'Stopped') {
        if ($PSCmdlet.ShouldProcess($ServiceName, 'Stop service before replacing binaries')) {
            Stop-Service -Name $ServiceName -Force
            $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90))
            Write-Host "stopped  service $ServiceName"
        }
    }

    # The web application's hashed files change names with every build: replace the folder as a whole
    # so a previous build's files do not pile up next to the new ones.
    $installedWeb = Join-Path $InstallDir 'web'
    if ((Test-Path -LiteralPath $installedWeb) -and $PSCmdlet.ShouldProcess($installedWeb, 'Remove the previous web application')) {
        Remove-Item -LiteralPath $installedWeb -Recurse -Force
    }

    if ($PSCmdlet.ShouldProcess($InstallDir, "Copy payload from $SourceDir")) {
        Copy-Item -Path (Join-Path $SourceDir '*') -Destination $InstallDir -Recurse -Force
        Write-Host "copied   $SourceDir -> $InstallDir"
    }

    # msalruntime.dll (the Entra ID broker runtime Microsoft.Data.SqlClient pulls in) is left out as
    # in the MSI: its licence terms carry no redistribution grant, and a node that signs in to SQL
    # Server with integrated security never loads it.
    $msalRuntime = Join-Path $InstallDir 'msalruntime.dll'
    if ((Test-Path -LiteralPath $msalRuntime) -and $PSCmdlet.ShouldProcess($msalRuntime, 'Remove (not redistributed)')) {
        Remove-Item -LiteralPath $msalRuntime -Force
    }

    foreach ($notice in $noticeFiles) {
        $to = Join-Path $InstallDir $notice.Target
        if ($PSCmdlet.ShouldProcess($to, "Copy $($notice.From)")) {
            Copy-Item -LiteralPath $notice.From -Destination $to -Force
        }
    }
}

# --- 4. configuration -----------------------------------------------------------------

if ($renderConfig) {
    if ($relayOnly) { $TemplatePath = Join-Path $PSScriptRoot 'appsettings.relay.template.json' }
    Write-YankiConfig -TemplatePath $TemplatePath -Destination $ConfigPath
}
else {
    Write-Host "config   kept existing $ConfigPath (re-render with -ConfigOnly or -Force)"
    # Captured first: inside the Where-Object script block $PSBoundParameters is its own.
    $bound = $PSBoundParameters
    $notApplied = @('Urls', 'PublicUrl', 'SqlConnectionString', 'CertificateThumbprint', 'Roles', 'NodeId', 'FileShare',
        'EnableMesh', 'ClusterId', 'MeshPort', 'MeshCertificateThumbprint', 'MeshPeerThumbprints', 'MeshPeerSubjects',
        'RelayCertificateThumbprint', 'RelayClientThumbprints', 'RelayPort', 'RelayListenAddress', 'PushAllowedHosts' |
        Where-Object { $bound.ContainsKey($_) })
    if ($notApplied.Count -gt 0) {
        Write-Warning ("Not applied, because the existing $ConfigPath was kept: " +
            "$(($notApplied | ForEach-Object { "-$_" }) -join ', '). Add -Force to re-render it from these parameters (a backup is kept).")
    }
}

if ($ConfigOnly) {
    Write-Host ''
    Write-Host 'Configuration written (-ConfigOnly). Restart the service to pick it up.'
    return
}

# --- 5. schema ------------------------------------------------------------------------

if ($relayOnly) {
    Write-Host 'migrate  skipped: a push relay has no database.'
}
elseif ($SkipMigrate) {
    Write-Host 'migrate  skipped (-SkipMigrate).'
}
elseif ($PSCmdlet.ShouldProcess($exePath, 'Run yanki migrate (apply the database schema)')) {
    Write-Host ''
    Write-Host '--- yanki migrate ---'
    & $exePath migrate --data-dir $DataDir
    if ($LASTEXITCODE -ne 0) {
        throw "yanki migrate exited with $LASTEXITCODE; the service was not started. See $LogsDir, or pass -SkipMigrate when a DBA applies the schema."
    }
}

# --- 6. service -----------------------------------------------------------------------

$binaryPath = '"{0}" --data-dir "{1}"' -f $exePath, $DataDir

if ($service) {
    Set-YankiService -Change @{ PathName = $binaryPath } -Action "Update binary path to: $binaryPath"
}
else {
    if ($PSCmdlet.ShouldProcess($ServiceName, "Create service running: $binaryPath")) {
        New-Service -Name $ServiceName -BinaryPathName $binaryPath `
            -DisplayName $ServiceDisplayName -Description $ServiceDescription `
            -StartupType Automatic | Out-Null
        Write-Host "created  service $ServiceName"
    }
}

# Automatic (Delayed Start): give AD, DNS and SQL time to come up after a reboot.
Invoke-Sc -Target $ServiceName -Action 'Set start type to Automatic (Delayed Start)' `
    -Arguments @('config', $ServiceName, 'start=', 'delayed-auto')

Invoke-Sc -Target $ServiceName -Action 'Set service description' `
    -Arguments @('description', $ServiceName, $ServiceDescription)

if ($service -and -not $PSBoundParameters.ContainsKey('ServiceAccount')) {
    Write-Host 'account  unchanged (pass -ServiceAccount to change the logon account)'
}
else {
    # A gMSA is passwordless and LocalSystem has none: both take an empty password.
    Set-YankiService -Change @{ StartName = $ServiceAccount; StartPassword = '' } `
        -Action "Set logon account to $ServiceAccount"
}

# Recovery: restart after 5 s, then 10 s, then 30 s; the failure count resets daily.
Invoke-Sc -Target $ServiceName -Action 'Configure recovery actions (restart 5 s / 10 s / 30 s)' `
    -Arguments @('failure', $ServiceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/10000/restart/30000')

# Without the failure flag the service manager runs the recovery actions only when the process
# crashes. The node stops itself when a background service or the mesh fails and reports exit
# code 1067 in its final SERVICE_STOPPED status; the flag makes that stop count as a failure too. A
# stop that an operator or the service manager asked for still ends with 0 and is not restarted.
Invoke-Sc -Target $ServiceName -Action 'Set the failure flag (recovery also after a non-zero exit code)' `
    -Arguments @('failureflag', $ServiceName, '1')

# --- 7. firewall ----------------------------------------------------------------------

if ($SkipFirewall) {
    Write-Host 'firewall skipped (-SkipFirewall).'
}
elseif (-not (Test-Path -LiteralPath $FirewallScript)) {
    Write-Warning "Set-YankiFirewall.ps1 not found next to this script; firewall not configured."
}
else {
    $firewallArgs = @{}
    if ($relayOnly) {
        # Inbound: the relay port from the inner nodes only; outbound: yanki.exe on TCP 443 only. Nothing else.
        $firewallArgs['PushRelay'] = $true
        $firewallArgs['RelayPort'] = $RelayPort
        $firewallArgs['RelayRemoteAddress'] = $RelayRemoteAddress
        $firewallArgs['ProgramPath'] = $exePath
    }
    if ($EnableHttp) { $firewallArgs['EnableHttp'] = $true }
    if ($EnableMesh) {
        $firewallArgs['EnableMesh'] = $true
        $firewallArgs['MeshPort'] = $MeshPort
        $firewallArgs['MeshRemoteAddress'] = $MeshRemoteAddress
    }
    if ($WhatIfPreference) { $firewallArgs['WhatIf'] = $true }
    & $FirewallScript @firewallArgs
    # The firewall step opens 8443 (and 8080 with -EnableHttp); it does not read -Urls.
    $closedHttpUrls = @($Urls | Where-Object { $_ -like 'http://*' -and -not ($EnableHttp -and $_ -match ':8080/?$') })
    # Only when -Urls was written: on a kept config the 'not applied' warning covers -Urls.
    if ($renderConfig -and $httpOnly -and -not $relayOnly -and $closedHttpUrls.Count -gt 0) {
        Write-Warning ("-Urls $($closedHttpUrls -join ';') is not opened in the firewall, so other machines cannot " +
            "reach this node. Open it with: & '$FirewallScript' -EnableHttp -HttpPort <port of that URL>")
    }
}

# --- 8. start and doctor --------------------------------------------------------------

$startError = $null
if ($NoStart) {
    Write-Host 'start    skipped (-NoStart).'
}
elseif ($PSCmdlet.ShouldProcess($ServiceName, 'Start service')) {
    try {
        Start-Service -Name $ServiceName
        $started = Get-Service -Name $ServiceName
        $started.WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
        # Running is reported when the host starts, before Kestrel binds and the module
        # options are validated; a node that fails there exits a moment later. Require the
        # same process to be still running after a short settle (a recovery restart would
        # be a new process).
        $processId = (Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'").ProcessId
        Start-Sleep -Seconds 5
        $started.Refresh()
        $processIdNow = (Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'").ProcessId
        if ($started.Status -ne 'Running' -or $processIdNow -ne $processId) {
            throw "it reported Running but did not stay up (status $($started.Status) 5 s later)."
        }
        Write-Host "started  service $ServiceName ($($started.Status))"
    }
    catch {
        # Keep going so doctor can say why; the install still fails below.
        $startError = $_.Exception.Message
        Write-Warning "Service $ServiceName did not start: $startError"
    }
}

# Running is not ready: the node may run and still refuse traffic (the service account cannot log in
# to SQL, say). Wait, for a bounded time, until it answers ready, and say which check fails if it does not.
$notReady = $null
if (-not $NoStart -and -not $startError) {
    $nodeUrls = if ($renderConfig) { $Urls } else { Get-YankiConfiguredUrlList -Directory $DataDir }
    $readyUrl = Get-YankiReadyUrl -NodeUrls $nodeUrls
    if (-not $readyUrl) {
        Write-Warning "No http or https URL in the node's Urls ($($nodeUrls -join ';')): readiness not checked."
    }
    elseif ($PSCmdlet.ShouldProcess($readyUrl, "Wait up to $ReadyTimeoutSeconds s for the node to answer ready")) {
        $wait = Wait-YankiReady -Url $readyUrl -TimeoutSeconds $ReadyTimeoutSeconds
        if ($wait.Ready) {
            Write-Host "ready    $readyUrl answered ready ($($wait.Answer.Body.status))"
        }
        else {
            $notReady = @(Format-YankiReadyAnswer -Answer $wait.Answer)
            if ($wait.LastProbe) {
                $notReady += "  (the last probe got no answer: $($wait.LastProbe.Error); the node's last answer is above)"
            }
            Write-Warning ("The node runs but did not answer ready within $ReadyTimeoutSeconds s on ${readyUrl}:" +
                [Environment]::NewLine + ($notReady -join [Environment]::NewLine))
        }
    }
}

if ($SkipDoctor) {
    Write-Host 'doctor   skipped (-SkipDoctor).'
}
elseif ($PSCmdlet.ShouldProcess($exePath, 'Run yanki doctor')) {
    Write-Host ''
    Write-Host "--- yanki doctor ---"
    if ($relayOnly) {
        Write-Host ('doctor   the push-relay row reaches the internet: a name lookup and a TLS handshake on TCP 443 with each ' +
            'allowed push host, nothing sent (-SkipDoctor where that egress is not granted).')
    }
    & $exePath doctor --data-dir $DataDir
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "yanki doctor exited with $LASTEXITCODE. The node is installed but not healthy; see $LogsDir."
    }
}

if ($startError) {
    throw "Service $ServiceName did not start: $startError Logs: $LogsDir (and the Application event log, source $ServiceName)."
}

if ($notReady) {
    # Installed, not ready: its own exit code, so that a deployment tool does not read it as success.
    Write-Host ''
    Write-Host ("Installed, NOT READY: the service runs but its /readyz does not answer ready. " +
        'The failing check is above, as the node itself reported it; yanki doctor ran as you, not as the service account. ' +
        'Fix the cause (for SQL: docs/operations.md 4.1, "SQL izinleri") and check /readyz again: no restart is needed, ' +
        'the node becomes ready by itself within seconds of the fix (Restart-Service ' + $ServiceName + ' does no harm). Exit code 2.')
    exit 2
}

Write-Host ''
if ($WhatIfPreference) {
    Write-Host 'Dry run complete (-WhatIf): nothing was changed.'
}
elseif ($NoStart) {
    Write-Host 'Install complete (service not started: -NoStart).'
}
else {
    Write-Host 'Install complete: the node answers ready.'
}
exit 0
