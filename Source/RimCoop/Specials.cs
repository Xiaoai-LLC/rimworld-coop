using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace RimCoop;

/// <summary>What a single order needs besides being sent and done.</summary>
internal static partial class Specials
{
    internal static void Reset() => letters.Clear();

    static int look;
    /// <summary>The other player may have answered what this player has open.</summary>
    internal static void Frame()
    {
        if (++look % 20 != 0) return;
        foreach (var window in Find.WindowStack.windows.OfType<Dialog_GrowthMomentChoices>().ToList()) if (window.letter.choiceMade) window.Close(doCloseSound: false);
        foreach (var (window, letter) in letters.ToList())
            if (!Find.WindowStack.windows.Contains(window)) letters.Remove((window, letter));
            else if (!Find.LetterStack.letters.Contains(letter)) { letters.Remove((window, letter)); Find.WindowStack.TryRemove(window, doCloseSound: false); }
    }

    static readonly List<(Window Window, Letter Letter)> letters = new();
    /// <summary>Letters that are read again from the history are in no stack and can stay open.</summary>
    [HarmonyPatch(typeof(ChoiceLetter), nameof(ChoiceLetter.OpenLetter))]
    static class LetterOpened
    {
        static void Prefix(out int __state) => __state = Find.WindowStack.Count;
        static void Postfix(ChoiceLetter __instance, int __state)
        {
            if (Session.Stage is not (Stage.Playing or Stage.HostPlaying) || !Find.LetterStack.letters.Contains(__instance) || Find.WindowStack.Count <= __state) return;
            // These ask nothing. Who still reads them can go on.
            if (__instance is StandardLetter or NewQuestLetter or ChoiceLetter_EntityDiscovered) return;
            if (Find.WindowStack.windows.LastOrDefault(w => w is Dialog_NodeTree) is { } window) letters.Add((window, __instance));
        }
    }

    // ---- guest

    /// <summary>The guest's game has loaded the host's world.</summary>
    internal static void Joined() { DebugSettings.godMode = false; styles = StylesNow(); }

    /// <summary>What things cost depends on the difficulty and is worked out once.</summary>
    internal static void DifficultyMayDiffer()
    {
        foreach (var def in DefDatabase<ThingDef>.AllDefsListForReading) def.costListForDifficulty?.RecacheApplies();
        RecipeDefGenerator.ResetRecipeIngredientsForDifficulty();
    }

    internal static void BeforeSending(Orders.Order order, object? self, object?[] args)
    {
        // The key is only down here.
        if (self is Pawn_JobTracker && order.Method.Name == nameof(Pawn_JobTracker.TryTakeOrderedJob) && args.Length == 3) args[2] = args[2] is true || Intents.Queueing;
    }

    /// <summary>What the player should see at once, without waiting for the host.</summary>
    internal static void AfterSending(Orders.Order order, object? self, object?[] args)
    {
        switch (self)
        {
            case Pawn_WorkSettings work when order.Method.Name == nameof(Pawn_WorkSettings.SetPriority) && args[0] is WorkTypeDef type: work.priorities[type] = (int)args[1]!; work.workGiversDirty = true; break;
            case LetterStack stack when args is [Letter letter]: stack.letters.Remove(letter); break;
            case Building_TurretGun turret when order.Method.Name == nameof(Building_TurretGun.OrderAttack) && args[0] is LocalTargetInfo { IsValid: true } target && turret.AttackVerb is { } verb:
                float distance = (target.Cell - turret.Position).LengthHorizontal;
                if (distance >= verb.verbProps.EffectiveMinRange(target, turret) && distance <= verb.EffectiveRange) turret.forcedTarget = target;
                break;
            case CompLaunchable or ShipJob_Wait: CameraJumper.TryHideWorld(); break;
        }
        if (order.Method.Name == nameof(CaravanShuttleUtility.LaunchShuttle) || order.Method.Name == nameof(ShipJob_Wait.Launch)) Find.WorldTargeter.StopTargeting();
    }

