using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Game;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace Kenshi40K;

internal sealed class CombatMovement : ITickSystem, IStateHashed
{
    private const double DoubleClickSeconds = 0.35;
    private const float DoubleClickRadius = 12f;
    private const float BackpedalSpeed = 0.6f;
    private const float ForwardAndSidewaysSpeed = 0.7f;
    private const float RifleStrafeCap = 0.60f;
    private const float RifleBackpedalCap = 0.55f;
    private static readonly ConditionalWeakTable<PlayerInterface, MoveGesture> Gestures = new();
    // OrderGiver can clone the move while filtering recipients. A shared empty Points map survives that copy.
    private static readonly IReadOnlyDictionary<CharacterId, Vector3> CombatOrderMarker =
        new Dictionary<CharacterId, Vector3>();

    private readonly Dictionary<CharacterId, Reposition> moves = new();
    private readonly Dictionary<MoveOrder, MoveOrder?> ordinaryMoves = new(ReferenceEqualityComparer.Instance);
    private readonly List<CharacterId> ended = new();

    private sealed class MoveGesture
    {
        public World? World;
        public long ClickAt;
        public Vector2 Pixel;
        public IReadOnlyList<CharacterId> Selection = [];
        public bool KeepCombat;
    }

    private sealed class Reposition(CharacterId target, Vector3 point)
    {
        public CharacterId Target { get; } = target;
        public Vector3 Point { get; } = point;
        public bool Started { get; set; }
        public int PathRetries { get; set; }
    }

