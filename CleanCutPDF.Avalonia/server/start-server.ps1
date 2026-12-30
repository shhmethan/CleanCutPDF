<#
Runs the CleanCutPDF server on this computer for as long as this window is open.

Tailscale Funnel (on this computer only) gives it a public https address, so CleanCutPDF can reach it
from any computer. Nobody else needs Tailscale. Closing the window takes the server offline; the app
keeps what people send and delivers it the next time.

  -LocalOnly   no public address, for trying things out
  -SetToken    enter a new GitHub token
  -NoBrowser   do not open the admin page
#>
param([switch]$LocalOnly, [switch]$SetToken, [switch]$NoBrowser, [string]$Tailscale = "$env:ProgramFiles\Tailscale\tailscale.exe")

# Keep this file plain ASCII: Windows PowerShell 5.1 misreads anything else.
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'CleanCutPDF.Server'
$props = Join-Path $PSScriptRoot '..\Directory.Build.props'
$data = $env:CleanCut__DataDirectory
if (-not $data) { $data = Join-Path $env:USERPROFILE '.cleancutpdf-server' }
$tokenFile = Join-Path $data 'github-token.txt'
$firstRun = -not (Test-Path (Join-Path $data 'admin.json'))

Write-Host 'Building the server...'
dotnet build $project -c Release --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'The server could not be built.' }
$server = Join-Path $project 'bin\Release\net10.0\CleanCutPDF.Server.dll'

if ($firstRun) {
    Write-Host "`nFirst start: choose the password for the admin page."
    do { dotnet $server set-password } while ($LASTEXITCODE -ne 0)
}

if ($firstRun -or $SetToken) {
    Write-Host "`nTo approve real licenses the server needs a GitHub token (see server\README.md)."
    # Read from the clipboard: Ctrl+V into a hidden prompt enters one invisible character in some terminals.
    while ((Read-Host 'Copy the token on GitHub, then press Enter here (or type s and Enter to skip)') -ne 's') {
        $token = "$(Get-Clipboard -Raw)".Trim()
        if ($token -match '^(github_pat_|ghp_)\w{20,}$') {
            # Encrypted by Windows: only this Windows account on this computer can read it.
            New-Item -ItemType Directory -Force $data | Out-Null
            ConvertTo-SecureString $token -AsPlainText -Force | ConvertFrom-SecureString | Set-Content -Encoding ASCII $tokenFile
            Write-Host "Token saved ($($token.Length) characters)." -ForegroundColor Green
            break
        }
        Write-Host 'The clipboard does not hold a GitHub token (it starts with github_pat_). Copy it again.' -ForegroundColor Yellow
    }
    $token = $null
}

if (Test-Path $tokenFile) {
    $secure = ConvertTo-SecureString (Get-Content $tokenFile)
    $env:CLEANCUT_GITHUB_TOKEN = (New-Object Net.NetworkCredential '', $secure).Password
    $env:CleanCut__Publisher = 'GitHub'
} else {
    $env:CleanCut__Publisher = 'File'
    Write-Host "`nNo GitHub token: feedback works, but approved licenses go into a test list and will not unlock" -ForegroundColor Yellow
    Write-Host 'anyone''s app. Run this script with -SetToken to change that.' -ForegroundColor Yellow
}

$funnel = $null
$disconnect = $false
try {
    if (-not $LocalOnly) {
        if (-not (Test-Path $Tailscale)) { throw 'Tailscale is not installed on this computer. Get it from https://tailscale.com/download, or use -LocalOnly.' }
        $status = (& $Tailscale status --json | Out-String) | ConvertFrom-Json
        if ($status.BackendState -ne 'Running') {
            Write-Host "`nConnecting Tailscale..."
            & $Tailscale up
            if ($LASTEXITCODE -ne 0) { throw 'Tailscale could not connect.' }
            $disconnect = $true
            $status = (& $Tailscale status --json | Out-String) | ConvertFrom-Json
        }

        $name = "$($status.Self.DNSName)".TrimEnd('.')
        if (-not $name) { throw 'Tailscale gave this computer no name. Turn on MagicDNS in the Tailscale admin console.' }
        $address = "https://$name/"
        $env:CleanCut__BehindProxy = 'true'
        $env:AllowedHosts = "localhost;127.0.0.1;[::1];$name"

        Write-Host "`nPublic address: $address" -ForegroundColor Green
        $text = [IO.File]::ReadAllText($props)
        if (-not $text.Contains("<CleanCutServerUrl>$address</CleanCutServerUrl>")) {
            Write-Host 'The app does not have this address yet. It becomes part of the app and of the public repository.'
            if ((Read-Host 'Put it into Directory.Build.props now? (y/n)') -eq 'y') {
                $text = [regex]::Replace($text, '<CleanCutServerUrl>[^<]*</CleanCutServerUrl>', "<CleanCutServerUrl>$address</CleanCutServerUrl>")
                [IO.File]::WriteAllText($props, $text, (New-Object Text.UTF8Encoding $false))
                Write-Host 'Done. Build a new installer so the app gets it: packaging\build-installer.ps1 -WriteManifest'
            }
        }

        # Not --bg: the public address must end with this window. The first time, this prints a link to allow Funnel.
        $funnel = Start-Process $Tailscale -ArgumentList 'funnel', '5080' -NoNewWindow -PassThru
    }

    if (-not $NoBrowser) {
        # After the server has had a moment to start.
        Start-Process powershell -WindowStyle Hidden -ArgumentList '-NoProfile', '-Command', 'Start-Sleep 3; Start-Process http://127.0.0.1:5080/admin/'
    }

    Write-Host "`nThe server is starting. Admin page (on this computer only): http://127.0.0.1:5080/admin/"
    Write-Host "Leave this window open. Ctrl+C or closing it takes the server offline.`n"
    dotnet $server --contentRoot (Split-Path $server)
} finally {
    $env:CLEANCUT_GITHUB_TOKEN = $null
    if ($funnel -and -not $funnel.HasExited) { Stop-Process -Id $funnel.Id -ErrorAction SilentlyContinue }
    if ($disconnect) { & $Tailscale down }
}
