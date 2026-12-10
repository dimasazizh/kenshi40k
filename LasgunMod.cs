using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace Kenshi40K;

public sealed class LasgunMod : IMod, IModDataPhase
{
    private const float ShotsPerSecond = 3f;
    private const string ShotSound = "Lasgun/lasgun-shot.wav";
    private static ModContext? audioContext;

    public void EditData(ModDataContext data)
    {
        foreach (var crossbow in data.Data.OfType(FcsRecordType.Crossbow))
        {
            if (crossbow.DefinedBy.EndsWith(".base", StringComparison.OrdinalIgnoreCase) ||
                crossbow.DefinedBy.Equals("rebirth.mod", StringComparison.OrdinalIgnoreCase))
            {
                data.Edit(crossbow.StringId).Filenames["live ammo"] = "";
            }
        }
        LasgunItems.Register(data);
    }

    public void Initialize(ModContext context)
    {
        LasgunBeam.Install(context);
        context.AddSystem("automatic-crossbow", _ => new AutomaticReload(), SystemAnchor.AfterPart(StandardParts.Combat));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "Aim"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(ControlFireCadence)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "Reload"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(CompleteInterruptedReload)));
        context.Harmony.Patch(
            AccessTools.PropertyGetter(typeof(Fighter), nameof(Fighter.Factors)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveRangedGearPenalty)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(StatMultiplier), nameof(StatMultiplier.Compute)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveCrossbowMultiplierPenalty)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(StatGetter), nameof(StatGetter.Get)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveCrossbowPenalty)));
        var rangedStats = AccessTools.Method("Meitou.Simulation.Bodies.HudTips:AddRanged");
        if (rangedStats is not null)
        {
            context.Harmony.Patch(rangedStats,
                postfix: new HarmonyMethod(typeof(LasgunMod), nameof(UpdateCrossbowStatLine)));
        }

        // The simulation emits the shot sound even for an instantaneous beam.
        var combatAudio = AccessTools.Method("Meitou.Game.Audio.CharacterAudio:PlayCombatSound");
        if (combatAudio is not null)
        {
            audioContext = context;
            context.Harmony.Patch(combatAudio,
                prefix: new HarmonyMethod(typeof(LasgunMod), nameof(ReplaceCrossbowSound)));
        }
    }

    private static bool ReplaceCrossbowSound(in SoundEvent e)
    {
        return e.Kind != SoundKind.Shot ||
            audioContext?.PostSound(ShotSound, EffectAnchor.At(e.Position)) != true;
    }

    private static void ControlFireCadence(World world, ref CombatSlot s, int now, float dt)
    {
        if (s.Shots == 0) return;

        // Use the existing shot tick so reloading and switching targets respect the same fire interval.
        float elapsed = (now - s.ShotTick) * world.TickSeconds;
        float remaining = 1f / ShotsPerSecond - elapsed;
        // Aim ticks down Steady before checking the line of fire and still grants normal aiming XP.
        s.Steady = remaining > 0.000001f ? dt + remaining : 0f;
    }

    private static void CompleteInterruptedReload(ref CombatSlot s, float dt)
    {
        if (s.ReloadLeft <= dt) return;

        s.ReloadTime = dt;
        s.ReloadLeft = dt;
    }

    private static void RemoveRangedGearPenalty(ref StatFactors __result)
    {
        __result = __result with { Ranged = Math.Max(1f, __result.Ranged) };
    }

    private static void RemoveCrossbowMultiplierPenalty(StatsEnumerated stat, ref float __result)
    {
        if (stat == StatsEnumerated.Crossbows)
        {
            __result = Math.Max(1f, __result);
        }
    }

    private static void RemoveCrossbowPenalty(CharacterCold c, StatsEnumerated stat, bool unmodified, ref float __result)
    {
        if (!unmodified && stat == StatsEnumerated.Crossbows && c.Stats is { } stats)
        {
            __result = Math.Max(__result, stats.Stored(stat));
        }
    }

    private static void UpdateCrossbowStatLine(List<HudStatLine> lines)
    {
        // AddRanged appends Crossbows, Precision and Perception in that order.
        int index = lines.Count - 3;
        if (index < 0 || lines[index].Value >= lines[index].Base) return;

        var line = lines[index];
        lines[index] = line with
        {
            Value = line.Base,
            Tip = [("Kenshi40K", "Crossbows skill penalties ignored.")]
        };
    }

    private sealed class AutomaticReload : ICombatSpeedFilter
    {
        public float Rate(World world, in CombatSpeedAsk ask)
        {
            if (ask.Kind != CombatSpeedKind.Reload ||
                !world.Characters.TryResolveNext(ask.Character, out int slot) ||
                world.Characters.Cold(slot) is not { Fighter.Crossbow: { } crossbow } shooter)
            {
                return ask.Rate;
            }

            float crossbows = StatGetter.Get(shooter, StatsEnumerated.Crossbows, unmodified: false);
            float dexterity = StatGetter.Get(shooter, StatsEnumerated.Dexterity, unmodified: false);
            float skill = RangedFormulas.SkillBlend(crossbows, dexterity);
            float normalTime = RangedFormulas.ReloadTime(skill, crossbow.Stats.ReloadMin, crossbow.Stats.ReloadMax);

            // Chamber within one simulation tick. Meitou still checks for and consumes the original ammunition.
            return Math.Max(ask.Rate, normalTime / (world.TickSeconds * 0.5f));
        }
    }
}