    public static void Install(ModContext context)
    {
        context.AddSystem("combat-movement", _ => new CombatMovement(), SystemAnchor.Before(StandardParts.Pursuit));
        var harmony = context.Harmony;
        harmony.Patch(AccessTools.Method(typeof(PlayerInterface), nameof(PlayerInterface.Move)),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(MarkPlayerMove)));
        harmony.Patch(AccessTools.Method(typeof(MovementSystem), "GiveMove", [typeof(World), typeof(MoveOrder)]),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(KeepAttackOrders)));
        harmony.Patch(AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.Inputs)),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(KeepCombatOnReposition)));
        harmony.Patch(AccessTools.Method(typeof(PursuitSystem), "Pursue"),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(KeepRepositionPath)));
        harmony.Patch(AccessTools.Method(typeof(MovementSystem), "PathSpeed"),
            postfix: new HarmonyMethod(typeof(CombatMovement), nameof(AdjustCombatMoveSpeed)));
        harmony.Patch(AccessTools.Method(typeof(MovementSystem), "StepBody"),
            prefix: new HarmonyMethod(typeof(CombatMovement), nameof(SlowCombatStep)));
        harmony.Patch(AccessTools.Method(typeof(AnimationSystem), "PickGait"),
            postfix: new HarmonyMethod(typeof(CombatMovement), nameof(UseRifleTravelGait)));
    }

    internal static void ConfigureShotAnimations(ModDataContext data)
    {
        foreach (var record in data.Data.OfType(FcsRecordType.Animation))
        {
            if (record.Name is AnimationLibrary.RangedAimRecord or AnimationLibrary.RangedReloadRecord)
                data.Edit(record.StringId).Strings["layer"] = "upper";
        }
    }

    private static void UseRifleTravelGait(AnimationSystem __instance, CharacterCold cold, in AnimationStance stance,
        int technique, float speed, List<(int Index, float Weight)> lower, List<(int Index, float Weight)> upper,
        ref int legs, float legsShare)
    {
        BolterCarryAnimation.ClearDefaultArmSwing(__instance.Library, technique, lower, upper);
        if (!stance.Combat || legsShare <= 0 || MathF.Abs(speed) < AnimationSystem.MovingSpeed ||
            !cold.RangedCombatMode || cold.Fighter?.Crossbow is null) return;

        // Use the travel gait during rifle movement. Keep the existing strafe and upper-body layers.
        upper.Clear(); // PickGait already copied any upper clips to the combined list.
        var walking = stance with { Combat = false, Right = HandHold.Empty };
        __instance.Library.Movement(AnimationArea.Lower, MathF.Abs(speed), walking, upper);
        if (upper.Count == 0) return;

        for (int k = 0; k < upper.Count; k++)
            upper[k] = (upper[k].Index, upper[k].Weight * legsShare);
        lower.RemoveRange(0, legs);
        lower.InsertRange(0, upper);
        legs = upper.Count;
    }

    private static bool MarkPlayerMove(PlayerInterface __instance, Vector3 target, bool queued)
    {
        var world = __instance.Session.World;
        var gesture = Gestures.GetValue(__instance, _ => new MoveGesture());
        if (queued || world.Player.InstantMove)
        {
            gesture.ClickAt = 0;
            gesture.KeepCombat = false;
            return true;
        }

        if (!__instance.Steering || gesture.World != world)
        {
            long now = Stopwatch.GetTimestamp();
            var selection = __instance.SelectedIds();
            bool doubleClick = gesture.World == world && gesture.ClickAt != 0 &&
                Stopwatch.GetElapsedTime(gesture.ClickAt, now).TotalSeconds <= DoubleClickSeconds &&
                Vector2.DistanceSquared(gesture.Pixel, __instance.Mouse) <= DoubleClickRadius * DoubleClickRadius &&
                gesture.Selection.SequenceEqual(selection);
            gesture.World = world;
            gesture.ClickAt = doubleClick ? 0 : now;
            gesture.Pixel = __instance.Mouse;
            gesture.Selection = selection;
            gesture.KeepCombat = !doubleClick;
        }

        // Held-right steering reissues Move each tick. Those updates inherit the click's mode.
        if (!gesture.KeepCombat) return true;
        __instance.Say(new MoveOrder([], target) { Tick = world.Tick, Points = CombatOrderMarker });
        return false;
    }

    private static bool KeepAttackOrders(World world, ref MoveOrder order)
    {
        if (order.Queued || world.SystemOf<CombatMovement>() is not { } movement) return true;

        var table = world.Characters;
        var selection = order.Characters.Count > 0 ? order.Characters : world.Player.Selection.ToArray();
        if (!ReferenceEquals(order.Points, CombatOrderMarker) || world.SystemOf<CombatSystem>() is not { } combat)
        {
            foreach (var id in selection) movement.Cancel(world, id);
            return true;
        }

        var fighters = new List<CharacterId>();
        var targets = new List<CharacterId>();
        var slots = new List<int>();
        var ordinary = new List<CharacterId>();
        foreach (var id in selection)
        {
            var state = combat.StateOf(id);
            var enemy = new CharacterId(state.TargetSlot, state.TargetGeneration);
            if (CanReposition(table, id, enemy, out int slot))
            {
                fighters.Add(id);
                targets.Add(enemy);
                slots.Add(slot);
            }
            else
            {
                movement.Cancel(world, id);
                ordinary.Add(id);
            }
        }

        if (fighters.Count == 0) return true;
        var points = MovementSystem.MovePoints(world, slots, order.Target);
        for (int i = 0; i < fighters.Count; i++)
        {
            var id = fighters[i];
            if (!movement.moves.TryGetValue(id, out var current) ||
                current.Target != targets[i] || current.Point != points[i])
            {
                movement.moves[id] = new Reposition(targets[i], points[i]);
            }
        }

        var forwarded = ordinary.Count == 0 ? null : order with { Characters = ordinary };
        movement.ordinaryMoves[order] = forwarded;
        if (forwarded is null) return false;
        order = forwarded;
        return true;
    }

    private static void KeepCombatOnReposition(World world, ref IReadOnlyList<SimCommand> commands)
    {
        if (world.SystemOf<CombatMovement>() is not { } movement || movement.ordinaryMoves.Count == 0) return;

        // CombatSystem normally disengages everyone named by a move, even when MovementSystem skipped it.
        var filtered = new List<SimCommand>(commands.Count);
        foreach (var command in commands)
        {
            if (command is not MoveOrder move || !movement.ordinaryMoves.TryGetValue(move, out var forwarded))
                filtered.Add(command);
            else if (forwarded is not null)
                filtered.Add(forwarded);
        }
        movement.ordinaryMoves.Clear();
        commands = filtered;
    }

    public void Schedule(World world)
    {
        if (moves.Count == 0 || world.SystemOf<CombatSystem>() is not { } combat) return;
        var table = world.Characters;
        ended.Clear();
        foreach (var (id, move) in moves)
        {
            var state = combat.StateOf(id);
            if (state.TargetSlot != move.Target.Slot || state.TargetGeneration != move.Target.Generation ||
                !CanReposition(table, id, move.Target, out int slot))
            {
                ended.Add(id);
                continue;
            }

            var cold = table.Cold(slot)!;
            ref var next = ref table.Next[slot];
            var destination = new Vector2(move.Point.X, move.Point.Z);
            var position = new Vector2(next.Position.X, next.Position.Z);
            bool stoppedShort = (next.Flags & (ushort)MoveFlags.AnyPath) == 0 &&
                (Vector2.DistanceSquared(position, destination) > MovementSystem.FinalArrive * MovementSystem.FinalArrive ||
                    MathF.Abs(next.Position.Y - move.Point.Y) > MovementSystem.ArriveRadius);
            bool retry = move.Started && (cold.PathFailed || stoppedShort) && move.PathRetries < 2;
            if (retry && next.TaskTime > 0)
                next.TaskTime -= world.StepSeconds(slot);

            if (!move.Started || retry && next.TaskTime <= 0)
            {
                if (move.Started) move.PathRetries++;
                DropPath(ref next, cold);
                next.Goal = destination;
                cold.GoalHeight = move.Point.Y;
                cold.GoalHeightAt = next.Goal;
                cold.ArriveWithin = 0;
                cold.PathFailed = false;
                next.Flags |= (ushort)MoveFlags.NeedPath;
                move.Started = true;
            }

            cold.FaceSlot = move.Target.Slot;
            cold.CombatRunning = false;
            if (cold.Steer is { } steer) steer.Active = false;
            var facing = table.Previous[move.Target.Slot].Position - next.Position;
            if (facing.X * facing.X + facing.Z * facing.Z > 1e-4f)
                next.Yaw = MathF.Atan2(facing.X, facing.Z);
        }

        foreach (var id in ended) Cancel(world, id);
    }

    private static bool CanReposition(CharacterTable table, CharacterId id, CharacterId target, out int slot) =>
        table.TryResolveNext(id, out slot) && table.Next[slot].Task == (byte)CharacterTask.Attack &&
        table.Cold(slot) is { IsPlayer: true, InCombat: true, InSomething: HeldState.None,
            Bashing: null, CarriedBy.IsNone: true, Aboard: null, Medical.Incapacitated: false } &&
        table.TryResolveNext(target, out int enemy) &&
        table.Cold(enemy) is { Medical.Incapacitated: false, CarriedBy.IsNone: true, IsImprisoned: false };

    private void Cancel(World world, CharacterId id)
    {
        if (!moves.Remove(id, out var move) ||
            !world.Characters.TryResolveNext(id, out int slot) ||
            world.Characters.Cold(slot) is not { } cold)
        {
            return;
        }

        ref var next = ref world.Characters.Next[slot];
        if (next.Task == (byte)CharacterTask.Attack)
        {
            cold.FaceSlot = -1;
            if (!move.Started || next.Goal == new Vector2(move.Point.X, move.Point.Z))
                DropPath(ref next, cold);
        }
    }

    private static void DropPath(ref CharacterHot next, CharacterCold cold)
    {
        next.Flags &= (ushort)~MoveFlags.AnyPath;
        next.PathCursor = 0;
        next.TaskTime = 0;
        cold.PathRequest = 0;
    }

    private static bool KeepRepositionPath(World world, CharacterTable table, int i) =>
        world.SystemOf<CombatMovement>()?.moves.ContainsKey(table.IdOf(i)) != true;

    private static void AdjustCombatMoveSpeed(MovementSystem __instance, World world, int i,
        in CharacterHot p, in CharacterHot n, CharacterCold cold, ref float __result)
    {
        if (world.SystemOf<CombatMovement>() is not { } movement ||
            !movement.moves.ContainsKey(world.Characters.IdOf(i)) ||
            n.PathCursor >= cold.Path.Length)
        {
            return;
        }

        byte mode = cold.ModeOverride ?? cold.RunSpeed;
        float speed = cold.SpeedOverride > 0 ? cold.SpeedOverride : MathF.Min(n.MaxSpeed, SpeedMode.Cap(mode, n.WalkSpeed));
        if (mode == SpeedMode.Group && cold.SpeedOverride <= 0)
            speed = MathF.Min(speed, __instance._groupSpeeds.Of(world, i, cold, p.Position));

        __result = speed;
    }

    private static void SlowCombatStep(World world, int i, in CharacterHot p, in CharacterHot n,
        CharacterCold cold, ref MovementSystem.StepState s)
    {
        if (cold.InCombat && BolterCarryAnimation.HasModRifle(cold) &&
            (cold.RangedCombatMode || BolterCarryAnimation.RifleInHands(cold)))
        {
            var rifleFacing = new Vector2(MathF.Sin(n.Yaw), MathF.Cos(n.Yaw));
            float forward = Math.Clamp(Vector2.Dot(s.Dir, rifleFacing), -1f, 1f);
            float directionCap = forward < 0f
                ? RifleStrafeCap + (RifleBackpedalCap - RifleStrafeCap) * -forward
                : RifleStrafeCap + (1f - RifleStrafeCap) * forward * forward;
            float walkingSpeed = n.WalkSpeed > 0f ? n.WalkSpeed : n.MaxSpeed * 0.5f;
            // Both steering and paths reach StepBody after acceleration. Cap their actual travel here.
            s.Speed = MathF.Min(s.Speed, walkingSpeed * directionCap);
            return;
        }

        if (world.SystemOf<CombatMovement>() is not { } movement ||
            !movement.moves.TryGetValue(world.Characters.IdOf(i), out var move)) return;

        // Apply once after steering, braking and acceleration, to the speed used for actual travel.
        var facing = world.Characters.Previous[move.Target.Slot].Position - p.Position;
        bool backwards = s.Dir.X * facing.X + s.Dir.Y * facing.Z < 0;
        s.Speed *= backwards ? BackpedalSpeed : ForwardAndSidewaysSpeed;
    }

    public void Hash(ref StateHasher hasher)
    {
        foreach (var (id, move) in moves.OrderBy(pair => pair.Key.Slot).ThenBy(pair => pair.Key.Generation))
        {
            hasher.Add(id);
            hasher.Add(move.Target);
            hasher.Add(move.Point);
            hasher.Add(move.Started);
            hasher.Add(move.PathRetries);
        }
    }
}
