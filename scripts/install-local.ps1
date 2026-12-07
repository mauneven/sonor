param(
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"

$repoRoot   = Split-Path -Parent $PSScriptRoot
$releaseDir = Join-Path $repoRoot "app\bin\x64\Release\net8.0-windows10.0.22621.0\win-x64"
$coreDll    = Join-Path $repoRoot "core\target\release\sonor_core.dll"
$installDir = Join-Path $env:LOCALAPPDATA "Programs\Sonor"
$startMenu  = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs"
$shortcut   = Join-Path $startMenu "Sonor.lnk"

if (-not (Test-Path (Join-Path $releaseDir "Sonor.exe"))) {
    throw "Release build not found at $releaseDir. Build app\Sonor.csproj -c Release first."
}

# 1. Stop any running Sonor instance so files can be updated cleanly
Get-Process -Name "Sonor" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 350

# 2. Mirror full Release payload into %LOCALAPPDATA%\Programs\Sonor
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
$robocopyArgs = @($releaseDir, $installDir, "/MIR", "/XD", "Sonor.exe.WebView2", "/NFL", "/NDL", "/NJH", "/NJS", "/NP", "/R:3", "/W:1")
& robocopy @robocopyArgs | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with exit code $LASTEXITCODE"
}

if (Test-Path $coreDll) {
    Copy-Item -Force $coreDll (Join-Path $installDir "sonor_core.dll")
}

$installedExe = Join-Path $installDir "Sonor.exe"
$installedIco = Join-Path $installDir "Assets\Sonor.ico"
if (-not (Test-Path $installedIco)) { $installedIco = $installedExe }

# 3. Create / update Windows Start Menu shortcut (search "Sonor" or pin to Taskbar!)
$wsh = New-Object -ComObject WScript.Shell
$lnk = $wsh.CreateShortcut($shortcut)
$lnk.TargetPath       = $installedExe
$lnk.WorkingDirectory = $installDir
$lnk.IconLocation     = "$installedIco,0"
$lnk.Description      = "Sonor - Native Windows 11 YouTube Music Client"
$lnk.Save()

# 4. Write per-user uninstaller & register in Windows Apps & Features (no UAC needed)
$uninstallBat = Join-Path $installDir "uninstall.cmd"
@"
@echo off
taskkill /F /IM Sonor.exe >nul 2>&1
del /F /Q "$shortcut" >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Sonor" /f >nul 2>&1
start "" /B cmd /c "timeout /t 1 /nobreak >nul & rmdir /S /Q ""$installDir"""
"@ | Set-Content -Encoding ASCII -Path $uninstallBat

$regPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Sonor"
New-Item -Path $regPath -Force | Out-Null
$sizeKb = [int](((Get-ChildItem $installDir -Recurse -File | Measure-Object -Property Length -Sum).Sum) / 1KB)
Set-ItemProperty -Path $regPath -Name "DisplayName"          -Value "Sonor"
Set-ItemProperty -Path $regPath -Name "DisplayVersion"       -Value "0.2.0"
Set-ItemProperty -Path $regPath -Name "Publisher"            -Value "Sonor Open Source"
Set-ItemProperty -Path $regPath -Name "InstallLocation"      -Value $installDir
Set-ItemProperty -Path $regPath -Name "DisplayIcon"          -Value $installedIco
Set-ItemProperty -Path $regPath -Name "UninstallString"      -Value "`"$uninstallBat`""
Set-ItemProperty -Path $regPath -Name "NoModify"             -Value 1 -Type DWord
Set-ItemProperty -Path $regPath -Name "NoRepair"             -Value 1 -Type DWord
Set-ItemProperty -Path $regPath -Name "EstimatedSize"        -Value $sizeKb -Type DWord

Write-Host "SONOR_INSTALLED_OK -> $installedExe"
Write-Host "START_MENU_SHORTCUT -> $shortcut"

if (-not $NoLaunch) {
    $p = Start-Process -FilePath $installedExe -WorkingDirectory $installDir -PassThru
    Start-Sleep -Seconds 2
    if (Get-Process -Id $p.Id -ErrorAction SilentlyContinue) {
        Write-Host "SONOR_LAUNCHED_OK PID=$($p.Id)"
    }
}
