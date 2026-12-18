<#
.SYNOPSIS
    Satyr PMC — Bellum Automatic AAR Uploader (Readable PowerShell Edition)
    Watches your local Bellum telemetry folder and automatically uploads finished
    After Action Reports (.jsonl.gz / .html) to https://satyr.page.

.DESCRIPTION
    - Smart bandwidth check: queries POST /api/aar/check with match GUIDs first so
      matches already uploaded by a squadmate are skipped without uploading large files.
    - Waits until Bellum finishes writing and closes the file lock before uploading.
    - Works with or without a Personal Upload Token (X-Satyr-Token: satyr_...).

.PARAMETER Once
    Scan watched folders once, upload any new matches, and exit.

.PARAMETER Watch
    Keep watching in the background and upload new matches after each game (default).

.PARAMETER InstallStartup
    Copy script to %LOCALAPPDATA%\SatyrPMC\AarSync and register Windows login auto-start.

.PARAMETER UninstallStartup
    Remove Windows login auto-start entry.
#>
[CmdletBinding()]
param(
    [switch]$Once,
    [switch]$Watch,
    [switch]$InstallStartup,
    [switch]$UninstallStartup,
    [string]$Token = "",
    [string]$ServerUrl = "",
    [string]$MatchesDir = "",
    [string]$HtmlDir = "",
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Net.Http
try { Add-Type -AssemblyName System.Security } catch {}
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

function Protect-SyncToken([string]$Plain) {
    if ([string]::IsNullOrWhiteSpace($Plain)) { return "" }
    if ($Plain.StartsWith("dpapi:", [System.StringComparison]::Ordinal)) { return $Plain }
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Plain.Trim())
        $enc = [System.Security.Cryptography.ProtectedData]::Protect($bytes, $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
        return "dpapi:" + [Convert]::ToBase64String($enc)
    } catch {
        return $Plain.Trim()
    }
}

