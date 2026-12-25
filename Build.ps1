# Run with pwsh. Build from the matching Steam release without writing to its directory.
using namespace Mono.Cecil
using namespace Mono.Cecil.Cil
param(
    [string]$SteamPath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\tModLoader",
    [string]$TestMod,
    [string]$Crossgen2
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

function Compile($name, $target, $out, $refs, $extra = @()) {
    $argsList = foreach ($ref in $refs) { "-r:$ref" }
    & "$env:ProgramFiles\dotnet\dotnet.exe" $compiler -nologo -noconfig -nostdlib -optimize+ -warnaserror+ "-target:$target" "-out:$out" @argsList "$PSScriptRoot\$name.cs" @extra
    if ($LASTEXITCODE) { throw "Compilation failed: $name" }
}

$refs = foreach ($lib in 'System.Private.CoreLib','System.Runtime','System.Threading.Tasks.Parallel','System.Threading','System.Console','System.Linq','System.Collections','System.Runtime.Loader','mscorlib','netstandard') { "$runtime\$lib.dll" }
$refs += $original, $log, "$runtime\System.Security.Cryptography.dll", "$runtime\System.Text.Json.dll", "$steam\Libraries\FNA\1.0.0\FNA.dll", "$steam\Libraries\ReLogic\1.0.0\ReLogic.dll"
$refs += "$runtime\System.Collections.Concurrent.dll", "$runtime\System.Linq.Expressions.dll", "$runtime\System.Diagnostics.Process.dll", "$runtime\System.ComponentModel.Primitives.dll"
$refs += "$runtime\System.IO.MemoryMappedFiles.dll"
$refs += "$runtime\System.Reflection.Metadata.dll", "$runtime\System.Collections.Immutable.dll"
$refs += "$runtime\System.Reflection.Emit.Lightweight.dll", "$runtime\System.Reflection.Emit.ILGeneration.dll", "$runtime\System.Reflection.Primitives.dll", "$runtime\System.Memory.dll"
$monoMod = 'Libraries\monomod.utils\25.0.10\lib\net8.0\MonoMod.Utils.dll'
if ((Get-FileHash "$steam\$monoMod").Hash -ne 'CDD4A988BE5ADF4603099458069158EB7D08C93880FF2E1A471908F73AECC2BC') {
    throw 'Unexpected MonoMod.Utils release.'
}
$refs += $cecil, "$steam\$monoMod", "$steam\Libraries\monomod.runtimedetour\25.3.2\lib\net8.0\MonoMod.RuntimeDetour.dll", "$steam\Libraries\monomod.core\1.3.2\lib\net8.0\MonoMod.Core.dll"
if ($client -eq $steam -or ((Test-Path $client -PathType Container) -and (Get-Item $client).LinkType)) {
    throw 'Client must be a separate local folder, not the Steam installation or a link.'
}
New-Item -Type Directory -Force $client | Out-Null
foreach ($dir in 'Libraries','Content','dotnet') {
    New-Item -Type Directory -Force "$client\$dir" | Out-Null
    Copy-Item "$steam\$dir\*" "$client\$dir" -Recurse -Force
}
Copy-Item "$steam\tModLoader.runtimeconfig*.json", "$steam\tModLoader.xml" $client -Force
# From FastStart. Loading allocates enough for four collector threads, and hot
# methods should not wait for a quiet period that loading never has.
$runtimeConfig = Get-Content "$steam\tModLoader.runtimeconfig.json" -Raw | ConvertFrom-Json -AsHashtable
$runtimeConfig.runtimeOptions.configProperties += @{
    'System.GC.Server' = $true
    'System.GC.HeapCount' = 4
    'System.Runtime.TieredCompilation.CallCountingDelayMs' = 0
}
$runtimeConfig | ConvertTo-Json -Depth 10 | Set-Content "$client\tModLoader.runtimeconfig.json" -Encoding utf8NoBOM
$sources = foreach ($name in 'ServerProfiles','HookLoading','Loading','Startup','StartupCache','Forge','LoadProfile','Registrar','FixedPack','HookBatch','MixedCompiler','WorldEntry','AssetPrediction','HookPreparation','AssetIndex','PackIndex','RecipeItems','HookPlan','RecipePlan','ItemTemplates','CalamityPlan','CriticalPath','ContentDatabase','Presentation','Snapshot') { "$PSScriptRoot\$name.cs" }
$sources += foreach ($name in 'Replay','FactoryCompiler','GlobalPlan','Ingredients') { "$PSScriptRoot\$name.cs" }
$sources += "$PSScriptRoot\AudioReplay.cs", "$PSScriptRoot\FontPreparation.cs", "$PSScriptRoot\WorkshopPages.cs"
$refs += "$steam\Libraries\steamworks.net.anycpu\2025.162.4\lib\net8.0\Steamworks.NET.dll"
$refs += "$steam\Libraries\NVorbis\0.10.0.3\NVorbis.dll"
$sources += "$PSScriptRoot\PackPrograms.cs", "$PSScriptRoot\ResourcePlan.cs", "$PSScriptRoot\StoragePlan.cs"
$sources += "$PSScriptRoot\ArrayPreparation.cs", "$PSScriptRoot\DiscoveryIndex.cs"
$sources += "$PSScriptRoot\FactoryIndex.cs", "$PSScriptRoot\TempestPlan.cs"
$sources += "$PSScriptRoot\MusicBooks.cs"
$sources += "$PSScriptRoot\NativeCells.cs"
$sources += "$PSScriptRoot\PlayerLinks.cs"
$sources += "$PSScriptRoot\FargoRegistration.cs", "$PSScriptRoot\NoxusRegistration.cs"
$sources += "$PSScriptRoot\TempestRegistration.cs"
$terrariaHooks = "$steam\Libraries\TerrariaHooks\0.0.0.0\TerrariaHooks.dll"
$refs += $terrariaHooks
$sources += "$PSScriptRoot\NativeLink.cs", "$PSScriptRoot\HookCompiler.cs"
Compile FastLoad library "$client\FastLoad.dll" $refs $sources
Compile ForgeMain exe "$client\Forge.dll" ($refs + "$client\FastLoad.dll")

# Keep tML's assembly identity, mod filters, validation, order and exception handling.
$resolver = [DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($runtime)
$resolver.AddSearchDirectory($steam)
Get-ChildItem "$steam\Libraries" -Filter *.dll -Recurse | Select-Object -ExpandProperty DirectoryName -Unique | ForEach-Object { $resolver.AddSearchDirectory($_) }
$engine = [ModuleDefinition]::ReadModule($original, [ReaderParameters]@{ReadSymbols=$true; AssemblyResolver=$resolver})
$helper = [ModuleDefinition]::ReadModule("$client\FastLoad.dll")
function Hook($name, $type = 'FastLoad') { $engine.ImportReference((One ($helper.GetType($type).Methods | Where-Object Name -eq $name))) }
function One($items) {
    if (@($items).Count -ne 1 -or $null -eq $items) { throw 'Unexpected loader method layout.' }
    $items
}
# These run from logging hooks before Program.SetSavePath fixes Main's save paths.
foreach ($type in 'FixedPack','NativeLink') {
    if ($helper.GetType($type).Methods | Where-Object Name -eq '.cctor' | ForEach-Object { $_.Body.Instructions } |
        Where-Object { "$($_.Operand)" -like '*Terraria.Main::*' }) { throw "$type initializes Terraria.Main before the save path is set" }
}
function TimeCalls($method, $names, [switch]$Instance, [switch]$AuditOnly, [int]$ReceiverArg = -1, [string]$Label = '') {
    $il = $method.Body.GetILProcessor()
    $start = Hook Begin LoadProfile
    $stop = Hook End LoadProfile
    if ($Instance) {
        $stop = Hook EndInstance LoadProfile
        $receiver = [VariableDefinition]::new($engine.TypeSystem.Object)
        $method.Body.Variables.Add($receiver)
    }
    if ($ReceiverArg -ge 0) { $stop = Hook EndInstance LoadProfile }
    if ($AuditOnly) {
        $start = Hook BeginMethod LoadProfile
        $stop = Hook EndMethod LoadProfile
    }
    $ticks = [VariableDefinition]::new($start.ReturnType)
    $method.Body.Variables.Add($ticks)
    # Keep the original instruction as a branch target when the compiler shares delegates.
    foreach ($op in @($method.Body.Instructions)) {
        if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') {
            $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null)
        }
        if ($op.OpCode.Code -notin 'Call','Callvirt' -or $op.Operand.Name -notin $names) { continue }
        $actual = $il.Create($op.OpCode, $op.Operand)
        $op.OpCode = [OpCodes]::Call
        $op.Operand = $start
        $next = $op.Next
        if ($Instance) {
            if (!$actual.Operand.HasThis -or $actual.Operand.Parameters.Count) { throw 'Expected a parameterless instance callback' }
            $op.OpCode = [OpCodes]::Dup
            $op.Operand = $null
            $il.InsertBefore($next, $il.Create([OpCodes]::Stloc, $receiver))
            $il.InsertBefore($next, $il.Create([OpCodes]::Call, $start))
        }
        $il.InsertBefore($next, $il.Create([OpCodes]::Stloc, $ticks))
        $il.InsertBefore($next, $actual)
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc, $ticks))
        $key = if ($Label) { $Label } else { $actual.Operand.DeclaringType.Name + '.' + $actual.Operand.Name }
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldstr, $key))
        if ($Instance) { $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc, $receiver)) }
        elseif ($ReceiverArg -eq 0) { $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0)) }
        elseif ($ReceiverArg -eq 1) { $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_1)) }
        elseif ($AuditOnly) { throw 'Missing audit receiver' }
        $il.InsertBefore($next, $il.Create([OpCodes]::Call, $stop))
    }
}
function Mark($method, $before, $label) {
    $il = $method.Body.GetILProcessor()
    $il.InsertBefore($before, $il.Create([OpCodes]::Ldstr, $label))
    $il.InsertBefore($before, $il.Create([OpCodes]::Call, (Hook Mark)))
}
try {
    # Only share codebooks for identical single-page setup packets. All
    # per-stream state and the live sound device stay in the library.
    $ogg = 'Libraries\NVorbis\0.10.0.3\NVorbis.dll'
    if ((Get-FileHash "$steam\$ogg").Hash -ne '60EBE9B4034FA8E0528D835F04B876578802FBA53151A9B8FEC4B753681138DF') {
        throw 'Unexpected NVorbis version'
    }
    $vorbis = [ModuleDefinition]::ReadModule("$steam\$ogg")
    try {
        $decoder = $vorbis.GetType('NVorbis.StreamDecoder')
        $factory = One ($decoder.Fields | Where-Object Name -eq _factory)
        $books = One ($decoder.Methods | Where-Object Name -eq LoadBooks)
        $il = $books.Body.GetILProcessor()
        $first = One ($books.Body.Instructions | Where-Object Offset -eq 0x38)
        $next = One ($books.Body.Instructions | Where-Object Offset -eq 0x64)
        if ($first.Previous.OpCode.Code -ne 'Stloc_2' -or $next.Previous.OpCode.Code -ne 'Blt_S') { throw 'Unexpected codebook bounds' }
        foreach ($op in $books.Body.Instructions) {
            if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') {
                $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null)
            }
        }
        foreach ($name in 'Restore','Remember') {
            $target = if ($name -eq 'Restore') { $first } else { $next }
            $il.InsertBefore($target, $il.Create([OpCodes]::Ldarg_1))
            $il.InsertBefore($target, $il.Create([OpCodes]::Ldarg_0))
            $il.InsertBefore($target, $il.Create([OpCodes]::Ldfld, $factory))
            $il.InsertBefore($target, $il.Create([OpCodes]::Ldloc_2))
            $il.InsertBefore($target, $il.Create([OpCodes]::Call, $vorbis.ImportReference((One ($helper.GetType('MusicBooks').Methods | Where-Object Name -eq $name)))))
            if ($name -eq 'Restore') { $il.InsertBefore($target, $il.Create([OpCodes]::Brtrue, $next)) }
        }
        $vorbis.Write("$client\$ogg")
    } finally { $vorbis.Dispose() }
    $musicLoader = $engine.GetType('Terraria.ModLoader.MusicLoader')
    $tracks = One ($musicLoader.Methods | Where-Object Name -like '*ILoader.ResizeArrays')
    $il = $tracks.Body.GetILProcessor()
    $first = One ($tracks.Body.Instructions | Where-Object { $_.Operand.Name -eq 'musicByPath' })
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Begin MusicBooks)))
    $end = $tracks.Body.Instructions[-1]
    $end.OpCode = [OpCodes]::Call
    $end.Operand = Hook Finish MusicBooks
    $il.Emit([OpCodes]::Ret)
    TimeCalls (One ($engine.GetType('Terraria.ModLoader.LoaderManager').Methods | Where-Object Name -eq ResizeArrays)) @('ResizeArrays') -Instance
    # Resolve repeated operands once within each dynamic method, never across emits.
    $utils = [ModuleDefinition]::ReadModule("$steam\$monoMod", [ReaderParameters]@{ReadSymbols=$true; AssemblyResolver=$resolver})
    try {
        $generate = One ($utils.GetType('MonoMod.Utils._DMDEmit').Methods | Where-Object Name -eq Generate)
        $resolve = One ($generate.Body.Instructions | Where-Object { $_.Operand -like '*ReflectionHelper::ResolveReflection(Mono.Cecil.MemberReference)' })
        $cached = $utils.ImportReference((One ($helper.GetType('OperandCache').Methods | Where-Object Name -eq ResolveOperand)))
        $local = [VariableDefinition]::new($cached.Parameters[1].ParameterType.ElementType)
        $generate.Body.Variables.Add($local)
        $generate.Body.InitLocals = $true
        $il = $generate.Body.GetILProcessor()
        $il.InsertBefore($resolve, $il.Create([OpCodes]::Ldloca_S, $local))
        $resolve.Operand = $cached
        # A clone has one source module and one pair of generic argument lists.
        # Cache CLR members in its own closure, not mutable Cecil references.
        $clone = One ($utils.GetType('MonoMod.Utils.DynamicMethodDefinition').NestedTypes.Methods | Where-Object Name -like '*g__ResolveTokenAs*')
        $il = $clone.Body.GetILProcessor()
        foreach ($kind in 'Field','Method','Type') {
            $lookup = One ($clone.Body.Instructions | Where-Object { $_.Operand -like "*System.Reflection.Module::Resolve$kind(*" })
            $replacement = $utils.ImportReference((One ($helper.GetType('OperandCache').Methods | Where-Object Name -eq "Resolve$kind")))
            $map = [FieldDefinition]::new("resolved$kind", [Mono.Cecil.FieldAttributes]::Private, $replacement.Parameters[4].ParameterType.ElementType)
            $clone.DeclaringType.Fields.Add($map)
            $il.InsertBefore($lookup, $il.Create([OpCodes]::Ldarg_0))
            $il.InsertBefore($lookup, $il.Create([OpCodes]::Ldflda, $map))
            $lookup.OpCode = [OpCodes]::Call
            $lookup.Operand = $replacement
        }
        # Reuse one instruction index per method-body clone for branches, switch
        # labels and exception handlers. Never carry offsets into another clone.
        $position = $utils.ImportReference((One ($helper.GetType('OperandCache').Methods | Where-Object Name -eq Position)))
        $closure = $utils.GetType('MonoMod.Utils.Extensions/<>c__DisplayClass62_0')
        $map = [FieldDefinition]::new('positions', [Mono.Cecil.FieldAttributes]::Public, $position.Parameters[2].ParameterType.ElementType)
        $closure.Fields.Add($map)
        $bodyClone = One ($utils.GetType('MonoMod.Utils.Extensions').Methods | Where-Object { $_.Name -eq 'Clone' -and $_.ReturnType.Name -eq 'MethodBody' })
        foreach ($method in @($bodyClone) + @($closure.Methods)) {
            $il = $method.Body.GetILProcessor()
            foreach ($op in @($method.Body.Instructions)) {
                if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') {
                    $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null)
                }
                if ($op.Operand -notlike '*Collection*<Mono.Cecil.Cil.Instruction>::IndexOf(*)') { continue }
                $self = if ($method -eq $bodyClone) { [OpCodes]::Ldloc_0 } else { [OpCodes]::Ldarg_0 }
                $il.InsertBefore($op, $il.Create($self))
                $il.InsertBefore($op, $il.Create([OpCodes]::Ldflda, $map))
                $op.OpCode = [OpCodes]::Call
                $op.Operand = $position
            }
        }
        $longOp = $utils.ImportReference((One ($helper.GetType('OperandCache').Methods | Where-Object Name -eq LongForm)))
        foreach ($op in ($generate.Body.Instructions | Where-Object { $_.Operand.Name -eq 'ToLongOp' })) { $op.Operand = $longOp }
        $fix = One ($utils.GetType('MonoMod.Utils.Extensions').Methods | Where-Object Name -eq FixShortLongOps)
        $fix.Body.Instructions.Clear()
        $fix.Body.Variables.Clear()
        $fix.DebugInformation.SequencePoints.Clear()
        $fix.DebugInformation.Scope = $null
        $il = $fix.Body.GetILProcessor()
        $il.Emit([OpCodes]::Ldarg_0)
        $il.Emit([OpCodes]::Call, $utils.ImportReference((One ($helper.GetType('OperandCache').Methods | Where-Object Name -eq NormalizeBranches))))
        $il.Emit([OpCodes]::Ret)
        $utils.Write("$client\$monoMod", [WriterParameters]@{WriteSymbols=$true})
    } finally { $utils.Dispose() }

    # Keep the selected XNB source authoritative. Only skip decompression for
    # an identical payload and retain FNA's byte count check and reader.
    $fnaPath = 'Libraries\FNA\1.0.0\FNA.dll'
    if ((Get-FileHash "$steam\$fnaPath").Hash -ne '2492E30A5A5C9ECA69CE22554D82E3848B469FAADCBE541EFBAABFA275DE1709') { throw 'Unexpected FNA release' }
    $fna = [ModuleDefinition]::ReadModule("$steam\$fnaPath", [ReaderParameters]@{AssemblyResolver=$resolver})
    try {
        $xnb = One ($fna.GetType('Microsoft.Xna.Framework.Content.ContentManager').Methods | Where-Object Name -eq GetContentReaderFromXnb)
        $inflate = One ($xnb.Body.Instructions | Where-Object Offset -eq 0x77)
        $validate = One ($xnb.Body.Instructions | Where-Object Offset -eq 0x129)
        $il = $xnb.Body.GetILProcessor()
        $allocate = One ($xnb.Body.Instructions | Where-Object Offset -eq 0x42)
        $packed = One ($xnb.Body.Instructions | Where-Object Offset -eq 0x55)
        $il.InsertBefore($inflate, $il.Create([OpCodes]::Ldloc_S, $xnb.Body.Variables[6]))
        $il.InsertBefore($inflate, $il.Create([OpCodes]::Ldloc_S, $xnb.Body.Variables[4]))
        $il.InsertBefore($inflate, $il.Create([OpCodes]::Call, $fna.ImportReference((One ($helper.GetType('FontPreparation').Methods | Where-Object Name -eq Restore)))))
        $il.InsertBefore($inflate, $il.Create([OpCodes]::Stloc_S, $xnb.Body.Variables[5]))
        $il.InsertBefore($inflate, $il.Create([OpCodes]::Ldloc_S, $xnb.Body.Variables[5]))
        $il.InsertBefore($inflate, $il.Create([OpCodes]::Brtrue, $validate))
        while ($allocate -ne $packed) {
            $move = $allocate
            $allocate = $move.Next
            $il.Remove($move)
            $il.InsertBefore($inflate, $move)
        }
        # Yield between fixed updates only while entering a world. The original
        # Tick loop retains all unconsumed accumulatedElapsedTime on this edge.
        $tick = One ($fna.GetType('Microsoft.Xna.Framework.Game').Methods | Where-Object Name -eq Tick)
        $again = One ($tick.Body.Instructions | Where-Object { $_.Previous.Operand.Name -eq 'op_GreaterThanOrEqual' -and $_.OpCode.Code -eq 'Brtrue_S' })
        $il = $tick.Body.GetILProcessor()
        $body = $again.Operand
        $exit = $again.Next
        if ($body.Offset -ne 0xbf -or $tick.Body.Variables[1].VariableType.FullName -ne 'System.Int32') { throw 'Unexpected FNA Tick loop' }
        $again.OpCode = [OpCodes]::Brfalse_S
        $again.Operand = $exit
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldloc_1))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Call, $fna.ImportReference((One ($helper.GetType('WorldEntry').Methods | Where-Object Name -eq Yield)))))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Brfalse, $body))
        $fna.Write("$client\$fnaPath")
    } finally { $fna.Dispose() }

    $ogg = One ($engine.GetType('Terraria.ModLoader.Assets.OggReader').Methods | Where-Object Name -like '*FromStream')
    $il = $ogg.Body.GetILProcessor()
    $gate = One ($ogg.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Brfalse_S' -and $_.Operand.Offset -eq 0x21 })
    $originalRead = $gate.Operand
    $gate.Operand = $il.Create([OpCodes]::Ldarg_1)
    $fallback = $il.Create([OpCodes]::Pop)
    $il.InsertBefore($originalRead, $gate.Operand)
    $il.InsertBefore($originalRead, $il.Create([OpCodes]::Call, (Hook Restore AudioReplay)))
    $il.InsertBefore($originalRead, $il.Create([OpCodes]::Dup))
    $il.InsertBefore($originalRead, $il.Create([OpCodes]::Brfalse_S, $fallback))
    $il.InsertBefore($originalRead, $il.Create([OpCodes]::Unbox_Any, [TypeReference]$ogg.GenericParameters[0]))
    $il.InsertBefore($originalRead, $il.Create([OpCodes]::Ret))
    $il.InsertBefore($originalRead, $fallback)

    # Observe completed immediate requests only. Keep ReLogic's original graphics
    # thread synchronization, error handling and reader selection.
    $relogic = 'Libraries\ReLogic\1.0.0\ReLogic.dll'
    if ((Get-FileHash "$steam\$relogic").Hash -ne 'D6B0DBD7F101729B3F2AF3EE23369CB115FC045459520562E2F49EC2C546F685') { throw 'Unexpected ReLogic build' }
    $assets = [ModuleDefinition]::ReadModule("$steam\$relogic", [ReaderParameters]@{AssemblyResolver=$resolver})
    try {
        # Keep source selection, rejection checks and repository locks intact.
        # The common dot-free setup path only needs slash normalization.
        $clean = One ($assets.GetType('ReLogic.Content.AssetPathHelper').Methods | Where-Object Name -eq CleanPath)
        $il = $clean.Body.GetILProcessor()
        $first = $clean.Body.Instructions[0]
        $fallback = $il.Create([OpCodes]::Pop)
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Call, $assets.ImportReference((One ($helper.GetType('ContentDatabase').Methods | Where-Object Name -eq CleanTexturePath)))))
        $il.InsertBefore($first, $il.Create([OpCodes]::Dup))
        $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $fallback))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
        $il.InsertBefore($first, $fallback)
        $request = One ($assets.GetType('ReLogic.Content.AssetRepository').Methods | Where-Object { $_.Name -eq 'Request' -and $_.Parameters.Count -eq 2 })
        $waited = One ($request.Body.Instructions | Where-Object { $_.Operand -like '*System.Action::Invoke()' })
        $il = $request.Body.GetILProcessor()
        $next = $waited.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::Call, $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq Requested)))))
        # Main-thread immediate loads can complete inside LoadAsset, without a blocking wait.
        $loadAsset = One ($request.Body.Instructions | Where-Object { $_.Operand.Name -eq 'LoadAsset' })
        $started = [VariableDefinition]::new($assets.TypeSystem.Int64)
        $request.Body.Variables.Add($started)
        $il.InsertBefore($loadAsset, $il.Create([OpCodes]::Ldarg_2))
        $il.InsertBefore($loadAsset, $il.Create([OpCodes]::Call, $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq StartLoad)))))
        $il.InsertBefore($loadAsset, $il.Create([OpCodes]::Stloc, $started))
        $next = $loadAsset.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc, $started))
        $il.InsertBefore($next, $il.Create([OpCodes]::Call, $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq Loaded)))))
        # Signal after the continuation is visible, never run it on the worker.
        $scheduler = $assets.GetType('ReLogic.Content.AssetRepository/ContinuationScheduler')
        $enqueue = One ($scheduler.Methods | Where-Object Name -eq OnCompleted)
        $queued = One ($enqueue.Body.Instructions | Where-Object { $_.Operand.Name -eq 'Enqueue' })
        $il = $enqueue.Body.GetILProcessor()
        # The transfer queue and SafelyWaitForLoad can both invoke this same gate.
        $once = One ($enqueue.Body.Instructions | Where-Object { $_.Operand.Name -eq 'OnlyRunnableOnce' })
        $il.InsertBefore($once, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($once, $il.Create([OpCodes]::Ldfld, (One ($scheduler.Fields | Where-Object Name -eq asset))))
        $once.Operand = $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq UploadOnce)))
        $signal = $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq UploadQueued)))
        $il.InsertAfter($queued, $il.Create([OpCodes]::Call, $signal))
        $waiting = One ($assets.GetType('ReLogic.Content.AssetRepository').Methods | Where-Object Name -eq SafelyWaitForLoad)
        $il = $waiting.Body.GetILProcessor()
        $watch = One ($waiting.Body.Instructions | Where-Object { $_.Operand.Name -eq 'StartNew' })
        $il.InsertAfter($watch, $il.Create([OpCodes]::Call, $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq Waiting)))))
        # Asset.Value can block even if the original request was asynchronous.
        $complete = One ($waiting.Body.Instructions | Where-Object { $_.Operand.Name -eq 'OnBlockingLoadCompleted' })
        $result = $complete.Next
        $il.InsertBefore($result, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($result, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($result, $il.Create([OpCodes]::Call, $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq Blocked)))))
        # Don't wait an entire frame to drain a repository that has no assets or actions pending.
        $repo = $assets.GetType('ReLogic.Content.AssetRepository')
        $all = One ($repo.Methods | Where-Object Name -eq TransferAllAssets)
        $il = $all.Body.GetILProcessor()
        $first = $all.Body.Instructions[0]
        $queue = One ($repo.Fields | Where-Object Name -eq _assetTransferQueue)
        $empty = $assets.ImportReference((One ($helper.GetType('AssetPrediction').Methods | Where-Object Name -eq IsIdle)))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Volatile))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldfld, (One ($repo.Fields | Where-Object Name -eq _Remaining))))
        $il.InsertBefore($first, $il.Create([OpCodes]::Brtrue_S, $first))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldfld, $queue))
        $il.InsertBefore($first, $il.Create([OpCodes]::Call, $empty))
        $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
        $assets.Write("$client\$relogic")
    } finally { $assets.Dispose() }

    $detour = 'Libraries\monomod.runtimedetour\25.3.2\lib\net8.0\MonoMod.RuntimeDetour.dll'
    if ((Get-FileHash "$steam\$detour").Hash -ne 'B6B2F83C9555727A5985B5B9B97D464AEA68CC9C71FB0F869E0482F2E3FDCE8A') { throw 'Unexpected RuntimeDetour build' }
    $rt = [ModuleDefinition]::ReadModule("$steam\$detour", [ReaderParameters]@{ReadSymbols=$true; AssemblyResolver=$resolver})
    try {
        # Keep Hook's original signature checks, lifetime and notification
        # path. Bind only where it would otherwise allocate a trampoline.
        function LinkHook($name) { $rt.ImportReference((One ($helper.GetType('NativeLink').Methods | Where-Object Name -eq $name))) }
        $hookType = $rt.GetType('MonoMod.RuntimeDetour.Hook')
        $real = One ($hookType.Methods | Where-Object Name -eq PrepareRealTarget)
        $trampoline = $rt.GetType('MonoMod.RuntimeDetour.Hook/TrampolineData')
        $ctor = One ($trampoline.Methods | Where-Object Name -eq '.ctor')
        $new = One ($real.Body.Instructions | Where-Object { $_.Operand -eq $ctor })
        $bind = LinkHook Bind
        $link = [VariableDefinition]::new($bind.ReturnType)
        $real.Body.Variables.Add($link)
        $il = $real.Body.GetILProcessor()
        if ($new.Previous.OpCode -ne [OpCodes]::Ldloc_3 -or $new.Next.OpCode -ne [OpCodes]::Stind_Ref) { throw 'Changed Hook trampoline construction' }
        $il.InsertBefore($new, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($new, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($new, $il.Create([OpCodes]::Ldloc_2))
        $il.InsertBefore($new, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($new, $il.Create([OpCodes]::Ldfld, (One ($hookType.Fields | Where-Object Name -eq factory))))
        $il.InsertBefore($new, $il.Create([OpCodes]::Call, $bind))
        $il.InsertBefore($new, $il.Create([OpCodes]::Dup))
        $il.InsertBefore($new, $il.Create([OpCodes]::Stloc, $link))
        $stock = $new.Next.Next
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ldloc, $link))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Brfalse_S, $stock))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ldarg_3))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Initobj, $real.Parameters[2].ParameterType.ElementType))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ldloc, $link))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Callvirt, (LinkHook get_Entry)))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ret))
        $ctor.Parameters.Add([ParameterDefinition]::new($bind.ReturnType))
        $rent = One ($ctor.Body.Instructions | Where-Object { $_.Operand.Name -eq 'Rent' })
        $il = $ctor.Body.GetILProcessor()
        $stock = $rent.Previous
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ldarg_2))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Brfalse_S, $stock))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ldarg_2))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Callvirt, (LinkHook get_Trampoline)))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Br_S, $rent.Next))
        $poolReturn = One ($rt.GetType('MonoMod.RuntimeDetour.TrampolinePool').Methods | Where-Object Name -eq Return)
        $il = $poolReturn.Body.GetILProcessor()
        $stock = $poolReturn.Body.Instructions[0]
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Call, (LinkHook Release)))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Brfalse_S, $stock))
        $il.InsertBefore($stock, $il.Create([OpCodes]::Ret))
        # Stock skips returning dynamic stubs on the finalizer path. A static
        # slot must release its callback even when a Hook is abandoned.
        $finalize = One ($hookType.Methods | Where-Object Name -eq Finalize)
        $il = $finalize.Body.GetILProcessor()
        $exit = (One ($finalize.Body.Instructions | Where-Object { $_.Operand.Name -eq 'Dispose' })).Next
        $field = One ($hookType.Fields | Where-Object Name -eq trampoline)
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldfld, $field))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Brfalse_S, $exit))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldfld, $field))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Callvirt, (One ($trampoline.Methods | Where-Object Name -eq get_TrampolineMethod))))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Call, (LinkHook Owns)))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Brfalse_S, $exit))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Ldfld, $field))
        $il.InsertBefore($exit, $il.Create([OpCodes]::Callvirt, (One ($trampoline.Methods | Where-Object Name -eq Dispose))))
        foreach ($name in 'UpdateDetour','StealTrampoline') {
            $edge = One ($rt.GetType('MonoMod.RuntimeDetour.DetourManager/ManagedChainNode').Methods | Where-Object Name -eq $name)
            $jump = One ($edge.Body.Instructions | Where-Object { $_.Operand.Name -eq 'CreateDetour' })
            $jump.Operand = LinkHook Connect
        }

        function BatchHook($name) { $rt.ImportReference((One ($helper.GetType('HookBatch').Methods | Where-Object Name -eq $name))) }
        $modify = One ($rt.GetType('MonoMod.RuntimeDetour.HookGen.HookEndpointManager').Methods | Where-Object { $_.Name -eq 'Modify' -and !$_.HasGenericParameters })
        $create = One ($modify.Body.Instructions | Where-Object { $_.Operand -like '*ILHook::.ctor(*' })
        $il = $modify.Body.GetILProcessor()
        $endpoints = One ($modify.DeclaringType.Fields | Where-Object Name -eq ILHooks)
        $il.InsertBefore($create, $il.Create([OpCodes]::Ldsfld, $endpoints))
        $create.OpCode = [OpCodes]::Call
        $create.Operand = BatchHook Register
        # Register reserves endpoint ownership before a transaction can publish.
        if ($create.Next.Operand.Name -ne 'TryAdd' -or $modify.Body.Instructions[3].OpCode.Code -ne 'Newobj') { throw 'Changed HookGen registry' }
        foreach ($op in @($modify.Body.Instructions[0..3]) + @($create.Next)) {
            $op.OpCode = [OpCodes]::Nop
            $op.Operand = $null
        }
        $state = $rt.GetType('MonoMod.RuntimeDetour.DetourManager/ManagedDetourState')
        $add = One ($state.Methods | Where-Object Name -eq AddILHook)
        $il = $add.Body.GetILProcessor()
        $rebuild = (One ($add.Body.Instructions | Where-Object { $_.Operand.Name -eq 'PrepareEndOfChain' })).Next
        $return = $add.Body.Instructions[-1]
        $il.InsertBefore($rebuild, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($rebuild, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($rebuild, $il.Create([OpCodes]::Call, (BatchHook Stage)))
        $il.InsertBefore($rebuild, $il.Create([OpCodes]::Brfalse_S, $rebuild))
        $il.InsertBefore($rebuild, $il.Create([OpCodes]::Leave, $return))
        $rootNode = $rt.GetType('MonoMod.RuntimeDetour.DetourManager/RootManagedChainNode')
        $prepare = One ($rootNode.Methods | Where-Object Name -eq PrepareDetour)
        $clone = One ($prepare.Body.Instructions | Where-Object { $_.Operand -like '*DynamicMethodDefinition::.ctor(System.Reflection.MethodBase)' })
        $generate = One ($prepare.Body.Instructions | Where-Object { $_.Operand -like '*DynamicMethodDefinition::Generate()' })
        $clone.OpCode = [OpCodes]::Call
        $clone.Operand = $rt.ImportReference((One ($helper.GetType('HookPreparation').Methods | Where-Object Name -eq Clone)))
        $generate.OpCode = [OpCodes]::Call
        $generate.Operand = $rt.ImportReference((One ($helper.GetType('HookPreparation').Methods | Where-Object Name -eq Generate)))
        # Keep custom factory clones authoritative. Both branches to IL_0089
        # already load arg3 (the out IL); restore that load on a cache miss.
        $il = $prepare.Body.GetILProcessor()
        $fallback = One ($prepare.Body.Instructions | Where-Object Offset -eq 137)
        if ($fallback.OpCode -ne [OpCodes]::Ldarg_3) { throw 'Unexpected clone fallback' }
        $resume = $il.Create([OpCodes]::Ldarg_3)
        $next = $fallback.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::Callvirt, $clone.Previous.Operand))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldflda, (One ($rootNode.Fields | Where-Object Name -eq sourceClone))))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_2))
        $il.InsertBefore($next, $il.Create([OpCodes]::Call, $rt.ImportReference((One ($helper.GetType('HookPreparation').Methods | Where-Object Name -eq TryOriginal)))))
        $il.InsertBefore($next, $il.Create([OpCodes]::Brfalse_S, $resume))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ret))
        $il.InsertBefore($next, $resume)
        $update = One ($state.Methods | Where-Object Name -eq UpdateEndOfChain)
        $source = One ($state.Fields | Where-Object Name -eq Source)
        $il = $update.Body.GetILProcessor()
        $missing = One ($update.Body.Instructions | Where-Object { $_.Operand -eq 'Target method cannot be ILHooked' })
        $hasIL = $missing.Previous.Operand
        $cachedIL = One ($rootNode.Fields | Where-Object Name -eq sourceCloneIl)
        $cachedIL.IsAssembly = $true
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldfld, $source))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldfld, (One ($state.Fields | Where-Object Name -eq SourceClone))))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldfld, (One ($state.Fields | Where-Object Name -eq detourList))))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldflda, $cachedIL))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Ldflda, (One ($state.Fields | Where-Object Name -eq SourceCloneIl))))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Call, $rt.ImportReference((One ($helper.GetType('HookPreparation').Methods | Where-Object Name -eq Materialize)))))
        $il.InsertBefore($missing, $il.Create([OpCodes]::Brtrue_S, $hasIL))
        $emit = One ($update.Body.Instructions | Where-Object { $_.Operand -like '*DynamicMethodDefinition::Generate()' })
        # Count callbacks actually applied, including configured detours. Never
        # infer the mixed chain from mod names, method names or the prior launch.
        $edits = [VariableDefinition]::new($rt.TypeSystem.Int32)
        $update.Body.Variables.Add($edits)
        $update.Body.InitLocals = $true
        foreach ($invoke in @($update.Body.Instructions | Where-Object { $_.Operand.Name -eq 'InvokeManipulator' })) {
            $nextOp = $invoke.Next
            $il.InsertBefore($nextOp, $il.Create([OpCodes]::Ldloc, $edits))
            $il.InsertBefore($nextOp, $il.Create([OpCodes]::Ldc_I4_1))
            $il.InsertBefore($nextOp, $il.Create([OpCodes]::Add))
            $il.InsertBefore($nextOp, $il.Create([OpCodes]::Stloc, $edits))
        }
        if ($emit.Previous.OpCode -ne [OpCodes]::Ldloc_0) { throw 'Unexpected editable body' }
        $emit.Previous.OpCode = [OpCodes]::Ldarg_0
        $publish = $il.Create([OpCodes]::Ldloc_0)
        $transientReturn = $il.Create([OpCodes]::Ret)
        $il.InsertBefore($emit, $il.Create([OpCodes]::Call, (BatchHook Transient)))
        $il.InsertBefore($emit, $il.Create([OpCodes]::Brfalse_S, $publish))
        $il.InsertBefore($emit, $il.Create([OpCodes]::Leave, $transientReturn))
        $il.InsertBefore($emit, $publish)
        $il.InsertBefore($emit, $il.Create([OpCodes]::Ldloc, $edits))
        $il.InsertBefore($emit, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($emit, $il.Create([OpCodes]::Ldfld, $source))
        $emit.OpCode = [OpCodes]::Call
        $emit.Operand = $rt.ImportReference((One ($helper.GetType('HookPlan').Methods | Where-Object Name -eq GenerateApplied)))
        $copy = One ($update.Body.Instructions | Where-Object { $_.Operand -like '*DynamicMethodDefinition::.ctor(MonoMod.Utils.DynamicMethodDefinition)' })
        $copy.OpCode = [OpCodes]::Call
        $il = $update.Body.GetILProcessor()
        $il.InsertBefore($copy, $il.Create([OpCodes]::Ldarg_0))
        $copy.Operand = $rt.ImportReference((One ($helper.GetType('HookPlan').Methods | Where-Object Name -eq Editable)))
        $apply = One ($state.Methods | Where-Object Name -eq InvokeManipulator)
        $applyCall = One ($apply.Body.Instructions | Where-Object { $_.Operand -like '*ILContext::Invoke(*' })
        $applyCall.OpCode = [OpCodes]::Call
        $applyCall.Operand = $rt.ImportReference((One ($helper.GetType('HookPlan').Methods | Where-Object Name -eq Invoke)))
        $clock = $rt.ImportReference((One ($helper.GetType('HookPreparation').Methods | Where-Object Name -eq Begin)))
        $record = $rt.ImportReference((One ($helper.GetType('HookPreparation').Methods | Where-Object Name -eq Record)))
        function TimeDetour($method, $callback) {
            $il = $method.Body.GetILProcessor()
            $ticks = [VariableDefinition]::new($clock.ReturnType)
            $method.Body.Variables.Add($ticks)
            $first = $method.Body.Instructions[0]
            $il.InsertBefore($first, $il.Create([OpCodes]::Call, $clock))
            $il.InsertBefore($first, $il.Create([OpCodes]::Stloc, $ticks))
            # Retain the shared leave target, including staged additions. The
            # early return for an empty IL chain didn't generate a body.
            $end = $method.Body.Instructions[-1]
            if ($end.OpCode -ne [OpCodes]::Ret) { throw 'Unexpected detour return' }
            $end.OpCode = [OpCodes]::Ldloc
            $end.Operand = $ticks
            $il.Emit([OpCodes]::Ldarg_0)
            $il.Emit([OpCodes]::Ldfld, $source)
            $il.Emit([OpCodes]::Ldstr, $method.Name)
            if ($callback) {
                $field = One ($method.Parameters[0].ParameterType.Resolve().Fields | Where-Object Name -eq $callback)
                $il.Emit([OpCodes]::Ldarg_1)
                $il.Emit([OpCodes]::Ldfld, $field)
            } else { $il.Emit([OpCodes]::Ldnull) }
            $il.Emit([OpCodes]::Call, $record)
            $il.Emit([OpCodes]::Ret)
        }
        TimeDetour $add Manip
        TimeDetour (One ($state.Methods | Where-Object Name -eq AddDetour)) PublicTarget
        TimeDetour $update
        $update.Body.GetILProcessor().Append($transientReturn)
        TimeDetour (One ($state.Methods | Where-Object Name -eq UpdateChain))
        $rt.Write("$client\$detour", [WriterParameters]@{WriteSymbols=$true})
    } finally { $rt.Dispose() }

    # Let workers compile MonoMod's generated methods. Only a detour's source
    # needs machine code at once; every other caller just needs an address.
    $platform = 'Libraries\monomod.core\1.3.2\lib\net8.0\MonoMod.Core.dll'
    if ((Get-FileHash "$steam\$platform").Hash -ne '32D22E9AA161059518DDB5BD4C1403630A0A9CD882ED44EC2512E6576C8D33E8') { throw 'Unexpected MonoMod.Core build' }
    $mc = [ModuleDefinition]::ReadModule("$steam\$platform", [ReaderParameters]@{ReadSymbols=$true; AssemblyResolver=$resolver})
    try {
        function CompilerHook($name) { $mc.ImportReference((One ($helper.GetType('HookCompiler').Methods | Where-Object Name -eq $name))) }
        $compileNow = One ($mc.GetType('MonoMod.Core.Platforms.PlatformTriple').Methods | Where-Object Name -eq Compile)
        $il = $compileNow.Body.GetILProcessor()
        $first = $compileNow.Body.Instructions[0]
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($first, $il.Create([OpCodes]::Call, (CompilerHook Defer)))
        $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
        $getHandle = One ($mc.GetType('MonoMod.Core.Platforms.Runtimes.FxCoreBaseRuntime').Methods | Where-Object Name -eq GetMethodHandle)
        $il = $getHandle.Body.GetILProcessor()
        $dynamic = $getHandle.Body.Instructions[5]
        if ($dynamic.Offset -ne 10 -or $getHandle.Body.Variables[1].VariableType.Name -ne 'RuntimeMethodHandle') { throw 'Unexpected GetMethodHandle body' }
        $il.InsertBefore($dynamic, $il.Create([OpCodes]::Ldloc_0))
        $il.InsertBefore($dynamic, $il.Create([OpCodes]::Ldloca_S, $getHandle.Body.Variables[1]))
        $il.InsertBefore($dynamic, $il.Create([OpCodes]::Call, (CompilerHook Pending)))
        $il.InsertBefore($dynamic, $il.Create([OpCodes]::Brfalse_S, $dynamic))
        $il.InsertBefore($dynamic, $il.Create([OpCodes]::Ldloc_1))
        $il.InsertBefore($dynamic, $il.Create([OpCodes]::Ret))
        $createDetour = One ($mc.GetType('MonoMod.Core.Platforms.PlatformTripleDetourFactory/Detour').Methods | Where-Object Name -eq CreateDetour)
        $sourceCompile = One ($createDetour.Body.Instructions | Where-Object { $_.Operand.Name -eq 'Compile' -and $_.Previous.Operand.Name -eq 'get_Source' })
        $sourceCompile.OpCode = [OpCodes]::Call
        $sourceCompile.Operand = CompilerHook CompileSource
        $mc.Write("$client\$platform", [WriterParameters]@{WriteSymbols=$true})
    } finally { $mc.Dispose() }

    # Restore a matching minimized main menu before initializing FNA or Steam.
    $entry = $engine.EntryPoint
    $il = $entry.Body.GetILProcessor()
    $first = $entry.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook TryResume Standby)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $manager = $engine.GetType('Terraria.ModLoader.Core.AssemblyManager')
    $context = One ($manager.NestedTypes | Where-Object Name -eq ModLoadContext)
    $ctor = One ($context.Methods | Where-Object Name -eq '.ctor')
    $collectible = (One ($ctor.Body.Instructions | Where-Object { $_.Operand -like '*AssemblyLoadContext::.ctor(*' })).Previous
    $collectible.OpCode = [OpCodes]::Call
    $collectible.Operand = Hook Collectible FixedPack
    $loadAssembly = One ($context.Methods | Where-Object Name -eq LoadAssembly)
    $streamLoad = One ($loadAssembly.Body.Instructions | Where-Object { $_.Operand.Name -eq 'LoadFromStream' })
    $il = $loadAssembly.Body.GetILProcessor()
    $il.InsertBefore($streamLoad, $il.Create([OpCodes]::Ldarg_1))
    $loadAll = One ($context.Methods | Where-Object Name -eq LoadAssemblies)
    $primary = One ($loadAll.Body.Instructions | Where-Object { $_.Operand.Name -eq 'GetModAssembly' -and $_.Offset -eq 0x70 })
    $primary.Operand = Hook Primary FixedPack
    $pdb = One ($loadAll.Body.Instructions | Where-Object { $_.Operand.Name -eq 'GetModPdb' })
    $pdb.Operand = Hook Symbols FixedPack
    # An exact, verified Forge plan replaces the metadata-only loader, not tML's
    # validation and error path for ordinary or newly changed assemblies.
    $il = $loadAll.Body.GetILProcessor()
    $meta = One ($loadAll.Body.Instructions | Where-Object { $_.Operand -like '*ModLoadContext/MetadataResolver::.ctor*' })
    $store = One ($loadAll.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stfld' -and $_.Operand.Name -eq 'loadableTypes' })
    $insert = $meta
    $miss = $il.Create([OpCodes]::Pop)
    $il.InsertBefore($insert, $il.Create([OpCodes]::Dup))
    $il.InsertBefore($insert, $il.Create([OpCodes]::Call, (Hook Restore PackIndex)))
    $il.InsertBefore($insert, $il.Create([OpCodes]::Dup))
    $il.InsertBefore($insert, $il.Create([OpCodes]::Brfalse_S, $miss))
    $il.InsertBefore($insert, $il.Create([OpCodes]::Br, $store))
    $il.InsertBefore($insert, $miss)
    foreach ($op in $loadAll.Body.Instructions) {
        if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') { $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null) }
    }
    $streamLoad.OpCode = [OpCodes]::Call
    $streamLoad.Operand = Hook Load FixedPack
    $length = One ($loadAssembly.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldlen' -and $_.Previous.OpCode.Code -eq 'Ldarg_1' })
    $length.OpCode = [OpCodes]::Ldarg_0
    $length.Next.OpCode = [OpCodes]::Call
    $length.Next.Operand = Hook CodeSize FixedPack
    $loader = $engine.GetType('Terraria.ModLoader.ModLoader')
    $run = One ($loader.Methods | Where-Object Name -eq Load)
    $il = $run.Body.GetILProcessor()
    $entry = $run.Body.Instructions[0]
    $il.InsertBefore($entry, $il.Create([OpCodes]::Ldc_I4_0))
    $il.InsertBefore($entry, $il.Create([OpCodes]::Call, (Hook RequireRestart FixedPack)))
    $il.InsertBefore($entry, $il.Create([OpCodes]::Brfalse_S, $entry))
    $il.InsertBefore($entry, $il.Create([OpCodes]::Ret))
    # Keep the original progress loop and per-mod cancellation checks. A worker
    # group only advances past dependencies that have already finished loading.
    $instantiate = One ($manager.Methods | Where-Object Name -eq InstantiateMods)
    $read = One ($instantiate.Body.Instructions | Where-Object { $_.Operand -like '*ModLoadContext::LoadAssemblies()' })
    $il = $instantiate.Body.GetILProcessor()
    if ($read.Previous.Operand.Index -ne 9 -or $instantiate.Body.Variables[8].VariableType.FullName -ne 'System.Int32') {
        throw 'Unexpected assembly load loop'
    }
    $read.Previous.OpCode = [OpCodes]::Ldloc_1
    $read.Previous.Operand = $null
    $il.InsertBefore($read, $il.Create([OpCodes]::Ldloc_S, $instantiate.Body.Variables[8]))
    $il.InsertBefore($read, $il.Create([OpCodes]::Ldarg_1))
    $read.OpCode = [OpCodes]::Call
    $read.Operand = Hook PrepareGroup Loading

    $archive = $engine.GetType('Terraria.ModLoader.Core.TmodFile')
    $verify = One ($archive.Methods | Where-Object Name -eq VerifyHash)
    $check = One ($verify.Body.Instructions | Where-Object { $_.Operand.Name -eq '_VerifyHash' })
    $check.Operand = Hook CheckArchive Startup
    # Close unused pins on cancellation and failure as well as successful selection.
    $il = $run.Body.GetILProcessor()
    $selected = One ($run.Body.Instructions | Where-Object { $_.Operand.Name -eq 'SelectAndSortMods' })
    $il.InsertAfter($selected, $il.Create([OpCodes]::Call, (Hook EndChecks Startup)))
    $failure = One ($run.Body.ExceptionHandlers | Where-Object { $_.CatchType.FullName -eq 'System.Exception' })
    $il.InsertAfter($failure.HandlerStart, $il.Create([OpCodes]::Call, (Hook EndChecks Startup)))
    foreach ($handler in $run.Body.ExceptionHandlers) {
        $il.InsertAfter($handler.HandlerStart, $il.Create([OpCodes]::Call, (Hook ReleasePins FixedPack)))
        $il.InsertAfter($handler.HandlerStart, $il.Create([OpCodes]::Call, (Hook Reset RecipeItems)))
    }
    $readTable = One ($archive.Methods | Where-Object Name -eq Read)
    $table = One ($readTable.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stfld' -and $_.Operand.Name -eq 'fileTable' })
    $il = $readTable.Body.GetILProcessor()
    $first = $table.Next
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldfld, (One ($archive.Fields | Where-Object Name -eq files))))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldfld, $table.Operand))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook ReserveIndex Loading)))
    $getBytes = One ($archive.Methods | Where-Object { $_.Name -eq 'GetBytes' -and $_.Parameters[0].ParameterType.Name -eq 'FileEntry' })
    $decode = One ($getBytes.Body.Instructions | Where-Object { $_.Operand -like '*BinaryIO::ReadBytes*' })
    $decode.Operand = Hook ReadEntry Loading
    $openArchive = Hook OpenArchive Loading
    $handle = [FieldDefinition]::new('assetHandle', [Mono.Cecil.FieldAttributes]::Private, $openArchive.Parameters[1].ParameterType.ElementType)
    $archive.Fields.Add($handle)
    foreach ($method in ($archive.Methods | Where-Object Name -in 'Read','Reopen')) {
        $openFile = One ($method.Body.Instructions | Where-Object { $_.Operand -like '*System.IO.File::OpenRead*' })
        $il = $method.Body.GetILProcessor()
        $il.InsertBefore($openFile, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($openFile, $il.Create([OpCodes]::Ldflda, $handle))
        $openFile.Operand = $openArchive
    }
    $stream = One ($archive.Methods | Where-Object { $_.Name -eq 'GetStream' -and $_.Parameters[0].ParameterType.Name -eq 'FileEntry' })
    $open = One ($stream.Body.Instructions | Where-Object { $_.Operand -like '*System.IO.File::OpenRead*' })
    $open.Previous.Operand = $handle
    $open.Operand = Hook OpenAsset Loading
    $named = One ($archive.Methods | Where-Object { $_.Name -eq 'GetStream' -and $_.Parameters[0].ParameterType.Name -eq 'String' })
    $byEntry = One ($named.Body.Instructions | Where-Object { $_.Operand -like '*TmodFile::GetStream(*' })
    $byEntry.OpCode = [OpCodes]::Call
    $byEntry.Operand = Hook Open StartupCache

    $locale = $engine.GetType('Terraria.ModLoader.LocalizationLoader')
    foreach ($method in ($locale.Methods | Where-Object Name -in 'Autoload','LoadModTranslations')) {
        $parse = One ($method.Body.Instructions | Where-Object { $_.Operand -like '*::LoadTranslations(Terraria.ModLoader.Core.TmodFile,*' })
        $il = $method.Body.GetILProcessor()
        $il.InsertBefore($parse, $il.Create([OpCodes]::Ldsfld, (One ($locale.Fields | Where-Object Name -eq changedFiles))))
        $parse.Operand = Hook Translate Loading
    }
    # Shared base classes and interfaces occur thousands of times in large mods.
    # Only memoize normal returns; tML still handles all missing references and errors.
    $validate = One ($manager.Methods | Where-Object Name -eq IsLoadable)
    $il = $validate.Body.GetILProcessor()
    $first = $validate.Body.Instructions[0]
    $ret = One ($validate.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ret' })
    $result = $ret.Previous.Operand
    if ($result.VariableType.FullName -ne 'System.Boolean') { throw 'Unexpected eligibility result' }
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldloca, $result))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook KnownEligibility)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldloc, $result))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    # All leave instructions target the original load of the result.
    $ret.Previous.OpCode = [OpCodes]::Ldarg_1
    $ret.Previous.Operand = $null
    $il.InsertBefore($ret, $il.Create([OpCodes]::Ldloc, $result))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Call, (Hook RememberEligibility)))

    $jitMod = One ($manager.Methods | Where-Object Name -eq JITModAsync)
    $il = $jitMod.Body.GetILProcessor()
    $first = $jitMod.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Compiling)))
    $jit = One ($manager.NestedTypes | Where-Object Name -like '<JITAssembliesAsync>*')
    $step = One ($jit.Methods | Where-Object Name -eq MoveNext)
    $schedule = One ($step.Body.Instructions | Where-Object { $_.Operand -like '*AssemblyManager::ForEachAsync<System.Reflection.MethodBase>*' })
    # Hand the original filtered sequence to the scheduler without draining it first.
    $materialize = One ($step.Body.Instructions | Where-Object { $_.Operand -like '*Enumerable::ToArray<System.Reflection.MethodBase>*' })
    $materialize.OpCode = [OpCodes]::Nop
    $materialize.Operand = $null
    $schedule.Operand = Hook Prepare

    $select = One ($manager.NestedTypes.Methods | Where-Object Name -eq '<JITAssembliesAsync>b__1')
    $select.Body = [Mono.Cecil.Cil.MethodBody]::new($select)
    $select.DebugInformation.SequencePoints.Clear()
    $select.DebugInformation.Scope = $null
    $il = $select.Body.GetILProcessor()
    $il.Emit([OpCodes]::Ldarg_1)
    $il.Emit([OpCodes]::Ldarg_0)
    $il.Emit([OpCodes]::Ldfld, (One ($select.DeclaringType.Fields | Where-Object Name -eq filter)))
    $il.Emit([OpCodes]::Call, (Hook Methods PackIndex))
    $il.Emit([OpCodes]::Ret)

    # Use Terraria's quick splash. DrawSplash still waits for assets, music, art and engine JIT.
    $main = $engine.GetType('Terraria.Main')
    # Leave fonts, sound, render targets and explicit DoNotLoad requests alone.
    $initializer = $engine.GetType('Terraria.Initializers.AssetInitializer')
    $textures = One ($initializer.Methods | Where-Object Name -eq LoadTextures)
    $il = $textures.Body.GetILProcessor()
    foreach ($op in $textures.Body.Instructions) {
        if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') {
            $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null)
        }
    }
    foreach ($request in @($textures.Body.Instructions | Where-Object { $_.Operand.Name -eq 'LoadAsset' -and $_.Previous.OpCode.Code -eq 'Ldarg_0' })) {
        $il.InsertBefore($request, $il.Create([OpCodes]::Call, (Hook SplashTextureMode FixedPack)))
    }
    TimeCalls (One ($initializer.Methods | Where-Object Name -eq LoadAssetsWhileInInitialBlackScreen)) @('LoadFonts','LoadTextures','LoadRenderTargetAssets','LoadSounds')
    $fonts = One ($initializer.Methods | Where-Object Name -eq LoadFonts)
    $il = $fonts.Body.GetILProcessor()
    $il.InsertBefore($fonts.Body.Instructions[-1], $il.Create([OpCodes]::Call, (Hook Finish FontPreparation)))
    # The graphics thread remains the only owner of FNA and Steam calls.
    $graphics = One ($main.Methods | Where-Object Name -eq LoadContent)
    $il = $graphics.Body.GetILProcessor()
    $il.InsertBefore($graphics.Body.Instructions[0], $il.Create([OpCodes]::Call, (Hook BeginDiscovery Startup)))
    # Keep the stock lazy loaders and their original state checks. Only an
    # actual texture miss during first use should enter the next launch plan.
    $kind = 0
    foreach ($fn in 'LoadTiles','LoadWall','LoadNPC','LoadItem','LoadBackground','LoadProjectile') {
        $lazy = One ($main.Methods | Where-Object Name -eq $fn)
        $il = $lazy.Body.GetILProcessor()
        $request = One ($lazy.Body.Instructions | Where-Object { $_.Operand.Name -eq 'Assets' })
        $il.InsertBefore($request, $il.Create([OpCodes]::Ldc_I4, [int]$kind))
        $il.InsertBefore($request, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($request, $il.Create([OpCodes]::Call, (Hook Miss WorldEntry)))
        $kind++
        foreach ($op in $lazy.Body.Instructions) {
            if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') {
                $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null)
            }
        }
    }
    foreach ($fn in 'Update','Draw') {
        $frame = One ($main.Methods | Where-Object Name -eq $fn)
        $il = $frame.Body.GetILProcessor()
        $first = $frame.Body.Instructions[0]
        if ($fn -eq 'Update') {
            $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
            $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Pause Standby)))
        } else {
            $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Draw LoadProfile)))
            $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook SkipDraw Standby)))
        }
        $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $first))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    }
    # Display only: the loader version is part of the multiplayer handshake.
    $menuVersion = One ($main.Methods | Where-Object Name -eq DrawVersionNumber)
    $label = One ($menuVersion.Body.Instructions | Where-Object { $_.Operand -like '*ModLoader::get_versionedName()' })
    $label.OpCode = [OpCodes]::Ldstr
    $label.Operand = 'Flashpoint v1.0'
    $splash = One ($main.Methods | Where-Object Name -eq DrawSplash)
    $quick = One ($main.Fields | Where-Object Name -eq quickSplash)
    $il = $splash.Body.GetILProcessor()
    $first = $splash.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldc_I4_1))
    $il.InsertBefore($first, $il.Create([OpCodes]::Stfld, $quick))

    # Advance music in bounded batches. Preserve the original exception handler and
    # art, audio, engine and pending-asset gates. Only trim decorative fade frames.
    $deferred = One ($main.NestedTypes | Where-Object Name -like '<LoadContent_Deferred>*')
    $advance = One ($deferred.Methods | Where-Object Name -eq MoveNext)
    $music = One ($advance.Body.Instructions | Where-Object { $_.Operand -like '*IEnumerator::MoveNext()' })
    $music.OpCode = [OpCodes]::Call
    $music.Operand = Hook AdvanceMusic Startup
    foreach ($field in '_musicLoaded','_artLoaded') {
        $flag = One ($advance.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stfld' -and $_.Operand.Name -eq $field })
        Mark $advance $flag.Next ($field.Substring(1) + ' ready')
    }
    $complete = One ($splash.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stsfld' -and $_.Operand.Name -eq '_isAsyncLoadComplete' })
    $next = $complete.Next
    $counter = One ($main.Fields | Where-Object Name -eq splashCounter)
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4, 200))
    $il.InsertBefore($next, $il.Create([OpCodes]::Stfld, $counter))

    # Reserve the actual instance map, not a parallel registry. Never replace a live map.
    $init = One ($engine.GetType('Terraria.ModLoader.ContentInstance').Methods | Where-Object Name -eq '.cctor')
    $newMap = One ($init.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Newobj' -and $_.Operand.DeclaringType.Name -eq 'ConcurrentDictionary`2' })
    $ctor = [MethodReference]::new('.ctor', $engine.TypeSystem.Void, $newMap.Operand.DeclaringType)
    $ctor.HasThis = $true
    $ctor.Parameters.Add([ParameterDefinition]::new($engine.TypeSystem.Int32))
    $ctor.Parameters.Add([ParameterDefinition]::new($engine.TypeSystem.Int32))
    $il = $init.Body.GetILProcessor()
    $il.InsertBefore($newMap, $il.Create([OpCodes]::Call, (Hook Concurrency Registrar)))
    $il.InsertBefore($newMap, $il.Create([OpCodes]::Call, (Hook Capacity Registrar)))
    $newMap.Operand = $ctor
    # Avoid hashing each full name twice. Keep the duplicate error and tiered lookup intact.
    $lookup = $engine.GetType('Terraria.ModLoader.ModTypeLookup`1')
    $named = One ($lookup.Methods | Where-Object Name -eq RegisterWithName)
    $contains = One ($named.Body.Instructions | Where-Object { $_.Operand.Name -eq 'ContainsKey' })
    $insert = $contains.Next.Operand
    $setter = $insert.Next.Next.Next
    if ($contains.Next.OpCode.Code -ne 'Brfalse_S' -or $insert.Operand.Name -ne 'dict' -or $setter.Operand.Name -ne 'set_Item') {
        throw 'Unexpected name registration layout'
    }
    $tryAdd = [MethodReference]::new('TryAdd', $engine.TypeSystem.Boolean, $contains.Operand.DeclaringType)
    foreach ($parameter in $setter.Operand.Parameters) { $tryAdd.Parameters.Add([ParameterDefinition]::new($parameter.ParameterType)) }
    $tryAdd.HasThis = $true
    $il = $named.Body.GetILProcessor()
    $il.InsertBefore($contains, $il.Create([OpCodes]::Ldarg_0))
    $contains.Operand = $tryAdd
    $contains.Next.OpCode = [OpCodes]::Brtrue_S
    $contains.Next.Operand = $setter.Next
    foreach ($op in @($insert, $insert.Next, $insert.Next.Next, $setter)) { $il.Remove($op) }
    $legacy = One ($engine.GetType('Terraria.ModLoader.LegacyNameAttribute').Methods | Where-Object Name -eq GetLegacyNamesOfType)
    $il = $legacy.Body.GetILProcessor()
    $first = $legacy.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook NoAliases Registrar)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook EmptyAliases Registrar)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $mod = $engine.GetType('Terraria.ModLoader.Mod')
    $add = One ($mod.Methods | Where-Object { $_.Name -eq 'AddContent' -and $_.Parameters.Count -eq 1 })
    $il = $add.Body.GetILProcessor()
    $registered = One ($add.Body.Instructions | Where-Object { $_.Operand -like '*ContentInstance::Register(*' })
    $next = $registered.Next
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertBefore($next, $il.Create([OpCodes]::Call, (Hook Added Replay)))
    $autoload = One ($mod.Methods | Where-Object Name -eq Autoload)
    # Move each icon's original read, validation and fallback into its first UI use.
    foreach ($size in 'ModIcon','SmallModIcon') {
        $small = $size -eq 'SmallModIcon'
        $filename = if ($small) { 'icon_small.png' } else { 'icon.png' }
        $icon = One ($autoload.Body.Instructions | Where-Object { $_.Operand -eq $filename })
        $from = $icon.Previous.Previous.Previous.Previous
        $until = (One ($autoload.Body.Instructions | Where-Object { $_.Operand.Name -eq "set_$size" })).Next
        if ($from.OpCode.Code -ne 'Ldarg_0' -or $icon.Previous.OpCode.Code -ne 'Ldloca_S') { throw 'Unexpected icon loader' }
        $pending = [FieldDefinition]::new("load$size", [Mono.Cecil.FieldAttributes]::Private, $engine.TypeSystem.Boolean)
        $mod.Fields.Add($pending)
        $getter = One ($mod.Methods | Where-Object Name -eq "get_$size")
        $il = $getter.Body.GetILProcessor()
        $read = $getter.Body.Instructions[0]
        $errorText = [VariableDefinition]::new($engine.TypeSystem.String)
        $getter.Body.Variables.Add($errorText)
        $il.InsertBefore($read, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($read, $il.Create([OpCodes]::Ldfld, $pending))
        $il.InsertBefore($read, $il.Create([OpCodes]::Brfalse, $read))
        $il.InsertBefore($read, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($read, $il.Create([OpCodes]::Ldc_I4_0))
        $il.InsertBefore($read, $il.Create([OpCodes]::Stfld, $pending))
        $icon.Previous.Operand = $errorText
        if ($small) {
            $check = $until.Next.Next
            $until = $check.Operand
            $check.Operand = $read
            $check.Previous.OpCode = [OpCodes]::Ldfld
            $check.Previous.Operand = $read.Next.Operand
            $errorLoad = One ($autoload.Body.Instructions | Where-Object { $_.Previous.Operand -eq 'Failed to load icon_small.png. Reason: ' })
            $errorLoad.OpCode = [OpCodes]::Ldloc_0
        }
        $body = $autoload.Body.GetILProcessor()
        $body.InsertBefore($from, $body.Create([OpCodes]::Ldarg_0))
        $body.InsertBefore($from, $body.Create([OpCodes]::Ldc_I4_1))
        $body.InsertBefore($from, $body.Create([OpCodes]::Stfld, $pending))
        while ($from -ne $until) {
            $move = $from
            $from = $move.Next
            $body.Remove($move)
            $il.InsertBefore($read, $move)
        }
    }
    $types = One ($autoload.Body.Instructions | Where-Object { $_.Operand -like '*AssemblyManager::GetLoadableTypes*' })
    $types.OpCode = [OpCodes]::Nop
    $types.Operand = $null
    $register = One ($autoload.Body.Instructions | Where-Object { $_.Operand.Name -eq 'ForEachAndAggregateExceptions' })
    $register.Operand = Hook ForEachAndAggregateExceptions PackIndex
    $afterFilter = (One ($autoload.Body.Instructions | Where-Object { $_.Operand.Name -eq 'OrderBy' })).Next
    for ($op = $types.Next; $op -ne $afterFilter; $op = $op.Next) {
        $op.OpCode = [OpCodes]::Nop
        $op.Operand = $null
    }
    $configTypes = One ($mod.Methods | Where-Object Name -eq AutoloadConfig)
    $discover = One ($configTypes.Body.Instructions | Where-Object { $_.Operand -like '*AssemblyManager::GetLoadableTypes*' })
    $discover.Operand = Hook ConfigTypes Loading
    $dispatch = One ($mod.Methods | Where-Object Name -eq TryAutoload)
    $il = $dispatch.Body.GetILProcessor()
    $first = $dispatch.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook TryStandard PackIndex)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $contracts = One ($dispatch.Body.Instructions | Where-Object { $_.Operand.Name -eq 'GetInterfaces' })
    $contracts.OpCode = [OpCodes]::Call
    $contracts.Operand = Hook Contracts PackIndex
    $enumerator = One ($dispatch.Body.Instructions | Where-Object { $_.Operand.Name -eq 'GetEnumerator' })
    for ($op = $contracts.Next; $op -ne $enumerator; $op = $op.Next) {
        $op.OpCode = [OpCodes]::Nop
        $op.Operand = $null
    }
    $group = 0
    foreach ($category in 'GoreLoader','CloudLoader','BackgroundTextureLoader','MusicLoader') {
        $method = One ($engine.GetType("Terraria.ModLoader.$category").Methods | Where-Object Name -like 'Autoload*')
        $scan = One ($method.Body.Instructions | Where-Object { $_.Operand.Name -eq 'EnumerateAssets' })
        $il = $method.Body.GetILProcessor()
        $il.InsertBefore($scan, $il.Create([OpCodes]::Ldc_I4, [int]$group))
        $scan.OpCode = [OpCodes]::Call
        $scan.Operand = Hook Assets AssetIndex
        $group++
    }
    $begin = One ($dispatch.Body.Instructions | Where-Object { $_.Operand -like '*Mod::_autoloadInvoker' })
    $end = One ($dispatch.Body.Instructions | Where-Object { $_.Operand -like '*MethodBase::Invoke*' })
    if ($end.Next.OpCode.Code -ne 'Pop') { throw 'Unexpected autoload call layout' }
    $begin.OpCode = [OpCodes]::Ldloc_1
    $begin.Operand = $null
    $begin.Next.OpCode = [OpCodes]::Ldarg_0
    $begin.Next.Next.OpCode = [OpCodes]::Ldarg_1
    $begin.Next.Next.Operand = $null
    $end.OpCode = [OpCodes]::Call
    $end.Operand = Hook Register
    $end.Next.OpCode = [OpCodes]::Nop
    for ($op = $begin.Next.Next.Next; $op -ne $end; $op = $op.Next) {
        $op.OpCode = [OpCodes]::Nop
        $op.Operand = $null
    }
    $systems = $engine.GetType('Terraria.ModLoader.SystemLoader')
    foreach ($caller in 'EnsureResizeArraysAttributeStaticCtorsRun','ResizeArrays') {
        $method = One ($systems.Methods | Where-Object Name -eq $caller)
        $query = One ($method.Body.Instructions | Where-Object { $_.Operand -like '*SystemLoader::TypesWithResizeArraysAttribute*' })
        $query.Operand = Hook ResizeTypes
    }

    # The pinned selectors are g => g.VirtualMethod. Pass the exact method
    # token, including inherited GlobalBlockType slots and overloaded buffs.
    $bindHook = Hook TryBuildGlobalHook ArrayPreparation
    foreach ($kind in 'Buff','Tile','Wall') {
        $resizeHooks = One ($engine.GetType("Terraria.ModLoader.${kind}Loader").Methods | Where-Object Name -eq ResizeArrays)
        $il = $resizeHooks.Body.GetILProcessor()
        $ops = $resizeHooks.Body.Instructions
        $sites = @($ops | Where-Object { $_.Operand.Name -eq 'BuildGlobalHook' })
        if ($sites.Count -ne @{ Buff=10; Tile=46; Wall=15 }[$kind]) { throw "Unexpected $kind global hook count." }
        foreach ($site in $sites) {
            $i = $ops.IndexOf($site)
            $dest = $ops[$i-41]
            $globals = $ops[$i-40]
            $slot = $ops[$i-34]
            $types = $site.Operand.GenericArguments
            if ($dest.OpCode.Code -ne 'Ldsflda' -or $globals.OpCode.Code -ne 'Ldsfld' -or
                $ops[$i-39].Operand.FullName -ne $types[0].FullName -or $ops[$i-36].Operand.Name -ne 'Parameter' -or
                $slot.OpCode.Code -ne 'Ldtoken' -or !$slot.Operand.IsVirtual -or $ops[$i-28].Operand.Name -ne 'CreateDelegate' -or
                $ops[$i-21].Operand.FullName -ne $types[1].FullName -or $ops[$i-13].OpCode.Name -notlike 'ldloc*' -or
                $ops[$i-11].Operand.Name -ne 'Call' -or $ops[$i-8].Operand.Name -ne 'Convert' -or
                $site.Previous.Operand.Name -ne 'Lambda') { throw "Unexpected $kind selector at $site" }
            $bind = [GenericInstanceMethod]::new($bindHook)
            $bind.GenericArguments.Add($types[0])
            $bind.GenericArguments.Add($types[1])
            $done = $il.Create([OpCodes]::Nop)
            $il.InsertAfter($site, $done)
            $il.InsertBefore($dest, $il.Create([OpCodes]::Ldsflda, $dest.Operand))
            $il.InsertBefore($dest, $il.Create([OpCodes]::Ldsfld, $globals.Operand))
            $il.InsertBefore($dest, $il.Create([OpCodes]::Ldtoken, $slot.Operand))
            $il.InsertBefore($dest, $il.Create([OpCodes]::Ldtoken, $resizeHooks))
            $il.InsertBefore($dest, $il.Create([OpCodes]::Ldtoken, $site.Operand))
            $il.InsertBefore($dest, $il.Create([OpCodes]::Call, $bind))
            $il.InsertBefore($dest, $il.Create([OpCodes]::Brtrue, $done))
        }
    }

    # ReLogic builds both maps from public static fields of the requested
    # numeric type. Count is freshly assigned; all other inputs are literals.
    $slot = 0
    foreach ($name in 'ItemID','NPCID','TileID','ProjectileID','WallID','BuffID') {
        $id = $engine.GetType("Terraria.ID.$name")
        $cctor = One ($id.Methods | Where-Object Name -eq .cctor)
        $create = One ($cctor.Body.Instructions | Where-Object { $_.Operand.DeclaringType.FullName -eq 'ReLogic.Reflection.IdDictionary' -and $_.Operand.Name -eq 'Create' })
        $number = $create.Operand.GenericArguments[1].FullName
        $count = One ($id.Fields | Where-Object { $_.IsPublic -and $_.IsStatic -and !$_.IsLiteral -and $_.FieldType.FullName -eq $number })
        $store = $create.Next
        if ($count.Name -ne 'Count' -or $create.Previous.Operand -ne $count -or $store.OpCode.Code -ne 'Stsfld' -or
            $store.Operand.Name -ne 'Search') { throw "Unexpected $name search initialization." }
        $il = $cctor.Body.GetILProcessor()
        $il.InsertBefore($create, $il.Create([OpCodes]::Ldsfld, $count))
        $il.InsertBefore($create, $il.Create([OpCodes]::Ldc_I4, [int]$slot))
        $il.InsertBefore($create, $il.Create([OpCodes]::Ldtoken, $create.Operand))
        $il.InsertBefore($create, $il.Create([OpCodes]::Call, (Hook TakeIds ArrayPreparation)))
        $il.InsertBefore($create, $il.Create([OpCodes]::Dup))
        $il.InsertBefore($create, $il.Create([OpCodes]::Brtrue, $store))
        $il.InsertBefore($create, $il.Create([OpCodes]::Pop))
        $il.InsertBefore($store, $il.Create([OpCodes]::Dup))
        $il.InsertBefore($store, $il.Create([OpCodes]::Ldc_I4, [int]$slot))
        $il.InsertBefore($store, $il.Create([OpCodes]::Ldtoken, $create.Operand))
        $il.InsertBefore($store, $il.Create([OpCodes]::Call, (Hook CaptureIds ArrayPreparation)))
        $slot++
    }

    # Only the inner tileMerge row loop is replaceable. Leave the outer
    # resize, adjacent field writes and original loop (for misses) in place.
    $tiles = One ($engine.GetType('Terraria.ModLoader.TileLoader').Methods | Where-Object Name -eq ResizeArrays)
    $merge = One ($tiles.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldsfld' -and $_.Operand.Name -eq 'tileMerge' })
    $loop = $merge.Previous.Previous.Previous
    $size = $merge.Next.Next.Next
    $test = $merge.Previous.Operand.Next.Next
    if ($loop.OpCode.Code -ne 'Ldc_I4_0' -or $size.Operand.Name -ne 'nextTile' -or
        $size.Next.Operand.FullName -ne 'System.Void System.Array::Resize<System.Boolean>(!!0[]&,System.Int32)' -or
        $test.OpCode.Code -ne 'Blt_S' -or $test.Operand -ne $merge) { throw 'Unexpected tileMerge row resize.' }
    $il = $tiles.Body.GetILProcessor()
    $il.InsertBefore($loop, $il.Create([OpCodes]::Ldsfld, $merge.Operand))
    $il.InsertBefore($loop, $il.Create([OpCodes]::Ldsfld, $size.Operand))
    $il.InsertBefore($loop, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($loop, $il.Create([OpCodes]::Call, (Hook TryResizeMerge ArrayPreparation)))
    $il.InsertBefore($loop, $il.Create([OpCodes]::Brtrue, $test.Next))

    # Keep SetFactory's input validation, queue and sparse override loops.
    $factory = $engine.GetType('Terraria.ID.SetFactory')
    foreach ($kind in 'Bool','Int','Float','Ushort') {
        $create = One ($factory.Methods | Where-Object { $_.Name -eq "Create${kind}Set" -and $_.Parameters.Count -eq 2 })
        $ops = $create.Body.Instructions
        $buffer = One ($ops | Where-Object { $_.Operand.Name -eq "Get${kind}Buffer" })
        $loop = $buffer.Next.Next
        $test = One ($ops | Where-Object { $_.OpCode.Code -eq 'Blt_S' -and $_.Operand -eq $loop.Next.Next.Next })
        if ($buffer.Next.OpCode.Code -ne 'Stloc_0' -or $loop.OpCode.Code -ne 'Ldc_I4_0' -or
            $test.Previous.Previous.OpCode.Code -ne 'Ldlen') { throw "Unexpected $kind set initialization." }
        $fill = [GenericInstanceMethod]::new((Hook TryFill ArrayPreparation))
        $fill.GenericArguments.Add($create.Parameters[0].ParameterType)
        $il = $create.Body.GetILProcessor()
        $il.InsertBefore($loop, $il.Create([OpCodes]::Ldloc_0))
        $il.InsertBefore($loop, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($loop, $il.Create([OpCodes]::Ldtoken, $create))
        $il.InsertBefore($loop, $il.Create([OpCodes]::Call, $fill))
        $il.InsertBefore($loop, $il.Create([OpCodes]::Brtrue, $test.Next))
    }

    # Keep the original mod callback when the override isn't wholly static.
    foreach ($kind in 'Item','NPC','Projectile') {
        $owner = $engine.GetType("Terraria.ModLoader.${kind}Loader")
        $method = One ($owner.NestedTypes.Methods | Where-Object { $_.Name -like '<SetDefaults>b__*_0' -and $_.Body.Instructions.Operand -like "*Mod$kind`::SetDefaults()*" })
        $invoke = One ($method.Body.Instructions | Where-Object { $_.Operand.Name -eq 'SetDefaults' })
        $il = $method.Body.GetILProcessor()
        $next = $invoke.Next
        $call = $il.Create($invoke.OpCode, $invoke.Operand)
        $invoke.OpCode = [OpCodes]::Dup
        $invoke.Operand = $null
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($next, $il.Create([OpCodes]::Call, (Hook Restore ContentDatabase)))
        $il.InsertBefore($next, $il.Create([OpCodes]::Brfalse_S, $call))
        $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ret))
        $il.InsertBefore($next, $call)
    }

    # Keep tML's before/after lookup lifecycle, pool and UpdateGlobalTypeData
    # delegate. Only replace the inner four passes in a validated fixed client.
    $global = $engine.GetType('Terraria.ModLoader.Core.GlobalLoaderUtils`2')
    $before = One ($global.Methods | Where-Object { $_.Name -eq 'SetDefaultsBeforeLookupsAreBuilt' -and $_.Parameters.Count -eq 4 })
    $generic = [GenericInstanceMethod]::new((Hook Initialize GlobalPlan))
    foreach ($arg in $global.GenericParameters) { $generic.GenericArguments.Add($arg) }
    $il = $before.Body.GetILProcessor()
    $first = $before.Body.Instructions[0]
    foreach ($arg in $before.Parameters) { $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg, $arg)) }
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldind_Ref))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, $generic))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))

    # Replace only literal stores inside the vanilla dispatch. Variant selection,
    # mod callbacks and all other surrounding Item.SetDefaults logic stay live.
    $item = $engine.GetType('Terraria.Item')
    # The smaller declaration runner is eligible for optimized native code.
    # Keep the one-argument detour boundary even when Crossgen2 sees its body.
    (One ($item.Methods | Where-Object { $_.Name -eq 'SetDefaults' -and $_.Parameters.Count -eq 1 })).NoInlining = $true
    $set = One ($item.Methods | Where-Object { $_.Name -eq 'SetDefaults' -and $_.Parameters.Count -eq 3 })
    $il = $set.Body.GetILProcessor()
    foreach ($op in @($set.Body.Instructions)) {
        if ($op.OpCode.OperandType -eq 'ShortInlineBrTarget') {
            $op.OpCode = [OpCodes].GetField($op.OpCode.Code.ToString().Replace('_S','')).GetValue($null)
        }
        if ($op.OpCode.Code -ne 'Call' -or $op.Operand.Name -notmatch '^SetDefaults([1-5])$') { continue }
        $part = [int]$Matches[1]
        $typeField = $op.Previous.Operand
        if ($typeField.Name -ne 'type') { throw 'Unexpected default dispatch' }
        # Each case already has the receiver and type on the stack.
        $next = $op.Next
        $il.InsertBefore($op, $il.Create([OpCodes]::Ldc_I4, $part))
        $il.InsertBefore($op, $il.Create([OpCodes]::Call, (Hook Apply ItemTemplates)))
        $il.InsertBefore($op, $il.Create([OpCodes]::Brtrue, $next))
        $il.InsertBefore($op, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($op, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($op, $il.Create([OpCodes]::Ldfld, $typeField))
    }

    # Delay only construction of the bestiary's visual tree. The database, drops,
    # unlock state, filters and sort steps are built in their original order.
    $ui = $engine.GetType('Terraria.GameContent.UI.States.UIBestiaryTest')
    $uiCtor = One ($ui.Methods | Where-Object Name -eq '.ctor')
    $build = One ($uiCtor.Body.Instructions | Where-Object { $_.Operand.Name -eq 'BuildPage' })
    $page = $build.Operand
    $pending = [FieldDefinition]::new('pagePending', [Mono.Cecil.FieldAttributes]::Private, $engine.TypeSystem.Boolean)
    $ui.Fields.Add($pending)
    $il = $uiCtor.Body.GetILProcessor()
    $il.InsertBefore($build.Previous, $il.Create([OpCodes]::Call, (Hook Active FixedPack)))
    $il.InsertBefore($build.Previous, $il.Create([OpCodes]::Brfalse_S, $build.Previous))
    $il.InsertBefore($build.Previous, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($build.Previous, $il.Create([OpCodes]::Ldc_I4_1))
    $il.InsertBefore($build.Previous, $il.Create([OpCodes]::Stfld, $pending))
    $il.InsertBefore($build.Previous, $il.Create([OpCodes]::Ret))
    $init = [MethodDefinition]::new('OnInitialize', [Mono.Cecil.MethodAttributes]'Public,Virtual,HideBySig', $engine.TypeSystem.Void)
    $ui.Methods.Add($init)
    $init.Body.GetILProcessor().Emit([OpCodes]::Ret)
    foreach ($fn in ($ui.Methods | Where-Object Name -in 'OnInitialize','OnOpenPage','Recalculate','UpdateBestiaryGridRange','TryMovingPages','Draw','Update')) {
        $il = $fn.Body.GetILProcessor()
        $first = $fn.Body.Instructions[0]
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldfld, $pending))
        $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldc_I4_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Stfld, $pending))
        $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
        $il.InsertBefore($first, $il.Create([OpCodes]::Call, $page))
    }
    $recipe = $engine.GetType('Terraria.Recipe')
    $recipeLoader = $engine.GetType('Terraria.ModLoader.RecipeLoader')
    $dispatch = One ($recipeLoader.NestedTypes.Methods | Where-Object Name -eq '<AddRecipes>b__8_0')
    $add = One ($dispatch.Body.Instructions | Where-Object { $_.Operand.FullName -eq 'System.Void Terraria.ModLoader.ModItem::AddRecipes()' })
    $add.OpCode = [OpCodes]::Call
    $add.Operand = Hook AddRecipes RecipePlan
    TimeCalls $dispatch @('AddRecipes') -AuditOnly -ReceiverArg ([int]$dispatch.HasThis) -Label 'ModItem.AddRecipes'
    $fix = One ($recipe.Methods | Where-Object Name -eq FixRecipeGroups)
    $il = $fix.Body.GetILProcessor()
    $first = $fix.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook FixGroups Ingredients)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $material = One ($recipe.Methods | Where-Object Name -eq UpdateWhichItemsAreMaterials)
    $il = $material.Body.GetILProcessor()
    $first = $material.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook ApplyMaterials Ingredients)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $ingredients = One ($recipe.Methods | Where-Object Name -eq CreateRequiredItemQuickLookups)
    $il = $ingredients.Body.GetILProcessor()
    $first = $ingredients.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Prepare Ingredients)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Pop))
    $groups = (One ($ingredients.Body.Instructions | Where-Object { $_.Operand.Name -eq 'acceptedGroups' })).Previous
    $output = One ($ingredients.Body.Instructions | Where-Object Offset -eq 0xc0)
    $field = One ($ingredients.Body.Instructions | Where-Object Offset -eq 0x49)
    $il.InsertBefore($groups, $il.Create([OpCodes]::Ldloc_0))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Call, (Hook Ready Ingredients)))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Brfalse_S, $groups))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Ldloca_S, $ingredients.Body.Variables[5]))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Ldloc_0))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Ldloc_2))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Call, (Hook Resolve Ingredients)))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Stfld, $field.Operand))
    $il.InsertBefore($groups, $il.Create([OpCodes]::Br, $output))
    # Skip empty ModItem frames on RecipeItems' private stream. Keep the live
    # global enumerators, including each receive's original IOException handler.
    $itemIO = $engine.GetType('Terraria.ModLoader.IO.ItemIO')
    foreach ($direction in 'Send','Receive') {
        $payload = One ($itemIO.Methods | Where-Object Name -eq "${direction}ModData")
        $il = $payload.Body.GetILProcessor()
        $ops = $payload.Body.Instructions
        $start = One ($ops | Where-Object Offset -eq 0x1b)
        $globals = One ($ops | Where-Object { $_.Operand.Name -eq "HookNet$direction" })
        $branch = $start.Previous.Previous
        if ($branch.OpCode.Code -ne 'Brfalse_S' -or $branch.Operand -ne $start -or $start.Previous.OpCode.Code -ne 'Ret') {
            throw 'Unexpected item payload guard'
        }
        $guard = $il.Create([OpCodes]::Ldarg_0)
        $branch.Operand = $guard
        $check = if ($direction -eq 'Send') { Hook SkipWrite RecipeItems } else { Hook SkipRead RecipeItems }
        $il.InsertBefore($start, $guard)
        $il.InsertBefore($start, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($start, $il.Create([OpCodes]::Call, $check))
        $il.InsertBefore($start, $il.Create([OpCodes]::Brtrue, $globals))

        $store = One ($ops | Where-Object { $_.OpCode.Code -eq 'Stfld' -and $_.Operand.Name -eq 'g' })
        $entry = $store.Next
        $invoke = $entry.Next.Next.Next.Next
        $first = $il.Create([OpCodes]::Ldarg_0)
        if ($entry.OpCode.Code -ne 'Ldarg_1' -or $entry.Next.Next.OpCode.Code -ne 'Ldftn' -or $invoke.Operand.Name -notin 'SafeWrite','SafeRead') {
            throw 'Unexpected global item payload layout'
        }
        if ($direction -eq 'Receive') {
            $handler = One ($payload.Body.ExceptionHandlers | Where-Object TryStart -eq $entry)
            $handler.TryStart = $first
            $check = Hook ReadGlobal RecipeItems
        } else { $check = Hook WriteGlobal RecipeItems }
        $il.InsertBefore($entry, $first)
        $closure = if ($direction -eq 'Receive') { $il.Create([OpCodes]::Ldloc, $payload.Body.Variables[5]) } else { $il.Create([OpCodes]::Ldloc_3) }
        $il.InsertBefore($entry, $closure)
        $il.InsertBefore($entry, $il.Create([OpCodes]::Ldfld, $store.Operand))
        $il.InsertBefore($entry, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($entry, $il.Create([OpCodes]::Call, $check))
        $il.InsertBefore($entry, $il.Create([OpCodes]::Brtrue, $invoke.Next))

        # The two-field display class has an empty ctor and both fields are
        # overwritten before use. Share it only while no delegate escapes, and
        # keep the original ctor path on normal streams and for late hooks.
        $loop = One ($ops | Where-Object { $_.OpCode.Code -in 'Brtrue','Brtrue_S' -and $_.Operand.OpCode.Code -eq 'Newobj' })
        $alloc = $loop.Operand
        $frame = $alloc.Operand.DeclaringType
        if (!$payload.Body.InitLocals -or $frame.Fields.Count -ne 2 -or $frame -ne $store.Operand.DeclaringType -or
            $alloc.Operand.Body.CodeSize -ne 7 -or $alloc.Operand.Body.Instructions[1].Operand.FullName -ne 'System.Void System.Object::.ctor()') {
            throw 'Unexpected item global closure'
        }
        $scratchFrame = [VariableDefinition]::new($frame)
        $payload.Body.Variables.Add($scratchFrame)
        $reuse = $il.Create([OpCodes]::Ldloc, $scratchFrame)
        $loop.OpCode = [OpCodes]::Brtrue
        $loop.Operand = $il.Create([OpCodes]::Ldarg_1)
        $il.InsertBefore($alloc, $loop.Operand)
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Call, (Hook "Share${direction}Frame" RecipeItems)))
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Brfalse_S, $alloc))
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Ldloc, $scratchFrame))
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Brtrue_S, $reuse))
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Newobj, $alloc.Operand))
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Stloc, $scratchFrame))
        $il.InsertBefore($alloc, $reuse)
        $il.InsertBefore($alloc, $il.Create([OpCodes]::Br_S, $alloc.Next))
        $il.InsertBefore($entry, $il.Create([OpCodes]::Ldnull))
        $il.InsertBefore($entry, $il.Create([OpCodes]::Stloc, $scratchFrame))
    }
    $materials = One ($recipe.Methods | Where-Object Name -eq UpdateMaterialFieldForAllRecipes)
    $sampleFix = One ($engine.GetType('Terraria.ID.ContentSamples').Methods | Where-Object Name -eq FixItemsAfterRecipesAreAdded)
    foreach ($method in $materials, $sampleFix) {
        foreach ($refresh in ($method.Body.Instructions | Where-Object { $_.Operand -like '*Terraria.Item::Refresh(System.Boolean)' })) {
            $refresh.OpCode = [OpCodes]::Call
            $refresh.Operand = Hook Refresh RecipeItems
        }
    }
    $crafted = One ($recipe.Methods | Where-Object Name -eq UpdateWhichItemsAreCrafted)
    $index = One ($crafted.Body.Instructions | Where-Object { $_.Operand.Name -eq 'CraftingRecipeIndices' })
    $il = $crafted.Body.GetILProcessor()
    $first = $crafted.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Active FixedPack)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Build RecipePlan)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Stsfld, $index.Operand))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $convert = One ($crafted.Body.Instructions | Where-Object { $_.Operand.Name -eq '<UpdateWhichItemsAreCrafted>b__65_0' })
    $convert = $convert.Previous.Previous.Previous.Previous.Previous
    if ($convert.OpCode.Code -ne 'Ldsfld') { throw 'Unexpected recipe index projection' }
    $convert.OpCode = [OpCodes]::Call
    $convert.Operand = Hook RecipeIndex Loading
    for ($op = $convert.Next; $op -ne $index; $op = $op.Next) {
        $op.OpCode = [OpCodes]::Nop
        $op.Operand = $null
    }

    $content = $engine.GetType('Terraria.ModLoader.ModContent')
    # Stock accumulates transfer progress but returns false. Return the aggregate
    # so dependent uploads can run within the existing 15 ms loading budget.
    $transfer = One ($content.Methods | Where-Object Name -eq DoTransferCompletedAssets)
    $progress = One ($transfer.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Or' })
    $finishTransfer = $transfer.Body.Instructions[-2]
    if ($progress.Next.OpCode.Code -ne 'Stloc_0' -or $finishTransfer.OpCode.Code -ne 'Ldc_I4_0') {
        throw 'Unexpected asset transfer layout'
    }
    $finishTransfer.OpCode = [OpCodes]::Ldloc_0
    $pump = One ($content.Methods | Where-Object Name -eq TransferCompletedAssets)
    $spin = One ($pump.Body.Instructions | Where-Object { $_.Operand -like '*SpinWait::SpinUntil(*' })
    $spin.Previous.OpCode = [OpCodes]::Ldloc_0
    $spin.Operand = Hook WaitForUpload AssetPrediction
    $callback = One ($content.Methods | Where-Object Name -eq LoadModContent)
    $invoke = One ($callback.Body.Instructions | Where-Object { $_.Operand -like '*System.Action*<Terraria.ModLoader.Mod>::Invoke*' })
    $invoke.OpCode = [OpCodes]::Call
    $invoke.Operand = Hook Callback LoadProfile
    $load = One ($content.Methods | Where-Object Name -eq Load)
    $prepare = One ($content.NestedTypes.Methods | Where-Object Name -eq '<Load>b__45_0')
    $prepared = One ($prepare.Body.Instructions | Where-Object { $_.Operand.Name -eq 'PrepareAssets' })
    $il = $prepare.Body.GetILProcessor()
    $first = $prepare.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Registering)))
    $il.InsertAfter($prepared, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertAfter($prepared.Next, $il.Create([OpCodes]::Call, (Hook Predict StartupCache)))
    $il = $load.Body.GetILProcessor()
    $il.InsertBefore($load.Body.Instructions[0], $il.Create([OpCodes]::Call, (Hook CheckLoaded FixedPack)))
    $il.InsertBefore($load.Body.Instructions[0], $il.Create([OpCodes]::Call, (Hook Begin Replay)))
    $beforeSamples = One ($load.Body.Instructions | Where-Object { $_.Operand -like '*ContentSamples::Initialize()' })
    $il.InsertBefore($beforeSamples, $il.Create([OpCodes]::Call, (Hook Begin ItemTemplates)))
    # After all mod callbacks and mandatory transfers, the graphics thread can
    # prepare optional world assets while the loader finalizes recipes.
    $post = One ($load.Body.Instructions | Where-Object { $_.Operand -like '*MemoryTracking::Finish()*' })
    $il.InsertAfter($post, $il.Create([OpCodes]::Call, (Hook BeginGraphics WorldEntry)))
    foreach ($entry in @('Terraria.Main:StartClientGameplay','Terraria.Netplay:StartTcpClient','Terraria.WorldGen:playWorld','Terraria.ModLoader.PlayerLoader:OnEnterWorld')) {
        $typeName, $methodName = $entry.Split(':')
        $method = One ($engine.GetType($typeName).Methods | Where-Object Name -eq $methodName)
        $ilEntry = $method.Body.GetILProcessor()
        $ilEntry.InsertBefore($method.Body.Instructions[0], $ilEntry.Create([OpCodes]::Call, (Hook RequireGraphics WorldEntry)))
    }
    # The final ret is a leave target. Replace it so every successful load seals the cache.
    $ret = One ($load.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ret' })
    $ret.OpCode = [OpCodes]::Call
    $ret.Operand = Hook Finish StartupCache
    $load.Body.GetILProcessor().Emit([OpCodes]::Ret)
    # Install before content registration, dispose after all mod unload callbacks.
    foreach ($phase in @{Install=$load; Uninstall=(One ($content.Methods | Where-Object Name -eq Unload))}.GetEnumerator()) {
        $il = $phase.Value.Body.GetILProcessor()
        $il.InsertBefore($phase.Value.Body.Instructions[0], $il.Create([OpCodes]::Call, (Hook $phase.Key HookLoading)))
    }
    $il = $load.Body.GetILProcessor()
    $resize = One ($load.Body.Instructions | Where-Object { $_.Operand -like '*ModContent::ResizeArrays(*' })
    $il.InsertAfter($resize, $il.Create([OpCodes]::Ldc_I4_0))
    $il.InsertAfter($resize.Next, $il.Create([OpCodes]::Call, (Hook QueueEffects Loading)))
    $samples = One ($load.Body.Instructions | Where-Object { $_.Operand -like '*ContentSamples::Initialize()' })
    $il.InsertBefore($samples, $il.Create([OpCodes]::Call, (Hook ReserveSamples Loading)))
    $wait = One ($load.Body.Instructions | Where-Object { $_.Operand -like '*TaskAwaiter::GetResult()*' })
    $il.InsertBefore($wait.Previous, $il.Create([OpCodes]::Call, (Hook RegistrationDone)))
    $il.InsertBefore($wait.Previous, $il.Create([OpCodes]::Call, (Hook RegistrationComplete HookPreparation)))
    $il.InsertBefore($wait.Previous, $il.Create([OpCodes]::Ldc_I4_1))
    $il.InsertBefore($wait.Previous, $il.Create([OpCodes]::Call, (Hook QueueEffects Loading)))
    Mark $load $wait.Previous 'Content registration complete; waiting for JIT'
    Mark $load $wait.Next 'JIT wait complete'
    $program = $engine.GetType('Terraria.Program')
    $force = One ($program.Methods | Where-Object Name -eq ForceLoadThread)
    # Count unique engine targets as we collect them instead of scanning all types twice.
    $preload = One ($program.Methods | Where-Object { $_.Name -eq 'ForceLoadAssembly' -and $_.Parameters[0].ParameterType.Name -eq 'Assembly' })
    $count = One ($preload.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stsfld' -and $_.Operand.Name -eq 'ThingsToLoad' })
    $field = $count.Operand
    $start = One ($preload.Body.Instructions | Where-Object { $_.Operand -like '*Assembly::GetTypes()*' })
    for ($op = $start.Next; $op -ne $count.Next; $op = $op.Next) {
        $op.OpCode = [OpCodes]::Nop
        $op.Operand = $null
    }
    $jitEngine = One ($program.Methods | Where-Object { $_.Name -eq 'ForceJITOnAssembly' })
    $collect = One ($jitEngine.Body.Instructions | Where-Object { $_.Operand -like '*Program::CollectMethodsToJIT*' })
    $il = $jitEngine.Body.GetILProcessor()
    $il.InsertBefore($collect, $il.Create([OpCodes]::Ldsflda, $field))
    $collect.Operand = Hook EngineMethods
    Mark $force $force.Body.Instructions[0] 'Base engine preload started'
    Mark $force $force.Body.Instructions[-1] 'Base engine preload complete'
    $ready = One ($splash.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stsfld' -and $_.Operand.Name -eq '_isAsyncLoadComplete' })
    # Time the transition once, not each frame in the fade-out.
    $finish = One ($splash.Body.Instructions | Where-Object { $_.Operand -like '*Main::PostContentLoadInitialize*' -and $_.Offset -lt $ready.Offset + 256 })
    Mark $splash $finish.Next 'Quick splash initialization complete'

    $unload = One ($manager.Methods | Where-Object Name -eq Unload)
    $release = One ($unload.Body.Instructions | Where-Object { $_.Operand -like '*AssemblyLoadContext::Unload()' })
    $release.OpCode = [OpCodes]::Call
    $release.Operand = Hook Unload FixedPack
    $limit = One ($unload.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldc_I4_S' -and $_.Operand -eq 10 })
    $limit.OpCode = [OpCodes]::Ldsfld
    $limit.Operand = One ($manager.Fields | Where-Object Name -eq oldLoadContexts)
    $il = $unload.Body.GetILProcessor()
    $il.InsertBefore($unload.Body.Instructions[0], $il.Create([OpCodes]::Call, (Hook Clear Loading)))
    $il.InsertAfter($limit, $il.Create([OpCodes]::Call, (Hook CollectionLimit)))

    $organizer = $engine.GetType('Terraria.ModLoader.Core.ModOrganizer')
    $tryRead = One ($organizer.Methods | Where-Object Name -eq TryReadLocalMod)
    $create = One ($tryRead.Body.Instructions | Where-Object { $_.Operand -like '*TmodFile::.ctor*' })
    if ($create.Previous.OpCode.Code -ne 'Ldnull' -or $create.Previous.Previous.OpCode.Code -ne 'Ldnull') { throw 'Unexpected archive constructor' }
    $create.Previous.OpCode = [OpCodes]::Nop
    $create.Previous.Previous.OpCode = [OpCodes]::Nop
    $create.OpCode = [OpCodes]::Call
    $create.Operand = Hook Archive Startup
    # Consume headers as they become ready. EndChecks joins outstanding work
    # after mod selection; FindMods need not wait for unrelated local archives.

    # Scope reuse to a single call to the startup notification chain, never to a join.
    $menu = One ($main.Methods | Where-Object Name -eq DrawMenu)
    $chain = One ($menu.Body.Instructions | Where-Object { $_.Operand -like '*Interface::ModLoaderMenus(*' })
    $il = $menu.Body.GetILProcessor()
    $il.InsertBefore($chain, $il.Create([OpCodes]::Call, (Hook BeginMenu Startup)))
    $il.InsertAfter($chain, $il.Create([OpCodes]::Call, (Hook EndMenu Startup)))
    # QueryItemsSynchronously retains the original result parsing and finally
    # block. Only substitute the wait if a matching live page was delivered.
    $query = $engine.GetType('Terraria.Social.Steam.WorkshopHelper/QueryHelper/AQueryInstance')
    $pages = One ($query.Methods | Where-Object Name -eq QueryItemsSynchronously)
    $waitPage = One ($pages.Body.Instructions | Where-Object { $_.Operand.Name -eq 'WaitForQueryResult' })
    $beginPage = One ($pages.Body.Instructions | Where-Object Offset -eq 0x89)
    $il = $pages.Body.GetILProcessor()
    $next = $beginPage.Next
    $fallback = $il.Create([OpCodes]::Ldarg_0)
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldfld, (One ($query.Fields | Where-Object Name -eq queryParameters))))
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc_2))
    $il.InsertBefore($next, $il.Create([OpCodes]::Call, (Hook TryReceive WorkshopPages)))
    $il.InsertBefore($next, $il.Create([OpCodes]::Brfalse_S, $fallback))
    $il.InsertBefore($next, $il.Create([OpCodes]::Br, $waitPage.Next))
    $il.InsertBefore($next, $fallback)
    $workshop = One ($organizer.Methods | Where-Object Name -eq FindWorkshopMods)
    $il = $workshop.Body.GetILProcessor()
    $first = $workshop.Body.Instructions[0]
    $miss = $il.Create([OpCodes]::Pop)
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook Snapshot Startup)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Dup))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $miss))
    $il.InsertBefore($first, $il.Create([OpCodes]::Castclass, $workshop.ReturnType))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    $il.InsertBefore($first, $miss)
    $ret = $workshop.Body.Instructions[-1]
    $il.InsertBefore($ret, $il.Create([OpCodes]::Dup))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Call, (Hook Remember Startup)))
    $changed = One ($organizer.Methods | Where-Object Name -eq LocalModsChanged)
    $il = $changed.Body.GetILProcessor()
    $il.InsertBefore($changed.Body.Instructions[0], $il.Create([OpCodes]::Call, (Hook EndMenu Startup)))
    $find = One ($organizer.Methods | Where-Object Name -eq FindAllMods)
    foreach ($files in ($find.Body.Instructions | Where-Object { $_.Operand -like '*Directory::GetFiles*' })) {
        if ($files.Next.Operand.Name -ne 'ReadModFiles') { throw 'Unexpected discovery consumer' }
        $files.Operand = Hook Discover Loading
    }
    # Scope the exact local manifest to Load. Keep FindMods' normal version
    # selection and SelectAndSortMods' trust, hash and dependency checks.
    $selectFiles = One ($run.Body.Instructions | Where-Object { $_.Operand.Name -eq 'FindMods' })
    $il = $run.Body.GetILProcessor()
    $il.InsertBefore($selectFiles, $il.Create([OpCodes]::Call, (Hook BeginSelection Startup)))
    $il = $find.Body.GetILProcessor()
    $normal = One ($find.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stloc_0' })
    $normal = $normal.Next
    $paths = [VariableDefinition]::new([ArrayType]::new($engine.TypeSystem.String))
    $find.Body.Variables.Add($paths)
    $readLocal = One ($find.Body.Instructions | Where-Object { $_.Operand.Name -eq 'ReadModFiles' -and $_.Previous.Previous.OpCode.Code -eq 'Ldc_I4_0' })
    $publish = One ($find.Body.Instructions | Where-Object { $_.Operand.Name -eq 'set_AllFoundMods' })
    $empty = $normal.Previous.Previous
    $enabled = One ($loader.Methods | Where-Object Name -eq get_EnabledMods)
    $activePack = One ($organizer.Fields | Where-Object Name -eq ModPackActive)
    $cliPack = One ($organizer.Fields | Where-Object Name -eq commandLineModPack)
    $il.InsertBefore($normal, $il.Create([OpCodes]::Call, $enabled))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldsfld, $activePack))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldsfld, $cliPack))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Call, (Hook SelectedPaths Startup)))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Stloc, $paths))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldloc, $paths))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Brfalse, $normal))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldloc_0))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldc_I4_0))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldloc, $paths))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Call, $readLocal.Operand))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Callvirt, $readLocal.Next.Operand))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldloc_0))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Callvirt, $publish.Previous.Previous.Operand))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldlen))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldloc, $paths))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Ldlen))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Bne_Un, $empty))
    $il.InsertBefore($normal, $il.Create([OpCodes]::Br, $publish.Previous.Previous.Previous))
    # A complete fixed pack has no Workshop dependencies. Leave Steam checks
    # and the notification history intact for ordinary launches and browsing.
    $notices = $chain.Operand.Resolve()
    $il = $notices.Body.GetILProcessor()
    $start = One ($notices.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldsfld' -and $_.Operand.Name -eq 'SeenNewUpdatedModsInfo' })
    $done = One ($notices.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldsfld' -and $_.Operand.Name -eq 'DownloadedDependenciesOnStartup' })
    if ($done.Next.OpCode.Code -notin 'Brtrue','Brtrue_S') { throw 'Changed Workshop notification sequence' }
    $next = $start.Next
    $originalFlag = $il.Create([OpCodes]::Ldsfld, $start.Operand)
    $start.OpCode = [OpCodes]::Call
    $start.Operand = $enabled
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldsfld, $activePack))
    $il.InsertBefore($next, $il.Create([OpCodes]::Ldsfld, $cliPack))
    $il.InsertBefore($next, $il.Create([OpCodes]::Call, (Hook CheckLocalPack Startup)))
    $il.InsertBefore($next, $il.Create([OpCodes]::Brtrue, $done.Next.Operand))
    $il.InsertBefore($next, $originalFlag)
    $saveWorkshop = One ($organizer.Methods | Where-Object Name -eq SaveLastLaunchedMods)
    $il = $saveWorkshop.Body.GetILProcessor()
    $first = $saveWorkshop.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook LocalStartup Startup)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    # Redirect only mod settings and enabled.json. Keep world/player paths unchanged.
    foreach ($method in ($organizer.Methods | Where-Object Name -in 'LoadEnabledMods','SaveEnabledMods')) {
        $filename = One ($method.Body.Instructions | Where-Object { $_.Operand -eq 'enabled.json' })
        $il = $method.Body.GetILProcessor()
        $il.InsertAfter($filename.Next, $il.Create([OpCodes]::Call, (Hook EnabledPath ServerProfiles)))
    }
    $configs = $engine.GetType('Terraria.ModLoader.Config.ConfigManager')
    $init = One ($configs.Methods | Where-Object Name -eq '.cctor')
    $il = $init.Body.GetILProcessor()
    foreach ($path in 'ModConfigPath','ServerModConfigPath') {
        $store = One ($init.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Stsfld' -and $_.Operand.Name -eq $path })
        $il.InsertBefore($store, $il.Create([OpCodes]::Call, (Hook ($path.Replace('ModConfig','Config')) ServerProfiles)))
    }
    $net = $engine.GetType('Terraria.ModLoader.ModNet')
    # Keep all server comparison code. Stop before showing an action that would
    # enable/disable or download mods into a process that cannot reload them.
    $sync = One ($net.Methods | Where-Object { $_.Name -eq 'SyncClientMods' -and $_.Parameters.Count -eq 2 })
    $reload = One ($sync.Body.Instructions | Where-Object { $_.Operand.Name -eq 'NetReloadKeepAliveTimer' })
    $il = $sync.Body.GetILProcessor()
    $il.InsertBefore($reload, $il.Create([OpCodes]::Ldc_I4_1))
    $il.InsertBefore($reload, $il.Create([OpCodes]::Call, (Hook RequireRestart FixedPack)))
    $il.InsertBefore($reload, $il.Create([OpCodes]::Brfalse_S, $reload))
    $il.InsertBefore($reload, $il.Create([OpCodes]::Ldc_I4_0))
    $il.InsertBefore($reload, $il.Create([OpCodes]::Ret))
    $configLoad = One ($configs.Methods | Where-Object Name -eq Load)
    $first = $configLoad.Body.Instructions[0]
    $il = $configLoad.Body.GetILProcessor()
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldsfld, (One ($net.Fields | Where-Object Name -eq NetReloadActive))))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook LoadConfig ServerProfiles)))
    $compact = One ($configLoad.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldsfld' -and $_.Operand.Name -eq 'serializerSettingsCompact' })
    $fallback = $il.Create([OpCodes]::Pop)
    $il.InsertBefore($first, $il.Create([OpCodes]::Dup))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $fallback))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Br, $compact))
    $il.InsertBefore($first, $fallback)

    # Only change the normal startup preference. A live server always wins.
    $prefer = One ($net.Methods | Where-Object Name -eq ServerRequiresDifferentVersion)
    $inactive = One ($prefer.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ldc_I4_0' })
    $inactive.OpCode = [OpCodes]::Ldarg_0
    $il = $prefer.Body.GetILProcessor()
    $il.InsertAfter($inactive, $il.Create([OpCodes]::Ldfld, (One ($engine.GetType('Terraria.ModLoader.Core.LocalMod').Fields | Where-Object Name -eq modFile))))
    $il.InsertAfter($inactive.Next, $il.Create([OpCodes]::Call, (Hook PreferOtherVersion ServerProfiles)))
    $enter = One ($engine.GetType('Terraria.ModLoader.PlayerLoader').Methods | Where-Object Name -eq OnEnterWorld)
    $ret = One ($enter.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ret' })
    $il = $enter.Body.GetILProcessor()
    $il.InsertBefore($ret, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Call, (Hook EnterWorld ServerProfiles)))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Call, (Hook EnterWorld Presentation)))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($ret, $il.Create([OpCodes]::Call, (Hook Enter WorldEntry)))
    $npcDefaults = One ($engine.GetType('Terraria.ModLoader.NPCLoader').Methods | Where-Object Name -eq SetDefaults)
    $il = $npcDefaults.Body.GetILProcessor()
    foreach ($exit in @($npcDefaults.Body.Instructions | Where-Object { $_.OpCode.Code -eq 'Ret' })) {
        $exit.OpCode = [OpCodes]::Ldarg_0
        $il.InsertAfter($exit, $il.Create([OpCodes]::Call, (Hook PredictBoss Presentation)))
        $il.InsertAfter($exit.Next, $il.Create([OpCodes]::Ret))
    }
    $standard = One ($engine.GetType('Terraria.ModLoader.ILoadable/AutoloadImpl').Methods | Where-Object Name -eq Autoload)
    $first = $standard.Body.Instructions[0]
    $il = $standard.Body.GetILProcessor()
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook TryRegister Registrar)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))

    TimeCalls $standard @('Invoke') -AuditOnly -ReceiverArg 1 -Label 'Constructor.Reflection'
    foreach ($phase in ($content.NestedTypes.Methods | Where-Object Name -like '<Load>b__45_*')) {
        TimeCalls $phase @('AutoloadConfig','PrepareAssets','Autoload','Load','OnModLoad','SetupContent','PostSetupContent','TransferAllAssets') -ReceiverArg ([int]$phase.HasThis)
    }
    TimeCalls $autoload @('Autoload','Ordered','ForEachAndAggregateExceptions','AutoloadGores','AutoloadClouds','AutoloadMusic','AutoloadBackgrounds')
    TimeCalls (One ($mod.Methods | Where-Object { $_.Name -eq 'AddContent' -and $_.Parameters.Count -eq 1 })) @('IsLoadingEnabled','Load','Add','Register') -ReceiverArg 1
    $loadType = One ($engine.GetType('Terraria.ModLoader.ModType').Methods | Where-Object Name -like '*ILoadable.Load')
    TimeCalls $loadType @('Load','Register') -Instance
    TimeCalls $loadType @('ValidateType','InitTemplateInstance') -AuditOnly -ReceiverArg 0
    $setupEach = One ($mod.NestedTypes.Methods | Where-Object Name -like '<SetupContent>b__*')
    TimeCalls $setupEach @('SetupContent') -AuditOnly -ReceiverArg ([int]$setupEach.HasThis)
    foreach ($name in 'OnModLoad','PostSetupContent','AddRecipes','PostAddRecipes','PostSetupRecipes','AddRecipeGroups') {
        TimeCalls (One ($systems.Methods | Where-Object Name -eq $name)) @($name) -Instance
    }
    $onLoad = One ($systems.Methods | Where-Object Name -eq OnModLoad)
    $call = One ($onLoad.Body.Instructions | Where-Object { $_.Operand.Name -eq 'OnModLoad' })
    $call.OpCode = [OpCodes]::Call
    $call.Operand = Hook LoadSystem Presentation
    $postSetup = One ($systems.Methods | Where-Object Name -eq PostSetupContent)
    $call = One ($postSetup.Body.Instructions | Where-Object { $_.Operand.Name -eq 'PostSetupContent' -and $_.Operand.DeclaringType.Name -eq 'ModSystem' })
    $call.OpCode = [OpCodes]::Call
    $call.Operand = Hook PostSetup Presentation
    $recipeSetup = One ($load.Body.Instructions | Where-Object { $_.Operand.Name -eq 'SetupRecipes' })
    $il = $load.Body.GetILProcessor()
    $il.InsertBefore($recipeSetup, $il.Create([OpCodes]::Call, (Hook Begin RecipeItems)))
    $il.InsertAfter($recipeSetup, $il.Create([OpCodes]::Call, (Hook Finish RecipeItems)))
    $setupRecipes = One ($content.Methods | Where-Object Name -eq SetupRecipes)
    TimeCalls $setupRecipes @('SetupRecipes','PostSetupRecipes','AddRecipeGroups')
    Add-Type -Path "$PSScriptRoot\VanillaRecipes.cs" -ReferencedAssemblies $cecil,'System.Collections.dll','System.Linq.dll','System.Console.dll','netstandard.dll'
    [VanillaRecipes]::Emit((One ($recipe.Methods | Where-Object Name -eq SetupRecipes)), $setupRecipes, (Hook UseVanillaDeclarations RecipePlan))
    TimeCalls $resize.Operand.Resolve() @('ResizeArrays','ResizeAndFillArrays')
    TimeCalls $load @('ResizeArrays','Initialize','ReloadLanguage','SetupRecipes','SetupBestiary','LoadModContent','FinishSetup','Finish','RebuildItemCreativeSortingIDsAfterRecipesAreSetUp','SetupWhiteLists')
    TimeCalls (One ($main.Methods | Where-Object Name -eq Initialize)) @('Initialize','Initialize_AlmostEverything','ClientInitialize')
    TimeCalls $graphics @('CreateResourcePackList','LoadEarlyContent','PrepareAssets')
    TimeCalls $splash @('PostContentLoadInitialize','Initialize_AlmostEverything')
    Mark $graphics $graphics.Body.Instructions[0] 'Graphics content initialization started'
    Mark $graphics $graphics.Body.Instructions[-1] 'Graphics content initialization returned'
    # Keep the stock registration, side checks, lookup collision handling and hooks.
    $lookup = One ($engine.GetType('Terraria.ModLoader.ModTypeLookup`1').Methods | Where-Object Name -eq Register)
    $legacy = One ($lookup.Body.Instructions | Where-Object { $_.Operand.Name -eq 'GetLegacyNamesOfType' })
    if ($legacy.Next.Operand.Name -ne 'ToArray') { throw 'Unexpected legacy name enumeration' }
    $legacy.Operand = Hook Legacy PackPrograms
    $legacy.Next.OpCode = [OpCodes]::Nop
    $legacy.Next.Operand = $null
    TimeCalls $lookup @('RegisterWithName','Legacy')
    # Lower only the pinned string operations, below virtual dispatch. Leave
    # AutoStaticDefaults, live entity IDs, HasAsset and both requests in tML.
    foreach ($type in 'ModItem','ModProjectile','ModNPC','ModTexturedType') {
        $getter = One ($engine.GetType("Terraria.ModLoader.$type").Methods | Where-Object Name -eq get_Texture)
        $ops = $getter.Body.Instructions
        if ($ops.Count -ne 11 -or $ops[2].Operand.Name -ne 'get_Namespace' -or $ops[3].Operand -ne '.' -or
            $ops[5].Operand.Name -ne 'get_Name' -or $ops[6].Operand.Name -ne 'Concat' -or $ops[7].Operand -ne 46 -or
            $ops[8].Operand -ne 47 -or $ops[9].Operand.Name -ne 'Replace') { throw "Unexpected $type.Texture" }
        foreach ($i in 3,7,8,9) { $ops[$i].OpCode = [OpCodes]::Nop; $ops[$i].Operand = $null }
        $ops[6].Operand = Hook TexturePath ContentDatabase
    }
    foreach ($variant in @('ModItem','AutoStaticDefaults','_Flame'), @('ModTile','get_HighlightTexture','_Highlight')) {
        $method = One ($engine.GetType("Terraria.ModLoader.$($variant[0])").Methods | Where-Object { $_.Name -eq $variant[1] })
        $concat = One ($method.Body.Instructions | Where-Object { $_.Operand.Name -eq 'Concat' -and $_.Previous.Operand -eq $variant[2] })
        $concat.Operand = Hook TextureVariant ContentDatabase
    }
    $split = One ($content.Methods | Where-Object Name -eq SplitName)
    $il = $split.Body.GetILProcessor()
    $first = $split.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_1))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_2))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldsfld, (One ($content.Fields | Where-Object Name -eq nameSplitters))))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook SplitTexture ContentDatabase)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse_S, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
    foreach ($type in 'ModItem','ModProjectile','ModNPC','ModBuff','ModTile','ModWall') {
        $setup = One ($engine.GetType("Terraria.ModLoader.$type").Methods | Where-Object Name -eq SetupContent)
        $static = One ($setup.Body.Instructions | Where-Object { $_.Operand.Name -eq 'SetStaticDefaults' })
        $static.OpCode = [OpCodes]::Call
        $static.Operand = Hook StaticDefaults PackPrograms
        TimeCalls $setup @('StaticDefaults') -AuditOnly -ReceiverArg 0 -Label 'ModType.SetStaticDefaults'
    }
    $checkItem = One ($engine.GetType('Terraria.Player').Methods | Where-Object Name -eq ItemCheck)
    $il = $checkItem.Body.GetILProcessor()
    $first = $checkItem.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (Hook PlayerUpdate ResourcePlan)))
    $biomes = One ($engine.GetType('Terraria.ModLoader.BiomeLoader').Methods | Where-Object Name -eq UpdateBiomes)
    $enterBiome = One ($biomes.Body.Instructions | Where-Object { $_.Operand.Name -eq 'OnEnter' })
    $enterBiome.OpCode = [OpCodes]::Call
    $enterBiome.Operand = Hook Biome ResourcePlan
    # Finalize after every engine edit and before Crossgen2. These are the
    # expensive originals from the Fargo pack, not replacements for their hooks.
    # A private nested type keeps the copies out of mods' method enumeration.
    function HookBody($method, $name) {
        $owner = $method.DeclaringType
        if (!$method.HasBody -or $method.HasGenericParameters -or $owner.HasGenericParameters -or $owner.IsValueType) { throw "Unsupported trampoline: $method" }
        $type = $owner.NestedTypes | Where-Object Name -eq '<Flashpoint>'
        if (!$type) {
            $type = [TypeDefinition]::new('', '<Flashpoint>', [Mono.Cecil.TypeAttributes]'NestedPrivate, Abstract, Sealed, BeforeFieldInit', $engine.TypeSystem.Object)
            $owner.NestedTypes.Add($type)
        }
        $copy = [MethodDefinition]::new($name, [Mono.Cecil.MethodAttributes]'Private, Static, HideBySig', $method.ReturnType)
        $copy.NoInlining = $true
        $type.Methods.Add($copy)
        if ($method.HasThis) { $copy.Parameters.Add([ParameterDefinition]::new($owner)) }
        foreach ($p in $method.Parameters) { $copy.Parameters.Add([ParameterDefinition]::new($p.Name, [Mono.Cecil.ParameterAttributes]::None, $p.ParameterType)) }
        $copy
    }
    $originals = [ordered]@{
        NPC = 'VanillaAI_Inner','VanillaHitEffect','Collision_WaterCollision'
        Projectile = 'VanillaAI','AI_001','AI_026','AI_067_FreakingPirates','Damage','Update'
        Main = 'DrawNPCDirect_Inner','DrawNPCDirect','DrawMenu','DrawBackground','DrawInventory','DrawMap','OldDrawBackground','GUIChatDrawInner','DoDraw','AnimateTiles','MouseText_DrawItemTooltip_GetLinesInfo','UpdateAudio_DecideOnNewMusic'
        Player = 'Update','UpdateBuffs','ItemCheck_Shoot','PlayerFrame','TileInteractionsUse','ApplyEquipFunctional','ItemCheck_EmitUseVisuals','DashMovement','HorizontalMovement','UpdateBiomes'
        WorldGen = 'KillTile_GetItemDrops','MakeDungeon','PlaceTile','UpdateWorld_OvergroundTile','UpdateWorld_GrassGrowth'
        'DataStructures.PlayerDrawLayers' = 'DrawPlayer_09_Wings','DrawPlayer_21_Head'
        'GameContent.Drawing.TileDrawing' = 'GetTileDrawData','DrawSingleTile','DrawBasicTile'
        'GameContent.Liquid.LiquidRenderer' = 'InternalPrepareDraw'
        MessageBuffer = 'GetData'; Dust = 'UpdateDust'; IngameOptions = 'Draw'; Wiring = 'HitWireSingle'
        NetMessage = 'SendData'; Gore = 'Update'; Liquid = 'Update'; Recipe = 'PlayerMeetsTileRequirements'
    }
    foreach ($owner in $originals.Keys) {
        foreach ($name in $originals[$owner]) {
            $method = One ($engine.GetType("Terraria.$owner").Methods | Where-Object Name -eq $name)
            # The receiver occupies the same slot. Serialize the exact original
            # body twice; sharing only until Write also avoids a quadratic clone.
            $copy = HookBody $method $name
            $copy.Body = $method.Body
        }
    }

    # Isolated, branch-repaired variants for Calamity 7614607c. Build only
    # engine IL; Forge/runtime bind the mod identity, delegate and chain.
    Add-Type -Path "$steam\Libraries\monomod.ilhelpers\1.1.0\lib\net8.0\MonoMod.ILHelpers.dll", "$steam\Libraries\monomod.backports\1.1.2\lib\net8.0\MonoMod.Backports.dll", "$steam\$monoMod"
    function Variant($owner, $name, $offset, $code, $operand, $edit) {
        $method = One ($engine.GetType("Terraria.$owner").Methods | Where-Object { $_.Name -eq $name -and ($name -ne 'AddBuriedChest' -or $_.Parameters.Count -eq 7) })
        $copy = HookBody $method "Calamity_$name"
        $copy.Body = [MonoMod.Utils.Extensions]::Clone($method.Body, $copy)
        # Cecil indexes explicit parameters without 'this'. The static copy
        # has the receiver at slot zero, including for ldarg.s and starg.s.
        if ($method.HasThis) {
            for ($i = 0; $i -lt $method.Body.Instructions.Count; $i++) {
                $arg = $method.Body.Instructions[$i].Operand
                if ($arg -is [ParameterDefinition]) { $copy.Body.Instructions[$i].Operand = $copy.Parameters[$arg.Index + 1] }
            }
        }
        $anchor = One ($copy.Body.Instructions | Where-Object Offset -eq $offset)
        $actual = if ($anchor.Operand -is [MemberReference]) { $anchor.Operand.Name } elseif ($anchor.Operand -is [VariableDefinition]) { $anchor.Operand.Index } else { $anchor.Operand }
        if ($anchor.OpCode.Code -ne $code -or $actual -ne $operand) { throw "Unexpected $name edit at $offset" }
        $il = $copy.Body.GetILProcessor()
        & $edit
    }
    Variant NPC ScaleStats_ApplyExpertTweaks 163 Ldc_I4 1000 { $anchor.Operand = -1 }
    Variant WorldGen hardUpdateWorld 425 Ldc_I4 300 { $anchor.Operand = 150 }
    Variant WorldGen AttemptFossilShattering 8 Ldc_I4 404 { $anchor.Operand = 40000 }
    Variant GameContent.Events.Sandstorm HasSufficientWind 10 Ldc_R4 ([single]0.6) { $anchor.Operand = [single]0.2 }
    Variant WorldGen Chlorophyte 0 Ldc_I4_S 40 {
        $other = $anchor.Next.Next
        if ($other.OpCode -ne [OpCodes]::Ldc_I4 -or $other.Operand -ne 130) { throw 'Changed chlorophyte checks' }
        $anchor.Operand = [sbyte]60
        $other.Operand = 200
    }
    $disable = {
        $next = $anchor.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4_0))
        $il.InsertBefore($next, $il.Create([OpCodes]::And))
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant Player WingMovement 1934 Ldfld empressBrooch $disable
    Variant Player StatusFromNPC 0 Call get_expertMode $disable
    Variant Projectile StatusPlayer 141 Ldc_I4 961 $disable
    Variant WorldGen AddBuriedChest 4329 Ldloc_S 9 $disable
    Variant Player TileInteractionsUse 6218 Ldsfld downedPlantBoss {
        $next = $anchor.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4_1))
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant GameContent.UI.States.UIWorldCreation AddWorldSizeOptions 63 Ldstr UI.WorldDescriptionSizeSmall {
        $next = $anchor.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldstr, 'Mods.CalamityMod.UI.SmallWorldWarning'))
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant Projectile AI_015_Flails 583 Ldc_R4 ([single]23) {
        if ($anchor.Next.OpCode -ne [OpCodes]::Stloc_S -or $anchor.Next.Operand.Index -ne 6) { throw 'Changed flail speed assignment' }
        $next = $anchor.Next.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_R4, [single]21))
        $il.InsertBefore($next, $il.Create([OpCodes]::Stloc, $copy.Body.Variables[9]))
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    # Intermediate chain states. These callbacks still execute; the runtime
    # must match the complete resulting graph before selecting an image body.
    Variant Player UpdateBuffs 3825 Ldc_R4 ([single]0.1) {
        $life = One ($copy.Body.Instructions | Where-Object Offset -eq 4373)
        $damage = One ($copy.Body.Instructions | Where-Object Offset -eq 4628)
        $duration = One ($copy.Body.Instructions | Where-Object Offset -eq 11629)
        if ($life.OpCode -ne [OpCodes]::Ldc_I4_6 -or $damage.OpCode -ne [OpCodes]::Ldc_R4 -or $damage.Operand -ne [single]0.15 -or
            $duration.OpCode -ne [OpCodes]::Ldc_R4 -or $duration.Operand -ne [single]0.01) { throw 'Changed buff constants' }
        $anchor.Operand = [single]0.05
        $life.OpCode = [OpCodes]::Ldc_I4
        $life.Operand = 4
        $damage.Operand = [single]0.075
        $duration.Operand = [single]0
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant Main DrawInfoAccs 2232 Ldfld damage {
        $branch = $anchor.Next.Next
        if ($anchor.Next.OpCode -ne [OpCodes]::Ldc_I4_0 -or $branch.OpCode -ne [OpCodes]::Ble_S) { throw 'Changed radar filter' }
        $branch.OpCode = [OpCodes]::Nop
        $branch.Operand = $null
        $next = $branch.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
        $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant Main UpdateTime_StartNight 1238 Callvirt get_ConsumedLifeCrystals {
        if ($anchor.Next.OpCode -ne [OpCodes]::Ldc_I4_1) { throw 'Changed blood moon threshold' }
        $anchor.Next.OpCode = [OpCodes]::Ldc_I4
        $anchor.Next.Operand = 4
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant Player UpdateLifeRegen 693 Ldfld nebulaLevelLife {
        $fed = One ($copy.Body.Instructions | Where-Object Offset -eq 1697)
        if ($fed.OpCode -ne [OpCodes]::Ldfld -or $fed.Operand.Name -ne 'wellFed') { throw 'Changed regen condition' }
        $next = $anchor.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4_0))
        $next = $fed.Next
        $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4_1))
        $il.InsertBefore($next, $il.Create([OpCodes]::Or))
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    Variant Player UpdateManaRegen 398 Ldc_R4 ([single]0.8) {
        # The manipulator sets an unused operand on ldc.i4.6; its opcode stays intact.
        $flat = $anchor.Next.Next
        if ($flat.OpCode -ne [OpCodes]::Ldc_R4 -or $flat.Operand -ne [single]0.2) { throw 'Changed mana regen' }
        $anchor.Operand = [single]0.25
        $flat.Operand = [single]0.75
    }
    Variant Player Update_NPCCollision 268 Ldfld eocDash {
        if ($anchor.Next.OpCode -ne [OpCodes]::Ldc_I4_0) { throw 'Changed dash condition' }
        $anchor.Next.OpCode = [OpCodes]::Ldc_I4
        $anchor.Next.Operand = 4
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    # The engine contains only typed instructions. Process-specific MonoMod
    # reference cell values arrive as extra arguments, never as image constants.
    function CellVariant($owner, $name, $suffix, $sites, [bool]$resist = $false) {
        $method = One ($engine.GetType("Terraria.$owner").Methods | Where-Object Name -eq $name)
        $copy = HookBody $method "Cell_$suffix"
        $copy.Body = [MonoMod.Utils.Extensions]::Clone($method.Body, $copy)
        if ($method.HasThis) {
            for ($i = 0; $i -lt $method.Body.Instructions.Count; $i++) {
                $arg = $method.Body.Instructions[$i].Operand
                if ($arg -is [ParameterDefinition]) { $copy.Body.Instructions[$i].Operand = $copy.Parameters[$arg.Index + 1] }
            }
        }
        $il = $copy.Body.GetILProcessor()
        foreach ($site in $sites) {
            $anchor = One ($copy.Body.Instructions | Where-Object Offset -eq $site[0])
            if ($anchor.OpCode.Code -ne $site[1]) { throw "Changed native state $suffix at $($site[0])" }
            $next = if ($name -eq 'GrowLivingTree') { $anchor } else { $anchor.Next }
            foreach ($arg in $site[3]) { $il.InsertBefore($next, $il.Create([OpCodes].GetField($arg).GetValue($null))) }
            foreach ($local in $site[4]) { $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc, $copy.Body.Variables[$local])) }
            foreach ($n in 1,2) {
                $param = [ParameterDefinition]::new($engine.TypeSystem.Int32)
                $copy.Parameters.Add($param)
                $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg, $param))
            }
            $il.InsertBefore($next, $il.Create([OpCodes]::Call, (Hook $site[2] NativeCells)))
            $il.InsertBefore($next, $il.Create([OpCodes]::Nop))
            if ($site[2] -in 'Homing','Magma') { $il.InsertBefore($next, $il.Create([OpCodes]::And)) }
            if ($site[2] -eq 'Dash') { $il.InsertBefore($next, $il.Create([OpCodes]::Or)) }
            if ($name -eq 'GrowLivingTree') { $il.InsertBefore($next, $il.Create([OpCodes]::Starg, $copy.Parameters[0])) }
            if ($site[2] -eq 'JumpSpeed') {
                if ($next.OpCode.Code -ne 'Ldc_R4' -or $next.Operand -ne [single]5.01) { throw 'Changed Player jump' }
                $il.Remove($next)
            }
        }
        if ($suffix -eq 'DashMovement') {
            $offsets = @{}
            foreach ($op in $copy.Body.Instructions) { $offsets[$op.Offset] = $op }
            if ($offsets[1001].Operand -ne [single]150 -or $offsets[1268].OpCode.Code -ne 'Ldc_I4_4') { throw 'Changed solar dash' }
            $offsets[1001].Operand = [single]400
            $offsets[1268].OpCode = [OpCodes]::Ldc_I4
            $offsets[1268].Operand = 12
            foreach ($offset in 1413,2325,2587) {
                $op = $offsets[$offset]
                if ($op.OpCode.Code -ne 'Ldc_I4_S' -or $op.Operand -ne 20 -or $op.Next.Operand.Index -ne 22) { throw 'Changed dash cooldown' }
                $op.Operand = [sbyte]30
            }
        }
        if ($suffix -in 'Update','Update2','Update3','Update4') {
            $offsets = @{}
            foreach ($op in $copy.Body.Instructions) { $offsets[$op.Offset] = $op }
            foreach ($row in @(@(2078,45,20),@(2096,0.7,0.2),@(16759,1.75,1.25),@(17177,3.5,2.25),@(17213,2,1),@(17372,3.5,2.1),@(17444,3.5,2.1))) {
                $op = $offsets[$row[0]]
                if ($op.OpCode.Code -ne 'Ldc_R4' -or $op.Operand -ne [single]$row[1]) { throw 'Changed Player movement' }
                $op.Operand = [single]$row[2]
            }
            $next = $offsets[19536].Next
            $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4_0))
            $il.InsertBefore($next, $il.Create([OpCodes]::And))
            $next = $offsets[27990].Next
            $il.InsertBefore($next, $il.Create([OpCodes]::Ldarg_0))
            $il.InsertBefore($next, $il.Create([OpCodes]::Ldloc, $copy.Body.Variables[165]))
            $il.InsertBefore($next, $il.Create([OpCodes]::Call, (Hook Debuff NativeCells)))
            foreach ($pos in 29566,30980) { $il.InsertAfter($offsets[$pos], $il.Create([OpCodes]::Call, (Hook Splash NativeCells))) }
            if ($suffix -ne 'Update') {
                $resume = $offsets[1845]
                $read = $il.Create([OpCodes]::Call, (Hook Current PlayerLinks))
                # Subworld inserts after incoming labels. Only its own two
                # resume branches still target the original instruction.
                foreach ($op in $copy.Body.Instructions) {
                    if ([Object]::ReferenceEquals($op.Operand, $resume)) { $op.Operand = $read }
                }
                $il.InsertBefore($resume, $read)
                $il.InsertBefore($resume, $il.Create([OpCodes]::Brfalse, $resume))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Call, (Hook Current PlayerLinks)))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Call, (Hook Normal PlayerLinks)))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Brtrue, $resume))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Call, (Hook Current PlayerLinks)))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Ldarg_0))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Call, (Hook Gravity PlayerLinks)))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Stloc, $copy.Body.Variables[3]))
                $il.InsertBefore($resume, $il.Create([OpCodes]::Br, $offsets[2030]))
                if ($suffix -in 'Update3','Update4') {
                    $resume = $offsets[32466].Next
                    $il.InsertBefore($resume, $il.Create([OpCodes]::Or))
                    $il.InsertBefore($resume, $il.Create([OpCodes]::Ldarg_0))
                    $il.InsertBefore($resume, $il.Create([OpCodes]::Call, (Hook Fallthrough PlayerLinks)))
                }
            }
            $next = $offsets[31356].Next
            $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
            $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_I4, [int]::MaxValue))
        }
        if ($resist) {
            $next = (One ($copy.Body.Instructions | Where-Object Offset -eq 10406)).Next
            $il.InsertBefore($next, $il.Create([OpCodes]::Pop))
            $il.InsertBefore($next, $il.Create([OpCodes]::Ldc_R4, [single]3))
            $anchor = One ($copy.Body.Instructions | Where-Object Offset -eq 10536)
            if ($anchor.OpCode.Code -ne 'Ldc_R4' -or $anchor.Operand -ne [single]0.75) { throw 'Unexpected damage constant' }
            $anchor.Operand = [single]1
        }
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
    . "$PSScriptRoot\TempestVariants.ps1"
    $jumpSite = @(74,'Stsfld','JumpSpeed',@(),@())
    $boostSite = @(16869,'Ldfld','Acceleration',@('Ldarg_0'),@())
    foreach ($suffix in 'Update','Update2','Update3') {
        CellVariant Player Update $suffix @($jumpSite,$boostSite)
    }
    CellVariant Player Update Update4 @($jumpSite,@(506,'Ldarg_0','MaxFallSpeed',@('Ldarg_0'),@()),$boostSite)
    CellVariant Player ApplyEquipFunctional ApplyEquipFunctional (,@(3297,'Ldc_I4_1','Scope',@('Pop','Ldarg_2'),@()))
    CellVariant Wiring HitWireSingle HitWireSingle (,@(9422,'Stelem_I2','Statue',@(),@()))
    CellVariant Player ItemCheck_EmitUseVisuals ItemCheck_EmitUseVisuals (,@(6361,'Ldfld','Magma',@('Ldarg_0'),@()))
    CellVariant Projectile EmitEnchantmentVisualsAt EmitEnchantmentVisualsAt (,@(263,'Ldfld','Magma',@('Ldloc_0'),@()))
    CellVariant Player DashMovement DashMovement (,@(21,'Ldfld','Dash',@('Ldarg_0'),@()))
    CellVariant WorldGen GrowLivingTree GrowLivingTree (,@(0,'Ldc_I4_0','WorldX',@('Ldarg_0'),@()))
    CellVariant WorldGen DungeonHalls DungeonHalls (,@(48,'Ldarg_0','WorldX',@(),@()))
    CellVariant Projectile AI_001 AI_001 (,@(42489,'Call','Homing',@(),@()))
    CellVariant Main DrawNPCDirect_Inner DrawNPCDirect_Inner (,@(42139,'Stloc','Glow',@('Ldarg_1','Ldarg_2'),@(3,4,277,457,458)))
    CellVariant Main DoDraw DoDraw (,@(6611,'Call','Overlay',@(),@()))
    $damageSites = @(@(6685,'Ldc_I4_1','Tag',@(),@(30)), @(6819,'Ldc_I4_1','Tag',@(),@(30)))
    CellVariant Projectile Damage Damage $damageSites
    CellVariant Projectile Damage Damage2 $damageSites $true
    CellVariant Projectile AI_026 AI_026 @(@(18323,'Add','Aggro',@('Ldarg_0'),@(129,6)), @(31048,'Add','Closest',@('Ldarg_0'),@(181,6)), @(31315,'Add','Aggro',@('Ldarg_0'),@(186,6)))
    # MethodDef RIDs of TerrariaHooks add_On accessors referenced by the Fargo
    # pack (one slot per referencing assembly), plus two ToDirectionInt slots
    # and a Recipe slot for real-chain checks. Only the pinned HookGen and
    # engine images supply signatures or executable code, never a local pack.
    $accessors = @(
        # Terraria.On_Chest
        531
        # Terraria.On_Cloud
        997
        # Terraria.On_Collision
        1159,1171,1171,1173,1173,1177,1181,1181,1189,1189,1191,1191,1193,1211,1213,1215
        1227,1229,1235
        # Terraria.On_CombatText
        1925,1927,1931
        # Terraria.On_Dust
        2827,2827,2849
        # Terraria.On_Framing
        3495,3505
        # Terraria.On_Gore
        3739,3739,3739
        # Terraria.On_Item
        4273,4273,4289,4289,4399,4399,4399,4435,4435
        # Terraria.On_Lang
        5937
        # Terraria.On_Lighting
        6317,6319,6355,6357
        # Terraria.On_Liquid
        6605,6627,6629
        # Terraria.On_Main
        6959,6959,6979,7123,7123,7125,7127,7127,7161,7161,7163,7167,7167,7167,7175,7191
        7203,7225,7275,7275,7295,7301,7303,7305,7311,7311,7311,7311,7311,7311,7311,7317
        7319,7319,7319,7319,7319,7319,7323,7323,7323,7323,7323,7327,7327,7331,7367,7473
        7475,7477,7479,7495,7501,7501,7503,7503,7503,7505,7505,7505,7505,7505,7505,7505
        7505,7509,7533,7567,7569,7581,7581,7599,7623,7623,7631,7631,7633,7643,7643,7645
        7645,7683,7725,7741,7743,7749,7781,7781,7803,7803,7861,7865,7865,7877,7879,7881
        7887,7903,7917,7919,7921,7927,7927,7929,7937,7941,7943,7943,7945,7955,7955,7957
        7957,7959,7969,8019,8061,8061,8061,8061,8065,8065,8065,8065,8065,8069,8073,8073
        8073,8077,8083,8083,8083,8093,8103,8103,8107,8107,8107,8107,8109,8109,8111,8111
        8111,8111,8117,8117,8127,8127,8137,8137,8137,8157,8177,8179,8179,8179,8179,8181
        8181,8181,8187,8189,8189,8189,8193,8207,8207,8213,8213
        # Terraria.On_MessageBuffer
        15265,15265
        # Terraria.On_Minecart
        15373
        # Terraria.On_NetMessage
        16591,16597
        # Terraria.On_NPC
        17583,17693,17709,17723,17853,17937,17963,17973,17973,17985,17995,18015,18061,18067,18069,18079
        18113,18115,18129,18135,18151,18151,18195,18195,18197,18223,18227,18227,18237,18245,18267,18283
        # Terraria.On_Player
        22361,22365,22399,22405,22405,22417,22417,22435,22437,22449,22451,22453,22469,22469,22489,22515
        22583,22603,22603,22625,22637,22647,22725,22725,22741,22753,22753,22753,22757,22757,22757,22765
        22771,22773,22773,22773,22779,22781,22803,22803,22809,22819,22825,22837,22843,22861,22861,22871
        22893,22901,22905,22941,22941,22943,22947,22965,23003,23019,23021,23021,23029,23045,23045,23051
        23051,23059,23059,23077,23077,23091,23113,23113,23113,23129,23143,23145,23149,23237,23271,23281
        23281,23281,23283,23283,23283,23307,23321,23321,23323,23323,23347,23351,23353,23355,23409,23415
        23417,23417,23417,23421,23425,23425,23429,23455,23455,23495,23499,23501,23503,23503,23503,23503
        23507,23563,23571,23581,23591,23593,23621,23621,23623,23679,23715,23719,23721,23725,23729,23733
        23735,23735,23735,23741,23807
        # Terraria.On_PopupText
        32011,32013,32015
        # Terraria.On_Projectile
        32553,32565,32567,32569,32579,32581,32597,32613,32623,32635,32641,32643,32681,32743,32793,32795
        32819,32819,32873,32923
        # Terraria.On_Rain
        35573,35575
        # Terraria.On_Recipe
        35671,35687,35687,35687,35687,35695,35695,35697,35697,35697,35699,35705
        # Terraria.On_SceneMetrics
        37625,37627
        # Terraria.On_TileObject
        39183,39185,39187
        # Terraria.On_TimeLogger
        39261
        # Terraria.On_Utils
        39547,39741,39741,39833
        # Terraria.On_WaterfallManager
        42113,42115,42121,42123
        # Terraria.On_WorldGen
        42785,42811,42817,42835,42837,42847,42869,43061,43131,43173,43173,43219,43329,43401,43555,43555
        43623,43627,43627,43629,43649,43705,43705,43705,43713,43717,43719,43721,43725,43773,43825,43829
        43831,43863,43935,43947,43949,43997,44017
        # Terraria.Utilities.On_NPCUtils
        55001
        # Terraria.UI.On_IngameFancyUI
        56303
        # Terraria.UI.On_ItemSlot
        56743,56743,56745,56745,56751,56751,56751,56755,56759,56761,56761,56765,56765,56765,56773,56785
        56785,56797,56807,56807,56811
        # Terraria.UI.On_UserInterface
        59491
        # Terraria.UI.Gamepad.On_UILinkPointNavigator
        60071
        # Terraria.UI.Chat.On_ChatManager
        60333,60341,60355
        # Terraria.Map.On_MapHelper
        70997
        # Terraria.Map.On_SpawnMapLayer
        71487
        # Terraria.Map.On_TeleportPylonsMapLayer
        71511
        # Terraria.Localization.On_LanguageManager
        72019,72021,72023,72025,72027,72029,72031,72033
        # Terraria.IO.On_WorldFile
        73753
        # Terraria.Initializers.On_UILinksInitializer
        75477
        # Terraria.Graphics.Shaders.On_ArmorShaderData
        80251
        # Terraria.Graphics.Renderers.On_LegacyPlayerRenderer
        81699,81705,81705,81707,81713
        # Terraria.Graphics.Light.On_LegacyLighting
        82295
        # Terraria.Graphics.Light.On_LightingEngine
        82587,82591,82593
        # Terraria.Graphics.Light.On_LightMap
        82755
        # Terraria.Graphics.Light.On_TileLightScanner
        82887,82897,82897
        # Terraria.Graphics.Effects.On_FilterManager
        83211,83211,83211,83211,83215
        # Terraria.Graphics.Effects.On_OverlayManager
        83409,83409
        # Terraria.GameInput.On_PlayerInput
        85147,85215,85221
        # Terraria.GameContent.On_DontStarveDarknessDamageDealer
        87673
        # Terraria.GameContent.On_DoorOpeningHelper
        87867
        # Terraria.GameContent.On_HairstyleUnlocksHelper
        88337,88339
        # Terraria.GameContent.On_LucyAxeMessage
        88615
        # Terraria.GameContent.On_ShimmerTransforms
        90197,90197,90197
        # Terraria.GameContent.On_ShopHelper
        90277
        # Terraria.GameContent.On_SmartCursorHelper
        90483,90489
        # Terraria.GameContent.On_TeleportPylonsSystem
        91051
        # Terraria.GameContent.UI.States.On_UICharacterSelect
        95647
        # Terraria.GameContent.UI.States.On_UIWorldCreation
        99163,99173,99183,99195,99197,99207,99231
        # Terraria.GameContent.UI.States.On_UIWorldSelect
        99753
        # Terraria.GameContent.UI.Elements.On_AWorldListItem
        101321,101321,101323
        # Terraria.GameContent.UI.Elements.On_UIAchievementListItem
        101527
        # Terraria.GameContent.UI.Elements.On_UIBestiaryEntryButton
        101661
        # Terraria.GameContent.UI.Elements.On_UIBestiaryEntryInfoPage
        101915
        # Terraria.GameContent.UI.Elements.On_UICharacterListItem
        102473,102473,102473
        # Terraria.GameContent.UI.Elements.On_UIWorldCreationPreview
        106579
        # Terraria.GameContent.UI.Elements.On_UIWorldListItem
        106611,106611,106663,106663
        # Terraria.GameContent.UI.BigProgressBar.On_NebulaPillarBigProgressBar
        108243,108245
        # Terraria.GameContent.UI.BigProgressBar.On_SolarFlarePillarBigProgressBar
        108375,108377
        # Terraria.GameContent.UI.BigProgressBar.On_StardustPillarBigProgressBar
        108423,108425
        # Terraria.GameContent.UI.BigProgressBar.On_VortexPillarBigProgressBar
        108507,108509
        # Terraria.GameContent.Shaders.On_BlizzardShaderData
        114259
        # Terraria.GameContent.Shaders.On_SandstormShaderData
        114355
        # Terraria.GameContent.ItemDropRules.On_CommonCode
        119849,119849
        # Terraria.GameContent.Events.On_BirthdayParty
        127483
        # Terraria.GameContent.Events.On_DD2Event
        127791,127821,127821,127829
        # Terraria.GameContent.Events.On_MoonlordDeathDrama
        128553,128559
        # Terraria.GameContent.Events.On_Sandstorm
        128925
        # Terraria.GameContent.Events.On_ScreenObstruction
        129099,129101
        # Terraria.GameContent.Drawing.On_TileDrawing
        129953,129955,129959,129959,129959,129965,129965,129965,129973,130011,130015,130025,130035,130047,130055,130097
        130107,130111
        # Terraria.GameContent.Drawing.On_WallDrawing
        131013
        # Terraria.GameContent.Bestiary.On_BestiaryDatabaseNPCsPopulator
        137743
        # Terraria.GameContent.Bestiary.On_NPCWasNearPlayerTracker
        139859
        # Terraria.GameContent.Bestiary.On_UnlockableNPCEntryIcon
        140659
        # Terraria.DataStructures.On_PlayerDrawLayers
        146215,146239,146245,146255,146257,146257,146271,146283,146315,146347,146357
        # Terraria.Audio.On_ASoundEffectBasedAudioTrack
        151139
        # Terraria.Audio.On_SoundEngine
        152263,152263,152277,152287
        # Terraria.Audio.On_SoundPlayer
        152525
    )
    if ((Get-FileHash $terrariaHooks).Hash -ne '1D0ADDE30CF2F3CE3FE50776BCA2BE543D062279C4124EB2753BD443904E8B92') { throw 'Unexpected TerrariaHooks build' }
    $hookGen = [ModuleDefinition]::ReadModule($terrariaHooks)
    try {
        $binding = $engine.ImportReference($helper.GetType('NativeLink'))
        $callback = Hook get_Callback NativeLink
        $originalDelegate = Hook get_Original NativeLink
        $nextDelegate = Hook get_Next NativeLink
        $created = 0
        $indexed = $null
        $originalNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($method in $engine.GetTypes() | Where-Object Name -eq '<Flashpoint>' | ForEach-Object { $_.Methods }) {
            [void]$originalNames.Add($method.DeclaringType.DeclaringType.FullName + '::' + $method.Name)
        }
        $methods = [Collections.Generic.Dictionary[string,MethodDefinition]]::new([StringComparer]::Ordinal)
        foreach ($group in ($accessors | Group-Object)) {
            $accessor = $hookGen.LookupToken(0x06000000 + [int]$group.Name)
            $target = $accessor.Body.Instructions[0].Operand
            $owner = $engine.GetType($target.DeclaringType.FullName)
            if (!$owner -or $owner.IsValueType -or $owner.HasGenericParameters) { continue }
            if ($owner -ne $indexed) {
                $methods.Clear()
                foreach ($member in $owner.Methods) { $methods[$member.FullName] = $member }
                $indexed = $owner
            }
            $sourceMethod = $methods[$target.FullName]
            if (!$sourceMethod.HasBody -or $sourceMethod.HasGenericParameters -or $sourceMethod.IsConstructor) { continue }
            $handler = $accessor.Parameters[0].ParameterType
            $invoke = One ($handler.Methods | Where-Object Name -eq Invoke)
            $orig = $invoke.Parameters[0].ParameterType
            $forward = One ($orig.Methods | Where-Object Name -eq Invoke)
            # HookGen erases some inaccessible argument types. Do not emit a
            # differently typed adapter for those relaxed MonoMod signatures.
            $argsList = @(
                if ($sourceMethod.HasThis) { $owner }
                foreach ($arg in $sourceMethod.Parameters) { $arg.ParameterType }
            )
            if ($forward.ReturnType.FullName -cne $sourceMethod.ReturnType.FullName -or
                $invoke.ReturnType.FullName -cne $sourceMethod.ReturnType.FullName -or
                $forward.Parameters.Count -ne $argsList.Count -or $invoke.Parameters.Count -ne $argsList.Count + 1) { continue }
            $match = $true
            for ($j = 0; $j -lt $argsList.Count; $j++) {
                if ($argsList[$j].FullName -cne $forward.Parameters[$j].ParameterType.FullName -or
                    $argsList[$j].FullName -cne $invoke.Parameters[$j+1].ParameterType.FullName) { $match = $false; break }
            }
            if (!$match) { continue }
            # The original IL stays attached to the public target. A first ordinary
            # hook can use its immutable native copy without materializing Cecil IL.
            if ($originalNames.Add($owner.FullName + '::' + $sourceMethod.Name) -and
                @($owner.Methods | Where-Object Name -ceq $sourceMethod.Name).Count -eq 1 -and
                !$sourceMethod.IsSynchronized -and !$sourceMethod.IsPInvokeImpl) {
                $copy = HookBody $sourceMethod $sourceMethod.Name
                $copy.Body = $sourceMethod.Body
            }
            $type = $owner.NestedTypes | Where-Object Name -eq '<OnLinks>'
            if (!$type) {
                $type = [TypeDefinition]::new('', '<OnLinks>', [Mono.Cecil.TypeAttributes]'NestedPrivate, Abstract, Sealed, BeforeFieldInit', $engine.TypeSystem.Object)
                $owner.NestedTypes.Add($type)
            }
            for ($i = 0; $i -lt $group.Count; $i++) {
                $key = '{0}${1}${2}' -f $sourceMethod.Name, $orig.MetadataToken.ToInt32(), $i
                $slot = [FieldDefinition]::new(('Slot$' + $key), [Mono.Cecil.FieldAttributes]'Private, Static', $binding)
                $type.Fields.Add($slot)
                foreach ($kind in 'Invoke$', 'Next$') {
                    $wrapper = [MethodDefinition]::new(($kind + $key), [Mono.Cecil.MethodAttributes]'Private, Static, HideBySig', $sourceMethod.ReturnType)
                    $wrapper.NoInlining = $true
                    $type.Methods.Add($wrapper)
                    $il = $wrapper.Body.GetILProcessor()
                    $call = $forward
                    $load = $nextDelegate
                    if ($kind -eq 'Invoke$') {
                        $il.Emit([OpCodes]::Ldsfld, $slot)
                        $il.Emit([OpCodes]::Callvirt, $callback)
                        $il.Emit([OpCodes]::Castclass, $engine.ImportReference($handler))
                        $call = $invoke
                        $load = $originalDelegate
                    }
                    $il.Emit([OpCodes]::Ldsfld, $slot)
                    $il.Emit([OpCodes]::Callvirt, $load)
                    $il.Emit([OpCodes]::Castclass, $engine.ImportReference($orig))
                    foreach ($arg in $argsList) {
                        $parameter = [ParameterDefinition]::new($arg)
                        $wrapper.Parameters.Add($parameter)
                        $il.Emit([OpCodes]::Ldarg, $parameter)
                    }
                    $il.Emit([OpCodes]::Callvirt, $engine.ImportReference($call))
                    $il.Emit([OpCodes]::Ret)
                }
                $created++
            }
        }
        "Emitted $created typed On_ dispatch pairs ($($accessors.Count) profiled edges)"
    } finally { $hookGen.Dispose() }

    $expected = @($engine.GetTypes() | Where-Object { $_.Name -in '<Flashpoint>','<OnLinks>' } | ForEach-Object {
        $prefix = $_.DeclaringType.FullName + '::'
        foreach ($method in $_.Methods) { $prefix + $method.Name }
    })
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

