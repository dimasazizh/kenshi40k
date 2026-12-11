using System.Numerics;
using System.Globalization;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace Kenshi40K;

internal static class BolterCarryAnimation
{
    private const string AnimationId = "13-Kenshi40K.mod";
    private const string FileId = "14-Kenshi40K.mod";
    private const string Skeleton = "Bolter/kenshi40k-bolter-carry-female.skeleton";
    internal const string ClipName = "kenshi40k_bolter_lowready_female";
    internal static bool IsCarryClip(string name) => name == ClipName || fixedRifleTimes.ContainsKey(name);
    private const double LoopSeconds = 74.0 / 30.0;
    private const string FixedRifleSkeleton = "Bolter/kenshi40k-fixed-rifle-female.skeleton";
    private const string FixedRifleIndex = "Bolter/kenshi40k-fixed-rifle-index.tsv";
    private const string IdleClip = "k40k_stand_idle_loop";
    internal const string AimWalk = "k40k_walk_loop_f";
    private static readonly string[] Directions = ["f", "fr", "rr", "br", "b", "bl", "ll", "fl"];
    private static readonly ConditionalWeakTable<CharacterCold, TravelState> TravelStates = new();
    private static IReadOnlyDictionary<string, float> fixedRifleTimes = new Dictionary<string, float>();

    private sealed class TravelState
    {
        public int Octant;
        public long LastMove = -1;
        public long StopStart = -1;
        public long IdleStart;
        public double RunPhase;
    }

    private static readonly ConditionalWeakTable<CharacterCold, object> Advancing = new();
    internal static bool IsAdvancing(CharacterCold cold) => Advancing.TryGetValue(cold, out _);

    public static void Register(ModDataContext data)
    {
        RegisterFixedRifle(data);
        if (!File.Exists(Path.Combine(data.Folder, Skeleton))) return;

        var file = data.Add(FileId, FcsRecordType.AnimationFile, "Kenshi40K Bolter Carry");
        file.Filenames["female animation"] = Skeleton;

        var animation = data.Add(AnimationId, FcsRecordType.Animation, "Kenshi40K Bolter Low Ready");
        animation.Ints["category"] = AnimationLibrary.RangedCategory;
        animation.Strings["layer"] = "upper";
        animation.Strings["anim name"] = ClipName;
        animation.Bools["loop"] = true;
        animation.Bools["override L arm"] = true;
        animation.Bools["override R arm"] = true;

        foreach (var race in data.Data.OfType(FcsRecordType.Race))
        {
            if (HasFemaleHumanMesh(race.GetPath("female mesh")))
            {
                var edit = data.Edit(race.StringId);
                edit.References["animation files"] = [new(FileId, 0, 0, 0)];
                if (fixedRifleTimes.Count > 0)
                    edit.References["animation files"].Add(new("15-Kenshi40K.mod", 0, 0, 0));
            }
        }
    }

