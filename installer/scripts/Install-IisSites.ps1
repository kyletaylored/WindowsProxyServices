<#
  Install-IisSites.ps1 — hosts the Windows Proxy Services apps as IIS sites,
  alongside the Windows services.

  Each app gets its own site and its own app pool (both named
  WindowsProxyServices.<Name>), running in-process in that pool's w3wp.exe:

    Site / app pool                         Port  Binary                              Pool identity
    WindowsProxyServices.Dashboard          8080  WindowsProxyService.Dashboard.exe   LocalSystem
    WindowsProxyServices.<proxy instance>   IisPort in services.json
                                                  WindowsProxyService.exe --name X    ApplicationPoolIdentity
    WindowsProxyServices.SqlService         IisPort in services.json
                                                  WindowsProxyService.Sql.exe         LocalSystem

  ASP.NET Core allows one in-process app per app pool, hence a pool per site.
  The dashboard pool runs as LocalSystem so it can start/stop the other sites;
  the SQL pool runs as LocalSystem because that is the account the installer
  grants sysadmin on SQLEXPRESS.  Every site points at the binaries in the
  install folder; its physical path (iis\<Name>) holds only a web.config.

  Modes:

  -Schedule   Run by the MSI (deferred, as SYSTEM).  Registers and starts a
              one-off SYSTEM scheduled task that re-runs this script with no
              mode switch, then returns.  The Hosting Bundle is itself an
              MSI-based installer and would block on the Windows Installer
              mutex our install holds, so it cannot run inside the MSI.

  (default)   Run by the scheduled task.
                1. Wait for Windows Installer to become idle (our MSI).
                2. Wait for the SQL Express install task (if any) to finish.
                3. Enable IIS (+ Application Initialization).
                4. Install the ASP.NET Core Hosting Bundle if ANCM is missing.
                5. Create/update the app pools, sites and web.config files.
                6. Delete the scheduled task.

  -SitesOnly  Step 5 only.  Re-run by hand to repair or reconfigure the sites,
              e.g. with -SqlConnectionString to point the SQL site elsewhere.

  -Stop       Stop every WindowsProxyServices.* site and app pool and wait for
              their worker processes to exit, so files can be replaced.  Run
              by the MSI when an upgrade removes the old version.

  -Remove     Stop, then delete every WindowsProxyServices.* site and app pool
              and the iis\ folder.  Run by the MSI on uninstall.

  Progress and errors go to C:\Windows\Temp\wps-install.log.  The custom
  actions are Return="ignore", so a non-zero exit never fails the MSI.
#>
param(
    [switch]$Schedule,
    [switch]$SitesOnly,
    [switch]$Stop,
    [switch]$Remove,
    [string]$Version = '',
    [string]$SqlConnectionString = ''
)

$ErrorActionPreference = 'Stop'
$log        = 'C:\Windows\Temp\wps-install.log'
$taskName   = 'WindowsProxyService-SetupIisSites'
$sqlTask    = 'WindowsProxyService-InstallSqlExpress'
$prefix     = 'WindowsProxyServices.'
$root       = $PSScriptRoot
$appcmd     = Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'
# ANCM V2 installs under Program Files, not inetsrv (that was V1).
$ancm       = Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll'
$settingsKey = 'HKLM:\SOFTWARE\WindowsProxyServices\IIS'
$dashboardPort = 8080

function Write-Log([string]$Message) {
    "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') [IisSites] $Message" | Add-Content -Path $log -ErrorAction Ignore
}

# Runs appcmd; returns stdout lines, or $null when appcmd reports an error
# (e.g. object not found, already started).
function Invoke-AppCmd {
    # Windows PowerShell 5.1 turns native stderr into terminating errors under
    # ErrorActionPreference=Stop, so relax it for the appcmd call.
    $ErrorActionPreference = 'Continue'
    $out = & $appcmd @args 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return $out
}

function Get-OurNames([string]$Kind) {
    if (-not (Test-Path $appcmd)) { return @() }
    $names = Invoke-AppCmd list $Kind /text:name
    return @($names | Where-Object { $_ -like "$prefix*" })
}

