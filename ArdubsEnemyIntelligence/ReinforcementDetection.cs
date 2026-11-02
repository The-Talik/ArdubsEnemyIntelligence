using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Controllers.Combat;
using Kingmaker.Controllers.Units;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.TurnBasedMode.Pathfinding;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Groups;
using Kingmaker.UnitLogic.Parts;
using Owlcat.Runtime.Core.Utils;
using Owlcat.Runtime.Visual.RenderPipeline.RendererFeatures.FogOfWar;
using Pathfinding;
using TurnBased.Controllers;
using UnityEngine;

namespace ArdubsEnemyIntelligence;

// Additional detection, not a replacement for native sight or combat joining.
// Queue awareness only after a safe observer sees and can reach an existing
// combatant. Vanilla retains its normal turn-transition and group-join rules.
internal static class ReinforcementDetection
{
    private static float nextCheck;
    private static int cursor;
    private static readonly Dictionary<UnitEntityData, int> TargetOffsets = new Dictionary<UnitEntityData, int>();
    private static readonly object PathOwner = new object();
    private const int PathsPerCheck = 2;
    private static float nextDiagnosticSummary;
    private static int diagnosticLinesRemaining;
    private static int scansSinceSummary;
    private static int pathsSinceSummary;
    private static readonly Dictionary<string, DiagnosticReport> DiagnosticReports = new Dictionary<string, DiagnosticReport>();
    private static readonly Dictionary<UnitEntityData, float> QueuedAlerts = new Dictionary<UnitEntityData, float>();

    private sealed class DiagnosticReport
    {
        internal string Reason = "";
        internal float NextReport;
    }

    internal static void Reset()
    {
        nextCheck = 0f;
        cursor = 0;
        TargetOffsets.Clear();
        nextDiagnosticSummary = 0f;
        scansSinceSummary = pathsSinceSummary = 0;
        DiagnosticReports.Clear();
        QueuedAlerts.Clear();
    }

    internal static bool Enabled(bool turnBased, bool passing) =>
        turnBased && passing && ArdubsEnemyIntelligenceMain.Settings.ApplyToEnemies &&
        ArdubsEnemyIntelligenceMain.Settings.ExpandReinforcementDetection &&
        ArdubsEnemyIntelligenceMain.Settings.ActiveReinforcementRangeMultiplier > 1f;

    internal static bool InAdditionalRange(float distanceSquared, float normalRange, float multiplier) =>
        distanceSquared > normalRange * normalRange &&
        distanceSquared <= (double)normalRange * multiplier * normalRange * multiplier;

    private static string? ProtectionReason(UnitEntityData unit)
    {
        if (unit.CutsceneControlledUnit != null) return "cutscene-controlled component";
        if (unit.State.Features.IsIgnoredByCombat) return "ignored by combat";
        if (unit.Passive) return "passive";
        if (unit.Faction.NeverJoinCombat) return "faction never joins combat";
        if (unit.Faction.Peaceful) return "peaceful faction";
        if (unit.Stealth.InAmbush) return "scripted ambush";
        if (unit.VisionRangeMetersOverride.HasValue) return "explicit sight range override";
        if (unit.CombatVisionRangeMetersOverride.HasValue) return "explicit combat sight range override";
        if (unit.ExtendedVisionArea != null) return "scripted vision area";
        if (unit.Blueprint.GetComponent<UnitAggroFilter>() != null) return "scripted aggro filter";
        return null;
    }

    private static bool EligibleObserver(UnitEntityData unit, UnitEntityData player, out string? reason)
    {
        reason = ObserverRejection(unit, player);
        return reason == null;
    }

