# Run with pwsh. Build from the matching Steam release without writing to its directory.
using namespace Mono.Cecil
using namespace Mono.Cecil.Cil
param(
    [string]$SteamPath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\tModLoader",
    [string]$TestMod
)
$ErrorActionPreference = 'Stop'
$steam = (Resolve-Path -LiteralPath $SteamPath).Path
$client = Join-Path $PSScriptRoot Client
$original = "$steam\tModLoader.dll"
$releaseHash = 'A77D5C150323ACB3CF12DD13C5CE2B928EECED9B99768CD59F71A81A68027141'
if ((Get-FileHash $original).Hash -ne $releaseHash) { throw 'Expected the Windows tModLoader 2026.10.3.1 release.' }
$sdk = Get-ChildItem "$env:ProgramFiles\dotnet\sdk" -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' -and [version]$_.Name -ge [version]'7.0.100' } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (!$sdk) { throw 'Install an x64 .NET SDK (7.0.100 or newer).' }
$compiler = Join-Path $sdk.FullName 'Roslyn\bincore\csc.dll'
$runtime = "$steam\dotnet\shared\Microsoft.NETCore.App\8.0.0"
$cecil = "$steam\Libraries\mono.cecil\0.11.6\lib\netstandard2.0\Mono.Cecil.dll"
$log = "$steam\Libraries\log4net\2.0.8.0\log4net.dll"
Add-Type -Path $cecil

function Compile($name, $target, $out, $refs) {
    $argsList = foreach ($ref in $refs) { "-r:$ref" }
    & "$env:ProgramFiles\dotnet\dotnet.exe" $compiler -nologo -noconfig -nostdlib -optimize+ -warnaserror+ "-target:$target" "-out:$out" @argsList "$PSScriptRoot\$name.cs"
    if ($LASTEXITCODE) { throw "Compilation failed: $name" }
}

$refs = foreach ($lib in 'System.Private.CoreLib','System.Runtime','System.Threading.Tasks.Parallel','System.Threading','System.Console','System.Linq','System.Collections','System.Runtime.Loader','mscorlib','netstandard') { "$runtime\$lib.dll" }
$refs += $original, $log
if ($client -eq $steam -or ((Test-Path $client -PathType Container) -and (Get-Item $client).LinkType)) {
    throw 'Client must be a separate local folder, not the Steam installation or a link.'
}
New-Item -Type Directory -Force $client | Out-Null
foreach ($dir in 'Libraries','Content','dotnet','LaunchUtils') {
    New-Item -Type Directory -Force "$client\$dir" | Out-Null
    Copy-Item "$steam\$dir\*" "$client\$dir" -Recurse -Force
}
Copy-Item "$steam\tModLoader.runtimeconfig*.json", "$steam\tModLoader.xml" $client -Force
Compile FastLoad library "$client\FastLoad.dll" $refs

