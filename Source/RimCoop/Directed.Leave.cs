using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimCoop;

/// <summary>The colony is given up while the player's own shuttle stands there, and there is no map left.</summary>
internal static partial class Directed
{
    static void LeavePrepare()
    {
        Setup("shuttle", () => { var made = Build("PassengerShuttle", "shuttle"); RimCoopMod.Say("ships: " + string.Join(", ", Find.TransportShipManager.AllTransportShips.Select(s => $"{s.def} started {s.started} ship {s.shipThing}"))); });
        Setup("caravan", () =>
        {
            var near = new List<PlanetTile>(); Find.WorldGrid.GetTileNeighbors(map.Tile, near);
            var people = new List<Pawn> { Colonist(), Colonist() }; foreach (var pawn in people) Find.WorldPawns.PassToWorld(pawn, PawnDiscardDecideMode.KeepForever);
            CaravanMaker.MakeCaravan(people, Faction.OfPlayer, near.First(t => !Find.World.Impassable(t)), addToWorldPawnsIfNotAlready: true);
        });
    }

    static IEnumerable<Case> LeaveCases()
    {
        yield return new("RimWorld.Planet.SettlementAbandonUtility::Abandon", () => { Click(map.Parent, "AbandonCommand"); Confirm(); }, () => Find.Maps.Count == 0, 40f);
        yield return new("host: goes on without a map", () => { }, () => !Find.TransportShipManager.AllTransportShips.Any(), 10f);
    }
}
