using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.TurnBasedMode;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.View;
using UnityEngine;

namespace ArdubsEnemyIntelligence;

// Native charge execution already stops at weapon reach. Its preview instead
// supplies a fixed 0.3m radius, placing the footprint inside the target. Correct
// only the preview argument; never change the actual charge path or attack.
internal static class ChargePreview
{
    internal static float ApproachRadius(float original, UnitEntityData? caster, UnitEntityData? target)
    {
        if (!ArdubsEnemyIntelligenceMain.Settings.ModEnabled || caster?.View == null || target?.View == null)
            return original;
        return UnitAttack.GetApproachRadius(caster.GetFirstWeapon(), caster, target);
    }

    private static void UpdateVisualPath(PathVisualizer preview, Vector3 point, float radius,
        bool needLos, float ignoredBlockerRadius, PathVisualizer.VisualPathSettings settings)
    {
        try
        {
            var selected = Game.Instance.SelectedAbilityHandler?.SelectedAbility;
            // Demon Charge and Overrun share this UI method, but do not use the
            // ordinary charge attack's stopping rule. Leave those unchanged.
            if (selected?.Blueprint.GetComponent<AbilityCustomCharge>() != null)
            {
                var pointer = Game.Instance.DefaultPointerController.PointerOn;
                var target = pointer != null ? pointer.GetComponent<UnitEntityView>()?.EntityData : null;
                radius = ApproachRadius(radius, settings.Unit, target);
            }
        }
        catch (Exception exception)
        {
            ArdubsEnemyIntelligenceMain.ModEntry.Logger.Error("Charge preview reach: " + exception);
        }
        preview.UpdateVisualPath(point, radius, needLos, ignoredBlockerRadius, settings);
    }

    [HarmonyPatch(typeof(PathVisualizer), "UpdateChargePath")]
    private static class ReachPreview
    {
        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.Method(typeof(PathVisualizer), "UpdateVisualPath", new[] {
                typeof(Vector3), typeof(float), typeof(bool), typeof(float), typeof(PathVisualizer.VisualPathSettings) });
            var replacement = AccessTools.Method(typeof(ChargePreview), nameof(UpdateVisualPath));
            var matches = 0;
            foreach (var code in instructions)
            {
                if (code.Calls(native))
                {
                    matches++;
                    code.opcode = OpCodes.Call;
                    code.operand = replacement;
                }
                yield return code;
            }
            if (matches != 1) throw new InvalidOperationException("Cannot identify the native charge preview's range argument.");
        }
    }
}
