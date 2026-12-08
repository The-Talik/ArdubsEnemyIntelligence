using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Kingmaker.EntitySystem.Entities;

namespace ArdubsEnemyIntelligence;

internal static partial class TargetingState
{
    private static DateTime NextInspectorIdentityLog;

    // Native inspectors can receive an inspection copy. Resolve only explicit
    // preview links or an exact persistent ID on a live combatant; never match
    // names/blueprints, which would merge separate identical enemies.
    internal static UnitEntityData ResolveInspectorObserver(UnitEntityData observer, UnitEntityData[] combatants)
    {
        if (Enemies.ContainsKey(observer)) return observer;
        var source = observer;
        var match = "no recorded memory";
        var original = observer.PreviewOf.IsIdEmpty ? null : observer.PreviewOf.Entity;
        if (original is not null && Enemies.ContainsKey(original))
        {
            source = original;
            match = "explicit preview link";
        }
        else if (!string.IsNullOrEmpty(observer.UniqueId))
        {
            var live = combatants.FirstOrDefault(unit => unit.UniqueId == observer.UniqueId && Enemies.ContainsKey(unit));
            if (live is not null)
            {
                source = live;
                match = "exact live unit ID";
            }
        }
        // This is a developer-only diagnostic. Do not log every hover frame or
        // create knowledge simply to make an empty inspector look populated.
        var now = DateTime.UtcNow;
        if (ArdubsEnemyIntelligenceMain.Settings?.UmmLogging == true && ArdubsEnemyIntelligenceMain.ModEntry != null &&
            now >= NextInspectorIdentityLog)
        {
            NextInspectorIdentityLog = now + TimeSpan.FromSeconds(5);
            string Identity(UnitEntityData unit) => $"{unit.Blueprint.name} [{unit.UniqueId}]; object {RuntimeHelpers.GetHashCode(unit)}";
            var sameBlueprint = Enemies.Keys.Where(unit => unit.Blueprint == observer.Blueprint).Take(8);
            ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log(
                $"Inspector AI knowledge: {Identity(observer)}; lookup {match}; " +
                $"preview original {(original is null ? "none" : Identity(original))}; " +
                $"resolved {Identity(source)}; stored unit memories {Enemies.Count}; " +
                $"same-blueprint recorded units [{string.Join(" | ", sameBlueprint.Select(Identity))}]; " +
                $"last reset {LastMemoryResetReason}");
        }
        return source;
    }

    // Deliberately avoid CurrentMemory/GetEnemy/GetKnowledge: even those accessors
    // can release a target lock, create memory, learn, or consume a knowledge roll.
    // All values below are stored snapshots; nothing queries another unit's stats.
    internal static string InspectKnowledge(UnitEntityData observer, IEnumerable<UnitEntityData> units,
        Func<UnitEntityData, string>? label = null)
    {
        label ??= UnitLabel;
        Enemies.TryGetValue(observer, out var memory);
        var text = new StringBuilder("Stored mod assessments, not live character stats.\n");
        text.Append(memory == null ? "No AI assessments recorded for this unit." :
            "Current target: " + (memory.CommittedTarget is null ? "none" : label(memory.CommittedTarget)) +
            "; turn lock: " + (memory.TargetLock.Target is null ? "none" : label(memory.TargetLock.Target)));
        var targets = units.Concat(memory?.Targets.Keys ?? Enumerable.Empty<UnitEntityData>())
            .Where(unit => unit is not null && !ReferenceEquals(unit, observer))
            .Distinct(ReferenceComparer<UnitEntityData>.Instance)
            .Select(unit => new { Unit = unit, Label = label(unit) })
            .OrderBy(entry => entry.Label, StringComparer.Ordinal).ToArray();
        foreach (var target in targets)
        {
            text.Append("\n\n<b>").Append(target.Label).Append("</b>\n");
            if (memory == null || !memory.Targets.TryGetValue(target.Unit, out var knowledge))
            {
                text.Append("Not assessed; all knowledge Unknown.");
                continue;
            }
            AppendInspectorKnowledge(text, knowledge, memory);
            text.Append("\n<b>Latest calculation</b>: ");
            if (memory.LastCalculations.TryGetValue(target.Unit, out var calculation))
                text.Append(calculation.Action).Append('\n').Append(LogPresentation.InGame(calculation.Details));
            else text.Append("Not scored yet.");
        }
        if (targets.Length == 0) text.Append("\nNo other combatants recorded.");
        return text.ToString();
    }

