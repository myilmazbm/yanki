<#
.SYNOPSIS
    Creates, updates or removes the Windows Firewall inbound rules a Yanki node needs.

.DESCRIPTION
    Yanki listens on these inbound ports:

      TCP 8443  clients and API (HTTPS, terminated by Kestrel)          always
      TCP 8080  plain HTTP, only when a load balancer terminates TLS    opt-in
      TCP 9443  node-to-node gRPC mesh (mutual TLS), other nodes only   opt-in (-EnableMesh)

    The mesh rule admits only -MeshRemoteAddress (default: the local subnet). It is a
    second fence: the mesh port itself accepts only peers whose certificate is on the
    node's allow-list (Yanki:Cluster:AllowedPeerThumbprints / AllowedPeerSubjects).

    A push relay (M5, -PushRelay) gets other rules instead, and no 8443 rule:

      in   TCP 9445  the relay port, from -RelayRemoteAddress (the inner nodes) only
      out  TCP 443   yanki.exe (-ProgramPath) to anywhere: the push services
      out  block     yanki.exe on every other TCP port and on UDP (name resolution is the
                     DNS Client service's, not yanki.exe's, so it is not affected)

    A block rule wins over any allow rule in Windows Firewall, so the outbound fence holds
    whatever the profile's default outbound action is. Windows Firewall cannot filter by
    host name: limiting the destinations to the push services' names is the DMZ firewall's
    or proxy's work (docs/operations.md section 21).

    Windows builds certificate chains inside the calling process: revocation list and AIA
    fetches and the automatic download of a missing root certificate (usually http://, port
    80) come from yanki.exe and meet the block rule. So the relay recognises inner nodes by
    pinned thumbprints only, and the push services' root certificates must already be in
    LocalMachine\Root (docs/operations.md sections 21.1 and 21.2).

    Every rule is named "Yanki - <purpose>" and grouped under "Yanki", so
    `Get-NetFirewallRule -Group Yanki` shows the complete footprint and
    -Remove cleans it up without touching anything else. This script is the only
    owner of Yanki firewall rules; the MSI creates none.

    The script is idempotent: an existing rule is updated in place (port, profile,
    remote address, enabled state) instead of being duplicated.

.PARAMETER HttpsPort
    Client/API port. Default 8443.

.PARAMETER HttpPort
    Plain HTTP port opened only with -EnableHttp. Default 8080.

.PARAMETER EnableHttp
    Also open the plain HTTP port. Only for deployments where a load balancer
    terminates TLS on an isolated back-end network.

.PARAMETER EnableMesh
    Also open the mesh port to the other Yanki nodes. Only api nodes of a multi-node
    deployment (Yanki:Cluster:Enabled) listen on it.

.PARAMETER MeshPort
    Mesh port (Yanki:Cluster:MeshPort). Default 9443.

.PARAMETER MeshRemoteAddress
    Addresses allowed to reach the mesh port: the other api nodes' IP addresses, a
    subnet, or 'LocalSubnet'. Default LocalSubnet.

.PARAMETER PushRelay
    The push relay's rules (above) instead of the client rules.

.PARAMETER RelayPort
    The relay port (Yanki:Push:Relay:Port). Default 9445.

.PARAMETER RelayRemoteAddress
    The inner nodes' addresses, the only ones allowed to reach the relay port. Required with
    -PushRelay.

.PARAMETER ProgramPath
    yanki.exe, for the relay's outbound rules. Default C:\Program Files\Yanki\yanki.exe.

.PARAMETER FirewallProfile
    Firewall profiles the rules apply to. Default 'Domain' (production nodes are
    domain-joined); with -PushRelay 'Any' (a DMZ machine is usually in no domain). Use
    'Any' in a workgroup lab.

.PARAMETER Remove
    Remove every Yanki firewall rule instead of creating them.

.EXAMPLE
    .\Set-YankiFirewall.ps1 -WhatIf
    Show what would change without touching the firewall.

.EXAMPLE
    .\Set-YankiFirewall.ps1 -EnableHttp
    Open 8443 to the domain profile and 8080 to the local subnet.

.EXAMPLE
    .\Set-YankiFirewall.ps1 -EnableMesh -MeshRemoteAddress 10.20.0.21, 10.20.0.22
    Open 8443, and 9443 to the two other api nodes only.

