<#
.SYNOPSIS
    Tests how deploy\windows\Install-Yanki.ps1 grants the service account read access to a certificate's private key.

.DESCRIPTION
    Without -RealKeys: the script's own functions, taken out of it by the parser, against stand-in key objects and
    files in a folder of the temp directory; then what the script prints about the grant in a dry run (-ConfigOnly
    -WhatIf, which writes nothing). No certificate, key or setting of the machine is changed; safe on a workstation.

    With -RealKeys (a GitHub Actions runner only, with -AcknowledgeThrowAwayRunner, elevated): also makes throw-away
    certificates in LocalMachine\My, one with a CNG key, one with a legacy CSP key, one without its private key, and runs
    the installer itself with -AclOnly, which goes through the same grant as a full installation:
      - the grant lands on the file that appeared when the key was made, in the folder of its kind;
      - it adds Read for the service account and changes nothing else in the file's descriptor (owner, flags, entries and
        their order, as the disk holds them); both keys still sign afterwards; a second run changes nothing;
      - a certificate without a private key stops a full installation before a folder or the service exists;
        with -SkipKeyGrant it is skipped with a warning and the other certificate is still granted.
    The certificates and their keys are removed at the end. The account is NT AUTHORITY\LocalService: a gMSA needs a
    domain, so that one is seen in the laboratory only.

.PARAMETER RealKeys
    Also run the part that needs real certificates.

.PARAMETER AcknowledgeThrowAwayRunner
    Confirms that certificates, keys and an event log source may be created on this machine, a throw-away CI runner.

.NOTES
    Exit code 0 when every check holds, 1 otherwise. Windows PowerShell 5.1 and PowerShell 7.
#>
[CmdletBinding()]
param(
    [switch] $RealKeys,
    [switch] $AcknowledgeThrowAwayRunner
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($RealKeys) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP) { throw '-RealKeys runs on a GitHub Actions runner only.' }
    if (-not $AcknowledgeThrowAwayRunner) { throw '-RealKeys creates certificates in LocalMachine\My: pass -AcknowledgeThrowAwayRunner.' }
}

$installer = Join-Path $PSScriptRoot '..\deploy\windows\Install-Yanki.ps1'
$account = 'NT AUTHORITY\LocalService'
$accountSid = 'S-1-5-19'
$script:failed = 0

function Assert-True {
    param([bool] $Condition, [string] $What)
    if ($Condition) { Write-Host "ok    $What" }
    else { Write-Host "FAIL  $What"; $script:failed++ }
}

function Get-ErrorText {
    param([scriptblock] $Action)
    try { & $Action | Out-Null; return '' }
    catch { return $_.Exception.Message }
}

function Get-AccessEntry {
    param([string] $Path)
    return @((Get-Acl -LiteralPath $Path).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
            ForEach-Object { "$($_.IdentityReference.Value)|$($_.AccessControlType)|$($_.FileSystemRights)|$($_.IsInherited)" } | Sort-Object)
}