function Stop-OurSites {
    foreach ($site in Get-OurNames 'site')    { Invoke-AppCmd stop site    "/site.name:$site"    | Out-Null }
    foreach ($pool in Get-OurNames 'apppool') { Invoke-AppCmd stop apppool "/apppool.name:$pool" | Out-Null }

    # appcmd returns before w3wp.exe exits; wait so the binaries are unlocked.
    $deadline = (Get-Date).AddSeconds(90)
    do {
        $workers = @(Get-CimInstance Win32_Process -Filter "Name = 'w3wp.exe'" -ErrorAction Ignore |
                     Where-Object { $_.CommandLine -like "*-ap `"$prefix*" })
        if ($workers.Count -eq 0) { break }
        Start-Sleep -Seconds 2
    } while ((Get-Date) -lt $deadline)
    if ($workers.Count -gt 0) {
        Write-Log "WARNING: $($workers.Count) worker process(es) still running - terminating"
        $workers | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction Ignore }
    }
}

function Wait-InstallerIdle([int]$Minutes = 30) {
    # Global\_MSIExecute exists while any Windows Installer transaction runs.
    $deadline = (Get-Date).AddMinutes($Minutes)
    $mutex = $null
    while ([Threading.Mutex]::TryOpenExisting('Global\_MSIExecute', [ref]$mutex)) {
        $mutex.Dispose()
        if ((Get-Date) -gt $deadline) { throw 'timed out waiting for Windows Installer to become idle' }
        Start-Sleep -Seconds 5
    }
}

function Enable-Iis {
    if ((Test-Path $appcmd) -and (Test-Path (Join-Path $env:SystemRoot 'System32\inetsrv\warmup.dll'))) {
        Write-Log 'IIS and Application Initialization already enabled'
        return
    }
    Write-Log 'Enabling IIS (this may take a few minutes)'
    if (Get-Command Install-WindowsFeature -ErrorAction Ignore) {
        # Windows Server
        $r = Install-WindowsFeature -Name Web-Server, Web-AppInit, Web-Mgmt-Console
        if (-not $r.Success) { throw "Install-WindowsFeature failed (exit code $($r.ExitCode))" }
    }
    else {
        # Windows client
        Enable-WindowsOptionalFeature -Online -All -NoRestart -FeatureName `
            IIS-WebServerRole, IIS-WebServer, IIS-ApplicationInit, IIS-ManagementConsole | Out-Null
    }
    if (-not (Test-Path $appcmd)) { throw 'IIS was enabled but appcmd.exe is missing' }
    Write-Log 'IIS enabled'
}

function Install-HostingBundle {
    if (Test-Path $ancm) {
        Write-Log 'ASP.NET Core Module V2 already installed'
        return
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $meta = Invoke-RestMethod 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/8.0/releases.json'
    $file = $meta.releases[0].'aspnetcore-runtime'.files | Where-Object name -eq 'dotnet-hosting-win.exe' | Select-Object -First 1
    if (-not $file) { throw 'Hosting Bundle download not found in the .NET 8 release metadata' }

    $exe = Join-Path $env:TEMP "dotnet-hosting-$([guid]::NewGuid().ToString('N')).exe"
    try {
        Write-Log "Downloading ASP.NET Core Hosting Bundle $($meta.releases[0].'release-version')"
        (New-Object Net.WebClient).DownloadFile($file.url, $exe)

        # The apps are self-contained, so only the IIS module is needed.
        Wait-InstallerIdle
        $p = Start-Process $exe -ArgumentList '/install /quiet /norestart OPT_NO_RUNTIME=1 OPT_NO_SHAREDFX=1 OPT_NO_X86=1' -Wait -PassThru
        Write-Log "Hosting Bundle installer exited with code $($p.ExitCode)"
        if ($p.ExitCode -notin 0, 3010) { throw "Hosting Bundle install failed (exit code $($p.ExitCode))" }
    }
    finally {
        Remove-Item $exe -Force -ErrorAction Ignore
    }

    # IIS only loads a newly registered module after WAS restarts.
    & net stop was /y | Out-Null
    & net start w3svc | Out-Null
    Write-Log 'IIS restarted to load the ASP.NET Core Module'
}

function Write-WebConfig([string]$Dir, [string]$ProcessPath, [string]$Arguments, [hashtable]$Env) {
    $esc = { param($v) [Security.SecurityElement]::Escape([string]$v) }
    $vars = ($Env.GetEnumerator() | Sort-Object Name | ForEach-Object {
        "          <environmentVariable name=`"$(& $esc $_.Name)`" value=`"$(& $esc $_.Value)`" />"
    }) -join "`r`n"
    $xml = @"
<?xml version="1.0" encoding="utf-8"?>
<!-- Generated by Install-IisSites.ps1 - re-run it with -SitesOnly instead of editing by hand. -->
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <handlers>
        <add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" />
      </handlers>
      <aspNetCore processPath="$(& $esc $ProcessPath)" arguments="$(& $esc $Arguments)" hostingModel="inprocess" stdoutLogEnabled="false">
        <environmentVariables>
$vars
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
  </location>
</configuration>
"@
    New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $Dir 'web.config'), $xml, [Text.UTF8Encoding]::new($false))
}

