<#
.SYNOPSIS
Deterministic DevX runner for EtherBus (Windows/Linux .NET 10 LTS and Android TV Kotlin/Gradle).
Uses the portable toolchain under .tools/ so nothing pollutes global PATH.
#>
param(
    [Parameter(Position = 0)]
    [ValidateSet("win-test", "win-build", "win-publish", "win-msi", "android-test", "android-build", "android-publish", "test-all", "adb-deploy", "shield-mirror", "linux-docker-test", "doctor")]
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

function Invoke-WinPublish {
    $distDir = Join-Path $Root "dist\EtherBus-win-x64"
    $zipPath = Join-Path $Root "dist\EtherBus-win-x64-portable.zip"
    Remove-Item $distDir, $zipPath -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $distDir, (Join-Path $distDir "drivers") | Out-Null

    Write-Host "=== [Windows] Publishing optimized ReadyToRun EtherBus.Service (no PDBs) ===" -ForegroundColor Cyan
    dotnet publish (Join-Path $Root "windows\src\EtherBus.Service\EtherBus.Service.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false `
        -o $distDir --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host "=== [Windows] Publishing optimized ReadyToRun EtherBus.UI (no PDBs) ===" -ForegroundColor Cyan
    dotnet publish (Join-Path $Root "windows\src\EtherBus.UI\EtherBus.UI.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -p:DebugSymbols=false `
        -o $distDir --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    # Copy verified usbip-win2 runtime binaries and drivers
    $vendor = Join-Path $Root "windows\vendor\usbip-win2"
    foreach ($f in @("usbip.exe", "libusbip.dll", "resources.dll", "devnode.exe", "usb.ids")) {
        Copy-Item (Join-Path $vendor $f) $distDir -Force
    }
    Copy-Item (Join-Path $vendor "drivers\*") (Join-Path $distDir "drivers") -Force
    Copy-Item (Join-Path $Root "windows\scripts\Install-EtherBus.ps1") $distDir -Force
    Copy-Item (Join-Path $Root "windows\scripts\Uninstall-EtherBus.ps1") $distDir -Force
    Copy-Item (Join-Path $Root "LICENSE") $distDir -Force

    # Bundle HIDMaestro.Core.dll if staged in .tools/hidmaestro
    $hmDll = (Get-ChildItem (Join-Path $Tools "hidmaestro") -Recurse -Filter "HIDMaestro.Core.dll" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
    if ($hmDll) { Copy-Item $hmDll $distDir -Force }

    # Strip any stray PDBs
    Get-ChildItem $distDir -Recurse -Filter "*.pdb" | Remove-Item -Force -ErrorAction SilentlyContinue

    Compress-Archive -Path "$distDir\*" -DestinationPath $zipPath -Force
    Write-Host "Published release folder : $distDir" -ForegroundColor Green
    Write-Host "Published portable ZIP   : $zipPath" -ForegroundColor Green
}

function Invoke-AndroidTest {
    $prevPath = $env:PATH
    Set-AndroidEnv
    Write-Host "=== [Android] Running JVM unit tests ===" -ForegroundColor Cyan
    Push-Location $AndroidDir
    try {
        & .\gradlew.bat :core:test :app:testDebugUnitTest --no-daemon --console=plain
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

function Invoke-AndroidPublish {
    $prevPath = $env:PATH
    Set-AndroidEnv
    Write-Host "=== [Android] Assembling R8-optimized Release APK ===" -ForegroundColor Cyan
    Push-Location $AndroidDir
    try {
        & .\gradlew.bat assembleRelease --no-daemon --console=plain
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
        $env:PATH = $prevPath
    }

    $unsignedApk = Join-Path $AndroidDir "app\build\outputs\apk\release\app-release-unsigned.apk"
    if (-not (Test-Path $unsignedApk)) { throw "Missing $unsignedApk" }

    $distDir = Join-Path $Root "dist"
    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    $signedApk = Join-Path $distDir "EtherBus-android-release.apk"

    $keystore = Join-Path $Tools "etherbus-local-release.jks"
    $keytool = Join-Path $JdkHome "bin\keytool.exe"
    $apksigner = (Get-ChildItem (Join-Path $AndroidSdk "build-tools") -Recurse -Filter "apksigner.bat" | Select-Object -First 1).FullName
    if (-not $apksigner) { throw "apksigner.bat not found under $AndroidSdk\build-tools" }

    $passFile = Join-Path $Tools "etherbus-keystore.pass"
    if (-not (Test-Path $keystore)) {
        $genPass = -join ((48..57) + (65..90) + (97..122) | Get-Random -Count 24 | ForEach-Object { [char]$_ })
        Set-Content -Path $passFile -Value $genPass -NoNewline -Encoding ASCII
        & $keytool -genkeypair -v -keystore $keystore -storepass:file $passFile -keypass:file $passFile -alias etherbus -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=EtherBus Local, O=EtherBus" 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "keytool failed" }
    }

    $env:JAVA_HOME = $JdkHome
    & $apksigner sign --ks $keystore --ks-key-alias etherbus --ks-pass "file:$passFile" --out $signedApk $unsignedApk
    if ($LASTEXITCODE -ne 0) { throw "apksigner failed" }

    $sizeMb = [math]::Round((Get-Item $signedApk).Length / 1MB, 2)
    Write-Host "Published Release APK: $signedApk ($sizeMb MB)" -ForegroundColor Green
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

function Invoke-WinMsi {
    $propsXml = [xml](Get-Content (Join-Path $Root "windows\Directory.Build.props"))
    $ver = ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if (-not $ver) { $ver = "1.1.1" }
    $pubDir = Join-Path $Root "dist\EtherBus-win-x64"
    if (-not (Test-Path (Join-Path $pubDir "EtherBus.Service.exe"))) { Invoke-WinPublish }

    Write-Host "=== [Windows] Building WiX v5 MSI Installer (v$ver) ===" -ForegroundColor Cyan
    $wixProj = Join-Path $Root "packaging\windows\EtherBus.Installer.wixproj"
    dotnet build $wixProj -c Release "-p:EtherBusVersion=$ver" "-p:PublishDir=$pubDir" --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $msiSrc = Join-Path $Root "packaging\windows\bin\Release\EtherBus-v$ver-win-x64.msi"
    $msiDst = Join-Path $Root "dist\EtherBus-v$ver-win-x64.msi"
    Copy-Item $msiSrc $msiDst -Force
    $sizeMb = [math]::Round((Get-Item $msiDst).Length / 1MB, 2)
    Write-Host "Published WiX v5 MSI : $msiDst ($sizeMb MB)" -ForegroundColor Green
}

switch ($Task) {
    "win-test"          { Invoke-WinTest }
    "win-build"         { Invoke-WinBuild }
    "win-publish"       { Invoke-WinPublish }
    "win-msi"           { Invoke-WinMsi }
    "android-test"      { Invoke-AndroidTest }
    "android-build"     { Invoke-AndroidBuild }
    "android-publish"   { Invoke-AndroidPublish }
    "test-all"      { Invoke-WinTest; Invoke-AndroidTest }
    "adb-deploy"        { Invoke-AdbDeploy }
    "shield-mirror"     { Invoke-ShieldMirror }
    "linux-docker-test" { Invoke-LinuxDockerTest }
    "doctor"            { Invoke-Doctor }
}
