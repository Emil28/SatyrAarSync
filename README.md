# Satyr PMC: Bellum AAR Auto-Uploader

The full source of the auto-uploader offered on [satyr.page/auto-upload](https://satyr.page/auto-upload).
It runs in the Windows tray and uploads your Bellum After Action Reports (AARs) to
[satyr.page](https://satyr.page) after each match, so your stats show up without you doing anything.

It's open so you can see for yourself exactly what it does before you run it.

## What it does

**Reads** only these three folders:

- `%LOCALAPPDATA%\Project_Bellum\Saved\Telemetry\Matches`: the match files Bellum writes (`.jsonl.gz`)
- `%APPDATA%\Astarte Industries\Astarte Launcher\after-action\server`: full match files the launcher downloads when you open a match there (`.jsonl.gz`)
- `%APPDATA%\Astarte Industries\Astarte Launcher\after-action\saved`: AARs you save as HTML from the launcher

**Sends** only to `https://satyr.page`:

| Request | What is sent |
|---|---|
| `GET /api/aar/token/verify` | Your Personal Upload Token, to check that it is valid |
| `POST /api/aar/check` | The IDs of your recent matches, so ones a squadmate already uploaded are skipped |
| `POST /api/aar/upload` | The AAR file of a match the site doesn't have yet |
| `POST /api/telemetry/maps/check`, `POST /api/telemetry/maps/…` | Bellum's map files, only when a token is set |
| `POST /api/telemetry/matches/{id}/raw` | The same match file again, kept as a backup copy, after a successful upload |

It refuses to send your token over plain `http://`.

**Writes** only:

- Its own settings and list of uploaded matches, in `%LOCALAPPDATA%\SatyrPMC\AarSync`.
  Your token is encrypted there with Windows DPAPI, so only your Windows account can read it.
- One entry under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, **only if** you turn on
  "start with Windows". Turning it off removes the entry.

**It does not** read any other files, talk to any other server, need admin rights, or install anything else.

## Got a new token?

When you make a new token (**Rotate Token** on [satyr.page/auto-upload](https://satyr.page/auto-upload) or
`/upload-token` in Discord), the old one stops working at once on every PC. Then either:

- paste the new token into the app and click **Save & Verify**, or
- download the new pre-configured ZIP and start the `SatyrAarSync.exe` inside it, even while the app is already
  running in the tray.

A token from a ZIP replaces the saved one only after satyr.page confirms that it works, so starting an old ZIP
folder never brings back a token that was switched off. If satyr.page rejects your token anyway, the app tells
you with a tray notification instead of failing quietly.

## Check that the download matches this code

Each [release](../../releases) is built by GitHub Actions from this repository's code; you can see the build log
on the [Actions](../../actions) tab. The release notes list the `.exe`'s SHA-256 hash, and the
[Auto-Upload page](https://satyr.page/auto-upload) shows the hash of the file it serves.

To check a file you downloaded, run this in PowerShell:

```powershell
Get-FileHash .\SatyrAarSync.exe -Algorithm SHA256
```

and compare the result with the hash on the release.

## Build it yourself

You need the [.NET SDK](https://dotnet.microsoft.com/download) (8 or newer). The program itself targets
.NET Framework 4.8, which is already part of Windows 10 and 11.

```
dotnet build src/SatyrAarSync.csproj -c Release -o out
```

## PowerShell version

[`Satyr-AarSync.ps1`](Satyr-AarSync.ps1) does the same job as a plain-text script, for anyone who prefers to
read every line before running it. Run it with `-Once` to upload once and exit, or `-Watch` to keep watching.

## Questions or problems

Ask in the Satyr PMC Discord, or open an issue here.