.EXAMPLE
    .\Set-YankiFirewall.ps1 -PushRelay -RelayRemoteAddress 10.20.0.21, 10.20.0.22
    A push relay: 9445 from the two api nodes, yanki.exe out on TCP 443 only.

.EXAMPLE
    .\Set-YankiFirewall.ps1 -Remove
    Remove all rules in the "Yanki" group.

.NOTES
    Requires an elevated session. PowerShell 5.1 compatible.
#>
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSReviewUnusedParameter', 'FirewallProfile',
    Justification = 'Read from the script scope by Set-YankiRule.')]
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [ValidateRange(1, 65535)][int] $HttpsPort = 8443,
    [ValidateRange(1, 65535)][int] $HttpPort = 8080,
    [switch] $EnableHttp,
    [switch] $EnableMesh,
    [ValidateRange(1, 65535)][int] $MeshPort = 9443,
    [ValidateNotNullOrEmpty()][string[]] $MeshRemoteAddress = @('LocalSubnet'),
    [switch] $PushRelay,
    [ValidateRange(1, 65535)][int] $RelayPort = 9445,
    [string[]] $RelayRemoteAddress = @(),
    [string] $ProgramPath = (Join-Path $env:ProgramFiles 'Yanki\yanki.exe'),
    [ValidateSet('Any', 'Domain', 'Private', 'Public', 'Domain,Private')]
    [string] $FirewallProfile = 'Domain',
    [switch] $Remove
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Group = 'Yanki'

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Set-YankiRule {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $Description,
        [Parameter(Mandatory)][int] $Port,
        [string[]] $RemoteAddress = @('Any')
    )

    $existing = Get-NetFirewallRule -DisplayName $Name -ErrorAction SilentlyContinue
    if ($existing) {
        if ($PSCmdlet.ShouldProcess($Name, "Update inbound rule (TCP $Port, profile $FirewallProfile)")) {
            # The group is set at creation; -Group cannot be combined with -DisplayName here.
            Set-NetFirewallRule -DisplayName $Name `
                -Description $Description -Direction Inbound -Action Allow `
                -Protocol TCP -LocalPort $Port -Profile $FirewallProfile -RemoteAddress $RemoteAddress -Enabled True
            Write-Host "updated  $Name (TCP $Port)"
        }
    }
    else {
        if ($PSCmdlet.ShouldProcess($Name, "Create inbound rule (TCP $Port, profile $FirewallProfile)")) {
            New-NetFirewallRule -DisplayName $Name `
                -Group $Group -Description $Description -Direction Inbound -Action Allow `
                -Protocol TCP -LocalPort $Port -Profile $FirewallProfile -RemoteAddress $RemoteAddress -Enabled True | Out-Null
            Write-Host "created  $Name (TCP $Port)"
        }
    }
}

# An outbound rule for one program (M5, the push relay). Updated in place like the inbound ones.
function Set-YankiOutboundRule {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $Description,
        [Parameter(Mandatory)][ValidateSet('Allow', 'Block')][string] $Action,
        [Parameter(Mandatory)][ValidateSet('TCP', 'UDP')][string] $Protocol,
        [string[]] $RemotePort = @('Any'),
        [Parameter(Mandatory)][string] $Program
    )

    $what = "Outbound $Action $Protocol $($RemotePort -join ',') for $Program, profile $FirewallProfile"
    $existing = Get-NetFirewallRule -DisplayName $Name -ErrorAction SilentlyContinue
    if ($existing) {
        if ($PSCmdlet.ShouldProcess($Name, "Update rule ($what)")) {
            Set-NetFirewallRule -DisplayName $Name -Description $Description -Direction Outbound -Action $Action `
                -Protocol $Protocol -RemotePort $RemotePort -Program $Program -Profile $FirewallProfile -Enabled True
            Write-Host "updated  $Name"
        }
    }
    elseif ($PSCmdlet.ShouldProcess($Name, "Create rule ($what)")) {
        New-NetFirewallRule -DisplayName $Name -Group $Group -Description $Description -Direction Outbound -Action $Action `
            -Protocol $Protocol -RemotePort $RemotePort -Program $Program -Profile $FirewallProfile -Enabled True | Out-Null
        Write-Host "created  $Name"
    }
}

