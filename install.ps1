param(
    [switch]$Uninstall,
    [switch]$StartNavisworks
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$pluginName = 'CopilotNavisworksMcpBridge'
$legacyPluginDirectory = Join-Path $env:APPDATA "Autodesk\Navisworks Manage 2025\Plugins\$pluginName"
$bundleDirectory = Join-Path $root 'CopilotNavisworksMcp.bundle'
$installedBundleDirectory = Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins\CopilotNavisworksMcp.bundle'
$configPath = Join-Path $env:APPDATA 'Code\User\mcp.json'
$node = (Get-Command node.exe -ErrorAction Stop).Source
$serverPath = Join-Path $root 'src\server.mjs'

if ($Uninstall) {
    foreach ($directory in @($legacyPluginDirectory, $installedBundleDirectory)) {
        if (Test-Path -LiteralPath $directory) {
            Remove-Item -LiteralPath $directory -Recurse -Force
        }
    }
    if (Test-Path -LiteralPath $configPath) {
        $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
        if ($config.servers -and $config.servers.PSObject.Properties['navisworks']) {
            $config.servers.PSObject.Properties.Remove('navisworks')
            $json = ConvertTo-Json -InputObject $config -Depth 30
            [System.IO.File]::WriteAllText($configPath, $json + [Environment]::NewLine, (New-Object System.Text.UTF8Encoding($false)))
        }
    }
    Write-Output 'Removed the Navisworks 2025 plugin and its MCP server entry.'
    exit 0
}

if (-not (Test-Path -LiteralPath $serverPath)) {
    throw "MCP server entry point was not found: $serverPath"
}

$buildScript = Join-Path $root 'build-plugin.ps1'
& $buildScript
if ($LASTEXITCODE -ne 0) {
    throw 'Navisworks MCP add-in build failed.'
}

$compiledPlugin = Join-Path $root 'plugin\bin\CopilotNavisworksMcpBridge.dll'
if (-not (Test-Path -LiteralPath $compiledPlugin)) {
    throw "Compiled Navisworks add-in was not found: $compiledPlugin"
}
if (-not (Test-Path -LiteralPath (Join-Path $bundleDirectory 'PackageContents.xml'))) {
    throw "Navisworks bundle manifest was not found: $(Join-Path $bundleDirectory 'PackageContents.xml')"
}
if (Test-Path -LiteralPath $legacyPluginDirectory) {
    Remove-Item -LiteralPath $legacyPluginDirectory -Recurse -Force
}
if (Test-Path -LiteralPath $installedBundleDirectory) {
    Remove-Item -LiteralPath $installedBundleDirectory -Recurse -Force
}
$applicationPluginsDirectory = Split-Path -Parent $installedBundleDirectory
New-Item -ItemType Directory -Path $applicationPluginsDirectory -Force | Out-Null
Copy-Item -LiteralPath $bundleDirectory -Destination $applicationPluginsDirectory -Recurse -Force

$configDirectory = Split-Path -Parent $configPath
New-Item -ItemType Directory -Path $configDirectory -Force | Out-Null
if (Test-Path -LiteralPath $configPath) {
    $config = Get-Content -Raw -LiteralPath $configPath | ConvertFrom-Json
} else {
    $config = [PSCustomObject]@{ servers = [PSCustomObject]@{} }
}
if (-not $config.servers) {
    $config | Add-Member -NotePropertyName servers -NotePropertyValue ([PSCustomObject]@{}) -Force
}

$serverEntry = [PSCustomObject]@{
    type = 'stdio'
    command = $node
    args = @($serverPath)
}
$config.servers | Add-Member -NotePropertyName 'navisworks' -NotePropertyValue $serverEntry -Force
$json = ConvertTo-Json -InputObject $config -Depth 30
[System.IO.File]::WriteAllText($configPath, $json + [Environment]::NewLine, (New-Object System.Text.UTF8Encoding($false)))

Write-Output "Installed Navisworks MCP bundle: $installedBundleDirectory"
Write-Output "Registered the MCP server in: $configPath"

if ($StartNavisworks) {
    $executable = 'C:\Program Files\Autodesk\Navisworks Manage 2025\Roamer.exe'
    if (-not (Test-Path -LiteralPath $executable)) {
        throw "Navisworks executable was not found: $executable"
    }
    Start-Process -FilePath $executable
    Write-Output 'Started Navisworks Manage 2025. Open a model before using model-specific tools.'
}
