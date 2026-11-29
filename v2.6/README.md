# 联机助手 2.6.x（桥接架构）

这是 2.6 版本的实现：**游戏侧走 `assets/bridge/LANBridge.exe` 桥接 + 本机协议 2**，
助手负责房间发现、连接转发（TCP 可靠传输 / UDP 双发去重）、云端中继与节点选路。

老的「原始套接字 + LANDiscovery 补丁」方案见仓库根目录的 `src2/` 与 `dist/VsRelay-Setup-2.x.exe`，
2.6 起已完全替换为桥接方案（不再占用/伪造游戏的 17477/17478/17511）。

## 目录

```
Src/        助手本体（WinForms，.NET Framework 4.x，C# 5）
  Core/     BridgeServer / GameProtocol / RelayClient / GameFiles / Updater / NodePool …
  Ui/       MainForm / OverlayForm / SponsorForm / EmojiForm …
Bridge/     游戏侧桥接 LANBridge.exe 源码（纯字节泵，stdin/stdout ↔ 本机 TCP）
Installer/  安装器（逐用户安装、写快捷方式、卸载项、写桥接）
Server/     云端节点 vslan_node.py + 部署/上传脚本
Tests/      协议自测（假游戏 + 两个助手实例）
Tools/      解除锁定.exe 等小工具
build.ps1   一键构建：桥接 → 资源压缩 → 助手 → 安装器
publish.ps1 发布：上传助手到节点、写 version.txt、重启服务
```

## 构建

需要 .NET Framework 4.x 的 `csc.exe`（Windows 自带）与 PowerShell 5.1：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物在 `dist/`：`VSLanPlayer.exe`、`LANBridge.exe`、`安装_联机助手_v2.exe`。

## 部署节点 / 发布

`publish.ps1` 与 `Server/upload-game.ps1` 里的 `-Target` 需要填**你自己的节点地址**，
仓库里是占位符 `REPLACE_WITH_YOUR_NODE`，不要提交真实地址。

```powershell
powershell -File publish.ps1 -Key <你的SSH私钥> -Target <你的节点IP>
```

节点侧：`Server/vslan_node.py`，systemd 服务名 `vslan-node`，默认 UDP 50500 / HTTP 50501。
详见 `Server/deploy.sh`。

## 游戏侧接口

协议 2 的完整说明见 `docs/游戏侧对接清单.md`，要点：

- 桥接连上后助手输出 `{"type":"ready","protocol":2,"capabilities":[...]}`
- 游戏回 `{"type":"hello",...}`
- 之后全部是单行 JSON，二进制用 Base64，单行 < 262144 字节

> 桥接读游戏 stdin 必须用 `GetStdHandle(-10)` + `ReadFile`：
> AIR 给子进程的是异步句柄，.NET 的 `Console.OpenStandardInput()` 在上面读不到数据。

## 版本

当前 `2.6.6`。历史版本见 Release 标签。