function Set-Site([string]$Name, [int]$Port, [string]$Exe, [string]$Arguments, [string]$Identity, [hashtable]$Env) {
    $full = "$prefix$Name"
    $dir  = Join-Path $root "iis\$Name"
    Write-WebConfig -Dir $dir -ProcessPath (Join-Path $root $Exe) -Arguments $Arguments -Env $Env

    if (-not (Invoke-AppCmd list apppool $full)) { Invoke-AppCmd add apppool "/name:$full" | Out-Null }
    $r = Invoke-AppCmd set apppool $full '/managedRuntimeVersion:' '/startMode:AlwaysRunning' `
            '/processModel.idleTimeout:00:00:00' "/processModel.identityType:$Identity" `
            '/recycling.periodicRestart.time:00:00:00'
    if ($null -eq $r) { throw "could not configure app pool $full" }

    if (Invoke-AppCmd list site $full) {
        Invoke-AppCmd set site "/site.name:$full" "/bindings:http/*:${Port}:" | Out-Null
        Invoke-AppCmd set vdir "$full/" "/physicalPath:$dir" | Out-Null
    }
    else {
        $r = Invoke-AppCmd add site "/name:$full" "/bindings:http/*:${Port}:" "/physicalPath:$dir"
        if ($null -eq $r) { throw "could not create site $full on port $Port" }
    }
    Invoke-AppCmd set app "$full/" "/applicationPool:$full" '/preloadEnabled:true' | Out-Null
    Invoke-AppCmd set site "/site.name:$full" '/serverAutoStart:true' | Out-Null

    Invoke-AppCmd start apppool "/apppool.name:$full" | Out-Null
    if ($null -eq (Invoke-AppCmd start site "/site.name:$full")) {
        $state = Invoke-AppCmd list site $full /text:state
        if ($state -ne 'Started') { Write-Log "WARNING: site $full did not start - is port $Port already in use?" }
    }
    Write-Log "Site $full ready on port $Port ($Identity)"
}