function Unprotect-SyncToken([string]$Stored) {
    if ([string]::IsNullOrWhiteSpace($Stored)) { return "" }
    $val = $Stored.Trim()
    if (-not $val.StartsWith("dpapi:", [System.StringComparison]::Ordinal)) { return $val }
    try {
        $enc = [Convert]::FromBase64String($val.Substring(6))
        $dec = [System.Security.Cryptography.ProtectedData]::Unprotect($enc, $null, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
        return [System.Text.Encoding]::UTF8.GetString($dec).Trim()
    } catch {
        return ""
    }
}

function Test-SafeTokenServer([string]$Url) {
    try {
        $u = [Uri]$Url
        if ($u.Scheme -eq "https") { return $true }
        if ($u.Scheme -eq "http" -and ($u.Host -eq "localhost" -or $u.Host -eq "127.0.0.1")) { return $true }
        return $false
    } catch {
        return $false
    }
}

$AppDir = Join-Path $env:LOCALAPPDATA "SatyrPMC\AarSync"
if (-not (Test-Path -LiteralPath $AppDir)) {
    New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
}
$ConfigPath = Join-Path $AppDir "config.json"
$StatePath  = Join-Path $AppDir "uploaded-state.json"
$RunRegPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$RunRegName = "SatyrPmcAarSync"

function Write-SyncLog([string]$Text) {
    if (-not $Quiet) {
        $stamp = (Get-Date).ToString("HH:mm:ss")
        Write-Host "[$stamp] $Text"
    }
}

# Import portable satyr-sync.config.json sitting next to the script on first run
$LocalPortableConfig = if ($PSScriptRoot) { Join-Path $PSScriptRoot "satyr-sync.config.json" } else { "" }
if ($LocalPortableConfig -and (Test-Path -LiteralPath $LocalPortableConfig)) {
    try {
        $portable = Get-Content -LiteralPath $LocalPortableConfig -Raw -Encoding UTF8 | ConvertFrom-Json
        $existing = if (Test-Path -LiteralPath $ConfigPath) {
            try { Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $null }
        } else { $null }
        $existingToken = if ($existing -and $existing.token) { Unprotect-SyncToken ([string]$existing.token) } else { "" }
        $portableToken = if ($portable -and $portable.token) { Unprotect-SyncToken ([string]$portable.token) } else { "" }
        if (-not $existing -or ([string]::IsNullOrWhiteSpace($existingToken) -and -not [string]::IsNullOrWhiteSpace($portableToken))) {
            $importedObj = [ordered]@{
                serverUrl         = if ($portable.serverUrl) { [string]$portable.serverUrl } else { "https://satyr.page" }
                token             = Protect-SyncToken $portableToken
                watchHtmlSaved    = if ($null -ne $portable.watchHtmlSaved) { [bool]$portable.watchHtmlSaved } else { $true }
                showNotifications = if ($null -ne $portable.showNotifications) { [bool]$portable.showNotifications } else { $true }
            }
            ($importedObj | ConvertTo-Json -Depth 4) | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
            if (-not [string]::IsNullOrWhiteSpace($portableToken)) {
                try {
                    $portable.token = ""
                    ($portable | ConvertTo-Json -Depth 4) | Set-Content -LiteralPath $LocalPortableConfig -Encoding UTF8
                } catch {}
            }
            Write-SyncLog "Imported settings from satyr-sync.config.json."
        }
    } catch {}
}

$SavedConfig = $null
if (Test-Path -LiteralPath $ConfigPath) {
    try { $SavedConfig = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $SavedConfig = $null }
}

$EffectiveServer = if (-not [string]::IsNullOrWhiteSpace($ServerUrl)) { $ServerUrl }
                   elseif ($SavedConfig -and -not [string]::IsNullOrWhiteSpace($SavedConfig.serverUrl)) { [string]$SavedConfig.serverUrl }
                   else { "https://satyr.page" }
$EffectiveServer = $EffectiveServer.TrimEnd('/')

$EffectiveToken = if (-not [string]::IsNullOrWhiteSpace($Token)) { Unprotect-SyncToken $Token }
                  elseif ($SavedConfig -and -not [string]::IsNullOrWhiteSpace($SavedConfig.token)) { Unprotect-SyncToken ([string]$SavedConfig.token) }
                  else { "" }

$WatchHtml = if ($SavedConfig -and $null -ne $SavedConfig.watchHtmlSaved) { [bool]$SavedConfig.watchHtmlSaved } else { $true }

if (-not [string]::IsNullOrWhiteSpace($Token) -or -not [string]::IsNullOrWhiteSpace($ServerUrl) -or -not (Test-Path -LiteralPath $ConfigPath)) {
    $cfgObj = [ordered]@{
        serverUrl         = $EffectiveServer
        token             = Protect-SyncToken $EffectiveToken
        watchHtmlSaved    = $WatchHtml
        showNotifications = $true
    }
    ($cfgObj | ConvertTo-Json -Depth 4) | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
}

if ($UninstallStartup) {
    Remove-ItemProperty -Path $RunRegPath -Name $RunRegName -ErrorAction SilentlyContinue
    # Also stop a hidden background watcher that is already running, so uploads end now
    # rather than at the next sign-out.
    $stoppedWatchers = 0
    try {
        $watchers = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction Stop |
            Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -and $_.CommandLine -like "*Satyr-AarSync.ps1*" -and $_.CommandLine -like "*-Watch*" })
        foreach ($w in $watchers) {
            try { Stop-Process -Id $w.ProcessId -Force -ErrorAction Stop; $stoppedWatchers++ } catch {}
        }
    } catch {}
    if ($stoppedWatchers -gt 0) { Write-SyncLog "Stopped the background uploader that was running." }
    Write-SyncLog "Removed Satyr AAR Auto-Uploader from Windows startup."
    exit 0
}

