[CmdletBinding(DefaultParameterSetName = 'Status')]
param(
    [Parameter(ParameterSetName = 'Enable',  Mandatory)][switch]$Enable,
    [Parameter(ParameterSetName = 'Disable', Mandatory)][switch]$Disable,
    [Parameter(ParameterSetName = 'Status')]            [switch]$Status,

    [Parameter(ParameterSetName = 'Enable')][string]$Server = '127.0.0.1:8081',
    [Parameter(ParameterSetName = 'Enable')][string]$Bypass = '<local>',
    [Parameter(ParameterSetName = 'Enable')]
    [Parameter(ParameterSetName = 'Disable')][switch]$WinHttp,

    [Parameter(ParameterSetName = 'Enable')]
    [Parameter(ParameterSetName = 'Disable')]
    [Parameter(ParameterSetName = 'Status')][string]$BackupPath
)

$ErrorActionPreference = 'Stop'
$key      = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
$connKey  = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Internet Settings\Connections'
$winHttpV = 'WinHttpSettings'

if (-not $BackupPath) {
    $baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
    $BackupPath = Join-Path $baseDir 'proxy-backup.json'
}

if (-not ('Native.WinInet' -as [type])) {
    Add-Type -Namespace Native -Name WinInet -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true)]
public static extern bool InternetSetOption(IntPtr hInternet, int dwOption,
                                            IntPtr lpBuffer, int dwBufferLength);
'@
}
function Publish-ProxyChange {
    [void][Native.WinInet]::InternetSetOption([IntPtr]::Zero, 39, [IntPtr]::Zero, 0)
    [void][Native.WinInet]::InternetSetOption([IntPtr]::Zero, 37, [IntPtr]::Zero, 0)
}

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $id).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-RegValue($path, $name) {
    $item = Get-ItemProperty -Path $path -ErrorAction SilentlyContinue
    if ($item -and ($item.PSObject.Properties.Name -contains $name)) { return $item.$name }
    return $null
}

function Set-RegValue($path, $name, $value, $type) {
    if ($null -eq $value) {
        Remove-ItemProperty -Path $path -Name $name -ErrorAction SilentlyContinue
    } else {
        New-ItemProperty -Path $path -Name $name -Value $value -PropertyType $type -Force | Out-Null
    }
}

function ConvertTo-HexString($bytes) {
    if ($null -eq $bytes) { return $null }
    ($bytes | ForEach-Object { $_.ToString('x2') }) -join ''
}
function ConvertFrom-HexString($hex) {
    if ([string]::IsNullOrEmpty($hex)) { return $null }
    $out = for ($i = 0; $i -lt $hex.Length; $i += 2) { [Convert]::ToByte($hex.Substring($i, 2), 16) }
    ,[byte[]]$out
}

function Save-ProxyBackup {
    param([switch]$IncludeWinHttp)

    if (Test-Path $BackupPath) {
        $snap = Get-Content -Path $BackupPath -Raw | ConvertFrom-Json
        if ($IncludeWinHttp -and -not $snap.winhttp.captured) {
            $snap.winhttp.captured  = $true
            $snap.winhttp.binaryHex = ConvertTo-HexString (Get-RegValue $connKey $winHttpV)
            $snap | ConvertTo-Json -Depth 6 | Set-Content -Path $BackupPath -Encoding UTF8
            Write-Host "[+] Added WinHTTP state to snapshot: $BackupPath" -ForegroundColor Green
        }
        Write-Host "[i] Existing snapshot kept: $BackupPath" -ForegroundColor DarkGray
        return
    }

    $winhttpHex = $null
    if ($IncludeWinHttp) {
        $winhttpHex = ConvertTo-HexString (Get-RegValue $connKey $winHttpV)
    }

    $snap = [ordered]@{
        savedAt = (Get-Date).ToString('o')
        note    = 'Pre-proxychain snapshot written by Set-SystemProxy.ps1'
        wininet = [ordered]@{
            ProxyEnable   = Get-RegValue $key 'ProxyEnable'
            ProxyServer   = Get-RegValue $key 'ProxyServer'
            ProxyOverride = Get-RegValue $key 'ProxyOverride'
            AutoConfigURL = Get-RegValue $key 'AutoConfigURL'
        }
        winhttp = [ordered]@{
            captured  = [bool]$IncludeWinHttp
            binaryHex = $winhttpHex
        }
    }
    $snap | ConvertTo-Json -Depth 6 | Set-Content -Path $BackupPath -Encoding UTF8
    Write-Host "[+] Saved current proxy state -> $BackupPath" -ForegroundColor Green
}

