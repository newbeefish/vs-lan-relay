# 联机助手 2.9.x（控制面 + 多节点架构）

2.9 相比 2.6 的变化：**握手/配对从节点搬到 Cloudflare**，节点只做数据转发和文件分发。

```
① 握手服务器（Cloudflare Worker + Durable Object）
   https://<你的域名>
   - 代号注册 / 配对请求 / 配对确认 / 在线状态
   - 双方测速汇总，选"两边加起来延迟最小"的节点，同时下发给两人
   - 公告（KV notice.json）、在线用户列表、丢包模拟（转发到节点执行）

②③④ 数据节点（Python asyncio，UDP 50500 + HTTP 50501）
   - 游戏数据转发（TCP 可靠传输 / UDP 双发去重在这一层之上，客户端实现）
   - 游戏文件 + 助手更新包分发（/api/files、/dl/<name>、/dl/update）
   - 节点面板不再提供，管理统一在控制面
```

## 目录

```
Src/        助手本体（C# / WinForms / .NET Framework 4.x，AntdUI 做界面）
Src/Core/   BridgeServer / GameProtocol / RelayClient / ControlClient / GameFiles / Updater
Src/Ui/     MainForm / OverlayForm / UpdateForm / ConfirmForm / Style（AntdUI 工厂）
Bridge/     游戏侧桥接 LANBridge.exe（纯字节泵，stdin/stdout ↔ 本机 TCP）
Installer/  安装器（自动探测游戏目录、逐用户安装、写快捷方式）
Server/     节点 vslan_node.py + 部署/发布脚本
Tests/      协议自测
docs/       游戏侧对接清单、握手排查报告
```

## 构建

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物在 `dist/`：`VSLanPlayer.exe`、`LANBridge.exe`、`安装_联机助手_v2.exe`。

## 部署

| 组件 | 命令 |
|---|---|
| 节点 | `Server/deploy.sh`（一台 VPS） |
| 控制面 | `vslan-hub/deploy.py --account-id <ACC> --token <CF_TOKEN>`（见仓库根 `vslan-hub/`） |
| 发布新版本 | `publish.ps1`（三台节点一次发完 + 校验 sha 一致） |

**仓库里所有节点 IP、SSH 密码、节点密钥都已替换为占位符**，部署时用参数或环境变量传入。

## 关键设计说明

1. **桥接读游戏 stdin 必须用 `GetStdHandle(-10)` + `ReadFile`** —— AIR 给子进程的是异步句柄，.NET 的 `Console.OpenStandardInput()` 在上面永远读不到数据。
2. **配对状态**：控制面持有配对表；节点在收到未知配对的数据包时会向控制面 `/api/peer` 查询一次并缓存（自愈），不依赖控制面主动通知。
3. **下载**：全部走节点 HTTP（上海优先兜底），控制面只留一份更新包做 443 通道备用。
4. **自动更新**：`/api/stats` 查版本 → `/dl/update` 下载（断点续传）→ 原地替换重启。注意 `HttpDownload` 成功返回 `null`，`Download` 会转成文件路径。
5. **更新游戏文件**：自动关闭游戏进程（占用时强制重试），完成后自动重启游戏，进度条单调递增。

## 版本

当前 `2.9.6`。历史标签见 Release。