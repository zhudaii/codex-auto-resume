# Windows 桌面包与会话接口

调查日期为 2026-12-25。先确认本机安装、进程和数据，再导出该版本协议，最后用独立进程和实际桌面端逐项验证。下文只记录可复测的接口、计数和脱敏结果。

## Windows 安装与本地会话

| 检查项 | 本机结果 |
| --- | --- |
| 系统 | Windows 11 x64 |
| 当前用户安装包 | `OpenAI.Codex_26.1218.6710.0_x64__2p2nqsd0c76g0` |
| 包内程序 | 安装目录下的 `app/resources/codex.exe` |
| 版本与签名 | `codex-cli 0.180.0-alpha.5.1`，本机 Authenticode 验证有效，签名者 OpenAI OpCo, LLC |
| 桌面进程 | 此包的 `app\ChatGPT.exe` 启动 `app\resources\codex.exe app-server`。本机观察到私有 stdio，未找到可供本工具连接的监听端口。`codex app-server daemon version` 未能连接本机控制套接字。 |
| 会话位置 | 默认主目录为用户目录下的 `.codex`。会话记录可能为 `.jsonl` 或 `.jsonl.zst`，另有 SQLite 状态文件和 `thread-writer-locks`。 |

程序只对已有的会话锁文件做短时冲突探测。账号、额度、会话索引、最后轮次、目标和队列都通过包内 App Server 获取。工具不解析登录凭据、不直接写入官方存储。`thread/turns/list` 可以读取压缩会话的末轮。仅按接口返回的历史路径打开 `.jsonl` 会漏掉已经压缩的文件。

## 接口调查

- [官方 App Server](https://learn.chatgpt.com/docs/app-server) 提供结构化的会话、轮次、审批和用量接口。通过包内命令导出常规与实验性两套 JSON Schema，再使用 stdio JSON-RPC 实测。服务端由官方程序管理历史和并发写入。
- [官方 SDK](https://learn.chatgpt.com/docs/codex-sdk) 支持指定原会话 ID 恢复。本项目需要在调用恢复之前核对桌面持锁者、排队消息和账号用量，直接使用同版本包内协议可减少额外运行环境。
- [官方 CLI 命令](https://learn.chatgpt.com/docs/developer-commands) 提供 `codex resume`、`codex exec resume` 和 `codex queue`。本机 `codex queue --help` 与官方源码说明可以按会话编号排队。程序使用 `thread/queue/add`，可核对客户端消息编号和队列回执。本机该 RPC 要求 `experimentalApi=true`。
- [桌面端深链接](https://learn.chatgpt.com/docs/app/commands) 支持 `codex://threads/<thread-id>`。实测通过 Windows 协议处理器打开专用会话。面板双击使用该功能，自动续跑不依赖窗口焦点、鼠标或屏幕坐标。

维护者可用下列 PowerShell 命令在新版本上重新导出协议。导出目录应使用空的临时目录。

```powershell
$pkg = Get-AppxPackage OpenAI.Codex
$cli = Join-Path $pkg.InstallLocation 'app\resources\codex.exe'
$pkg | Select-Object PackageFullName, InstallLocation
Get-AuthenticodeSignature $cli | Select-Object Status, SignerCertificate
& $cli --version
& $cli app-server --help
& $cli queue --help
& $cli app-server generate-json-schema --out artifacts/schema-check/standard
& $cli app-server generate-json-schema --experimental --out artifacts/schema-check/experimental
```

## 跨进程验证与选择

1. 对真实桌面端正在使用的会话，外部进程尝试 `thread/resume` 收到 `-32600 active writer`。独立进程的 `thread/loaded/list` 仍为空，桌面端继续持锁。微软 [Restart Manager](https://learn.microsoft.com/en-us/windows/win32/api/restartmanager/nf-restartmanager-rmgetlist) 可只读查询文件占用者。本机通过进程创建时间、Windows 会话、包内程序最终路径和父进程核实其身份。
2. 对隔离的两个官方进程，第二进程在不加载会话的情况下通过 `thread/queue/add` 排队，持锁端自行取走消息。没有持锁者的会话只会积存消息，故空闲会话使用 `thread/resume` 加 `turn/start`。
3. 在真实桌面端打开专用只读测试会话，独立进程向该会话排队一次。真实桌面端执行了第二轮并正确复述第一轮随机标记，独立进程始终没有加载会话，最终队列为空。详见[验证报告](VERIFICATION.md)。
4. 排队后的 `turn.clientTurnId` 在本机可能为空。实测用 `thread/items/list` 中的 `userMessage.clientId` 对应请求的 `clientUserMessageId`。从另一个进程查看运行中的轮次，有时会出现 `interrupted` 且 `completedAt=null`。因此只有带结束时间的明确终态可触发下一次等待。
5. 本机观察到非主会话也可能返回额度失败。产品过滤主会话来源、原始客户端、提供方、账号、归档状态及代理关系。只有 `failed` 和结构化 `usageLimitExceeded` 同时存在才进入候选。仅有文字、一般 HTTP 429 或 `rateLimitExceeded` 时不会启动。

参考该版本官方实现的[写锁](https://github.com/openai/codex/blob/rust-v0.180.0-alpha.5.1/codex-rs/rollout/src/writer_lock.rs)、[队列处理](https://github.com/openai/codex/blob/rust-v0.180.0-alpha.5.1/codex-rs/app-server/src/request_processors/thread_queue_processor.rs)与[队列测试](https://github.com/openai/codex/blob/rust-v0.180.0-alpha.5.1/codex-rs/app-server/tests/suite/v2/thread_queue.rs)。本项目不依赖私有 Electron 调试通道。未来桌面版本若改变接口、包结构或身份，程序可能需要更新。
