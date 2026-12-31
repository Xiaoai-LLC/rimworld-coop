using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace RimCoop;

/// <summary>
/// Several players, and each sees the world as it was a moment ago: another one may have been faster, or somebody has died,
/// has got in, has been carried away. The game looks at that when it draws the button, or before it asks its question, and
/// then does it without looking again. Here is what it would have looked at.
/// </summary>
internal static partial class Specials
{
    static bool Able(object? who) => who is Pawn { Dead: false, Spawned: true };

    static readonly List<(long At, string Name, object?[] What)> latest = new();
    /// <summary>
    /// What takes away an amount, or costs something, can be done again as often as one likes, so the state of the world does not
    /// tell that two players meant the same thing. That it came twice within a moment does.
    /// </summary>
    static bool Again(string name, params object?[] what)
    {
        latest.RemoveAll(l => System.Diagnostics.Stopwatch.GetElapsedTime(l.At).TotalSeconds > 1.5);
        if (latest.Exists(l => l.Name == name && l.What.SequenceEqual(what))) return true;
        latest.Add((System.Diagnostics.Stopwatch.GetTimestamp(), name, what)); return false;
    }

    /// <summary>False: there is nothing left to do, and nobody has to be told.</summary>
    static bool InTime(Orders.Order order, object? self, object?[] args)
    {
        string name = order.Method.Name; var made = order.Method.DeclaringType?.DeclaringType;
        void Need(bool condition) { if (!condition) throw new RemoteHand.Refusal("RimCoop.Changed"); }
        switch (self)
        {
            // ---- the same thing done already
            case Building_TurretGun gun when name.Contains("b__71_0"): Need(gun.CanExtractShell); break;
            case Building_OutfitStand stand when name == nameof(Building_OutfitStand.TryDrop): Need(stand.innerContainer.Contains((Thing)args[0]!)); break;
            case Pawn_CarryTracker carry when name.Contains("GetGizmos"): Need(carry.CarriedThing is Pawn); break;
            case Pawn_RoyaltyTracker royalty when name == nameof(Pawn_RoyaltyTracker.RefundPermits): Need(royalty.GetFavor((Faction)args[1]!) >= (int)args[0]!); break;
            case CompLaunchable pod when name == nameof(CompLaunchable.TryLaunch): Need(pod.parent.Spawned && pod.CanLaunch().Accepted); break;
            case ITab_Pawn_Gear gear when name == "InterfaceDrop": Need(ThingOwnerUtility.GetAnyParent<Pawn>((Thing)args[0]!) == gear.SelPawnForGear); break;
            case Building_PodLauncher launcher when name.Contains("b__2_0"):
                Need(launcher.Spawned && GenConstruct.CanPlaceBlueprintAt(ThingDefOf.TransportPod, FuelingPortUtility.GetFuelingPortCell(launcher), ThingDefOf.TransportPod.defaultPlacingRot, launcher.Map).Accepted); break;
            case Building_GeneExtractor extractor when name.Contains("b__38_2"): Need(extractor.SelectedPawn != null && !extractor.Working); break;

            // A second waking would count as one that came too early.
            case Gene_Deathrest rest when name == nameof(Gene_Deathrest.Wake): return rest.pawn.health.hediffSet.HasHediff(HediffDefOf.Deathrest);
            // The ceremony has begun: beginning it again takes its people away from it, and it fails.
            case LordToil_BestowingCeremony_Wait wait when name == nameof(LordToil_BestowingCeremony_Wait.StartRitual): Need(wait.lord?.CurLordToil == wait); break;
            case HumanOvum ovum when name.Contains("b__3_1"): Need(ovum.fertilizingMan?.CurJob is { } job && job.def == JobDefOf.FertilizeOvum && job.GetTarget(TargetIndex.A).Thing == ovum); break;
            case WorldComponent_GravshipController landing when name == nameof(WorldComponent_GravshipController.AbortLanding): Need(landing.landingMap != null && landing.landingMarker is { Destroyed: false }); break;

            case Xenogerm germ when name.Contains("GetGizmos"): Need(germ.targetPawn != null); break;
            // The ship has left with the first of two targets. The second would wait in its list and send everybody away again on arrival.
            case ShipJob_Wait wait when name == nameof(ShipJob_Wait.Launch) || name.Contains("GetJobGizmos"):
                Need(wait.transportShip is { } ship && ship.curJob == wait && ship.ShipExistsAndIsSpawned && (!name.Contains("b__12_1") || ship.ShuttleComp.AllRequiredThingsLoaded)); break;

            // ---- taken down and packed, or on its way through the air
            // In somebody's hands. Called off there, it would leave nothing of its material.
            case UnfinishedThing half when name.Contains("GetGizmos"): Need(half.Spawned); break;
            case MonumentMarker marker: Need(marker.Spawned); break;
            // The game takes the thing out before it looks where to put it.
            // Fewer than what is on the list, or in there: the same number again, and it would be twice as many.
            case ITab_ContentsBase tab when name == "OnDropToLoadThing": Need(!Again(name, tab.SelThing, (args[0] as TransferableOneWay)?.things.FirstOrDefault(), args[1])); break;
            case ITab_ContentsBase tab and not ITab_ContentsMapPortal when name == "OnDropThing": Need(!Again(name, args[0], args[1]) && tab.SelThing is { Spawned: true } && args[0] is Thing held && tab.container.Contains(held) && held.stackCount >= (int)args[1]!); break;
            case CompFlickable or CompPower or CompTempControl or CompPlantPreventCutting when self is ThingComp { parent: { Spawned: false } }: Need(false); break;
            case CompTransporter transporter when name == nameof(CompTransporter.CancelLoad): Need(transporter.parent.Spawned && transporter.LoadingInProgressOrReadyToLaunch); break;
            case Building_BioferriteHarvester harvester when name.Contains("GetGizmos"): Need(harvester.Spawned); break;

            // ---- somebody or something else is inside by now
            case Building_GrowthVat vat when name == nameof(Building_GrowthVat.SelectEmbryo): Need(!vat.Working && vat.SelectedPawn == null && (vat.selectedEmbryo == null || vat.selectedEmbryo == args[0])); break;
            // Growing already: the game would have asked before it destroys the embryo.
            case Building_GrowthVat vat when name.Contains("b__86_6"): Need(!vat.Working); break;
            case HumanEmbryo embryo when name.Contains("b__11_2"): Need(embryo.implantTarget is not Building_GrowthVat into || into.selectedEmbryo == embryo && !into.innerContainer.Contains(embryo)); break;
            case Building_Enterable box when name == nameof(Building_Enterable.SelectPawn): Need(args[0] is Pawn { Dead: false } entering && box.CanAcceptPawn(entering).Accepted); break;

            // ---- belongs to somebody else, or is somewhere else
            // Has left with a caravan, or lies in a machine by now.
            case Pawn_JobTracker busy when name.StartsWith("TryTakeOrderedJob"): Need(busy.pawn.Spawned); break;
            case MechanitorControlGroup group when name == nameof(MechanitorControlGroup.Assign): Need(args[0] is Pawn { Dead: false } mech && mech.GetOverseer() == group.Tracker.Pawn && group.Tracker.controlGroups.Contains(group)); break;
            case Pawn_PlayerSettings settings when name == "set_AreaRestrictionInPawnCurrentMap": Need(args[0] is not Area area || settings.pawn.MapHeld == null || area.Map == settings.pawn.MapHeld); break;

            // The only bed for a prisoner has gone: nobody would be arrested, but the letter would be answered.
            case ChoiceLetter_AcceptCreepJoiner joiner when name.Contains("b__10_1"): Need(joiner.pawn.Spawned && Able(joiner.speaker) && CaptureUtility.CanArrest(joiner.speaker, joiner.pawn, out _)); break;
        }

        // Whoever is to do it is only a variable of the menu entry.
        foreach (string who in new[] { "selPawn", "hauler", "biosculptee" }) Need(Held(self, who) is not Pawn { Dead: true });

        if (made == typeof(LordJob_Ritual) && name.Contains("GetPawnGizmos")) Need(Inside<Pawn>(self) is { } leaving && Inside<LordJob_Ritual>(self) is { lord: { } ritual } && leaving.lord == ritual);
        if (made == typeof(LordJob_BestowingCeremony) && name.EndsWith("b__0")) Need(Inside<Pawn>(self) is { } guest && Inside<LordJob_Ritual>(self) is { lord: { } ceremony } && ceremony.ownedPawns.Contains(guest));
        // The question whether to do it was open for a while. Joining the caravan that he is in by now would be the end of it and of everybody there.
        if (made == typeof(Ability) && name.Contains("QueueCastingJob") && Inside<Ability>(self) is { } cast)
        {
            if (!cast.CanQueueCast) return false;
            if (Held(self, "target") is GlobalTargetInfo far) Need(cast.CanApplyOn(far) && (cast.EffectComps?.All(c => c.Valid(far)) ?? true));
        }
        if (made == typeof(CompPilotConsole) && name.Contains("StartChoosingDestination")) Need(Inside<CompPilotConsole>(self) is { engine: { Spawned: true } } && !WorldComponent_GravshipController.CutsceneInProgress);
        if (made == typeof(CompPushable)) Need(Held(self, "selPawn") is Pawn pusher && Able(pusher) && Inside<CompPushable>(self) is { canBePushed: true } push && pusher.CanReserve(push.parent) && pusher.CanReserve(((LocalTargetInfo)args[0]!).Cell));
        if (made == typeof(CompInteractableRocketswarmLauncher)) Need(Able(Held(self, "caster")));
        if (made == typeof(CompShuttle) && name.Contains("<CompFloatMenuOptions>")) Need(Held(self, "selPawn") is Pawn boarder && Able(boarder) && Inside<CompShuttle>(self) is { parent: { Spawned: true } } shuttle && shuttle.IsAllowedNow(boarder));
        if (made == typeof(CompUsable) && name.Contains("StartJob")) Need(Able(Held(self, "pawn")) && Inside<CompUsable>(self) is { parent: { Destroyed: false } });
        if (made == typeof(Building_GeneExtractor) && name.Contains("SelectPawn")) Need(Inside<Building_GeneExtractor>(self) is { } box2 && Held(self, "pawn") is Pawn { Dead: false } entering2 && box2.CanAcceptPawn(entering2).Accepted);
        if (made == typeof(Building_StylingStation) && name.Contains("b__1")) Need(Held(self, "selPawn") is Pawn dyer && Able(dyer) && JobGiver_OptimizeApparel.TryCreateRecolorJob(dyer, out _, dryRun: true));
        if (made == typeof(Building_Bed) && Held(self, "bedsToAffect") is List<Building_Bed> beds && beds.RemoveAll(b => !b.Spawned) > 0) Need(beds.Count > 0);
        // What is burnt has to come from somewhere, and has to fit in: the game trusts the slider.
        if (made == typeof(Building_PassengerShuttle) && name.Contains("b__2") && Inside<Building_PassengerShuttle>(self) is { } thirsty) args[0] = Fuel((int)args[0]!, thirsty.FuelInShuttle(), thirsty);
        if (made == typeof(Caravan) && name.Contains("GetRefuelGizmo")) { Need(Inside<Caravan>(self) is { Shuttle: not null }); var riding = Inside<Caravan>(self)!; args[0] = Fuel((int)args[0]!, CaravanShuttleUtility.FuelInCaravan(riding), riding.Shuttle); }
        // Left behind is destroyed, and what an amount is taken from is still there the second time.
        if (made == typeof(CaravanAbandonOrBanishUtility) && Held(self, "t") is { } left && left is Thing or TransferableImmutable)
        {
            var things = left is Thing single ? new List<Thing> { single } : ((TransferableImmutable)left).things;
            if (things.All(t => t == null || t.Destroyed)) return false;
            Need(Held(self, "caravan") is Caravan { Spawned: true } from && things.All(t => t is { Destroyed: false } && CaravanInventoryUtility.GetOwnerOf(from, t) != null));
            Need(!Again(name, things.Cast<object?>().Concat(args).ToArray()));
        }
        if (made == typeof(ITab_Pawn_FormingCaravan) && name.Contains("DoDropThing"))
        {
            if (Held(self, "singleThingForClosure") is Thing { ParentHolder: Pawn_InventoryTracker or Pawn_CarryTracker } part && args.Length > 0) args[0] = Math.Min((int)args[0]!, part.stackCount);
            Need(Inside<ITab_Pawn_FormingCaravan>(self)?.SelPawn?.GetLord()?.LordJob is LordJob_FormAndSendCaravan && !Again(name, Held(self, "singleThingForClosure"), Held(self, "thingDef"), args.ElementAtOrDefault(0)));
        }
        // An embryo remembers one woman or one vat only.
        var unborn = made == typeof(HumanEmbryo) && name.Contains("CanImplantFloatOption") ? Inside<HumanEmbryo>(self)
            : name == nameof(HealthCardUtility.CreateSurgeryBill) && args[1] == RecipeDefOf.ImplantEmbryo ? (args[3] as List<Thing>)?.OfType<HumanEmbryo>().FirstOrDefault() : null;
        if (unborn != null) Need((Held(self, "pawn") ?? args.ElementAtOrDefault(0)) is Pawn woman && !unborn.ImplantPawnValid(false) && !unborn.ImplantVatValid(false) && !woman.BillStack.Bills.Any(b => b.recipe == RecipeDefOf.ImplantEmbryo));
        if (name == nameof(HealthCardUtility.CreateSurgeryBill)) Need(args[0] is Pawn { MapHeld: not null });
        if (name is nameof(FoodUtility.IngestFromInventoryNow) or nameof(GeneUtility.GiveReimplantJob)) Need(args[0] is Pawn { Dead: false, jobs: not null });
        if (made == typeof(HumanOvum) || made == typeof(HaulSourceUtility)) Need(Held(self, "pawn") is not Pawn { Dead: true });
        if (made == typeof(Xenogerm) && name.Contains("SetTargetPawn")) Need(Able(Held(self, "newTarget")) && Inside<Xenogerm>(self) is { Destroyed: false });
        // The weapon was sold, or went with the other half of the caravan, while the question was open.
        if (made == typeof(WITab_Caravan_Gear) && name.Contains("AddEquipment"))
            Need(Held(self, "p") is Pawn { Dead: false } bearer && bearer.GetCaravan() is { } company && Held(self, "thingWithComps") is Thing { Destroyed: false } weapon && ThingOwnerUtility.GetAnyParent<Caravan>(weapon) == company);
        // Being loaded already, for the first of two. Whoever is to get in next does so all the same.
        if (name == nameof(TransporterUtility.InitiateLoading) && ((IEnumerable<CompTransporter>)args[0]!).Any(t => t.LoadingInProgressOrReadyToLaunch)) return false;
        if (name == nameof(CaravanFormingUtility.LateJoinFormingCaravan) && args[0] is Pawn late)
        {
            var with = CaravanFormingUtility.GetFormAndSendCaravanLord(late); if (with != null && with == args[1]) return false;
            Need(with == null && late.Spawned && Dialog_FormCaravan.AllSendablePawns(late.Map, reform: false).Contains(late));
        }
        // The caravan goes on while the order is on its way, perhaps to a place that belongs to somebody.
        var of = order.Method.DeclaringType;
        if (of == typeof(SettleInEmptyTileUtility) && name == nameof(SettleInEmptyTileUtility.Settle)) Need(TileFinder.IsValidTileForNewSettlement(((Caravan)args[0]!).Tile));
        if (made == typeof(SettleInEmptyTileUtility) && name.Contains("SetupCamp")) Need(Inside<Caravan>(self) is { } camper && SettleInEmptyTileUtility.CanCreateMapAt(camper.Tile) && !Find.WorldObjects.AnyMapParentAt(camper.Tile));
        if (of == typeof(SettleInExistingMapUtility) && name == nameof(SettleInExistingMapUtility.Settle)) Need(((Map)args[0]!).Parent.CanBeSettled.Accepted);
        if (name == nameof(CaravanShuttleUtility.LaunchShuttle) && args[0] is Caravan flying) Need(flying.Shuttle is { } own && CaravanInventoryUtility.GetOwnerOf(flying, own) != null);
        if (made == typeof(Dialog_StyleSelection))
        {
            var chosen = Find.IdeoManager.selectedStyleCategories ??= new List<StyleCategoryDef>();
            if (name.Contains("b__2") && (chosen.Count >= 3 || chosen.Contains((StyleCategoryDef)Held(self, "cat")!))) return false;
            if (name.Contains("b__1") && chosen.Contains((StyleCategoryDef)Held(self, "category")!)) return false;
        }
        if (name is nameof(Bill_Production.SetIncludeGroup) or nameof(Bill.SetStoreMode)) Need(!args.Any(a => a is SlotGroup { parent: Thing { Spawned: false } }));
        if (name == nameof(Blueprint_Build.ChangeStyleOfAllSelected)) Find.Selector.selected.RemoveAll(o => o is Thing { Spawned: false });
        // Bought already, and it would be paid for once more.
        if (order.FromMod && name == "BuyProject" && order.Method.DeclaringType is { FullName: "Rimatomics.Building_RimatomicsResearchBench" } bench)
        {
            dynamic research = AccessTools.Method(bench.Assembly.GetType("Rimatomics.DubUtils"), "GetResearch").Invoke(null, null)!, project = args[1]!;
            Need(!(bool)research.IsPurchased(project) && Find.Maps.Find(m => m.uniqueID == (int)args[0]!) is { } shop && TradeUtility.ColonyHasEnoughSilver(shop, (int)project.price));
        }
        return true;

        int Fuel(int count, float there, Building_PassengerShuttle shuttle)
        {
            int can = Mathf.FloorToInt(Mathf.Min(there, shuttle.MaxFuelLevel - shuttle.FuelLevel)); Need(can > 0);
            return Mathf.Min(count, can);
        }
    }
}
