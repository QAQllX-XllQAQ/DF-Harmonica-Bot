# 还原 NuGet 包到 ..\packages（老式 packages.config 工程用）
#
# 本仓库不提交 packages/（几十 MB 的第三方二进制），clone 之后先跑这个脚本再编译：
#   powershell -ExecutionPolicy Bypass -File tools\restore-packages.ps1
#
# 版本号取自 DFHarmonicaBot\packages.config，改动那里之后同步改这里即可。

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$packagesDir = Join-Path $root "packages"
New-Item -ItemType Directory -Force -Path $packagesDir | Out-Null

# id/version —— 与 packages.config 一一对应
$packages = @(
  @{ id = "Caliburn.Micro";        version = "3.2.0" },
  @{ id = "Caliburn.Micro.Core";   version = "3.2.0" },
  @{ id = "Costura.Fody";          version = "4.1.0" },
  @{ id = "Fody";                  version = "6.2.6" },
  @{ id = "MaterialDesignColors";  version = "1.2.7" },
  @{ id = "MaterialDesignThemes";  version = "3.2.0" },
  @{ id = "Melanchall.DryWetMidi"; version = "5.1.1" },
  @{ id = "System.ValueTuple";     version = "4.5.0" }
)

Add-Type -AssemblyName System.IO.Compression.FileSystem

foreach ($pkg in $packages) {
  $name = "$($pkg.id).$($pkg.version)"
  $target = Join-Path $packagesDir $name
  if (Test-Path (Join-Path $target "lib")) {
    "已存在，跳过：$name"
    continue
  }

  $url = "https://www.nuget.org/api/v2/package/$($pkg.id)/$($pkg.version)"
  $zip = Join-Path $packagesDir "$name.nupkg"
  "下载 $name ..."
  Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
  New-Item -ItemType Directory -Force -Path $target | Out-Null
  [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $target)
}

""
"完成。现在可以编译："
'  & "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" DFHarmonicaBot.sln /p:Configuration=Release'
