param(
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent,
    [switch]$SkipInstaller,
    [switch]$SkipPortable,
    [string]$IsccPath = ""
)

$ErrorActionPreference = "Stop"

$scriptDir = $PSScriptRoot
$csprojPath = Join-Path $scriptDir "AirTether.csproj"
$issPath = Join-Path $scriptDir "installer\AirTether.iss"
$publishRoot = Join-Path $scriptDir "publish"
$distDir = Join-Path $scriptDir "dist"

if (-not (Test-Path $csprojPath)) {
    throw "未找到项目文件: $csprojPath"
}

if ($SkipInstaller -and $SkipPortable) {
    throw "不能同时指定 -SkipInstaller 和 -SkipPortable。"
}

# 从 AirTether.csproj 自动读取版本号
[xml]$csprojXml = Get-Content -Path $csprojPath -Raw -Encoding UTF8
$versionNode = $csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1
$version = if ($versionNode) { $versionNode.Trim() } else { "1.0.0" }

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
$modeSuffix = if ($FrameworkDependent) { "-fdd" } else { "" }
$modeLabel = if ($FrameworkDependent) { "依赖 .NET 9 运行时" } else { "独立运行版 (Self-Contained)" }

New-Item -ItemType Directory -Path $distDir -Force | Out-Null

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "AirTether Windows 一键打包" -ForegroundColor Cyan
Write-Host "  版本号  : $version"
Write-Host "  目标架构: $Runtime"
Write-Host "  打包模式: $modeLabel"
Write-Host "  输出目录: $distDir"
Write-Host "========================================" -ForegroundColor Cyan

function Find-Iscc {
    param([string]$ExplicitPath)

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (Test-Path $ExplicitPath) {
            return (Resolve-Path $ExplicitPath).Path
        }
        throw "指定的 ISCC.exe 不存在: $ExplicitPath"
    }

    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    )
    foreach ($path in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($path) -and (Test-Path $path)) {
            return $path
        }
    }

    throw "未找到 Inno Setup 编译器 (ISCC.exe)。请先安装 Inno Setup 6：winget install JRSoftware.InnoSetup"
}

$artifacts = @()

# 1. 生成 Inno Setup 安装包
if (-not $SkipInstaller) {
    $iscc = Find-Iscc -ExplicitPath $IsccPath
    $installerPublishDir = Join-Path $publishRoot "installer-$Runtime$modeSuffix"
    $installerBaseName = "AirTether-Setup-$version-$Runtime$modeSuffix"

    Write-Host "`n[1/2] 发布安装包文件目录..." -ForegroundColor Yellow
    if (Test-Path $installerPublishDir) {
        Remove-Item -Path $installerPublishDir -Recurse -Force
    }

    & dotnet publish $csprojPath `
        -c Release `
        -r $Runtime `
        --self-contained $selfContained `
        -p:PublishSingleFile=false `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $installerPublishDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish (安装包) 失败，退出码: $LASTEXITCODE"
    }

    Write-Host "`n[1/2] 使用 Inno Setup 编译安装包..." -ForegroundColor Yellow
    Write-Host "  ISCC: $iscc"
    & $iscc `
        "/DMyAppVersion=$version" `
        "/DMyPublishDir=$installerPublishDir" `
        "/DMyOutputDir=$distDir" `
        "/DMyOutputBaseFilename=$installerBaseName" `
        $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC 编译安装包失败，退出码: $LASTEXITCODE"
    }

    $setupExe = Join-Path $distDir "$installerBaseName.exe"
    if (Test-Path $setupExe) {
        $artifacts += Get-Item $setupExe
    }
}

# 2. 生成单文件绿色便携版
if (-not $SkipPortable) {
    $portablePublishDir = Join-Path $publishRoot "portable-$Runtime$modeSuffix"
    $portableOutPath = Join-Path $distDir "AirTether-Portable-$version-$Runtime$modeSuffix.exe"

    Write-Host "`n[2/2] 发布单文件绿色便携版..." -ForegroundColor Yellow
    if (Test-Path $portablePublishDir) {
        Remove-Item -Path $portablePublishDir -Recurse -Force
    }

    & dotnet publish $csprojPath `
        -c Release `
        -r $Runtime `
        --self-contained $selfContained `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $portablePublishDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish (便携版) 失败，退出码: $LASTEXITCODE"
    }

    $builtPortable = Join-Path $portablePublishDir "AirTether.exe"
    if (-not (Test-Path $builtPortable)) {
        throw "未找到便携版输出文件: $builtPortable"
    }
    Copy-Item -Path $builtPortable -Destination $portableOutPath -Force
    $artifacts += Get-Item $portableOutPath
}

Write-Host "`n打包完成！输出文件：" -ForegroundColor Green
foreach ($file in $artifacts) {
    $sizeMb = "{0:N2} MB" -f ($file.Length / 1MB)
    Write-Host "  - $($file.FullName) ($sizeMb)" -ForegroundColor Green
}
