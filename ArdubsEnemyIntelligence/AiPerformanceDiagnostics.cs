using System;
using System.Globalization;
using Kingmaker.AI;
using Kingmaker.EntitySystem.Entities;

namespace ArdubsEnemyIntelligence;

// Called only by existing gameplay callbacks. No additional Harmony patches,
// blueprint-inspection hooks, or stack-trace collection during startup.
internal static class AiPerformanceDiagnostics
{
    private static string Unit(UnitEntityData? unit) => unit == null ? "none" :
        $"{unit.Blueprint.name} [{unit.UniqueId}]";

    internal static void End(PerformanceDiagnostics.Stage stage, long started,
        UnitEntityData? actor = null, UnitEntityData? target = null, AiAction? action = null)
    {
        try
        {
            PerformanceDiagnostics.End(stage, started);
            if (!PerformanceDiagnostics.TakeSlowReport(started, out var milliseconds)) return;
            var settings = ArdubsEnemyIntelligenceMain.Settings;
            ArdubsEnemyIntelligenceMain.ModEntry.Logger.Log(
                $"Slow {stage}: {milliseconds.ToString("0.00", CultureInfo.InvariantCulture)}ms; " +
                $"actor {Unit(actor)}; action {action?.Blueprint.name ?? "none"}; target {Unit(target)}; " +
                $"enemy scope {settings.ApplyToEnemies}; allied scope {settings.ApplyToAlliedNpcs}; " +
                $"body blocking {settings.BodyBlockingEnabled}");
        }
        catch (Exception error)
        {
            ArdubsEnemyIntelligenceMain.ModEntry.Logger.Error("AI performance diagnostics: " + error);
        }
    }
}