    /// <summary>
    /// The game asks these only when the colonist has arrived, and then on the host's screen. The guest
    /// is asked before sending the colonist, and the answer is remembered with the job.
    /// </summary>
    internal static bool AskFirst(Pawn pawn, Job job, Action send)
    {
        string? question = null;
        if (job.def == JobDefOf.ActivateMonolith && Find.Anomaly.NextLevelDef == MonolithLevelDefOf.VoidAwakened) question = "VoidAwakeningConfirmationText".Translate();
        else if (job.def == JobDefOf.EnterCryptosleepCasket && job.targetA.Thing is Building_CryptosleepCasket { def.building.isPlayerEjectable: false } && pawn.Map.mapPawns.FreeColonistsSpawnedOrInPlayerEjectablePodsCount <= 1)
            question = "CasketWarning".Translate(pawn.Named("PAWN")).AdjustedFor(pawn);
        if (question == null) return false;
        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(question, send));
        return true;
    }

    // ---- host

    internal static T? Inside<T>(object? closure, int depth = 2) where T : class
    {
        if (closure is null or string or Def || depth < 0 || !closure.GetType().Name.Contains('<')) return closure as T;
        foreach (var field in Codec.Fields(closure.GetType())) if (!field.FieldType.IsValueType && Inside<T>(field.GetValue(closure), depth - 1) is { } found) return found;
        return null;
    }

    /// <summary>A variable of the method that made the closure, or of one around that.</summary>
    internal static object? Held(object? closure, string variable, int depth = 2)
    {
        if (closure == null || !closure.GetType().Name.Contains('<')) return null;
        foreach (var field in Codec.Fields(closure.GetType())) if (field.Name == variable) return field.GetValue(closure);
        if (depth > 0) foreach (var field in Codec.Fields(closure.GetType())) if (Held(field.GetValue(closure), variable, depth - 1) is { } found) return found;
        return null;
    }

    /// <summary>Whether a call for help is free was worked out when the guest's button was drawn.</summary>
    static bool CanPay(RoyalTitlePermitWorker worker, Pawn? caller, Faction? faction, bool free)
    {
        // For those of other mods see Conditions: some can be paid for in silver.
        if (worker.GetType().Assembly != typeof(RoyalTitlePermitWorker).Assembly) return true;
        if (caller?.royalty is not { } royalty || faction == null || royalty.GetPermit(worker.def, faction) is not { } permit) return false;
        bool ready = permit.LastUsedTick < 0 || GenTicks.TicksGame - permit.LastUsedTick >= worker.def.CooldownTicks;
        return ready || !free && royalty.GetFavor(faction) >= worker.def.royalAid.favorCost;
    }

    /// <summary>
    /// The host's game has gone on since the guest saw the button. Where the game's own code does not
    /// look again, this does. False: there is nothing left to do.
    /// </summary>
    internal static bool StillPossible(Orders.Order order, object? self, object?[] args)
    {
        string name = order.Method.Name; int now = Find.TickManager.TicksGame;
        void Need(bool condition) { if (!condition) throw new RemoteHand.Refusal("RimCoop.Changed"); }
        switch (self)
        {
            case LetterStack stack when name == nameof(LetterStack.RemoveLetter): return stack.letters.Contains((Letter)args[0]!);
            case Pawn_RoyaltyTracker royalty when name == nameof(Pawn_RoyaltyTracker.AddPermit): Need(((RoyalTitlePermitDef)args[0]!).AvailableForPawn(royalty.pawn, (Faction)args[1]!)); break;
            case Hediff_DeathRefusal refusal: Need(refusal.resurrectTimer.Finished); break;
            case CompMechCarrier carrier: Need(carrier.CanSpawn.Accepted); break;
            // Clicked twice before the first answer came.
            // The mark of somebody who has died would stay for good, and one on what is packed by now belongs to nothing.
            case Designator designator when name == nameof(Designator.DesignateThing):
            {
                var thing = (Thing)args[0]!; Need(thing is not Pawn { Dead: true } && thing.ParentHolder is not MinifiedThing && thing.MapHeld == designator.Map);
                return designator.CanDesignateThing(thing).Accepted;
            }
            case PawnColumnWorker_Designator column: Need(args[0] is Pawn { Dead: false, SpawnedOrAnyParentSpawned: true }); return column.GetDesignation((Pawn)args[0]!) == null;
            case BillStack stack when name == nameof(BillStack.AddBill) && args[0] is Bill_Medical { recipe: { } recipe } medical: return !Same(stack, recipe, medical.Part);
            case BillStack stack when name == nameof(BillStack.Delete): Need(stack.Bills.Contains((Bill)args[0]!)); break;
            case BillStack stack when name == nameof(BillStack.Reorder): { int at = stack.Bills.IndexOf((Bill)args[0]!); Need(at >= 0); at += (int)args[1]!; return at >= 0 && at < stack.Count; }
            case ChoiceLetter_RansomDemand ransom when name.Contains("b__5_0"): Need(Find.LetterStack.letters.Contains(ransom) && TradeUtility.ColonyHasEnoughSilver(ransom.map, ransom.fee)); break;
            // One of another mod may have gone already and still ask something.
            case ChoiceLetter letter when !order.FromMod: Need(Find.LetterStack.letters.Contains(letter)); break;
            case TradeRequestComp trade when name == nameof(TradeRequestComp.Fulfill): Need(trade.ActiveRequest && CaravanInventoryUtility.HasThings((Caravan)args[0]!, trade.requestThingDef, trade.requestCount, trade.PlayerCanGive)); break;
            case RoyalTitlePermitWorker_DropResources worker when name == nameof(RoyalTitlePermitWorker_DropResources.CallResourcesToCaravan): Need(((Pawn)args[0]!).GetCaravan() != null && CanPay(worker, (Pawn)args[0]!, (Faction)args[1]!, (bool)args[2]!)); break;
            case RoyalTitlePermitWorker_Targeted worker when name == nameof(ITargetingSource.OrderForceTarget) && worker.GetType().Assembly == typeof(RoyalTitlePermitWorker).Assembly: Need(CanPay(worker, worker.caller, Codec.Fields(worker.GetType()).First(f => f.FieldType == typeof(Faction)).GetValue(worker) as Faction, worker.free)); break;
            // The button of somebody who has just finished what they were doing. The game asks for the job without looking whether there is one.
            case PriorityWork work when name.Contains("GetGizmos") && work.pawn.CurJob == null: work.ClearPrioritizedWorkAndJobQueue(); return false;
            // Somebody else has given the other half of the bed to a believer of something else.
            case CompAssignableToPawn_Bed bed when name == nameof(CompAssignableToPawn.TryAssignPawn) && args[0] is Pawn { IsFreeman: true } sleeper: Need(!bed.IdeoligionForbids(sleeper)); break;
            case Quest quest when name == nameof(Quest.Accept): Need(quest.State == QuestState.NotYetAccepted); break;
            case ThingOwner owner when name == nameof(ThingOwner.TryDrop): Need(owner.Contains((Thing)args[0]!)); break;
        }
        if (!InTime(order, self, args)) return false;
        if (self is not (null or Letter or LetterStack) && self.GetType().Name.Contains('<') && order.Method.DeclaringType?.DeclaringType is { } around && typeof(ChoiceLetter).IsAssignableFrom(around) && Inside<Letter>(self) is { } asking) Need(Find.LetterStack.letters.Contains(asking));
        if (order.Method.DeclaringType?.DeclaringType == typeof(ChoiceLetter_GameEnded))
        {
            Need(Find.GameEnder.gameEnding && Find.GameEnder.CanSpawnNewWanderers());
            if (Find.WindowStack.IsOpen<Dialog_ChooseNewWanderers>()) { Screens.Tell(Screens.Target, "Notice", "RimCoop.HostDecides"); return false; }
        }
        if (self is Building_ShipComputerCore) Need(!ShipCountdown.CountingDown);
        if (order.Method.DeclaringType == typeof(PawnBanishUtility) && args[0] is Pawn sent) Need(!sent.Dead && (sent.Faction == Faction.OfPlayer || sent.HostFaction == Faction.OfPlayer)
            // Two players each send one of the last two away, and nobody is left to lead the caravan.
            && (sent.GetCaravan() is not { } home || home.PawnsListForReading.Any(p => p != sent && home.IsOwner(p))));
        if (name is "Named" or "NameGravship") Need(!SharedDialogs.TooLateToName(RemoteHand.Who));
        // The slider was open while something was carried in, and has kept a row of the list before that.
        if (name == "OnDropToLoadThing" && args[0] is TransferableOneWay row)
        {
            var rows = Find.Selector.SingleSelectedThing switch { MapPortal portal => portal.leftToLoad, ThingWithComps holder => holder.GetComp<CompTransporter>()?.leftToLoad, _ => null };
            if (rows?.Contains(row) != true) { args[0] = rows?.Find(r => r.things.Exists(row.things.Contains)); Need(args[0] != null); }
        }
        if (name == nameof(HealthCardUtility.CreateSurgeryBill) && args[0] is Pawn animal && args[1] == RecipeDefOf.Sterilize) return !animal.BillStack.Bills.Exists(b => b.recipe == RecipeDefOf.Sterilize);
        if (name == nameof(HealthCardUtility.CreateSurgeryBill) && args[0] is Pawn patient && args[1] is RecipeDef { } surgery && args[2] is BodyPartRecord part && patient.BillStack != null) return !Same(patient.BillStack, surgery, part);
        if (self != null && order.Method.DeclaringType?.DeclaringType == typeof(FactionDialogMaker) && name.Contains("RequestAICoreQuest"))
            Need(Inside<Map>(self) is { } payer && TradeUtility.ColonyHasEnoughSilver(payer, 1500) && !PlayerItemAccessibilityUtility.ItemStashHas(ThingDefOf.AIPersonaCore) && !Again(name));
        if (self != null && order.Method.DeclaringType?.DeclaringType == typeof(FactionDialogMaker) && Inside<Faction>(self) is { } faction)
        {
            if (name.Contains("RequestOrbitalTrader")) Need(faction.lastOrbitalTraderRequestTick + 900000 <= now);
            else if (name.Contains("RequestTrader")) Need(faction.lastTraderRequestTick + 240000 <= now);
            // The question is asked with the holder's present heir in mind; one search for another at a time.
            else if (name.Contains("RoyalHeirChangeCandidates")) Need(Held(self, "negotiator") is not Pawn holder || !Find.QuestManager.QuestsListForReading.Any(q => q.root == QuestScriptDefOf.ChangeRoyalHeir && q.State == QuestState.Ongoing && q.PartsListForReading.Any(p => p is QuestPart_ChangeHeir { done: false } change && change.holder == holder)));
        }
        if (order.Method.DeclaringType?.DeclaringType == typeof(RoyalTitlePermitWorker_CallShuttle) && name.Contains("CallShuttleToCaravan"))
            Need(Inside<RoyalTitlePermitWorker>(self) is { } permit && CanPay(permit, Held(self, "caller") as Pawn, Held(self, "faction") as Faction, Held(self, "free") is true));
        // Closing the window twice before the first answer came, or both players with the same trader.
        if (name == nameof(TradeUtility.ReceiveQuestFromTrader)) return ((Pawn)args[0]!).mindState.hasQuest;
        if (name == nameof(FactionDialogMaker.CallForAid)) Need(((Faction)args[1]!).lastMilitaryAidRequestTick + 60000 <= now);
        return true;
    }

    /// <summary>
    /// The game takes the old blueprint away when the button is pressed, and expects that nobody makes a new one before the
    /// place is chosen. With two of them for the same furniture its lists break. Whoever chooses last decides.
    /// </summary>
    [HarmonyPatch(typeof(Designator_Install), nameof(Designator_Install.DesignateSingleCell))]
    static class PlacedAgain
    {
        static void Prefix(Designator_Install __instance, bool __runOriginal)
        {
            if (__runOriginal && Session.Stage == Stage.HostPlaying && __instance.MiniToInstallOrBuildingToReinstall is { } thing) InstallBlueprintUtility.CancelBlueprintsFor(thing);
        }
    }

    /// <summary>After the host has done it.</summary>
    internal static void Done(Orders.Order order, object? self, object?[] args)
    {
        foreach (var arg in args)
        {
            if (arg is CaravanArrivalAction or TransportersArrivalAction) RemoteOpen.Mark(arg);
            if (arg is Job { ability: { } ability }) ability.needToRecacheWarmupMotes = true;
        }
        if (order.Method.Name is "Named" or "NameGravship") SharedDialogs.Named();
        if (order.Method.DeclaringType?.DeclaringType == typeof(Dialog_StyleSelection)) StylesChanged();
        if (self is Difficulty) DifficultyMayDiffer();
    }

    /// <summary>A value that others have worked something out from.</summary>
    internal static void Stored(FieldInfo field)
    {
        if (field.DeclaringType == typeof(Difficulty) && field.FieldType == typeof(bool) || field.Name == nameof(Storyteller.difficultyDef)) DifficultyMayDiffer();
        if (field.Name != nameof(Pawn_PlayerSettings.displayOrder)) return;
        Find.ColonistBar.MarkColonistsDirty(); MainTabWindowUtility.NotifyAllPawnTables_PawnsChanged();
    }

    static string styles = "";
    internal static string StylesShown => styles;
    static string StylesNow() => string.Join(",", Find.IdeoManager.selectedStyleCategories?.Select(c => c.defName) ?? Array.Empty<string>());
    /// <summary>Which look is chosen for the colony decides what the build menu shows.</summary>
    internal static void StylesChanged()
    {
        string now = StylesNow(); if (now == styles) return;
        styles = now;
        if (Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo is { } ideo) { ideo.style.ResetStylesForThingDef(); ideo.RecachePossibleBuildables(); }
        foreach (var category in DefDatabase<DesignationCategoryDef>.AllDefsListForReading) category.DirtyCache();
    }

    static bool Same(BillStack stack, RecipeDef recipe, BodyPartRecord? part) => stack.Bills.Exists(b => b is Bill_Medical medical && medical.recipe == recipe && medical.Part == part);

    /// <summary>Choices that the game makes up when a letter is first opened have to be the same for both.</summary>
    internal static void BeforeSnapshot()
    {
        foreach (var letter in Find.LetterStack.letters.OfType<ChoiceLetter_GrowthMoment>()) letter.TrySetChoices();
        // Otherwise each game makes up its own name when it loads one without.
        foreach (var policy in ((IEnumerable<Policy>)Current.Game.outfitDatabase.AllOutfits).Concat(Current.Game.drugPolicyDatabase.AllPolicies).Concat(Current.Game.foodRestrictionDatabase.AllFoodRestrictions).Concat(Current.Game.readingPolicyDatabase.AllReadingPolicies))
            if (policy.label.NullOrEmpty()) policy.label = "UnnamedPolicy".CanTranslate() ? "UnnamedPolicy".Translate().ToString() : "Policy " + policy.id;
        OwnNumbers(Current.Game.outfitDatabase.AllOutfits); OwnNumbers(Current.Game.drugPolicyDatabase.AllPolicies);
        OwnNumbers(Current.Game.foodRestrictionDatabase.AllFoodRestrictions); OwnNumbers(Current.Game.readingPolicyDatabase.AllReadingPolicies);
    }

    /// <summary>In an old colony all policies can have the number 0, and only the names tell them apart. Everybody who follows one points to the policy itself, so it can get another number.</summary>
    static void OwnNumbers<T>(List<T> policies) where T : Policy
    {
        var taken = new HashSet<int>(); int last = policies.Count == 0 ? 0 : policies.Max(p => p.id);
        foreach (var policy in policies) if (!taken.Add(policy.id)) taken.Add(policy.id = ++last);
    }
}

