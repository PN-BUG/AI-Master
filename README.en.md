# AIMaster

<p align="center">
  <a href="README.md">简体中文</a> · <strong>English</strong>
</p>

<p align="center">
  <img src="Resources/AIMaster.png" width="144" alt="AIMaster icon">
</p>

AIMaster is a standalone Windows monitor for Codex and DeepSeek usage and task activity. It brings quota remaining or account balance, reset times, forecasts, recent tasks, execution status, model and reasoning effort into one dashboard, with an optional compact desktop overlay.

## Highlights

![AIMaster dashboard in English](docs/images/dashboard-en.png)

- Switch between Codex and DeepSeek from the data-source selector; each account keeps its own dashboard state.
- View total Codex quota, 7-day and 5-hour windows, usage percentages, and reset times.
- View the DeepSeek account balance with paid/granted credit, today's and last-30-day spend and tokens, plus a configurable low-balance warning. With an OpenCode Go plan key configured, the account card and the floating monitor show the plan's 5-hour, weekly, and monthly allowance instead.
- Read Deep Code (DeepSeek's official coding CLI) local session indexes for task status, model, reasoning effort, and token usage, even when the CLI is not running.
- Monitor reset previews, announcements, and BANKED reset grants from [codex-reset.com](https://codex-reset.com/), notify on new events, and detect account quota recovery separately from official account data. A five-hour reset is not treated as a useful recovery while the same account's weekly quota is exhausted, so it raises no recovery notification or in-app reminder. Banked notices have a seven-day reminder window; monitoring-account observations do not confirm delivery to your account.
- Forecast the remaining weekly quota from Monday through Sunday, switching between the whole account's consumption rate and a projection based only on this device's rate.
- Track this device's weekly Codex tokens and token-weighted top model, estimate device/project quota attribution from same-period account token history, and show each project's top model without assigning multi-device usage entirely to the current machine.
- Show today's local tokens, their estimated share of the account's total weekly quota, and an hourly usage line chart from 00 through 23.
- Optionally group multiple devices through Woliu shared usage and show each device's token share, top model, session count, and last sync time.
- Configure warning and pause thresholds; optionally interrupt tasks visible to the current App Server connection.
- Navigate between Quota overview, Task monitor, Usage analysis, Shared usage, and Settings. Sync and the floating monitor stay at the top; language, theme, and updates are in Settings.
- Collapse cards, drag their top or side edges within each page, and adjust height from the bottom edge. Width follows the window; layouts and heights persist automatically.
- View up to eight recent tasks in the overlay, ordered by status and update time.
- Use either the Codex conversation title or the latest user request as the displayed task name.
- Inspect the active model and reasoning effort.
- Resize and reposition the overlay with persistent placement, click a task to open it in Codex, and adjust text from 100% to 150% in the main-window settings.
- Switch the overlay's top line via the context menu: quota countdown, today's usage, quota alerts, latest event, seven-day usage sparkline, minimal, or source + clock; the right side always shows data freshness.
- The footer aligns 5h remaining, weekly remaining, and balance in equal columns. Use “Footer display” in the context menu to choose Codex 5h, weekly quota, DeepSeek balance/plan, or hide the footer entirely; choices persist automatically.
- Dock and auto-hide the overlay on the top, left, or right edge of any monitor. Refreshing pauses while hidden.
- Switch between Simplified Chinese and English instantly.
- Check GitHub Releases automatically, read the latest release notes, or install an available update directly from the app.
- Open About from the main window for the version, developer, and license, with a link to the [Woliu Studio QQ community](https://qm.qq.com/q/2a93fRANJO).
- Keep monitoring in the system tray after closing the main window.

## Download and run

Download a prebuilt Windows x64 package from [GitHub Releases](https://github.com/PN-BUG/AI-Master/releases):

- `AIMaster-win-x64-standalone.zip`: complete build with the .NET runtime included.
- `AIMaster-win-x64-lightweight.zip`: smaller build requiring [.NET 8 Desktop Runtime x64](https://dotnet.microsoft.com/download/dotnet/8.0).

1. Extract the ZIP archive.
2. Install and sign in to Codex.
3. Run `AIMaster.exe`.

Both packages require Codex and preserve local settings during in-app updates. The standalone package does not require a separate .NET Desktop Runtime installation.

Updates replace files in the running executable's directory and restart from that same path, regardless of shortcuts. Creating release packages does not update a running copy; developers can use `update-running.ps1` to build and install locally. See [the update contract](docs/UPDATES.md) for transaction and recovery details. Release uploads must include the generated `.zip.sha256` files as well as ZIP packages.

## Requirements

- Windows 10 version 1809 or later (including Windows 11).
- For the Codex data source: Codex installed and signed in. The `codex` command should be on `PATH`, or Codex Desktop should use its standard installation location.
- For the DeepSeek data source: a DeepSeek API key entered under Settings → DeepSeek access. A Platform token is optional and adds usage details; the task list requires Deep Code to have been used on this device. If the work is billed through an OpenCode Go plan instead, add that plan key to show the plan allowance without a balance.
- Codex App Server available for live Codex quota and online task data.

## Floating monitor

![AIMaster floating monitor in English](docs/images/floating-en.png)

Open it with **Floating monitor** in the main window:

- Drag it to the top, left, or right screen edge to auto-hide it.
- Only an 8 px hover strip remains while hidden, and background refreshing pauses.
- Hover over the strip to expand and refresh immediately.
- Right-click to refresh, collapse or expand, pick the header content, select the task-name source, enable auto-hide, or change the refresh interval.
- Resize the overlay from its edges or corners to show up to eight recent tasks; position and size persist across launches.
- Hover over a task row to highlight it, or click it to open the task in Codex Desktop.
- Closing the main window hides it to the Windows system tray. Click the tray icon to restore it, or use its menu to open the floating monitor or exit AIMaster.

## Data and privacy

AIMaster starts the local `codex app-server --listen stdio://` process and uses the sign-in state maintained by Codex. It does not read, copy, or store login tokens.

Live approval status for local Codex desktop tasks is observed through the existing local `codex-ipc` pipe as a read-only follower. Actual pending command, file-change, and permission requests show “Awaiting approval” until answered. Only request IDs/types, runtime status, and revisions are retained after parsing; received conversation, command, and approval contents are not persisted. An incompatible internal protocol or disconnected pipe falls back to local execution records without inferring approvals.

Shared usage is disabled by default. When enabled, only weekly device aggregates are sent to `https://www.woliux.com/api/v1/aimaster/sync`; Codex credentials, task content, project names, and paths are excluded. The sync key is encrypted locally with Windows DPAPI.

When App Server data is unavailable, AIMaster falls back to local session records under `%USERPROFILE%\.codex\sessions` for the task list. Settings are stored in `%LOCALAPPDATA%\AIMaster\settings.json`. Existing `%LOCALAPPDATA%\SoftwareToolkit\ai-manager.json` settings are migrated on first launch.

The DeepSeek data source uses an API key against the official `https://api.deepseek.com/user/balance` endpoint. An optional Platform token adds today's and last-30-day usage from `platform.deepseek.com`; those usage routes are private dashboard endpoints and may change, in which case the balance is still shown. When an OpenCode Go plan key is configured, the account view instead reads `https://opencode.ai/zen/go/v1/usage` for the used share and reset time of the plan's rolling five-hour, weekly, and monthly windows, and the balance becomes reference only. All credentials are stored only in the local settings file, encrypted with Windows DPAPI, and are never uploaded or logged. Deep Code tasks are read only from local indexes under `%USERPROFILE%\.deepcode\projects\*\sessions-index.json`; Deep Code is never started or modified.

The conversation-title mode uses Codex task metadata. The latest-request mode extracts the most recent real user message while excluding injected attachment notes and environment metadata. DeepSeek mode uses the Deep Code session summary as the task name.

## Build from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), then run:

```powershell
dotnet build .\AIMaster.sln -c Release
```

Create both the standalone and lightweight folders and ZIP archives:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -All
```

On Windows, you can also double-click `package-all.cmd`. It first stops the running AIMaster and confirms that it has exited, then builds both packages, updates the original installation directory, and opens the new version. With no running instance, it opens the newly packaged standalone build. Build failures preserve the old outputs and reopen the previous application; update failures use the transaction engine to restore it. All generated packages are placed under `release`. Use `build.ps1 -All` above to generate distribution packages only.

Other packaging options:

```powershell
# Standalone Windows x64
.\build.ps1

# Lightweight Windows x64
.\build.ps1 -Lightweight

# Windows ARM64
.\build.ps1 -Runtime win-arm64
```

More documentation:

- [User guide](docs/USER-GUIDE.en.md)
- [中文用户手册](docs/USER-GUIDE.md)
- [Development and build notes (Chinese)](docs/DEVELOPMENT.md)
- [Troubleshooting (Chinese)](docs/TROUBLESHOOTING.md)

## License

Apache License 2.0. See [LICENSE](LICENSE).
