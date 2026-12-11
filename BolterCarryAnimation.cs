using System.Numerics;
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
    private const string FittedCarryId = "24-Kenshi40K.mod";
    private const string CombatAimId = "25-Kenshi40K.mod";
    private const string FittedCarry = "k40k_stand_idle_loop";
    private const double FittedCarrySeconds = 299.0 / 30.0;
    internal static bool IsCarryClip(string name) => name is ClipName or FittedCarry;
    private const double LoopSeconds = 74.0 / 30.0;
    private const string FixedRifleSkeleton = "Bolter/kenshi40k-fixed-rifle-female.skeleton";
    private static readonly string?[] CombatClips =
    [
        null, "k40k_run_loop_fr", "k40k_run_loop_rr", "k40k_run_loop_br",
        null, "k40k_run_loop_bl", "k40k_run_loop_ll", "k40k_run_loop_fl"
    ];
    private const string FixedRifleFileId = "15-Kenshi40K.mod";
    private sealed class CombatGait
    {
        public string? Clip;
    }

    private static readonly ConditionalWeakTable<CharacterCold, CombatGait> CombatGaits = new();
    internal static string? CombatClip(CharacterCold cold) =>
        CombatGaits.TryGetValue(cold, out var gait) ? gait.Clip : null;

    public static void Register(ModDataContext data)
    {
        bool hasCombatGaits = RegisterCombatGaits(data);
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
                if (hasCombatGaits)
                    edit.References["animation files"].Add(new(FixedRifleFileId, 0, 0, 0));
            }
        }
    }

    private static bool RegisterCombatGaits(ModDataContext data)
    {
        if (!File.Exists(Path.Combine(data.Folder, FixedRifleSkeleton))) return false;

        var file = data.Add(FixedRifleFileId, FcsRecordType.AnimationFile, "Kenshi40K FixedRifle");
        file.Filenames["female animation"] = FixedRifleSkeleton;
        var carry = data.Add(FittedCarryId, FcsRecordType.Animation, "Kenshi40K Fitted Bolter Carry");
        carry.Ints["category"] = AnimationLibrary.RangedCategory;
        carry.Strings["layer"] = "upper";
        carry.Strings["anim name"] = FittedCarry;
        carry.Bools["loop"] = true;
        carry.Bools["override L arm"] = true;
        carry.Bools["override R arm"] = true;
        var aim = data.Add(CombatAimId, FcsRecordType.Animation, "Kenshi40K Bolter Combat Aim");
        aim.Ints["category"] = AnimationLibrary.RangedCategory;
        aim.Strings["layer"] = "upper";
        aim.Strings["anim name"] = data.Data.OfType(FcsRecordType.Animation)
            .FirstOrDefault(record => record.BaseName == AnimationLibrary.RangedAimRecord)
            ?.GetString("anim name") ?? AnimationLibrary.RangedAimRecord;
        aim.Bools["override L arm"] = true;
        aim.Bools["override R arm"] = true;
        for (int i = 0; i < CombatClips.Length; i++)
        {
            if (CombatClips[i] is not { } clip) continue;
            var animation = data.Add($"{16 + i}-Kenshi40K.mod", FcsRecordType.Animation, clip);
            animation.Ints["category"] = AnimationLibrary.RangedCategory;
            animation.Strings["layer"] = "lower";
            animation.Strings["anim name"] = clip;
            animation.Bools["loop"] = true;
            animation.Floats["play speed"] = 1f;
        }
        return true;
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
            !IsLowReadyTravel(__instance, __instance.Characters.IdOf(i), cold, __instance.Characters.Previous[i])) return;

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
        float ahead = Vector2.Dot(motion, forward);
        float side = Vector2.Dot(motion, new Vector2(forward.Y, -forward.X));
        string? combatClip = null;
        bool bolterTravel = cold.Fighter?.Crossbow?.Data.StringId == RifleItems.BolterId;
        bool combatAdvance = bolterTravel && cold.InCombat && cold.RangedCombatMode && RifleInHands(cold) &&
            CanUseCarry(cold) && !cold.Crouched && (CharacterTask)hot.Task == CharacterTask.Attack &&
            __result.StumbleClip < 0 && motion.Length() >= AnimationSystem.MovingSpeed;
        if (combatAdvance)
        {
            int direction = (int)MathF.Round(MathF.Atan2(side, ahead) / (MathF.PI / 4f));
            int octant = (direction + CombatClips.Length) % CombatClips.Length;
            combatClip = CombatClips[octant];
        }

        if (combatClip is not null)
            CombatGaits.GetValue(cold, static _ => new CombatGait()).Clip = combatClip;
        else
            CombatGaits.Remove(cold);
        if (combatAdvance && world.SystemOf<CombatSystem>() is { } combat)
        {
            var state = combat.StateOf(id);
            var target = new CharacterId(state.TargetSlot, state.TargetGeneration);
            if (world.Characters.TryResolveNext(target, out int slot) &&
                world.Characters.Cold(slot)?.Medical is { Incapacitated: false })
            {
                // The stock aim definition is full-body and suppresses PickGait.
                // Preserve its aim or shot phase on an upper-body definition.
                int nativeAim = __instance.Library.IndexOf(AnimationLibrary.RangedAimRecord);
                int upperAim = __instance.Library.IndexOfRecord(CombatAimId);
                if (upperAim >= 0 && (__result.Technique < 0 || __result.Technique == nativeAim))
                {
                    bool closing = __result.Technique < 0;
                    if (closing) LasgunMod.SetRifleAim(world, id, slot, cold);
                    __result = __result with
                    {
                        Technique = upperAim,
                        Progress = closing ? 0.5f : __result.Progress,
                        PlayRate = 1f
                    };
                }
                return;
            }
        }
        if (!IsLowReadyTravel(world, id, cold, hot) || __result.StumbleClip >= 0) return;

        int clip = __instance.Library.IndexOfRecord(bolterTravel ? FittedCarryId : AnimationId);
        if (clip < 0 || (__instance.Rigs is { } rigs &&
            !rigs.Plays(cold.Appearance!, __instance.Library.Definitions[clip].Name))) return;

        LasgunMod.ClearRifleAim(id);
        double elapsed = world.Tick * (double)world.TickSeconds;
        double duration = bolterTravel ? FittedCarrySeconds : LoopSeconds;
        __result = __result with { Technique = clip, Progress = (float)(elapsed % duration / duration), PlayRate = 1f };
    }

    internal static void ClearDefaultArmSwing(AnimationLibrary library, int technique,
        List<(int Index, float Weight)> lower, List<(int Index, float Weight)> upper)
    {
        if (technique < 0 || upper.Count == 0 ||
            library.Definitions[technique].Id is not (AnimationId or FittedCarryId or CombatAimId)) return;

        // PickGait appends its default upper-body clips after the legs.
        lower.RemoveRange(lower.Count - upper.Count, upper.Count);
        upper.Clear();
    }
}
