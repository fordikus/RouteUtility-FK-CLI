<#
.SYNOPSIS
    Downloads and installs the latest release of RouteUtility-FK CLI for Windows.
.EXAMPLE
    irm https://raw.githubusercontent.com/fordikus/RouteUtility-FK-CLI/main/install.ps1 | iex
#>
function Install-RouteUtilityCli {
    [CmdletBinding()]
    param(
        [string]$InstallDir = '',
        [switch]$NoShortcut,
        [switch]$NoLaunch
    )

    $ErrorActionPreference = 'Stop'
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

    $repo = 'fordikus/RouteUtility-FK-CLI'
    $headers = @{ 'User-Agent' = 'RouteUtility-FK-CLI-Installer/1.0' }

    Write-Host ''
    Write-Host '  RouteUtility-FK CLI Installer' -ForegroundColor Cyan
    Write-Host '  ----------------------------------------' -ForegroundColor DarkGray

    $tag = $null
    $assetUrl = $null

    # 1. Try GitHub Releases REST API
    try {
        $rel = Invoke-RestMethod -Uri "https://api.github.com/repos/$repo/releases/latest" -Headers $headers -TimeoutSec 15
        if ($rel -and $rel.tag_name) {
            $tag = [string]$rel.tag_name
            $zipAsset = $rel.assets | Where-Object { $_.name -match '\.zip$' } | Select-Object -First 1
            if (-not $zipAsset) {
                $zipAsset = $rel.assets | Select-Object -First 1
            }
            if ($zipAsset) {
                $assetUrl = [string]$zipAsset.browser_download_url
            }
        }
    }
    catch {
        # Fallback to HTML endpoint below (handles GitHub API rate limits)
    }

    # 2. Fallback to GitHub Releases HTML + expanded_assets
    if (-not $assetUrl) {
        $resp = $null
        try {
            $latestReq = [System.Net.HttpWebRequest]::Create("https://github.com/$repo/releases/latest")
            $latestReq.UserAgent = 'RouteUtility-FK-CLI-Installer/1.0'
            $latestReq.AllowAutoRedirect = $true
            $latestReq.Timeout = 15000
            $resp = $latestReq.GetResponse()
            $finalUri = $resp.ResponseUri.AbsoluteUri
            if ($finalUri -match '/releases/tag/([^/?#]+)') {
                $tag = $matches[1]
                $expandedUrl = "https://github.com/$repo/releases/expanded_assets/$tag"
                $html = (Invoke-WebRequest -Uri $expandedUrl -Headers $headers -UseBasicParsing -TimeoutSec 15).Content
                $escapedRepo = [regex]::Escape($repo)
                $m = [regex]::Match($html, "href=`"(/${escapedRepo}/releases/download/[^`"]+\.zip)`"")
                if ($m.Success) {
                    $assetUrl = 'https://github.com' + $m.Groups[1].Value
                }
            }
        }
        catch {
        }
        finally {
            if ($resp) {
                $resp.Dispose()
            }
        }
    }

    if (-not $assetUrl) {
        Write-Host "  [!] No published release archive (.zip) found in https://github.com/$repo/releases" -ForegroundColor Yellow
        return
    }

    Write-Host "  Version : $tag" -ForegroundColor Gray

    $tempRoot = Join-Path $env:TEMP ("routeutility_install_" + [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())
    $zipPath = Join-Path $tempRoot 'release.zip'
    $extractDir = Join-Path $tempRoot 'extract'

    try {
        New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
        New-Item -ItemType Directory -Path $extractDir -Force | Out-Null

        Write-Host '  Downloading release archive...' -ForegroundColor Cyan
        Invoke-WebRequest -Uri $assetUrl -OutFile $zipPath -Headers $headers -UseBasicParsing -TimeoutSec 60

        Write-Host '  Extracting package...' -ForegroundColor Cyan
        Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

        $sourceDir = $extractDir
        $subDirs = @(Get-ChildItem -Path $extractDir -Directory)
        $topFiles = @(Get-ChildItem -Path $extractDir -File)
        if ($topFiles.Count -eq 0 -and $subDirs.Count -eq 1) {
            $sourceDir = $subDirs[0].FullName
        }

        $srcBat = Get-ChildItem -Path $sourceDir -Filter '*.bat' -File -ErrorAction SilentlyContinue | Select-Object -First 1
        $baseProduct = if ($srcBat) { $srcBat.BaseName } else { 'RouteUtility-FK' }
        $displayTitle = ($baseProduct -creplace '([a-z])([A-Z])', '$1 $2') + ' CLI'
        $targetDir = if ([string]::IsNullOrWhiteSpace($InstallDir)) {
            Join-Path $env:LOCALAPPDATA ($baseProduct + '-CLI')
        } else {
            $InstallDir
        }

        Write-Host "  Target  : $targetDir" -ForegroundColor Gray
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
        $resolvedInstall = (Resolve-Path $targetDir).Path.TrimEnd('\')

        # Stop any active services/processes running out of the target folder before replacing files
        try {
            $runningSvcs = Get-CimInstance Win32_Service -ErrorAction SilentlyContinue |
                Where-Object { $_.State -eq 'Running' -and $_.PathName -and $_.PathName.IndexOf($resolvedInstall, [StringComparison]::OrdinalIgnoreCase) -ge 0 }
            foreach ($svc in $runningSvcs) {
                Stop-Service -Name $svc.Name -Force -ErrorAction SilentlyContinue
            }
        }
        catch {
        }

        try {
            Get-Process -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -and $_.Path.StartsWith($resolvedInstall, [StringComparison]::OrdinalIgnoreCase) } |
                Stop-Process -Force -ErrorAction SilentlyContinue
        }
        catch {
        }

        Write-Host '  Installing files...' -ForegroundColor Cyan
        $robocopyArgs = @("`"$sourceDir`"", "`"$resolvedInstall`"", '/E', '/R:3', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS', '/NP', '/XF', '*-config.json', '*-user.txt')
        $rcProc = Start-Process -FilePath 'robocopy.exe' -ArgumentList $robocopyArgs -Wait -PassThru -NoNewWindow
        if ($rcProc.ExitCode -ge 8) {
            throw "File copy failed (robocopy exit code $($rcProc.ExitCode))."
        }

        $appDir = Join-Path $resolvedInstall 'app'
        $exeItem = if (Test-Path $appDir) { Get-ChildItem -Path $appDir -Filter '*.exe' -File -ErrorAction SilentlyContinue | Select-Object -First 1 } else { $null }
        $batItem = Get-ChildItem -Path $resolvedInstall -Filter '*.bat' -File -ErrorAction SilentlyContinue | Select-Object -First 1
        $exePath = if ($exeItem) { $exeItem.FullName } else { $null }
        $launchTarget = if ($batItem) { $batItem.FullName } else { $exePath }

        if (-not $NoShortcut -and $launchTarget -and (Test-Path $launchTarget)) {
            try {
                $desktop = [Environment]::GetFolderPath('Desktop')
                if ($desktop -and (Test-Path $desktop)) {
                    $wsh = New-Object -ComObject WScript.Shell
                    $lnk = $wsh.CreateShortcut((Join-Path $desktop ($displayTitle + '.lnk')))
                    $lnk.TargetPath = $launchTarget
                    $lnk.WorkingDirectory = $resolvedInstall
                    if ($exePath -and (Test-Path $exePath)) {
                        $lnk.IconLocation = "$exePath,0"
                    }
                    $lnk.Save()
                    Write-Host "  Desktop shortcut created: $displayTitle" -ForegroundColor Green
                }
            }
            catch {
            }
        }

        Write-Host "  Installed successfully to: $resolvedInstall" -ForegroundColor Green

        if (-not $NoLaunch -and $launchTarget -and (Test-Path $launchTarget)) {
            Write-Host "  Starting $displayTitle..." -ForegroundColor Cyan
            Start-Process -FilePath $launchTarget -WorkingDirectory $resolvedInstall
        }
    }
    finally {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Install-RouteUtilityCli