/// <summary>
/// Only while the player's interface runs can a change be the player's wish. The engine runs the contents of
/// windows, menus and tabs apart from the rest: a click goes to them before, and they are drawn after it.
/// </summary>
[HarmonyPatch]
internal static class InterfaceRuns
{
    static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)); yield return AccessTools.Method(typeof(Window), "InnerWindowOnGUI"); }
    static void Prefix(out bool __state) { __state = Orders.Interface; Orders.Interface = true; }
    static void Finalizer(bool __state) => Orders.Interface = __state;
}

/// <summary>Working out what to show also tidies up: reservations, targets that are gone, faces. That is the host's business, and it must not use up random numbers.</summary>
[HarmonyPatch]
internal static class OnlyLooking
{
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions));
        yield return AccessTools.Method(typeof(ColonistBar), "CheckRecacheEntries");
        yield return AccessTools.Method(typeof(LetterStack), nameof(LetterStack.LetterStackUpdate));
        yield return AccessTools.Method(typeof(HumanEmbryo), "EnsureImplantTargetValid");
        yield return AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(HumanOvum), nameof(HumanOvum.GetGizmos)));
    }
    static void Prefix(out bool __state) { __state = Session.IsReplica; if (!__state) return; Orders.Muted++; Rand.PushState(); }
    static void Finalizer(bool __state) { if (!__state) return; Orders.Muted--; Rand.PopState(); }
}

[HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob))]
internal static class AskBeforeGoing
{
    static bool asked;
    [HarmonyPriority(Priority.First + 100)]
    static bool Prefix(Pawn_JobTracker __instance, Job __0, JobTag? __1, bool __2, ref bool __result)
    {
        if (asked || !Orders.Catches || !Orders.Interface || Orders.Muted > 0) return true;
        if (!Specials.AskFirst(__instance.pawn, __0, () => { asked = true; try { __instance.TryTakeOrderedJob(__0, __1, __2); } finally { asked = false; } })) return true;
        __result = true;
        return false;
    }
}

/// <summary>The guest takes something off a list of things to load, by how many it saw there. Meanwhile some may have been loaded.</summary>
[HarmonyPatch(typeof(Transferable), nameof(Transferable.ForceTo))]
internal static class NoLessThanNothing { static void Prefix(Transferable __instance, ref int __0) { if (__0 < 0 && RemoteHand.Active && __instance is TransferableOneWay) __0 = 0; } }

[HarmonyPatch(typeof(ChoiceLetter_GrowthMoment), "TrySetChoices")]
internal static class HostChooses { static bool Prefix() => !Session.IsReplica; }

[HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter), typeof(Letter), typeof(string), typeof(int), typeof(bool))]
internal static class ChooseEarly { static void Postfix(Letter __0) { if (Session.Stage == Stage.HostPlaying && __0 is ChoiceLetter_GrowthMoment letter) letter.TrySetChoices(); } }

