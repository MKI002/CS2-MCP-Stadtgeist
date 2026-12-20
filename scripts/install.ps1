<#
  Installs the ClaudeCity mod into Cities: Skylines II and the MCP server for your AI client.
  Run it from the unpacked release folder (or double-click install.cmd).
    .\install.ps1              install or update
    .\install.ps1 -Uninstall   remove the mod and the MCP server (your journal and plans stay)
#>
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'

$modDir = Join-Path $env:USERPROFILE 'AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\ClaudeCity'
$mcpDir = Join-Path $env:LOCALAPPDATA 'ClaudeCity'
$mcp    = Join-Path $mcpDir 'claude-city-mcp.mjs'
$files  = 'ClaudeCity.dll', 'ClaudeCity.Logic.bin', '0Harmony.dll'

if (Get-Process Cities2 -ErrorAction SilentlyContinue) {
    Write-Host 'Cities: Skylines II is running. Close the game first, then run this again.' -ForegroundColor Yellow
    exit 1
}

if ($Uninstall) {
    foreach ($f in $files) { Remove-Item (Join-Path $modDir $f) -ErrorAction SilentlyContinue }
    Remove-Item $mcp -ErrorAction SilentlyContinue
    Write-Host 'ClaudeCity removed. Data the planner wrote stays in:' -ForegroundColor Green
    Write-Host "  $modDir"
    Write-Host 'If you registered the server with Claude Code:  claude mcp remove claude-city'
    exit 0
}

$src = Join-Path $PSScriptRoot 'ClaudeCity'
foreach ($f in $files) {
    if (-not (Test-Path (Join-Path $src $f))) { throw "Missing $f next to this script. Unpack the whole release zip first." }
}

New-Item -ItemType Directory -Force $modDir, $mcpDir | Out-Null
foreach ($f in $files) { Copy-Item (Join-Path $src $f) $modDir -Force }
Copy-Item (Join-Path $PSScriptRoot 'claude-city-mcp.mjs') $mcp -Force

Write-Host ''
Write-Host 'ClaudeCity is installed.' -ForegroundColor Green
Write-Host "  Mod:        $modDir"
Write-Host "  MCP server: $mcp"
Write-Host ''

$node = Get-Command node -ErrorAction SilentlyContinue
$claude = Get-Command claude -ErrorAction SilentlyContinue
if ($claude -and $node) {
    $answer = Read-Host 'Claude Code found. Register the claude-city server with it now? [Y/n]'
    if ($answer -notmatch '^(n|no)$') {
        $ErrorActionPreference = 'Continue'
        try { & claude mcp remove claude-city --scope user *> $null } catch {}
        & claude mcp add claude-city --scope user -- node $mcp
    }
}

Write-Host 'Connect your AI client:'
Write-Host '  Claude Desktop: double-click claude-city.mcpb (from the same release page).'
Write-Host "  Claude Code:    claude mcp add claude-city --scope user -- node `"$mcp`""
Write-Host '  Other clients:  command "node", argument the MCP server path above.'
if (-not $node) { Write-Host '  (Claude Code and most other clients need Node.js 18 or newer: https://nodejs.org)' -ForegroundColor Yellow }
Write-Host ''
Write-Host 'Then start Cities: Skylines II, load a city and ask Claude what it sees.'
