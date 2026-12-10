using System.Reflection.Emit;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Player;

namespace Kenshi40K;

internal static class ForcedRangedMode
{
    // Meitou publishes the full order flags to the HUD. Use an unassigned bit for the third state.
    private const CharacterOrders Forced = (CharacterOrders)256;
    private const CharacterOrders RangedFlags = CharacterOrders.Ranged | Forced;

    public static void Install(ModContext context)
    {
        var harmony = context.Harmony;
        harmony.Patch(AccessTools.Method(typeof(Orders), "Apply"),
            prefix: new HarmonyMethod(typeof(ForcedRangedMode), nameof(CycleRanged)));
        harmony.Patch(AccessTools.Method(typeof(OrdersPanel), "BindOrders"),
            postfix: new HarmonyMethod(typeof(ForcedRangedMode), nameof(ColourRangedText)));
        harmony.Patch(AccessTools.Method(typeof(CombatSystem), "ChooseMode"),
            transpiler: new HarmonyMethod(typeof(ForcedRangedMode), nameof(KeepRangedUnderThreat)));
    }

    private static bool CycleRanged(World world, SimCommand command)
    {
        if (command is not OrdersCommand { Order: CharacterOrders.Ranged } order) return true;

        var table = world.Characters;
        var recipients = order.Characters.Count > 0 ? order.Characters : world.Player.Selection.ToArray();
        CharacterOrders? next = order.On switch
        {
            true => CharacterOrders.Ranged,
            false => CharacterOrders.None,
            null => null
        };

        foreach (var id in recipients)
        {
            if (!table.TryResolveNext(id, out int slot) || table.Cold(slot) is not { IsPlayer: true } cold) continue;
            next ??= (cold.Orders & RangedFlags) switch
            {
                RangedFlags => CharacterOrders.None,
                CharacterOrders.Ranged => RangedFlags,
                _ => CharacterOrders.Ranged
            };
            cold.Orders = (cold.Orders & ~RangedFlags) | next.Value;
        }

        return false;
    }

    private static void ColourRangedText(UiBindings b, CharacterSnapshot? lead)
    {
        if (lead is null || (lead.Orders & RangedFlags) != RangedFlags) return;

        foreach (var (name, action) in b.Actions)
        {
            if (action != "meitou:order.Ranged") continue;
            var properties = b.Properties.TryGetValue(name, out var current)
                ? new Dictionary<string, string>(current)
                : new Dictionary<string, string>();
            properties["TextColour"] = "ff4040";
            b.Properties[name] = properties;
        }
    }

    private static IEnumerable<CodeInstruction> KeepRangedUnderThreat(IEnumerable<CodeInstruction> instructions)
    {
        var threat = AccessTools.Method(typeof(CombatSystem), nameof(CombatSystem.ImmediateThreat));
        var replacement = AccessTools.Method(typeof(ForcedRangedMode), nameof(ShouldSwitchForThreat));
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(threat))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
    }

    private static bool ShouldSwitchForThreat(CombatSystem combat, World world, int slot) =>
        world.Characters.Cold(slot) is not { IsPlayer: true } cold ||
        (cold.Orders & RangedFlags) != RangedFlags
            ? combat.ImmediateThreat(world, slot)
            : false;
}
