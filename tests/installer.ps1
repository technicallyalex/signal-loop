[CmdletBinding()]
param([Parameter(Mandatory)][string]$Installer)

$ErrorActionPreference = 'Stop'
$msi = (Resolve-Path -LiteralPath $Installer).Path
$installFolder = Join-Path $env:LOCALAPPDATA 'Programs/Signal Loop'
$registry = 'HKCU:\Software\Signal Loop'
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Signal Loop'
$logs = Join-Path (Split-Path -Parent $msi) 'installer-test-logs'
$null = New-Item -ItemType Directory -Path $logs -Force
if ((Test-Path $installFolder) -or (Test-Path $registry) -or (Test-Path $menu)) {
    throw 'Run the install test with a Windows user that has no Signal Loop installation.'
}

function Invoke-Installer([string]$Action, [string]$Label, [string]$Features = '') {
    $log = Join-Path $logs "$Label.log"
    $arguments = "$Action `"$msi`" /qn /norestart /l*v `"$log`""
    if ($Features) { $arguments += " ADDLOCAL=$Features" }
    $result = Start-Process msiexec.exe -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($result.ExitCode -ne 0) { throw "Installer returned $($result.ExitCode). See $log." }
}

function Assert-Path([string]$Path, [bool]$Expected) {
    if ((Test-Path -LiteralPath $Path) -ne $Expected) {
        throw "Unexpected install state for $Path. Expected present = $Expected."
    }
}

foreach ($choice in @(
    @{ Name = 'desktop'; Features = 'SignalLoop'; Desktop = $true; Companion = $false },
    @{ Name = 'plug-in'; Features = 'StreamDeck'; Desktop = $false; Companion = $true },
    @{ Name = 'both'; Features = ''; Desktop = $true; Companion = $true }
)) {
    Invoke-Installer '/i' ($choice.Name + '-install') $choice.Features
    try {
        $runtime = Join-Path $installFolder 'SignalLoop.exe'
        Assert-Path $runtime $true
        Assert-Path (Join-Path $menu 'Signal Loop.lnk') $choice.Desktop
        Assert-Path (Join-Path $menu 'Install Signal Loop Stream Deck plug-in.lnk') $choice.Companion
        Assert-Path (Join-Path $installFolder 'local.audio.latency.streamDeckPlugin') $choice.Companion
        $markers = Get-ItemProperty -LiteralPath $registry
        if (($markers.DesktopInstalled -eq 1) -ne $choice.Desktop -or
            ($markers.CompanionPackageInstalled -eq 1) -ne $choice.Companion) {
            throw 'Unexpected feature markers.'
        }
        $preview = Join-Path $logs ($choice.Name + '.png')
        $app = Start-Process $runtime -ArgumentList "--smoke-test `"$preview`" measurement-dark" -WindowStyle Hidden -Wait -PassThru
        if ($app.ExitCode -ne 0) { throw "The measurement engine smoke test failed for $($choice.Name)." }
        Assert-Path $preview $true
        Write-Output "Verified $($choice.Name)."
    } finally {
        Invoke-Installer '/x' ($choice.Name + '-uninstall')
    }
    Assert-Path (Join-Path $installFolder 'SignalLoop.exe') $false
    Assert-Path (Join-Path $menu 'Signal Loop.lnk') $false
    Assert-Path (Join-Path $menu 'Install Signal Loop Stream Deck plug-in.lnk') $false
}
