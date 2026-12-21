# Manual only. The reviewed updater checks the publisher's signed pack and each archive.
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]{1,48}$')][string]$Profile,
    [Parameter(Mandatory)][uri]$UpdaterUri,
    [string]$Root = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'My Games\Terraria\tModLoader'),
    [string[]]$Exclude = @()
)
$ErrorActionPreference = 'Stop'
if ($UpdaterUri.Scheme -ne 'https') { throw 'Use the HTTPS pack updater URL.' }
$Root = (Resolve-Path -LiteralPath $Root).Path
$profilePath = Join-Path $PSScriptRoot "Client\Profiles\server-$Profile"
$enabled = Join-Path $profilePath 'enabled.json'
if (!(Test-Path -LiteralPath $enabled -PathType Leaf)) { throw 'Launch this profile once before updating.' }
if (Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='tModLoader.exe'" | Where-Object {
    $_.Name -eq 'tModLoader.exe' -or $_.CommandLine -like '*tModLoader.dll*'
}) { throw 'Close tModLoader before updating.' }
$work = [IO.Directory]::CreateTempSubdirectory('Flashpoint-sync-').FullName
try {
    $script = Join-Path $work 'tml.ps1'
    Invoke-WebRequest -Uri $UpdaterUri -OutFile $script
    if ((Get-FileHash $script).Hash -ne '0D6400D1CE829443D70BB847AEF07DD01B5B01574EAE3A67E5DEF1DA78FB0A30') {
        throw 'The updater script changed. Review the new script before running it. No files were installed.'
    }
    # The upstream installer removes its own rollback directory after success.
    $backup = Join-Path $Root ('FlashpointBackup-' + (Get-Date -Format yyyyMMdd-HHmmss-fff))
    [void](New-Item -ItemType Directory -Path $backup)
    foreach ($name in 'Mods','ModConfigs','TmlSync') {
        $source = Join-Path $Root $name
        if (!(Test-Path -LiteralPath $source)) { continue }
        if ((Get-Item -LiteralPath $source).LinkType -or (Get-ChildItem -LiteralPath $source -Force -Recurse -Attributes ReparsePoint)) {
            throw "Linked files in $name. Back up and update this folder manually."
        }
        Copy-Item -LiteralPath $source -Destination $backup -Recurse -Force
    }
    Copy-Item -LiteralPath $enabled -Destination "$backup\profile-enabled.json"
    "Previous pack saved in $(Split-Path $backup -Leaf)"
    & $script -Root $Root
    $list = Join-Path $Root 'Mods\enabled.json'
    $names = @(Get-Content -LiteralPath $list -Raw | ConvertFrom-Json)
    $selected = @($names | Where-Object { $_ -notin $Exclude })
    if (!$selected.Count) { throw 'No enabled mods after exclusions.' }
    $json = ConvertTo-Json -InputObject $selected
    [IO.File]::WriteAllText($enabled, $json)
    try { & "$PSScriptRoot\Forge.ps1" -Profile $Profile -Mods "$Root\Mods" -Fixed }
    catch {
        Copy-Item -LiteralPath "$backup\profile-enabled.json" -Destination $enabled -Force
        throw
    }
    if ($names.Count -ne $selected.Count) {
        Copy-Item -LiteralPath $list -Destination "$backup\enabled-from-updater.json"
        [IO.File]::WriteAllText($list, $json)
    }
    "Prepared $($selected.Count) mods for $Profile. Restart Flashpoint to use them."
} finally { Remove-Item -LiteralPath $work -Recurse -Force }
