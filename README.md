# Codex Auto Resume

让因使用额度耗尽而中断的 Codex 任务，在额度恢复后回到原会话继续执行。适用于 Windows 11 x64 和官方 Codex 桌面客户端。

**[下载 Windows 单文件版](https://github.com/zhudaii/codex-auto-resume/releases/latest/download/CodexAutoResume.exe)** · [版本与校验值](https://github.com/zhudaii/codex-auto-resume/releases/tag/v1.3.1) · [验证报告](docs/VERIFICATION.md) · [实现与边界](docs/ARCHITECTURE.md) · [MIT 许可证](LICENSE)

![晨光主题下的会话监控和两种额度，图中为隔离演示数据](assets/status-1.3.1.png)

[查看等待额度恢复时的界面](assets/status-1.3-day.png) · [查看深色主题](assets/status-1.3.png)

## 快速开始

1. 安装官方 Codex Windows 桌面客户端，使用 ChatGPT 账号登录。
2. 将 `CodexAutoResume.exe` 保存到固定目录并双击。程序自带 .NET 运行时，无需终端或管理员权限。此版本未签名，可用 [SHA-256 校验文件](https://github.com/zhudaii/codex-auto-resume/releases/download/v1.3.1/SHA256SUMS.txt) 核对下载内容。
3. 确认窗口下方显示「Codex 已连接」。首次启动默认监控全部会话，回看最近 **24 小时**内的额度中断。只想观察时点「暂停自动续跑」。只想接续一个任务时，选中对应行并点「只监控所选」。
4. 关闭窗口后程序仍在托盘运行。单击托盘图标可重新打开，选择托盘菜单里的「退出」才会停止监控。开机自启默认关闭。

**本项目为独立开发的第三方工具，与 OpenAI 无隶属关系。** 仅在官方确认普通额度可用后继续，续跑会使用你的套餐额度。工具无需 API Key，不购买额度，不代替你作出审批决定。

## 什么时候会继续

- 仅处理官方记录为 `usageLimitExceeded` 的失败轮次。支持 5 小时和周额度，两者都用尽时等待较晚的重置时间，再向官方确认可用性。
- 沿用原会话 ID、工作目录、上下文和任务目标。再次遇限时重新等待。多个任务按队列处理，同一个失败轮次会去重。
- 正常结束、手动停止、已有新输入或等待审批时，不会自动重启。若需要人工处理，请回到原会话。
- 桌面端可以保持打开。确认由官方桌面端持锁时，继续消息交给它执行。空闲且没有写锁的会话由独立 App Server 恢复。无法确认写锁归属时继续等待。

**升级**前请等当前续跑任务结束，从旧版托盘菜单退出，再双击新版。程序保留已有队列、监控范围和主题选择。若使用开机自启，请先在旧版取消勾选，再到新版重新勾选。

## 界面与快捷键

- 主窗口和托盘菜单默认使用白色调的「晨光」。点击右上角的月亮切换到「月夜」，点击太阳切回浅色。重启和升级都会保留手动选择。灯塔在暂停、只读、连接异常或计费保护时熄灯。请以标题和说明里的实际状态为准。
- 两个分段条和托盘提示统一显示**剩余额度**。悬停可查已用比例。卡片内列出本地重置时间和倒计时，F5 或右上角的刷新图标可立即复核。重置后还需确认官方许可。
- 「会话监控」显示近期会话和全部活动任务。「续跑记录」显示额度窗口与接续次数。点击行尾箭头、右键或按 Enter 打开详情，可查目录、模型、会话编号、复查时间及取消操作。双击行可在 Codex 中打开原会话。
- Ctrl+F 或 Ctrl+K 搜索标题、目录、状态、模型和会话编号。搜索仅过滤显示内容。Ctrl+Tab 切换列表。Esc 依次关闭详情、清空搜索或收起窗口。
- 需要限制监控范围时，在「会话监控」选中一行，点「只监控所选」。选择会在重启后保留，点击「监控全部会话」并确认可恢复默认范围。若其他会话还有活动任务，请先处理它们。

## 如何处理队列

| 面板状态 | 含义和操作 |
| --- | --- |
| 等待额度恢复 | 已发现明确的套餐额度中断。按 F5 可立即复核。两个窗口都耗尽时，先等较晚的重置时刻。 |
| 等待桌面端释放 | 持锁进程未通过识别，或已禁用桌面端排队。关闭占用该会话的客户端后会自动复查。 |
| 排队待续跑、正在恢复会话 | 依次核对账号、工作目录、模型、目标、最后轮次和官方许可。可取消所选任务。 |
| 续跑执行中 | 独立进程正在执行。可停止该轮次。暂停自动续跑只阻止新任务。 |
| 桌面端处理中 | 已核实继续消息的编号。双击该行打开原会话，在官方桌面端审批、回答或停止。「停止跟踪」不会中断桌面端正在执行的工作。 |
| 已完成、已停止、已取消 | 该次中断不再重试。正常结束、主动停止、已归档、新用户输入、目标暂停或被更改都优先于旧计划。 |
| 等待人工审批、需人工处理 | 独立续跑一旦需要人工输入就会停下，请回原会话核实。工具不代答、不批准，也不会自动重发结果不明的消息。 |

每次接续都是原会话中的一个新轮次。模型可以看到历史，但因中断而失去的进程内存和未保存的工具结果无法复原。涉及外部写入时，请检查上一次操作是否已生效。实验性桌面排队接口没有原子的“仅当末轮未变才提交”参数，手动接管前建议先取消相应等待项。

## 用量和本地数据

- 仅使用桌面包自带的 `codex.exe app-server` 和 ChatGPT 登录。只在官方明确允许普通用量且没有满额窗口时发送。自动继续仍会使用正常套餐额度。程序没有付费 API、切换账号、购买点数或兑换重置次数的路径。遇到可用额外点数、按量计费或无法确认计费状态时转人工。
- 不点击屏幕、不更改官方程序或直接写 Codex 数据库、凭据和历史文件。会话输入、恢复和必要的撤回均经官方接口进行。
- 数据默认在 `%LOCALAPPDATA%\CodexAutoResume`。`state.json` 保存会话标题、目录、轮次编号、账号与目标摘要、排队进度和额度状态，属于本机私有数据。`logs\codex-auto-resume.log` 只记录运行状态、会话短编号和诊断信息。可从面板打开日志文件夹。切换主题时单独写入 `theme.txt`，不修改监控设置。
- 如需调整默认值，先退出托盘程序，再编辑同目录的 `settings.json`。文件不存在时可按下方内容建立。自启项由面板独立管理，存放在当前用户的 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`。移动 EXE 前请关闭自启，移到新位置后重新勾选。

```json
{
  "Paused": false,
  "UseDesktopQueue": true,
  "ResumeLookbackHours": 24,
  "RolloutPollSeconds": 5,
  "RecoveryPollSeconds": 15,
  "DesktopRetrySeconds": 3
}
```

`UseDesktopQueue=false` 会在任何外部进程占用写锁时等待。`ResumeLookbackHours` 可设为 1 到 720 小时。`RolloutPollSeconds` 保留旧设置名，现用于通过官方协议扫描会话。无明确重置时间时按 `RecoveryPollSeconds` 复查。状态文件异常时保留原文件并暂停，避免丢失去重记录。

图形面板的选择与全局模式共享去重记录。维护者也可以用 `--thread <UUID>` 启动锁定范围的独立实例。该参数使用数据目录下的 `single\<UUID>`，不提供切换到全部会话或修改自启的按钮。此模式的历史与全局队列隔离，日常使用优先在面板中切换。

## 构建与测试

使用 .NET 10 SDK 在 Windows 11 x64 上构建。以下命令从仓库根目录运行。生成的单文件位于 `artifacts/publish/CodexAutoResume.exe`。

```powershell
dotnet publish src/CodexAutoResume/CodexAutoResume.csproj -c Release -r win-x64 --self-contained true --artifacts-path artifacts/build -o artifacts/publish
```

回归测试使用 Python 3.10 或更高版本、PowerShell 和官方桌面包中的 CLI。测试在独立目录创建合成身份，通过本机回环服务模拟额度和模型响应。不要将测试目录设为真实的 Codex 主目录。

```powershell
$cli = Join-Path (Get-AppxPackage OpenAI.Codex).InstallLocation 'app\resources\codex.exe'
python -B scripts/verify_release.py --codex-exe "$cli" --ui
```

没有交互式桌面时省略 `--ui`。跨版本升级测试另需通过 `--baseline` 指定旧版 EXE。测试结果保存在 `artifacts/tests/verification` 下。详见[测试覆盖与限制](docs/VERIFICATION.md)。

已验证桌面包 `26.1218.6710.0` 与内置 CLI `0.180.0-alpha.5.1`。程序在运行时检查版本和接口。实验性队列协议可能随桌面端更新而变化，不能保证所有未来版本兼容。

[程序入口](src/CodexAutoResume/Program.cs) · [自动续跑逻辑](src/CodexAutoResume/Orchestrator.cs) · [接口调查](docs/INVESTIGATION.md) · [隔离回归脚本](scripts/verify_release.py)
