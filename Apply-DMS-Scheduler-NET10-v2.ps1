# DMS Scheduler .NET 10 LTS - local patch, no Git required.
[CmdletBinding(SupportsShouldProcess=$true)]
param(
    [string]$RepoRoot = (Get-Location).Path,
    [switch]$CheckOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath $RepoRoot).ProviderPath
if (-not (Test-Path -LiteralPath (Join-Path $repo 'DMS.slnx') -PathType Leaf)) {
    throw 'RepoRoot must be the outer DMS folder containing DMS.slnx.'
}
$scheduler = Join-Path (Join-Path (Join-Path $repo 'DMS') 'src') 'DMS.Scheduler'
$patchFiles = @'
[{"name":"DMS.Scheduler.csproj","before":"442616e8a3fdb9d97d776c8bd38e88aaa08eee978b91b7fa9dccfb8ed8348d26","after":"0749456e342e15567f0bf6cc7e60185ea9b7e966d30f9bfa8889683b019fc56f","content":"PFByb2plY3QgU2RrPSJNaWNyb3NvZnQuTkVULlNkayI+CgogIDxQcm9wZXJ0eUdyb3VwPgogICAgPE91dHB1dFR5cGU+RXhlPC9PdXRwdXRUeXBlPgogICAgPFRhcmdldEZyYW1ld29yaz5uZXQxMC4wPC9UYXJnZXRGcmFtZXdvcms+CiAgICA8SW1wbGljaXRVc2luZ3M+ZW5hYmxlPC9JbXBsaWNpdFVzaW5ncz4KICAgIDxOdWxsYWJsZT5lbmFibGU8L051bGxhYmxlPgogIDwvUHJvcGVydHlHcm91cD4KCiAgPEl0ZW1Hcm91cD4KICAgIDxQcm9qZWN0UmVmZXJlbmNlIEluY2x1ZGU9Ii4uXERNUy5Db3JlXERNUy5Db3JlLmNzcHJvaiIgLz4KICAgIDxQcm9qZWN0UmVmZXJlbmNlIEluY2x1ZGU9Ii4uXERNUy5JbnRlZ3JhdGlvbi5NZXNcRE1TLkludGVncmF0aW9uLk1lcy5jc3Byb2oiIC8+CiAgPC9JdGVtR3JvdXA+CgogIDxJdGVtR3JvdXA+CiAgICA8UGFja2FnZVJlZmVyZW5jZSBJbmNsdWRlPSJDbG9zZWRYTUwiIFZlcnNpb249IjAuMTA1LjEiIC8+CiAgICA8UGFja2FnZVJlZmVyZW5jZSBJbmNsdWRlPSJTcGVjdHJlLkNvbnNvbGUiIFZlcnNpb249IjAuNDkuMSIgLz4KICAgIDxQYWNrYWdlUmVmZXJlbmNlIEluY2x1ZGU9Ik1pY3Jvc29mdC5FeHRlbnNpb25zLkhvc3RpbmcuV2luZG93c1NlcnZpY2VzIiBWZXJzaW9uPSIxMC4wLjE1IiAvPgogICAgPFBhY2thZ2VSZWZlcmVuY2UgSW5jbHVkZT0iU3lzdGVtLlNlcnZpY2VQcm9jZXNzLlNlcnZpY2VDb250cm9sbGVyIiBWZXJzaW9uPSIxMC4wLjE1IiAvPgoJPFBhY2thZ2VSZWZlcmVuY2UgSW5jbHVkZT0iQXp1cmUuSWRlbnRpdHkiIFZlcnNpb249IjEuMTQuMiIgLz4KCTxQYWNrYWdlUmVmZXJlbmNlIEluY2x1ZGU9IlN5c3RlbS5TZWN1cml0eS5DcnlwdG9ncmFwaHkuUHJvdGVjdGVkRGF0YSIgVmVyc2lvbj0iMTAuMC4xNSIgLz4KICAgIDwhLS0gT3ZlcnJpZGUgdGhlIG9sZGVyIHRyYW5zaXRpdmUgUEtDUyBsaWJyYXJ5IGZyb20gU3FsQ2xpZW50LiAtLT4KICAgIDxQYWNrYWdlUmVmZXJlbmNlIEluY2x1ZGU9IlN5c3RlbS5TZWN1cml0eS5DcnlwdG9ncmFwaHkuUGtjcyIgVmVyc2lvbj0iMTAuMC4xNSIgLz4KICA8L0l0ZW1Hcm91cD4KCjwvUHJvamVjdD4K"}]
'@ | ConvertFrom-Json
$plainUtf8 = New-Object System.Text.UTF8Encoding($false, $true)
$bomUtf8 = New-Object System.Text.UTF8Encoding($true, $true)

function Get-TextHash([string]$Text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($plainUtf8.GetBytes($Text))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

# Check every file before changing any, preserving CRLF and UTF-8 BOM.
$pending = @(
    foreach ($entry in $patchFiles) {
        $path = Join-Path $scheduler $entry.name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing file: $path. Nothing changed." }
        $bytes = [IO.File]::ReadAllBytes($path)
        $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191
        $offset = if ($bom) { 3 } else { 0 }
        $text = $plainUtf8.GetString($bytes, $offset, $bytes.Length - $offset)
        $hash = Get-TextHash ($text.Replace("`r`n", "`n"))
        if ($hash -eq $entry.after) { Write-Host "Already patched: $($entry.name)"; continue }
        if ($hash -ne $entry.before) { throw "Different local version: $path. Nothing changed." }
        $patched = $plainUtf8.GetString([Convert]::FromBase64String($entry.content))
        if ((Get-TextHash $patched) -ne $entry.after) { throw "Damaged patch for $($entry.name). Nothing changed." }
        if ($text.Contains("`r`n")) { $patched = $patched.Replace("`n", "`r`n") }
        [pscustomobject]@{ Path=$path; Name=$entry.name; Text=$patched; Bom=$bom }
    }
)

if ($CheckOnly) { Write-Host "Check passed. Files to update: $($pending.Count). Nothing changed."; return }
if ($pending.Count -eq 0) { Write-Host 'The .NET 10 patch is already applied.'; return }
if (-not $PSCmdlet.ShouldProcess($scheduler, 'Back up and apply the .NET 10 patch')) { return }

$stamp = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$backup = Join-Path (Join-Path $repo '_DMS_PatchBackups') "Scheduler_NET10_$stamp"
New-Item -ItemType Directory -Path $backup -Force | Out-Null
foreach ($item in $pending) {
    Copy-Item -LiteralPath $item.Path -Destination (Join-Path $backup $item.Name)
}
$changed = @()
try {
    foreach ($item in $pending) {
        $temp = Join-Path $scheduler ('.scheduler-net10-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            $encoding = if ($item.Bom) { $bomUtf8 } else { $plainUtf8 }
            [IO.File]::WriteAllText($temp, $item.Text, $encoding)
            [IO.File]::Replace($temp, $item.Path, (Join-Path $backup ($item.Name + '.before-replace')))
            $changed += $item
        } finally {
            if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue }
        }
        Write-Host "Patched: $($item.Name)"
    }
} catch {
    $failure = $_
    foreach ($item in $changed) {
        try { Copy-Item -LiteralPath (Join-Path $backup $item.Name) -Destination $item.Path -Force }
        catch { Write-Warning "Could not restore $($item.Path). Backup: $backup" }
    }
    throw "Patch failed: $failure. Backup: $backup"
}
Write-Host "Patch applied. Backup: $backup"
Write-Host 'Next: run Publish-DMS-Scheduler-NET10.ps1 from this package in the outer DMS folder.'
