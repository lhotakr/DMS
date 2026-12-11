# Windows PowerShell 5.1+, no Git required. Base: 8253c462.
[CmdletBinding()]
param(
    [string]$Root = 'C:\Users\rlhotak\DevelopmentEnv\DMS',
    [switch]$CheckOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$base = (Resolve-Path -LiteralPath $Root).ProviderPath
if (-not (Test-Path -LiteralPath (Join-Path $base 'DMS\src\DMS.Scheduler\DMS.Scheduler.csproj') -PathType Leaf)) {
    throw 'Root must be the repository folder containing DMS\src\DMS.Scheduler.'
}
$utf8 = [System.Text.UTF8Encoding]::new($false, $true)
$plans = @{}
function Read-Source([string]$Rel) {
    $path = Join-Path $base $Rel
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing source: $path" }
    $bytes = [IO.File]::ReadAllBytes($path)
    $bom = ($bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191)
    $offset = if ($bom) { 3 } else { 0 }
    $raw = $utf8.GetString($bytes, $offset, $bytes.Length - $offset)
    $entry = [pscustomobject]@{ Path=$path; Text=$raw.Replace("`r`n","`n"); Original=$raw.Replace("`r`n","`n"); Bytes=$bytes; Bom=$bom; CRLF=$raw.Contains("`r`n") }
    $plans[$Rel] = $entry
    return $entry
}
function Edit-Exact($Entry, [string]$Old, [string]$New, [int]$Count=1) {
    $old = $Old.Replace("`r`n","`n"); $new = $New.Replace("`r`n","`n")
    $hits = [regex]::Matches($Entry.Text,[regex]::Escape($old)).Count
    if ($hits -ne $Count) { throw "Unexpected source ($hits/$Count matches) in $($Entry.Path): $old. No files written." }
    $Entry.Text = $Entry.Text.Replace($old,$new)
}
$framework = @'
<TargetFramework>net9.0</TargetFramework>
    <TargetFramework Condition="'$(DmsServerBuild)' == 'true'">net10.0</TargetFramework>
'@
$framework = $framework.TrimEnd()
$scheduler = Read-Source 'DMS\src\DMS.Scheduler\DMS.Scheduler.csproj'
$smoke = Read-Source 'DMS\tests\DMS.Scheduler.SmokeTests\DMS.Scheduler.SmokeTests.csproj'
foreach ($entry in @($scheduler,$smoke)) {
    Edit-Exact $entry '<TargetFramework>net10.0</TargetFramework>' $framework
}
$desktop = Read-Source 'DMS\src\DMS.Desktop\DMS.Desktop.csproj'
Edit-Exact $desktop 'Include="Microsoft.Extensions.DependencyInjection" Version="11.0.1"' 'Include="Microsoft.Extensions.DependencyInjection" Version="10.0.15"'
Edit-Exact $desktop 'Include="Microsoft.Extensions.Hosting" Version="10.0.11"' 'Include="Microsoft.Extensions.Hosting" Version="10.0.15"'
$mes = Read-Source 'DMS\src\DMS.Integration.Mes\DMS.Integration.Mes.csproj'
Edit-Exact $mes 'Include="Microsoft.Data.SqlClient" Version="8.0.0"' 'Include="Microsoft.Data.SqlClient" Version="7.1.2"'
$publish = Read-Source 'Publish-DMS-Scheduler-NET10.ps1'
Edit-Exact $publish "'-f' 'net10.0'" "'-f' 'net10.0' '-p:DmsServerBuild=true'"
# Older server publishing entry point must not accidentally package net9.0.
$legacy = Read-Source 'DMS\src\DMS.Scheduler\Publish-Scheduler-Server2016.ps1'
$legacyOld = @'
# Requires PowerShell 5.1+ on the developer computer and .NET 9 SDK.
'@
Edit-Exact $legacy $legacyOld '# Requires PowerShell 5.1+ and .NET 10 SDK.'
Edit-Exact $legacy "'-c' 'Release' '-r' 'win-x64'" "'-c' 'Release' '-f' 'net10.0' '-p:DmsServerBuild=true' '-r' 'win-x64' '-p:TargetLatestRuntimePatch=true'"
Edit-Exact $legacy "-match '^(9|1[0-9])\.'" "-match '^1[0-9]\.'"
Edit-Exact $legacy 'No .NET 9-or-newer SDK detected.' 'No .NET 10-or-newer SDK detected.'
$legacyAnchor = "    `$manifest = Join-Path `$out 'SHA256_manifest.txt'"
$legacyVerification = @'
    $config = Get-Content -LiteralPath (Join-Path $publish 'DMS.Scheduler.runtimeconfig.json') -Raw | ConvertFrom-Json
    $runtime = @($config.runtimeOptions.includedFrameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' })
    if ($config.runtimeOptions.tfm -ne 'net10.0' -or $runtime.Count -ne 1 -or $runtime[0].version -notmatch '^10\.0\.\d+$' -or ([version]$runtime[0].version) -lt [version]'10.0.15') {
        throw 'Expected embedded .NET 10 runtime at version 10.0.15 or newer.'
    }

'@
Edit-Exact $legacy $legacyAnchor ($legacyVerification + "`n" + $legacyAnchor)
# JOB10 must never pick the newest server net10 executable for local net9 runs.
$job = Read-Source 'DMS\src\DMS.Desktop\Views\Scheduling\Job10SchedulerView.xaml.cs'
Edit-Exact $job 'if (File.Exists(localExe))' 'if (IsLocalNet9Scheduler(localExe))'
$oldFilter = @'
                        .Where(
                            path =>
                                File.Exists(
                                    Path.Combine(
                                        Path.GetDirectoryName(path)
                                        ?? string.Empty,
                                        "DMS.Scheduler.runtimeconfig.json")))
'@
Edit-Exact $job $oldFilter '                        .Where(IsLocalNet9Scheduler)' 2
$oldFallback = @'
        var localRuntimeConfig =
            Path.Combine(
                AppContext.BaseDirectory,
                "DMS.Scheduler.runtimeconfig.json");

        if (File.Exists(localDll)
            && File.Exists(localRuntimeConfig))
'@
Edit-Exact $job $oldFallback '        if (IsLocalNet9Scheduler(localDll))'
Edit-Exact $job 'run --project \"{schedulerProject}\" --no-launch-profile -- {arguments}' 'run --project \"{schedulerProject}\" --no-launch-profile -p:DmsServerBuild=false -- {arguments}'
$helper = @'
    // Keep local execution independent of the published .NET 10 service.
    private static bool IsLocalNet9Scheduler(string path)
    {
        if (!File.Exists(path)) return false;
        var config = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty,
            "DMS.Scheduler.runtimeconfig.json");
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(config));
            return json.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString()
                == "net9.0";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static ProcessStartInfo CreateRedirectedStartInfo(
'@
Edit-Exact $job '    private static ProcessStartInfo CreateRedirectedStartInfo(' $helper.TrimEnd()
# Validate all planned project XML before writing anything.
foreach ($rel in $plans.Keys) {
    if ($rel.EndsWith('.csproj')) { $null = [xml]($plans[$rel].Text) }
    Write-Host "CHECK OK: $rel"
}
if ($CheckOnly) { Write-Host 'CHECK ONLY OK - no files modified.' -ForegroundColor Green; return }
$backup = Join-Path ([IO.Path]::GetTempPath()) ('DMS_DualBuild_Backup_' + [guid]::NewGuid().ToString('N'))
$written = New-Object 'System.Collections.Generic.List[string]'
try {
    foreach ($rel in $plans.Keys) {
        $entry = $plans[$rel]
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($entry.Path)) -ne [Convert]::ToBase64String($entry.Bytes)) { throw "Source changed during preflight: $rel" }
        $copy = Join-Path $backup $rel
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($copy))
        [IO.File]::WriteAllBytes($copy,$entry.Bytes)
    }
    foreach ($rel in $plans.Keys) {
        $entry = $plans[$rel]
        $text = $entry.Text
        if ($entry.CRLF) { $text = $text.Replace("`n","`r`n") }
        $encoding = [System.Text.UTF8Encoding]::new([bool]$entry.Bom)
        $written.Add($rel)
        [IO.File]::WriteAllText($entry.Path,$text,$encoding)
        Write-Host "PATCHED: $rel"
    }
} catch {
    foreach ($rel in $written) { [IO.File]::Copy((Join-Path $backup $rel),$plans[$rel].Path,$true) }
    throw
}
Write-Host "PATCH OK. Backup: $backup" -ForegroundColor Green
