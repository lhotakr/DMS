# DMS MES06 Plachta - metalization counter mapping (2026-12-18)
# Source: lhotakr/DMS 2594bd20f661dc5c66921d8d6165c3605bd30801
# Adjusts only MesPlachtaReportService.cs. No SQL or Scheduler configuration changes.
[CmdletBinding()]
param([string]$Root = (Get-Location).Path, [switch]$CheckOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$payload = @'
{"edits":[{"old":"            if (string.Equals(\n                    counterName,\n                    \"Vyrobeno - stroj\",\n                    StringComparison.OrdinalIgnoreCase))\n            {\n                accumulator.PrintedGross +=\n                    value;\n            }\n            else if (string.Equals(\n                         counterName,\n                         \"Odpad - produkce\",\n                         StringComparison.OrdinalIgnoreCase))","value":"            // The metalization hall uses additional FASTEC counters.\n            // Keep the existing mapping for every other workplace and avoid\n            // double-counting a primary and a standby sensor in the same row.\n            var normalizedCounter = counterName.Trim();\n            var isMet = string.Equals(accumulator.WorkcenterCode?.Trim(),\n                \"MET\", StringComparison.OrdinalIgnoreCase);\n            var isPsl1 = string.Equals(accumulator.WorkcenterCode?.Trim(),\n                \"PSL-1\", StringComparison.OrdinalIgnoreCase);\n            var isPsl3 = string.Equals(accumulator.WorkcenterCode?.Trim(),\n                \"PSL-3\", StringComparison.OrdinalIgnoreCase);\n            var isMetalizationScrap =\n                (isMet && string.Equals(normalizedCounter, \"Odpad - metalizace\",\n                    StringComparison.OrdinalIgnoreCase)) ||\n                (isPsl3 && string.Equals(normalizedCounter, \"Odpad - PSL3\",\n                    StringComparison.OrdinalIgnoreCase)) ||\n                ((isMet || isPsl1 || isPsl3) &&\n                    string.Equals(normalizedCounter, \"Odd\u011blen\u00ed kvality\",\n                        StringComparison.OrdinalIgnoreCase));\n\n            if (isPsl1 && string.Equals(normalizedCounter, \"Z\u00e1lo\u017en\u00ed senzor\",\n                    StringComparison.OrdinalIgnoreCase))\n            {\n                accumulator.BackupSensorGross += value;\n            }\n            else if (string.Equals(\n                    normalizedCounter,\n                    \"Vyrobeno - stroj\",\n                    StringComparison.OrdinalIgnoreCase))\n            {\n                accumulator.PrintedGross +=\n                    value;\n            }\n            else if (isMetalizationScrap || string.Equals(\n                         normalizedCounter,\n                         \"Odpad - produkce\",\n                         StringComparison.OrdinalIgnoreCase))"},{"old":"        var printedNet =\n            accumulator.PrintedGross\n            - totalScrap\n            - accumulator.WashedBottles;\n\n        var scrapPercent =\n            accumulator.PrintedGross != 0m\n                ? totalScrap / accumulator.PrintedGross * 100m\n                : 0m;","value":"        // Standby sensor is an alternative gross count, not a second\n        // production counter. Primary wins whenever it reports a value.\n        var printedGross = accumulator.PrintedGross != 0m\n            ? accumulator.PrintedGross\n            : accumulator.BackupSensorGross;\n\n        var printedNet =\n            printedGross\n            - totalScrap\n            - accumulator.WashedBottles;\n\n        var scrapPercent =\n            printedGross != 0m\n                ? totalScrap / printedGross * 100m\n                : 0m;"},{"old":"            PrintedGross =\n                suppressShiftMetrics\n                    ? null\n                    : accumulator.PrintedGross,","value":"            PrintedGross =\n                suppressShiftMetrics\n                    ? null\n                    : printedGross,"},{"old":"        public decimal PrintedGross { get; set; }\n        public decimal ScrapProduction { get; set; }","value":"        public decimal PrintedGross { get; set; }\n        public decimal BackupSensorGross { get; set; }\n        public decimal ScrapProduction { get; set; }"}]}
'@
$patch = $payload | ConvertFrom-Json
$src = $null
foreach ($candidate in @((Join-Path $Root 'DMS\src'), (Join-Path $Root 'src'), $Root)) {
    if (Test-Path -LiteralPath (Join-Path $candidate 'DMS.Integration.Mes\DMS.Integration.Mes.csproj')) {
        $src = (Resolve-Path -LiteralPath $candidate).Path
        break
    }
}
if (-not $src) { throw 'DMS source root not found. Use -Root with the repository or solution folder.' }
$relative = 'DMS.Integration.Mes\Reporting\MesPlachtaReportService.cs'
$path = Join-Path $src $relative
if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing file: $path" }
$original = [IO.File]::ReadAllText($path)
$text = $original.Replace("`r`n", "`n").Replace("`r", "`n")
foreach ($edit in $patch.edits) {
    $anchor = [string]$edit.old
    $first = $text.IndexOf($anchor, [StringComparison]::Ordinal)
    if ($first -lt 0 -or $text.IndexOf($anchor, $first + $anchor.Length, [StringComparison]::Ordinal) -ge 0) {
        throw "Anchor mismatch or patch already applied: $path. No files written."
    }
    $text = $text.Remove($first, $anchor.Length).Insert($first, [string]$edit.value)
}
if ($original.Contains("`r`n")) { $text = $text.Replace("`n", "`r`n") }
Write-Host "Preflight OK (4 changes): $path" -ForegroundColor Green
if ($CheckOnly) { return }
$backup = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('DMS\PatchBackups\Plachta-Metalization-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$destination = Join-Path $backup $relative
[IO.Directory]::CreateDirectory((Split-Path -Parent $destination)) | Out-Null
Copy-Item -LiteralPath $path -Destination $destination -ErrorAction Stop
# Preserve the original C# UTF-8 BOM, if present.
$originalBytes = [IO.File]::ReadAllBytes($path)
$withBom = ($originalBytes.Length -ge 3 -and $originalBytes[0] -eq 239 -and $originalBytes[1] -eq 187 -and $originalBytes[2] -eq 191)
$encoding = New-Object System.Text.UTF8Encoding($withBom)
try { [IO.File]::WriteAllText($path, $text, $encoding) }
catch {
    Copy-Item -LiteralPath $destination -Destination $path -Force
    throw
}
Write-Host "Applied. Backups: $backup" -ForegroundColor Green
Write-Host 'Build DMS.Desktop and compare the Plachta report for 2026-12-16.'
