using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace AIMaster.Services;

/// <summary>轻量级运行时本地化；只翻译应用自带文案，不触碰用户输入。</summary>
public static class LocalizationService
{
    public const string Chinese = "zh-CN";
    public const string English = "en-US";

    private static readonly Dictionary<string, string> ZhToEn = new(StringComparer.Ordinal)
    {
        ["💬 AI聊天室"] = "💬 AI Chat Room",
        ["和其他设备上的人和 AI 聊天"] = "Chat with people and AI on other devices",
        ["SoftwareToolkit · 工具工作台"] = "SoftwareToolkit · Tool Workspace",
        ["工具工作台"] = "Tool Workspace", ["把工具放在顺手的地方"] = "Keep every tool within reach",
        ["拖入文件即可添加"] = "Drop a file to add it", ["设置与偏好"] = "Settings & preferences",
        ["搜索名称、标签、描述…"] = "Search names, tags, descriptions…", ["清空搜索 · Esc"] = "Clear search · Esc",
        ["＋  添加工具"] = "+  Add tool", ["我的工作空间 / 工具库"] = "MY WORKSPACE / TOOL LIBRARY",
        ["全部工具"] = "All tools", ["我的收藏"] = "Favorites", ["最近使用"] = "Recently used",
        ["正在加载工具"] = "Loading tools", ["刷新"] = "Refresh", ["重新扫描工具 · F5"] = "Rescan tools · F5",
        ["排序"] = "Sort", ["排序方式"] = "Sort by", ["常用优先"] = "Most used", ["名称 A → Z"] = "Name A → Z",
        ["收藏优先"] = "Favorites first", ["多选"] = "Select", ["切换列表"] = "List view",
        ["这里还没有工具"] = "No tools here yet", ["添加一个工具，开始整理你的工作空间。"] = "Add a tool to start organizing your workspace.",
        ["清除筛选"] = "Clear filters", ["添加工具"] = "Add tool", ["编辑"] = "Edit", ["删除"] = "Delete",
        ["收藏"] = "Favorite", ["取消收藏"] = "Unfavorite", ["收藏工具"] = "Favorite tool",
        ["启动 ↗"] = "Launch ↗", ["启动  ↗"] = "Launch  ↗", ["启动工具  ↗"] = "Launch tool  ↗",
        ["编辑、打开位置与其他操作"] = "Edit, open location, and more", ["完成"] = "Done", ["全选"] = "Select all",
        ["已选择 0 个"] = "0 selected", ["Ctrl+F 搜索  ·  双击 / Enter 启动"] = "Ctrl+F search  ·  Double-click / Enter to launch",
        ["就绪"] = "Ready", ["搜索工具"] = "Search tools",
        ["开发"] = "Development", ["工具"] = "Tools", ["网络"] = "Network", ["图形"] = "Graphics",
        ["音频"] = "Audio", ["文档"] = "Documents", ["游戏"] = "Games", ["系统"] = "System",
        ["安全"] = "Security", ["数据"] = "Data", ["文本"] = "Text", ["计算"] = "Calculators",
        ["终端"] = "Terminals", ["协作"] = "Collaboration", ["诊断"] = "Diagnostics", ["编辑器"] = "Editors",
        ["娱乐"] = "Entertainment", ["共享"] = "Sharing", ["效率"] = "Productivity", ["示例"] = "Samples",
        ["管理"] = "Management", ["自动化"] = "Automation", ["开发工具"] = "Developer tools",
        ["记事本"] = "Notepad", ["计算器"] = "Calculator", ["命令提示符"] = "Command Prompt",
        ["资源管理器"] = "File Explorer", ["画图"] = "Paint", ["注册表编辑器"] = "Registry Editor",
        ["Ping 谷歌"] = "Ping Google", ["路由追踪"] = "Route Trace", ["IP 配置"] = "IP Configuration",
        ["截图工具"] = "Snipping Tool", ["任务管理器"] = "Task Manager", ["字符映射表"] = "Character Map",
        ["DeepL 翻译"] = "DeepL Translate", ["局域网文件共享"] = "LAN File Share",
        ["示例插件工具"] = "Sample Plugin Tool", ["定时任务管理器"] = "Task Scheduler",

        ["⚙️ 设置"] = "⚙️ Settings", ["设置"] = "Settings", ["自定义 SoftwareToolkit 的行为和外观"] = "Customize SoftwareToolkit behavior and appearance",
        ["🌐 界面语言"] = "🌐 Interface language", ["选择应用显示语言，保存后立即生效"] = "Choose the app display language; changes apply after saving",
        ["⌨️ 全局热键"] = "⌨️ Global hotkey", ["设置显示/隐藏主窗口的快捷键"] = "Set the shortcut to show or hide the main window",
        ["恢复默认"] = "Restore default", ["支持组合: Ctrl, Alt, Shift, Win + A~Z / F1~F12"] = "Supported: Ctrl, Alt, Shift, Win + A–Z / F1–F12",
        ["🎯 行为"] = "🎯 Behavior", ["开机自动启动 SoftwareToolkit"] = "Start SoftwareToolkit with Windows",
        ["启用后，系统启动时自动运行本程序（注册表 Run 项）"] = "Automatically runs the app when Windows starts (registry Run entry)",
        ["关闭窗口时最小化到系统托盘（而非退出）"] = "Minimize to the system tray when closing",
        ["启用后，点击 ❌ 会隐藏到托盘图标，右键托盘图标可选择退出"] = "Closing hides the app in the tray; right-click the tray icon to exit",
        ["ℹ️ 关于"] = "ℹ️ About", ["应用:"] = "App:", ["版本:"] = "Version:", ["配置:"] = "Config:",
        ["🗑️ 卸载 SoftwareToolkit"] = "🗑️ Uninstall SoftwareToolkit", ["删除所有文件、配置和注册表项，彻底移除本程序"] = "Remove all app files, settings, and registry entries",
        ["取消"] = "Cancel", ["保存"] = "Save", ["保存并应用"] = "Save & apply", ["关闭"] = "Close",

        ["AIMaster"] = "AIMaster", ["看清额度跑道，在撞线之前停下来。"] = "See your quota runway and stop before the limit.",
        ["控制中心"] = "Control center", ["工作空间"] = "WORKSPACE", ["本地工作空间"] = "Local workspace",
        ["外观与应用"] = "Appearance & app", ["关于 AIMaster"] = "About AIMaster",
        ["安全阈值与通知"] = "Thresholds & alerts", ["每日用量预算"] = "Daily usage budget", ["设备用量"] = "Device usage",
        ["更新说明"] = "What's new", ["调整保护策略、浮窗字号和每日用量预算。"] = "Configure guard thresholds, floating font size, and daily usage budgets.",
        ["官网"] = "Website",
        ["Codex 总额度"] = "Codex total quota", ["7 天窗口"] = "7-day window", ["5 小时窗口"] = "5-hour window",
        ["↻ 立即同步"] = "↻ Sync now", ["▣ 悬浮监控"] = "▣ Floating monitor", ["正在同步"] = "Syncing",
        ["主额度跑道"] = "PRIMARY QUOTA RUNWAY", ["等待额度数据"] = "Waiting for quota data", ["暂停线"] = "Pause limit",
        ["额度窗口"] = "QUOTA WINDOWS", ["账户可能同时返回总额度和特定模型额度；守卫以最高占用为准。"] = "The account may return total and model-specific quotas; the guard uses the highest usage.",
        ["任务闸门"] = "TASK GUARD", ["额度安全，当前无需暂停"] = "Quota safe — no pause needed",
        ["运行态只对当前 App Server 连接可见；其他 Codex 窗口可能显示为历史记录。"] = "Live state is visible only to this App Server connection; other Codex windows may appear as history.",
        ["暂停可见任务"] = "Pause visible tasks", ["解除本地闸门"] = "Release local guard",
        ["消耗预测 / 近 7 日"] = "USAGE FORECAST / LAST 7 DAYS", ["消耗预测 / 本周"] = "USAGE FORECAST / THIS WEEK",
        ["账号"] = "Account", ["本机"] = "This device", ["汇总该账号所有设备的用量"] = "Includes usage from all devices on this account",
        ["本周剩余额度"] = "WEEKLY QUOTA REMAINING", ["估算"] = "Estimated", ["预测"] = "Forecast",
        ["近 7 日 TOKEN"] = "LAST 7 DAYS TOKENS", ["等待数据"] = "Waiting for data", ["日均 TOKEN"] = "DAILY TOKENS",
        ["日均额度"] = "DAILY QUOTA", ["最近任务"] = "RECENT TASKS", ["等待连接"] = "Waiting to connect",
        ["保护策略"] = "GUARD POLICY", ["刻度线使用账户返回的百分比；不同模型可能拥有独立窗口。"] = "Thresholds use account percentages; models may have separate windows.",
        ["预警线"] = "Warning", ["达到暂停线后中断当前连接可见任务"] = "Interrupt visible tasks when the pause limit is reached",
        ["浮窗字号（100–150%）"] = "Floating font size (100–150%)",
        ["额度预警通知栏提示"] = "Quota warning notifications",
        ["启用每日账号额度预警"] = "Enable daily account quota warning",
        ["每日预警线（0.1–100%）"] = "Daily warning (0.1–100%)",
        ["等待每日额度数据"] = "Waiting for daily quota data",
        ["使用推荐值"] = "Use recommendation",
        ["完整用量数据不足，暂不能推荐；可手动填写。"] = "Not enough complete usage data to recommend a limit; enter one manually.",
        ["按账号本周期 Token 比例与周额度占用估算，包含所有设备；非官方每日额度账单。"] = "Estimated from account token shares and weekly usage for this cycle, across all devices; not an official daily quota bill.",
        ["重置信号"] = "RESET SIGNALS",
        ["● 最新重置信号"] = "● LATEST RESET",
        ["账户额度"] = "Account quota", ["其他额度窗口"] = "Other quota windows",
        ["历史公告"] = "Earlier announcements", ["监测设置"] = "Monitoring settings",
        ["自动监测重置信号（每 2 分钟）"] = "Monitor reset signals (every 2 minutes)",
        ["新信号及账号额度恢复时通知"] = "Notify on new signals and account quota recovery",
        ["等待重置信号"] = "Waiting for reset signals",
        ["上次重置记录未知"] = "Last recorded reset unknown",
        ["官方账号数据：尚未检测到额度恢复"] = "Official account data: no recovery detected yet",
        ["社区转述和预告不代表额度已到账；以官方账号数据为准。"] = "Community reports and previews do not confirm recovery; check official account data.",
        ["数据来源：codex-reset.com"] = "Data: codex-reset.com",
        ["每 2 分钟自动检查"] = "Automatically checked every 2 minutes",
        ["查看原文"] = "View source",
        ["超出暂停线时中断可见任务并提示（窗口打开时监控）"] = "Interrupt visible tasks and alert when over the limit (while this window is open)",
        ["数据只保存在本机；认证由 Codex 管理。"] = "Data stays on this device; authentication is managed by Codex.",
        ["AI 任务悬浮监控"] = "AI task floating monitor", ["正在连接"] = "Connecting", ["连接中"] = "Connecting",
        ["读取最近任务…"] = "Reading recent task…", ["剩余额度"] = "QUOTA LEFT", ["当前推理模型"] = "CURRENT MODEL",
        ["取消置顶"] = "Unpin", ["保持置顶"] = "Keep on top", ["关闭悬浮窗"] = "Close floating monitor", ["切换语言"] = "Switch language",
        ["未命名任务"] = "Untitled task", ["暂无最近任务"] = "No recent tasks", ["模型未知"] = "Unknown model",
        ["额度窗口未知"] = "Unknown quota window", ["重置时间未知"] = "Reset time unknown", ["时间未知"] = "Time unknown",
        ["推理中"] = "Running", ["等待批准"] = "Awaiting approval", ["等待输入"] = "Awaiting input",
        ["已暂停"] = "Paused", ["已完成"] = "Completed", ["异常"] = "Error", ["历史记录"] = "History",
        ["立即刷新"] = "Refresh now", ["立即收起"] = "Collapse now", ["展开浮窗"] = "Expand window",
        ["靠边自动收起"] = "Auto-hide at edge", ["刷新频率"] = "Refresh interval", ["悬停展开"] = "Hover to expand",
        ["保护策略已保存并应用"] = "Guard policy saved and applied", ["设置已保存并应用"] = "Settings saved and applied",
        ["折叠卡片"] = "Collapse card", ["展开卡片"] = "Expand card", ["拖动调整布局"] = "Drag to rearrange",
        ["本机消耗"] = "LOCAL USAGE", ["TOKEN / 本周"] = "TOKENS / THIS WEEK",
        ["常用模型"] = "TOP MODEL",
        ["等待本地记录"] = "Waiting for local records", ["等待账户与本机记录"] = "Waiting for account and local records",
        ["本机 Token 来自本地会话日志；账户 Token 来自 Codex 用量历史。"] = "Local tokens come from on-device session logs; account tokens come from Codex usage history.",
        ["额度占比按同周期 Token 比例估算，不等于官方设备账单。"] = "Quota attribution is estimated from same-period token ratios; it is not an official per-device bill.",
        ["项目消耗分布"] = "USAGE BY PROJECT", ["本周暂无本地 Token 记录"] = "No local token records this week",
        ["未归属项目"] = "Unassigned",
        ["当日消耗 / 时段"] = "TODAY / HOURLY USAGE", ["TOKEN / 今日"] = "TOKENS / TODAY",
        ["周总额度占比暂不可用"] = "Weekly quota share unavailable",
        ["按账号本周 Token 历史与周窗口已用比例估算，不是官方逐日账单。"] = "Estimated from this week's account token history and weekly-window usage; this is not an official daily bill.",
        ["今日每小时消耗"] = "TODAY'S HOURLY USAGE", ["00–23 时"] = "00–23 HOURS",
        ["今日暂无本机 Token"] = "No local tokens today",
        ["共享统计"] = "SHARED USAGE", ["启用共享统计"] = "Enable shared usage",
        ["清零方式"] = "Reset policy", ["固定每周"] = "Fixed weekly", ["重置时清零"] = "Clear on reset",
        ["不清零"] = "Never clear", ["手动清零"] = "Clear manually", ["恢复"] = "Restore",
        ["固定每周：本周一至今；重置时清零：上次官方周额度重置至今；不清零：持续累计。仅影响当前设备，切换后立即保存并按时间范围重新计算。"] =
            "Fixed weekly: Monday to now. Clear on reset: last official weekly quota reset to now. Never clear: keep accumulating. Switching saves the policy and recalculates this device's usage for that time range.",
        ["当前设备统计范围：全部本地历史"] = "This device's period: all local history",
        ["仅清零当前设备的共享计数，不删除本地会话记录。"] = "Clear shared counts for this device only; local session logs are retained.",
        ["撤销当前方式最近一次手动清零，并保留之后新增用量；仍按所选时间范围统计。"] =
            "Undo the last manual clear for this policy and retain subsequent usage, within the selected time range.",
        ["使用相同同步密钥的设备归为一组；不会上传 Codex 凭证、任务内容、项目名称或路径。"] = "Devices using the same sync key form a group; Codex credentials, task content, project names, and paths are never uploaded.",
        ["服务器地址"] = "Server URL", ["设备名称"] = "Device name", ["同步密钥"] = "Sync key",
        ["生成密钥"] = "Generate key", ["复制密钥"] = "Copy key", ["保存并同步"] = "Save & sync",
        ["等待共享设置"] = "Waiting for sharing settings", ["暂无共享设备数据"] = "No shared device data",

        ["数据源"] = "DATA SOURCE", ["账户余额"] = "ACCOUNT BALANCE", ["余额"] = "Balance",
        ["DeepSeek 接入"] = "DEEPSEEK ACCESS", ["平台 Token（可选）"] = "Platform token (optional)",
        ["API Key"] = "API key",
        ["保存 DeepSeek 配置"] = "Save DeepSeek settings", ["打开 DeepSeek 平台"] = "Open DeepSeek Platform",
        ["DeepSeek 配置已保存"] = "DeepSeek settings saved",
        ["API Key 与平台 Token 相互独立：余额来自 API Key，用量明细需要平台 Token。"] =
            "The API key and Platform token are independent: the API key supplies the balance; the Platform token supplies usage details.",
        ["设置保存在本机；API Key 与平台 Token 使用 Windows DPAPI 加密。"] =
            "Settings stay on this device; the API key and Platform token are encrypted with Windows DPAPI.",
        ["获取方法：登录 platform.deepseek.com 后按 F12 打开开发者工具 → 网络(Network) → 任意 /api/ 请求 → 复制请求头 Authorization 的 Bearer 值。"] =
            "To get it: sign in to platform.deepseek.com, press F12 to open DevTools → Network, open any /api/ request, and copy the Authorization Bearer value from its request headers.",
        ["余额预警线"] = "Low balance warning",
        ["余额低于此值时高亮提示；0 表示关闭。"] = "Highlights the balance when it falls below this value; 0 disables the warning.",
        ["OpenCode Go 套餐 Key（可选）"] = "OpenCode Go plan key (optional)",
        ["填写后，浮窗与“账户额度”显示 OpenCode Go 套餐的 5h/周/月剩余，不再显示 DeepSeek 余额；留空则继续显示余额。"] =
            "When set, the floating monitor and the account card show the OpenCode Go 5h/week/month allowance instead of the DeepSeek balance; leave it empty to keep the balance.",
        ["获取方法：登录 opencode.ai/console → Go → API Key，复制 oc_sk_ 开头的完整密钥。"] =
            "To get it: sign in to opencode.ai/console → Go → API Key and copy the full key that starts with oc_sk_.",
        ["设置保存在本机；API Key、平台 Token 与 OpenCode Go Key 使用 Windows DPAPI 加密。"] =
            "Settings stay on this device; the API key, Platform token, and OpenCode Go key are encrypted with Windows DPAPI.",
        ["打开 OpenCode 控制台"] = "Open OpenCode Console",
        ["已保存 DeepSeek 与 OpenCode Go 配置"] = "DeepSeek and OpenCode Go credentials saved",
        ["已配置 OpenCode Go，账户额度显示套餐额度"] =
            "OpenCode Go configured; the account card shows the plan allowance",
        ["套餐额度"] = "PLAN QUOTA", ["套餐剩余"] = "PLAN LEFT",
        ["套餐额度充足"] = "Plan allowance available", ["套餐额度偏低"] = "Plan allowance low",
        ["套餐额度即将用尽"] = "Plan allowance nearly used",
        ["套餐同步暂不可用"] = "Plan sync unavailable",
        ["尚未读取到重置时间"] = "No reset time yet",
        ["等待 OpenCode Go 套餐数据"] = "Waiting for OpenCode Go plan data",
        ["DeepSeek 默认按账户余额计费；填写 OpenCode Go 套餐 Key 后，账户额度与浮窗改为显示套餐 5h/周/月剩余。预警线、暂停线、消耗预测与重置信号仅对 Codex 生效。"] =
            "DeepSeek bills against an account balance; a configured OpenCode Go key switches the account card and the floating monitor to the plan's 5h/week/month allowance. Thresholds, the guard, forecasts, and reset signals apply to Codex only.",
        ["套餐 5h"] = "Go 5h", ["套餐 周"] = "Go week", ["套餐 月"] = "Go month",
        ["读取 ~/.deepcode 中由 Deep Code 写入的本地会话索引；无需 Deep Code 正在运行。"] =
            "Reads the local session indexes Deep Code writes under ~/.deepcode; Deep Code does not need to be running.",
        ["DeepSeek 平台未提供分时用量；此卡显示当日总量。"] =
            "DeepSeek Platform does not expose hourly usage; this card shows the daily total.",
        ["本机 Token 来自 Deep Code 会话索引；DeepSeek 平台不提供逐条会话账单。"] =
            "Local tokens come from Deep Code session indexes; DeepSeek Platform does not expose a per-session bill.",
        ["查看 DeepSeek 账户余额与近期用量。"] = "Check the DeepSeek account balance and recent usage.",
        ["查看 Deep Code 最近任务与本地会话状态。"] = "Review recent Deep Code tasks and local session state.",
        ["分析 Deep Code 本机用量与 DeepSeek 平台统计。"] = "Explore Deep Code local usage and DeepSeek Platform totals.",
        ["余额可用"] = "Balance available", ["余额不足"] = "Balance insufficient",
        ["可用余额"] = "AVAILABLE BALANCE",
        ["余额偏低"] = "Low balance", ["余额同步暂不可用"] = "Balance sync unavailable",
        ["等待 DeepSeek 数据"] = "Waiting for DeepSeek data", ["未配置"] = "Not configured",
        ["今日"] = "Today", ["付费"] = "Paid", ["赠送"] = "Granted",
        ["应用设置"] = "App settings", ["当日消耗"] = "Today's usage",

        ["软件清单"] = "Software Inventory", ["我的软件清单"] = "My Software Inventory",
        ["扫描本机软件，挑选要保留或分享的应用，并维护可用的下载入口。"] = "Scan installed software, curate a shareable list, and maintain download links.",
        ["↻ 重新扫描"] = "↻ Rescan", ["设备软件"] = "DEVICE SOFTWARE", ["我的清单"] = "MY LIST",
        ["准备扫描"] = "Ready to scan", ["搜索名称、发布者或版本"] = "Search name, publisher, or version",
        ["选择当前结果"] = "Select current results", ["清空清单"] = "Clear list", ["导出分享页"] = "Export share page",
        ["复制分享文本"] = "Copy share text", ["正在扫描注册表、Store 应用并匹配 WinGet…"] = "Scanning registry and Store apps, then matching WinGet…",
        ["清单还是空的"] = "Your list is empty", ["到“设备软件”中勾选要加入的应用"] = "Select apps under Device Software to add them",
        ["软件"] = "Software", ["版本"] = "Version", ["来源"] = "Source", ["安装日期"] = "Installed",
        ["包 ID"] = "Package ID", ["下载链接（可直接修改）"] = "Download link (editable)", ["操作"] = "Actions",
        ["加入"] = "Add", ["移除"] = "Remove", ["下载"] = "Download", ["恢复自动"] = "Restore auto",
        ["加入或移出我的清单"] = "Add to or remove from my list",

        ["✏️ 编辑工具"] = "✏️ Edit tool", ["编辑工具"] = "Edit tool", ["配置工具的启动方式和属性"] = "Configure how the tool launches and its properties",
        ["工具名称 *"] = "Tool name *", ["描述"] = "Description", ["分类（如 开发/编辑器）"] = "Category (e.g. Development/Editors)",
        ["标签（逗号分隔）"] = "Tags (comma-separated)", ["启动类型"] = "Launch type", ["⚡ 可执行文件 (EXE/BAT/PS1)"] = "⚡ Executable (EXE/BAT/PS1)",
        ["⌨️ 命令 (CMD)"] = "⌨️ Command (CMD)", ["🌐 网址/URL"] = "🌐 Website/URL", ["🧩 插件 DLL"] = "🧩 Plugin DLL",
        ["🔨 一键编译 (Build)"] = "🔨 One-click build", ["📋 内置工具"] = "📋 Built-in tool",
        ["路径 / URL / 命令 *"] = "Path / URL / command *", ["浏览..."] = "Browse…", ["命令行参数（可选）"] = "Command-line arguments (optional)",
        ["以管理员身份运行"] = "Run as administrator", ["编译配置 (Release/Debug)"] = "Build configuration (Release/Debug)",
        ["输出目录（留空使用默认 publish 目录）"] = "Output directory (blank uses the default publish directory)",
        ["编译输出"] = "Build output", ["正在编译..."] = "Building…", ["📁 打开目录"] = "📁 Open folder", ["📂 打开 EXE"] = "📂 Open EXE",

        ["检查更新"] = "Check for updates", ["正在检查…"] = "Checking…",
        ["进入官网"] = "Visit website", ["在默认浏览器中打开 AIMaster 官网"] = "Open the AIMaster official website in your default browser",
        ["关于"] = "About", ["查看 AIMaster 信息与交流群"] = "View AIMaster information and community links",
        ["额度概览"] = "Quota overview", ["任务监控"] = "Task monitor", ["用量分析"] = "Usage analysis",
        ["设置"] = "Settings", ["外观与语言"] = "Appearance and language", ["版本与帮助"] = "Updates and help",
        ["查看账户剩余额度、额度窗口和重置信号。"] = "Check remaining account quota, quota windows, and reset signals.",
        ["查看最近任务，并管理当前连接可见任务的暂停状态。"] = "Review recent tasks and manage pausing tasks visible to this connection.",
        ["分析本机、项目和当日用量，查看本周消耗预测。"] = "Explore device, project, and daily usage with this week's consumption forecast.",
        ["配置设备同步，并比较同组设备的共享用量。"] = "Set up device sync and compare usage across devices in your group.",
        ["调整保护策略、浮窗字号、语言和主题，管理版本更新。"] = "Adjust guard policy, floating text size, language, theme, and app updates.",
        ["⇩ 检查更新"] = "⇩ Check for updates", ["检查 GitHub 新版本"] = "Check GitHub for a new version",
        ["查看更新内容"] = "What's new", ["查看最新版本的发布说明"] = "Read the latest release notes",
        ["立即更新"] = "Update now", ["⇩ 立即更新"] = "⇩ Update now", ["下载并安装新版本"] = "Download and install the new version",
        ["显示主窗口"] = "Show main window", ["AI 悬浮监控"] = "AI floating monitor", ["退出"] = "Exit",
        ["启动行为"] = "Startup behavior", ["开机自动启动 AIMaster"] = "Start AIMaster with Windows",
        ["登录 Windows 后自动启动；切换后立即生效。"] = "Start automatically when you sign in to Windows. Changes apply immediately."
        , ["设置已保存。"] = "Settings saved.", ["保存成功"] = "Saved"
    };

