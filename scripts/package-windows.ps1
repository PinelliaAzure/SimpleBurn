# 在 Windows 上打包为单文件 exe（自包含，免安装、无需 .NET 运行时）。用法：
#   powershell -ExecutionPolicy Bypass -File scripts\package-windows.ps1 -Rid win-x64
#   powershell -ExecutionPolicy Bypass -File scripts\package-windows.ps1 -Rid win-arm64
#
# 产物：dist/windows/SimpleBurn-<版本>-<Rid>.exe（单个文件，双击即用）
param([string]$Rid = "win-x64")

$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

$csproj = Get-Content "SimpleBurn/SimpleBurn.csproj" -Raw
$version = [regex]::Match($csproj, '<Version>([^<]+)').Groups[1].Value
if (-not $version) { throw "无法从 SimpleBurn/SimpleBurn.csproj 读取 Version" }

$publishDir = ".tmp/publish-$Rid"
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }

# PublishSingleFile + IncludeNativeLibrariesForSelfExtract：把 Avalonia/Skia
# 的原生 dll 一并塞进 exe，运行时解压到临时目录；压缩后单文件约 40 MB。
$publishArgs = @(
  "SimpleBurn/SimpleBurn.csproj", "-c", "Release", "-r", $Rid, "--self-contained", "true",
  "-p:PublishSingleFile=true",
  "-p:IncludeNativeLibrariesForSelfExtract=true",
  "-p:EnableCompressionInSingleFile=true",
  "-p:DebugType=none",
  "-p:NuGetAudit=false",
  "-o", $publishDir
)
& dotnet publish @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（exit $LASTEXITCODE）" }

New-Item -ItemType Directory -Force -Path "dist/windows" | Out-Null
$exe = "dist/windows/SimpleBurn-$version-$Rid.exe"
Copy-Item (Join-Path $publishDir "SimpleBurn.exe") $exe -Force

$size = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "WINDOWS_ARTIFACT=$exe ($size MB)"