if ($InstallStartup) {
    $InstalledScript = Join-Path $AppDir "Satyr-AarSync.ps1"
    if ($PSCommandPath -and ($PSCommandPath -ne $InstalledScript)) {
        Copy-Item -LiteralPath $PSCommandPath -Destination $InstalledScript -Force
    }
    $Cmd = "powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$InstalledScript`" -Watch -Quiet"
    Set-ItemProperty -Path $RunRegPath -Name $RunRegName -Value $Cmd
    Write-SyncLog "Installed Satyr AAR Auto-Uploader to start automatically with Windows."
    Write-SyncLog "Running initial folder scan now..."
    $Once = $true
}

$EffectiveMatchesDir = if (-not [string]::IsNullOrWhiteSpace($MatchesDir)) { $MatchesDir }
                       else { Join-Path $env:LOCALAPPDATA "Project_Bellum\Saved\Telemetry\Matches" }
$EffectiveHtmlDir    = if (-not [string]::IsNullOrWhiteSpace($HtmlDir)) { $HtmlDir }
                       elseif ($WatchHtml) { Join-Path $env:APPDATA "Astarte Industries\Astarte Launcher\after-action\saved" }
                       else { "" }

$GuidRegex = [regex]'([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})'

function Load-SyncedIds {
    $set = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if (Test-Path -LiteralPath $StatePath) {
        try {
            $raw = Get-Content -LiteralPath $StatePath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($raw -and $raw.syncedIds) {
                foreach ($id in $raw.syncedIds) {
                    if (-not [string]::IsNullOrWhiteSpace([string]$id)) { [void]$set.Add(([string]$id).ToLowerInvariant()) }
                }
            }
        } catch {}
    }
    return ,$set
}

function Save-SyncedIds($Set) {
    $arr = @($Set)
    $obj = [ordered]@{ updatedAt = (Get-Date).ToString("o"); syncedIds = $arr }
    ($obj | ConvertTo-Json -Depth 4) | Set-Content -LiteralPath $StatePath -Encoding UTF8
}

