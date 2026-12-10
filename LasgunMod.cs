using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data;
using Meitou.Data.Characters;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Combat;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;

namespace Kenshi40K;

public sealed class LasgunMod : IMod, IModDataPhase
{
    private const float ShotsPerSecond = 3f;
    private const float RaiseTime = 0.35f;
    private const float LowReadyProgress = 0.24f;
    private const string LowReadyAnimationId = "13-Kenshi40K.mod";
    private const string ShotSound = "Lasgun/lasgun-shot.wav";
    private const string MeltaShotSound = "MeltaGun/kenshi40k-meltagun-shot.wav";
    private const string MuzzleFlash = "Kenshi40K_LasgunMuzzleFlash";
    // Measured from the packaged mesh in the crossbow hand attachment's local coordinates.
    private static readonly Vector3 MuzzleOffset = new(-1.75f, 8.2f, 0f);
    private static ModContext? audioContext;
    private static readonly ConcurrentQueue<VisualShot> PendingShots = new();
    private static readonly ConcurrentQueue<VisualImpact> PendingImpacts = new();
    private static readonly ConditionalWeakTable<CharacterCold, RaiseDelay> RaiseDelays = new();

    private sealed class RaiseDelay
    {
        public int StartedAt;
    }

    private sealed record FlashStyle(string Effect, int Variants, Vector3 Tint)
    {
        public string Pick() => Variants == 1 ? Effect : $"{Effect}{Random.Shared.Next(1, Variants + 1)}";
    }

    private sealed record ShotStyle(float Cadence, Vector3 Muzzle, TrailStyle? Trail, FlashStyle Flash,
        string? Impact = null);
    private readonly record struct VisualShot(int Id, CharacterId Shooter, Vector3 Origin, Vector3 Direction,
        float AimDistance, ShotStyle Style);
    private readonly record struct VisualImpact(int Id, CharacterId Shooter, Vector3 Point,
        Vector3 Feet = default, Vector3 HullHalf = default);

    private sealed class VisibleTrail(VisualShot shot, Vector3 muzzle, TrailStyle style)
    {
        public VisualShot Shot { get; } = shot;
        public TrailStyle Style { get; } = style;
        public long Started { get; } = Stopwatch.GetTimestamp();
        public bool ReachedProjectile { get; set; }
        public bool Finished { get; set; }
        public EffectAnchor At(Vector3 point) => EffectAnchor.Tracked($"rifle-{Shot.Id}", point);

        public Vector3 Project(Vector3 point)
        {
            // A single visual ray meets the simulation ray at the intended target's depth.
            float distance = Math.Max(0f, Vector3.Dot(point - Shot.Origin, Shot.Direction));
            var aim = Shot.Origin + Shot.Direction * Shot.AimDistance;
            return muzzle + (aim - muzzle) * (distance / Shot.AimDistance);
        }

