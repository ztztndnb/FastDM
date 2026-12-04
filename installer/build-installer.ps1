param(
    [switch]$SelfContained,
    [string]$Version = "1.0.8.261204"
)

$ErrorActionPreference = "Stop"

# 提取前三位用于 Windows PE AssemblyVersion/FileVersion（避免 6 位日期超出 UInt16 上限 65535）
$Parts = $Version.Split(".")
$VersionPrefix = if ($Parts.Length -ge 3) { "$($Parts[0]).$($Parts[1]).$($Parts[2])" } else { $Version }

$RootDir = Split-Path -Parent $PSScriptRoot
$ProjectFile = Join-Path $RootDir "FastDM\FastDM.csproj"
$PublishDir = Join-Path $RootDir "dist\publish"
$DistDir = Join-Path $RootDir "dist"
$IssFile = Join-Path $PSScriptRoot "FastDM.iss"

# 查找 Inno Setup 6 编译器 ISCC.exe
$IsccCandidates = @(
    (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$Iscc = $IsccCandidates | Select-Object -First 1
if (-not $Iscc) {
    throw "未找到 Inno Setup 6 (ISCC.exe)。请先运行: winget install -e --id JRSoftware.InnoSetup --scope user"
}

if (Test-Path $PublishDir) {
    Remove-Item -Recurse -Force $PublishDir
}
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

$PublishArgs = @(
    "publish", $ProjectFile,
    "-c", "Release",
    "-r", "win-x64",
    "-o", $PublishDir,
    "-p:VersionPrefix=$VersionPrefix",
    "-p:InformationalVersion=$Version"
)

if ($SelfContained) {
    $PublishArgs += @("--self-contained", "true", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true")
    $OutName = "FastDM-Setup-$Version-Standalone"
    Write-Host "==> 发布独立版（自带 .NET 运行时，无需目标电脑安装 .NET）..." -ForegroundColor Cyan
} else {
    $PublishArgs += @("--self-contained", "false", "-p:PublishSingleFile=true")
    $OutName = "FastDM-Setup-$Version"
    Write-Host "==> 发布轻量版（需目标电脑已安装 .NET 10 Desktop Runtime）..." -ForegroundColor Cyan
}

& dotnet @PublishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
}

Write-Host "==> 使用 Inno Setup 打包安装程序..." -ForegroundColor Cyan
& $Iscc "/DPublishDir=$PublishDir" "/DOutputDirPath=$DistDir" "/DOutputName=$OutName" "/DMyAppVersion=$Version" $IssFile
if ($LASTEXITCODE -ne 0) {
    throw "ISCC 打包失败（退出码 $LASTEXITCODE）"
}

$InstallerPath = Join-Path $DistDir "$OutName.exe"
$SizeMb = [math]::Round((Get-Item $InstallerPath).Length / 1MB, 2)
Write-Host "`n打包成功！安装包路径: $InstallerPath ($SizeMb MB)" -ForegroundColor Green
