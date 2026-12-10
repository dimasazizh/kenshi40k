using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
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
    private const string MuzzleFlash = "Kenshi40K_LasgunMuzzleFlash";
    // Measured from the packaged mesh in the crossbow hand attachment's local coordinates.
    private static readonly Vector3 MuzzleOffset = new(0f, 10.3f, 2.2f);
    private static ModContext? audioContext;
    private static readonly ConcurrentDictionary<(int Id, CharacterId Shooter), byte> LasgunShots = new();
    private static readonly ConcurrentQueue<(CharacterId Shooter, Vector3 Position)> MuzzleFlashes = new();

    private static readonly TrailStyle Laser = new()
    {
        // The ribbon covers the halo. The texture concentrates brightness along its axis.
        Width = 1.15f,
        EndWidth = 0.46f,
        Seconds = 0.75f,
        Colour = new Vector4(4f, 1.9f, 1.5f, 1f),
        EndColour = new Vector4(3.2f, 0.72f, 0.50f, 0f),
        Material = "Kenshi40K/LasgunTracer"
    };

    public void EditData(ModDataContext data) => LasgunItems.Register(data);

    public void Initialize(ModContext context)
    {
        audioContext = context;
        context.AddSystem("lasgun-reload", _ => new AutomaticReload(), SystemAnchor.AfterPart(StandardParts.Combat));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "ApplyFire"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(TrackLasgunProjectile)));
        var combatSound = AccessTools.Method(typeof(CombatSystem), "Sound");
        if (combatSound is not null)
        {
            context.Harmony.Patch(combatSound,
                prefix: new HarmonyMethod(typeof(LasgunMod), nameof(ReplaceLasgunSound)));
        }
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
            AccessTools.Method(typeof(StatGetter), nameof(StatGetter.Get)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveCrossbowPenalty)));

        context.AddFrame(_ =>
        {
            for (int i = 0; i < 16 && MuzzleFlashes.TryDequeue(out var flash); i++)
            {
                if (!context.HasEffect(MuzzleFlash)) continue;

                var muzzle = EffectAnchor.Bone(flash.Shooter, "Bip01 Prop2", MuzzleOffset);
                var position = context.DrawnAt(muzzle) ?? flash.Position;
                context.PlayEffect(MuzzleFlash, position, seconds: 0.06f, tint: new Vector3(3.5f, 2.5f, 2f));
            }
        });

        context.AddProjectileFeed(shots =>
        {
            foreach (var shot in shots)
            {
                var anchor = EffectAnchor.Projectile(shot.Id);
                switch (shot.Change)
                {
                    case ProjectileChange.Fired when shot.Speed > 0 &&
                        LasgunShots.TryUpdate((shot.Id, shot.Shooter), 1, 0):
                        context.KeepTrail(anchor, Laser, seconds: 8f);
                        break;
                    case ProjectileChange.Landed:
                    case ProjectileChange.Gone:
                        if (LasgunShots.TryRemove((shot.Id, shot.Shooter), out byte started) && started == 1)
                            context.StopTrail(anchor);
                        break;
                }
            }
        });
    }

    private static bool IsLasgun(Fighter? fighter) => fighter?.Crossbow?.Data.StringId == LasgunItems.LasgunId;

    private static IEnumerable<CodeInstruction> TrackLasgunProjectile(IEnumerable<CodeInstruction> source)
    {
        var add = AccessTools.Method(typeof(ProjectileFlight), nameof(ProjectileFlight.Add));
        var track = AccessTools.Method(typeof(LasgunMod), nameof(AddProjectile));
        var instructions = source.ToList();
        int index = instructions.FindIndex(instruction => instruction.Calls(add));
        if (index < 0) throw new InvalidOperationException("ApplyFire no longer calls ProjectileFlight.Add.");

        var call = instructions[index];
        var loadWorld = new CodeInstruction(OpCodes.Ldarg_1);
        loadWorld.labels.AddRange(call.labels);
        call.labels.Clear();
        instructions.Insert(index, loadWorld);
        call.opcode = OpCodes.Call;
        call.operand = track;
        return instructions;
    }

    private static void AddProjectile(ProjectileFlight flight, in Projectile shot, World world)
    {
        if (IsLasgun(world.Characters.Cold(shot.Shooter)?.Fighter))
        {
            var shooter = new CharacterId(shot.Shooter, shot.ShooterGeneration);
            LasgunShots[(shot.Id, shooter)] = 0;
            MuzzleFlashes.Enqueue((shooter, shot.Position));
            while (MuzzleFlashes.Count > 16) MuzzleFlashes.TryDequeue(out _);
            // Some fast bolts never appear in a rendered snapshot.
            foreach (var previous in LasgunShots.Keys)
            {
                if (previous.Id < shot.Id - 256 || previous.Id > shot.Id + 256)
                    LasgunShots.TryRemove(previous, out _);
            }
        }
        flight.Add(shot);
    }

    private static bool ReplaceLasgunSound(World __0, SoundKind __1, int __2, Vector3 __4)
    {
        return __1 != SoundKind.Shot || !IsLasgun(__0.Characters.Cold(__2)?.Fighter) ||
            audioContext?.PostSound(ShotSound, EffectAnchor.At(__4)) != true;
    }

    private static void ControlFireCadence(World world, CharacterCold cold, ref CombatSlot s, int now, float dt)
    {
        if (s.Shots == 0 || !IsLasgun(cold.Fighter)) return;

        // Use the existing shot tick so reloading and switching targets respect the same fire interval.
        float elapsed = (now - s.ShotTick) * world.TickSeconds;
        float remaining = 1f / ShotsPerSecond - elapsed;
        // Aim ticks down Steady before checking the line of fire and still grants normal aiming XP.
        s.Steady = remaining > 0.000001f ? dt + remaining : 0f;
    }

    private static void CompleteInterruptedReload(CharacterCold cold, ref CombatSlot s, float dt)
    {
        if (s.ReloadLeft <= dt || !IsLasgun(cold.Fighter)) return;

        s.ReloadTime = dt;
        s.ReloadLeft = dt;
    }

    private static void RemoveRangedGearPenalty(Fighter __instance, ref StatFactors __result)
    {
        if (IsLasgun(__instance))
        {
            __result = __result with { Ranged = Math.Max(1f, __result.Ranged) };
        }
    }

    private static void RemoveCrossbowPenalty(CharacterCold c, StatsEnumerated stat, bool unmodified, ref float __result)
    {
        if (!unmodified && stat == StatsEnumerated.Crossbows && IsLasgun(c.Fighter) && c.Stats is { } stats)
        {
            __result = Math.Max(__result, stats.Stored(stat));
        }
    }

    private sealed class AutomaticReload : ICombatSpeedFilter, IWorldReady
    {
        public void Ready(World world, bool fromSave)
        {
            LasgunShots.Clear();
            MuzzleFlashes.Clear();
        }

        public float Rate(World world, in CombatSpeedAsk ask)
        {
            if (ask.Kind != CombatSpeedKind.Reload ||
                !world.Characters.TryResolveNext(ask.Character, out int slot) ||
                world.Characters.Cold(slot) is not { Fighter.Crossbow: { } crossbow } shooter ||
                crossbow.Data.StringId != LasgunItems.LasgunId)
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
