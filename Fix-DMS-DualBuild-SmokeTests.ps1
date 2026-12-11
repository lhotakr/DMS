# Windows PowerShell 5.1+. Base: 9ff5c5e25f024c6ca92f5c64d1db2f811bb1a33f
[CmdletBinding()]
param(
    [string]$Root = 'C:\Users\rlhotak\DevelopmentEnv\DMS',
    [switch]$CheckOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$rootPath = (Resolve-Path -LiteralPath $Root).ProviderPath
$plans = @()
function Plan-Edit([string]$Relative, [string]$Old, [string]$New) {
    $path = Join-Path $rootPath $Relative
    $bytes = [IO.File]::ReadAllBytes($path)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191
    $offset = if ($bom) { 3 } else { 0 }
    $encoding = [Text.UTF8Encoding]::new($bom, $true)
    $source = $encoding.GetString($bytes, $offset, $bytes.Length - $offset)
    if ($source.Contains("`r`n")) { $New = $New.Replace("`n", "`r`n") }
    if ($source.Contains($New)) { Write-Host "Already patched: $Relative"; return }
    if ([regex]::Matches($source, [regex]::Escape($Old)).Count -ne 1) {
        throw "Unexpected source in $Relative. No changes applied."
    }
    [pscustomobject]@{ Path=$path; Relative=$Relative; Bytes=$bytes; Text=$source.Replace($Old,$New); Encoding=$encoding }
}
$framework = @'
<TargetFramework>net9.0</TargetFramework>
    <TargetFramework Condition="'$(DmsServerBuild)' == 'true'">net10.0</TargetFramework>
'@
$framework = $framework.TrimEnd().Replace("`r`n","`n")
$plans += @(Plan-Edit 'DMS\tests\DMS.Scheduler.SmokeTests\DMS.Scheduler.SmokeTests.csproj' '<TargetFramework>net10.0</TargetFramework>' $framework)
$plans += @(Plan-Edit 'Publish-DMS-Scheduler-NET10.ps1' "'-f' 'net10.0'" "'-f' 'net10.0' '-p:DmsServerBuild=true'")
$plans = @($plans | Where-Object { $null -ne $_ })
foreach ($plan in $plans) { Write-Host "Ready: $($plan.Relative)" }
if ($CheckOnly) { Write-Host 'CHECK OK - no files changed.'; return }
if ($plans.Count -eq 0) { Write-Host 'Nothing to change.'; return }
$backup = Join-Path $rootPath ('_DMS_PatchBackups\DualBuildSmoke_' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '_' + [guid]::NewGuid().ToString('N').Substring(0,8))
foreach ($plan in $plans) {
    $dest = Join-Path $backup $plan.Relative
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dest))
    [IO.File]::WriteAllBytes($dest,$plan.Bytes)
}
try {
    foreach ($plan in $plans) { [IO.File]::WriteAllText($plan.Path,$plan.Text,$plan.Encoding) }
} catch {
    foreach ($plan in $plans) { [IO.File]::WriteAllBytes($plan.Path,$plan.Bytes) }
    throw
}
Write-Host "PATCH OK. Backup: $backup"
