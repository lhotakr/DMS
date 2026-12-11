# Requires PowerShell 5.1+ on the developer computer and a current .NET 10 SDK (or newer).
# Publishes DMS.Scheduler as a self-contained win-x64 application.
# Does not modify DMS sources, scheduler jobs, settings, services or servers.
[CmdletBinding()]
param(
    [string]$Root = $PSScriptRoot,
    [string]$OutputDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

try {
    $rootPath = (Resolve-Path -LiteralPath $Root -ErrorAction Stop).ProviderPath
    $candidates = @(
        (Join-Path $rootPath 'DMS.Scheduler.csproj'),
        (Join-Path $rootPath 'DMS\src\DMS.Scheduler\DMS.Scheduler.csproj'),
        (Join-Path $rootPath 'src\DMS.Scheduler\DMS.Scheduler.csproj')
    )
    $project = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (-not $project) {
        throw "Project file not found under $rootPath. Expected DMS\src\DMS.Scheduler\DMS.Scheduler.csproj."
    }

    $dotnet = Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $sdkVersion = (& $dotnet.Source --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $sdkVersion -notmatch '^\d+\.\d+\.\d+$' -or
        ([version]$sdkVersion).Major -lt 10) {
        throw 'The selected .NET SDK must be a stable .NET 10 SDK or newer. Check dotnet --version and any global.json.'
    }

    if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
        $OutputDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ('DMS_Scheduler_Server2016_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
    }
    $out = [System.IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($OutputDirectory))
    if (-not (Test-Path -LiteralPath $out)) {
        [void](New-Item -Path $out -ItemType Directory -Force)
    }
    $publish = Join-Path $out 'publish'
    if (Test-Path -LiteralPath $publish) {
        throw "Publish destination already exists: $publish . Choose a new -OutputDirectory to avoid mixing old files."
    }
    [void](New-Item -Path $publish -ItemType Directory)

    Write-Host "Project: $project"
    Write-Host 'Publishing self-contained .NET 10 for Windows x64; trimming, single-file and ReadyToRun disabled.'
    & $dotnet.Source publish $project '-c' 'Release' '-f' 'net10.0' '-p:DmsServerBuild=true' '-r' 'win-x64' '--self-contained' 'true' '-p:TargetLatestRuntimePatch=true' '-p:PublishSingleFile=false' '-p:PublishTrimmed=false' '-p:PublishReadyToRun=false' '-p:UseAppHost=true' '-o' $publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

    foreach ($name in @('DMS.Scheduler.exe','DMS.Scheduler.runtimeconfig.json','coreclr.dll','hostfxr.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $name) -PathType Leaf)) {
            throw "Publishing verification failed; missing $name in $publish"
        }
    }

    $runtimeConfig = Get-Content -LiteralPath (Join-Path $publish 'DMS.Scheduler.runtimeconfig.json') -Raw | ConvertFrom-Json
    $runtime = @($runtimeConfig.runtimeOptions.includedFrameworks |
        Where-Object { $_.name -eq 'Microsoft.NETCore.App' })
    if ($runtime.Count -ne 1 -or $runtimeConfig.runtimeOptions.tfm -ne 'net10.0' -or
        $runtime[0].version -notmatch '^10\.0\.\d+$' -or
        ([version]$runtime[0].version) -lt [version]'10.0.15') {
        throw 'Expected an embedded .NET 10 runtime at version 10.0.15 or newer. Update the SDK and publish again.'
    }
    Write-Host "Embedded .NET runtime: $($runtime[0].version)"

    $manifest = Join-Path $out 'SHA256_manifest.txt'
    Get-ChildItem -LiteralPath $publish -File -Recurse | ForEach-Object {
        $rel = $_.FullName.Substring($publish.Length).TrimStart([char[]]@('\', '/'))
        $filePath = $_.FullName
        try {
            $hash = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256 -ErrorAction Stop).Hash
        }
        catch {
            throw "Could not hash '$filePath'. Check read access or whether another process is using it. $($_.Exception.Message)"
        }
        "$hash  $rel"
    } | Set-Content -LiteralPath $manifest -Encoding UTF8

    $zipPath = Join-Path $out 'DMS_Scheduler_win-x64_selfcontained.zip'
    Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zipPath -CompressionLevel Optimal -Force
    if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf)) { throw 'Output ZIP not found.' }
    Write-Host ''
    Write-Host 'PUBLISH OK' -ForegroundColor Green
    Write-Host "ZIP: $zipPath"
    Write-Host "SHA256 manifest: $manifest"
    Write-Host 'Copy the ENTIRE published package to a separate folder on the server; do not overwrite a running service.'
    Write-Host 'Use Get-CimInstance Win32_Service on the target server and check for SCHEDULER_ACTIVE Mode=SERVICE.'
}
catch {
    Write-Error ('PUBLISH FAILED: ' + $_.Exception.Message)
    exit 1
}