function Remove-YankiRule {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory)][string] $Name)
    $existing = Get-NetFirewallRule -DisplayName $Name -ErrorAction SilentlyContinue
    if (-not $existing) {
        Write-Host "absent   $Name"
        return
    }
    if ($PSCmdlet.ShouldProcess($Name, 'Remove inbound rule')) {
        Remove-NetFirewallRule -DisplayName $Name
        Write-Host "removed  $Name"
    }
}

if (-not (Test-Elevated)) {
    # A dry run only reads, so it stays useful from an unelevated shell.
    if ($WhatIfPreference) {
        Write-Warning 'Not elevated. Continuing because -WhatIf was given; a real run needs an elevated session.'
    }
    else {
        throw 'Set-YankiFirewall.ps1 must run in an elevated PowerShell session.'
    }
}

if ($PushRelay -and -not $PSBoundParameters.ContainsKey('FirewallProfile')) { $FirewallProfile = 'Any' }

$rules = @(
    @{ Name = 'Yanki - HTTPS (clients and API)'; Port = $HttpsPort; Remote = @('Any')
       Description = 'Inbound TLS traffic for Yanki clients, REST API and WebSocket sessions.' }
)
if ($PushRelay) {
    if (-not $Remove -and $RelayRemoteAddress.Count -eq 0) {
        throw '-PushRelay needs -RelayRemoteAddress: the inner nodes allowed to reach the relay port.'
    }
    # The relay serves clients nothing: its health url is on loopback. Its one inbound port is the relay's.
    $rules = @(
        @{ Name = 'Yanki - Push relay (inner nodes)'; Port = $RelayPort; Remote = $RelayRemoteAddress
           Description = 'The push relay port (mutual TLS); only the inner Yanki nodes may connect.' }
    )
}
if ($EnableHttp) {
    $rules += @{ Name = 'Yanki - HTTP (behind load balancer)'; Port = $HttpPort; Remote = @('LocalSubnet')
                 Description = 'Plain HTTP for a TLS-terminating load balancer on an isolated back-end network.' }
}
if ($EnableMesh) {
    if ($MeshPort -eq $HttpsPort -or ($EnableHttp -and $MeshPort -eq $HttpPort)) {
        throw "MeshPort $MeshPort is also a client port; the mesh needs a port of its own."
    }
    $rules += @{ Name = 'Yanki - Mesh (node to node)'; Port = $MeshPort; Remote = $MeshRemoteAddress
                 Description = 'gRPC mesh between Yanki api nodes (mutual TLS); only the other nodes may connect.' }
}

if ($Remove) {
    # Remove every rule in the group, including ones this invocation would not have created
    # (for example an 8080 rule added earlier with -EnableHttp).
    $inGroup = @(Get-NetFirewallRule -Group $Group -ErrorAction SilentlyContinue)
    if ($inGroup.Count -eq 0) {
        Write-Host "No firewall rules in group '$Group'."
    }
    foreach ($rule in $inGroup) { Remove-YankiRule -Name $rule.DisplayName }
    return
}

foreach ($rule in $rules) {
    Set-YankiRule -Name $rule.Name -Description $rule.Description -Port $rule.Port -RemoteAddress $rule.Remote
}

if ($PushRelay) {
    Set-YankiOutboundRule -Name 'Yanki - Push relay out (TCP 443)' -Action Allow -Protocol TCP -RemotePort @('443') -Program $ProgramPath `
        -Description 'The push relay reaches the push services on TCP 443 only.'
    Set-YankiOutboundRule -Name 'Yanki - Push relay out (other TCP blocked)' -Action Block -Protocol TCP `
        -RemotePort @('1-442', '444-65535') -Program $ProgramPath `
        -Description 'yanki.exe on the push relay opens no TCP connection but to port 443.'
    Set-YankiOutboundRule -Name 'Yanki - Push relay out (UDP blocked)' -Action Block -Protocol UDP -Program $ProgramPath `
        -Description 'yanki.exe on the push relay sends no UDP (name resolution is the DNS Client service''s).'
}

if (-not $WhatIfPreference) {
    Write-Host ''
    Get-NetFirewallRule -Group $Group -ErrorAction SilentlyContinue |
        Select-Object DisplayName, Enabled, Profile, Direction, Action |
        Format-Table -AutoSize
}
