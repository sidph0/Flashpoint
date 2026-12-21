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
    if (!$Crossgen2) {
        $Crossgen2 = Join-Path $client 'Compiler\tools\crossgen2.exe'
        if (!(Test-Path $Crossgen2)) {
            $zip = Join-Path $client 'crossgen2.zip'
            try {
                Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.crossgen2.win-x64/8.0.0/microsoft.netcore.app.crossgen2.win-x64.8.0.0.nupkg' -OutFile $zip
                if ((Get-FileHash $zip).Hash -ne '5C9B5EE1E31331C6DC96850325AC030DE2618ACA1EBABF29F22F2D0E80B89FB5') { throw 'Unexpected compiler package' }
                Expand-Archive $zip (Join-Path $client Compiler) -Force
            } finally { if (Test-Path $zip) { Remove-Item $zip } }
        }
    }
    $extra = @((Resolve-Path -LiteralPath $Crossgen2).Path)
}
Push-Location $client
try {
    & .\dotnet\dotnet.exe exec --runtimeconfig tModLoader.runtimeconfig.json --depsfile tModLoader.deps.json --additionalprobingpath Libraries Forge.dll $Profile $folder @extra
    if ($LASTEXITCODE) { throw 'Pack preparation failed. Check the profile and local mod versions.' }
} finally { Pop-Location }