/// <summary>The heater looks for the heat it makes and starts some when there is none.</summary>
[HarmonyPatch(typeof(Comp_AtmosphericHeater), "Condition", MethodType.Getter)]
internal static class NoNewHeat
{
    static GameCondition_UnnaturalHeat? shown;
    static bool Prefix(Comp_AtmosphericHeater __instance, ref GameCondition_UnnaturalHeat __result)
    {
        if (!Session.IsReplica || __instance.parent.Map.gameConditionManager.GetActiveCondition(GameConditionDefOf.UnnaturalHeat) != null) return true;
        __result = shown ??= new GameCondition_UnnaturalHeat { def = GameConditionDefOf.UnnaturalHeat, uniqueID = -1 };
        return false;
    }
}

[HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.TryRemoveDesignation))]
internal static class KeepMarks { static bool Prefix() => Orders.Muted == 0; }

/// <summary>Developer tools change the world in ways nobody could send.</summary>
[HarmonyPatch(typeof(Prefs), nameof(Prefs.DevMode), MethodType.Getter)]
internal static class NoDevMode { static void Postfix(ref bool __result) { if (Session.Stage is Stage.Loading or Stage.Playing) __result = false; } }

/// <summary>The guest's world is incomplete in ways that only matter when it is loaded as a game of its own.</summary>
[HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame))]
internal static class NoGuestSaves
{
    static bool Prefix()
    {
        if (!Session.IsReplica) return true;
        Messages.Message("RimCoop.HostSaves".Translate(), MessageTypeDefOf.RejectInput, historical: false);
        return false;
    }
}

