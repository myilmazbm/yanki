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
      - it adds Read for the service account and changes no other entry; a second run changes nothing;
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

function Get-Sddl {
    param([string] $Path)
    return (Get-Acl -LiteralPath $Path).Sddl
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
try {
    $cngDir = Join-Path $root 'Crypto\Keys'
    $cspDir = Join-Path $root 'Crypto\RSA\MachineKeys'
    New-Item -ItemType Directory -Path $cngDir, $cspDir, (Join-Path $cspDir 'a-folder') -Force | Out-Null
    $cngFile = Join-Path $cngDir 'cng-key'
    $cspFile = Join-Path $cspDir 'csp-key'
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

        $entries = @{}
        foreach ($file in $files) { $entries[$file] = Get-AccessEntry $file }
        # -SkipKeyGrant skips only the key that cannot be granted: the CNG key gets its grant here.
        $warnings = @(& $installer @target -AclOnly -SkipKeyGrant -CertificateThumbprint $realCng.Thumbprint -MeshCertificateThumbprint $rsa.Thumbprint 3>&1 |
                Where-Object { $_ -is [Management.Automation.WarningRecord] -and $_.Message -like '*-SkipKeyGrant*' })
        Assert-True ($warnings.Count -eq 1 -and $warnings[0].Message -like "*$($rsa.Thumbprint), -MeshCertificateThumbprint*") '-SkipKeyGrant warns about the key it skipped, by its certificate'
        Assert-True (@($realCng.NewFiles | Where-Object { (Get-AccessEntry $_) -contains "$accountSid|Allow|Read, Synchronize|False" }).Count -eq 1) '-SkipKeyGrant still grants the other key'

        & $installer @target -AclOnly -CertificateThumbprint $realCng.Thumbprint -MeshCertificateThumbprint $realCsp.Thumbprint
        foreach ($case in @{ Name = 'CNG'; Files = $realCng.NewFiles; Folder = $machineCng }, @{ Name = 'legacy CSP'; Files = $realCsp.NewFiles; Folder = $machineCsp }) {
            # Another program of the runner may make a key at the same moment: the granted one is looked for among the new files.
            $granted = @($case.Files | Where-Object { (Get-AccessEntry $_) -contains "$accountSid|Allow|Read, Synchronize|False" })
            Assert-True ($granted.Count -eq 1 -and (Split-Path -Parent $granted[0]) -eq $case.Folder) "$($case.Name) key: Read granted on the file the key was made in ($($granted -join ', '))"
            foreach ($file in $granted) {
                $added = @(Get-AccessEntry $file | Where-Object { $entries[$file] -notcontains $_ })
                $lost = @($entries[$file] | Where-Object { (Get-AccessEntry $file) -notcontains $_ })
                Assert-True ($added.Count -eq 1 -and $lost.Count -eq 0) "$($case.Name) key: one entry added, none lost (added: $($added -join '; '); lost: $($lost -join '; '); before: $($entries[$file] -join '; '))"
            }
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
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host ''
if ($script:failed -gt 0) { Write-Host "$($script:failed) check(s) FAILED."; exit 1 }
Write-Host 'Every check holds.'
exit 0
