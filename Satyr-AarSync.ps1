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
    [string]$ServerAarDir = "",
    [string]$HtmlDir = "",
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Net.Http
try { Add-Type -AssemblyName System.Security } catch {}
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

function Write-JsonAtomically([string]$Path, [string]$JsonContent) {
    $dir = [System.IO.Path]::GetDirectoryName($Path)
    if (-not [string]::IsNullOrEmpty($dir) -and -not [System.IO.Directory]::Exists($dir)) {
        [void][System.IO.Directory]::CreateDirectory($dir)
    }
    $tmp = "$Path.tmp.$PID.$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    try {
        [System.IO.File]::WriteAllText($tmp, $JsonContent, $utf8NoBom)
        [System.IO.File]::Copy($tmp, $Path, $true)
    } finally {
        if ([System.IO.File]::Exists($tmp)) {
            try { [System.IO.File]::Delete($tmp) } catch {}
        }
    }
}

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

function Test-UploadTokenAccepted([string]$Server, [string]$Candidate) {
    # $true when the server accepts the token, $false when it rejects it, $null when it could not be asked.
    $client = $null
    try {
        $client = New-Object System.Net.Http.HttpClient
        $client.Timeout = [TimeSpan]::FromSeconds(20)
        $client.DefaultRequestHeaders.UserAgent.ParseAdd("SatyrAarSync-PS/1.3")
        $client.DefaultRequestHeaders.Add("X-Satyr-Token", $Candidate)
        $resp = $client.GetAsync("$Server/api/aar/token/verify").GetAwaiter().GetResult()
        if ($resp.IsSuccessStatusCode) { return $true }
        if ([int]$resp.StatusCode -eq 401) { return $false }
        return $null
    } catch {
        return $null
    } finally {
        if ($client) { $client.Dispose() }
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

function Stop-RunningPsWatchers {
    $stopped = 0
    try {
        $watchers = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction Stop |
            Where-Object { $_.ProcessId -ne $PID -and $_.CommandLine -and $_.CommandLine -like "*Satyr-AarSync.ps1*" -and $_.CommandLine -like "*-Watch*" })
        foreach ($w in $watchers) {
            try { Stop-Process -Id $w.ProcessId -Force -ErrorAction Stop; $stopped++ } catch {}
        }
    } catch {}
    return $stopped
}

# Import the satyr-sync.config.json sitting next to the script (from a pre-configured ZIP download)
$LocalPortableConfig = if ($PSScriptRoot) { Join-Path $PSScriptRoot "satyr-sync.config.json" } else { "" }
if ($LocalPortableConfig -and (Test-Path -LiteralPath $LocalPortableConfig)) {
    try {
        $portable = Get-Content -LiteralPath $LocalPortableConfig -Raw -Encoding UTF8 | ConvertFrom-Json
        $existing = if (Test-Path -LiteralPath $ConfigPath) {
            try { Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { $null }
        } else { $null }
        $existingToken = if ($existing -and $existing.token) { Unprotect-SyncToken ([string]$existing.token) } else { "" }
        $portableToken = if ($portable -and $portable.token) { Unprotect-SyncToken ([string]$portable.token) } else { "" }
        $portableServer = if ($portable -and $portable.serverUrl) { ([string]$portable.serverUrl).TrimEnd('/') } else { "https://satyr.page" }
        $switchToken = $false
        if ($existing -and -not [string]::IsNullOrWhiteSpace($existingToken) -and -not [string]::IsNullOrWhiteSpace($portableToken) -and $portableToken -cne $existingToken) {
            # This PC already has a different token. Making a new token on the site switches the old one
            # off, so a freshly downloaded ZIP has to replace it; a folder from an older download must
            # never overwrite a newer token, though. The server says which of the two still works.
            $accepted = if (Test-SafeTokenServer $portableServer) { Test-UploadTokenAccepted $portableServer $portableToken } else { $null }
            if ($accepted -eq $true) {
                $switchToken = $true
            } elseif ($accepted -eq $false) {
                Write-SyncLog "The token in satyr-sync.config.json no longer works, so the saved token is kept."
            } else {
                Write-SyncLog "Could not reach $portableServer to check the token in satyr-sync.config.json; the saved token is kept for now."
            }
        }
        if ($switchToken) {
            $existing | Add-Member -NotePropertyName token -NotePropertyValue (Protect-SyncToken $portableToken) -Force
            Write-JsonAtomically $ConfigPath ($existing | ConvertTo-Json -Depth 4)
            try {
                $portable.token = ""
                Write-JsonAtomically $LocalPortableConfig ($portable | ConvertTo-Json -Depth 4)
            } catch {}
            Write-SyncLog "Switched to the new upload token from satyr-sync.config.json."
        }
        elseif (-not $existing -or ([string]::IsNullOrWhiteSpace($existingToken) -and -not [string]::IsNullOrWhiteSpace($portableToken))) {
            $importedObj = [ordered]@{
                serverUrl         = if ($portable.serverUrl) { [string]$portable.serverUrl } else { "https://satyr.page" }
                token             = Protect-SyncToken $portableToken
                watchHtmlSaved    = if ($null -ne $portable.watchHtmlSaved) { [bool]$portable.watchHtmlSaved } else { $true }
                showNotifications = if ($null -ne $portable.showNotifications) { [bool]$portable.showNotifications } else { $true }
            }
            Write-JsonAtomically $ConfigPath ($importedObj | ConvertTo-Json -Depth 4)
            if (-not [string]::IsNullOrWhiteSpace($portableToken)) {
                try {
                    $portable.token = ""
                    Write-JsonAtomically $LocalPortableConfig ($portable | ConvertTo-Json -Depth 4)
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
    Write-JsonAtomically $ConfigPath ($cfgObj | ConvertTo-Json -Depth 4)
}

if ($UninstallStartup) {
    Remove-ItemProperty -Path $RunRegPath -Name $RunRegName -ErrorAction SilentlyContinue
    # Also stop a hidden background watcher that is already running, so uploads end now
    # rather than at the next sign-out.
    $stoppedWatchers = Stop-RunningPsWatchers
    if ($stoppedWatchers -gt 0) { Write-SyncLog "Stopped the background uploader that was running." }
    Write-SyncLog "Removed Satyr AAR Auto-Uploader from Windows startup."
    exit 0
}

if ($InstallStartup) {
    [void](Stop-RunningPsWatchers)
    $InstalledScript = Join-Path $AppDir "Satyr-AarSync.ps1"
    if ($PSCommandPath -and ($PSCommandPath -ne $InstalledScript)) {
        Copy-Item -LiteralPath $PSCommandPath -Destination $InstalledScript -Force
    }
    $Cmd = "powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$InstalledScript`" -Watch -Quiet"
    Set-ItemProperty -Path $RunRegPath -Name $RunRegName -Value $Cmd
    Start-Process -FilePath "powershell.exe" -ArgumentList @("-NoProfile", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass", "-File", $InstalledScript, "-Watch", "-Quiet") | Out-Null
    Write-SyncLog "Installed Satyr AAR Auto-Uploader to start automatically with Windows."
    Write-SyncLog "Running initial folder scan now..."
    $Once = $true
}

$EffectiveMatchesDir   = if (-not [string]::IsNullOrWhiteSpace($MatchesDir)) { $MatchesDir }
                         else { Join-Path $env:LOCALAPPDATA "Project_Bellum\Saved\Telemetry\Matches" }
$EffectiveServerAarDir = if (-not [string]::IsNullOrWhiteSpace($ServerAarDir)) { $ServerAarDir }
                         else { Join-Path $env:APPDATA "Astarte Industries\Astarte Launcher\after-action\server" }
$EffectiveHtmlDir      = if (-not [string]::IsNullOrWhiteSpace($HtmlDir)) { $HtmlDir }
                         elseif ($WatchHtml) { Join-Path $env:APPDATA "Astarte Industries\Astarte Launcher\after-action\saved" }
                         else { "" }

$GuidRegex = [regex]'([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})'
$StateMutex = New-Object System.Threading.Mutex($false, "Local\SatyrPmcAarSyncStateMutex")

function Invoke-WithStateLock([scriptblock]$Action) {
    $acquired = $false
    try {
        try { $acquired = $StateMutex.WaitOne(5000) } catch [System.Threading.AbandonedMutexException] { $acquired = $true }
        return (& $Action)
    } finally {
        if ($acquired) {
            try { $StateMutex.ReleaseMutex() } catch {}
        }
    }
}

function Load-SyncState {
    return Invoke-WithStateLock {
        $set = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        $retryMap = @{}
        $totalUploaded = 0
        $nowUtc = [DateTime]::UtcNow
        if (Test-Path -LiteralPath $StatePath) {
            try {
                $raw = Get-Content -LiteralPath $StatePath -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($raw) {
                    if ($null -ne $raw.totalUploaded) { $totalUploaded = [Math]::Max(0, [int]$raw.totalUploaded) }
                    if ($raw.syncedIds) {
                        foreach ($id in $raw.syncedIds) {
                            if (-not [string]::IsNullOrWhiteSpace([string]$id)) { [void]$set.Add(([string]$id).Trim().ToLowerInvariant()) }
                        }
                    }
                    if ($raw.retryLater) {
                        foreach ($entry in $raw.retryLater) {
                            if ($entry -and -not [string]::IsNullOrWhiteSpace([string]$entry.key) -and -not [string]::IsNullOrWhiteSpace([string]$entry.retryAt)) {
                                $parsedDt = [DateTime]::MinValue
                                if ([DateTime]::TryParse([string]$entry.retryAt, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsedDt)) {
                                    $utcDt = $parsedDt.ToUniversalTime()
                                    if ($utcDt -ge $nowUtc.AddDays(-7)) {
                                        $retryMap[([string]$entry.key).Trim().ToLowerInvariant()] = $utcDt
                                    }
                                }
                            }
                        }
                    }
                }
            } catch {}
        }
        return [pscustomobject]@{ SyncedIds = $set; RetryMap = $retryMap; TotalUploaded = $totalUploaded }
    }
}

function Save-SyncState($State) {
    Invoke-WithStateLock {
        $arr = @($State.SyncedIds | Sort-Object)
        $retryList = @()
        foreach ($k in ($State.RetryMap.Keys | Sort-Object)) {
            $retryList += [ordered]@{
                key     = $k
                retryAt = ([DateTime]$State.RetryMap[$k]).ToString("o", [System.Globalization.CultureInfo]::InvariantCulture)
            }
        }
        $obj = [ordered]@{
            version       = 2
            updatedAt     = [DateTimeOffset]::UtcNow.ToString("o")
            totalUploaded = [int]$State.TotalUploaded
            syncedIds     = $arr
            retryLater    = $retryList
        }
        Write-JsonAtomically $StatePath ($obj | ConvertTo-Json -Depth 4)
    }
}

function Test-WaitingForRetry($RetryMap, [string]$Key) {
    if ([string]::IsNullOrWhiteSpace($Key)) { return $false }
    $k = $Key.Trim().ToLowerInvariant()
    if (-not $RetryMap.ContainsKey($k)) { return $false }
    return ([DateTime]::UtcNow -lt [DateTime]$RetryMap[$k])
}

function Set-RetryLater($RetryMap, [string]$Guid, [string]$FallbackKey) {
    $retryAt = [DateTime]::UtcNow.AddDays(1)
    if (-not [string]::IsNullOrWhiteSpace($Guid)) { $RetryMap[$Guid.ToLowerInvariant()] = $retryAt }
    if (-not [string]::IsNullOrWhiteSpace($FallbackKey)) { $RetryMap[$FallbackKey.ToLowerInvariant()] = $retryAt }
}

function Clear-RetryLater($RetryMap, [string]$Guid, [string]$FallbackKey) {
    if (-not [string]::IsNullOrWhiteSpace($Guid)) { [void]$RetryMap.Remove($Guid.ToLowerInvariant()) }
    if (-not [string]::IsNullOrWhiteSpace($FallbackKey)) { [void]$RetryMap.Remove($FallbackKey.ToLowerInvariant()) }
}

function Test-SupportedAarFileName([string]$Name) {
    $n = $Name.ToLowerInvariant()
    return ($n.EndsWith(".jsonl.gz") -or $n.EndsWith(".jsonl") -or $n.EndsWith(".html") -or $n.EndsWith(".htm") -or $n.EndsWith(".aar"))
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
$HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("SatyrAarSync-PS/1.3")
if (-not [string]::IsNullOrWhiteSpace($EffectiveToken)) {
    if (-not (Test-SafeTokenServer $EffectiveServer)) {
        throw "Refusing to send Personal Upload Token over plain HTTP to '$EffectiveServer'. Use https://."
    }
    $HttpClient.DefaultRequestHeaders.Remove("X-Satyr-Token") | Out-Null
    $HttpClient.DefaultRequestHeaders.Add("X-Satyr-Token", $EffectiveToken)
}

function Update-TokenFromSavedConfig {
    # A newer install (a freshly downloaded ZIP, or the tray app) may have saved a new token since this
    # watcher started. Use it, so a rotated token does not leave this watcher stuck on the old one.
    try {
        if (-not (Test-Path -LiteralPath $ConfigPath)) { return $false }
        $cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $saved = if ($cfg -and $cfg.token) { Unprotect-SyncToken ([string]$cfg.token) } else { "" }
        if ([string]::IsNullOrWhiteSpace($saved) -or $saved -ceq $script:EffectiveToken -or -not (Test-SafeTokenServer $EffectiveServer)) {
            return $false
        }
        $script:EffectiveToken = $saved
        $HttpClient.DefaultRequestHeaders.Remove("X-Satyr-Token") | Out-Null
        $HttpClient.DefaultRequestHeaders.Add("X-Satyr-Token", $saved)
        Write-SyncLog "Switched to the newer upload token in the saved settings."
        return $true
    } catch {
        return $false
    }
}

function Invoke-SyncPass {
    $state = Load-SyncState
    $synced = $state.SyncedIds
    $retryMap = $state.RetryMap
    $hasPending = $false
    $candidates = @()
    $folders = @($EffectiveMatchesDir, $EffectiveServerAarDir, $EffectiveHtmlDir) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }
    foreach ($dir in $folders) {
        $files = Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue | Where-Object {
            Test-SupportedAarFileName $_.Name
        } | Sort-Object LastWriteTimeUtc -Descending
        foreach ($f in $files) {
            $m = $GuidRegex.Match($f.Name)
            $guid = if ($m.Success) { $m.Groups[1].Value.ToLowerInvariant() } else { "" }
            if ($guid -and $synced.Contains($guid)) { continue }
            $key = "file:" + $f.FullName.ToLowerInvariant() + ":" + $f.Length
            if ($synced.Contains($key)) { continue }
            if ((Test-WaitingForRetry $retryMap $guid) -or (Test-WaitingForRetry $retryMap $key)) { continue }
            $candidates += [pscustomobject]@{ File = $f; Guid = $guid; FallbackKey = $key }
        }
    }

    if ($candidates.Count -eq 0) {
        return [pscustomobject]@{ Uploaded = 0; HasPending = $false }
    }

    # Batch-check match GUIDs with server before uploading large files
    $guidsToCheck = @($candidates | Where-Object { $_.Guid } | Select-Object -ExpandProperty Guid -Unique)
    for ($offset = 0; $offset -lt $guidsToCheck.Count; $offset += 250) {
        $chunk = @($guidsToCheck | Select-Object -Skip $offset -First 250)
        if ($chunk.Count -eq 0) { break }
        try {
            $bodyJson = (@{ matchIds = $chunk } | ConvertTo-Json -Compress)
            $content = New-Object System.Net.Http.StringContent($bodyJson, [System.Text.Encoding]::UTF8, "application/json")
            $resp = $HttpClient.PostAsync("$EffectiveServer/api/aar/check", $content).GetAwaiter().GetResult()
            if ([int]$resp.StatusCode -eq 401) {
                if (-not (Update-TokenFromSavedConfig)) {
                    Write-SyncLog "ERROR: Your Personal Upload Token was rejected (401). Get a new token at $EffectiveServer/auto-upload, then run Install-PowerShell-AutoStart.bat from the new pre-configured ZIP."
                }
                return [pscustomobject]@{ Uploaded = 0; HasPending = $true }
            }
            if ($resp.IsSuccessStatusCode) {
                $checkBody = $resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
                if ($checkBody -and $checkBody.existing) {
                    $skippedNow = 0
                    foreach ($ex in $checkBody.existing) {
                        if ($synced.Add(([string]$ex).ToLowerInvariant())) { $skippedNow++ }
                    }
                    if ($skippedNow -gt 0) {
                        Save-SyncState $state
                        Write-SyncLog "Skipped $skippedNow match(es) already on Satyr PMC."
                    }
                }
            }
        } catch {
            $hasPending = $true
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
            Set-RetryLater $retryMap $item.Guid $item.FallbackKey
            Save-SyncState $state
            Write-SyncLog "Skipped $($item.File.Name): larger than the 100 MiB server limit. Will retry in 24h."
            continue
        }
        if (-not (Test-FileReady $item.File $Once)) {
            $hasPending = $true
            continue
        }

        $sizeBefore = $item.File.Length
        $writeTicksBefore = $item.File.LastWriteTimeUtc.Ticks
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
                Clear-RetryLater $retryMap $item.Guid $item.FallbackKey
                $state.TotalUploaded++
                Save-SyncState $state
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
                Clear-RetryLater $retryMap $item.Guid $item.FallbackKey
                Save-SyncState $state
                Write-SyncLog "Already uploaded on server: $($item.File.Name)"
            }
            elseif ($code -eq 413 -or $code -eq 400 -or $code -eq 422) {
                $item.File.Refresh()
                if ($item.File.Exists -and ($item.File.Length -ne $sizeBefore -or $item.File.LastWriteTimeUtc.Ticks -ne $writeTicksBefore)) {
                    # File was still being flushed by Bellum while we read it — retry on next cycle instead of 24h backoff.
                    $hasPending = $true
                    Write-SyncLog "File $($item.File.Name) was still being written; will retry shortly."
                } else {
                    Set-RetryLater $retryMap $item.Guid $item.FallbackKey
                    Save-SyncState $state
                    Write-SyncLog "Skipped $($item.File.Name) (HTTP $code): will retry in 24 hours."
                }
            }
            elseif ($code -eq 401) {
                $hasPending = $true
                if (-not (Update-TokenFromSavedConfig)) {
                    Write-SyncLog "ERROR: Invalid or revoked Personal Upload Token (401)."
                }
                break
            }
            elseif ($code -eq 429 -or $code -eq 503) {
                $hasPending = $true
                Write-SyncLog "Server busy / rate limit ($code). Will retry shortly."
                break
            }
            else {
                $hasPending = $true
                Write-SyncLog "Temporary failure on $($item.File.Name) (HTTP $code): $respText"
            }
        } catch {
            $hasPending = $true
            Write-SyncLog "Upload error on $($item.File.Name): $($_.Exception.Message)"
        } finally {
            if ($fs) { $fs.Dispose() }
            if ($mp) { $mp.Dispose() }
        }
    }
    return [pscustomobject]@{ Uploaded = $uploadedNow; HasPending = $hasPending }
}

if ($Once) {
    $pass = Invoke-SyncPass
    Write-SyncLog "Done. Uploaded $($pass.Uploaded) new match(es) to $EffectiveServer."
    exit 0
}

$WatchMutex = New-Object System.Threading.Mutex($true, "Local\SatyrPmcAarSyncPsWatchMutex", [ref]$false)
$isFirstWatcher = $false
try {
    $isFirstWatcher = $WatchMutex.WaitOne(0)
} catch [System.Threading.AbandonedMutexException] {
    $isFirstWatcher = $true
}
if (-not $isFirstWatcher) {
    Write-SyncLog "Another Satyr AAR PowerShell watcher is already running in the background."
    exit 0
}

$authLabel = if ([string]::IsNullOrWhiteSpace($EffectiveToken)) { "anonymous mode (no token)" } else { "authenticated token ($($EffectiveToken.Substring(0, [Math]::Min(14, $EffectiveToken.Length)))...)" }
Write-SyncLog "Satyr AAR Auto-Uploader watching Bellum matches -> $EffectiveServer [$authLabel]"
Write-SyncLog "Matches folder: $EffectiveMatchesDir"
$lastStamp = ""
function Get-WatchedStamp {
    $folders = @($EffectiveMatchesDir, $EffectiveServerAarDir, $EffectiveHtmlDir) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_) }
    $parts = foreach ($d in $folders) {
        $di = Get-Item -LiteralPath $d -ErrorAction SilentlyContinue
        if ($di) {
            $count = 0
            $totalBytes = 0L
            $maxTicks = $di.LastWriteTimeUtc.Ticks
            foreach ($f in (Get-ChildItem -LiteralPath $d -File -ErrorAction SilentlyContinue)) {
                if (-not (Test-SupportedAarFileName $f.Name)) { continue }
                $count++
                $totalBytes += $f.Length
                if ($f.LastWriteTimeUtc.Ticks -gt $maxTicks) { $maxTicks = $f.LastWriteTimeUtc.Ticks }
            }
            "$d|$count|$totalBytes|$maxTicks"
        }
    }
    return ($parts -join ";")
}

$initialPass = Invoke-SyncPass
$lastStamp = if ($initialPass.HasPending) { "" } else { Get-WatchedStamp }

while ($true) {
    Start-Sleep -Seconds 60
    $curStamp = Get-WatchedStamp
    if ([string]::IsNullOrEmpty($lastStamp) -or ($curStamp -ne $lastStamp)) {
        $pass = Invoke-SyncPass
        $lastStamp = if ($pass.HasPending) { "" } else { Get-WatchedStamp }
    }
}