/// <summary>The history is the host's; a line about a button of this player does not belong there.</summary>
[HarmonyPatch(typeof(Messages), nameof(Messages.Message), typeof(Message), typeof(bool))]
internal static class NotHistorical { static void Prefix(ref bool __1) { if (Session.IsReplica) __1 = false; } }

/// <summary>Planning a route stops time, which the host's speed would undo at once.</summary>
[HarmonyPatch(typeof(WorldRoutePlanner), "ShouldStop", MethodType.Getter)]
internal static class PlanWhileRunning { static bool Prefix(WorldRoutePlanner __instance, ref bool __result) { if (!Session.IsReplica) return true; __result = !__instance.active || !WorldRendererUtility.WorldSelected; return false; } }

/// <summary>Things that vanish while the host acts for the guest were not selected on the host's screen.</summary>
[HarmonyPatch(typeof(MainTabsRoot), nameof(MainTabsRoot.Notify_SelectedObjectDespawned))]
internal static class KeepTabs { static bool Prefix() => !RemoteHand.Active; }

/// <summary>Lessons are for the player at this screen.</summary>
[HarmonyPatch(typeof(TutorUtility), "DoModalDialogIfNotKnownInner")]
internal static class NoRemoteLessons { static bool Prefix() => !RemoteHand.Active; }