if ($Crossgen2) {
    # Compile the already patched engine. Never include reloadable mod assemblies.
    if ($Crossgen2 -eq 'auto') { $Crossgen2 = & "$PSScriptRoot\GetCrossgen2.ps1" }
    $tool = (Resolve-Path -LiteralPath $Crossgen2).Path
    $assemblies = @{}
    foreach ($dir in $runtime, "$client\Libraries", $client) {
        foreach ($file in (Get-ChildItem $dir -Filter *.dll -File -Recurse:($dir -eq "$client\Libraries"))) {
            if ($file.FullName.Substring($dir.Length) -match '\\Native\\|\\BuildHost|\.resources\.dll$' -or $file.Name -eq 'Forge.dll') { continue }
            if (!$assemblies.ContainsKey($file.Name)) { $assemblies[$file.Name] = $file.FullName }
        }
    }
    $scratchMap = [IO.Directory]::CreateTempSubdirectory('Flashpoint-map-').FullName
    try {
    foreach ($name in 'FastLoad.dll','tModLoader.dll','FNA.dll','ReLogic.dll','MonoMod.Utils.dll',
        'Mono.Cecil.dll','MonoMod.Core.dll','MonoMod.RuntimeDetour.dll','MonoMod.Backports.dll','MonoMod.ILHelpers.dll') {
        $inputPath = $assemblies[$name]
        if (!$inputPath.StartsWith("$client\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Native image path is outside the separate client' }
        $image = "$inputPath.r2r"
        $references = foreach ($key in $assemblies.Keys) { if ($key -ne $name) { '-r:"' + $assemblies[$key] + '"' } }
        $response = Join-Path $client 'crossgen.rsp'
        $references | Set-Content $response -Encoding utf8NoBOM
        $coverage = if ($name -eq 'tModLoader.dll') { @('--perfmap','--perfmap-path',$scratchMap) } else { @() }
        try { & $tool $inputPath "@$response" --targetos windows --targetarch x64 -O -o $image @coverage }
        finally { Remove-Item -LiteralPath $response }
        if ($LASTEXITCODE) { throw "Crossgen2 failed: $name" }
        Move-Item $image $inputPath -Force
    }
    $map = One (Get-ChildItem $scratchMap -Filter *.map)
    $compiled = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($line in [IO.File]::ReadLines($map.FullName)) {
        if ($line -match ' ([^ ]+)[+/]<(?:Flashpoint|OnLinks)>::([^\(]+)\(') { [void]$compiled.Add($Matches[1] + '::' + $Matches[2]) }
    }
    $misses = @($expected | Where-Object { !$compiled.Contains($_) })
    "Native hook coverage: $($expected.Count - $misses.Count)/$($expected.Count) emitted by Crossgen2"
    if ($misses) { "JIT fallback: $($misses -join ', ')" }
    } finally { Remove-Item $scratchMap -Recurse -Force }
}

$scratch = [IO.Directory]::CreateTempSubdirectory('FastLoad-').FullName
$check = Join-Path $scratch Check.dll
try {
    Compile Check exe $check ($refs + "$client\FastLoad.dll" + "$runtime\System.ComponentModel.dll")
    $fixture = @()
    if ($TestMod) {
        # TmodFile.Open can upgrade legacy files. Only open a disposable copy.
        Copy-Item -LiteralPath $TestMod -Destination "$scratch\sample.tmod"
        $fixture = @("$scratch\sample.tmod")
    }
    foreach ($pass in 'stock','cold','cached') {
        $root = if ($pass -eq 'stock') { $steam } else { $client }
        $result = & "$root\dotnet\dotnet.exe" exec --runtimeconfig "$root\tModLoader.runtimeconfig.json" --depsfile "$root\tModLoader.deps.json" --additionalprobingpath "$root\Libraries" $check $root $pass @fixture -profile check
        $result | Where-Object { $_ -notlike 'Selection=*' }
        if ($LASTEXITCODE) { throw "Client check failed: $root" }
        $selected = One ($result -like 'Selection=*')
        if ($root -eq $steam) { $baseline = $selected }
        elseif ($selected -ne $baseline) { throw 'Method selection or order changed' }
    }
    'Verified identical JIT candidate lists and cancellation.'
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
if ((Get-FileHash $original).Hash -ne $releaseHash) { throw 'Steam release changed during build.' }
