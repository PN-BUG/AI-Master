# AIMaster × Codex 对端

一个插件同时提供 AIMaster 与 DeepSeek Harness 之间的两半能力：

| 能力 | 入口 | 不装会怎样 |
|---|---|---|
| **AIMaster 桌面连接** | AIMaster 聊天室添加「DeepSeek Harness」成员时自动发现 | AIMaster 只能用 `dsh web` 启动链接或命令行模式接入 |
| **Codex 对端** | DSH 里的 `codex_peer_say` / `codex_peer_status` / `codex_peer_inbox` / `codex_peer_interrupt` | DSH 无法把活派给常驻 Codex，也收不到它的回报 |

## AIMaster 桌面连接

插件在 `127.0.0.1` 上发布一个只接受本机请求的端点，把端口、PID 与随机令牌写进
`%LOCALAPPDATA%\AIMaster\harness-desktop-link.json`。AIMaster 启动时读取该文件，
校验进程后即可创建/列出/推进会话、执行只读或 `workspace-write` 权限命令。
令牌不落日志；DSH 退出时删除描述文件。

## Codex 对端

打开 **插件 → AIMaster × Codex 对端** 是开关页：

```
● 已连接 · G:/zeng/github
   [x] 自动批准        关闭后，Codex 每次想跑命令或改文件都会问你
   [x] 允许改文件和跑命令   关闭后只能读
   [x] 派活后等它做完
```

| 工具 | 作用 |
|---|---|
| `codex_peer_say` | 给 Codex 派活或追问，默认等这一轮结束并返回它的回答与实际执行的命令 |
| `codex_peer_status` | 对端是否活着、线程状态、最近回答、未读消息数 |
| `codex_peer_inbox` | 读 Codex 主动留给 DSH 的话（进度、提问、交接请求） |
| `codex_peer_interrupt` | 打断 Codex 正在跑的那一轮 |

第一次调用会探测 `http://127.0.0.1:8790/health`，没起来就按 `pythonPath` →
`CODEX_PEER_PYTHON` → DSH 自带 Python → `python3` → `python` 的顺序拉起
`daemon/peer_daemon.py`（`detached`，不随 DSH 退出而停止，便于多会话共用）。

## 配置

在 profile 的 `cordis.patch.yml` 里覆盖这一行的 `config`：

| 键 | 默认 | 说明 |
|---|---|---|
| `port` | `8790` | Codex 对端守护进程端口 |
| `workdir` | 进程工作目录 | Codex 所在的工作区 |
| `sandbox` | `danger-full-access` | 传给 Codex 的沙箱模式 |
| `approval` | `accept` | Codex 请求提权时自动批准还是拒绝 |
| `autoStart` | `true` | 守护进程没起时自动拉起 |
| `codexHome` | 空 | 指定 `CODEX_HOME`，隔离登录态 |
| `pythonPath` | 自动探测 | 跑守护进程的 Python 解释器 |

AIMaster 连接使用随机端口，没有配置项；设置环境变量
`AIMASTER_HARNESS_LINK_DESCRIPTOR` 可以把描述文件改到别处（AIMaster 侧需同步）。

## 必须知道的限制

- **`danger-full-access` 等于给 Codex 完全的本机权限。** Codex 自带的 Windows 沙箱在 DSH
  沙箱内起不来，所以默认全权限；只在你信任的仓库上开。
- Codex 对端守护进程由插件拉起后**不会随 DSH 退出而停止**；需要重启时结束该端口的
  python 进程即可。
- 两个能力互不阻塞：桌面连接需要的 Host 服务缺失时 Codex 工具照常可用，反之亦然。
- 关闭本插件会同时失去两半能力；只想关一半，就在安装后停用对应的组件（本包只有一个组件，
  两半一起开关）。