    private static readonly Dictionary<string, string> EnToZh = ZhToEn
        .GroupBy(pair => pair.Value, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First().Key, StringComparer.Ordinal);
    private static string _currentLanguage = Chinese;

    public static event EventHandler? LanguageChanged;
    public static string CurrentLanguage => _currentLanguage;
    public static bool IsEnglish => _currentLanguage == English;

    public static void Initialize(string? language)
    {
        _currentLanguage = Normalize(language);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(_currentLanguage);
    }

    public static void SetLanguage(string? language)
    {
        var normalized = Normalize(language);
        if (_currentLanguage == normalized) return;
        _currentLanguage = normalized;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(normalized);
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string T(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var chinese = EnToZh.TryGetValue(text, out var original) ? original : text;
        return IsEnglish && ZhToEn.TryGetValue(chinese, out var translated) ? translated : chinese;
    }

    public static string F(string chineseFormat, params object?[] args) => string.Format(CultureInfo.CurrentCulture, T(chineseFormat), args);

    public static string L(string chinese, string english) => IsEnglish ? english : chinese;

    public static string LocalizeKnownText(string text) => T(text);

    public static string FormatWindowDuration(int minutes)
    {
        if (minutes <= 0) return L("额度窗口未知", "Unknown quota window");
        if (minutes >= 1440 && minutes % 1440 == 0)
            return IsEnglish ? $"{minutes / 1440}-day window" : $"{minutes / 1440} 天窗口";
        if (minutes >= 60 && minutes % 60 == 0)
            return IsEnglish ? $"{minutes / 60}-hour window" : $"{minutes / 60} 小时窗口";
        return IsEnglish ? $"{minutes}-minute window" : $"{minutes} 分钟窗口";
    }

    public static string FormatResetTime(DateTimeOffset? value) => value is null
        ? L("重置时间未知", "Reset time unknown")
        : IsEnglish
            ? $"Resets {value.Value.LocalDateTime.ToString("MMM d HH:mm", CultureInfo.InvariantCulture)}"
            : $"{value.Value.LocalDateTime:M月d日 HH:mm} 重置";

    public static string FormatUpdatedTime(DateTimeOffset? value) => value is null
        ? L("时间未知", "Time unknown")
        : IsEnglish
            ? value.Value.LocalDateTime.ToString("MMM d HH:mm", CultureInfo.InvariantCulture)
            : value.Value.LocalDateTime.ToString("M月d日 HH:mm", CultureInfo.GetCultureInfo(Chinese));

    public static string FormatTaskStatus(string status) => status switch
    {
        "active" or "inProgress" => L("推理中", "Running"),
        "waitingOnApproval" => L("等待批准", "Awaiting approval"),
        "waitingOnUserInput" => L("等待输入", "Awaiting input"),
        "idle" or "completed" => L("已完成", "Completed"),
        "interrupted" => L("已暂停", "Paused"),
        "pending" => L("等待开始", "Pending"),
        "failed" or "systemError" => L("异常", "Error"),
        "notLoaded" => L("未加载", "Unavailable"),
        _ => L("历史记录", "History")
    };

    public static void Apply(DependencyObject root)
    {
        ApplyOne(root);
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            Apply(child);
    }

    private static void ApplyOne(DependencyObject item)
    {
        if (item is Window window) window.Title = T(window.Title);
        if (item is TextBlock textBlock)
        {
            textBlock.Text = T(textBlock.Text);
            foreach (var run in textBlock.Inlines.OfType<Run>()) run.Text = T(run.Text);
        }
        if (item is ContentControl contentControl && contentControl.Content is string content)
            contentControl.Content = T(content);
        if (item is HeaderedContentControl headered && headered.Header is string header)
            headered.Header = T(header);
        if (item is FrameworkElement element && element.ToolTip is string tooltip)
            element.ToolTip = T(tooltip);
        if (item is DataGrid grid)
            foreach (var column in grid.Columns.Where(column => column.Header is string))
                column.Header = T((string)column.Header);
    }

    private static string Normalize(string? language) =>
        language?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true ? English : Chinese;
}