# Owner and access list as the disk holds them. Get-Acl does not show that: it reports an unprotected list without
# inherited entries as protected, and Set-Acl replaces an entry for CREATOR OWNER. So neither is used for these.
Add-Type -Namespace YankiKeyGrantTest -Name Native -MemberDefinition @'
[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern bool GetFileSecurityW(string path, uint information, byte[] descriptor, uint length, out uint needed);
[DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern bool SetFileSecurityW(string path, uint information, byte[] descriptor);
'@

function Get-Sddl {
    param([string] $Path)
    $bytes = New-Object byte[] 65536
    $needed = [uint32]0
    if (-not [YankiKeyGrantTest.Native]::GetFileSecurityW($Path, 5, $bytes, $bytes.Length, [ref] $needed)) { throw "GetFileSecurityW failed on $Path." }
    return (New-Object Security.AccessControl.RawSecurityDescriptor($bytes, 0)).GetSddlForm('Owner, Access')
}

function Set-StandInSddl {
    param([string] $Path, [string] $Sddl, [uint32] $Information = 5)
    $descriptor = New-Object Security.AccessControl.RawSecurityDescriptor($Sddl)
    $bytes = New-Object byte[] $descriptor.BinaryLength
    $descriptor.GetBinaryForm($bytes, 0)
    if (-not [YankiKeyGrantTest.Native]::SetFileSecurityW($Path, $Information, $bytes)) { throw "SetFileSecurityW failed on $Path." }
}

# Removes the test's own folder. Some stand-ins give the account that runs this nothing but the owner's right to change the
# list, and Remove-Item -Force first writes a file's attributes: refused, unless the token has SeRestorePrivilege enabled
# (Git Bash does that for what it starts, a CI step does not). So each stand-in is first given a list and an owner that let
# the account delete it: the list alone at first, because the owner may only be changed once the list allows it.
# What cannot be removed is a failed check, never an error, and no file outside the folder is touched.
function Remove-TestFolder {
    param([string] $Path, [string[]] $StandIn)
    $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    foreach ($file in $StandIn) {
        if (-not $file.StartsWith("$Path\", [StringComparison]::OrdinalIgnoreCase) -or -not (Test-Path -LiteralPath $file)) { continue }
        $problem = Get-ErrorText {
            Set-StandInSddl -Path $file -Sddl "D:P(A;;FA;;;$me)" -Information 4
            Set-StandInSddl -Path $file -Sddl "O:$me" -Information 1
            Remove-Item -LiteralPath $file -Force
        }
        if ($problem) {
            $sddl = try { Get-Sddl $file } catch { 'not readable' }
            Assert-True $false "the stand-in $file is removed ($problem; SDDL: $sddl)"
        }
    }
    $problem = Get-ErrorText { if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Recurse -Force } }
    if ($problem) { $problem = " ($problem)" }
    Assert-True (-not (Test-Path -LiteralPath $Path)) "the test's folder $Path is removed$problem"
}

# The whole effect of a grant: one Read entry for the account, behind the file's own entries, before inherited ones.
function Get-GrantedSddl {
    param([string] $Before)
    return ([regex] '(?=\(\w+;\w*ID\w*;)|$').Replace($Before, '(A;;FR;;;LS)', 1)
}

# What became of the entry for CREATOR OWNER; said in a failure's text.
function Get-PlaceholderFate {
    param([string] $Before, [string] $After)
    if ($Before -notlike '*;CO)*') { return 'the file had no CREATOR OWNER entry' }
    if ($After -like '*;CO)*') { return 'the CREATOR OWNER entry is still there' }
    $owner = '(A;;FA;;;' + ($Before -replace '^O:(.+?)D:.*$', '$1') + ')'
    if ($Before.Contains($owner)) { return 'the CREATOR OWNER entry is gone: dropped, or merged into the entry the owner already had' }
    if ($After.Contains($owner)) { return 'the CREATOR OWNER entry became full control for the owner' }
    return 'the CREATOR OWNER entry was dropped'
}

function Assert-OnlyReadAdded {
    param([string] $Before, [string] $After, [string] $What)
    $holds = $After -ceq (Get-GrantedSddl $Before)
    if (-not $holds) { $What += " ($(Get-PlaceholderFate $Before $After); before: $Before; after: $After)" }
    Assert-True $holds $What
}

# --- the functions, against stand-ins -------------------------------------------------

$parseErrors = $null
$tokens = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Resolve-Path $installer).Path, [ref] $tokens, [ref] $parseErrors)
Assert-True (@($parseErrors).Count -eq 0) "Install-Yanki.ps1 parses in PowerShell $($PSVersionTable.PSVersion)"
$wanted = 'Get-YankiKeyName', 'Find-YankiKeyFile', 'Grant-YankiKeyRead'
$definitions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $wanted -contains $node.Name }, $false))
if ($definitions.Count -ne $wanted.Count) { throw "Install-Yanki.ps1 no longer has the functions $($wanted -join ', ')." }
. ([scriptblock]::Create(($definitions | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine))

$root = Join-Path ([IO.Path]::GetTempPath()) "yanki-keygrant-$([Guid]::NewGuid().ToString('N'))"
$certificates = @()
$standIns = @()
try {
    $cngDir = Join-Path $root 'Crypto\Keys'
    $cspDir = Join-Path $root 'Crypto\RSA\MachineKeys'
    New-Item -ItemType Directory -Path $cngDir, $cspDir, (Join-Path $cspDir 'a-folder') -Force | Out-Null
    $cngFile = Join-Path $cngDir 'cng-key'
    $cspFile = Join-Path $cspDir 'csp-key'
    $standIns += $cngFile, $cspFile
    Set-Content -LiteralPath $cngFile, $cspFile -Value 'stand-in'

    $cng = [pscustomobject]@{ Key = [pscustomobject]@{ UniqueName = 'cng-key' } }
    $csp = [pscustomobject]@{ CspKeyContainerInfo = [pscustomobject]@{ UniqueKeyContainerName = 'csp-key' } }
    $cspThroughCng = [pscustomobject]@{ Key = [pscustomobject]@{ UniqueName = 'csp-key' } }
    $crypto = Join-Path $root 'Crypto'
    Assert-True ((Find-YankiKeyFile -Name (Get-YankiKeyName -Key $cng) -CryptoDir $crypto) -eq $cngFile) 'a CNG key: its file in Crypto\Keys'
    Assert-True ((Find-YankiKeyFile -Name (Get-YankiKeyName -Key $csp) -CryptoDir $crypto) -eq $cspFile) 'a CSP key: its file in Crypto\RSA\MachineKeys'
    Assert-True ((Find-YankiKeyFile -Name (Get-YankiKeyName -Key $cspThroughCng) -CryptoDir $crypto) -eq $cspFile) 'a CSP key opened through CNG: the same file'
    Assert-True ($null -eq (Get-YankiKeyName -Key ([pscustomobject]@{ Key = $null }))) 'a key object without a name: no name'
    # No name (the folder itself), a folder, the parent, a full path (a TPM key's unique name), a name with no file.
    foreach ($name in $null, '', 'a-folder', '..', $cngFile, 'no-such-key') {
        Assert-True ($null -eq (Find-YankiKeyFile -Name $name -CryptoDir $crypto)) "refused as a key file: '$name'"
    }

    $before = Get-AccessEntry $cngFile
    Grant-YankiKeyRead -Path $cngFile -Identity $account -Description 'stand-in' -WhatIf
    Assert-True (((Get-AccessEntry $cngFile) -join ';') -eq ($before -join ';')) '-WhatIf changes nothing'
    Grant-YankiKeyRead -Path $cngFile -Identity $account -Description 'stand-in'
    $added = @(Get-AccessEntry $cngFile | Where-Object { $before -notcontains $_ })
    Assert-True (($added -join ';') -eq "$accountSid|Allow|Read, Synchronize|False") "the grant adds Read for the account and nothing else (added: $($added -join ';'))"
    Assert-True (@($before | Where-Object { (Get-AccessEntry $cngFile) -notcontains $_ }).Count -eq 0) 'the grant keeps every other entry'
    $sddl = Get-Sddl $cngFile
    Grant-YankiKeyRead -Path $cngFile -Identity $account -Description 'stand-in'
    Assert-True ((Get-Sddl $cngFile) -eq $sddl) 'a second grant changes nothing'

    # A CNG key's file has an entry for CREATOR OWNER. The owner has no entry of its own in these, so that full control
    # for the owner would show; the second list has all that a rewrite could disturb: a Deny entry, flags, an inherited entry.
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $owners = @{ 'this account' = $identity.User.Value }
    if ((New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { $owners['Administrators'] = 'BA' }
    else { Write-Host 'skip  files owned by Administrators: only an elevated session may make that group the owner' }
    foreach ($owner in $owners.Keys) {
        foreach ($list in 'D:(A;;FA;;;CO)(A;;FA;;;SY)', 'D:P(A;;FA;;;CO)(A;;FA;;;SY)', 'D:ARAI(D;;FW;;;BG)(A;;FA;;;CO)(A;;FA;;;SY)(A;ID;FR;;;BU)') {
            $file = Join-Path $cngDir ([Guid]::NewGuid().ToString('N'))
            $standIns += $file
            Set-Content -LiteralPath $file -Value 'stand-in'
            Set-StandInSddl $file "O:$($owners[$owner])$list"
            $before = Get-Sddl $file
            Assert-True ($before -like "*$($list.Replace('ARAI', 'AI'))") "a stand-in owned by $owner has the list $list"
            Grant-YankiKeyRead -Path $file -Identity $account -Description 'stand-in'
            Assert-OnlyReadAdded -Before $before -After (Get-Sddl $file) -What 'the grant adds one Read entry; owner, flags, other entries and their order stay'
        }
    }

    $acl = Get-Acl -LiteralPath $cspFile
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account, 'Read', 'Deny')))
    Set-Acl -LiteralPath $cspFile -AclObject $acl
    Assert-True ((Get-ErrorText { Grant-YankiKeyRead -Path $cspFile -Identity $account -Description 'stand-in' }) -like '*Deny entry*') 'a Deny entry for the account is an error'
    Assert-True ((Get-ErrorText { Grant-YankiKeyRead -Path $cspDir -Identity $account -Description 'stand-in' }) -like '*is not a file.') 'a folder is never granted'

    # The command -ConfigOnly prints for the grant is complete. A dry run: it writes nothing and looks no certificate up.
    $thumb = 'A' * 40
    $preview = @{ ConfigOnly = $true; WhatIf = $true; DataDir = (Join-Path $root 'preview'); CertificateThumbprint = $thumb; PublicUrl = 'https://yanki.corp.example' }
    $printed = (& $installer @preview -ServiceAccount 'CORP\yanki$' 6>&1 3>$null | Out-String -Width 4096)
    Assert-True ($printed -like "*-AclOnly -ServiceAccount 'CORP\yanki$' -DataDir '*' -CertificateThumbprint $thumb*") '-ConfigOnly prints the grant command with the account'
    $printed = (& $installer -ConfigOnly -WhatIf -DataDir $preview.DataDir -Roles push-relay -ServiceAccount 'NT AUTHORITY\LocalService' `
            -RelayCertificateThumbprint $thumb -RelayClientThumbprints $thumb 6>&1 3>$null | Out-String -Width 4096)
    Assert-True ($printed -like "*-AclOnly -Roles push-relay -ServiceAccount 'NT AUTHORITY\LocalService' * -RelayCertificateThumbprint $thumb*") 'on a relay also with the role'
    $printed = (& $installer @preview -ServiceAccount LocalSystem 6>&1 3>$null | Out-String -Width 4096)
    Assert-True ($printed -like '*nothing granted: the account is LocalSystem*') 'a certificate given for LocalSystem: says that nothing is granted'

    # --- the installer, with real keys --------------------------------------------------

    if ($RealKeys) {
        $machineCng = Join-Path $env:ProgramData 'Microsoft\Crypto\Keys'
        $machineCsp = Join-Path $env:ProgramData 'Microsoft\Crypto\RSA\MachineKeys'

        function New-ThrowAwayCertificate {
            param([string] $Provider, [string] $KeySpec)
            $known = @(Get-ChildItem -LiteralPath $machineCng, $machineCsp -File -Force | ForEach-Object { $_.FullName })
            $made = New-SelfSignedCertificate -Subject "CN=yanki-keygrant-$($KeySpec.ToLowerInvariant()).corp.example" -Provider $Provider `
                -KeySpec $KeySpec -KeyAlgorithm RSA -KeyLength 2048 -NotAfter (Get-Date).AddDays(1) -CertStoreLocation 'Cert:\LocalMachine\My'
            $files = @(Get-ChildItem -LiteralPath $machineCng, $machineCsp -File -Force | ForEach-Object { $_.FullName } | Where-Object { $known -notcontains $_ })
            return [pscustomobject]@{ Thumbprint = $made.Thumbprint; NewFiles = $files }
        }

        # The key signs a few bytes for the account that runs this test; the public key says that the signature is right.
        function Test-KeySignature {
            param([string] $Thumbprint)
            $extensions = [Security.Cryptography.X509Certificates.RSACertificateExtensions]
            $sha256 = [Security.Cryptography.HashAlgorithmName]::SHA256
            $pkcs1 = [Security.Cryptography.RSASignaturePadding]::Pkcs1
            $data = [Text.Encoding]::ASCII.GetBytes('yanki')
            $certificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint"
            $private = $null
            $public = $null
            try {
                $private = $extensions::GetRSAPrivateKey($certificate)
                $public = $extensions::GetRSAPublicKey($certificate)
                return $public.VerifyData($data, $private.SignData($data, $sha256, $pkcs1), $sha256, $pkcs1)
            }
            catch {
                Write-Host "      $($_.Exception.GetBaseException().Message)"
                return $false
            }
            finally {
                foreach ($key in $private, $public) { if ($key) { $key.Dispose() } }
            }
        }

        $realCng = New-ThrowAwayCertificate -Provider 'Microsoft Software Key Storage Provider' -KeySpec 'None'
        $certificates += $realCng.Thumbprint
        $realCsp = New-ThrowAwayCertificate -Provider 'Microsoft Enhanced RSA and AES Cryptographic Provider' -KeySpec 'KeyExchange'
        $certificates += $realCsp.Thumbprint

        # The certificate alone, as if only the .cer had been imported.
        $rsa = New-ThrowAwayCertificate -Provider 'Microsoft Software Key Storage Provider' -KeySpec 'None'
        $certificates += $rsa.Thumbprint
        $public = New-Object Security.Cryptography.X509Certificates.X509Certificate2(, [byte[]](Get-Item -LiteralPath "Cert:\LocalMachine\My\$($rsa.Thumbprint)").RawData)
        Remove-Item -LiteralPath "Cert:\LocalMachine\My\$($rsa.Thumbprint)" -DeleteKey
        $store = New-Object Security.Cryptography.X509Certificates.X509Store('My', 'LocalMachine')
        $store.Open('ReadWrite')
        try { $store.Add($public) } finally { $store.Close() }

        $target = @{ InstallDir = (Join-Path $root 'program'); DataDir = (Join-Path $root 'data'); ServiceAccount = $account }

        # A grant that cannot be made: the good certificate is given with it, and must not be granted either.
        $files = @($realCng.NewFiles) + @($realCsp.NewFiles)
        $untouched = @($files | ForEach-Object { Get-Sddl $_ })
        $message = Get-ErrorText { & $installer @target -Urls 'https://+:8443' -CertificateThumbprint $realCng.Thumbprint -MeshCertificateThumbprint $rsa.Thumbprint -SourceDir $root }
        Assert-True ($message -like "*$($rsa.Thumbprint), -MeshCertificateThumbprint: it has no private key*-SkipKeyGrant*") "a certificate without a private key stops the installation and is named: $message"
        Assert-True (-not (Test-Path -LiteralPath $target.InstallDir) -and -not (Test-Path -LiteralPath $target.DataDir) -and
            -not (Get-Service -Name Yanki -ErrorAction SilentlyContinue)) 'the stopped installation left no folder and no service'
        Assert-True ((@($files | ForEach-Object { Get-Sddl $_ }) -join ';') -eq ($untouched -join ';')) 'the stopped installation granted nothing'

        Assert-True (Test-KeySignature $realCng.Thumbprint) 'CNG key: signs before the grant'
        Assert-True (Test-KeySignature $realCsp.Thumbprint) 'legacy CSP key: signs before the grant'
        $original = @{}
        foreach ($file in $files) { $original[$file] = Get-Sddl $file }
        # -SkipKeyGrant skips only the key that cannot be granted: the CNG key gets its grant here.
        $warnings = @(& $installer @target -AclOnly -SkipKeyGrant -CertificateThumbprint $realCng.Thumbprint -MeshCertificateThumbprint $rsa.Thumbprint 3>&1 |
                Where-Object { $_ -is [Management.Automation.WarningRecord] -and $_.Message -like '*-SkipKeyGrant*' })
        Assert-True ($warnings.Count -eq 1 -and $warnings[0].Message -like "*$($rsa.Thumbprint), -MeshCertificateThumbprint*") '-SkipKeyGrant warns about the key it skipped, by its certificate'
        Assert-True (@($realCng.NewFiles | Where-Object { (Get-AccessEntry $_) -contains "$accountSid|Allow|Read, Synchronize|False" }).Count -eq 1) '-SkipKeyGrant still grants the other key'

        & $installer @target -AclOnly -CertificateThumbprint $realCng.Thumbprint -MeshCertificateThumbprint $realCsp.Thumbprint
        foreach ($case in @{ Name = 'CNG'; Thumbprint = $realCng.Thumbprint; Files = $realCng.NewFiles; Folder = $machineCng },
            @{ Name = 'legacy CSP'; Thumbprint = $realCsp.Thumbprint; Files = $realCsp.NewFiles; Folder = $machineCsp }) {
            # Another program of the runner may make a key at the same moment: the granted one is looked for among the new files.
            $granted = @($case.Files | Where-Object { (Get-AccessEntry $_) -contains "$accountSid|Allow|Read, Synchronize|False" })
            Assert-True ($granted.Count -eq 1 -and (Split-Path -Parent $granted[0]) -eq $case.Folder) "$($case.Name) key: Read granted on the file the key was made in ($($granted -join ', '))"
            foreach ($file in $granted) {
                Assert-OnlyReadAdded -Before $original[$file] -After (Get-Sddl $file) -What "$($case.Name) key: one Read entry added; owner, flags, other entries and their order stay"
            }
            Assert-True (Test-KeySignature $case.Thumbprint) "$($case.Name) key: signs after the grant"
        }

        $after = @($files | ForEach-Object { Get-Sddl $_ })
        & $installer @target -AclOnly -CertificateThumbprint $realCng.Thumbprint -MeshCertificateThumbprint $realCsp.Thumbprint
        Assert-True ((@($files | ForEach-Object { Get-Sddl $_ }) -join ';') -eq ($after -join ';')) 'a second run of the installer changes no key file'
    }
}
finally {
    foreach ($thumbprint in $certificates) {
        $path = "Cert:\LocalMachine\My\$thumbprint"
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -DeleteKey }
    }
    Remove-TestFolder -Path $root -StandIn $standIns
}

Write-Host ''
if ($script:failed -gt 0) { Write-Host "$($script:failed) check(s) FAILED."; exit 1 }
Write-Host 'Every check holds.'
exit 0