function Test-FileReady([System.IO.FileInfo]$File, [bool]$SkipQuietDelay = $false) {
    try {
        $File.Refresh()
        if (-not $File.Exists -or $File.Length -lt 32) { return $false }
        if (-not $SkipQuietDelay -and ([DateTime]::UtcNow - $File.LastWriteTimeUtc).TotalSeconds -lt 8) { return $false }
        $size1 = $File.Length
        $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
        $fs = [System.IO.File]::Open($File.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
        $fs.Dispose()
        Start-Sleep -Milliseconds 250
        $File.Refresh()
        return ($File.Exists -and $File.Length -eq $size1)
    } catch {
        return $false
    }
}

$HttpClient = New-Object System.Net.Http.HttpClient
$HttpClient.Timeout = [TimeSpan]::FromMinutes(3)
$HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SatyrAarSync-PS/1.0")
if (-not [string]::IsNullOrWhiteSpace($EffectiveToken)) {
    if (-not (Test-SafeTokenServer $EffectiveServer)) {
        throw "Refusing to send Personal Upload Token over plain HTTP to '$EffectiveServer'. Use https://."
    }
    $HttpClient.DefaultRequestHeaders.Remove("X-Satyr-Token") | Out-Null
    $HttpClient.DefaultRequestHeaders.Add("X-Satyr-Token", $EffectiveToken)
}

function Invoke-SyncPass {
    $synced = Load-SyncedIds
    $candidates = @()
    $folders = @($EffectiveMatchesDir, $EffectiveHtmlDir) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }
    foreach ($dir in $folders) {
        $files = Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue | Where-Object {
            $n = $_.Name.ToLowerInvariant()
            $n.EndsWith(".jsonl.gz") -or $n.EndsWith(".jsonl") -or $n.EndsWith(".html") -or $n.EndsWith(".htm") -or $n.EndsWith(".aar")
        } | Sort-Object LastWriteTimeUtc -Descending
        foreach ($f in $files) {
            $m = $GuidRegex.Match($f.Name)
            $guid = if ($m.Success) { $m.Groups[1].Value.ToLowerInvariant() } else { "" }
            if ($guid -and $synced.Contains($guid)) { continue }
            $key = "file:" + $f.FullName.ToLowerInvariant() + ":" + $f.Length
            if (-not $guid -and $synced.Contains($key)) { continue }
            $candidates += [pscustomobject]@{ File = $f; Guid = $guid; FallbackKey = $key }
        }
    }

    if ($candidates.Count -eq 0) { return 0 }

    # Batch-check match GUIDs with server before uploading large files
    $guidsToCheck = @($candidates | Where-Object { $_.Guid } | Select-Object -ExpandProperty Guid -Unique)
    if ($guidsToCheck.Count -gt 0) {
        try {
            $bodyJson = (@{ matchIds = $guidsToCheck } | ConvertTo-Json -Compress)
            $content = New-Object System.Net.Http.StringContent($bodyJson, [System.Text.Encoding]::UTF8, "application/json")
            $resp = $HttpClient.PostAsync("$EffectiveServer/api/aar/check", $content).GetAwaiter().GetResult()
            if ([int]$resp.StatusCode -eq 401) {
                Write-SyncLog "ERROR: Your Personal Upload Token was rejected (401). Generate a fresh token at $EffectiveServer/auto-upload"
                return 0
            }
            if ($resp.IsSuccessStatusCode) {
                $checkBody = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
                if ($checkBody -and $checkBody.existing) {
                    $skippedNow = 0
                    foreach ($ex in $checkBody.existing) {
                        if ($synced.Add(([string]$ex).ToLowerInvariant())) { $skippedNow++ }
                    }
                    if ($skippedNow -gt 0) {
                        Save-SyncedIds $synced
                        Write-SyncLog "Skipped $skippedNow match(es) already on Satyr PMC."
                    }
                }
            }
        } catch {
            Write-SyncLog "Check warning: $($_.Exception.Message)"
        }
    }

    $uploadedNow = 0
    foreach ($item in $candidates) {
        if ($item.Guid -and $synced.Contains($item.Guid)) { continue }
        if ($synced.Contains($item.FallbackKey)) { continue }
        $item.File.Refresh()
        if (-not $item.File.Exists) { continue }
        if ($item.File.Length -gt (100L * 1024 * 1024)) {
            if ($item.Guid) { [void]$synced.Add($item.Guid) }
            [void]$synced.Add($item.FallbackKey)
            Save-SyncedIds $synced
            Write-SyncLog "Skipped $($item.File.Name): larger than the 100 MiB server limit."
            continue
        }
        if (-not (Test-FileReady $item.File $Once)) { continue }

        $fs = $null
        $mp = $null
        try {
            $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
            $mp = New-Object System.Net.Http.MultipartFormDataContent
            $fs = [System.IO.File]::Open($item.File.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
            $sc = New-Object System.Net.Http.StreamContent($fs)
            $sc.Headers.ContentType = [System.Net.Http.Headers.MediaTypeHeaderValue]::Parse("application/octet-stream")
            $mp.Add($sc, "file", $item.File.Name)

            $upResp = $HttpClient.PostAsync("$EffectiveServer/api/aar/upload", $mp).GetAwaiter().GetResult()
            $code = [int]$upResp.StatusCode
            $respText = $upResp.Content.ReadAsStringAsync().GetAwaiter().GetResult()

            if ($code -eq 201 -or $code -eq 200) {
                $parsed = try { $respText | ConvertFrom-Json } catch { $null }
                $matchId = if ($parsed -and $parsed.matchId) { ([string]$parsed.matchId).ToLowerInvariant() }
                           elseif ($parsed -and $parsed.aarId) { ([string]$parsed.aarId).ToLowerInvariant() }
                           elseif ($item.Guid) { $item.Guid } else { "" }
                if ($matchId) { [void]$synced.Add($matchId) }
                if ($item.Guid) { [void]$synced.Add($item.Guid) }
                [void]$synced.Add($item.FallbackKey)
                Save-SyncedIds $synced
                $uploadedNow++
                $mapInfo = if ($parsed -and $parsed.map) { " ($($parsed.map), $($parsed.players) players)" } else { "" }
                Write-SyncLog "Uploaded AAR $($item.File.Name)$mapInfo"

                # Best-effort raw archive attachment for .jsonl.gz / .jsonl recordings
                $lowerName = $item.File.Name.ToLowerInvariant()
                if ($matchId -and ($lowerName.EndsWith(".jsonl.gz") -or $lowerName.EndsWith(".jsonl"))) {
                    try {
                        $rawMp = New-Object System.Net.Http.MultipartFormDataContent
                        $rawFs = [System.IO.File]::Open($item.File.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
                        try {
                            $rawSc = New-Object System.Net.Http.StreamContent($rawFs)
                            $rawMp.Add($rawSc, "raw", $item.File.Name)
                            [void]$HttpClient.PostAsync("$EffectiveServer/api/telemetry/matches/$([uri]::EscapeDataString($matchId))/raw", $rawMp).GetAwaiter().GetResult()
                        } finally {
                            $rawFs.Dispose()
                            $rawMp.Dispose()
                        }
                    } catch {}
                }
                Start-Sleep -Milliseconds 350
            }
            elseif ($code -eq 409) {
                if ($item.Guid) { [void]$synced.Add($item.Guid) }
                [void]$synced.Add($item.FallbackKey)
                Save-SyncedIds $synced
                Write-SyncLog "Already uploaded on server: $($item.File.Name)"
            }
            elseif ($code -eq 413 -or $code -eq 400 -or $code -eq 422) {
                if ($item.Guid) { [void]$synced.Add($item.Guid) }
                [void]$synced.Add($item.FallbackKey)
                Save-SyncedIds $synced
                Write-SyncLog "Skipped $($item.File.Name) (HTTP $code): permanent reject."
            }
            elseif ($code -eq 401) {
                Write-SyncLog "ERROR: Invalid or revoked Personal Upload Token (401)."
                break
            }
            elseif ($code -eq 429 -or $code -eq 503) {
                Write-SyncLog "Server busy / rate limit ($code). Will retry shortly."
                break
            }
            else {
                Write-SyncLog "Skipped $($item.File.Name) (HTTP $code): $respText"
            }
        } catch {
            Write-SyncLog "Upload error on $($item.File.Name): $($_.Exception.Message)"
        } finally {
            if ($fs) { $fs.Dispose() }
            if ($mp) { $mp.Dispose() }
        }
    }
    return $uploadedNow
}

if ($Once) {
    $count = Invoke-SyncPass
    Write-SyncLog "Done. Uploaded $count new match(es) to $EffectiveServer."
    exit 0
}

$authLabel = if ([string]::IsNullOrWhiteSpace($EffectiveToken)) { "anonymous mode (no token)" } else { "authenticated token ($($EffectiveToken.Substring(0, [Math]::Min(14, $EffectiveToken.Length)))...)" }
Write-SyncLog "Satyr AAR Auto-Uploader watching Bellum matches -> $EffectiveServer [$authLabel]"
Write-SyncLog "Matches folder: $EffectiveMatchesDir"
$lastStamp = ""
function Get-WatchedStamp {
    $folders = @($EffectiveMatchesDir, $EffectiveHtmlDir) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }
    $parts = foreach ($d in $folders) {
        $di = Get-Item -LiteralPath $d -ErrorAction SilentlyContinue
        if ($di) { "$d|$($di.LastWriteTimeUtc.Ticks)" }
    }
    return ($parts -join ";")
}

[void](Invoke-SyncPass)
$lastStamp = Get-WatchedStamp

while ($true) {
    Start-Sleep -Seconds 60
    $curStamp = Get-WatchedStamp
    if ($curStamp -ne $lastStamp) {
        [void](Invoke-SyncPass)
        $lastStamp = Get-WatchedStamp
    }
}