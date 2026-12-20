<#
  Builds the mod and the MCP server and packs the release files into dist/:
    dist/ClaudeCity-<version>-win.zip   mod + MCP server + installer
    dist/claude-city.mcpb               one-click bundle for Claude Desktop
  Needs: .NET SDK 6+, Node.js 18+, Cities: Skylines II (its DLLs are referenced, never copied).
    .\scripts\build.ps1                          finds the game through Steam
    .\scripts\build.ps1 -GameDir 'D:\Games\Cities Skylines II'
#>
param([string]$GameDir, [switch]$SkipMcpb)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = (Get-Content (Join-Path $root 'mcp\package.json') -Raw | ConvertFrom-Json).version

function Find-Game {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { return $null }
    $libs = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path $vdf) {
        $libs += [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"') | ForEach-Object { $_.Groups[1].Value -replace '\\\\', '\' }
    }
    foreach ($l in $libs) {
        $d = Join-Path $l 'steamapps\common\Cities Skylines II'
        if (Test-Path (Join-Path $d 'Cities2_Data\Managed')) { return $d }
    }
    return $null
}

if (-not $GameDir) { $GameDir = Find-Game }
if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir 'Cities2_Data\Managed'))) {
    throw 'Cities: Skylines II not found. Pass -GameDir "<folder that contains Cities2.exe>".'
}
Write-Host "Game: $GameDir"

# Harmony 2.2.2 (MIT) from NuGet, checked against its known hash
$harmony = Join-Path $root 'mod\lib\0Harmony.dll'
$harmonySha = '0DE0118C8F1D4408DE389CA33B46D2FF7778F3A8541B430CAE729EC913D899C7'
if (-not (Test-Path $harmony)) {
    Write-Host 'Downloading Lib.Harmony 2.2.2 from nuget.org'
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ('harmony-' + [guid]::NewGuid())
    New-Item -ItemType Directory $tmp | Out-Null
    Invoke-WebRequest 'https://www.nuget.org/api/v2/package/Lib.Harmony/2.2.2' -OutFile "$tmp\h.zip"
    Expand-Archive "$tmp\h.zip" "$tmp\x"
    New-Item -ItemType Directory -Force (Split-Path $harmony) | Out-Null
    Copy-Item "$tmp\x\lib\net48\0Harmony.dll" $harmony
    Remove-Item $tmp -Recurse -Force
}
if ((Get-FileHash $harmony -Algorithm SHA256).Hash -ne $harmonySha) { throw "$harmony is not Harmony 2.2.2 (hash mismatch)" }

foreach ($p in 'mod\src\Core\ClaudeCity.csproj', 'mod\src\Logic\ClaudeCity.Logic.csproj') {
    dotnet build (Join-Path $root $p) -c Release -nologo -v q "-p:GameDir=$GameDir"
    if ($LASTEXITCODE) { throw "build failed: $p" }
}

Push-Location (Join-Path $root 'mcp')
try {
    npm ci --no-audit --no-fund; if ($LASTEXITCODE) { throw 'npm ci failed' }
    npm run build;               if ($LASTEXITCODE) { throw 'MCP build failed' }
} finally { Pop-Location }

$dist = Join-Path $root 'dist'
$stage = Join-Path $dist "ClaudeCity-$version"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force "$stage\ClaudeCity" | Out-Null
$bin = Join-Path $root 'mod\bin\Release'
Copy-Item "$bin\ClaudeCity.dll" "$stage\ClaudeCity\"
Copy-Item "$bin\ClaudeCity.Logic.dll" "$stage\ClaudeCity\ClaudeCity.Logic.bin"
Copy-Item $harmony "$stage\ClaudeCity\"
Copy-Item (Join-Path $root 'mcp\dist\claude-city-mcp.mjs') $stage
Copy-Item (Join-Path $root 'scripts\install.ps1'), (Join-Path $root 'scripts\install.cmd') $stage
Copy-Item (Join-Path $root 'LICENSE'), (Join-Path $root 'THIRD_PARTY_NOTICES.md') $stage
$zip = Join-Path $dist "ClaudeCity-$version-win.zip"
if (Test-Path $zip) { Remove-Item $zip }
tar.exe -a -c -f $zip -C $stage @(Get-ChildItem $stage -Name); if ($LASTEXITCODE) { throw "zip failed" }
Write-Host "Packed $zip"

if (-not $SkipMcpb) {
    $mb = Join-Path $dist 'mcpb'
    if (Test-Path $mb) { Remove-Item $mb -Recurse -Force }
    New-Item -ItemType Directory -Force "$mb\server" | Out-Null
    Copy-Item (Join-Path $root 'mcpb\manifest.json'), (Join-Path $root 'mcpb\icon.png'), (Join-Path $root 'LICENSE') $mb
    Copy-Item (Join-Path $root 'mcp\dist\claude-city-mcp.mjs') "$mb\server\"
    npx -y @anthropic-ai/mcpb@2 validate "$mb\manifest.json"; if ($LASTEXITCODE) { throw 'manifest invalid' }
    npx -y @anthropic-ai/mcpb@2 pack $mb (Join-Path $dist 'claude-city.mcpb'); if ($LASTEXITCODE) { throw 'mcpb pack failed' }
}
