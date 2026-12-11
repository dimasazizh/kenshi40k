using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Characters;
using Meitou.Game.Rendering.Characters;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace Kenshi40K;

public sealed partial class LasgunMod
{
    private readonly record struct RifleAim(Vector3 Point, Vector3 Muzzle, long ShotUntil);
    private static readonly ConcurrentDictionary<CharacterId, RifleAim> RifleAims = new();

    private static void InstallRifleAim(ModContext context)
    {
        context.Harmony.Patch(AccessTools.Method(typeof(CombatSystem), "Aim"),
            prefix: new HarmonyMethod(typeof(LasgunMod), nameof(AimAtOpponent)));
        context.Harmony.Patch(AccessTools.Method(typeof(CombatSystem), "ChooseMode"),
            postfix: new HarmonyMethod(typeof(LasgunMod), nameof(ClearInactiveAim)));
        context.Harmony.Patch(AccessTools.Method(typeof(CharacterRenderer), "Repose"),
            transpiler: new HarmonyMethod(typeof(LasgunMod), nameof(ApplyRifleAimDuringRepose)));
    }

    private static void AimAtOpponent(World world, int i, int t, CharacterCold cold)
    {
        var table = world.Characters;
        ref var next = ref table.Next[i];
        var target = table.Previous[t].Position;
        FaceOpponent(ref next, cold, target);
        SetRifleAim(world, table.IdOf(i), t, cold);
    }

    internal static void SetRifleAim(World world, CharacterId id, int targetSlot, CharacterCold cold)
    {
        if (StyleFor(cold.Fighter?.Crossbow?.Data.StringId) is not { } style) return;
        if (RifleAims.TryGetValue(id, out var shot) && world.Tick <= shot.ShotUntil) return;
        var table = world.Characters;
        var target = table.Previous[targetSlot].Position;
        RifleAims[id] = new RifleAim(target + Vector3.UnitY * CombatSystem.AimHeightOf(table.Cold(targetSlot)), style.Muzzle, -1);
    }

    private static void ClearInactiveAim(World world, int i, ref CombatSlot s, bool fighting)
    {
        if (!s.Ranged || !fighting || s.RangedState == (byte)RangedStates.Closing)
            ClearRifleAim(world.Characters.IdOf(i));
    }

    internal static void ClearRifleAim(CharacterId id) => RifleAims.TryRemove(id, out _);

    private static IEnumerable<CodeInstruction> ApplyRifleAimDuringRepose(IEnumerable<CodeInstruction> source)
    {
        var pose = AccessTools.Method(typeof(PoseScratch), nameof(PoseScratch.Pose),
            [typeof(BodyShapeData), typeof(ReadOnlySpan<ActiveLayer>), typeof(Span<Matrix4x4>),
                typeof(BonePose), typeof((float, float)), typeof(bool)]);
        var replacement = AccessTools.Method(typeof(LasgunMod), nameof(PoseAndAimRifle));
        var instructions = source.ToList();
        int index = instructions.FindIndex(instruction => instruction.Calls(pose));
        if (index < 0) throw new InvalidOperationException("CharacterRenderer.Repose no longer calls the expected Pose overload.");

        var loadLive = new CodeInstruction(OpCodes.Ldarg_1);
        loadLive.labels.AddRange(instructions[index].labels);
        instructions[index].labels.Clear();
        instructions[index].opcode = OpCodes.Call;
        instructions[index].operand = replacement;
        instructions.Insert(index, loadLive);
        return instructions;
    }

