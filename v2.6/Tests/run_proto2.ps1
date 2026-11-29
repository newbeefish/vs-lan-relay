# 协议 2 联调脚本：一个真助手 + 假游戏 + 假对端
# 用法：powershell -File Tests\run_proto2.ps1 [-Mode client|host|both]

param([string]$Mode = "both")

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $root          # 项目根
$dist = Join-Path $root "dist"
$obj = Join-Path $root "obj"
$log = Join-Path $obj "proto2.log"
Remove-Item $log -Force -ErrorAction SilentlyContinue

function Say($s) { $s | Tee-Object -FilePath $log -Append | Write-Host }

function Kill-All {
    Get-Process VSLanPlayer, python, FakeGame2, LANBridge -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 600
}

function Start-Assistant($dir, $port) {
    $env:VSLAN_ALLOW_MULTI = "1"
    $env:VSLAN_AUTO_ACCEPT = "1"
    $env:VSLAN_BRIDGE_PORT = "$port"
    $env:VSLAN_DATA_DIR = $dir
    Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    # 预置档案：绕开「从老安装迁移代号」的路径，保证测试代号是干净的
    $testCode = "VS9" + (Get-Random -Minimum 10000 -Maximum 99999)
    $testTok = [guid]::NewGuid().ToString("N").Substring(0, 16)
    @("code=$testCode", "nick=测试玩家", "token=$testTok", "node=$($env:VSLAN_HOST, '127.0.0.1'):50500", "autoclose=0", "simple=0") -join "`r`n" |
        Set-Content -LiteralPath (Join-Path $dir "profile.ini") -Encoding UTF8 -NoNewline
    $p = Start-Process -FilePath (Join-Path $dist "VSLanPlayer.exe") -PassThru `
        -RedirectStandardOutput (Join-Path $obj "a.out") -RedirectStandardError (Join-Path $obj "a.err")
    $deadline = (Get-Date).AddSeconds(12)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
        $f = Join-Path $dir "profile.ini"
        if (Test-Path $f) {
            $m = Select-String -Path $f -Pattern '^code=(.+)$'
            if ($m) { return @{ Proc = $p; Code = $m.Matches[0].Groups[1].Value; Dir = $dir } }
        }
    }
    throw "助手没有按时起来"
}

function Wait-Paired($dir, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
        $f = Join-Path $dir "vslan.log"
        if (Test-Path $f) {
            if (Select-String -Path $f -Pattern '配对成功' -Quiet) { return $true }
        }
    }
    return $false
}

# 先编译假游戏（依赖助手源码里的 Json/Protocol/Profile）
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:exe /codepage:65001 "/out:$(Join-Path $obj 'FakeGame2.exe')" `
    (Join-Path $root "Tests\FakeGame2.cs") `
    (Join-Path $root "Src\Core\Json.cs") `
    (Join-Path $root "Src\Core\Protocol.cs") `
    (Join-Path $root "Src\Core\Profile.cs") | Out-Null
if (-not (Test-Path (Join-Path $obj "FakeGame2.exe"))) { throw "FakeGame2 编译失败" }

$results = @()

# ---------------------------------------------------------------- 副机流程
if ($Mode -eq "client" -or $Mode -eq "both") {
    Kill-All
    Say "`n=== 副机流程：search -> host -> connect -> tcp/udp 双向 ================"
    $a = Start-Assistant (Join-Path $obj "t_client") 50191
    Say "助手代号 $($a.Code)（桥接端口 50191）"
    $py = Start-Process -FilePath "python" -ArgumentList "-X", "utf8", (Join-Path $root "Tests\peer2.py"), $a.Code, "--room" `
        -PassThru -RedirectStandardOutput (Join-Path $obj "p_client.out")
    if (-not (Wait-Paired $a.Dir 15)) { Say "!! 配对没成功，看 $($a.Dir)\vslan.log" }
    else { Say "已配对，启动假游戏（副机）" }
    $out = & (Join-Path $obj "FakeGame2.exe") --client --port 50191 2>&1
    $out | ForEach-Object { Say ("  " + $_) }
    $results += ($out -join "`n")
    Say "--- 对端 ---"
    Get-Content (Join-Path $obj "p_client.out") -Encoding UTF8 | ForEach-Object { Say ("  " + $_) }
    Kill-All
}

# ---------------------------------------------------------------- 房主流程
if ($Mode -eq "host" -or $Mode -eq "both") {
    Kill-All
    Say "`n=== 房主流程：listen -> accepted -> tcp/udp 双向 ======================"
    $a = Start-Assistant (Join-Path $obj "t_host") 50192
    Say "助手代号 $($a.Code)（桥接端口 50192）"
    $py = Start-Process -FilePath "python" -ArgumentList "-X", "utf8", (Join-Path $root "Tests\peer2.py"), $a.Code, "--dial" `
        -PassThru -RedirectStandardOutput (Join-Path $obj "p_host.out")
    if (-not (Wait-Paired $a.Dir 15)) { Say "!! 配对没成功" } else { Say "已配对，启动假游戏（房主）" }
    $out = & (Join-Path $obj "FakeGame2.exe") --host --port 50192 2>&1
    $out | ForEach-Object { Say ("  " + $_) }
    $results += ($out -join "`n")
    Say "--- 对端 ---"
    Get-Content (Join-Path $obj "p_host.out") -Encoding UTF8 | ForEach-Object { Say ("  " + $_) }
    Kill-All
}

$all = $results -join "`n"
Say ""
if ($all -match "FAIL") { Say "RESULT: 有失败项" ; exit 1 }
else { Say "RESULT: ALL PASS" ; exit 0 }
