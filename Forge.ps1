param(
    [Parameter(Mandatory)][string]$Profile,
    [string]$Mods = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\Terraria\tModLoader\Mods'),
    [switch]$Fixed,
    [string]$Crossgen2,
    [switch]$Automatic,
    [switch]$SyncEnabled
)
$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot Client
$folder = (Resolve-Path -LiteralPath $Mods).Path
if ($Automatic -and (Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='tModLoader.exe'" | Where-Object {
    $_.Name -eq 'tModLoader.exe' -or $_.CommandLine -match '\btModLoader\.dll\b'
})) { throw 'Close tModLoader (including standby) before updating the fixed pack.' }
$extra = @()
if ($Fixed) {
    if (!$Crossgen2 -or $Crossgen2 -eq 'auto') { $Crossgen2 = & "$PSScriptRoot\GetCrossgen2.ps1" }
    $extra = @((Resolve-Path -LiteralPath $Crossgen2).Path)
}
if ($SyncEnabled) {
    if (!$Automatic -or !$Fixed -or $Profile -ne 'Fargo') { throw 'Only automatic Fargo updates can import the enabled list.' }
    $extra += '--sync-enabled'
}
Push-Location $client
try {
    & .\dotnet\dotnet.exe exec --runtimeconfig tModLoader.runtimeconfig.json --depsfile tModLoader.deps.json --additionalprobingpath Libraries Forge.dll $Profile $folder @extra
    if ($LASTEXITCODE) { throw 'Pack preparation failed. Check the profile and local mod versions.' }
} finally { Pop-Location }
