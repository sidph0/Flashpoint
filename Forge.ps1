param(
    [Parameter(Mandatory)][string]$Profile,
    [string]$Mods = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\Terraria\tModLoader\Mods'),
    [switch]$Fixed,
    [string]$Crossgen2
)
$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot Client
$folder = (Resolve-Path -LiteralPath $Mods).Path
$extra = @()
if ($Fixed) {
    if (!$Crossgen2 -or $Crossgen2 -eq 'auto') { $Crossgen2 = & "$PSScriptRoot\GetCrossgen2.ps1" }
    $extra = @((Resolve-Path -LiteralPath $Crossgen2).Path)
}
Push-Location $client
try {
    & .\dotnet\dotnet.exe exec --runtimeconfig tModLoader.runtimeconfig.json --depsfile tModLoader.deps.json --additionalprobingpath Libraries Forge.dll $Profile $folder @extra
    if ($LASTEXITCODE) { throw 'Pack preparation failed. Check the profile and local mod versions.' }
} finally { Pop-Location }
