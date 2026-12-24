# Register the local stdio tools for this Codex home after a Release build.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Launcher,
    [string] $CodexHome = $env:CODEX_HOME
)
$ErrorActionPreference = 'Stop'
if (!$CodexHome) { $CodexHome = [Environment]::GetEnvironmentVariable('CODEX_HOME', 'User') }
if (!$CodexHome) { $CodexHome = Join-Path $HOME '.codex' }
$config = Join-Path $CodexHome 'config.toml'
$Launcher = (Get-Item -LiteralPath $Launcher).FullName
if ([IO.Path]::GetFileName($Launcher) -notin 'dsh.cmd','dsh.exe') { throw 'Expected dsh.cmd or dsh.exe' }
$source = Join-Path $PSScriptRoot 'bin\Release\net8.0-windows10.0.17763.0'
$target = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AIMaster\DshBridge\desktop-v2'
$exe = Join-Path $target 'AIMaster.Dsh.exe'
$before = [IO.File]::ReadAllText($config)
$block = @"
# BEGIN AIMaster DSH
[mcp_servers.aimaster_dsh]
command = $(ConvertTo-Json -InputObject $exe -Compress)
args = ["mcp"]
tool_timeout_sec = 340

[mcp_servers.aimaster_dsh.env]
AIMASTER_DSH_LAUNCHER = $(ConvertTo-Json -InputObject $Launcher -Compress)
# END AIMaster DSH
"@
$pattern = '(?ms)^# BEGIN AIMaster DSH\r?\n.*?^# END AIMaster DSH(?=\r?$)'
if ($before -match $pattern) {
    $after = [regex]::Replace($before, $pattern, { param($match) $block })
} elseif ($before -match '(?m)^\s*\[mcp_servers\.aimaster_dsh[.\]]') {
    throw 'Existing aimaster_dsh configuration is not managed by this installer.'
} else {
    $after = $before + [Environment]::NewLine + $block + [Environment]::NewLine
}
$files = 'AIMaster.Dsh.exe','AIMaster.Dsh.dll','AIMaster.Dsh.deps.json','AIMaster.Dsh.runtimeconfig.json',
         'AIMaster.dll','Microsoft.Toolkit.Uwp.Notifications.dll','Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll'
$artifacts = foreach ($file in $files) { Get-Item -LiteralPath (Join-Path $source $file) }
New-Item -ItemType Directory -Force -Path $target | Out-Null
foreach ($artifact in $artifacts) {
    $destination = Join-Path $target $artifact.Name
    if ((Test-Path -LiteralPath $destination) -and
        (Get-FileHash -LiteralPath $destination).Hash -eq (Get-FileHash -LiteralPath $artifact.FullName).Hash) { continue }
    Copy-Item -LiteralPath $artifact.FullName -Destination $destination -Force
}
if ($before -cne $after) {
    $temporary = "$config.$([Guid]::NewGuid().ToString('N')).tmp"
    if ([IO.File]::ReadAllText($config) -cne $before) { throw 'Codex config changed during installation.' }
    [IO.File]::WriteAllText($temporary, $after, [Text.UTF8Encoding]::new($false))
    [IO.File]::Replace($temporary, $config, "$config.aimaster-$([DateTime]::Now.ToString('yyyyMMddHHmmss')).bak")
}
Write-Output "AIMaster DSH -> $exe"
Write-Output "Codex -> $config"
