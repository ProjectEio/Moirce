param([string]$JavaHome = $env:JAVA_HOME, [string]$AndroidSdk = $env:ANDROID_SDK_ROOT)
$ErrorActionPreference = 'Stop'
if (-not $JavaHome -or -not $AndroidSdk) { throw 'Set JAVA_HOME and ANDROID_SDK_ROOT, or pass -JavaHome / -AndroidSdk.' }
$build = Join-Path $PSScriptRoot 'obj'
$classes = Join-Path $build 'classes'
$dex = Join-Path $build 'dex'
if (Test-Path $build) { Remove-Item -Recurse -Force $build }
New-Item -ItemType Directory -Force -Path $classes,$dex | Out-Null
$androidJar = Join-Path $AndroidSdk 'platforms\android-35\android.jar'
if (-not (Test-Path $androidJar)) {
    $platform = Get-ChildItem (Join-Path $AndroidSdk 'platforms') -Directory | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $platform) { throw 'No Android SDK platform found.' }
    $androidJar = Join-Path $platform.FullName 'android.jar'
}
$d8Jar = Join-Path $AndroidSdk 'build-tools\35.0.0\lib\d8.jar'
if (-not (Test-Path $d8Jar)) {
    $tools = Get-ChildItem (Join-Path $AndroidSdk 'build-tools') -Directory | Sort-Object Name -Descending | Select-Object -First 1
    if (-not $tools) { throw 'No Android SDK build-tools found.' }
    $d8Jar = Join-Path $tools.FullName 'lib\d8.jar'
}
$source = Join-Path $PSScriptRoot 'src\io\moirce\DeviceService.java'
$jarOutput = Join-Path $PSScriptRoot 'moirce-device.jar'
& (Join-Path $JavaHome 'bin\javac.exe') --release 8 -Xlint:-options -classpath $androidJar -d $classes $source
if ($LASTEXITCODE) { throw 'javac failed' }
& (Join-Path $JavaHome 'bin\jar.exe') cf (Join-Path $build 'classes.jar') -C $classes .
if ($LASTEXITCODE) { throw 'jar failed' }
& (Join-Path $JavaHome 'bin\java.exe') -cp $d8Jar com.android.tools.r8.D8 --min-api 26 --lib $androidJar --output $dex (Join-Path $build 'classes.jar')
if ($LASTEXITCODE) { throw 'd8 failed' }
& (Join-Path $JavaHome 'bin\jar.exe') --create --file $jarOutput --date=2020-01-01T00:00:00Z -C $dex classes.dex
if ($LASTEXITCODE) { throw 'device service packaging failed' }
(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'source.sha256')
(Get-FileHash -LiteralPath $jarOutput -Algorithm SHA256).Hash | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'device.sha256')
