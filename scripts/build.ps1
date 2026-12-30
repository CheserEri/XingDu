param(
    [switch]$SelfContained,
    [switch]$Installer,
    [switch]$SkipNative,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\XingDu.App\XingDu.App.csproj"
$outDir = Join-Path $root "build\XingDu-Windows"
$nativeDir = Join-Path $root "src\XingDu.App\Native"
$nativeCpp = Join-Path $nativeDir "xingdu_media.cpp"
$nativeDll = Join-Path $nativeDir "xingdu_media.dll"
$pf86 = [Environment]::GetEnvironmentVariable("ProgramFiles(x86)")
$nl = [Environment]::NewLine

function Find-VcVars64 {
    $vswhere = Join-Path $pf86 "Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path -LiteralPath $vswhere) {
        $install = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if ($install) {
            $candidate = Join-Path $install "VC\Auxiliary\Build\vcvars64.bat"
            if (Test-Path -LiteralPath $candidate) { return $candidate }
        }
    }
    $searchRoots = @(
        (Join-Path $pf86 "Microsoft Visual Studio"),
        (Join-Path $env:ProgramFiles "Microsoft Visual Studio")
    )
    foreach ($searchRoot in $searchRoots) {
        if (-not (Test-Path -LiteralPath $searchRoot)) { continue }
        $found = Get-ChildItem -LiteralPath $searchRoot -Recurse -Filter "vcvars64.bat" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    return $null
}

function Build-NativeMedia {
    if ($SkipNative) { return }
    if (-not (Test-Path -LiteralPath $nativeCpp)) { throw "缺少原生媒体源码：$nativeCpp" }
    $vcvars = Find-VcVars64
    if (-not $vcvars) {
        if (Test-Path -LiteralPath $nativeDll) {
            Write-Warning "未找到 MSVC 工具链 (vcvars64.bat)，继续使用现有 xingdu_media.dll。"
            return
        }
        throw "未找到 MSVC 工具链，且缺少预编译的 xingdu_media.dll。请安装 Visual Studio Build Tools 或 VS 的 C++ 桌面开发组件。"
    }
    Write-Host "==> 编译原生媒体引擎 xingdu_media.dll（DXGI + Media Foundation）..."
    $obj = Join-Path $env:TEMP ("xingdu_media_" + [guid]::NewGuid().ToString("N") + ".obj")
    $bat = Join-Path $env:TEMP ("xingdu_build_native_" + [guid]::NewGuid().ToString("N") + ".bat")
    $libs = "d3d11.lib dxgi.lib mfplat.lib mf.lib mfuuid.lib ole32.lib oleaut32.lib strmiids.lib gdi32.lib user32.lib dwmapi.lib"
    $batContent = "@echo off" + $nl + 'call "' + $vcvars + '" >nul' + $nl + 'cl /nologo /O2 /EHsc /std:c++17 /DUNICODE /D_UNICODE /LD "' + $nativeCpp + '" /Fe:"' + $nativeDll + '" /Fo:"' + $obj + '" ' + $libs + $nl
    Set-Content -LiteralPath $bat -Value $batContent -Encoding ASCII
    try {
        & $bat | ForEach-Object { Write-Host $_ }
        if ($LASTEXITCODE -ne 0) { throw "原生媒体引擎编译失败，退出码 $LASTEXITCODE" }
    }
    finally {
        Remove-Item -LiteralPath $bat -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $obj -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath ([System.IO.Path]::ChangeExtension($nativeDll, ".lib")) -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath ([System.IO.Path]::ChangeExtension($nativeDll, ".exp")) -ErrorAction SilentlyContinue
    }
    Write-Host "==> 原生媒体引擎已输出到 $nativeDll"
}

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnet -and -not (& $dotnet.Source --list-sdks 2>$null)) { $dotnet = $null }
if (-not $dotnet) {
    $localDotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
    if ((Test-Path -LiteralPath $localDotnet) -and (& $localDotnet --list-sdks 2>$null)) { $dotnet = $localDotnet } else { throw "未找到 dotnet SDK，请先安装 .NET 8 SDK。" }
}

Build-NativeMedia

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$dotnetArgs = @("publish", $project, "-c", $Configuration, "-r", "win-x64", "-o", $outDir)
if ($SelfContained) { $dotnetArgs += "--self-contained" } else { $dotnetArgs += "--self-contained", "false" }
& $dotnet @dotnetArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Write-Host "==> Published to $outDir"

if ($Installer) {
    $iscc = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if (-not $iscc) {
        $candidates = @(
            (Join-Path $pf86 "Inno Setup 6\ISCC.exe"),
            (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe"),
            (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
        )
        $found = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if ($found) { $iscc = $found }
    }
    if (-not $iscc) { throw "未找到 Inno Setup 6 (ISCC.exe)，无法生成安装程序。" }
    $iss = Join-Path $root "installer\XingDu.iss"
    & $iscc "/DPublishDir=$outDir" "/DOutputDir=$(Join-Path $root 'build')" $iss
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }
}