# Keep tML's assembly identity, mod filters, validation, order and exception handling.
$resolver = [DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($runtime)
$resolver.AddSearchDirectory($steam)
Get-ChildItem "$steam\Libraries" -Filter *.dll -Recurse | Select-Object -ExpandProperty DirectoryName -Unique | ForEach-Object { $resolver.AddSearchDirectory($_) }
$engine = [ModuleDefinition]::ReadModule($original, [ReaderParameters]@{ReadSymbols=$true; AssemblyResolver=$resolver})
$helper = [ModuleDefinition]::ReadModule("$client\FastLoad.dll")
function Hook($name) { $engine.ImportReference(($helper.GetType('FastLoad').Methods | Where-Object Name -eq $name)) }
function One($items) {
    if (@($items).Count -ne 1 -or $null -eq $items) { throw 'Unexpected loader method layout.' }
    $items
}
function Mark($method, $before, $label) {
    $il = $method.Body.GetILProcessor()
    $il.InsertBefore($before, $il.Create([OpCodes]::Ldstr, $label))
    $il.InsertBefore($before, $il.Create([OpCodes]::Call, (Hook Mark)))
}
try {
    $manager = $engine.GetType('Terraria.ModLoader.Core.AssemblyManager')
    $jit = One ($manager.NestedTypes | Where-Object Name -like '<JITAssembliesAsync>*')
    $step = One ($jit.Methods | Where-Object Name -eq MoveNext)
    $schedule = One ($step.Body.Instructions | Where-Object { $_.Operand -like '*AssemblyManager::ForEachAsync<System.Reflection.MethodBase>*' })
    $schedule.Operand = Hook Prepare

    # The downstream filter already rejects inherited methods. Keep property filtering unchanged.
    $select = One ($manager.NestedTypes.Methods | Where-Object Name -eq '<JITAssembliesAsync>b__1')
    $getMethods = One ($select.Body.Instructions | Where-Object { $_.Operand -like '*System.Type::GetMethods(System.Reflection.BindingFlags)' })
    if ($getMethods.Previous.Operand -ne 60) { throw 'Unexpected binding flags' }
    $getMethods.Previous.Operand = [sbyte](60 -bor [int][Reflection.BindingFlags]::DeclaredOnly)

    $content = $engine.GetType('Terraria.ModLoader.ModContent')
    $callback = One ($content.Methods | Where-Object Name -eq LoadModContent)
    $invoke = One ($callback.Body.Instructions | Where-Object { $_.Operand -like '*System.Action*<Terraria.ModLoader.Mod>::Invoke*' })
    $invoke.OpCode = [OpCodes]::Call
    $invoke.Operand = Hook LoadContent
    $load = One ($content.Methods | Where-Object Name -eq Load)
    $wait = One ($load.Body.Instructions | Where-Object { $_.Operand -like '*TaskAwaiter::GetResult()*' })
    Mark $load $wait.Previous 'Content registration complete; waiting for JIT'
    Mark $load $wait.Next 'JIT wait complete'
    $force = One ($engine.GetType('Terraria.Program').Methods | Where-Object Name -eq ForceLoadThread)
    Mark $force $force.Body.Instructions[0] 'Base engine preload started'
    Mark $force $force.Body.Instructions[-1] 'Base engine preload complete'
    $engine.Write("$client\tModLoader.dll", [WriterParameters]@{WriteSymbols=$true})
} finally {
    $helper.Dispose()
    $engine.Dispose()
    $resolver.Dispose()
}

$deps = Get-Content "$steam\tModLoader.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$target = $deps.targets[$deps.runtimeTarget.name]
$target['tModLoader/1.4.4.9'].dependencies['FastLoad'] = '1.0.0'
$target['FastLoad/1.0.0'] = @{runtime=@{'FastLoad.dll'=@{}}}
$deps.libraries['FastLoad/1.0.0'] = @{type='project';serviceable=$false;sha512=''}
$deps | ConvertTo-Json -Depth 30 | Set-Content "$client\tModLoader.deps.json" -Encoding utf8NoBOM

$scratch = [IO.Directory]::CreateTempSubdirectory('FastLoad-').FullName
$check = Join-Path $scratch Check.dll
try {
    Compile Check exe $check ($refs + $cecil)
    $fixture = @()
    if ($TestMod) {
        # TmodFile.Open can upgrade legacy files. Only open a disposable copy.
        Copy-Item -LiteralPath $TestMod -Destination "$scratch\sample.tmod"
        $fixture = @("$scratch\sample.tmod")
    }
    foreach ($root in $steam, $client) {
        $result = & "$root\dotnet\dotnet.exe" exec --runtimeconfig "$root\tModLoader.runtimeconfig.json" --depsfile "$root\tModLoader.deps.json" --additionalprobingpath "$root\Libraries" $check $root @fixture
        $result | Where-Object { $_ -notlike 'Selection=*' }
        if ($LASTEXITCODE) { throw "Client check failed: $root" }
        $selected = One ($result -like 'Selection=*')
        if ($root -eq $steam) { $baseline = $selected }
        elseif ($selected -ne $baseline) { throw 'Method selection or order changed' }
    }
    'Verified identical JIT candidate lists and cancellation.'
} finally { Remove-Item -LiteralPath $scratch -Recurse -Force }
if ((Get-FileHash $original).Hash -ne $releaseHash) { throw 'Steam release changed during build.' }
