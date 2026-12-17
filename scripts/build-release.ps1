<#
.SYNOPSIS
    Builds production release artifacts for PocketPad.

.DESCRIPTION
    1. Runs all PC unit tests (unless -SkipTests is passed).
    2. Publishes a self-contained single-file Windows x64 PocketPad.exe to dist/PocketPad-win-x64/.
    3. Bundles Android platform-tools (adb.exe + AdbWinApi.dll + AdbWinUsbApi.dll) into dist/PocketPad-win-x64/adb/.
    4. Creates a portable archive dist/PocketPad-win-x64.zip (unless -NoZip is passed).
    5. Compiles dist/PocketPad-Setup-1.0.0.exe if Inno Setup 6 (ISCC.exe) is installed.
    6. Optionally builds the standalone release Android APK to dist/PocketPad.apk (-IncludeAndroid).
#>
[CmdletBinding()]
param(
    [switch]$IncludeAndroid,
    [switch]$SkipTests,
    [switch]$NoZip,
    [string]$AdbSourceDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$pcSln = Join-Path $repoRoot "pc\OsuTouchpad.sln"
$settingsCsproj = Join-Path $repoRoot "pc\OsuTouchpad.Settings\OsuTouchpad.Settings.csproj"
$distRoot = Join-Path $repoRoot "dist"
$winOutDir = Join-Path $distRoot "PocketPad-win-x64"
$adbOutDir = Join-Path $winOutDir "adb"
$issPath = Join-Path $repoRoot "installer\PocketPad.iss"

function Find-AdbDirectory {
    param([string]$ExplicitDir)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitDir) -and (Test-Path (Join-Path $ExplicitDir "adb.exe"))) {
        return $ExplicitDir
    }

    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Android\Sdk\platform-tools"),
        $(if ($env:ANDROID_HOME) { Join-Path $env:ANDROID_HOME "platform-tools" }),
        $(if ($env:ANDROID_SDK_ROOT) { Join-Path $env:ANDROID_SDK_ROOT "platform-tools" })
    )

    foreach ($dir in $candidates) {
        if ($dir -and (Test-Path (Join-Path $dir "adb.exe"))) {
            return $dir
        }
    }

    $cmd = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return Split-Path -Parent $cmd.Source
    }

    return $null
}

function Find-InnoSetupCompiler {
    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    )

    foreach ($path in $candidates) {
        if ($path -and (Test-Path $path)) {
            return $path
        }
    }

    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    return $null
}

Write-Host "=== PocketPad Production Build ===" -ForegroundColor Cyan
Write-Host "Repo root: $repoRoot"

if (-not $SkipTests) {
    Write-Host "`n[1/5] Running PC unit tests..." -ForegroundColor Yellow
    dotnet test $pcSln -c Release -nr:false
    if ($LASTEXITCODE -ne 0) {
        throw "Unit tests failed with exit code $LASTEXITCODE."
    }
}
else {
    Write-Host "`n[1/5] Skipping unit tests (-SkipTests)." -ForegroundColor DarkGray
}

Write-Host "`n[2/5] Publishing self-contained PocketPad.exe (win-x64)..." -ForegroundColor Yellow
if (Test-Path $winOutDir) {
    Remove-Item -Recurse -Force $winOutDir
}
New-Item -ItemType Directory -Force -Path $winOutDir | Out-Null

dotnet publish $settingsCsproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -nr:false `
    -o $winOutDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# Remove stray runtimeconfig emitted from referenced Exe project OsuTouchpad.Receiver.
$strayRuntimeConfig = Join-Path $winOutDir "OsuTouchpad.Receiver.runtimeconfig.json"
if (Test-Path $strayRuntimeConfig) {
    Remove-Item -Force $strayRuntimeConfig
}

Write-Host "`n[3/5] Bundling Android ADB platform-tools..." -ForegroundColor Yellow
$adbDir = Find-AdbDirectory -ExplicitDir $AdbSourceDir
if (-not $adbDir) {
    throw "Could not locate adb.exe. Install Android Platform-Tools or pass -AdbSourceDir <path>."
}

New-Item -ItemType Directory -Force -Path $adbOutDir | Out-Null
$requiredAdbFiles = @("adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll")
foreach ($file in $requiredAdbFiles) {
    $src = Join-Path $adbDir $file
    if (-not (Test-Path $src)) {
        throw "Missing required ADB file: $src"
    }
    Copy-Item -Force $src (Join-Path $adbOutDir $file)
}

$noticeSrc = Join-Path $adbDir "NOTICE.txt"
if (Test-Path $noticeSrc) {
    Copy-Item -Force $noticeSrc (Join-Path $adbOutDir "NOTICE.txt")
}
Write-Host "Bundled ADB from: $adbDir"

if (-not $NoZip) {
    Write-Host "`n[4/5] Creating portable zip archive..." -ForegroundColor Yellow
    $zipPath = Join-Path $distRoot "PocketPad-win-x64.zip"
    if (Test-Path $zipPath) {
        Remove-Item -Force $zipPath
    }
    Compress-Archive -Path (Join-Path $winOutDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host "Created: $zipPath"
}
else {
    Write-Host "`n[4/5] Skipping portable zip (-NoZip)." -ForegroundColor DarkGray
}

Write-Host "`n[5/5] Building Windows installer (Inno Setup 6)..." -ForegroundColor Yellow
$iscc = Find-InnoSetupCompiler
if ($iscc) {
    & $iscc $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compiler failed with exit code $LASTEXITCODE."
    }
}
else {
    Write-Host "Inno Setup 6 (ISCC.exe) not found — skipped Setup .exe compilation." -ForegroundColor DarkYellow
    Write-Host "Install Inno Setup 6 (winget install JRSoftware.InnoSetup) and re-run to build dist\PocketPad-Setup-1.0.0.exe." -ForegroundColor DarkYellow
}

if ($IncludeAndroid) {
    Write-Host "`n[Android] Building standalone release APK..." -ForegroundColor Yellow
    if (-not $env:JAVA_HOME -and (Test-Path "C:\Program Files\Android\Android Studio\jbr")) {
        $env:JAVA_HOME = "C:\Program Files\Android\Android Studio\jbr"
    }
    if (-not $env:ANDROID_HOME -and (Test-Path "$env:LOCALAPPDATA\Android\Sdk")) {
        $env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
    }
    if ($env:JAVA_HOME) {
        $env:PATH = "$env:JAVA_HOME\bin;$env:PATH"
    }

    $androidDir = Join-Path $repoRoot "app\android"
    Push-Location $androidDir
    try {
        & .\gradlew.bat assembleRelease --no-daemon
        if ($LASTEXITCODE -ne 0) {
            throw "Gradle assembleRelease failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }

    $apkSrc = Join-Path $androidDir "app\build\outputs\apk\release\app-release.apk"
    $apkDst = Join-Path $distRoot "PocketPad.apk"
    Copy-Item -Force $apkSrc $apkDst
    Write-Host "Created: $apkDst"
}

Write-Host "`n=== Release artifacts in $distRoot ===" -ForegroundColor Green
Get-ChildItem $distRoot | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
