using System.Numerics;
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
    private const double LoopSeconds = 74.0 / 30.0;

    public static void Register(ModDataContext data)
    {
        if (!File.Exists(Path.Combine(data.Folder, Skeleton))) return;

        var file = data.Add(FileId, FcsRecordType.AnimationFile, "Kenshi40K Bolter Carry");
        file.Filenames["female animation"] = Skeleton;

        var animation = data.Add(AnimationId, FcsRecordType.Animation, "Kenshi40K Bolter Low Ready");
        animation.Ints["category"] = AnimationLibrary.RangedCategory;
        animation.Strings["layer"] = "upper";
        animation.Strings["anim name"] = "kenshi40k_bolter_lowready_female";
        animation.Bools["loop"] = true;
        animation.Bools["override L arm"] = true;
        animation.Bools["override R arm"] = true;

        foreach (var race in data.Data.OfType(FcsRecordType.Race))
        {
            if (HasFemaleHumanMesh(race.GetPath("female mesh")))
                data.Edit(race.StringId).References["animation files"] = [new(FileId, 0, 0, 0)];
        }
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

    private static bool IsTravelTask(in CharacterHot hot) =>
        (CharacterTask)hot.Task is CharacterTask.GoTo or CharacterTask.Follow;

    private static bool TravelWithRifle(CharacterCold cold, in CharacterHot hot) =>
        cold.IsPlayer && (cold.Orders & CharacterOrders.Ranged) != 0 && IsTravelTask(hot) &&
        new Vector2(hot.Velocity.X, hot.Velocity.Z).LengthSquared() > 0.25f && CanUseCarry(cold);

    internal static bool IsLowReadyTravel(World world, CharacterId id, CharacterCold cold, in CharacterHot hot)
    {
        if (TravelWithRifle(cold, hot)) return true;
        if ((!RifleInHands(cold) && !cold.RangedCombatMode) ||
            new Vector2(hot.Velocity.X, hot.Velocity.Z).LengthSquared() <= 0.25f || !CanUseCarry(cold))
            return false;

        // Combat mode and the last ranged pose can outlive the target.
        if (!cold.InCombat || world.SystemOf<CombatSystem>() is not { } combat) return true;
        var state = combat.StateOf(id);
        var target = new CharacterId(state.TargetSlot, state.TargetGeneration);
        return !world.Characters.TryResolveNext(target, out int slot) ||
            world.Characters.Cold(slot)?.Medical is { Incapacitated: true };
    }

    private static void ShowTravelRifle(World __instance, CharacterSnapshot s, int i)
    {
        // Travel carry is presentation only. It does not enter the combat controller or affect targeting.
        if (__instance.Characters.Cold(i) is not { } cold ||
            !TravelWithRifle(cold, __instance.Characters.Previous[i])) return;

        s.WeaponDrawn = true;
        s.RangedDrawn = true;
    }

    private static bool HasFemaleHumanMesh(string path) =>
        Path.GetFileName(path.Replace('\\', '/')).Equals("human_female.mesh", StringComparison.OrdinalIgnoreCase);

    private static void ChooseCarry(AnimationSystem __instance, World world, CharacterId id,
        CharacterCold cold, ref CombatView __result)
    {
        if (__result.StumbleClip >= 0 || !CanUseCarry(cold)) return;

        ref readonly var hot = ref world.Characters.Next[id.Slot];
        var velocity = hot.Velocity;
        if (new Vector2(velocity.X, velocity.Z).LengthSquared() <= 0.25f) return;

        bool drawn = RifleInHands(cold);
        // Move and follow orders can take over while the previous combat pose is still active.
        if (IsLowReadyTravel(world, id, cold, hot))
        {
            // Repose applies procedural aiming after the animation layers have been sampled.
            LasgunMod.ClearRifleAim(id);
        }
        else
        {
            if (!drawn || cold.Fighter?.Crossbow?.Data.StringId != RifleItems.BolterId) return;
            int stockAim = __instance.Library.IndexOf(AnimationLibrary.RangedAimRecord);
            if (__result.Technique >= 0 && (__result.Technique != stockAim || __result.Progress >= 0.5f)) return;
        }

        int clip = __instance.Library.IndexOfRecord(AnimationId);
        if (clip < 0) return;

        double elapsed = world.Tick * (double)world.TickSeconds;
        __result = __result with { Technique = clip, Progress = (float)(elapsed % LoopSeconds / LoopSeconds) };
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
