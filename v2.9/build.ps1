<#
    VSLanPlayer 构建脚本（协议 2 / 2.1.0）
    产物：
      dist\VSLanPlayer.exe       助手（单文件：内嵌节点脚本/部署脚本/桥接程序/SSH 依赖）
      dist\LANBridge.exe         游戏侧桥接（放到 游戏目录\assets\bridge\）
      dist\安装_联机助手_v2.exe   安装器（可覆盖安装老版本，支持 --silent）

    依赖：_deps\libs\*.dll（SSH.NET 2023.0.1 net462 + 6 个依赖）
    用法：powershell -ExecutionPolicy Bypass -File build.ps1
#>
param([string]$Version = "2.1.0.0")

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"

# 顺手编译「解除锁定」小工具（双击清 MOTW 标记）
$cscTool = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $cscTool /nologo /target:exe /codepage:65001 "/out:$(Join-Path $dist '解除锁定.exe')" (Join-Path $root "Tools\Unblock.cs") | Out-Null
$obj = Join-Path $root "obj"
$libs = Join-Path $root "_deps\libs"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $csc)) { throw "找不到 csc.exe: $csc" }
New-Item -ItemType Directory -Force -Path $dist, $obj | Out-Null

$sshLibs = @(
    "Renci.SshNet.dll",
    "Microsoft.Bcl.AsyncInterfaces.dll",
    "System.Threading.Tasks.Extensions.dll",
    "System.Runtime.CompilerServices.Unsafe.dll",
    "System.Memory.dll",
    "System.Buffers.dll",
    "System.Numerics.Vectors.dll"
)

function Step($msg) { Write-Host ("== " + $msg) -ForegroundColor Cyan }
function Gzip($src, $dst) {
    if (-not (Test-Path $src)) { throw "缺少文件 $src" }
    if (Test-Path $dst) { Remove-Item -LiteralPath $dst -Force }
    $in = [System.IO.File]::OpenRead($src)
    $out = [System.IO.File]::Create($dst)
    $gz = New-Object System.IO.Compression.GZipStream($out, [System.IO.Compression.CompressionMode]::Compress)
    try { $in.CopyTo($gz) } finally { $gz.Dispose(); $out.Dispose(); $in.Dispose() }
    Write-Host ("   {0} -> {1}  ({2:N0} -> {3:N0} B)" -f (Split-Path $src -Leaf), (Split-Path $dst -Leaf),
        (Get-Item $src).Length, (Get-Item $dst).Length)
}

# ---------------------------------------------------------------- 依赖
Step "检查 SSH 依赖"
foreach ($n in $sshLibs) {
    $p = Join-Path $libs $n
    if (-not (Test-Path $p)) { throw "缺少 $p（见 README 的依赖说明）" }
}
Copy-Item (Join-Path $libs "*.dll") $obj -Force
Write-Host ("   " + $sshLibs.Count + " 个 DLL 就绪")

# ---------------------------------------------------------------- 桥接
Step "编译游戏侧桥接 LANBridge.exe"
& $csc /nologo /target:winexe /codepage:65001 /optimize+ /platform:anycpu `
    "/out:$obj\LANBridge.exe" "$root\Bridge\LanBridge.cs"
if ($LASTEXITCODE -ne 0) { throw "桥接编译失败" }

# ---------------------------------------------------------------- 压缩内嵌资源
Step "压缩内嵌资源"
Gzip (Join-Path $root "Server\vslan_node.py") (Join-Path $obj "vslan_node.py.gz")
Gzip (Join-Path $root "Server\deploy.sh")     (Join-Path $obj "deploy.sh.gz")
Gzip (Join-Path $obj "LANBridge.exe")         (Join-Path $obj "LANBridge.exe.gz")
foreach ($n in $sshLibs) { Gzip (Join-Path $libs $n) (Join-Path $obj ($n + ".gz")) }

# ---------------------------------------------------------------- 助手
Step "编译助手 VSLanPlayer.exe"
$srcs = Get-ChildItem -Path (Join-Path $root "Src") -Recurse -Filter *.cs | ForEach-Object { $_.FullName }
$refs = @(
    "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:$obj\Renci.SshNet.dll", "/r:$root\Assets\AntdUI.dll"
)
$res = @(
    "/resource:$obj\vslan_node.py.gz,vslan_node.py.gz",
    "/resource:$obj\deploy.sh.gz,deploy.sh.gz",
    "/resource:$obj\LANBridge.exe.gz,LANBridge.exe.gz",
    "/resource:$root\Assets\AntdUI.dll,AntdUI.dll",
    "/resource:$root\Assets\sponsor.jpg,sponsor.jpg", "/resource:$root\Assets\app.ico,app.ico"
)
foreach ($n in $sshLibs) { $res += "/resource:$obj\$n.gz,$n.gz" }
$args1 = @(
    "/nologo", "/target:winexe", "/codepage:65001", "/optimize+", "/platform:anycpu",
    "/win32icon:$root\Assets\app.ico",
    "/win32manifest:$root\Src\app.manifest",
    "/out:$dist\VSLanPlayer.exe"
) + $refs + $res + $srcs
& $csc $args1
if ($LASTEXITCODE -ne 0) { throw "助手编译失败" }
Copy-Item -LiteralPath (Join-Path $obj "LANBridge.exe") -Destination (Join-Path $dist "LANBridge.exe") -Force

# ---------------------------------------------------------------- 安装器
Step "编译安装器"
Gzip (Join-Path $dist "VSLanPlayer.exe") (Join-Path $obj "pack_client.exe.gz")
Gzip (Join-Path $dist "LANBridge.exe")   (Join-Path $obj "pack_bridge.exe.gz")
$setupRes = @(
    "/resource:$obj\pack_client.exe.gz,VSLanPlayer.exe.gz",
    "/resource:$obj\pack_bridge.exe.gz,LANBridge.exe.gz"
)
$installerName = "安装_联机助手_v2.exe"
$args2 = @(
    "/nologo", "/target:winexe", "/codepage:65001", "/optimize+", "/platform:anycpu",
    "/win32icon:$root\Assets\app.ico",
    "/win32manifest:$root\Installer\setup.manifest",
    "/out:$dist\$installerName",
    "/r:System.dll", "/r:System.Core.dll", "/r:System.Drawing.dll", "/r:System.Windows.Forms.dll"
) + $setupRes + @("$root\Installer\Setup.cs", "$root\Installer\SetupVersion.cs")
& $csc $args2
if ($LASTEXITCODE -ne 0) { throw "安装器编译失败" }

# ---------------------------------------------------------------- 汇总
Step "完成"
Get-ChildItem $dist -File | Where-Object { $_.Extension -in '.exe' } | Sort-Object Name | ForEach-Object {
    $sha = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.Substring(0, 16)
    Write-Host ("   {0,-28} {1,10:N0} B   sha256:{2}" -f $_.Name, $_.Length, $sha)
}
