$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$navisworks = 'C:\Program Files\Autodesk\Navisworks Manage 2025'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$source = Join-Path $root 'plugin\Bridge.cs'
$outputDirectory = Join-Path $root 'plugin\bin'
$output = Join-Path $outputDirectory 'CopilotNavisworksMcpBridge.dll'
$bundleDirectory = Join-Path $root 'CopilotNavisworksMcp.bundle'
$bundleContents = Join-Path $bundleDirectory 'Contents\Windows'
$bundleManifest = Join-Path $root 'plugin\PackageContents.xml'

if (-not (Test-Path -LiteralPath $navisworks)) {
    throw "Navisworks Manage 2025 was not found at $navisworks"
}
if (-not (Test-Path -LiteralPath $compiler)) {
    throw ".NET Framework C# compiler was not found at $compiler"
}

New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
$arguments = @(
    '/nologo',
    '/target:library',
    '/optimize+',
    "/out:$output",
    "/reference:$(Join-Path $navisworks 'Autodesk.Navisworks.Api.dll')",
    "/reference:$(Join-Path $navisworks 'Autodesk.Navisworks.Clash.dll')",
    '/reference:System.Core.dll',
    '/reference:System.Web.Extensions.dll',
    '/reference:System.Windows.Forms.dll',
    $source
)

& $compiler @arguments
if ($LASTEXITCODE -ne 0) {
    throw "Navisworks MCP add-in compilation failed with exit code $LASTEXITCODE"
}

New-Item -ItemType Directory -Path $bundleContents -Force | Out-Null
Copy-Item -LiteralPath $bundleManifest -Destination (Join-Path $bundleDirectory 'PackageContents.xml') -Force
Copy-Item -LiteralPath $output -Destination (Join-Path $bundleContents 'CopilotNavisworksMcpBridge.dll') -Force

Write-Output "Built $output"
Write-Output "Packaged $bundleDirectory"