function Restore-ProxyBackup {
    param([switch]$AlsoWinHttp)

    if (-not (Test-Path $BackupPath)) {
        return $false
    }

    $snap = Get-Content -Path $BackupPath -Raw | ConvertFrom-Json
    $w = $snap.wininet

    $enableVal = if ($null -ne $w.ProxyEnable) { [int]$w.ProxyEnable } else { 0 }
    Set-RegValue $key 'ProxyEnable'   $enableVal        'DWord'
    Set-RegValue $key 'ProxyServer'   $w.ProxyServer    'String'
    Set-RegValue $key 'ProxyOverride' $w.ProxyOverride  'String'
    Set-RegValue $key 'AutoConfigURL' $w.AutoConfigURL  'String'
    Publish-ProxyChange
    Write-Host '[+] WinINET proxy restored to its pre-proxychain state.' -ForegroundColor Green

    if ($snap.winhttp.captured) {
        if (-not (Test-Admin)) { throw 'Restoring the captured WinHTTP proxy requires an elevated PowerShell.' }
        $bytes = ConvertFrom-HexString $snap.winhttp.binaryHex
        if ($null -ne $bytes) {
            Set-RegValue $connKey $winHttpV $bytes 'Binary'
            Write-Host '[+] WinHTTP proxy restored from snapshot.' -ForegroundColor Green
        } else {
            netsh winhttp reset proxy | Out-Null
            Write-Host '[+] WinHTTP proxy reset (snapshot had none).' -ForegroundColor Green
        }
    } elseif ($AlsoWinHttp) {
        if (-not (Test-Admin)) { throw '-WinHttp requires an elevated PowerShell.' }
        netsh winhttp reset proxy | Out-Null
        Write-Host '[+] WinHTTP proxy reset.' -ForegroundColor Green
    }

    Remove-Item -Path $BackupPath -ErrorAction SilentlyContinue
    Write-Host "[+] Snapshot consumed and removed: $BackupPath" -ForegroundColor DarkGray
    return $true
}

function Show-Status {
    $s = Get-ItemProperty -Path $key
    $on = [bool]$s.ProxyEnable
    Write-Host ''
    Write-Host ('  ProxyEnable   : {0}' -f $(if ($on) { 'ON' } else { 'off' })) `
        -ForegroundColor $(if ($on) { 'Green' } else { 'DarkGray' })
    Write-Host ('  ProxyServer   : {0}' -f $s.ProxyServer)
    Write-Host ('  ProxyOverride : {0}' -f $s.ProxyOverride)
    if ($s.AutoConfigURL) {
        Write-Warning ("  AutoConfigURL is set to '{0}' - a PAC file overrides " +
                       'the manual proxy above. Clear it if traffic is not ' +
                       'reaching Burp.' -f $s.AutoConfigURL)
    }
    Write-Host ''
    Write-Host '  WinHTTP (machine-wide):'
    netsh winhttp show proxy | Select-Object -Skip 2 | ForEach-Object { "   $_" }
    Write-Host ''
    if (Test-Path $BackupPath) {
        $snap = Get-Content -Path $BackupPath -Raw | ConvertFrom-Json
        Write-Host ("  Snapshot      : present ({0}) - '-Disable' will restore it" -f $snap.savedAt) `
            -ForegroundColor Cyan
        Write-Host ("                  $BackupPath")
    } else {
        Write-Host '  Snapshot      : none - "-Disable" will just turn the proxy off' -ForegroundColor DarkGray
    }
}

switch ($PSCmdlet.ParameterSetName) {

    'Enable' {
        if ($Server -notmatch '^[^\s:]+:\d+$') {
            throw "-Server must look like host:port (got '$Server')."
        }
        $h, $p = $Server -split ':'
        Write-Host "[*] Checking that something is listening on $Server ..."
        $probe = Test-NetConnection -ComputerName $h -Port ([int]$p) `
                    -InformationLevel Quiet -WarningAction SilentlyContinue
        if (-not $probe) {
            Write-Warning ("Nothing is listening on $Server yet. Start " +
                           'proxychain (proxychain.exe both) or traffic will fail.')
        }

        if ($WinHttp -and -not (Test-Admin)) {
            throw '-WinHttp requires an elevated PowerShell.'
        }

        Save-ProxyBackup -IncludeWinHttp:$WinHttp

        New-ItemProperty -Path $key -Name ProxyServer   -Value $Server -PropertyType String -Force | Out-Null
        New-ItemProperty -Path $key -Name ProxyOverride -Value $Bypass -PropertyType String -Force | Out-Null
        New-ItemProperty -Path $key -Name ProxyEnable   -Value 1       -PropertyType DWord  -Force | Out-Null
        $pac = Get-RegValue $key 'AutoConfigURL'
        if ($pac) {
            Set-RegValue $key 'AutoConfigURL' $null 'String'
            Write-Host "[i] PAC file turned off for now: $pac" -ForegroundColor DarkGray
        }
        Publish-ProxyChange
        Write-Host "[+] System proxy -> $Server  (bypass: $Bypass)" -ForegroundColor Green

        if ($WinHttp) {
            netsh winhttp set proxy proxy-server="$Server" bypass-list="$Bypass" | Out-Null
            Write-Host "[+] WinHTTP proxy -> $Server" -ForegroundColor Green
        }
        Show-Status
    }

    'Disable' {
        $restored = Restore-ProxyBackup -AlsoWinHttp:$WinHttp
        if (-not $restored) {
            Write-Warning ('No snapshot found at {0} - falling back to simply ' +
                           'turning the proxy off.' -f $BackupPath)
            New-ItemProperty -Path $key -Name ProxyEnable -Value 0 -PropertyType DWord -Force | Out-Null
            Publish-ProxyChange
            Write-Host '[+] System proxy disabled (direct connection restored).' -ForegroundColor Green

            if ($WinHttp) {
                if (-not (Test-Admin)) { throw '-WinHttp requires an elevated PowerShell.' }
                netsh winhttp reset proxy | Out-Null
                Write-Host '[+] WinHTTP proxy reset.' -ForegroundColor Green
            }
        }
        Show-Status
    }

    default { Show-Status }
}
