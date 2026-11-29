# 发布到官方节点：助手本体 + 桥接 + 游戏文件清单
# 用法：powershell -ExecutionPolicy Bypass -File publish.ps1 [-Key <pem>] [-Host REPLACE_WITH_YOUR_NODE]
param(
    [string]$Key = "$env:USERPROFILE\Downloads\lantest.pem",
    [string]$Target = "REPLACE_WITH_YOUR_NODE",
    [string]$User = "ubuntu"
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
Write-Host ("== 发布 {0}  exe={1:N0}B sha={2}  bridge={3:N0}B sha={4}" -f $ver, (Get-Item $exe).Length, $sha, (Get-Item $bridge).Length, $bsha)

function Sh($cmd) {
    $out = cmd /c "ssh -i `"$Key`" -o StrictHostKeyChecking=no $User@$Target `"$cmd`" 2>&1"
    $out
}

# 1) 传两个文件
cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$exe`" ${User}@${Target}:/tmp/publish_exe" 2>&1 | Out-Null
cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$bridge`" ${User}@${Target}:/tmp/publish_bridge" 2>&1 | Out-Null

# 2) 装到更新目录和游戏包目录，再重生成清单
$remote = @'
set -e
sudo -n mkdir -p /opt/vsrelay/update/backup
# 覆盖前先把线上那一版按它自己的版本号存进 backup/
OLD_VER=$(cat /opt/vsrelay/update/version.txt 2>/dev/null | tr -d "[:space:]")
if [ -n "$OLD_VER" ] && [ -f /opt/vsrelay/update/vsrelay.exe ]; then
  if [ ! -f "/opt/vsrelay/update/backup/vsrelay-$OLD_VER.exe" ]; then
    sudo -n cp /opt/vsrelay/update/vsrelay.exe "/opt/vsrelay/update/backup/vsrelay-$OLD_VER.exe"
    echo "已备份上一版: vsrelay-$OLD_VER.exe"
  else
    echo "备份已存在: vsrelay-$OLD_VER.exe"
  fi
fi
# 只保留最近 10 个备份
sudo -n bash -c 'ls -1t /opt/vsrelay/update/backup/vsrelay-*.exe 2>/dev/null | tail -n +11 | xargs -r rm -f'
sudo -n install -m 0644 /tmp/publish_exe /opt/vsrelay/update/vsrelay.exe &&
echo __VER__ | sudo -n tee /opt/vsrelay/update/version.txt >/dev/null &&
sudo -n rm -f /opt/vsrelay/files/LANBridge.exe &&
cd /opt/vsrelay/files && sudo -n sha256sum * | sudo -n tee SHA256SUMS | tail -5 &&
sudo -n rm -f /tmp/publish_exe /tmp/publish_bridge &&
sudo -n systemctl restart vslan-node && sleep 1.2 &&
echo "--- 服务端状态 ---" && curl -s http://127.0.0.1:50501/api/stats
'@ -replace '__VER__', $ver
$tmp = Join-Path $env:TEMP "publish_cmd.sh"
$content = $remote -replace "`r`n", "`n"
[System.IO.File]::WriteAllText($tmp, $content, (New-Object System.Text.UTF8Encoding($false)))

# 用 stdin 喂脚本，避免命令行引号问题
cmd /c "ssh -i `"$Key`" -o StrictHostKeyChecking=no $User@$Target bash -s < `"$tmp`"" 2>&1
Remove-Item $tmp -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host ("发布完成：版本 {0}，本地桥接 sha {1}（由助手自己装，不进游戏包）" -f $ver, $bsha)