    private static void RegisterFixedRifle(ModDataContext data)
    {
        string indexPath = Path.Combine(data.Folder, FixedRifleIndex);
        if (!File.Exists(indexPath) || !File.Exists(Path.Combine(data.Folder, FixedRifleSkeleton))) return;

        var file = data.Add("15-Kenshi40K.mod", FcsRecordType.AnimationFile, "Kenshi40K FixedRifle");
        file.Filenames["female animation"] = FixedRifleSkeleton;
        var walk = data.Add("16-Kenshi40K.mod", FcsRecordType.Animation, AimWalk);
        walk.Ints["category"] = AnimationLibrary.RangedCategory;
        walk.Strings["layer"] = "lower";
        walk.Strings["anim name"] = AimWalk;
        walk.Bools["loop"] = true;
        var times = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(indexPath).Skip(1))
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 || !float.TryParse(fields[2], CultureInfo.InvariantCulture, out float duration) ||
                !float.IsFinite(duration) || duration <= 0) continue;
            string name = fields[0];
            if (name != IdleClip && !Directions.Any(direction =>
                name == $"k40k_run_loop_{direction}" || name == $"k40k_run_stop_{direction}_lfoot" ||
                name == $"k40k_run_stop_{direction}_rfoot")) continue;

            var record = data.Add($"{1000 + times.Count}-Kenshi40K.mod", FcsRecordType.Animation, name);
            record.Ints["category"] = AnimationLibrary.RangedCategory;
            record.Strings["layer"] = "all";
            record.Strings["anim name"] = name;
            record.Bools["loop"] = !name.StartsWith("k40k_run_stop_", StringComparison.Ordinal);
            times.Add(name, duration);
        }
        fixedRifleTimes = times;
    }

    public static void Install(ModContext context)
    {
        context.Harmony.Patch(
            AccessTools.Method(typeof(AnimationSystem), "ViewOf"),
            postfix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(ChooseCarry)));
        context.Harmony.Patch(
            AccessTools.Method(typeof(World), "FillIdentity"),
            postfix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(ShowTravelRifle)));
    }

    internal static bool HasModRifle(CharacterCold cold) => cold.Fighter?.Crossbow?.Data.StringId is
        LasgunItems.LasgunId or LasgunItems.LasgunV2Id or RifleItems.BolterId or
        RifleItems.StillpiercerId or RifleItems.MeltaGunId;

    internal static bool RifleInHands(CharacterCold cold) =>
        HandHold.OfDrawn(cold.DrawnWeapon).Weapon == HandHold.OfCategory((int)WeaponCategory.Bow).Weapon;

    private static bool CanUseCarry(CharacterCold cold) =>
        HasModRifle(cold) && cold.Appearance is { Female: true } look && HasFemaleHumanMesh(look.BodyMesh) &&
        cold.CarriedBy.IsNone && cold.Carrying.IsNone && cold.Aboard is null && cold.WaterState != 3 &&
        cold.Medical is not ({ Incapacitated: true } or { Prone: true });

    private static bool IsLowReadyTravel(World world, CharacterId id, CharacterCold cold, in CharacterHot hot)
    {
        if (!CanUseCarry(cold) ||
            new Vector2(hot.Velocity.X, hot.Velocity.Z).LengthSquared() <= 0.25f)
            return false;

        var task = (CharacterTask)hot.Task;
        bool rangedTravelOrder = cold.IsPlayer && (cold.Orders & CharacterOrders.Ranged) != 0 &&
            task is CharacterTask.GoTo or CharacterTask.Follow;
        if (!rangedTravelOrder && !RifleInHands(cold) && !cold.RangedCombatMode) return false;
        if (task != CharacterTask.Attack || world.SystemOf<CombatSystem>() is not { } combat)
            return true;

        var state = combat.StateOf(id);
        var target = new CharacterId(state.TargetSlot, state.TargetGeneration);
        return !world.Characters.TryResolveNext(target, out int slot) ||
            world.Characters.Cold(slot)?.Medical is { Incapacitated: true };
    }

    private static void ShowTravelRifle(World __instance, CharacterSnapshot s, int i)
    {
        // Travel carry is presentation only. It does not enter the combat controller or affect targeting.
        if (__instance.Characters.Cold(i) is not { } cold ||
            (!CanUseFixedRifle(cold, __instance.Characters.Previous[i]) &&
             !IsLowReadyTravel(__instance, __instance.Characters.IdOf(i), cold, __instance.Characters.Previous[i]))) return;

        s.WeaponDrawn = true;
        s.RangedDrawn = true;
    }

    private static bool HasFemaleHumanMesh(string path) =>
        Path.GetFileName(path.Replace('\\', '/')).Equals("human_female.mesh", StringComparison.OrdinalIgnoreCase);

    private static void ChooseCarry(AnimationSystem __instance, World world, CharacterId id,
        CharacterCold cold, ref CombatView __result)
    {
        ref readonly var hot = ref world.Characters.Next[id.Slot];
        var motion = new Vector2(hot.Velocity.X, hot.Velocity.Z);
        var forward = new Vector2(MathF.Sin(hot.Yaw), MathF.Cos(hot.Yaw));
        if (cold.RangedCombatMode && cold.Fighter?.Crossbow?.Data.StringId == RifleItems.BolterId &&
            CanUseCarry(cold) && !cold.Crouched && (CharacterTask)hot.Task == CharacterTask.Attack &&
            __result.StumbleClip < 0 && Vector2.Dot(motion, forward) > 0.7071f * motion.Length())
            Advancing.GetValue(cold, static _ => new object());
        else
            Advancing.Remove(cold);
        if (fixedRifleTimes.Count > 0 && cold.Fighter?.Crossbow?.Data.StringId == RifleItems.BolterId)
        {
            if (__result.StumbleClip < 0 && CanUseFixedRifle(cold, hot))
                ChooseFixedRifle(__instance, world, id, cold, hot, ref __result);
            else
                TravelStates.Remove(cold);
            return;
        }
        if (!IsLowReadyTravel(world, id, cold, hot) || __result.StumbleClip >= 0) return;

        int clip = __instance.Library.IndexOfRecord(AnimationId);
        if (clip < 0 || (__instance.Rigs is { } rigs &&
            !rigs.Plays(cold.Appearance!, __instance.Library.Definitions[clip].Name))) return;

        LasgunMod.ClearRifleAim(id);
        double elapsed = world.Tick * (double)world.TickSeconds;
        __result = __result with { Technique = clip, Progress = (float)(elapsed % LoopSeconds / LoopSeconds) };
    }

    private static bool CanUseFixedRifle(CharacterCold cold, in CharacterHot hot) =>
        fixedRifleTimes.Count > 0 && cold.IsPlayer && cold.Fighter?.Crossbow?.Data.StringId == RifleItems.BolterId &&
        (cold.Orders & CharacterOrders.Ranged) != 0 && CanUseCarry(cold) && !cold.Crouched &&
        (CharacterTask)hot.Task is CharacterTask.Idle or CharacterTask.GoTo or CharacterTask.Follow;

    private static void ChooseFixedRifle(AnimationSystem system, World world, CharacterId id, CharacterCold cold,
        in CharacterHot hot, ref CombatView view)
    {
        var state = TravelStates.GetValue(cold, _ => new TravelState());
        // Use the step that pathing and collision actually allowed this tick.
        var step = hot.Position - world.Characters.Previous[id.Slot].Position;
        var velocity = new Vector2(step.X, step.Z) / (float)world.TickSeconds;
        string clip = IdleClip;
        double elapsed = (world.Tick - state.IdleStart) * (double)world.TickSeconds;
        float? progress = null;
        bool running = state.LastMove >= 0 && state.StopStart < 0;
        if (velocity.LengthSquared() > (running ? 0.16f : 0.36f) && (CharacterTask)hot.Task != CharacterTask.Idle)
        {
            float heading = MathF.Atan2(velocity.X, velocity.Y) - hot.Yaw;
            const float sector = MathF.PI / 4f;
            long ticks = world.Tick - state.LastMove;
            if (state.LastMove < 0 || ticks > 1 ||
                MathF.Abs(MathF.IEEERemainder(heading - state.Octant * sector, MathF.Tau)) > sector * 0.6f)
            {
                int octant = (int)MathF.Round(MathF.IEEERemainder(heading, MathF.Tau) / sector);
                state.Octant = (octant + Directions.Length) % Directions.Length;
            }
            clip = $"k40k_run_loop_{Directions[state.Octant]}";
            if (fixedRifleTimes.TryGetValue(clip, out float loopTime))
            {
                state.RunPhase = running && ticks >= 0
                    ? (state.RunPhase + ticks * world.TickSeconds / loopTime) % 1.0
                    : 0.0;
                progress = (float)state.RunPhase;
            }
            state.LastMove = world.Tick;
            state.StopStart = -1;
        }
        else if (state.LastMove >= 0)
        {
            if (state.StopStart < 0) state.StopStart = world.Tick;
            elapsed = (world.Tick - state.StopStart) * (double)world.TickSeconds;
            string stop = $"k40k_run_stop_{Directions[state.Octant]}_{(state.RunPhase >= 0.5 ? "rfoot" : "lfoot")}";
            const double settleSeconds = 0.45;
            if (fixedRifleTimes.TryGetValue(stop, out float stopTime) && elapsed < Math.Min(stopTime, settleSeconds))
            {
                clip = stop;
                progress = (float)(elapsed / Math.Min(stopTime, settleSeconds));
            }
            else
            {
                state.LastMove = -1;
                state.StopStart = -1;
                state.IdleStart = world.Tick;
                elapsed = 0;
            }
        }

        int index = system.Library.IndexOf(clip);
        if (index < 0 || !fixedRifleTimes.TryGetValue(clip, out float duration) ||
            (system.Rigs is { } rigs && !rigs.Plays(cold.Appearance!, clip))) return;

        LasgunMod.ClearRifleAim(id);
        view = view with { Technique = index, Progress = progress ?? (float)(elapsed % duration / duration), PlayRate = 1f };
    }

    internal static void ClearDefaultArmSwing(AnimationLibrary library, int technique,
        List<(int Index, float Weight)> lower, List<(int Index, float Weight)> upper)
    {
        if (technique < 0 || upper.Count == 0 || library.Definitions[technique].Id != AnimationId) return;

        // PickGait appends its default upper-body clips after the legs.
        lower.RemoveRange(lower.Count - upper.Count, upper.Count);
        upper.Clear();
    }
}
