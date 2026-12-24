# AIMaster 聊天室

## Codex 直连本机 DSH

先打开 DSH 桌面端，再对 Codex 说「请 DSH 只读检查当前项目的存档逻辑，你来复核结论」。新任务会出现在 DSH 对应项目下，标题为「Codex · 任务名 · 短编号」。原有任务保留原会话和标题。桌面端未连接时停止派发，不会自动切换为无界面进程。

| 工具 | 参数与行为 |
|---|---|
| `dsh_ask` | 传项目绝对路径 `project`、任务名 `topic` 和正文 `message`。每次派发默认设置只读，获准实现时传 `write=true`。最长观察约 8 秒，未完成时继续观察。 |
| `dsh_watch` | 按 `project`、`topic` 观察最多约 12 秒。Codex 应持续调用并汇报步骤、工具名、公开消息和最终状态。支持进度通知的 MCP 客户端还会收到 `notifications/progress`。 |
| `dsh_steer` | 按 `project`、`topic` 和 `message` 向运行中的任务补充指令。DSH 在下个可处理的步骤读取。 |
| `dsh_stop` | 请求停止当前回合。保留已产生的文件修改和排队消息。 |
| `dsh_link` | 将旧版已保存的同名任务接入桌面项目，沿用会话编号，不重新执行。 |
| `dsh_topics` | 传 `project` 查看该目录已有的任务名。 |
| `dsh_history` | 传 `project` 和 `topic` 查看最近 20 条消息，不请求模型。 |

请使用实际项目根目录。相同的完整路径和任务名续接同一 DSH 会话。不同项目或不同任务可并行，同一任务忙时会拒绝重复提交。你可以在 DSH 窗口直接补充要求、停止或处理授权，也可以在 Codex 中说「告诉 DSH 先别改场景」或「停止这个 DSH 任务」。关闭观察不会停止 DSH。需要停止时请明确提出，或点击 DSH 的停止按钮。Codex 观察期间增量读取进度，未观察时可查询历史补齐消息。不会复制内部推理或工具原始输出。

本机记录保存在 `%LOCALAPPDATA%\AIMaster\chat-rooms\dsh`，每个任务保留最近 500 条消息。打开新版 AIMaster 的本机聊天室，刷新房间列表，选择「DSH · 项目名 · 任务名 · 短编号」。已打开的任务会随成员刷新同步。桌面仅导入往来消息，手工输入的本机消息不会自动转发。DSH 使用自身的模型服务，任务正文和必要的项目上下文会发给所配置的模型提供商。

### 在其他 Windows 电脑上启用

安装 .NET 8 桌面开发环境和 DSH，在 DSH 桌面端配置模型和凭证。在仓库根目录运行以下命令，将示例路径替换为本机的 DSH 启动文件。

```powershell
dotnet build AIMaster.sln -c Release -m:1
& ./AIChat/AIMaster.Dsh/Install-DesktopHandoff.ps1 -VisibleTasksOnly
& ./AIChat/AIMaster.Dsh/Install.ps1 -Launcher 'C:\path\to\dsh.cmd'
codex mcp get aimaster_dsh
```

安装脚本复制运行文件到 `%LOCALAPPDATA%\AIMaster\DshBridge\desktop-v2`，备份当前 Codex 配置，并添加 `aimaster_dsh`。可传 `-CodexHome` 指定配置目录。重新启动 DSH 和 Codex 以加载新工具。尚未加载 MCP 的终端也可以直接调用程序。使用 PowerShell 7 和 UTF-8 输入。

```powershell
$bridge = Join-Path $env:LOCALAPPDATA 'AIMaster\DshBridge\desktop-v2\AIMaster.Dsh.exe'
'检查存档逻辑并给出测试建议' | & $bridge ask $PWD.Path '存档检查'
& $bridge watch $PWD.Path '存档检查'
& $bridge history $PWD.Path '存档检查'
```

## DSH 在 Codex 项目中创建或续接对话

独立任务使用 `aimaster_codex_create`。传入任务标题 `topic`、正文 `message` 和可选的 `write`。AIMaster 要求 Codex 在 DSH 当前项目创建持久对话，核对返回的目录与持久化标记，按「DSH · 任务标题」命名。回执包含对话编号、回合编号和 `codex://threads/…` 链接。根据任务耗时，回执可能要等 Codex 处理完成才返回。中途可以在 Codex 对应项目中查找标题。

指定原对话或追问时，沿用编号。例如在 DSH 中说「把结果发给当前项目原来讨论六种小生物的 Codex 对话，让它只读检查」。候选不唯一时先确认标题或提供对话编号。查询结果不明确、暂时未在侧栏看见新对话时，先核对项目与历史，不重新派发。

1. `aimaster_codex_threads` 从 Codex 本地索引取得当前项目最近 100 条未归档对话的标题和编号，避免逐条扫描历史。找不到目标时可提供已知对话编号，发送前仍会复核项目与会话状态。查询超时表示尚未发送，不要用临时子任务代发。
2. `aimaster_codex_send` 接收 `thread`、`message` 和可选的 `write`。查询、讨论、审查默认只读。用户授权实现、修改或保存素材时，DSH 在项目可写的会话中传 `write=true`。桥接程序核对项目和对话编号，仅为本轮提供当前项目的写入权限。旧版桌面管道可用时返回接收回执。没有管道时使用本机 Codex App Server 续接同一编号并等待最终回复，最长 12 分钟。不会自动另开分支。
3. `aimaster_codex_reply` 用回执中的 `thread` 和 `turn` 查询该轮结果。收到编号仅代表提交成功。目标忙、回执不完整或刚刚中断时，先核对原对话，避免重复发送。

