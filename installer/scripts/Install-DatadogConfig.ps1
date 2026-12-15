<#
  Install-DatadogConfig.ps1 — writes Datadog Agent integration configs for this product's Windows services, IIS sites and SQL Server Express, writes the host's default APM settings, and gives the Agent's account the SQL Server permissions Database Monitoring needs.

  Files written (each only when the file doesn't exist yet, or was written by an earlier version of this script and not edited since; a file you created or edited is never changed):
    %ProgramData%\Datadog\application_monitoring.yaml                 APM defaults (DBM propagation, logs injection, runtime metrics) for every traced process on the host
    %ProgramData%\Datadog\conf.d\windows_service.d\conf.yaml   our Windows services
    %ProgramData%\Datadog\conf.d\iis.d\conf.yaml               our IIS sites and app pools (only with the IIS sites feature)
    %ProgramData%\Datadog\conf.d\sqlserver.d\conf.yaml         SQLEXPRESS with DBM, Windows authentication

  Modes:
    (default)  Run by the MSI's DatadogConfigCA (deferred, as SYSTEM). Writes the configs; when SQLEXPRESS is already installed, also does the SQL step below.
    -SqlOnly   Run by Install-SqlExpress.ps1 once it has installed SQL Express: the SQL step only.
    -Remove    Run by the MSI's RemoveDatadogConfigCA on uninstall. Deletes the files this script created, unless they were edited since.

  SQL step: writes sqlserver.d\conf.yaml (picking the newest installed OLE DB provider), creates and starts the datadog Extended Events session that deadlock collection reads, and, when the Datadog Agent is installed, creates a Windows login for the Agent's service account (normally ddagentuser) with CONNECT ANY DATABASE, VIEW SERVER STATE and VIEW ANY DEFINITION. If the Agent is installed later, run this script again as Administrator to grant the login.

  The Agent only reads conf.d at startup, so it is restarted when a file is added or removed and the Agent is running. Tracers read application_monitoring.yaml when a process starts; the MSI runs this script before it starts the Windows services, and the IIS sites are created after the MSI finishes, so both pick it up on a fresh install.

  Files created are recorded with their SHA-256 under HKLM:\SOFTWARE\WindowsProxyServices\DatadogConfig, which is how -Remove tells our unedited files from the user's. Logs to C:\Windows\Temp\wps-install.log with the [DatadogConf] tag. The custom actions are Return="ignore", so failures never fail the MSI.
#>
param([switch]$SqlOnly, [switch]$Remove)

$ErrorActionPreference = 'Stop'
$log         = 'C:\Windows\Temp\wps-install.log'
$settingsKey = 'HKLM:\SOFTWARE\WindowsProxyServices\DatadogConfig'
$ddRoot      = Join-Path $env:ProgramData 'Datadog'
$confRoot    = Join-Path $ddRoot 'conf.d'
$sqlInstance = 'localhost\SQLEXPRESS'
$sqlService  = 'MSSQL$SQLEXPRESS'
$agentName   = 'datadogagent'
# Install-IisSites.ps1 is installed only with the IIS sites feature.
$withIis     = Test-Path (Join-Path $PSScriptRoot 'Install-IisSites.ps1')

function Write-Log([string]$Message) {
    "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') [DatadogConf] $Message" | Add-Content -Path $log -ErrorAction Ignore
}

$header = @'
# Written by the Windows Proxy Services installer, which removes it on uninstall unless it has been edited.
# See https://github.com/kyletaylored/WindowsProxyServices#datadog-integrations

'@

# ── Config files ──────────────────────────────────────────────────────────────

function Get-Sha256([string]$Path) { (Get-FileHash -Path $Path -Algorithm SHA256).Hash }

# Writes $Path and records its hash for -Remove. An existing file is left alone unless an earlier run of this script wrote it and it is unedited since (its hash still matches), so upgrades can fix our own configs without touching the user's. Returns $true when it wrote the file.
function Write-DatadogFile([string]$Path, [string]$Body) {
    $path = $Path
    $text = $header + $Body
    if (Test-Path $path) {
        $recorded = (Get-ItemProperty $settingsKey -Name $path -ErrorAction Ignore).$path
        if (-not $recorded -or (Get-Sha256 $path) -ne $recorded) {
            Write-Log "$path already exists - left unchanged"
            return $false
        }
        if ([IO.File]::ReadAllText($path) -eq $text) {
            Write-Log "$path is up to date"
            return $false
        }
        Write-Log "Updating $path, written by an earlier version and not edited since"
    }
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($false))

    if (-not (Test-Path $settingsKey)) { New-Item -Path $settingsKey -Force | Out-Null }
    Set-ItemProperty $settingsKey -Name $path -Value (Get-Sha256 $path)
    Write-Log "Wrote $path"
    return $true
}

# Writes conf.d\<Integration>.d\conf.yaml unless it exists. Returns $true when it wrote the file.
function Write-Conf([string]$Integration, [string]$Body) {
    return Write-DatadogFile (Join-Path $confRoot "$Integration.d\conf.yaml") $Body
}