    private static string? ObserverRejection(UnitEntityData unit, UnitEntityData player)
    {
        if (!unit.IsInGame) return "not active in game";
        if (unit.IsDisposed) return "disposed";
        if (!unit.IsAwake) return "not awake; absent from awake-unit scan";
        if (!unit.IsAIEnabled) return "AI disabled";
        if (unit.View == null) return "no unit view";
        if (unit.IsInCombat) return "already in combat";
        if (unit.IsDirectlyControllable) return "directly player-controlled";
        if (unit.Blueprint.IsFake) return "fake blueprint";
        if (!unit.State.IsConscious) return "unconscious/dead";
        if (!unit.State.CanAct) return "cannot act";
        if (unit.State.HasCondition(UnitCondition.Blindness)) return "blind";
        if (!unit.IsEnemy(player)) return "not hostile to party";
        var protection = ProtectionReason(unit);
        if (protection != null) return "protected: " + protection;
        foreach (var member in unit.Group)
        {
            if (member == null || member.IsDisposed || !member.IsInGame || !member.State.IsConscious) continue;
            protection = ProtectionReason(member);
            if (protection != null) return $"group protected by {Label(member)}: {protection}";
        }
        return null;
    }

    private static bool CanSee(UnitEntityData observer, UnitEntityData target, out string? reason)
    {
        reason = "target hidden by stealth";
        if (target.InStealthFor(observer.Group)) return false;
        // Preserve native invisibility/blindsense handling, independently of
        // geometry. A successful route must never reveal a hidden character.
        reason = "target invisible; no see-invisibility/blindsense detection";
        if (target.State.HasCondition(UnitCondition.Invisible) && !observer.Descriptor.IsSeeInvisibility &&
            observer.Get<UnitPartBlindsense>()?.Reach(target) != true) return false;
        observer.CheckLOS(target.Position + LineOfSightGeometry.EyeShift, observer.Position,
            out _, out var geometryClear);
        reason = geometryClear ? null : "geometry blocks line of sight";
        return geometryClear;
    }

    internal static bool CompleteRoute(Path path, Vector3 target, float approachRange) =>
        path != null && !path.error && path.CompleteState == PathCompleteState.Complete &&
        path.vectorPath != null && path.vectorPath.Count > 0 &&
        (path.vectorPath[path.vectorPath.Count - 1] - target).sqrMagnitude <=
            (double)approachRange * approachRange;

    private static bool CanReach(UnitEntityData observer, UnitEntityData target, out string detail)
    {
        var agent = observer.View.AgentASP;
        var threat = observer.GetThreatHand();
        var weapon = threat?.MaybeWeapon ?? observer.Body.PrimaryHand.MaybeWeapon;
        var reach = threat != null ? observer.GetThreatRange(threat) : null;
        var weaponRange = reach ?? weapon?.AttackRange.Meters ?? 1.524f;
        var approachRange = weaponRange + observer.View.Corpulence + target.View.Corpulence;
        var diameter = agent.AvoidanceDisabled ? 0f : observer.View.Corpulence * 2f;
        // Use the game's native clearance, tags, LOS ending condition and grid.
        // An independent path leaves the agent's seeker, requested paths and
        // commands untouched. No smoothing or straight-line fallback is used.
        var path = ABPathWithClearance.Construct(observer.Position, target.Position,
            new Vector3(diameter, 0f, diameter), null, approachRange, true, 0f, float.MaxValue);
        path.Claim(PathOwner);
        try
        {
            path.enabledTags = agent.ConstructTags();
            path.tagPenalties = agent.m_Seeker.tagPenalties;
            path.nnConstraint.graphMask = (GraphMask)2;
            AstarPath.StartPath(path);
            AstarPath.BlockUntilCalculated(path);
            var reachable = CompleteRoute(path, target.Position, approachRange);
            detail = DiagnosticsEnabled ? RouteDetail(path, target.Position, approachRange) : "";
            return reachable;
        }
        finally { path.Release(PathOwner); }
    }

