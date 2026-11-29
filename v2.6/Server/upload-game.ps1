# 把本机游戏的两个文件同步到官方节点（游戏主程序 + Adobe AIR.dll）
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File upload-game.ps1
#   powershell -ExecutionPolicy Bypass -File upload-game.ps1 -GameDir "D:\sihuo\死神vs火影_竞技版"
#
# 传完之后，所有玩家打开助手都会看到「游戏文件不一致」并在同意后自动更新。
param(
    [string]$Key = "$env:USERPROFILE\Downloads\lantest.pem",
    [string]$Target = "REPLACE_WITH_YOUR_NODE",
    [string]$User = "ubuntu",
    [string]$GameDir = "A:\sihuo\死神vs火影_竞技版"
)

$ErrorActionPreference = "Stop"

$exe = Join-Path $GameDir "Bleach vs. Naruto.exe"
$dll = Join-Path $GameDir "Adobe AIR\Versions\1.0\Adobe AIR.dll"
$json = Join-Path $GameDir "version.json"

foreach ($f in @($exe, $dll)) {
    if (-not (Test-Path $f)) { throw "找不到 $f" }
}

$ver = "未知"
if (Test-Path $json) {
    try { $ver = (Get-Content $json -Raw -Encoding UTF8 | ConvertFrom-Json).version } catch { }
}

Write-Host ("== 上传游戏包  版本 {0}" -f $ver)
Write-Host ("   {0}  {1:N0} B  sha {2}" -f (Split-Path $exe -Leaf), (Get-Item $exe).Length, (Get-FileHash $exe -Algorithm SHA256).Hash.Substring(0, 16).ToLower())
Write-Host ("   {0}  {1:N0} B  sha {2}" -f "Adobe AIR.dll", (Get-Item $dll).Length, (Get-FileHash $dll -Algorithm SHA256).Hash.Substring(0, 16).ToLower())

# 1) 传两个文件
cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$exe`" ${User}@${Target}:/tmp/game_exe" 2>&1 | Out-Null
cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$dll`" ${User}@${Target}:/tmp/game_air" 2>&1 | Out-Null
# version.json 也要传：版本门读的就是它
if (Test-Path $json) { cmd /c "scp -i `"$Key`" -o StrictHostKeyChecking=no `"$json`" ${User}@${Target}:/tmp/game_ver" 2>&1 | Out-Null }

# 2) 放到正式目录 + 重生成清单
$remote = @'
sudo -n install -m 0644 /tmp/game_exe "/opt/vsrelay/files/Bleach vs. Naruto.exe" &&
sudo -n install -m 0644 /tmp/game_air "/opt/vsrelay/files/Adobe AIR.dll" &&
sudo -n rm -f /tmp/game_exe /tmp/game_air &&
if sudo -n test -f /tmp/game_ver; then sudo -n install -m 0644 /tmp/game_ver /opt/vsrelay/files/version.json; sudo -n rm -f /tmp/game_ver; fi &&
cd /opt/vsrelay/files && sudo -n sha256sum * | sudo -n tee SHA256SUMS &&
sudo -n systemctl restart vslan-node && sleep 1.2 &&
echo "--- 服务端 ---" && curl -s http://127.0.0.1:50501/api/stats
'@
$tmp = Join-Path $env:TEMP "upload_game.sh"
$content = $remote -replace "`r`n", "`n"
[System.IO.File]::WriteAllText($tmp, $content, (New-Object System.Text.UTF8Encoding($false)))
cmd /c "ssh -i `"$Key`" -o StrictHostKeyChecking=no ${User}@${Target} bash -s < `"$tmp`"" 2>&1
Remove-Item $tmp -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host ("上传完成：玩家下次打开助手就会提示更新到游戏版本 {0}" -f $ver)
