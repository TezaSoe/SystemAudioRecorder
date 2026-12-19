param(
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [Parameter(Mandatory = $true)][string]$OutputDir,
    [Parameter(Mandatory = $true)][ValidateSet("x64", "arm64")][string]$Arch
)

$ErrorActionPreference = "Stop"

$source = (Resolve-Path $SourceDir).Path
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$output = (Resolve-Path $OutputDir).Path
$build = Join-Path ([System.IO.Path]::GetTempPath()) ("lame-build-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $build | Out-Null

try {
    Copy-Item (Join-Path $source "configMS.h") (Join-Path $source "config.h") -Force

    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path $vswhere)) {
        throw "vswhere.exe was not found; Visual Studio C++ build tools are required."
    }

    $vsInstall = & $vswhere -latest -products * -property installationPath |
        Where-Object { Test-Path (Join-Path $_ "Common7\Tools\Launch-VsDevShell.ps1") } |
        Select-Object -First 1
    if (-not $vsInstall) {
        throw "No Visual Studio installation with C++ build tools was found."
    }

    & (Join-Path $vsInstall "Common7\Tools\Launch-VsDevShell.ps1") -Arch $Arch -HostArch $Arch -SkipAutomaticLocation
    if ($LASTEXITCODE -ne 0) {
        throw "Launching the Visual Studio developer shell failed with exit code $LASTEXITCODE."
    }

    $sources = @(
        "libmp3lame/bitstream.c",
        "libmp3lame/encoder.c",
        "libmp3lame/fft.c",
        "libmp3lame/gain_analysis.c",
        "libmp3lame/id3tag.c",
        "libmp3lame/lame.c",
        "libmp3lame/newmdct.c",
        "libmp3lame/psymodel.c",
        "libmp3lame/quantize.c",
        "libmp3lame/quantize_pvt.c",
        "libmp3lame/vector/xmm_quantize_sub.c",
        "libmp3lame/set_get.c",
        "libmp3lame/vbrquantize.c",
        "libmp3lame/reservoir.c",
        "libmp3lame/tables.c",
        "libmp3lame/takehiro.c",
        "libmp3lame/util.c",
        "libmp3lame/mpglib_interface.c",
        "libmp3lame/VbrTag.c",
        "libmp3lame/presets.c",
        "libmp3lame/version.c",
        "mpglib/common.c",
        "mpglib/dct64_i386.c",
        "mpglib/decode_i386.c",
        "mpglib/layer1.c",
        "mpglib/layer2.c",
        "mpglib/layer3.c",
        "mpglib/tabinit.c",
        "mpglib/interface.c"
    )

    $sourceWin = $source.Replace("/", "\")
    $outputWin = $output.Replace("/", "\")
    $buildWin = $build.Replace("/", "\")
    $objectDir = Join-Path $build "obj"
    New-Item -ItemType Directory -Path $objectDir | Out-Null
    $objectDirWin = $objectDir.Replace("/", "\")

    $compileArgs = @(
        "/nologo",
        "/c",
        "/O2",
        "/MT",
        "/GS-",
        "/DNDEBUG",
        "/DWin64",
        "/DHAVE_CONFIG_H",
        "/DHAVE_MPGLIB",
        "/DBS_FORMAT=BINARY",
        "/DFLOAT8=float",
        "/DREAL_IS_FLOAT=1",
        "/D_CRT_SECURE_NO_WARNINGS",
        "/I`"$sourceWin`"",
        "/I`"$sourceWin\include`"",
        "/I`"$sourceWin\libmp3lame`"",
        "/I`"$sourceWin\mpglib`"",
        "/Fo`"$($objectDirWin.Replace('\', '/'))/`""
    )
    $objects = @()
    foreach ($relativeSource in $sources) {
        $compileArgs += "`"$sourceWin\$($relativeSource.Replace('/', '\'))`""
        $objects += "`"$objectDirWin\$([System.IO.Path]::GetFileNameWithoutExtension($relativeSource)).obj`""
    }

    $compileRsp = Join-Path $build "compile.rsp"
    Set-Content -Path $compileRsp -Value $compileArgs -Encoding ascii
    & cl.exe "@$compileRsp"
    if ($LASTEXITCODE -ne 0) {
        throw "Compiling LAME failed with exit code $LASTEXITCODE."
    }

    $machine = if ($Arch -eq "x64") { "X64" } else { "ARM64" }
    $linkArgs = @(
        "/nologo",
        "/DLL",
        "/OUT:`"$outputWin\libmp3lame.dll`"",
        "/IMPLIB:`"$buildWin\libmp3lame.lib`"",
        "/DEF:`"$sourceWin\include\lame.def`"",
        "/MACHINE:$machine",
        "/OPT:REF",
        "/OPT:ICF"
    ) + $objects

    $linkRsp = Join-Path $build "link.rsp"
    Set-Content -Path $linkRsp -Value $linkArgs -Encoding ascii
    & link.exe "@$linkRsp"
    if ($LASTEXITCODE -ne 0) {
        throw "Linking libmp3lame.dll failed with exit code $LASTEXITCODE."
    }

    $library = Join-Path $output "libmp3lame.dll"
    if (-not (Test-Path $library)) {
        throw "The LAME build did not produce $library."
    }

    Write-Host "Built $library for $Arch from LAME source at $source"
}
finally {
    Remove-Item -Recurse -Force $build -ErrorAction SilentlyContinue
}
