@echo off
setlocal EnableExtensions
chcp 65001 >nul

set "SRC_DIR=%~dp0"
set "ROOT_DIR=%SRC_DIR%.."

call "%SRC_DIR%build.bat" --no-pause
if %errorlevel% neq 0 exit /b %errorlevel%

powershell -NoProfile -ExecutionPolicy Bypass -Command "$root=(Resolve-Path '%ROOT_DIR%').Path; $m=[regex]::Match([IO.File]::ReadAllText((Join-Path $root 'src\Core\UpdatesService.cs')), 'CurrentAppVersion\s*=\s*\"([^\"]+)\"'); $ver=if($m.Success){$m.Groups[1].Value}else{'v1.5.0'}; $outDir=Join-Path $root 'release'; [void](New-Item -ItemType Directory -Force -Path $outDir); $zipPath=Join-Path $outDir ('RouteUtility-FK-CLI-' + $ver + '.zip'); $stage=Join-Path $env:TEMP ('zfk_pack_' + [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()); [void](New-Item -ItemType Directory -Force -Path $stage); try { Copy-Item (Join-Path $root 'ZapretFK.bat') $stage; Copy-Item (Join-Path $root 'README.md') $stage; foreach($d in @('app','bin','data','lists','lua','scripts','strategies')){ $s=Join-Path $root $d; if(Test-Path $s){ Copy-Item $s $stage -Recurse } }; Remove-Item (Join-Path $stage 'app\*.pdb') -Force -ErrorAction SilentlyContinue; if(Test-Path $zipPath){ Remove-Item $zipPath -Force }; Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -CompressionLevel Optimal; Write-Host ('Release ZIP created: ' + $zipPath) } finally { Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue }"
exit /b %errorlevel%
