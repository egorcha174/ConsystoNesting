param(
    [string]$PayloadDir = 'D:\PROJECTS\ConsystoNesting\build\release-0.3.0\app',
    [string]$OutputExe  = 'D:\PROJECTS\ConsystoNesting\build\release-0.3.0\ConsystoNesting-0.3.0-setup.exe',
    [string]$IconPath   = 'D:\PROJECTS\ConsystoNesting\src\Consysto.Nesting.Desktop\Assets\app.ico',
    [string]$NsisPath   = 'D:\PROJECTS\ConsystoCore\build\.tools\nsis-3.12\makensis.exe'
)
$ErrorActionPreference = 'Stop'
$payload = (Resolve-Path -LiteralPath $PayloadDir).ProviderPath
$exe = Join-Path $payload 'Consysto.Nesting.Desktop.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Missing $exe" }
$ver = (Get-Item -LiteralPath $exe).VersionInfo.FileVersion
if ($ver -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "Unexpected FileVersion: $ver" }
if (-not (Test-Path -LiteralPath $NsisPath)) { throw "Missing makensis: $NsisPath" }
if (-not (Test-Path -LiteralPath $IconPath)) { throw "Missing icon: $IconPath" }
$IconPath = (Resolve-Path -LiteralPath $IconPath).ProviderPath

$files = @(Get-ChildItem -LiteralPath $payload -File -Recurse -Force)
$sizeKB = [long][Math]::Ceiling(($files | Measure-Object -Property Length -Sum).Sum / 1KB)
$mcpExe = Join-Path $payload 'Consysto.Nesting.Mcp.exe'
$hasMcp = Test-Path -LiteralPath $mcpExe
$processCheck = @'
$ErrorActionPreference='Stop';try{$dir=[IO.Path]::GetDirectoryName($env:CONSYSTO_SETUP_TARGET);foreach($p in Get-Process){if($p.ProcessName -eq 'Consysto.Nesting.Desktop' -or $p.ProcessName -eq 'Consysto.Nesting.Mcp'){$v=$p.Path;if(!$v){exit 20};if($v -ieq $env:CONSYSTO_SETUP_TARGET -or ($dir -and $v.StartsWith($dir,[StringComparison]::OrdinalIgnoreCase))){exit 10}}};exit 0}catch{exit 20}
'@
$encodedCheck = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($processCheck))

$nsi = Join-Path $PSScriptRoot 'ConsystoNesting-setup.nsi'
New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($OutputExe)) | Out-Null
& $NsisPath /NOCONFIG /INPUTCHARSET UTF8 /WX /V3 "/DPAYLOAD=$payload" "/DOUTPUT=$OutputExe" "/DVERSION=$ver" "/DESTIMATED_SIZE=$sizeKB" "/DPROCESS_CHECK=$encodedCheck" "/DICON=$IconPath" $nsi
if ($LASTEXITCODE -ne 0) { throw "makensis failed with code $LASTEXITCODE" }
$hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $OutputExe).Hash.ToLowerInvariant()
Write-Output "SETUP_READY: $OutputExe (size=$((Get-Item $OutputExe).Length) mcp=$hasMcp sha256=$hash)"