# Host-wide defaults for Datadog tracers (Single Step Instrumentation and manually installed tracers alike). Environment variables set on a service or app pool still override these.
function Write-ApmDefaults {
    Write-DatadogFile (Join-Path $ddRoot 'application_monitoring.yaml') @'
apm_configuration_default:
  # Propagates trace context into SQL queries.
  DD_DBM_PROPAGATION_MODE: full
  DD_LOGS_INJECTION: true            # trace/span IDs into structured logs
  DD_RUNTIME_METRICS_ENABLED: true   # .NET CLR metrics - GC, threads, heap
'@ | Out-Null
}

function Write-ServiceConfs {
    # Service name patterns are case-insensitive prefixes; ^...$ makes an exact match.
    $changed = Write-Conf 'windows_service' @'
init_config:

instances:
  - services:
      - ^WindowsProxyService\.
      - ^WindowsDashboardService$
      - ^WindowsSqlService$
    disable_legacy_service_tag: true
'@

    if ($withIis) {
        $changed = (Write-Conf 'iis' @'
init_config:

instances:
  - sites:
      include:
        - ^WindowsProxyServices\.
    app_pools:
      include:
        - ^WindowsProxyServices\.
'@) -or $changed
    }
    return $changed
}

# ── SQL Server ────────────────────────────────────────────────────────────────

# Newest OLE DB provider for SQL Server on this machine; SQLOLEDB ships with Windows.
function Get-OleDbProvider {
    foreach ($p in 'MSOLEDBSQL19', 'MSOLEDBSQL') {
        if (Test-Path "Registry::HKEY_CLASSES_ROOT\$p\CLSID") { return $p }
    }
    return 'SQLOLEDB'
}

function Write-SqlConf {
    $provider = Get-OleDbProvider
    # MSOLEDBSQL19 encrypts by default, and SQL Express only has a self-signed certificate.
    # The ADO keyword has spaces; the ODBC-style TrustServerCertificate=yes is ignored by this provider (https://docs.datadoghq.com/database_monitoring/setup_sql_server/troubleshooting/#certificate-verify-fail).
    $trust = if ($provider -eq 'MSOLEDBSQL19') { "`n    connection_string: 'Trust Server Certificate=True;'" } else { '' }
    # No username or password: the check connects with Windows authentication as the Agent's service account.
    # port 0: without it the check appends ",1433" to host and connects over TCP, but SQL Express has TCP off by default (or on a dynamic port). With port 0 the driver finds the instance by name, over shared memory locally, like WindowsSqlService does.
    return Write-Conf 'sqlserver' @"
init_config:

instances:
  - host: '$sqlInstance'
    # Connect by instance name, not TCP port 1433; see the README.
    port: 0
    connector: adodbapi
    adoprovider: $provider$trust
    dbm: true
    database_autodiscovery: true
    # System databases add per-database metrics and schemas nobody looks at.
    autodiscovery_exclude:
      - ^(master|model|msdb|tempdb)$
    # Both off by default; they use the VIEW SERVER STATE and VIEW ANY DEFINITION grants below, and deadlocks read the datadog Extended Events session this script creates. Agent 7.70 renamed them collect_deadlocks and collect_schemas but still reads these names, which older Agents also understand.
    deadlocks_collection:
      enabled: true
    schemas_collection:
      enabled: true
"@
}

# The account the Agent service runs as, as DOMAIN\user, or $null when the Agent isn't installed.
function Get-AgentAccount {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$agentName'" -ErrorAction Ignore
    if (-not $svc -or -not $svc.StartName) { return $null }
    $name = $svc.StartName
    if ($name -eq 'LocalSystem') { return 'NT AUTHORITY\SYSTEM' }
    if ($name.StartsWith('.\')) { return "$env:COMPUTERNAME\$($name.Substring(2))" }
    return $name
}

# Runs T-SQL on SQLEXPRESS as the current account (SYSTEM under the MSI, sysadmin via Grant-SqlSystemAccess.ps1) and returns the first column of the first row.
function Invoke-Sql([string]$Sql, [hashtable]$Params = @{}) {
    # Same wait as Grant-SqlSystemAccess.ps1: setup can return before the service accepts connections.
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Service $sqlService -ErrorAction Ignore).Status -ne 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 3 }

    Add-Type -AssemblyName System.Data
    $conn = New-Object System.Data.SqlClient.SqlConnection("Server=$sqlInstance;Integrated Security=true;TrustServerCertificate=true;Connection Timeout=15")
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand()
        foreach ($k in $Params.Keys) { $cmd.Parameters.AddWithValue($k, $Params[$k]) | Out-Null }
        $cmd.CommandText = $Sql
        return $cmd.ExecuteScalar()
    }
    finally { $conn.Dispose() }
}

