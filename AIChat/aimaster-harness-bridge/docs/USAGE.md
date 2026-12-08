# 使用说明

## 0. 开始前

- **开一个新会话**。Codex 对端工具在会话创建时装配，已经开着的旧会话里看不到 `codex_peer_*`。
- Codex 已登录：终端里 `codex --version` 能跑通（插件会用它自己的登录态）。
- AIMaster 桌面端与本机 DSH 在同一台机器上，AIMaster 版本包含「DeepSeek Harness」本机连接器。

## 1. AIMaster 桌面连接

装好插件后不需要额外操作：DSH 启动时把本机端点写进
`%LOCALAPPDATA%\AIMaster\harness-desktop-link.json`。在 AIMaster 聊天室里点「+ Agent」选
DeepSeek Harness，它会在「指定原客户端对话」里直接列出本机 DSH 的会话；选中后继续在桌面端
处理同一会话。

排障：

| 现象 | 原因 | 修法 |
|---|---|---|
| AIMaster 里看不到本机 DSH | 描述文件不存在或 PID 校验失败 | 确认 DSH 桌面端在运行、插件已启用 |
| 列表出来但发消息失败 | DSH 已重启、描述文件是旧的 | 重启 DSH 后重新选择会话 |
| 需要改描述文件位置 | 自定义 `AIMASTER_HARNESS_LINK_DESCRIPTOR` | AIMaster 与 DSH 两边设置同一路径 |

## 2. Codex 对端

不用记工具名，直接说人话：

| 你说 | 发生的调用 |
|---|---|
| 「问 Codex 这个仓库的构建流程是什么」 | `codex_peer_say(wait=true)` → 返回它的回答 |
| 「让 Codex 把 auth 模块的 token 刷新补上，改完告诉我动了哪些文件」 | `codex_peer_say(wait=true)` → 回答 + 实际执行的命令 |
| 「Codex 那边有什么要告诉我的？」 | `codex_peer_inbox()` |
| 「派给 Codex，先不用等」 | `codex_peer_say(wait=false)`，之后用 `codex_peer_status` 看进度 |
| 「让 Codex 停下」 | `codex_peer_interrupt()` |

`thread` 从 `codex_peer_status` 输出的 `defaultThread` 或 `threads[].id` 里拿。跨任务建议开新线程，
上下文会在同一线程里累积。

### 第一次调用会发生什么

1. 探测 `http://127.0.0.1:8790/health`；
2. 没起来就按配置 `pythonPath` → 环境变量 `CODEX_PEER_PYTHON` →
   `$DSH_HOME/dsh-runtimes/.../python.exe` → `python3` → `python` 找一个解释器，
   `detached` 拉起 `daemon/peer_daemon.py`；
3. 最多等 40 秒就绪，之后所有调用复用同一个进程。

| 报错 | 原因 | 修法 |
|---|---|---|
| `no usable python interpreter` | 没找到解释器 | 配置 `pythonPath` 指到 `python.exe` |
| `daemon did not become ready within 40s` | 子进程起崩了 | 前台手工跑一次看日志 |
| `peer /say -> 500: unknown thread` | `thread` 写错 | 用 `codex_peer_status` 拿正确的 id |

## 3. 开关

打开 **插件 → AIMaster × Codex 对端**，页面显示对端状态与三个开关：

```
● 已连接 · G:/zeng/github
   [x] 自动批准        关闭后，Codex 每次想跑命令或改文件都会问你
   [x] 允许改文件和跑命令   关闭后只能读
   [x] 派活后等它做完
```

Codex 请求权限时会在这里出现「允许 / 拒绝」。

## 4. 让 Codex 主动回报（一次性）

在 Codex 侧注册回信道：

```bash
codex mcp add dsh-peer -- python <插件目录>/daemon/peer_mcp.py
```

之后 Codex 多出 `dsh_send_message` / `dsh_inbox` / `dsh_status` 三个工具，它写的话会进
`codex_peer_inbox`。

## 5. 已知边界

- `danger-full-access` 等于给 Codex 完全的本机权限，只在你信任的仓库上开。
- 守护进程不随 DSH 退出；改端口后请先结束旧端口的 python 进程，再触发一次调用。
- 同一个 thread 反复追问会累积上下文，跨任务请开新线程。
