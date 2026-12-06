# 在 Windows 上打包（自包含 zip）。用法：
#   powershell -ExecutionPolicy Bypass -File scripts\package-windows.ps1 -Rid win-x64
#   powershell -ExecutionPolicy Bypass -File scripts\package-windows.ps1 -Rid win-arm64
param([string]$Rid = "win-x64")

$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")

$csproj = Get-Content "SimpleBurn/SimpleBurn.csproj" -Raw
$version = [regex]::Match($csproj, '<Version>([^<]+)').Groups[1].Value
if (-not $version) { throw "无法从 SimpleBurn/SimpleBurn.csproj 读取 Version" }

$out = "dist/windows/SimpleBurn-$version-$Rid"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
New-Item -ItemType Directory -Force -Path "$out/app" | Out-Null

dotnet publish SimpleBurn/SimpleBurn.csproj -c Release -p:NuGetAudit=false `
    -r $Rid --self-contained true -o "$out/app"

$readme = @"
简单刻录 $version ($Rid) — Windows 预览包

运行：
  进入 app 目录，双击 SimpleBurn.exe

说明：
  - 可擦写盘（DVD±RW / DVD-RAM / BD-RE）：整盘 UDF 2.01（与 Windows Live File System 互通）
  - 一次性盘（DVD-R / DVD+R / CD-R / BD-R）：ISO9660+Joliet 多会话（系统内置 IMAPI）
  - 追加刻录、会话浏览与导出、写后 SHA256 校验均已支持
"@
Set-Content -Path "$out/README.txt" -Value $readme -Encoding UTF8

$zip = "dist/windows/SimpleBurn-$version-$Rid.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path $out -DestinationPath $zip
Write-Host "WINDOWS_ARTIFACT=$zip"
