# 发布到全部节点：助手本体 + 版本号（多节点一次发完，发完校验 sha 一致）
# 用法：powershell -ExecutionPolicy Bypass -File publish.ps1 [-Key <pem>]
#   默认三台：上海(<NODE_SHANGHAI>, ubuntu+密钥) / 广州(<NODE_GUANGZHOU>) / 武汉(<NODE_WUHAN>)
param(
    [string]$Key = "$PSScriptRoot\_refs\lantest.pem"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$dist = Join-Path $root "dist"

$exe = Join-Path $dist "VSLanPlayer.exe"
$bridge = Join-Path $dist "LANBridge.exe"
if (-not (Test-Path $exe)) { throw "先跑 build.ps1" }
if (-not (Test-Path $bridge)) { throw "缺少 dist\LANBridge.exe" }

$ver = (Get-Item $exe).VersionInfo.FileVersion
if (-not $ver) { throw "读不到版本号" }
$sha = (Get-FileHash $exe -Algorithm SHA256).Hash.Substring(0, 16).ToLower()
$bsha = (Get-FileHash $bridge -Algorithm SHA256).Hash.Substring(0, 16).ToLower()

# 节点表：Key 方式（上海）或 密码方式（广州/武汉）
$nodes = @(
    @{ Name = "节点（上海）"; Host = "<NODE_SHANGHAI>"; User = "ubuntu"; Pass = $null },
    @{ Name = "节点（广州）"; Host = "<NODE_GUANGZHOU>"; User = "root";   Pass = "<SSH_PASSWORD>" },
    @{ Name = "节点（武汉）"; Host = "<NODE_WUHAN>";  User = "root";   Pass = "<SSH_PASSWORD>" }
)

Write-Host ("== 发布 {0}  exe={1:N0}B sha={2}  bridge={3:N0}B sha={4}" -f $ver, (Get-Item $exe).Length, $sha, (Get-Item $bridge).Length, $bsha)
Write-Host ""

$remoteTpl = @'
set -e
__SUDO__mkdir -p /opt/vsrelay/update/backup /opt/vsrelay/files
OLD_VER=$(cat /opt/vsrelay/update/version.txt 2>/dev/null | tr -d "[:space:]")
if [ -n "$OLD_VER" ] && [ -f /opt/vsrelay/update/vsrelay.exe ]; then
  if [ ! -f "/opt/vsrelay/update/backup/vsrelay-$OLD_VER.exe" ]; then
    __SUDO__cp /opt/vsrelay/update/vsrelay.exe "/opt/vsrelay/update/backup/vsrelay-$OLD_VER.exe"
    echo "已备份上一版: vsrelay-$OLD_VER.exe"
  fi
fi
ls -1t /opt/vsrelay/update/backup/vsrelay-*.exe 2>/dev/null | tail -n +11 | xargs -r __SUDO__rm -f
__SUDO__install -m 0644 /tmp/publish_exe /opt/vsrelay/update/vsrelay.exe
echo __VER__ | __SUDO__tee /opt/vsrelay/update/version.txt >/dev/null
__SUDO__install -m 0644 /tmp/publish_bridge "/opt/vsrelay/files/LANBridge.exe"
cd /opt/vsrelay/files && __SUDO__rm -f SHA256SUMS && __SUDO__sha256sum "Adobe AIR.dll" "Bleach vs. Naruto.exe" version.json zh-CN.json | __SUDO__tee SHA256SUMS >/dev/null
__SUDO__rm -f /tmp/publish_exe /tmp/publish_bridge
__SUDO__systemctl restart vslan-node
sleep 1.5
__SUDO__systemctl is-active vslan-node
sha256sum /opt/vsrelay/update/vsrelay.exe | cut -c1-16
cat /opt/vsrelay/update/version.txt
'@ -replace '__VER__', $ver

$tmpDir = Join-Path $env:TEMP "publish_scripts"
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
$tmp = Join-Path $tmpDir "publish_cmd.sh"

$results = @()
foreach ($n in $nodes) {
    Write-Host ("--- {0} {1} ---" -f $n.Name, $n.Host)
    $sudo = if ($n.User -eq "root") { "" } else { "sudo -n " }
    $script = $remoteTpl.Replace("__SUDO__", $sudo)
    [System.IO.File]::WriteAllText($tmp, ($script -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
    if ($n.Pass) {
        # 密码登录：用 obj\sshtool.exe（SSH.NET）
        $tool = Join-Path $root "obj\sshtool.exe"
        if (-not (Test-Path $tool)) { Write-Host "  跳过：缺少 obj\sshtool.exe"; continue }
        & $tool put $n.Host $n.User $n.Pass $exe /tmp/publish_exe 2>&1 | Out-Null
        & $tool put $n.Host $n.User $n.Pass $bridge /tmp/publish_bridge 2>&1 | Out-Null
        & $tool put $n.Host $n.User $n.Pass $tmp /tmp/publish_cmd.sh 2>&1 | Out-Null
        $out = & $tool run $n.Host $n.User $n.Pass "bash /tmp/publish_cmd.sh" 2>&1
    } else {
        cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$exe`" $($n.User)@$($n.Host):/tmp/publish_exe" 2>&1 | Out-Null
        cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$bridge`" $($n.User)@$($n.Host):/tmp/publish_bridge" 2>&1 | Out-Null
        $out = cmd /c "ssh -i `"$Key`" -o StrictHostKeyChecking=no $($n.User)@$($n.Host) bash -s < `"$tmp`"" 2>&1
    }
    $out | ForEach-Object { if ("$_".Trim()) { Write-Host "  $_" } }
    $results += , @{ Name = $n.Name; Host = $n.Host; Out = ($out -join "`n") }
}

Remove-Item $tmp -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "== 校验 =="
$ok = 0
foreach ($r in $results) {
    if ($r.Out -match [regex]::Escape($sha)) { Write-Host ("  {0,-14} {1}  sha 一致 ✅" -f $r.Name, $r.Host); $ok++ }
    else { Write-Host ("  {0,-14} {1}  sha 不一致/失败 ❌" -f $r.Name, $r.Host) }
}
Write-Host ""
if ($ok -eq $nodes.Count) {
    Write-Host ("发布完成：版本 {0}，{1}/{2} 台节点已更新，sha {3}（桥接 {4}）" -f $ver, $ok, $nodes.Count, $sha, $bsha)
} else {
    Write-Host ("发布未全部成功：{0}/{1} 台，请检查上面输出" -f $ok, $nodes.Count)
    exit 1
}
