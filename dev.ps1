<#
.SYNOPSIS
Deterministic DevX runner for EtherBus (Windows/Linux .NET 10 LTS and Android TV Kotlin/Gradle).
Uses the portable toolchain under .tools/ so nothing pollutes global PATH.
#>
param(
    [Parameter(Position = 0)]
    [ValidateSet("win-test", "win-build", "android-test", "android-build", "test-all", "adb-deploy", "shield-mirror", "linux-docker-test", "doctor")]
    [string]$Task = "test-all",
    [string]$ShieldIp = "10.10.30.175"
)

$ErrorActionPreference = "Stop"
$Root = $PSScriptRoot
$Tools = Join-Path $Root ".tools"
$JdkHome = (Get-ChildItem (Join-Path $Tools "jdk") -Directory -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
$AndroidSdk = Join-Path $Tools "android-sdk"
$AdbExe = Join-Path $AndroidSdk "platform-tools\adb.exe"

$WinSlnx = Join-Path $Root "windows\EtherBus.slnx"
$AndroidDir = Join-Path $Root "android"

function Set-AndroidEnv {
    if (-not $JdkHome -or -not (Test-Path $JdkHome)) { throw "Portable JDK 21 missing under $Tools\jdk" }
    if (-not (Test-Path $AndroidSdk)) { throw "Portable Android SDK missing under $AndroidSdk" }
    $env:JAVA_HOME = $JdkHome
    $env:ANDROID_HOME = $AndroidSdk
    $env:ANDROID_SDK_ROOT = $AndroidSdk
    $env:PATH = "$JdkHome\bin;$AndroidSdk\platform-tools;$env:SystemRoot\System32;$env:SystemRoot;$env:SystemRoot\System32\WindowsPowerShell\v1.0"
}

function Invoke-WinTest {
    Write-Host "=== [Windows] Running xUnit test suite (.NET 10 LTS) ===" -ForegroundColor Cyan
    dotnet test $WinSlnx --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

function Invoke-WinBuild {
    Write-Host "=== [Windows] Building Release solution (.NET 10 LTS) ===" -ForegroundColor Cyan
    dotnet build $WinSlnx -c Release --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

function Invoke-AndroidTest {
    $prevPath = $env:PATH
    Set-AndroidEnv
    Write-Host "=== [Android] Running JVM unit tests ===" -ForegroundColor Cyan
    Push-Location $AndroidDir
    try {
        & .\gradlew.bat testDebugUnitTest --no-daemon --console=plain
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
        $env:PATH = $prevPath
    }
}

function Invoke-AndroidBuild {
    $prevPath = $env:PATH
    Set-AndroidEnv
    Write-Host "=== [Android] Assembling Debug APK ===" -ForegroundColor Cyan
    Push-Location $AndroidDir
    try {
        & .\gradlew.bat assembleDebug --no-daemon --console=plain
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
        $env:PATH = $prevPath
    }
    $apk = Join-Path $AndroidDir "app\build\outputs\apk\debug\app-debug.apk"
    if (Test-Path $apk) { Write-Host "Built APK: $apk" -ForegroundColor Green }
}

function Invoke-AdbDeploy {
    $prevPath = $env:PATH
    Set-AndroidEnv
    try {
        $apk = Join-Path $AndroidDir "app\build\outputs\apk\debug\app-debug.apk"
        if (-not (Test-Path $apk)) { Invoke-AndroidBuild }
        Write-Host "=== [ADB] Deploying debug APK to $ShieldIp`:5555 ===" -ForegroundColor Cyan
        & $AdbExe connect "$ShieldIp`:5555"
        & $AdbExe -s "$ShieldIp`:5555" install -r $apk
    } finally {
        $env:PATH = $prevPath
    }
}

function Invoke-ShieldMirror {
    Set-AndroidEnv
    $scrcpyExe = (Get-ChildItem (Join-Path $Tools "scrcpy") -Recurse -Filter "scrcpy.exe" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
    if (-not $scrcpyExe) { throw "scrcpy.exe missing under $Tools\scrcpy" }
    Write-Host "=== [scrcpy] Connecting to Shield at $ShieldIp`:5555 ===" -ForegroundColor Cyan
    $env:ADB = $AdbExe
    & $AdbExe connect "$ShieldIp`:5555"
    & $scrcpyExe --serial="$ShieldIp`:5555" --max-size=1280 --video-bit-rate=8M --no-audio --stay-awake --window-title="Shield-TV-EtherBus"
}

function Invoke-LinuxDockerTest {
    Write-Host "=== [Docker] Building Linux EtherBus.Service image (.NET 10 LTS) ===" -ForegroundColor Cyan
    docker build -f (Join-Path $Root "docker\Dockerfile.service") -t etherbus-service:dev $Root
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host "=== [Docker] Running live Linux Unix Domain Socket IPC smoke test ===" -ForegroundColor Cyan
    $cid = (docker run -d --rm --name etherbus-linux-smoke etherbus-service:dev).Trim()
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    try {
        Start-Sleep -Seconds 2
        docker exec $cid /app/EtherBus.Service --health-check
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        docker exec $cid ls -la /run/etherbus/control.sock
    } finally {
        docker stop $cid | Out-Null
    }
}

function Invoke-Doctor {
    Write-Host "=== DevX Toolchain Doctor ===" -ForegroundColor Cyan
    Write-Host "dotnet      : $((Get-Command dotnet).Source) ($(dotnet --version))"
    Write-Host "JDK 21      : $JdkHome"
    Write-Host "Android SDK : $AndroidSdk (exists: $(Test-Path $AndroidSdk))"
    Write-Host "adb         : $AdbExe (exists: $(Test-Path $AdbExe))"
    Write-Host "Git branch  : $(git -C $Root rev-parse --abbrev-ref HEAD 2>$null)"
}

switch ($Task) {
    "win-test"      { Invoke-WinTest }
    "win-build"     { Invoke-WinBuild }
    "android-test"  { Invoke-AndroidTest }
    "android-build" { Invoke-AndroidBuild }
    "test-all"      { Invoke-WinTest; Invoke-AndroidTest }
    "adb-deploy"        { Invoke-AdbDeploy }
    "shield-mirror"     { Invoke-ShieldMirror }
    "linux-docker-test" { Invoke-LinuxDockerTest }
    "doctor"            { Invoke-Doctor }
}
