<#
.SYNOPSIS
Deterministic DevX runner for EtherBus (Windows/Linux .NET 10 LTS and Android TV Kotlin/Gradle).
Uses the portable toolchain under .tools/ so nothing pollutes global PATH.
#>
param(
    [Parameter(Position = 0)]
    [ValidateSet("win-test", "win-build", "win-publish", "win-msi", "win-bundle", "android-test", "android-build", "android-publish", "test-all", "style-check", "style-fix", "adb-deploy", "shield-mirror", "linux-docker-test", "linux-docker-clean", "hil-pi", "doctor")]
    [string]$Task = "test-all",
    [string]$ShieldIp = "",
    [string]$Version = "",
    [switch]$KeepImage,
    [switch]$PruneBuildCache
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

function Invoke-Style {
    param([switch]$Fix)

    $formatArgs = @("--no-restore", "--verbosity", "minimal")
    if (-not $Fix) { $formatArgs += "--verify-no-changes" }
    foreach ($project in @($WinSlnx, (Join-Path $Root "packaging\windows\CustomActions\EtherBus.CustomActions.csproj"))) {
        dotnet format $project @formatArgs
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    $folderArgs = $formatArgs | Where-Object { $_ -ne "--no-restore" }
    dotnet format whitespace --folder (Join-Path $Root "windows\scripts") --include Monitor-Gamepads.cs @folderArgs
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Set-AndroidEnv
    Push-Location $AndroidDir
    try {
        [string[]]$gradleTasks = if ($Fix) { @("spotlessApply") } else { @("spotlessCheck", ":app:lintDebug") }
        & .\gradlew.bat @gradleTasks --no-daemon --console=plain
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
    }
}

function Resolve-WindowsVersion {
    param([switch]$RequireMsiNumeric)

    $ver = if (-not [string]::IsNullOrWhiteSpace($Version)) {
        $Version.Trim()
    } else {
        $propsXml = [xml](Get-Content (Join-Path $Root "windows\Directory.Build.props"))
        ($propsXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    }
    if (-not $ver) { throw "Missing release version in windows\Directory.Build.props" }
    if ($RequireMsiNumeric -and $ver -notmatch '^\d+\.\d+\.\d+$') {
        throw "Windows MSI version '$ver' must be numeric Major.Minor.Build (e.g. 2.4.92) for WiX ICE24 compliance."
    }
    return $ver
}

function Invoke-WinPublish {
    $ver = Resolve-WindowsVersion
    $distDir = Join-Path $Root "dist\EtherBus-win-x64"
    $zipPath = Join-Path $Root "dist\EtherBus-win-x64-portable.zip"
    Remove-Item $distDir, $zipPath -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $distDir, (Join-Path $distDir "drivers") | Out-Null

    Write-Host "=== [Windows] Publishing optimized ReadyToRun EtherBus.Service v$ver (no PDBs) ===" -ForegroundColor Cyan
    dotnet publish (Join-Path $Root "windows\src\EtherBus.Service\EtherBus.Service.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=true -p:DebugType=none -p:DebugSymbols=false `
        "-p:Version=$ver" `
        -o $distDir --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host "=== [Windows] Publishing optimized ReadyToRun EtherBus.UI v$ver (no PDBs) ===" -ForegroundColor Cyan
    dotnet publish (Join-Path $Root "windows\src\EtherBus.UI\EtherBus.UI.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -p:DebugSymbols=false `
        "-p:Version=$ver" `
        -o $distDir --nologo --verbosity minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    # Copy verified usbip-win2 runtime binaries and drivers
    $vendor = Join-Path $Root "windows\vendor\usbip-win2"
    foreach ($f in @("usbip.exe", "libusbip.dll", "resources.dll", "usb.ids")) {
        Copy-Item (Join-Path $vendor $f) $distDir -Force
    }
    Copy-Item (Join-Path $vendor "drivers\*") (Join-Path $distDir "drivers") -Force
    Copy-Item (Join-Path $Root "windows\scripts\Install-EtherBus.ps1") $distDir -Force
    Copy-Item (Join-Path $Root "windows\scripts\Uninstall-EtherBus.ps1") $distDir -Force
    Copy-Item (Join-Path $Root "LICENSE") $distDir -Force
    Copy-Item (Join-Path $Root "THIRD-PARTY-NOTICES.md") $distDir -Force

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
    if ([string]::IsNullOrWhiteSpace($ShieldIp)) { throw "Specify -ShieldIp with the address of the device you want to deploy to." }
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
    if ([string]::IsNullOrWhiteSpace($ShieldIp)) { throw "Specify -ShieldIp with the address of the device you want to mirror." }
    Set-AndroidEnv
    $scrcpyExe = (Get-ChildItem (Join-Path $Tools "scrcpy") -Recurse -Filter "scrcpy.exe" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
    if (-not $scrcpyExe) { throw "scrcpy.exe missing under $Tools\scrcpy" }
    Write-Host "=== [scrcpy] Connecting to Shield at $ShieldIp`:5555 ===" -ForegroundColor Cyan
    $env:ADB = $AdbExe
    & $AdbExe connect "$ShieldIp`:5555"
    & $scrcpyExe --serial="$ShieldIp`:5555" --max-size=1280 --video-bit-rate=8M --no-audio --stay-awake --window-title="Shield-TV-EtherBus"
}

function Invoke-LinuxDockerTest {
    $prevBuildKit = $env:DOCKER_BUILDKIT
    $env:DOCKER_BUILDKIT = "1"
    $dockerfile = Join-Path $Root "docker\Dockerfile.service"
    $runId = [Guid]::NewGuid().ToString("N").Substring(0, 12)
    $smokeTag = "etherbus-service:smoke-$runId"
    $builtSmokeImage = $false

    try {
        Write-Host "=== [Docker] Running Linux .NET 10 unit tests (cacheonly, run=$runId) ===" -ForegroundColor Cyan
        docker build --progress=plain -f $dockerfile --target tests `
            --build-arg "ETHERBUS_TEST_RUN_ID=$runId" `
            --output type=cacheonly $Root
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Write-Host "=== [Docker] Running Debian package, shellcheck, lintian & systemd checks (cacheonly, run=$runId) ===" -ForegroundColor Cyan
        docker build --progress=plain -f $dockerfile --target package-checks `
            --build-arg "ETHERBUS_TEST_RUN_ID=$runId" `
            --output type=cacheonly $Root
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

        Write-Host "=== [Docker] Building ephemeral runtime smoke image ($smokeTag) ===" -ForegroundColor Cyan
        docker build -f $dockerfile --target runtime `
            --build-arg "ETHERBUS_EPHEMERAL=true" `
            -t $smokeTag $Root
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        $builtSmokeImage = $true

        Write-Host "=== [Docker] Running live Linux Unix Domain Socket IPC smoke test ===" -ForegroundColor Cyan
        & (Join-Path $Root "docker\smoke-test.ps1") -Image $smokeTag
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        if ($builtSmokeImage -and -not $KeepImage) {
            docker image rm -f $smokeTag 2>$null | Out-Null
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Failed to remove ephemeral Docker image '$smokeTag'; run '.\dev.ps1 linux-docker-clean'."
            }
        }
        # Clean only dangling ephemeral EtherBus images left by interrupted runs; never touch unrelated images.
        docker image prune --force --filter "label=com.etherbus.ephemeral=true" 2>$null | Out-Null
        $env:DOCKER_BUILDKIT = $prevBuildKit
    }
}

function Invoke-LinuxDockerClean {
    Write-Host "=== [Docker] Cleaning ephemeral EtherBus test containers and images ===" -ForegroundColor Cyan
    $containers = @(docker ps -aq --filter "label=com.etherbus.ephemeral=true" 2>$null | Where-Object { $_ })
    if ($containers.Count -gt 0) {
        docker rm -f @containers | Out-Null
    }
    $images = @(docker images -q --filter "label=com.etherbus.ephemeral=true" 2>$null | Select-Object -Unique | Where-Object { $_ })
    if ($images.Count -gt 0) {
        docker image rm -f @images | Out-Null
    }
    # Also remove legacy dev/smoke etherbus-service tags created before labels existed.
    $legacyRefs = @(docker images --format "{{.Repository}}:{{.Tag}}" "etherbus-service" 2>$null | Where-Object { $_ -and ($_ -eq "etherbus-service:dev" -or $_ -like "etherbus-service:smoke-*") })
    if ($legacyRefs.Count -gt 0) {
        docker image rm -f @legacyRefs | Out-Null
    }
    if ($PruneBuildCache) {
        Write-Host "=== [Docker] Pruning stale BuildKit cache (>24h, keeping up to 4GB) ===" -ForegroundColor Cyan
        docker builder prune --force --filter "until=24h" --keep-storage=4GB
    } else {
        Write-Host "Tip: pass -PruneBuildCache to explicitly trim shared BuildKit cache (not pruned by default to preserve other projects)." -ForegroundColor DarkGray
    }
    Write-Host "=== [Docker] Disk usage after cleanup ===" -ForegroundColor Cyan
    docker system df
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
    $ver = Resolve-WindowsVersion -RequireMsiNumeric
    $pubDir = Join-Path $Root "dist\EtherBus-win-x64"
    if (-not [string]::IsNullOrWhiteSpace($Version) -or -not (Test-Path (Join-Path $pubDir "EtherBus.Service.exe"))) {
        Invoke-WinPublish
    }

    Write-Host "=== [Windows] Building WiX v5 MSI Installer (v$ver) ===" -ForegroundColor Cyan
    Remove-Item (Join-Path $Root "packaging\windows\obj") -Recurse -Force -ErrorAction SilentlyContinue
    $wixProj = Join-Path $Root "packaging\windows\EtherBus.Installer.wixproj"
    dotnet build $wixProj -c Release --no-incremental "-p:EtherBusVersion=$ver" "-p:PublishDir=$pubDir" --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $msiSrc = Join-Path $Root "packaging\windows\bin\Release\EtherBus-v$ver-win-x64.msi"
    $msiDst = Join-Path $Root "dist\EtherBus-v$ver-win-x64.msi"
    Copy-Item $msiSrc $msiDst -Force
    $sizeMb = [math]::Round((Get-Item $msiDst).Length / 1MB, 2)
    Write-Host "Published WiX v5 MSI : $msiDst ($sizeMb MB)" -ForegroundColor Green
}

function Invoke-WinBundle {
    $ver = Resolve-WindowsVersion -RequireMsiNumeric
    Invoke-WinMsi
    $msiPath = Join-Path $Root "dist\EtherBus-v$ver-win-x64.msi"

    Write-Host "=== [Windows] Building WiX v5 Burn Setup Bootstrapper (v$ver) ===" -ForegroundColor Cyan
    $bundleProj = Join-Path $Root "packaging\windows-bundle\EtherBus.Bundle.wixproj"
    dotnet build $bundleProj -c Release "-p:EtherBusVersion=$ver" "-p:MsiPath=$msiPath" --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $exeSrc = Join-Path $Root "packaging\windows-bundle\bin\Release\EtherBus-v$ver-win-x64-Setup.exe"
    $exeDst = Join-Path $Root "dist\EtherBus-v$ver-win-x64-Setup.exe"
    Copy-Item $exeSrc $exeDst -Force
    $sizeMb = [math]::Round((Get-Item $exeDst).Length / 1MB, 2)
    Write-Host "Published WiX v5 Burn Setup : $exeDst ($sizeMb MB)" -ForegroundColor Green
}

$previousEnvironment = @{}
foreach ($name in @("PATH", "JAVA_HOME", "ANDROID_HOME", "ANDROID_SDK_ROOT", "ADB")) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, "Process")
}
Push-Location $Root
try {
switch ($Task) {
    "win-test"          { Invoke-WinTest }
    "win-build"         { Invoke-WinBuild }
    "win-publish"       { Invoke-WinPublish }
    "win-msi"           { Invoke-WinMsi }
    "win-bundle"        { Invoke-WinBundle }
    "android-test"      { Invoke-AndroidTest }
    "android-build"     { Invoke-AndroidBuild }
    "android-publish"   { Invoke-AndroidPublish }
    "test-all"      { Invoke-WinTest; Invoke-AndroidTest }
    "style-check"      { Invoke-Style }
    "style-fix"        { Invoke-Style -Fix }
    "adb-deploy"        { Invoke-AdbDeploy }
    "shield-mirror"     { Invoke-ShieldMirror }
    "linux-docker-test"  { Invoke-LinuxDockerTest }
    "linux-docker-clean" { Invoke-LinuxDockerClean }
    "hil-pi"             { & (Join-Path $Root "scripts\hil-pi-suite.ps1"); if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE } }
    "doctor"             { Invoke-Doctor }
}
} finally {
    Pop-Location
    foreach ($name in $previousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], "Process")
    }
}
