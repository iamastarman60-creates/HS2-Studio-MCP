param(
    [string]$HS2Dir = "H:\[ScrewThisNoise]_HoneySelect_2_DX_BetterRepack_R17",
    [string]$AutoStudioDir = "H:\AutomaticStudio",
    [string]$PoseAliveDir = "H:\Dev\PoseAliveStudio",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$Proj = Join-Path $Root "BridgePlugin\HS2_Studio_MCP.csproj"
$McpDir = Join-Path $Root "McpServer"
$VenvDir = Join-Path $McpDir ".venv"
$VenvPy = Join-Path $VenvDir "Scripts\python.exe"

if (Get-Process -Name "StudioNEOV2" -ErrorAction SilentlyContinue) {
    throw "Close StudioNEOV2.exe first so AutomaticStudio.dll, PoseAliveStudio.dll, and HS2_Studio_MCP.dll can be deployed cleanly!"
}

function Ensure-InternalsVisibleTo {
    param([string]$PluginRoot, [string]$Label)
    if (-not (Test-Path -LiteralPath $PluginRoot)) {
        throw "Could not find $Label source folder at '$PluginRoot'."
    }
    $propDir = Join-Path $PluginRoot "Properties"
    New-Item -ItemType Directory -Path $propDir -Force | Out-Null
    $ivtFile = Join-Path $propDir "AssemblyInfo_StudioMCP.cs"
    $content = "using System.Runtime.CompilerServices;`r`n[assembly: InternalsVisibleTo(`"HS2_Studio_MCP`")]`r`n"
    if (-not (Test-Path -LiteralPath $ivtFile) -or ((Get-Content -LiteralPath $ivtFile -Raw) -notmatch 'HS2_Studio_MCP')) {
        Set-Content -LiteralPath $ivtFile -Value $content -Encoding UTF8 -NoNewline
        Write-Host "Added InternalsVisibleTo hook -> $ivtFile" -ForegroundColor Green
    } else {
        Write-Host "InternalsVisibleTo hook already present in $Label" -ForegroundColor DarkGreen
    }
}

Write-Host "=== 1. Wiring InternalsVisibleTo & Rebuilding AutomaticStudio ===" -ForegroundColor Cyan
Ensure-InternalsVisibleTo -PluginRoot $AutoStudioDir -Label "AutomaticStudio"
dotnet build (Join-Path $AutoStudioDir "AutomaticStudio.csproj") -c $Configuration "-p:HS2Dir=$HS2Dir" "-p:Deploy=true"
if ($LASTEXITCODE -ne 0) { throw "AutomaticStudio build failed!" }

Write-Host "`n=== 2. Wiring InternalsVisibleTo & Rebuilding PoseAliveStudio ===" -ForegroundColor Cyan
Ensure-InternalsVisibleTo -PluginRoot $PoseAliveDir -Label "PoseAliveStudio"
dotnet build (Join-Path $PoseAliveDir "PoseAliveStudio.csproj") -c $Configuration "-p:HS2Dir=$HS2Dir" "-p:Deploy=true"
if ($LASTEXITCODE -ne 0) { throw "PoseAliveStudio build failed!" }

Write-Host "`n=== 3. Building & Deploying HS2_Studio_MCP.dll (v0.5.0) ===" -ForegroundColor Cyan
dotnet build $Proj -c $Configuration "-p:HS2Dir=$HS2Dir" "-p:Deploy=true"
if ($LASTEXITCODE -ne 0) { throw "HS2_Studio_MCP build failed!" }

Write-Host "`n=== 4. Verifying Python FastMCP Server & All 55 Flat Tool Schemas ===" -ForegroundColor Cyan
if (-not (Test-Path $VenvPy)) {
    py -3.12 -m venv $VenvDir
    if ($LASTEXITCODE -ne 0) { python -m venv $VenvDir }
}
& $VenvPy -m pip install -r (Join-Path $McpDir "requirements.txt") -q

& $VenvPy -c @"
import json, sys
sys.path.insert(0, r'$McpDir')
import hs2_studio_server as srv
tools = srv.mcp._tool_manager.list_tools()
bad = [t.name for t in tools if 'anyOf' in json.dumps(t.parameters) or '\"null\"' in json.dumps(t.parameters)]
print(f'HS2-Studio-MCP v0.5.0 OK! Tools: {len(tools)} | anyOf/null: {len(bad)} | Bridge URL: {srv.BRIDGE_URL}')
if bad:
    raise SystemExit(f'Non-flat schemas found: {bad}')
"@
if ($LASTEXITCODE -ne 0) { throw "Python MCP verification failed!" }

# Clear Antigravity schema cache so new Phase 2 tools register cleanly on restart
$cacheDir = "$env:USERPROFILE\.gemini\antigravity\mcp\hs2-studio"
if (Test-Path -LiteralPath $cacheDir) {
    Remove-Item -LiteralPath $cacheDir -Recurse -Force
    Write-Host "Cleared Antigravity hs2-studio schema cache (will regenerate 55 tools on restart)." -ForegroundColor Green
}

$dll = "$HS2Dir\BepInEx\plugins\HS2_Studio_MCP\HS2_Studio_MCP.dll"
$ver = (Get-Item -LiteralPath $dll).VersionInfo.FileVersion
Write-Host "`n=== SUCCESS! Deployed HS2_Studio_MCP.dll v$ver ===" -ForegroundColor Green
