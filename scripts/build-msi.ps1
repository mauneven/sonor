param(
    [string]$Version = "0.2.0.0",
    [string]$OutPath = (Join-Path ([Environment]::GetFolderPath("Desktop")) "Sonor-Setup-x64.msi")
)

$ErrorActionPreference = "Stop"

$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$env:PATH = "$env:DOTNET_ROOT;$env:USERPROFILE\.dotnet\tools;$env:PATH"

$repoRoot   = Split-Path -Parent $PSScriptRoot
$releaseDir = Join-Path $repoRoot "app\bin\x64\Release\net8.0-windows10.0.22621.0\win-x64"
$coreDll    = Join-Path $repoRoot "core\target\release\sonor_core.dll"
$iconPath   = Join-Path $repoRoot "app\Assets\Sonor.ico"
$wxsPath    = Join-Path $repoRoot "installer\Sonor.wxs"
$licenseRtf = Join-Path $repoRoot "installer\License.rtf"
$stageDir   = Join-Path $repoRoot "installer\obj\stage"

if (-not (Test-Path (Join-Path $releaseDir "Sonor.exe"))) {
    throw "Release build not found at $releaseDir. Build app\Sonor.csproj -c Release first."
}

if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

# Stage clean self-contained payload (no debug symbols, caches, logs, Store Upload subdirs, or session files)
$robocopyArgs = @($releaseDir, $stageDir, "/E", "/XD", "Sonor.exe.WebView2", "Upload", "AppX", "/XF", "*.pdb", "*.log", "*.dpapi", "*.json.bak", "*.msix", "*.msixupload", "/NFL", "/NDL", "/NJH", "/NJS", "/NP")
& robocopy @robocopyArgs | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

if (Test-Path $coreDll) {
    Copy-Item -Force $coreDll (Join-Path $stageDir "sonor_core.dll")
}

# Sanity check: zero secrets / session files / pdbs
$bad = Get-ChildItem $stageDir -Recurse -File | Where-Object { $_.Name -match "session\.dpapi|\.pdb$|\.log$" }
if ($bad) { throw "Unexpected file in staged payload: $($bad.FullName -join ', ')" }

$outDir = Split-Path -Parent $OutPath
if ($outDir -and -not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}
if (Test-Path $OutPath) { Remove-Item -Force $OutPath }

& wix build $wxsPath `
    -arch x64 `
    -ext WixToolset.UI.wixext `
    -ext WixToolset.Util.wixext `
    -d "ProductVersion=$Version" `
    -d "PayloadDir=$stageDir" `
    -d "IconPath=$iconPath" `
    -d "LicensePath=$licenseRtf" `
    -o $OutPath

if ($LASTEXITCODE -ne 0) {
    throw "wix build failed with exit code $LASTEXITCODE"
}

Remove-Item -Recurse -Force (Join-Path $repoRoot "installer\obj") -ErrorAction SilentlyContinue

$msi = Get-Item $OutPath
Write-Host "MSI_BUILT_OK=$($msi.FullName)"
Write-Host ("MSI_SIZE_MB={0:N2}" -f ($msi.Length / 1MB))