    private static void PoseAndAimRifle(PoseScratch scratch, BodyShapeData? shape, ReadOnlySpan<ActiveLayer> layers,
        Span<Matrix4x4> skin, BonePose? overrides, (float Neck, float Head) pitch, bool unitMovement,
        ref CharacterRenderer.Live live)
    {
        scratch.Pose(shape, layers, skin, overrides, pitch, unitMovement);
        if (!live.RangedDrawn || live.WeaponsHidden || overrides is not null || live.Anchor is not null) return;

        float carryWeight = 0f;
        float legacyCarryWeight = 0f;
        foreach (var layer in layers)
        {
            if (BolterCarryAnimation.IsCarryClip(layer.Def.Clip.Name))
            {
                carryWeight += layer.Weight;
                if (layer.Def.Clip.Name == BolterCarryAnimation.ClipName)
                    legacyCarryWeight += layer.Weight;
            }
        }

        // CharacterFeed.DrawKey stores the world epoch in the top byte.
        long key = (live.Key & 0x00ff_ffff_ffff_ffffL) - 1;
        var id = new CharacterId((int)(key >> 32), unchecked((int)key));
        bool aiming = RifleAims.TryGetValue(id, out var aim) && carryWeight < 1f;
        if (!aiming && carryWeight <= 0f) return;

        var rig = scratch.Rig;
        if (rig.Handle("Bip01 Spine2") is not { } chest || rig.Handle("Bip01 Prop2") is not { } rifle) return;
        var pivot = scratch.DerivedPosition[chest];
        var bore = Vector3.Transform(Vector3.UnitY, scratch.DerivedRotation[rifle]);
        var turn = Quaternion.Identity;

        if (legacyCarryWeight > 0f)
        {
            // Keep the reference arm motion, but lower the entire grip when the sampled barrel
            // rises above the carry angle. Rotating both hands and the weapon keeps them aligned.
            var level = new Vector3(bore.X, 0f, bore.Z);
            float levelLength = level.Length();
            float pitchFromLevel = MathF.Atan2(bore.Y, levelLength);
            const float maximumCarryPitch = -28f * (MathF.PI / 180f);
            if (levelLength > 0.01f && pitchFromLevel > maximumCarryPitch)
            {
                var axis = Vector3.Cross(Vector3.UnitY, level / levelLength);
                turn = Quaternion.CreateFromAxisAngle(axis, (pitchFromLevel - maximumCarryPitch) * Math.Min(legacyCarryWeight, 1f));
            }
        }

        if (aiming && Matrix4x4.Invert(live.World, out var modelFromWorld))
        {
            var muzzle = scratch.TagTransform(rifle, Matrix4x4.CreateTranslation(aim.Muzzle)).Translation;
            var target = Vector3.Transform(aim.Point, modelFromWorld);
            var correction = AimCorrection(bore, muzzle, pivot, target);
            // Whole-body facing handles large turns. Only apply a small residual to the torso.
            float angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(correction.W), 0f, 1f));
            const float maxLean = 20f * MathF.PI / 180f;
            float blend = (1f - carryWeight) * Math.Min(1f, maxLean / Math.Max(angle, 0.001f));
            turn = Quaternion.Slerp(Quaternion.Identity, correction, blend) * turn;
        }

        if (turn == Quaternion.Identity) return;

        // Rotate the chest, both arms and the rifle together to preserve the two-handed grip.
        for (int bone = 0; bone < rig.BoneCount; bone++)
        {
            int parent = bone;
            while (parent >= 0 && parent != chest && parent != rifle) parent = rig.Parent[parent];
            if (parent < 0) continue;
            scratch.DerivedPosition[bone] = pivot + Vector3.Transform(scratch.DerivedPosition[bone] - pivot, turn);
            scratch.DerivedRotation[bone] = turn * scratch.DerivedRotation[bone];
            skin[bone] = scratch.Offset(bone);
        }
    }

    private static Quaternion AimCorrection(Vector3 bore, Vector3 muzzle, Vector3 pivot, Vector3 target)
    {
        var turn = Quaternion.Identity;
        // Turning the chest moves the muzzle too. Refine the alignment from that new position.
        for (int iteration = 0; iteration < 3; iteration++)
        {
            var line = target - (pivot + Vector3.Transform(muzzle - pivot, turn));
            if (line.LengthSquared() < 1e-4f) return Quaternion.Identity;
            var forward = Vector3.Transform(bore, turn);
            var direction = Vector3.Normalize(line);
            float dot = Vector3.Dot(forward, direction);
            if (dot < -0.9999f)
            {
                var axis = Vector3.Cross(forward, MathF.Abs(forward.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
                turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI) * turn;
            }
            else
            {
                var correction = Quaternion.Normalize(new Quaternion(Vector3.Cross(forward, direction), 1f + dot));
                turn = Quaternion.Normalize(correction * turn);
            }
        }

        return turn;
    }
}
