using namespace Mono.Cecil
using namespace Mono.Cecil.Cil

# DrawMenu, SendData and Update have no other IL edits at this point in
# server-Fargo. These are private engine copies, never replacements for the
# originals. MixedCompiler must still match the complete post-callback body.
function TempestCall($name) { Hook $name TempestRegistration }
function TempestRent($site, $name) {
    $site.Previous.OpCode = [OpCodes]::Nop
    $site.Previous.Operand = $null
    $site.OpCode = [OpCodes]::Call
    $site.Operand = TempestCall $name
}
function TempestPrefix($name) {
    $first = $copy.Body.Instructions[0]
    $il.InsertBefore($first, $il.Create([OpCodes]::Ldarg_0))
    $il.InsertBefore($first, $il.Create([OpCodes]::Call, (TempestCall $name)))
    $il.InsertBefore($first, $il.Create([OpCodes]::Brfalse, $first))
    $il.InsertBefore($first, $il.Create([OpCodes]::Ret))
}
Variant Gore Update 0 Ldsfld netMode {
    $copy.Name = 'Tempest_Update'
    TempestPrefix TryRunFastGoreUpdate
}
Variant Main DrawMenu 0x98 Stsfld MenuXMovement {
    $copy.Name = 'Tempest_DrawMenu'
    $ops = $copy.Body.Instructions
    $stars = One ($ops.Where({$_.Offset -eq 0x125}))
    $jump = One ($ops.Where({$_.Operand -eq $stars}))
    $speed = $ops.Where({$_.OpCode -eq [OpCodes]::Ldfld -and $_.Operand.Name -in 'logoRotationSpeed','logoScaleSpeed' -and
        $_.Next.OpCode -eq [OpCodes]::Ldc_R4 -and $_.Next.Next.OpCode -eq [OpCodes]::Mul})
    if ($speed.Count -ne 7 -or $stars.Operand.Name -ne 'UpdateStars') { throw 'Changed menu animation' }
    $il.InsertBefore($anchor, $il.Create([OpCodes]::Call, (TempestCall ModifyMenuXMovement)))
    # MoveAfterLabels retargets the existing branch into the new guard.
    $jump.Operand = $il.Create([OpCodes]::Call, (TempestCall ShouldSkipStarUpdate))
    $il.InsertBefore($stars, $jump.Operand)
    $il.InsertBefore($stars, $il.Create([OpCodes]::Brtrue, $stars.Next))
    foreach ($field in $speed) {
        $mul = $field.Next.Next
        $il.InsertBefore($mul, $il.Create([OpCodes]::Ldarg_1))
        $il.InsertBefore($mul, $il.Create([OpCodes]::Call, (TempestCall ModifyLogoSpeed)))
    }
    [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
}
Variant NetMessage SendData 0x18d5 Newarr Boolean {
    $copy.Name = 'Tempest_SendData'
    $writes = $copy.Body.Instructions.Where({$_.OpCode -eq [OpCodes]::Newobj -and
        $_.Operand.DeclaringType.FullName -eq 'Terraria.Net.Sockets.SocketSendCallback'})
    if ($writes.Count -ne 9 -or $anchor.Previous.OpCode -ne [OpCodes]::Ldc_I4_4) { throw 'Changed socket allocation sites' }
    TempestRent $anchor RentSyncNpcBool4
    foreach ($site in $writes) {
        switch -CaseSensitive ($site.Previous.Operand.Name) {
            'ClientWriteCallBack' { TempestRent $site GetCachedClientWriteCallback }
            'ServerWriteCallBack' { TempestRent $site GetCachedServerWriteCallback }
            default { throw 'Changed socket delegate' }
        }
    }
}

# SubworldLibrary first inserts a live field read and a branch around the
# height calculation. Tempest then pools allocations; its third edit is a
# fast-path guard on DrawBackground alone. Preserve all three chain states.
function TempestBackground($name, $edits, $start, $height, $end) {
    Variant Main $name $start Ldc_I4 $height {
        $copy.Name = "Tempest_${name}$edits"
        $ops = $copy.Body.Instructions
        $finish = One ($ops.Where({$_.Offset -eq $end}))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Call, (TempestCall HideUnderworld)))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Brfalse, $anchor))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Conv_R8))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Br, $finish))
        if ($edits -ge 2) {
            $timer = One ($ops.Where({$_.OpCode -eq [OpCodes]::Newobj -and $_.Operand.DeclaringType.FullName -eq 'System.Diagnostics.Stopwatch'}))
            $timer.OpCode = [OpCodes]::Call
            $timer.Operand = TempestCall GetSharedDrawBgStopwatch
            TempestRent (One ($ops.Where({$_.OpCode -eq [OpCodes]::Newarr -and $_.Operand.Name -eq 'Color'}))) RentBgColor9
            # The old renderer allocates length six, not seven.
            if ($name -eq 'DrawBackground') {
                foreach ($slot in 17,18,29) {
                    $site = One ($ops.Where({$_.OpCode -eq [OpCodes]::Newarr -and $_.Next.Operand.Index -eq $slot}))
                    if ($site.Previous.OpCode -ne [OpCodes]::Ldc_I4_7) { throw 'Changed background slot' }
                    TempestRent $site "RentBgSlot$slot"
                }
            }
        }
        if ($edits -eq 3) { TempestPrefix TryRunFastDrawBackground }
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
}
foreach ($count in 1,2,3) { TempestBackground DrawBackground $count 0x40 330 0x71 }
foreach ($count in 1,2) { TempestBackground OldDrawBackground $count 0xb12 230 0xb45 }

