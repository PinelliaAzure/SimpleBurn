# 在 Windows 上打包安装程序：先打单文件 exe，再嵌入 setup.exe。
# 用法：powershell -ExecutionPolicy Bypass -File scripts\package-windows-installer.ps1 -Rid win-x64
param([string]$Rid = "win-x64")
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

$csproj = Get-Content "SimpleBurn/SimpleBurn.csproj" -Raw
$version = [regex]::Match($csproj, '<Version>([^<]+)').Groups[1].Value
if (-not $version) { throw "无法从 SimpleBurn/SimpleBurn.csproj 读取 Version" }

$exe = "dist/windows/SimpleBurn-$version-$Rid.exe"
$out = "dist/windows/SimpleBurn-$version-$Rid-setup.exe"
$pub = ".tmp/installer-$Rid"

& powershell -ExecutionPolicy Bypass -File scripts/package-windows.ps1 -Rid $Rid
if ($LASTEXITCODE -ne 0) { throw "单文件 exe 打包失败" }
if (-not (Test-Path $exe)) { throw "找不到 $exe" }
if (Test-Path $pub) { Remove-Item -Recurse -Force $pub }

$args = @(
  "SimpleBurn.Installer/SimpleBurn.Installer.csproj", "-c", "Release", "-r", $Rid, "--self-contained", "true",
  "-p:PublishSingleFile=true",
  "-p:IncludeNativeLibrariesForSelfExtract=true",
  "-p:EnableCompressionInSingleFile=true",
  "-p:DebugType=none",
  "-p:NuGetAudit=false",
  "-p:PayloadPath=$((Resolve-Path $exe).Path)",
  "-o", $pub
)
& dotnet publish @args
if ($LASTEXITCODE -ne 0) { throw "安装程序打包失败" }
Copy-Item (Join-Path $pub "SimpleBurnSetup.exe") $out -Force
Write-Host "WINDOWS_INSTALLER=$out"
