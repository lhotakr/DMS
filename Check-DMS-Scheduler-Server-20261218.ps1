# DMS Scheduler read-only deployment checks.
# Run on Windows Server or on the working PC for comparison.
# Does not change services, AD, SQL configuration, jobs or shared state.
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_.-]+$')][string]$ServiceName = 'DMS.Scheduler',
    [string]$SettingsPath = '',
    [string]$OutputPath = '',
    [switch]$RunConsoleProbe
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$lines = New-Object 'System.Collections.Generic.List[string]'
function Emit([string]$Message) {
    $lines.Add($Message)
    Write-Host $Message
}
function Read-Property($Object, [string]$Name, $Default = $null) {
    if ($null -eq $Object) { return $Default }
    $entry = $Object.PSObject.Properties[$Name]
    if ($null -eq $entry -or $null -eq $entry.Value) { return $Default }
    return $entry.Value
}
function Show-File([string]$Label, [string]$Path) {
    try {
        $fs = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        $fs.Dispose()
        Emit "$Label READ_OK $Path"
    } catch { Emit "$Label READ_FAILED $Path : $($_.Exception.Message)" }
}
function Show-Log([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return }
    Emit "LOG $Path (relevant tail; shared log can contain several hosts)"
    try {
        $records = @(Get-Content -LiteralPath $Path -Tail 4000 |
            Where-Object { $_ -match 'SQL_PREFLIGHT_|SSPI context|SCHEDULER_(ACTIVE|STANDBY|START|STOP|STARTUP_FAILED)|JOB_DEFERRED.*WINDOWS_AUTH' } |
            Select-Object -Last 35)
        foreach ($record in $records) { Emit ([string]$record) }
    } catch { Emit "LOG_READ_FAILED $($_.Exception.Message)" }
}
try {
    Emit "DMS_SERVER_CHECK $(Get-Date -Format o)"
    Emit "Host=$env:COMPUTERNAME CurrentShellAccount=$([Security.Principal.WindowsIdentity]::GetCurrent().Name)"
    Emit 'File, DNS and console tests run as the CURRENT SHELL ACCOUNT, not the service. Service log SQL_PREFLIGHT lines identify the actual account.'
    try {
        $os = Get-CimInstance Win32_OperatingSystem
        Emit "OS=$($os.Caption) Version=$($os.Version)"
    } catch { Emit "OS_QUERY_FAILED $($_.Exception.Message)" }
    $service = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
    $exe = ''
    if ($null -ne $service) {
        Emit "SERVICE Name=$($service.Name) State=$($service.State) StartMode=$($service.StartMode) StartName=$($service.StartName) ProcessId=$($service.ProcessId)"
        $image = [string]$service.PathName
        if ($image -match '^\s*"([^"]+\.exe)"') { $exe = $Matches[1] }
        elseif ($image -match '^\s*([^"]+?\.exe)(?:\s|$)') { $exe = $Matches[1].Trim() }
        $exe = [Environment]::ExpandEnvironmentVariables($exe)
        if ($exe) {
            Emit "SERVICE_EXE=$exe Exists=$(Test-Path -LiteralPath $exe -PathType Leaf)"
            if (Test-Path -LiteralPath $exe -PathType Leaf) {
                $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
                Emit "ProductVersion=$($version.ProductVersion)"
            }
        }
        if ([string]::IsNullOrWhiteSpace($SettingsPath) -and $image -match '(?i)(?:^|\s)--settings\s+(?:"([^"]+)"|([^\s"]+))') {
            $SettingsPath = if ($Matches.ContainsKey(1)) { $Matches[1] } else { $Matches[2] }
        }
    } else { Emit "SERVICE_NOT_FOUND $ServiceName" }
    if ([string]::IsNullOrWhiteSpace($SettingsPath)) {
        $SettingsPath = Join-Path $env:ProgramData 'DMS\Scheduler\scheduler-settings.json'
    }
    $SettingsPath = [Environment]::ExpandEnvironmentVariables($SettingsPath)
    Emit "SERVICE_SETTINGS=$SettingsPath"
    Show-File 'SETTINGS' $SettingsPath
    if (-not (Test-Path -LiteralPath $SettingsPath -PathType Leaf)) {
        throw 'Machine-level scheduler-settings.json is missing. Do not copy a Z: or user-profile config blindly; ask IT for the real shared UNC DataRoot.'
    }

    $config = Get-Content -LiteralPath $SettingsPath -Raw | ConvertFrom-Json
    $dataRoot = [Environment]::ExpandEnvironmentVariables([string](Read-Property $config 'DataRoot' ''))
    $environmentName = [string](Read-Property $config 'EnvironmentName' 'DEV')
    Emit "Environment=$environmentName DataRoot=$dataRoot"
    if (-not $dataRoot -or -not [IO.Path]::IsPathRooted($dataRoot)) { throw 'DataRoot is missing or not an absolute path.' }
    if ($dataRoot -notmatch '^\\\\') { Emit 'NOTE: DataRoot is not UNC. Confirm that this is a real local volume, NOT a user mapped drive, and both machines address the same shared scheduler directory.' }
    Emit "DataRootExistsAsShell=$(Test-Path -LiteralPath $dataRoot -PathType Container)"
    $schedulerRoot = Join-Path $dataRoot 'Scheduler'
    $mes = Join-Path $dataRoot 'Config\mes-database-settings.json'
    if (-not (Test-Path -LiteralPath $mes -PathType Leaf)) { $mes = Join-Path $dataRoot 'Config\mes-database-settings' }
    Show-File 'MESSET' $mes
    Show-File 'JOBS' (Join-Path $schedulerRoot 'jobs.json')
    Show-File 'TEMPLATES' (Join-Path $schedulerRoot 'report-templates.json')

    if (Test-Path -LiteralPath $mes -PathType Leaf) {
        try {
            $sql = Get-Content -LiteralPath $mes -Raw | ConvertFrom-Json
            $target = [string](Read-Property $sql 'Server' 'CZE-SQL01')
            $db = [string](Read-Property $sql 'Database' 'FastecCZE')
            $schema = [string](Read-Property $sql 'ReportingSchema' 'ana')
            Emit "SQL_TARGET=$target Database=$db Schema=$schema Authentication=WindowsIntegrated (forced by DMS source)"
            $serverTarget = $target -replace '^(?i:tcp:|np:|lpc:)', ''
            $sqlHost = ($serverTarget -split '[\\,]', 2)[0]
            if ($sqlHost -and $sqlHost -notin @('.', '(local)', 'localhost')) {
                try {
                    $dns = @(Resolve-DnsName -Name $sqlHost -ErrorAction Stop)
                    foreach ($d in $dns) {
                        $dnsName = Read-Property $d 'NameHost' ''
                        $ip = Read-Property $d 'IPAddress' ''
                        if ($dnsName -or $ip) { Emit "DNS Name=$($d.Name) Canonical=$dnsName Address=$ip" }
                    }
                } catch { Emit "DNS_FAILED $($_.Exception.Message)" }
                if ($serverTarget -match ',([0-9]+)$') {
                    $port = [int]$Matches[1]
                    try {
                        $test = Test-NetConnection -ComputerName $sqlHost -Port $port -WarningAction SilentlyContinue
                        Emit "TCP Host=$sqlHost Port=$port Success=$($test.TcpTestSucceeded)"
                    } catch { Emit "TCP_TEST_FAILED $($_.Exception.Message)" }
                } else { Emit 'No explicit SQL TCP port in MESSET: ask DBA for actual instance TCP port; do not assume 1433.' }
            }
        } catch { Emit "MESSET_PARSE_OR_TARGET_CHECK_FAILED $($_.Exception.Message)" }
    }

    $statusPath = Join-Path $schedulerRoot 'scheduler-status-v1.json'
    if (Test-Path -LiteralPath $statusPath -PathType Leaf) {
        try {
            $status = Get-Content -LiteralPath $statusPath -Raw | ConvertFrom-Json
            foreach ($name in @('Host','Mode','State','Account','HeartbeatUtc','Queued','Running','Error')) {
                Emit "SHARED_STATUS $name=$(Read-Property $status $name '')"
            }
        } catch { Emit "STATUS_READ_FAILED $($_.Exception.Message)" }
    } else { Emit "SHARED_STATUS_NOT_AVAILABLE $statusPath" }
    Show-Log (Join-Path $schedulerRoot 'scheduler.log')
    Show-Log (Join-Path $env:ProgramData 'DMS\Scheduler\startup-errors.log')
    $fallback = [string](Read-Property $config 'LocalFallbackRoot' '')
    if ($fallback) { Show-Log (Join-Path ([Environment]::ExpandEnvironmentVariables($fallback)) 'scheduler-fallback.log') }

    if ($RunConsoleProbe) {
        if (-not $exe -or -not (Test-Path -LiteralPath $exe -PathType Leaf)) {
            Emit 'CONSOLE_PROBE_SKIPPED No installed executable found.'
        } else {
            Emit 'CONSOLE_PROBE_START under the current shell user, not the Windows service; no delivery.'
            $oldPreference = $ErrorActionPreference
            try {
                $ErrorActionPreference = 'Continue'
                & $exe console --data-root $dataRoot diag 2>&1 | ForEach-Object { Emit ([string]$_) }
                Emit "CONSOLE_PROBE_EXIT=$LASTEXITCODE"
            } finally { $ErrorActionPreference = $oldPreference }
        }
    }
    Emit 'DONE. Compare SQL_PREFLIGHT Account, Login and AuthScheme on the server and PC. Share this output only with the DMS/IT team.'
} catch { Emit "CHECK_FAILED $($_.Exception.Message)" }
finally {
    if (-not $OutputPath) { $OutputPath = Join-Path $env:TEMP ('DMS-Scheduler-Check-' + $env:COMPUTERNAME + '-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.txt') }
    $lines | Set-Content -LiteralPath $OutputPath -Encoding UTF8
    Write-Host "Diagnostic file: $OutputPath"
}