        public Vector3 ProjectImpact(VisualImpact impact)
        {
            var end = Project(impact.Point);
            var segment = end - muzzle;
            // The rendered line starts at the muzzle, so it can enter the hull before the simulation ray.
            return impact.HullHalf != Vector3.Zero &&
                CombatSystem.HitHull(muzzle, segment, impact.Feet, impact.HullHalf, out float enter)
                ? muzzle + segment * enter
                : end;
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

    private static readonly ShotStyle LasgunStyle = new(ShotsPerSecond, MuzzleOffset, Laser,
        new FlashStyle(MuzzleFlash, 3, new Vector3(3.5f, 2.5f, 2f)), "Kenshi40K_LaserImpact");
    private static readonly ShotStyle LasgunV2Style = LasgunStyle with { Muzzle = new(-1.26f, 9.14f, 0f) };
    private static readonly ShotStyle BolterStyle = new(1.65f, new(-1.3875f, 6.7875f, 0f),
        Laser with
        {
            Seconds = 0.10f,
            Colour = new Vector4(4f, 3.6f, 0.65f, 1f),
            EndColour = new Vector4(3.2f, 2.65f, 0.15f, 0f),
            Material = "Kenshi40K/BolterTracer"
        },
        new FlashStyle("Kenshi40K_BolterMuzzleFlash", 3, new Vector3(4f, 3.2f, 1.5f)), "Kenshi40K_BolterImpact");
    private static readonly ShotStyle StillpiercerStyle = new(0.65f, new(-0.96f, 12.15f, 0f),
        Laser with { Seconds = 0.6f },
        new FlashStyle("Kenshi40K_StillpiercerMuzzleFlash", 3, new Vector3(1.7f, 3.4f, 4f)), "Kenshi40K_LaserImpact");
    private static readonly ShotStyle MeltaStyle = new(0.85f, new(-1.632f, 8.0f, 0f), null,
        new FlashStyle("Kenshi40K_MeltaBurst", 1, new Vector3(3.5f, 2.6f, 1.45f)));

    private static ShotStyle? StyleFor(string? id) => id switch
    {
        LasgunItems.LasgunId => LasgunStyle,
        LasgunItems.LasgunV2Id => LasgunV2Style,
        RifleItems.BolterId => BolterStyle,
        RifleItems.StillpiercerId => StillpiercerStyle,
        RifleItems.MeltaGunId => MeltaStyle,
        _ => null
    };

    public void EditData(ModDataContext data)
    {
        LasgunItems.Register(data);
        RifleItems.Register(data);
        var aim = data.Data.OfType(FcsRecordType.Animation)
            .FirstOrDefault(record => record.BaseName == AnimationLibrary.RangedAimRecord);
        if (aim?.GetString("anim name") is { Length: > 0 } clip)
        {
            // Give the fixed pose its own upper-body layer so the gait can keep its leg tracks.
            var lowReady = data.Add(LowReadyAnimationId, FcsRecordType.Animation, "Kenshi40K Low Ready");
            lowReady.Ints["category"] = AnimationLibrary.RangedCategory;
            lowReady.Strings["layer"] = "upper";
            lowReady.Strings["anim name"] = clip;
        }
    }

    public void Initialize(ModContext context)
    {
        WeaponIcons.Install(context);
        audioContext = context;
        context.AddSystem("lasgun-reload", _ => new AutomaticReload(), SystemAnchor.AfterPart(StandardParts.Combat));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "ApplyFire"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(TrackRifleProjectile)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.BoltHit)),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RecordBodyImpact)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(ProjectileFlight), "Land"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(RecordSurfaceImpact)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(CharacterAppearance), "AddCrossbow"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(PlaceStowedRifle)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(AnimationSystem), "ViewOf"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(UseRunningLowReady)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(AnimationSystem), "PickGait"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(RemoveRunningArmSwing)));
        var combatSound = AccessTools.Method(typeof(CombatSystem), "Sound");
        if (combatSound is not null)
        {
            context.Harmony.Patch(combatSound,
                prefix: new HarmonyMethod(typeof(LasgunMod), nameof(ReplaceLaserRifleSound)));
        }
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "TickRanged"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(StartRaiseDelay)));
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

    private static void UseRunningLowReady(AnimationSystem __instance, World world, CharacterId id,
        CharacterCold cold, ref CombatView __result)
    {
        if (__result.StumbleClip >= 0 ||
            cold.DrawnWeapon != HandHold.OfCategory((int)WeaponCategory.Bow).Weapon ||
            StyleFor(cold.Fighter?.Crossbow?.Data.StringId) is null ||
            cold.WaterState == 3 || !cold.CarriedBy.IsNone ||
            cold.Medical is { Incapacitated: true } or { Prone: true })
        {
            return;
        }

        var movement = world.Characters.Next[id.Slot];
        float horizontalSpeed = new Vector2(movement.Velocity.X, movement.Velocity.Z).Length();
        if (horizontalSpeed <= 0.5f) return;

        int aim = __instance.Library.IndexOf(AnimationLibrary.RangedAimRecord);
        if (__result.Technique >= 0 && (__result.Technique != aim || __result.Progress >= 0.5f)) return;
        int clip = __instance.Library.IndexOfRecord(LowReadyAnimationId);
        if (clip < 0) return;

        // Sample the raise before it reaches shoulder height. The upper-body clip keeps both hands on the rifle.
        __result = __result with { Technique = clip, Progress = LowReadyProgress };
    }

    private static void RemoveRunningArmSwing(AnimationSystem __instance, int technique,
        List<(int Index, float Weight)> lower, List<(int Index, float Weight)> upper)
    {
        if (technique < 0 || upper.Count == 0 ||
            __instance.Library.Definitions[technique].Id != LowReadyAnimationId) return;

        // PickGait appends its upper-body locomotion clips after the legs.
        lower.RemoveRange(lower.Count - upper.Count, upper.Count);
        upper.Clear();
    }

    private static void InstallShotVisuals(ModContext context)
    {
        var trails = new List<VisibleTrail>();
        var endpoints = new Dictionary<(int Id, CharacterId Shooter), VisualImpact>();
        context.AddProjectileFeed(shots =>
        {
            foreach (var shot in shots)
            {
                if (shot.Change == ProjectileChange.Landed)
                    endpoints.TryAdd((shot.Id, shot.Shooter), new VisualImpact(shot.Id, shot.Shooter, shot.Position));
            }
        });
        context.AddFrame(_ =>
        {
            while (PendingImpacts.TryDequeue(out var impact))
                endpoints[(impact.Id, impact.Shooter)] = impact;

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
                    context.KeepTrail(trail.At(trail.ProjectImpact(hit)), trail.Style, seconds: 1f);
                    if (shot.Style.Impact is { } effect && context.HasEffect(effect))
                    {
                        bool bodyHit = hit.HullHalf != Vector3.Zero;
                        var rebound = Vector3.Normalize(-shot.Direction + Vector3.UnitY * 0.45f);
                        var position = hit.Point - shot.Direction * 0.35f;
                        var anchor = EffectAnchor.At(position, AlongShot(rebound));
                        if (bodyHit) anchor = anchor.Sized(1.55f);
                        context.PlayEffect(effect, anchor, seconds: 0.06f);

                        if (bodyHit)
                        {
                            // Overlap the flashes and send the second spray sideways to widen the sparks.
                            var side = Vector3.Transform(rebound, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.45f));
                            context.PlayEffect(effect, EffectAnchor.At(position, AlongShot(side)), seconds: 0.06f);
                        }
                    }
                    trail.Finished = true;
                }
                else if (context.DrawnAt(EffectAnchor.Projectile(shot.Id)) is { } point)
                {
                    context.KeepTrail(trail.At(trail.Project(point)), trail.Style, seconds: 1f);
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
                var muzzle = EffectAnchor.Bone(shot.Shooter, "Bip01 Prop2", shot.Style.Muzzle);
                var position = context.DrawnAt(muzzle) ?? shot.Origin;
                // Choose on the rendering thread so flash variation does not affect simulation.
                var flash = shot.Style.Flash;
                string effect = flash.Pick();
                if (context.HasEffect(effect))
                {
                    // Flame particles fly along the shot; the other rifles use stationary flashes.
                    var anchor = EffectAnchor.At(position, shot.Style.Trail is null ? AlongShot(shot.Direction) : null);
                    context.PlayEffect(effect, anchor, seconds: 0.06f, tint: flash.Tint);
                }

                if (shot.Style.Trail is { } style)
                {
                    var trail = new VisibleTrail(shot, position, style);
                    context.KeepTrail(trail.At(position), style, seconds: 1f);
                    trails.Add(trail);
                }
            }

            // Keep impacts for one frame so a projectile that hit before its first render still draws a segment.
            foreach (var key in endpoints.Keys.ToArray())
            {
                if (!trails.Any(trail => (trail.Shot.Id, trail.Shot.Shooter) == key))
                    endpoints.Remove(key);
            }
        });
    }

    private static Quaternion AlongShot(Vector3 direction)
    {
        float dot = Vector3.Dot(Vector3.UnitY, direction);
        return dot < -0.9999f ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI)
            : Quaternion.Normalize(new Quaternion(Vector3.Cross(Vector3.UnitY, direction), 1f + dot));
    }

    private static bool IsLasgun(Fighter? fighter) => IsLasgunId(fighter?.Crossbow?.Data.StringId);

    private static bool IsLasgunId(string? id) => id is LasgunItems.LasgunId or LasgunItems.LasgunV2Id;

    private static void PlaceStowedRifle(CharacterAppearance __instance, GameRecord bow)
    {
        if (StyleFor(bow.StringId) is null) return;

        float stowedOffset = bow.StringId switch
        {
            LasgunItems.LasgunV2Id => 0.65f,
            RifleItems.BolterId => 0.525f,
            RifleItems.StillpiercerId => -0.4f,
            RifleItems.MeltaGunId => -0.65f,
            _ => 1.55f
        };

        for (int i = __instance.Parts.Count - 1; i >= 0; i--)
        {
            var part = __instance.Parts[i];
            if (part.Record != bow || part.Field != "mesh" || part.Point == "hands") continue;

            __instance.Parts[i] = part with
            {
                PointOffset = new Vector3(0f, 0f, 0.5f),
                Local = Matrix4x4.CreateRotationY(-MathF.PI / 2f) *
                    Matrix4x4.CreateTranslation(0f, stowedOffset, 0f)
            };
            break;
        }
    }

    private static IEnumerable<CodeInstruction> TrackRifleProjectile(IEnumerable<CodeInstruction> source)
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
        var weaponId = world.Characters.Cold(shot.Shooter)?.Fighter?.Crossbow?.Data.StringId;
        if (StyleFor(weaponId) is { } style)
        {
            var shooter = new CharacterId(shot.Shooter, shot.ShooterGeneration);
            var aim = world.Characters.Previous[shot.Target].Position + Vector3.UnitY * 9f;
            float aimDistance = Math.Max(1f, Vector3.Dot(aim - shot.Position, shot.Direction));
            PendingShots.Enqueue(new VisualShot(shot.Id, shooter, shot.Position, shot.Direction, aimDistance, style));
            while (PendingShots.Count > 16) PendingShots.TryDequeue(out _);
        }
        flight.Add(shot);
        if (weaponId != RifleItems.MeltaGunId) return;

        // The engine consumes one charge and fires the center pulse. Add six more on the cone rim.
        for (int index = 0; index < 6; index++)
        {
            var pulse = shot;
            pulse.Id = flight.NextId();
            pulse.Direction = RangedFormulas.Deviate(shot.Direction, 13f, index / 6f);
            flight.Add(pulse);
        }
    }

    private static void RecordBodyImpact(World world, in Projectile p, int v, bool __result)
    {
        if (!__result || p.Turret || p.Mesh is { Length: > 0 } ||
            world.Characters.Cold(v) is not { } victim) return;

        // Match the flight step's swept body test, including any drop applied this tick.
        var feet = world.Characters.Previous[v].Position;
        var half = CombatSystem.HullHalf(victim);
        var segment = p.Direction * (p.Speed * world.TickSeconds);
        if (!CombatSystem.HitHull(p.Position, segment, feet, half, out float enter)) return;

        QueueImpact(p, p.Position + segment * enter, feet, half);
    }

    private static void RecordSurfaceImpact(ref Projectile p, Vector3 at)
    {
        // A grazing shot can be discarded without ever publishing a Landed event.
        if (!p.Turret && p.Mesh is not { Length: > 0 }) QueueImpact(p, at);
    }

    private static void QueueImpact(in Projectile projectile, Vector3 point, Vector3 feet = default, Vector3 half = default)
    {
        var shooter = new CharacterId(projectile.Shooter, projectile.ShooterGeneration);
        PendingImpacts.Enqueue(new VisualImpact(projectile.Id, shooter, point, feet, half));
        while (PendingImpacts.Count > 256) PendingImpacts.TryDequeue(out _);
    }

    private static bool ReplaceLaserRifleSound(World __0, SoundKind __1, int __2, Vector3 __4)
    {
        if (__1 != SoundKind.Shot) return true;

        var weaponId = __0.Characters.Cold(__2)?.Fighter?.Crossbow?.Data.StringId;
        string? sound = weaponId switch
        {
            RifleItems.MeltaGunId => MeltaShotSound,
            RifleItems.StillpiercerId => ShotSound,
            _ => IsLasgunId(weaponId) ? ShotSound : null
        };
        return sound is null || audioContext?.PostSound(sound, EffectAnchor.At(__4)) != true;
    }

    private static void StartRaiseDelay(CharacterCold cold, ref CombatSlot s, int now)
    {
        if (StyleFor(cold.Fighter?.Crossbow?.Data.StringId) is null) return;
        if (!cold.RangedCombatMode || (s.RangedState == (byte)RangedStates.NoTarget && s.TargetSlot >= 0))
            RaiseDelays.GetValue(cold, _ => new RaiseDelay()).StartedAt = now;
    }

    private static void ControlFireCadence(World world, CharacterCold cold, ref CombatSlot s, int now, float dt)
    {
        var weaponId = cold.Fighter?.Crossbow?.Data.StringId;
        if (StyleFor(weaponId) is not { } style) return;

        float raiseRemaining = RaiseDelays.TryGetValue(cold, out var raise)
            ? RaiseTime - (now - raise.StartedAt) * world.TickSeconds
            : 0f;
        if (s.Shots == 0)
        {
            if (raiseRemaining > 0.000001f)
                s.Steady = Math.Max(s.Steady, dt + raiseRemaining);
            return;
        }

        // Use the existing shot tick so reloading and switching targets respect the same fire interval.
        float elapsed = (now - s.ShotTick) * world.TickSeconds;
        // A 60-round drum divides evenly into groups of three.
        float interval = weaponId == RifleItems.BolterId && s.Loaded % 3 == 0
            ? 1.4f
            : 1f / style.Cadence;
        float remaining = Math.Max(raiseRemaining, interval - elapsed);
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
            PendingShots.Clear();
            PendingImpacts.Clear();
        }

        public float Rate(World world, in CombatSpeedAsk ask)
        {
            if (ask.Kind != CombatSpeedKind.Reload ||
                !world.Characters.TryResolveNext(ask.Character, out int slot) ||
                world.Characters.Cold(slot) is not { Fighter.Crossbow: { } crossbow } shooter ||
                !IsLasgunId(crossbow.Data.StringId))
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
