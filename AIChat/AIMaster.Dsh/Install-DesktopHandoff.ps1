# Install DSH -> Codex independently of the running Codex -> DSH MCP process.
[CmdletBinding()]
param(
    [string] $DshHome = $env:DSH_HOME,
    [switch] $VisibleTasksOnly,
    [string] $SubagentModel
)
$ErrorActionPreference = 'Stop'
if (!$DshHome) { $DshHome = Join-Path $HOME '.dsh' }
$profilePath = Join-Path $DshHome 'profiles\desktop\cordis.patch.yml'
$before = [IO.File]::ReadAllText($profilePath)
$source = Join-Path $PSScriptRoot 'bin\Release\net8.0-windows10.0.17763.0'
$target = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AIMaster\CodexHandoff'
$plugin = ([Uri](Join-Path $target 'desktop-handoff.mjs')).AbsoluteUri
$after = $before
if ($SubagentModel) {
    if ($SubagentModel -notmatch '^[a-zA-Z0-9._-]+$') { throw 'Invalid model ID' }
    if ($before -match '(?m)^\s*- id:\s*subagent-codex\s*$') { throw 'Existing subagent-codex settings. Update model in that section.' }
    $after = $after.TrimEnd() + [Environment]::NewLine + @"
- id: subagent-codex
  name: '@deepseek-ai/dsh-subagent-codex'
  config:
    model: $SubagentModel
"@
}
if (!$before.Contains($plugin)) {
    if ($before -match 'aimaster-codex-handoff') { throw 'Existing handoff plugin uses a different path.' }
    if ($after -match '(?m)^\s*\[\]\s*$') { throw 'Expected an existing desktop patch list.' }
    $after = $after.TrimEnd() + [Environment]::NewLine + @"
# AIMaster project-scoped Codex desktop messages
- insert:
    - id: aimaster-codex-handoff
      name: '$plugin'
"@ + [Environment]::NewLine
}
if ($VisibleTasksOnly -and $after -notmatch '(?m)^# AIMaster visible Codex tasks only\r?$') {
    $tool = Join-Path $DshHome 'profiles\desktop\node_modules\@deepseek-ai\dsh-subagent-codex\cordis.patch.yml'
    if ((Test-Path -LiteralPath $tool) -and [IO.File]::ReadAllText($tool) -match '(?m)^\s*- id:\s*tool-subagent-codex\s*$') {
        if ($after -match '(?m)^\s*- id:\s*tool-subagent-codex\s*$') { throw 'Existing tool-subagent-codex settings. Check the desktop profile.' }
        # Keep the package and provider intact. Only remove the ephemeral tool from the desktop agent.
        $after = $after.TrimEnd() + [Environment]::NewLine + @"
# AIMaster visible Codex tasks only
- id: tool-subagent-codex
  name: '@deepseek-ai/dsh-tool-subagent'
  disabled: true
"@ + [Environment]::NewLine
    }
}
$names = 'AIMaster.Dsh.exe','AIMaster.Dsh.dll','AIMaster.Dsh.deps.json','AIMaster.Dsh.runtimeconfig.json',
         'AIMaster.dll','Microsoft.Toolkit.Uwp.Notifications.dll','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll','aimaster-link.mjs','desktop-handoff.mjs'
$files = foreach ($file in $names) { Get-Item -LiteralPath (Join-Path $source $file) }
New-Item -Path $target -ItemType Directory -Force | Out-Null
foreach ($file in $files) {
    $dest = Join-Path $target $file.Name
    if ((Test-Path -LiteralPath $dest) -and
        (Get-FileHash -LiteralPath $dest).Hash -eq (Get-FileHash -LiteralPath $file.FullName).Hash) { continue }
    Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
}
if ($before -cne $after) {
    $tmp = "$profilePath.$([guid]::NewGuid()).tmp"
    [IO.File]::WriteAllText($tmp, $after, [Text.UTF8Encoding]::new($false))
    if ([IO.File]::ReadAllText($profilePath) -cne $before) { throw 'DSH configuration changed during installation.' }
    $backup = "$profilePath.aimaster-$(Get-Date -Format yyyyMMddHHmmss).bak"
    [IO.File]::Replace($tmp, $profilePath, $backup)
    Write-Output "Backup -> $backup"
}
Write-Output "DSH plugin -> $plugin"
