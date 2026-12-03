# AIMaster 共享房间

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
