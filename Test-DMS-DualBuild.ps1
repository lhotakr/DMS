[CmdletBinding()]
param(
    [string]$Root = 'C:\Users\rlhotak\DevelopmentEnv\DMS',
    [switch]$LocalOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$rootPath = (Resolve-Path -LiteralPath $Root).ProviderPath
$dotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$sdkLines = @(& $dotnet --list-sdks)
if ($LASTEXITCODE -ne 0) { throw 'Cannot list installed .NET SDKs.' }
$sdkVersions = @($sdkLines | ForEach-Object { if ($_ -match '^(\d+\.\d+\.\d+)\s+\[') { [version]$Matches[1] } })
$sdk9 = $sdkVersions | Where-Object { $_.Major -eq 9 } | Sort-Object -Descending | Select-Object -First 1
$sdk10 = $sdkVersions | Where-Object { $_.Major -eq 10 } | Sort-Object -Descending | Select-Object -First 1
if (-not $sdk9) { throw 'Install a stable .NET 9 SDK.' }
if (-not $LocalOnly -and -not $sdk10) { throw 'Install a stable .NET 10 SDK or use -LocalOnly.' }
$scheduler = Join-Path $rootPath 'DMS\src\DMS.Scheduler\DMS.Scheduler.csproj'
$desktop = Join-Path $rootPath 'DMS\src\DMS.Desktop\DMS.Desktop.csproj'
$smoke = Join-Path $rootPath 'DMS\tests\DMS.Scheduler.SmokeTests\DMS.Scheduler.SmokeTests.csproj'
foreach ($project in @($scheduler,$desktop,$smoke)) {
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw "Missing project: $project" }
}
function Invoke-Dotnet([string[]]$Arguments) {
    & $dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments -join ' ') failed ($LASTEXITCODE)." }
}
function Test-Runtime([string]$Project,[string]$Tfm) {
    $name = [IO.Path]::GetFileNameWithoutExtension($Project)
    $dir = Join-Path (Split-Path $Project -Parent) ('bin\Release\' + $Tfm)
    $config = Join-Path $dir ($name + '.runtimeconfig.json')
    $actual = (Get-Content -LiteralPath $config -Raw | ConvertFrom-Json).runtimeOptions.tfm
    if ($actual -ne $Tfm) { throw "Unexpected TFM in $config : $actual" }
    Write-Host "TFM OK: $name $actual"
}
function Invoke-Sdk([version]$Sdk,[bool]$Server,[bool]$RestoreOnly=$false) {
    # CLI SDK resolution starts at working directory. Do not pin the repo via global.json.
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('DMS_SDK_' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($tmp)
    $json = @{sdk=@{version=$Sdk.ToString();rollForward='disable';allowPrerelease=$false}} | ConvertTo-Json -Depth 4
    [IO.File]::WriteAllText((Join-Path $tmp 'global.json'),$json,[System.Text.UTF8Encoding]::new($false))
    Push-Location $tmp
    try {
        $selected = (& $dotnet --version | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $selected -ne $Sdk.ToString()) { throw "SDK selection failed: $selected" }
        $prop = if ($Server) { '-p:DmsServerBuild=true' } else { '-p:DmsServerBuild=false' }
        $tfm = if ($Server) { 'net10.0' } else { 'net9.0' }
        Write-Host "SDK=$selected; TFM=$tfm"
        if ($RestoreOnly) {
            foreach ($p in @($scheduler,$smoke,$desktop)) { Invoke-Dotnet @('restore',$p,$prop,'--force') }
            return
        }
        foreach ($p in @($scheduler,$smoke)) {
            Invoke-Dotnet @('build',$p,'-c','Release',$prop)
            Test-Runtime $p $tfm
        }
        $dll = Join-Path (Split-Path $smoke -Parent) ("bin\Release\$tfm\DMS.Scheduler.SmokeTests.dll")
        Invoke-Dotnet @($dll)
        if (-not $Server) { Invoke-Dotnet @('build',$desktop,'-c','Release',$prop) }
    } finally {
        Pop-Location
        Remove-Item -LiteralPath $tmp -Recurse -Force
    }
}
Invoke-Sdk $sdk9 $false
if (-not $LocalOnly) {
    try { Invoke-Sdk $sdk10 $true }
    finally { Invoke-Sdk $sdk9 $false $true }
}
Write-Host 'REQUESTED BUILDS AND SCHEDULER SMOKE TESTS PASSED' -ForegroundColor Green
