using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop;

/// <summary>
/// Help that a title gives, called to a caravan. All who hold the same permit share one object of the game, and drawing their
/// buttons writes into it whether the call is free: what stays there is true for the one who was drawn last. So this
/// remembers it for the one whose button was pressed.
/// </summary>
internal static class PermitButton
{
    static (RoyalTitlePermitWorker_Targeted Worker, Pawn Pawn, bool Free)? pressed;

    /// <summary>Guest: a button is about to do what it does.</summary>
    internal static void Press(object? closure)
    {
        pressed = null;
        if (closure == null || !closure.GetType().Name.Contains('<') || Specials.Inside<RoyalTitlePermitWorker_Targeted>(closure) is not { } worker) return;
        if (Specials.Held(closure, "pawn") is not Pawn pawn || pawn.GetCaravan() == null || Specials.Held(closure, "faction") is not Faction faction || pawn.royalty?.GetPermit(worker.def, faction) is not { } permit) return;
        worker.free = permit.LastUsedTick < 0 || GenTicks.TicksGame - permit.LastUsedTick >= worker.def.CooldownTicks;
        pressed = (worker, pawn, worker.free);
    }

    /// <summary>Guest: an order is about to be written. The buttons may have been drawn again since, above all behind a question.</summary>
    internal static void Restore(object? self, object?[] args)
    {
        if (pressed is not { } was || (self as RoyalTitlePermitWorker ?? Specials.Inside<RoyalTitlePermitWorker>(self)) != was.Worker) return;
        if (!ReferenceEquals(self, was.Worker)) { if (Specials.Held(self, "pawn") == was.Pawn) was.Worker.free = was.Free; return; }
        // The game's own call hands it over as well.
        if (self is RoyalTitlePermitWorker_DropResources && args.Length == 3 && args[0] == was.Pawn && args[2] is bool) args[2] = was.Free;
    }
}