# Extended Events session the deadlock collection reads (https://docs.datadoghq.com/database_monitoring/guide/sql_deadlock/). Without it the Agent falls back to the system_health session. Recorded in the registry when this script creates it, so -Remove only drops a session it made.
function Enable-DeadlockSession {
    $created = Invoke-Sql @'
DECLARE @created int = 0;
IF NOT EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'datadog')
BEGIN
    EXEC (N'CREATE EVENT SESSION datadog ON SERVER
        ADD EVENT sqlserver.xml_deadlock_report
        ADD TARGET package0.ring_buffer (SET MAX_MEMORY = 1024)
        WITH (MAX_MEMORY = 1024 KB, EVENT_RETENTION_MODE = ALLOW_SINGLE_EVENT_LOSS, MAX_DISPATCH_LATENCY = 30 SECONDS, MEMORY_PARTITION_MODE = PER_NODE, STARTUP_STATE = ON)');
    SET @created = 1;
END
IF NOT EXISTS (SELECT 1 FROM sys.dm_xe_sessions WHERE name = N'datadog')
    EXEC (N'ALTER EVENT SESSION datadog ON SERVER STATE = START');
SELECT @created;
'@
    if ($created -eq 1) {
        if (-not (Test-Path $settingsKey)) { New-Item -Path $settingsKey -Force | Out-Null }
        Set-ItemProperty $settingsKey -Name 'DeadlockSession' -Value 1
        Write-Log "Created and started the datadog Extended Events session for deadlock collection on $sqlInstance"
    }
    else { Write-Log "The datadog Extended Events session already exists on $sqlInstance - left as is, and running" }
}

function Grant-AgentSqlLogin {
    $account = Get-AgentAccount
    if (-not $account) {
        Write-Log 'Datadog Agent not installed - skipping SQL login. After installing the Agent, run this script again as Administrator to grant it.'
        return
    }
    # QUOTENAME keeps the account name a single identifier inside the dynamic SQL.
    Invoke-Sql -Params @{ '@login' = $account } @'
DECLARE @q nvarchar(300) = QUOTENAME(@login);
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = @login)
    EXEC (N'CREATE LOGIN ' + @q + N' FROM WINDOWS');
EXEC (N'GRANT CONNECT ANY DATABASE TO ' + @q);
EXEC (N'GRANT VIEW SERVER STATE TO ' + @q);
EXEC (N'GRANT VIEW ANY DEFINITION TO ' + @q);
'@ | Out-Null
    Write-Log "Granted $account the Database Monitoring permissions on $sqlInstance"
}

function Invoke-SqlStep {
    if (-not (Get-Service $sqlService -ErrorAction Ignore)) {
        Write-Log 'SQLEXPRESS not installed yet - the SQL Server config is written after SQL Express installs'
        return $false
    }
    $changed = Write-SqlConf
    try { Grant-AgentSqlLogin } catch { Write-Log "ERROR granting the Agent's SQL login: $_" }
    try { Enable-DeadlockSession } catch { Write-Log "ERROR creating the deadlock Extended Events session: $_" }
    return $changed
}

# ── Agent ─────────────────────────────────────────────────────────────────────

function Restart-AgentIfRunning {
    $svc = Get-Service $agentName -ErrorAction Ignore
    if ($svc -and $svc.Status -eq 'Running') {
        Restart-Service $agentName -Force
        Write-Log 'Restarted the Datadog Agent so it loads the integration configs'
    }
}

# ── Entry points ──────────────────────────────────────────────────────────────

try {
    if ($Remove) {
        $removed = $false
        $created = Get-ItemProperty $settingsKey -ErrorAction Ignore
        if ($created) {
            foreach ($prop in $created.PSObject.Properties | Where-Object { $_.Name -like '*.yaml' }) {
                $path = $prop.Name
                if (-not (Test-Path $path)) { continue }
                if ((Get-Sha256 $path) -eq $prop.Value) {
                    Remove-Item $path -Force
                    $removed = $true
                    Write-Log "Removed $path"
                }
                else {
                    Write-Log "$path was edited after install - left in place"
                }
            }
        }
        if ($created.DeadlockSession -eq 1 -and (Get-Service $sqlService -ErrorAction Ignore).Status -eq 'Running') {
            try {
                Invoke-Sql "IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'datadog') DROP EVENT SESSION datadog ON SERVER" | Out-Null
                Write-Log 'Dropped the datadog Extended Events session'
            }
            catch { Write-Log "ERROR dropping the datadog Extended Events session: $_" }
        }
        Remove-Item $settingsKey -Recurse -Force -ErrorAction Ignore
        if ($removed) { Restart-AgentIfRunning }
        exit 0
    }

    Write-Log $(if ($SqlOnly) { 'Configuring the SQL Server integration' } else { 'Writing Datadog integration configs' })
    $changed = $false
    if (-not $SqlOnly) {
        Write-ApmDefaults
        $changed = Write-ServiceConfs
    }
    $changed = (Invoke-SqlStep) -or $changed
    if ($changed) { Restart-AgentIfRunning }
    exit 0
}
catch {
    Write-Log "ERROR: $_"
    exit 1
}