/// <summary>What the guest started goes on after a loading screen, still for the guest.</summary>
[HarmonyPatch]
internal static class LongOrders
{
    static IEnumerable<MethodBase> TargetMethods() => AccessTools.GetDeclaredMethods(typeof(LongEventHandler)).Where(m => m.Name == nameof(LongEventHandler.QueueLongEvent) && m.GetParameters()[0].ParameterType == typeof(Action));
    static void Prefix(ref Action __0) { if (RemoteHand.Active && RemoteHand.Who is { } who && __0 is { } action) __0 = () => RemoteHand.Continue(who, action); }

    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.ExecuteWhenFinished))]
    static class AndThen { static void Prefix(ref Action __0) { if (RemoteHand.Active && RemoteHand.Who is { } who && __0 is { } action && Upkeep.GoesOn(action)) __0 = () => RemoteHand.Continue(who, action); } }
}

// ---- sliders on buttons: they remember where the player put them and do not look at the value again

[HarmonyPatch(typeof(Gizmo_Slider), nameof(Gizmo_Slider.GizmoOnGUI))]
internal static class SliderFollows
{
    static void Prefix(Gizmo_Slider __instance)
    {
        if (Session.Stage is not (Stage.Playing or Stage.HostPlaying) || !__instance.initialized || !__instance.IsDraggable || __instance.DraggingBar) return;
        __instance.targetValuePct = Mathf.Clamp(__instance.Target, __instance.DragRange.min, __instance.DragRange.max);
    }
}

[HarmonyPatch(typeof(MechCarrierGizmo), nameof(MechCarrierGizmo.GizmoOnGUI))]
internal static class CarrierSliderFollows
{
    static void Prefix(MechCarrierGizmo __instance) { if (Session.Stage is Stage.Playing or Stage.HostPlaying && !MechCarrierGizmo.draggingBar) __instance.targetValue = __instance.lastTargetValue = (float)__instance.carrier.maxToFill / __instance.carrier.Props.maxIngredientCount; }
}

[HarmonyPatch(typeof(PsychicEntropyGizmo), nameof(PsychicEntropyGizmo.GizmoOnGUI))]
internal static class PsyfocusSliderFollows
{
    static void Prefix(PsychicEntropyGizmo __instance) { if (Session.Stage is Stage.Playing or Stage.HostPlaying && !PsychicEntropyGizmo.draggingBar) __instance.targetValue = __instance.lastTargetValue = __instance.tracker.TargetPsyfocus; }
}

// ---- several colonists sent to one box: the game gives each a place and looks at who has one already

/// <summary>The host will reserve these places in a moment; until then the guest's game has to know that they are taken.</summary>
[HarmonyPatch]
internal static class PlacesPromised
{
    static readonly Dictionary<Pawn, (IntVec3 Cell, float At)> promised = new();
    internal static void Reset() => promised.Clear();

    [HarmonyPatch(typeof(FloatMenuOptionProvider_DraftedMove), nameof(FloatMenuOptionProvider_DraftedMove.PawnGotoAction)), HarmonyPostfix]
    static void Promise(Pawn __1, IntVec3 __2) { if (Session.IsReplica) promised[__1] = (__2, Time.realtimeSinceStartup); }

    [HarmonyPatch(typeof(PawnDestinationReservationManager), nameof(PawnDestinationReservationManager.CanReserve)), HarmonyPostfix]
    static void Taken(IntVec3 __0, Pawn __1, ref bool __result)
    {
        if (!__result || promised.Count == 0 || !Session.IsReplica) return;
        foreach (var (pawn, (cell, at)) in promised) if (cell == __0 && pawn != __1 && Time.realtimeSinceStartup - at < 1.5f) { __result = false; return; }
    }
}
