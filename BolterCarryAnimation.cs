using System.Numerics;
using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Combat;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Movement;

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

        foreach (var race in data.Data.OfType(FcsRecordType.Race))
        {
            if (HasFemaleHumanMesh(race.GetPath("female mesh")))
                data.Edit(race.StringId).References["animation files"] = [new(FileId, 0, 0, 0)];
        }
    }

    public static void Install(ModContext context) => context.Harmony.Patch(
        AccessTools.Method(typeof(AnimationSystem), "ViewOf"),
        postfix: new HarmonyMethod(typeof(BolterCarryAnimation), nameof(ChooseCarry)));

    private static bool HasFemaleHumanMesh(string path) =>
        Path.GetFileName(path.Replace('\\', '/')).Equals("human_female.mesh", StringComparison.OrdinalIgnoreCase);

    private static void ChooseCarry(AnimationSystem __instance, World world, CharacterId id,
        CharacterCold cold, ref CombatView __result)
    {
        if (__result.StumbleClip >= 0 ||
            cold.Fighter?.Crossbow?.Data.StringId != RifleItems.BolterId ||
            cold.DrawnWeapon != HandHold.OfCategory((int)WeaponCategory.Bow).Weapon ||
            cold.Appearance is not { Female: true } look || !HasFemaleHumanMesh(look.BodyMesh) ||
            !cold.CarriedBy.IsNone || cold.WaterState == 3 ||
            cold.Medical is { Incapacitated: true } or { Prone: true })
        {
            return;
        }

        var velocity = world.Characters.Next[id.Slot].Velocity;
        if (new Vector2(velocity.X, velocity.Z).LengthSquared() <= 0.25f) return;

        int stockAim = __instance.Library.IndexOf(AnimationLibrary.RangedAimRecord);
        if (__result.Technique >= 0 && (__result.Technique != stockAim || __result.Progress >= 0.5f)) return;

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
