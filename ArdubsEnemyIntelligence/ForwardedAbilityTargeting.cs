using System.Linq;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.UnitLogic.Abilities.Components;
using Kingmaker.UnitLogic.Abilities.Components.Base;
using Kingmaker.UnitLogic.Mechanics.Actions;
using Kingmaker.Utility;

namespace ArdubsEnemyIntelligence;

// Some abilities are only wrappers around another spell. Vampire Dominate's
// wrapper accepts animals, but its child spell does not. The engine discovers
// that only after spending the action. Apply the same child CanTarget check
// during scoring, without casting, rolling knowledge, or relaxing immunity.
internal static class ForwardedAbilityTargeting
{
    internal static ContextActionCastSpell? DirectCast(BlueprintAbility blueprint)
    {
        var effects = blueprint.ComponentsArray.OfType<AbilityApplyEffect>().ToArray();
        // Do not guess at conditional casts, secondary effects, self-casts, or
        // abilities that transform/select another target before applying them.
        if (effects.Length != 1 || !(effects[0] is AbilityEffectRunAction runner) ||
            runner.Actions?.Actions == null || runner.Actions.Actions.Length != 1 ||
            !(runner.Actions.Actions[0] is ContextActionCastSpell cast) || cast.CastByTarget ||
            blueprint.ComponentsArray.OfType<AbilitySelectTarget>().Any()) return null;
        return cast;
    }

    internal static string? TargetIssue(AbilityData? ability, TargetWrapper target)
    {
        if (ability == null) return null;
        var cast = DirectCast(ability.Blueprint);
        var childBlueprint = cast?.Spell;
        if (childBlueprint == null) return null;
        var child = new AbilityData(childBlueprint, ability.Caster) { IsChildSpell = cast!.MarkAsChild };
        return child.CanTarget(target) ? null : $"forwarded spell {childBlueprint.name} rejects this target";
    }
}
