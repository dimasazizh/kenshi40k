using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;

namespace Kenshi40K;

internal sealed class LasgunBeam
{
    private const string BeamMesh = "kenshi40k-lasgun-beam.mesh";
    private const float FadeSeconds = 2f;
    private const int MaxBeams = 96;
    private static readonly ConcurrentQueue<Flash> Pending = new();
    private readonly List<Flash> visible = [];

    private readonly record struct Flash(int Id, Vector3 Start, Vector3 End, long FiredAt);

    public static void Install(ModContext context)
    {
        context.Harmony.Patch(
            AccessTools.Method(typeof(CombatSystem), "ApplyFire"),
            transpiler: new HarmonyMethod(typeof(LasgunBeam), nameof(ReplaceProjectileEnqueue)));
        var beam = new LasgunBeam();
        context.AddFrame(_ => beam.Draw(context));
    }

    private static IEnumerable<CodeInstruction> ReplaceProjectileEnqueue(IEnumerable<CodeInstruction> source)
    {
        var enqueue = AccessTools.Method(typeof(ProjectileFlight), nameof(ProjectileFlight.Add));
        var resolve = AccessTools.Method(typeof(LasgunBeam), nameof(ResolveShot));
        var instructions = source.ToList();
        int index = instructions.FindIndex(instruction => instruction.Calls(enqueue));
        if (index < 0) throw new InvalidOperationException("Meitou's ranged shot no longer enqueues a bolt in ApplyFire.");

        var call = instructions[index];
        var loadWorld = new CodeInstruction(OpCodes.Ldarg_1);
        loadWorld.labels.AddRange(call.labels);
        call.labels.Clear();
        instructions.InsertRange(index, [loadWorld, new CodeInstruction(OpCodes.Ldarg_0)]);
        call.opcode = OpCodes.Call;
        call.operand = resolve;
        return instructions;
    }

    private static void ResolveShot(ProjectileFlight flight, in Projectile shot, World world, CombatSystem combat)
    {
        if (world.Characters.Cold(shot.Shooter)?.Fighter?.Crossbow?.Data.StringId != LasgunItems.LasgunId)
        {
            flight.Add(shot);
            return;
        }

        // Use the engine's hull, terrain, friendly-fire and damage checks in the firing tick.
        var ray = shot;
        ray.Mesh = "";
        float length = ray.RangeLeft;
        if (length <= 0f) return;

        var segment = ray.Direction * length;
        float ground = SolidHits.Hit(world.Walkability, combat.Buildings, ray.Position,
            segment, RangedTuning.FlightTerrainStep, out _);
        float end = ground < 0f ? 1f : ground;
        float after = -1f;
        for (int pass = 0; pass < 4; pass++)
        {
            int victim = ProjectileFlight.FirstBody(world, ray, segment, length, after, ground, out float hit);
            if (victim < 0) break;

            bool intended = victim == ray.Target &&
                world.Characters.Previous[victim].Generation == ray.TargetGeneration;
            bool enemy = intended || combat.Hostile(world, ray.Shooter, ray.ShooterGeneration,
                ray.ShooterFaction, ray.Target, victim);
            if ((enemy || !ProjectileFlight.FriendPasses(world, combat, ray, victim)) &&
                combat.BoltHit(world, ray, victim, intended))
            {
                end = hit;
                break;
            }

            ray.Passed = victim;
            after = hit;
        }

        if (end > 0f)
        {
            Pending.Enqueue(new Flash(ray.Id, ray.Position, ray.Position + segment * end, Stopwatch.GetTimestamp()));
            while (Pending.Count > MaxBeams) Pending.TryDequeue(out _);
        }
    }

    private void Draw(ModContext context)
    {
        while (Pending.TryDequeue(out var flash)) visible.Add(flash);
        if (visible.Count > MaxBeams) visible.RemoveRange(0, visible.Count - MaxBeams);

        long now = Stopwatch.GetTimestamp();
        for (int index = visible.Count - 1; index >= 0; index--)
        {
            var flash = visible[index];
            float remaining = 1f - (float)Stopwatch.GetElapsedTime(flash.FiredAt, now).TotalSeconds / FadeSeconds;
            if (remaining <= 0f)
            {
                visible.RemoveAt(index);
                continue;
            }

            var axis = flash.End - flash.Start;
            var forward = Vector3.Normalize(axis);
            var up = MathF.Abs(forward.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY;
            float width = 0.38f * remaining * remaining;
            var transform = Matrix4x4.CreateScale(width, width, axis.Length()) *
                Matrix4x4.CreateWorld(flash.Start, -forward, up);
            context.Meshes.Draw($"lasgun-beam-{flash.Id}", [new(BeamMesh, transform)],
                new Vector3(remaining, 0.18f * remaining, 0.08f * remaining));
        }
    }
}
