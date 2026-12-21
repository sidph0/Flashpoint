param(
    [Parameter(Mandatory)][string]$Profile,
    [string]$Mods = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\Terraria\tModLoader\Mods')
)
$ErrorActionPreference = 'Stop'
$client = Join-Path $PSScriptRoot Client
$folder = (Resolve-Path -LiteralPath $Mods).Path
Push-Location $client
try {
    & .\dotnet\dotnet.exe exec --runtimeconfig tModLoader.runtimeconfig.json --depsfile tModLoader.deps.json --additionalprobingpath Libraries Forge.dll $Profile $folder
    if ($LASTEXITCODE) { throw 'Pack preparation failed. Check the profile and local mod versions.' }
} finally { Pop-Location }