# Retain Calamity's live visibility predicate and its two reference cells.
CellVariant Player ApplyEquipFunctional Tempest_ApplyEquipFunctional (,@(3297,'Ldc_I4_1','Scope',@('Pop','Ldarg_2'),@()))
$equip = One ($engine.GetType('Terraria.Player').NestedTypes.Where({$_.Name -eq '<Flashpoint>'}).Methods.Where({$_.Name -eq 'Cell_Tempest_ApplyEquipFunctional'}))
$buffer = One ($equip.Body.Instructions.Where({$_.OpCode -eq [OpCodes]::Newarr -and $_.Operand.Name -eq 'Boolean'}))
if ($buffer.Previous.OpCode -ne [OpCodes]::Ldc_I4_1) { throw 'Changed accessory buffer' }
TempestRent $buffer RentSingleBoolBuffer

# BuffDisplay's predicate cell remains live; Daybreak skips the original misc
# slots, and Tempest scales two recipe-list increments in the third state.
foreach ($count in 1,2,3) {
    Variant Main DrawInventory 0xd23 Ldloc_S 55 {
        $copy.Name = "Cell_Tempest_DrawInventory$count"
        $ops = $copy.Body.Instructions
        $main = $engine.GetType('Terraria.Main')
        $player = $engine.GetType('Terraria.Player')
        foreach ($field in 'player','myPlayer') {
            $il.InsertBefore($anchor, $il.Create([OpCodes]::Ldsfld, (One ($main.Fields.Where({$_.Name -eq $field})))))
        }
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Ldelem_Ref))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Ldfld, (One ($player.Fields.Where({$_.Name -eq 'buffType'})))))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Ldloc, $copy.Body.Variables[68]))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Ldelem_I4))
        foreach ($n in 1,2) {
            $param = [ParameterDefinition]::new($engine.TypeSystem.Int32)
            $copy.Parameters.Add($param)
            $il.InsertBefore($anchor, $il.Create([OpCodes]::Ldarg, $param))
        }
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Call, (Hook Buff NativeCells)))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Nop))
        $il.InsertBefore($anchor, $il.Create([OpCodes]::Brfalse, (One ($ops.Where({$_.Offset -eq 0xdac})))))
        if ($count -ge 2) {
            $misc = One ($ops.Where({$_.Offset -eq 0x7ce}))
            $il.InsertBefore($misc, $il.Create([OpCodes]::Call, (TempestCall ManuallyDrawMiscSlots)))
            $il.InsertBefore($misc, $il.Create([OpCodes]::Br, (One ($ops.Where({$_.Offset -eq 0x1794})))))
        }
        if ($count -eq 3) {
            foreach ($pos in 0x22bf,0x2366) {
                $step = One ($ops.Where({$_.Offset -eq $pos}))
                if ($step.Previous.OpCode -ne [OpCodes]::Ldc_R4 -or $step.Previous.Operand -ne [single]6.5) { throw 'Changed recipe increment' }
                $il.InsertBefore($step, $il.Create([OpCodes]::Call, (TempestCall UISpeedScale)))
            }
        }
        [MonoMod.Utils.Extensions]::FixShortLongOps($copy)
    }
}