    private static string Number(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Label(UnitEntityData unit) => $"{unit.CharacterName} [{unit.UniqueId}]";

    internal static string RouteDetail(Path path, Vector3 target, float approachRange)
    {
        if (path == null) return "no path returned";
        var endpoint = path.vectorPath != null && path.vectorPath.Count > 0
            ? Number(Vector3.Distance(path.vectorPath[path.vectorPath.Count - 1], target)) + "m"
            : "missing";
        return $"route {path.CompleteState}; error {path.error}; nodes {path.vectorPath?.Count ?? 0}; " +
            $"endpoint-to-target {endpoint}; required <= {Number(approachRange)}m" +
            (string.IsNullOrEmpty(path.errorLog) ? "" : "; " + path.errorLog.Replace('\n', ' ').Replace('\r', ' '));
    }

    private static bool DiagnosticsEnabled => ArdubsEnemyIntelligenceMain.Settings.ModEnabled &&
        ArdubsEnemyIntelligenceMain.Settings.UmmLogging && ArdubsEnemyIntelligenceMain.Settings.LogReinforcementDetection;

    internal static bool DiagnosticDue(string key, string reason, float now) =>
        !DiagnosticReports.TryGetValue(key, out var previous) ||
        (previous.Reason != reason && now >= previous.NextReport);

    // Reasons are logged once, then only when they change, at most once per pair
    // per ten seconds. The line budget never limits gameplay checks or paths.
    private static void Diagnostic(string key, string reason, string message)
    {
        if (!DiagnosticsEnabled || diagnosticLinesRemaining <= 0) return;
        if (!DiagnosticDue(key, reason, Time.unscaledTime)) return;
        DiagnosticReports[key] = new DiagnosticReport { Reason = reason, NextReport = Time.unscaledTime + 10f };
        diagnosticLinesRemaining--;
        ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log("Reinforcements: " + message);
    }

    private static void TargetDiagnostic(UnitEntityData observer, UnitEntityData target, string reason, string? detail = null)
    {
        if (!DiagnosticsEnabled || diagnosticLinesRemaining <= 0) return;
        var key = observer.UniqueId + ":" + target.UniqueId;
        if (!DiagnosticDue(key, reason, Time.unscaledTime)) return;
        var normal = observer.VisionRangeMeters;
        var multiplier = ArdubsEnemyIntelligenceMain.Settings.ActiveReinforcementRangeMultiplier;
        var distance = Mathf.Sqrt(GeometryUtils.SqrDistance2D(observer.Position, target.Position));
        Diagnostic(key, reason,
            $"{Label(observer)} -> {Label(target)}: {reason}; distance {Number(distance)}m; " +
            $"sight {Number(normal)}m * {Number(multiplier)} = {Number(normal * multiplier)}m" +
            (detail == null ? "" : "; " + detail));
    }

    private static void DiagnosticSummary(bool passing)
    {
        if (!DiagnosticsEnabled || Time.unscaledTime < nextDiagnosticSummary) return;
        nextDiagnosticSummary = Time.unscaledTime + 10f;
        var state = Game.Instance.State;
        var player = Game.Instance.Player?.GetMainPartyUnit();
        if (player == null) return;
        var loaded = state.Units.Concat(state.ExtraUnits).Where(unit => unit != null && !unit.IsDisposed).Distinct().ToArray();
        var fighters = loaded.Where(unit => unit.IsInGame && unit.IsInCombat).ToArray();
        var waiting = loaded.Where(unit => !unit.IsInCombat && unit.IsEnemy(player)).ToArray();
        float Nearest(Vector3 point) => fighters.Length == 0 ? Vector3.Distance(point, player.Position) :
            fighters.Min(unit => Mathf.Sqrt(GeometryUtils.SqrDistance2D(point, unit.Position)));
        ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log($"Reinforcements: scanner summary; enemy scope {ArdubsEnemyIntelligenceMain.Settings.ApplyToEnemies}; " +
            $"expanded detection {ArdubsEnemyIntelligenceMain.Settings.ExpandReinforcementDetection}; " +
            $"multiplier {Number(ArdubsEnemyIntelligenceMain.Settings.ActiveReinforcementRangeMultiplier)}; " +
            $"native between-turn window {passing}; loaded {loaded.Length}; awake {state.AwakeUnits.Count}; " +
            $"combatants {fighters.Length}; waiting hostiles {waiting.Length}; " +
            $"since last summary: {scansSinceSummary} scans / {pathsSinceSummary} route checks (budget {PathsPerCheck}/scan)");
        scansSinceSummary = pathsSinceSummary = 0;
        diagnosticLinesRemaining = 24;
        foreach (var observer in waiting.OrderBy(unit => Nearest(unit.Position)).Take(12))
        {
            var reason = ObserverRejection(observer, player) ?? "eligible; awaiting additional-range/visibility/route checks";
            Diagnostic(observer.UniqueId + ":state", reason,
                $"waiting {Label(observer)}: {reason}; nearest combatant {Number(Nearest(observer.Position))}m; " +
                $"sight {Number(observer.VisionRangeMeters)}m; position {observer.Position.ToString("F2")}");
        }
        // These are intentionally not promoted to live/awake units. Reporting
        // them distinguishes 'not scanned' from a failed visibility/path check.
        var placeholders = Game.Instance.LoadedAreaState?.AllEntityData.OfType<UnitPlaceholderEntityData>()
            .Where(unit => !unit.IsDisposed && !unit.DestroyMark && unit.unit == null &&
                !unit.m_IsRevealed && Nearest(unit.m_Position) <= 100f)
            .OrderBy(unit => Nearest(unit.m_Position)).ToArray();
        if (placeholders != null)
        {
            foreach (var placeholder in placeholders.Take(12))
                Diagnostic(placeholder.m_Id + ":placeholder", "unrevealed placeholder",
                    $"{placeholder.m_Blueprint?.CharacterName} [{placeholder.m_Id}]: unrevealed placeholder, not a live awake-unit candidate; " +
                    $"nearest combatant {Number(Nearest(placeholder.m_Position))}m; position {placeholder.m_Position.ToString("F2")}; left untouched");
            if (placeholders.Length > 12)
                ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log($"Reinforcements: {placeholders.Length} unrevealed placeholders within 100m; showing nearest 12");
        }
        foreach (var alert in QueuedAlerts.ToArray())
        {
            if (alert.Key.IsDisposed) { QueuedAlerts.Remove(alert.Key); continue; }
            if (alert.Key.IsInCombat)
            {
                ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log($"Reinforcements: {Label(alert.Key)} joined combat after awareness was queued");
                QueuedAlerts.Remove(alert.Key);
            }
            else
                ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log($"Reinforcements: {Label(alert.Key)} awareness queued {Number(Time.unscaledTime - alert.Value)}s ago; still outside combat; native joining pending");
        }
    }

    private static void Check()
    {
        var turnBased = CombatController.IsInTurnBasedCombat();
        if (!turnBased)
        {
            if (nextCheck != 0f || nextDiagnosticSummary != 0f) Reset();
            return;
        }
        if (Game.Instance?.State == null) return;
        var passing = CombatController.IsPassing();
        // A summary is useful even when no native join window has opened.
        // Diagnostics must not prevent the real scan if their snapshot fails.
        try { DiagnosticSummary(passing); }
        catch (Exception exception)
        {
            ArdubsEnemyIntelligenceMain.ModEntry.Logger.Error("Reinforcement diagnostics: " + exception);
        }
        if (!Enabled(turnBased, passing) || Time.unscaledTime < nextCheck) return;
        nextCheck = Time.unscaledTime + 1f;
        scansSinceSummary++;
        diagnosticLinesRemaining = 12;
        var player = Game.Instance.Player?.GetMainPartyUnit();
        if (player == null) return;
        var units = Game.Instance.State.AwakeUnits.ToArray();
        if (units.Length == 0) return;
        var combatants = units.Where(unit => unit != null && !unit.IsDisposed && unit.IsInGame &&
            unit.View != null && unit.IsInCombat &&
            unit.State.IsConscious && !unit.Passive && !unit.Faction.Peaceful &&
            !unit.State.Features.IsIgnoredByCombat).ToArray();
        if (combatants.Length == 0) return;
        var alerted = new HashSet<UnitGroup>();
        var searches = 0;
        for (var visited = 0; visited < units.Length; visited++)
        {
            cursor %= units.Length;
            var observer = units[cursor++];
            if (observer == null || alerted.Contains(observer.Group)) continue;
            if (!EligibleObserver(observer, player, out var observerReason))
            {
                if (!observer.IsDisposed && !observer.IsInCombat && observer.IsEnemy(player))
                    Diagnostic(observer.UniqueId + ":state", observerReason!, $"waiting {Label(observer)}: {observerReason}");
                continue;
            }
            var multiplier = ArdubsEnemyIntelligenceMain.Settings.ActiveReinforcementRangeMultiplier;
            var normalRange = observer.VisionRangeMeters;
            var targets = combatants.OrderBy(observer.SqrDistanceTo).ToArray();
            TargetOffsets.TryGetValue(observer, out var targetOffset);
            for (var checkedTargets = 0; checkedTargets < targets.Length; checkedTargets++)
            {
                var targetIndex = (targetOffset + checkedTargets) % targets.Length;
                var target = targets[targetIndex];
                if (!observer.IsEnemy(target)) continue;
                if (observer.Memory.Contains(target))
                {
                    TargetDiagnostic(observer, target, "already in group memory; native combat joining handles awareness");
                    continue;
                }
                var distanceSquared = GeometryUtils.SqrDistance2D(observer.Position, target.Position);
                if (!InAdditionalRange(distanceSquared, normalRange, multiplier))
                {
                    TargetDiagnostic(observer, target, distanceSquared <= normalRange * normalRange
                        ? "within normal sight range; left to vanilla detection" : "outside expanded sight range");
                    continue;
                }
                if (!UnitCombatJoinController.ShouldEngageEnemy(observer, target))
                {
                    TargetDiagnostic(observer, target, "native ShouldEngageEnemy rejected target",
                        $"observer fog-of-war {observer.IsInFogOfWar}; target player faction {target.IsPlayerFaction}; " +
                        $"summoned {target.IsSummoned()}; awake {target.IsAwake}; observer player group {observer.Group.IsPlayerParty}");
                    continue;
                }
                if (!CanSee(observer, target, out var visibilityReason))
                {
                    TargetDiagnostic(observer, target, visibilityReason!);
                    continue;
                }
                searches++;
                pathsSinceSummary++;
                TargetOffsets[observer] = (targetIndex + 1) % targets.Length;
                if (CanReach(observer, target, out var routeDetail))
                {
                    Game.Instance.UnitMemoryController.AddToMemory(observer, target);
                    QueuedAlerts[observer] = Time.unscaledTime;
                    TargetDiagnostic(observer, target, "visibility and route passed; awareness queued", routeDetail);
                    alerted.Add(observer.Group);
                    TargetingLog.Write($"Reinforcements: {observer.CharacterName} spotted {target.CharacterName}; " +
                        $"range {LogNumber.Format((decimal)(normalRange * multiplier))}m " +
                        $"({LogNumber.Format((decimal)multiplier)} * normal {LogNumber.Format((decimal)normalRange)}m); " +
                        "visibility and complete native route verified; group awareness queued for vanilla combat joining");
                    break;
                }
                TargetDiagnostic(observer, target, "native route did not reach engagement range", routeDetail);
                if (searches >= PathsPerCheck) return;
            }
            if (searches >= PathsPerCheck) return;
        }
    }

    [HarmonyPatch(typeof(UnitCombatJoinController), nameof(UnitCombatJoinController.Tick))]
    private static class JoinTransition
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            var start = PerformanceDiagnostics.Start();
            try { Check(); }
            catch (Exception exception)
            {
                ArdubsEnemyIntelligenceMain.ModEntry.Logger.Error("Reinforcement detection: " + exception);
            }
            finally { PerformanceDiagnostics.End(PerformanceDiagnostics.Stage.Reinforcements, start); }
        }
    }
}