function Set-Sites {
    if (-not (Test-Path $appcmd)) { throw 'IIS is not installed (appcmd.exe not found)' }
    if (-not (Test-Path $ancm))   { throw 'ASP.NET Core Module V2 is not installed (aspnetcorev2.dll not found)' }

    # Persist settings so later -SitesOnly runs (and the MSI's repair) keep them.
    if (-not (Test-Path $settingsKey)) { New-Item -Path $settingsKey -Force | Out-Null }
    if ($Version)             { Set-ItemProperty $settingsKey -Name Version -Value $Version }
    if ($SqlConnectionString) { Set-ItemProperty $settingsKey -Name SqlConnectionString -Value $SqlConnectionString }
    $settings = Get-ItemProperty $settingsKey -ErrorAction Ignore

    # Worker processes running as ApplicationPoolIdentity are in IIS_IUSRS
    # (S-1-5-32-568); make sure they can read the binaries and web.config files.
    & icacls $root /grant '*S-1-5-32-568:(OI)(CI)RX' /Q | Out-Null
    $ver      = [string]$settings.Version
    $sqlConn  = [string]$settings.SqlConnectionString

    function New-Env([string]$Service, [hashtable]$Extra = @{}) {
        $e = @{ DD_SERVICE = $Service }
        if ($ver) { $e.DD_VERSION = $ver }
        foreach ($k in $Extra.Keys) { $e[$k] = $Extra[$k] }
        return $e
    }

    Set-Site -Name 'Dashboard' -Port $dashboardPort -Exe 'WindowsProxyService.Dashboard.exe' -Arguments '' `
        -Identity 'LocalSystem' -Env (New-Env 'windowsdashboardservice-iis' @{ WPS_HOSTING = 'iis' })

    $services = Get-Content (Join-Path $root 'services.json') -Raw | ConvertFrom-Json
    foreach ($svc in $services | Where-Object { $_.IisPort }) {
        $name = $svc.InstanceName
        if ($svc.ServiceName -eq 'WindowsSqlService') {
            $extra = @{ DD_DBM_PROPAGATION_MODE = 'full' }
            if ($sqlConn) { $extra.WPS_SQL_CONNECTION_STRING = $sqlConn }
            Set-Site -Name $name -Port $svc.IisPort -Exe 'WindowsProxyService.Sql.exe' -Arguments '' `
                -Identity 'LocalSystem' -Env (New-Env 'windowssqlservice-iis' $extra)
        }
        elseif ($svc.ProxyUrl -match '^https?://') {
            Set-Site -Name $name -Port $svc.IisPort -Exe 'WindowsProxyService.exe' -Arguments "--name $name" `
                -Identity 'ApplicationPoolIdentity' -Env (New-Env "windowsproxyservice-$($name.ToLower())-iis")
        }
    }
}

# ── Entry points ──────────────────────────────────────────────────────────────

if ($Stop -or $Remove) {
    try {
        Stop-OurSites
        if ($Remove) {
            foreach ($site in Get-OurNames 'site')    { Invoke-AppCmd delete site    "/site.name:$site"    | Out-Null }
            foreach ($pool in Get-OurNames 'apppool') { Invoke-AppCmd delete apppool "/apppool.name:$pool" | Out-Null }
            Remove-Item (Join-Path $root 'iis') -Recurse -Force -ErrorAction Ignore
            Remove-Item $settingsKey -Recurse -Force -ErrorAction Ignore
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Ignore
            Write-Log 'IIS sites and app pools removed'
        }
        else {
            Write-Log 'IIS sites and app pools stopped'
        }
    }
    catch {
        Write-Log "ERROR stopping/removing IIS sites: $_"
        exit 1
    }
    exit 0
}

if ($Schedule) {
    Write-Log 'CA started - scheduling IIS site setup task'
    try {
        if ($Version) {
            if (-not (Test-Path $settingsKey)) { New-Item -Path $settingsKey -Force | Out-Null }
            Set-ItemProperty $settingsKey -Name Version -Value $Version
        }
        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $action   = New-ScheduledTaskAction -Execute $powershell `
                        -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$PSCommandPath`""
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                        -ExecutionTimeLimit (New-TimeSpan -Hours 2)
        Register-ScheduledTask -TaskName $taskName -Action $action -Settings $settings `
            -User 'NT AUTHORITY\SYSTEM' -RunLevel Highest -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        Write-Log "Scheduled task '$taskName' started - IIS sites are set up after the MSI completes"
    }
    catch {
        Write-Log "ERROR scheduling IIS site setup: $_"
        exit 1
    }
    exit 0
}

$exitCode = 0
try {
    if (-not $SitesOnly) {
        # Both tasks are started from inside the MSI, so wait for it to finish
        # first — by then the SQL Express task (if any) is registered.  SQL
        # Server setup fails its rules check while other servicing is in
        # progress, so let a pending SQL Express install finish before
        # enabling IIS.
        Wait-InstallerIdle
        $deadline = (Get-Date).AddMinutes(60)
        while ((Get-ScheduledTask -TaskName $sqlTask -ErrorAction Ignore).State -eq 'Running') {
            if ((Get-Date) -gt $deadline) { throw 'timed out waiting for the SQL Express install task' }
            Start-Sleep -Seconds 15
        }
        Enable-Iis
        Install-HostingBundle
    }
    Set-Sites
    Write-Log "IIS sites ready - dashboard at http://localhost:$dashboardPort"
}
catch {
    Write-Log "ERROR setting up IIS sites: $_"
    $exitCode = 1
}

if (-not $SitesOnly) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Ignore }
exit $exitCode