    private static void AppendInspectorKnowledge(StringBuilder text, TargetKnowledge knowledge, EnemyMemory memory)
    {
        string Number(bool known, int value) => known ? value.ToString(CultureInfo.InvariantCulture) : "Unknown";
        text.Append("<b>Offense</b>: Str ").Append(Number(knowledge.StrengthKnown, knowledge.Strength))
            .Append("; AB ").Append(Number(knowledge.AttackBonusKnown, knowledge.AttackBonus));
        if (knowledge.AttackBonusKnown) text.Append(" [").Append(knowledge.AttackWeapon).Append(']');
        text.Append("\nDamage: ").Append(knowledge.DamageEstimate == null ? "Unknown" : DescribeDamage(knowledge.DamageEstimate))
            .Append("\nSpellcasting: ").Append(knowledge.CasterKnown ? knowledge.IsCaster ? "Yes" : "No" : "Unknown")
            .Append("; highest CL: ").Append(Number(knowledge.CasterLevelKnown, knowledge.CasterLevel));
        foreach (var threat in knowledge.Threats)
            text.Append('\n').Append(ThreatLabel(threat.Key)).Append(": ")
                .Append(threat.Value.Estimate == null ? "Unknown" : DescribeThreat(threat.Key, threat.Value.Estimate));
        text.Append("\n<b>Defenses</b>: ");
        text.Append(string.Join("; ", Enum.GetValues(typeof(DefenseKind)).Cast<DefenseKind>().Select(kind =>
            AttackAssessment.Label(kind) + " " +
            (knowledge.Defenses.TryGetValue(kind, out var defense) ? Number(defense.Known, defense.Value) : "Unknown"))));
        text.Append("\nRemaining HP: ").Append(knowledge.HitPointsKnown
            ? $"{knowledge.RemainingHitPoints}/{knowledge.MaximumHitPoints}" : "Unknown")
            .Append("\nCondition vulnerabilities: ").Append(knowledge.Conditions.Known
                ? knowledge.Conditions.Conditions.ToString() : "Unknown (none recognized)")
            .Append("\nDamage/spell protection: ").Append(knowledge.DamageResponseKnown
                ? knowledge.Protection.Count == 0 ? "Known; no attack-specific assessments cached" : "Known; attack-specific assessments below"
                : "Unknown");
        if (knowledge.DamageResponseKnown)
            foreach (var protection in knowledge.Protection.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                text.Append("\n  ").Append(InspectorAttackLabel(protection.Key, memory)).Append(": ")
                    .Append(protection.Value.Description).Append("; factor ").Append(LogNumber.Format(protection.Value.Factor));
        var ineffective = knowledge.Effectiveness.Snapshot();
        text.Append("\n<b>Experience</b>: targeted ").Append(knowledge.HasTargeted ? "Yes" : "No")
            .Append("; ineffective events: ").Append(ineffective.Length == 0 ? "none recorded" : "");
        foreach (var entry in ineffective.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            text.Append("\n  ").Append(InspectorAttackLabel(entry.Key, memory)).Append(": ").Append(entry.Value);
    }

    private static string InspectorAttackLabel(string key, EnemyMemory memory) =>
        memory.Profiles.Values.SelectMany(profiles => profiles)
            .FirstOrDefault(profile => profile.EvidenceKey == key)?.Name ?? key;
}
