param(
    [Parameter(Mandatory = $true)]
    [string]$OutputDir,
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).ProviderPath
$desktopProj = Join-Path $repoRoot 'src\Consysto.Nesting.Desktop\Consysto.Nesting.Desktop.csproj'
$mcpProj = Join-Path $repoRoot 'src\Consysto.Nesting.Mcp\Consysto.Nesting.Mcp.csproj'
$outFull = [IO.Path]::GetFullPath($OutputDir)

New-Item -ItemType Directory -Force -Path $outFull | Out-Null

Write-Output "Publishing Desktop -> $outFull"
& dotnet publish $desktopProj -c $Configuration -r $Runtime --self-contained true -o $outFull
if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed with code $LASTEXITCODE" }

Write-Output "Publishing MCP -> $outFull"
& dotnet publish $mcpProj -c $Configuration -r $Runtime --self-contained true -o $outFull
if ($LASTEXITCODE -ne 0) { throw "MCP publish failed with code $LASTEXITCODE" }

$desktopExe = Join-Path $outFull 'Consysto.Nesting.Desktop.exe'
$mcpExe = Join-Path $outFull 'Consysto.Nesting.Mcp.exe'
$bridgeExe = Join-Path $outFull 'inventor-bridge\Consysto.Nesting.InventorBridge.exe'

foreach ($req in @($desktopExe, $mcpExe, $bridgeExe)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Missing published binary: $req"
    }
}

$desktopVer = (Get-Item -LiteralPath $desktopExe).VersionInfo.FileVersion
$mcpVer = (Get-Item -LiteralPath $mcpExe).VersionInfo.FileVersion
$totalMb = [Math]::Round(((Get-ChildItem -LiteralPath $outFull -File -Recurse | Measure-Object -Property Length -Sum).Sum / 1MB), 1)
Write-Output "PUBLISH_OK: Desktop=$desktopVer Mcp=$mcpVer TotalMB=$totalMb Dir=$outFull"
