using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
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
    private static readonly Vector3 MuzzleOffset = new(-1.75f, 8.2f, 0f);
    private static ModContext? audioContext;
    private static readonly ConcurrentQueue<VisualShot> PendingShots = new();

    private readonly record struct VisualShot(int Id, CharacterId Shooter, Vector3 Origin, Vector3 Direction, float AimDistance);

    private sealed class VisibleTrail(VisualShot shot, Vector3 muzzle)
    {
        public VisualShot Shot { get; } = shot;
        public long Started { get; } = Stopwatch.GetTimestamp();
        public bool ReachedProjectile { get; set; }
        public bool Finished { get; set; }
        public EffectAnchor At(Vector3 point) => EffectAnchor.Tracked($"lasgun-{Shot.Id}", point);

        public Vector3 Project(Vector3 point)
        {
            // A single visual ray meets the simulation ray at the intended target's depth.
            float distance = Math.Max(0f, Vector3.Dot(point - Shot.Origin, Shot.Direction));
            var aim = Shot.Origin + Shot.Direction * Shot.AimDistance;
            return muzzle + (aim - muzzle) * (distance / Shot.AimDistance);
        }
    }

    private static readonly TrailStyle Laser = new()
    {
        // The ribbon covers the halo. The texture concentrates brightness along its axis.
        Width = 2.5f,
        EndWidth = 1.05f,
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
        context.Harmony.Patch(
            AccessTools.Method(typeof(CharacterAppearance), "AddCrossbow"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(PlaceStowedLasgun)));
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

        InstallShotVisuals(context);
    }

    private static void InstallShotVisuals(ModContext context)
    {
        var trails = new List<VisibleTrail>();
        var endpoints = new Dictionary<(int Id, CharacterId Shooter), Vector3>();
        context.AddCombatHitFeed(hits =>
        {
            foreach (var hit in hits)
            {
                if (hit.Source == CombatHitSource.Projectile)
                    endpoints[(hit.Sequence, hit.Attacker)] = hit.VictimPosition + Vector3.UnitY * 9f;
            }
        });
        context.AddProjectileFeed(shots =>
        {
            foreach (var shot in shots)
            {
                if (shot.Change == ProjectileChange.Landed)
                    endpoints.TryAdd((shot.Id, shot.Shooter), shot.Position);
            }
        });
        context.AddFrame(_ =>
        {
            for (int i = trails.Count - 1; i >= 0; i--)
            {
                var trail = trails[i];
                var shot = trail.Shot;
                if (trail.Finished)
                {
                    context.StopTrail(trail.At(shot.Origin));
                    trails.RemoveAt(i);
                }
                else if (endpoints.Remove((shot.Id, shot.Shooter), out var hit))
                {
                    // Finish along the same visual ray when the simulation reports an impact.
                    context.KeepTrail(trail.At(trail.Project(hit)), Laser, seconds: 1f);
                    trail.Finished = true;
                }
                else if (context.DrawnAt(EffectAnchor.Projectile(shot.Id)) is { } point)
                {
                    context.KeepTrail(trail.At(trail.Project(point)), Laser, seconds: 1f);
                    trail.ReachedProjectile = true;
                }
                else if (trail.ReachedProjectile || Stopwatch.GetElapsedTime(trail.Started).TotalSeconds > 0.3)
                {
                    context.StopTrail(trail.At(shot.Origin));
                    trails.RemoveAt(i);
                }
            }

            for (int i = 0; i < 16 && PendingShots.TryDequeue(out var shot); i++)
            {
                var muzzle = EffectAnchor.Bone(shot.Shooter, "Bip01 Prop2", MuzzleOffset);
                var position = context.DrawnAt(muzzle) ?? shot.Origin;
                if (context.HasEffect(MuzzleFlash))
                    context.PlayEffect(MuzzleFlash, position, seconds: 0.06f, tint: new Vector3(3.5f, 2.5f, 2f));

                var trail = new VisibleTrail(shot, position);
                context.KeepTrail(trail.At(position), Laser, seconds: 1f);
                trails.Add(trail);
            }

            // Keep impacts for one frame so a projectile that hit before its first render still draws a segment.
            foreach (var key in endpoints.Keys.ToArray())
            {
                if (!trails.Any(trail => (trail.Shot.Id, trail.Shot.Shooter) == key))
                    endpoints.Remove(key);
            }
        });
    }

    private static bool IsLasgun(Fighter? fighter) => fighter?.Crossbow?.Data.StringId == LasgunItems.LasgunId;

    private static void PlaceStowedLasgun(CharacterAppearance __instance, GameRecord bow)
    {
        if (bow.StringId != LasgunItems.LasgunId) return;

        for (int i = __instance.Parts.Count - 1; i >= 0; i--)
        {
            var part = __instance.Parts[i];
            if (part.Record != bow || part.Field != "mesh" || part.Point == "hands") continue;

            __instance.Parts[i] = part with
            {
                PointOffset = new Vector3(0f, 0f, 0.5f),
                Local = Matrix4x4.CreateRotationY(-MathF.PI / 2f) *
                    Matrix4x4.CreateTranslation(0f, -2.45f, 0f)
            };
            break;
        }
    }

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
            var aim = world.Characters.Previous[shot.Target].Position + Vector3.UnitY * 9f;
            float aimDistance = Math.Max(1f, Vector3.Dot(aim - shot.Position, shot.Direction));
            PendingShots.Enqueue(new VisualShot(shot.Id, shooter, shot.Position, shot.Direction, aimDistance));
            while (PendingShots.Count > 16) PendingShots.TryDequeue(out _);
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
        public void Ready(World world, bool fromSave) => PendingShots.Clear();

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