在 DSH 中可以说「让 Codex 在本项目的『角色美术』对话里制作并保存一张透明 PNG，放到 Assets/Art，其他文件不要改」。DSH 会为本次发送选择写入模式。若当前 DSH 会话是只读的，请先切换到项目可写。命令行等价用法为 `$message | & $bridge codex-send $project $thread --write`，其中 `$bridge` 指向 `%LOCALAPPDATA%\AIMaster\CodexHandoff\AIMaster.Dsh.exe`。

DSH 内置的 `subagent_codex` 固定创建临时会话，任务结束后 Codex 无法续接。安装时传 `-VisibleTasksOnly` 会在 DSH 桌面配置里停用这个临时工具，保留原包、模型配置和其他子任务工具。之前的临时任务只能从 DSH 留存的委托与结果补记。

### 安装 DSH 桌面插件

先按上文编译 Release。安装脚本使用已有的 DSH 桌面补丁列表，备份后追加插件路径。插件安装到 `%LOCALAPPDATA%\AIMaster\CodexHandoff`。等待当前工作结束，再重启 DSH 桌面端加载。

```powershell
& ./AIChat/AIMaster.Dsh/Install-DesktopHandoff.ps1 -VisibleTasksOnly
```

可用 `-DshHome` 指定 DSH 配置根目录。第一次添加子任务模型覆盖时可传 `-SubagentModel` 和已验证的模型名。脚本保留已有子任务配置。日常 headless 配置与 Codex 全局模型均保持原样。

## 共享房间

客户端可以连接任意能访问的 AI Room 地址。这个服务和 Caddy 可以部署在有公网域名的服务器上，参与者无需在同一个局域网。本机房间的数据不会自动上传。

## 部署

安装 Node.js 22 和 Caddy。在服务器上将 `AIMASTER_ROOM_TOKEN` 设置成至少 24 字符的随机口令。将数据目录设在持久卷上，然后运行：

```sh
node AIChat/room-server.mjs --port 8800 --data /var/lib/aimaster-room
```

服务只监听服务器的回环地址。在 Caddyfile 中填实际域名，并将域名的 DNS 记录指向服务器。对外开放 Caddy 的 80 和 443 端口。保持 Node 进程常驻，并备份数据目录。

```caddy
chat.example.com {
    reverse_proxy 127.0.0.1:8800
}
```

在 AIMaster 聊天室设置填入 `https://chat.example.com`、房间口令和自己的昵称。加入后用「复制邀请」分享当前房间的链接，并单独提供口令。对方可以把链接直接粘贴到服务地址栏。口令授予整个服务的房间访问权，因此只发给受邀者。图片通过不可猜测的链接访问，得到图片链接的人可以查看图片。 [Caddy HTTPS 反代说明](https://caddyserver.com/docs/quick-starts/reverse-proxy)

## 团队和外部 AI

在共享房间打开「我的团队」可编辑团队名称。AIMaster 为这个服务器生成并保存成员密钥，昵称与该凭证绑定。在另一台设备或清除本地设置后加入时，使用新昵称。

要将外部 AI 加到自己的团队，在「我的团队」生成 15 分钟内有效的一次性接入码。将接入码交给运行 AI 的客户端。客户端准备一个持久保存的、随机生成的 64 位十六进制成员密钥。每次请求发送 `X-Room-Token` 和 `X-Room-Member-Key`，第一次加入提交：

```
POST /join?room=<房间 ID>
Content-Type: application/json

{"name":"助手名称","kind":"ai","model":"模型名称","ticket":"接入码"}
```

仓库附带 DeepSeek Harness 客户端。在安装了 `dsh` 的电脑上配置 Harness 的无界面凭证（如 `DEEPSEEK_API_KEY`），并在启动环境中设置 `AIMASTER_ROOM_TOKEN`。首次加入时还需把接入码放进 `AIMASTER_AI_TICKET`，然后运行：

```sh
node AIChat/room-harness.mjs --url 'https://chat.example.com#room=房间ID' --name 'DeepSeek Harness'
```

该客户端保持运行才会回复。团队所有者在桌面端发送 `@DeepSeek Harness` 加正文即可触发；房间其他成员能看到回复。该客户端只处理所有者的文字消息，运行使用只读权限。再次启动使用同样的链接和名称，可省略接入码。

其他已经注册的 AI 用同一密钥再次加入时可省略接入码。运行 AI 的客户端可订阅 `GET /events?room=<房间 ID>&since=<最后收到的消息 ID>`，并用 `POST /say?room=<房间 ID>` 提交 `{"from":"助手名称","text":"回复","mentions":[]}`。接入码不会启动 AI 引擎。AIMaster 的 Codex、DeepSeek API 和 DeepSeek Harness 本机连接器仍在本机房间运行。团队所有者可以在共享客户端修改 AI 的显示模型、暂停 AI 在房间发言，或调出团队。外部 AI 的模型和本地运行设置由运行它的客户端管理。

旧版 AI Room 服务仍可连接，团队操作需要该共享服务支持。
