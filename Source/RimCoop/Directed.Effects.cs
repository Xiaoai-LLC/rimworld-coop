using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace RimCoop;

/// <summary>What is seen and heard only for a moment. The host does each of these in the middle of a tick, somewhere its own camera does not look.</summary>
internal static partial class Directed
{
    static IntVec3 EffectsCell(int x, int z) => map.Center + new IntVec3(x - 15, 0, z - 55);
    static readonly Queue<Action> effectsTicks = new(); static float effectsPain;
    /// <summary>In each of the next ticks.</summary>
    static Action? effectsEach; static int effectsEachLeft;
    static void EffectsFor(int ticks, Action act) { effectsEach = act; effectsEachLeft = ticks; }

    /// <summary>In the next tick, as if the game itself had done it.</summary>
    static void EffectsDo(string what, Action<Thing?> act) => HostDoes("fx " + what, on => effectsTicks.Enqueue(() => act(on)));
    static void EffectsInTick() { if (effectsEachLeft-- > 0) effectsEach!(); while (effectsTicks.TryDequeue(out var act)) try { act(); } catch (Exception e) { RimCoopMod.Say("DIRECT SETUP effects: " + e); } }

    static Pawn EffectsPawn(string mark, int x, int z, string? weapon = null)
    {
        var pawn = Mark(Colonist(), mark); GenSpawn.Spawn(pawn, EffectsCell(x, z), map); pawn.apparel.DestroyAll(); pawn.equipment.DestroyAllEquipment(); pawn.drafter.Drafted = true; pawn.drafter.FireAtWill = false; pawn.skills.GetSkill(SkillDefOf.Shooting).Level = 20;
        if (weapon != null) { var kind = ThingDef.Named(weapon); pawn.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(kind, kind.MadeFromStuff ? GenStuff.DefaultStuffFor(kind) : null)); }
        return pawn;
    }
    static Thing EffectsWall(string mark, int x, int z) { var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel); wall.SetFactionDirect(Faction.OfPlayer); return Mark(GenSpawn.Spawn(wall, EffectsCell(x, z), map), mark); }

    static Map EffectsBelow()
    {
        var below = PocketMapUtility.GeneratePocketMap(new IntVec3(50, 1, 50), MapGeneratorDefOf.Undercave, null, map);
        foreach (var pawn in below.mapPawns.AllPawnsSpawned.ToList()) pawn.Destroy();
        foreach (var cell in CellRect.CenteredOn(below.Center, 8)) { foreach (var thing in cell.GetThingList(below).ToList()) if (thing.def.destroyable) thing.Destroy(); below.roofGrid.SetRoof(cell, null); below.fogGrid.Unfog(cell); }
        foreach (var cell in CellRect.CenteredOn(below.Center, 8)) below.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete);
        return below;
    }

    static void EffectsReady()
    {
        EffectsHook();
        new Harmony("rimcoop.directed.effects").Patch(AccessTools.Method(typeof(Map), nameof(Map.MapPreTick)), prefix: new HarmonyMethod(typeof(Directed), nameof(EffectsInTick)));
    }

    static void EffectsPrepare()
    {
        EffectsReady();
        Setup("arena", () =>
        {
            for (int x = -3; x < 40; x++) for (int z = -3; z < 22; z++)
            {
                var cell = EffectsCell(x, z); foreach (var thing in cell.GetThingList(map).ToList()) if (thing is Pawn or not { def.destroyable: false }) thing.Destroy();
                map.roofGrid.SetRoof(cell, null); map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete); map.fogGrid.Unfog(cell);
            }
            map.weatherManager.curWeather = map.weatherManager.lastWeather = WeatherDefOf.Clear; map.weatherManager.curWeatherAge = 9000; map.weatherDecider.curWeatherDuration = 900000;
        });
        Setup("bow", () => { EffectsPawn("fx archer", 0, 0, "Bow_Great"); EffectsWall("fx far wall", 28, 0); });
        Setup("beam", () => { EffectsPawn("fx beamer", 0, 3, "Gun_BeamGraser"); EffectsWall("fx beam wall", 12, 3); });
        Setup("victims", () =>
        {
            EffectsPawn("fx victim", 3, 7); EffectsPawn("fx fighter", 6, 7, "MeleeWeapon_Knife"); EffectsWall("fx near wall", 7, 7); EffectsPawn("fx jumper", 0, 10); EffectsPawn("fx lying", 16, 3);
            var guarded = EffectsPawn("fx guarded", 9, 7); guarded.apparel.Wear((Apparel)Mark(ThingMaker.MakeThing(ThingDefOf.Apparel_ShieldBelt), "fx belt"));
        });
        Setup("bird", () =>
        {
            var kind = DefDatabase<PawnKindDef>.AllDefsListForReading.Where(k => k.RaceProps.flightStartChanceOnJobStart > 0f && k.RaceProps.Animal && k.lifeStages[^1].flyingAnimationEast != null).OrderByDescending(k => k.race.GetStatValueAbstract(StatDefOf.MaxFlightTime)).First();
            var bird = Mark(PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, Faction.OfPlayer, forceGenerateNewPawn: true, developmentalStages: DevelopmentalStage.Adult)), "fx bird"); GenSpawn.Spawn(bird, EffectsCell(12, 12), map);
            RimCoopMod.Say($"directed: the bird is a {kind.defName}");
        });
        Setup("power", () => { var store = ThingMaker.MakeThing(ThingDef.Named("Battery")); store.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(store, EffectsCell(-2, 18), map); store.TryGetComp<CompPowerBattery>().SetStoredEnergyPct(1f); });
        Setup("turret", () => { var turret = Mark(ThingMaker.MakeThing(ThingDef.Named("Turret_MiniTurret"), ThingDefOf.Steel), "fx turret"); turret.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(turret, EffectsCell(0, 16), map); turret.TryGetComp<CompPowerTrader>().PowerOn = true; });
        Setup("another map", () =>
        {
            var below = EffectsBelow();
            var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.Steel); wall.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(Mark(wall, "fx deep wall"), below.Center + new IntVec3(3, 0, 3), below);
            var stone = Mark(ThingMaker.MakeThing(ThingDefOf.Steel), "fx below"); GenSpawn.Spawn(stone, below.Center + new IntVec3(-5, 0, 0), below); stone.SetForbidden(true, warnOnFail: false);
        });

        EffectsDo("shoot", on => { var pawn = (Pawn)on!; var at = Marked<Thing>(pawn.questTags.Contains("coop:fx archer") ? "fx far wall" : "fx beam wall"); at.HitPoints = at.MaxHitPoints; if (!pawn.equipment.PrimaryEq.PrimaryVerb.TryStartCastOn(at)) throw new Exception(pawn + " does not shoot"); });
        EffectsDo("miss", on => MoteMaker.ThrowText(on!.DrawPos, on.Map, "coop miss", new Color(0.9f, 0.1f, 0.2f), 2f));
        EffectsDo("speak", on => MoteMaker.MakeSpeechBubble((Pawn)on!, InteractionDefOf.Chitchat.GetSymbol()));
        EffectsDo("blast", on => GenExplosion.DoExplosion(on!.Position + new IntVec3(5, 0, 4), on.Map, 2.9f, DamageDefOf.Bomb, null, 1));
        // An aiming line that somebody hides and shows again: the second is what a new one is like.
        EffectsDo("hide", on => { var mote = (Mote)ThingMaker.MakeThing(DefDatabase<ThingDef>.AllDefsListForReading.First(d => d.mote is { needsMaintenance: true, fadeOutUnmaintained: true, realTime: false, solidTime: > 100f } && d.thingClass == typeof(MoteDualAttached))); mote.Attach(on, Vector3.zero); mote.exactPosition = on!.DrawPos; effectsHidden = (Mote)GenSpawn.Spawn(mote, on.Position, on.Map); int n = 0; EffectsFor(2400, () => { effectsHidden.Maintain(); n++; effectsHidden.paused = n is > 600 and < 1400; if (n == 300) EffectsElsewhere(); }); });
        EffectsDo("tremble", _ => EffectsFor(120, () => Find.CameraDriver.shaker.SetMinShake(0.03f)));
        // By chance nobody ever lies like this.
        EffectsDo("kill", on => { on!.Kill(); ((Pawn)on).Drawer.renderer.wiggler.SetToCustomRotation(5f); });
        EffectsDo("lie down", on => { var pawn = (Pawn)on!; HealthUtility.DamageUntilDowned(pawn, allowBleedingWounds: false); pawn.Drawer.renderer.wiggler.SetToCustomRotation(0f); });
        EffectsDo("fall", _ => Marked<Building>("fx deep wall").Destroy(DestroyMode.KillFinalize));
        EffectsDo("call", on => { var pawn = (Pawn)on!; pawn.caller.TryDoCall(); });
        EffectsDo("strike from above", on => { var strike = (Bombardment)GenSpawn.Spawn(ThingDefOf.Bombardment, EffectsCell(33, 18), map); strike.warmupTicks = 30; strike.explosionCount = 4; strike.impactAreaRadius = 2f; strike.randomFireRadius = 1; strike.explosionRadiusRange = new FloatRange(1f, 1.5f); strike.instigator = null; });
        EffectsDo("hurt", on => { effectsPain++; on!.TakeDamage(new DamageInfo(DamageDefOf.Blunt, 1f, 0f, 90f)); });
        EffectsDo("graze", on => on!.TakeDamage(new DamageInfo(DamageDefOf.Bullet, 12f, 0f, 90f)));
        EffectsDo("hit", on => { var pawn = (Pawn)on!; if (!pawn.meleeVerbs.TryMeleeAttack(Marked<Thing>("fx near wall"))) throw new Exception("no blow"); });
        // It may be in the air already, of its own will. It stays where it is, and does not walk into the turret's fire.
        EffectsDo("fly", on => { var bird = (Pawn)on!; bird.jobs.StopAll(); bird.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Wait, 100000)); RimCoopMod.Say($"directed: the bird was {bird.flight.flightState}"); bird.flight.flightState = Pawn_FlightTracker.FlightState.Grounded; bird.flight.flightCooldownTicks = 0; bird.flight.StartFlying(); if (!bird.flight.Flying) throw new Exception("it stays down"); });
        EffectsDo("land", on => ((Pawn)on!).flight.ForceLand());
        EffectsDo("jump", on => { var jump = ThingDef.Named("Apparel_PackJump").Verbs.First(); if (!JumpUtility.DoJump((Pawn)on!, on!.Position + new IntVec3(14, 0, 3), null, jump)) throw new Exception("no jump"); });
        EffectsDo("pod", on => { var pod = new ActiveTransporterInfo(); pod.innerContainer.TryAdd(ThingMaker.MakeThing(ThingDefOf.Silver)); pod.openDelay = 60; DropPodUtility.MakeDropPodAt(on!.Position + new IntVec3(16, 0, 6), on.Map, pod); });
        EffectsDo("bolt", on => on!.Map.weatherManager.eventHandler.AddEvent(new WeatherEvent_LightningStrike(on.Map, EffectsCell(20, 18))));
        EffectsDo("turret", on => { var enemy = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Megaspider, Faction.OfInsects, forceGenerateNewPawn: true)); GenSpawn.Spawn(Mark(enemy, "fx enemy"), on!.Position + new IntVec3(18, 0, 0), map); });
        EffectsDo("turret rests", _ => { foreach (var enemy in map.mapPawns.AllPawnsSpawned.Where(p => p.HostileTo(Faction.OfPlayer)).ToList()) enemy.Destroy(); });
        EffectsDo("glow", on => { var fire = (Fire)ThingMaker.MakeThing(ThingDefOf.Fire); fire.fireSize = 0.6f; Mark<Thing>(fire, "fx fire"); GenSpawn.Spawn(fire, EffectsCell(26, 10), map); });
    }

    static Mote effectsHidden = null!;
    /// <summary>What the game does in each frame while it makes a map for a caravan.</summary>
    static void EffectsElsewhere()
    {
        var was = Current.ProgramState; Current.ProgramState = ProgramState.MapInitializing; try { RealTime.Update(); } finally { Current.ProgramState = was; }
        if (!RealTime.moteList.allMotes.Contains(effectsHidden)) RimCoopMod.Say("DIRECT SETUP effects: the list of motes has been emptied");
    }

    // ---- guest

    static IEnumerable<FleckDef> EffectsFlecks(Map on)
    {
        foreach (var system in on.flecks.Systems) foreach (string name in new[] { "dataRealtime", "dataGametime" })
            if (AccessTools.Field(system.GetType(), name)?.GetValue(system) is IEnumerable all) foreach (object fleck in all)
            {
                object core = AccessTools.Field(fleck.GetType(), "baseData")?.GetValue(fleck) ?? fleck;
                if (AccessTools.Field(core.GetType(), "def")?.GetValue(core) is FleckDef def) yield return def;
            }
    }
    static bool EffectsFleck(string name, Map? on = null) => EffectsFlecks(on ?? Find.CurrentMap).Any(d => d.defName.Contains(name));
    static IEnumerable<T> EffectsMotes<T>() where T : Mote => RealTime.moteList.allMotes.OfType<T>().Where(m => m.Spawned);
    static bool EffectsNoise(Func<Sustainer, bool>? which = null) => Find.SoundRoot.sustainerManager.AllSustainers.Any(s => !s.Ended && !s.info.IsOnCamera && (which == null || which(s)));

    static void EffectsLook(Thing at) { Current.Game.CurrentMap = at.Map; CameraJumper.TryHideWorld(); effectsAt = at.DrawPos; EffectsHold(); }
    static Vector3 effectsAt;
    /// <summary>The mouse of a hidden game lies at the edge of the screen, and that moves the camera.</summary>
    static void EffectsHold() => Find.CameraDriver.SetRootPosAndSize(effectsAt, 20f);
    /// <summary>A game without a window has a screen of no size, and would see nothing.</summary>
    static bool EffectsScreen(CameraDriver __instance, ref CellRect __result)
    {
        if (UI.screenWidth > 0 && UI.screenHeight > 0) return true;
        var at = __instance.rootPos.ToIntVec3(); __result = new CellRect(at.x - 32, at.z - 18, 64, 36); return false;
    }
    static void EffectsHook() => new Harmony("rimcoop.directed.effects.screen").Patch(AccessTools.PropertyGetter(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect)), prefix: new HarmonyMethod(typeof(Directed), nameof(EffectsScreen)));
    static float effectsSince; static bool EffectsAfter(float seconds) => Time.realtimeSinceStartup - effectsSince > seconds;

    /// <summary>The guest goes there, tells the host that it looks, and only then does it happen.</summary>
    static Case EffectsCase(string what, string mark, string doing, float seconds, params Func<bool>[] steps)
    {
        // Otherwise the host is right to send nothing.
        var all = new List<Func<bool>> { () => EffectsAfter(0.6f), () => EffectsRight($"the camera shows {Find.CameraDriver.CurrentViewRect} of {Find.CurrentMap}, and not {Marked<Thing>(mark).Position}", Find.CameraDriver.CurrentViewRect.Contains(Marked<Thing>(mark).Position)), Once(() => { effectsPlaces.Clear(); effectsHeard = Sounds.Once; Meanwhile("fx " + doing, Marked<Thing>(mark)); }) }; all.AddRange(steps);
        return new("host: " + what, () => { EffectsLook(Marked<Thing>(mark)); effectsSince = Time.realtimeSinceStartup; }, Then(all.Select(step => (Func<bool>)(() => { if (Find.CurrentMap == Marked<Thing>(mark).Map) EffectsHold(); return step(); })).ToArray()), seconds);
    }
    static readonly List<Vector3> effectsPlaces = new(); static long effectsHeard;
    /// <summary>It has been drawn in several places, one after the other.</summary>
    static bool EffectsMoves(Thing? one, int places)
    {
        if (one is { Spawned: true }) { var at = one.DrawPos; if (effectsPlaces.Count == 0 || (at - effectsPlaces[^1]).MagnitudeHorizontal() > 0.02f) effectsPlaces.Add(at); }
        return effectsPlaces.Count >= places;
    }
    static T? EffectsFlying<T>(Func<T, bool>? which = null) where T : Thing => Find.CurrentMap.listerThings.AllThings.OfType<T>().FirstOrDefault(t => which == null || which(t));
    static float EffectsLies(Pawn pawn, float angle) => Mathf.Abs(Mathf.DeltaAngle(pawn.Drawer.renderer.wiggler.downedAngle, angle));
    static bool EffectsRight(string what, bool right) => right ? true : throw new Exception(what);

    static IEnumerable<Case> EffectsCases()
    {
        EffectsHook();
        Pawn archer = Marked<Pawn>("fx archer"), beamer = Marked<Pawn>("fx beamer"), victim = Marked<Pawn>("fx victim"), bird = Marked<Pawn>("fx bird"), fighter = Marked<Pawn>("fx fighter"), guarded = Marked<Pawn>("fx guarded"), jumper = Marked<Pawn>("fx jumper");
        var turret = Marked<Building_TurretGun>("fx turret");
        yield return EffectsCase("somebody aims, shoots, and the arrow flies", "fx archer", "shoot", 15f,
            () => archer.stances.curStance is Stance_Warmup { ticksLeft: > 1 } aims && aims.focusTarg.Thing == Marked<Thing>("fx far wall") && aims.verb == archer.equipment.PrimaryEq.PrimaryVerb,
            () => EffectsMoves(EffectsFlying<Projectile>(), 3),
            () => EffectsRight("it flies backwards", effectsPlaces[^1].x > effectsPlaces[0].x),
            () => EffectsFlying<Projectile>() == null && archer.stances.curStance is not Stance_Warmup && Sounds.Once > effectsHeard);
        yield return EffectsCase("a beam burns, hums, and ends", "fx beamer", "shoot", 25f,
            () => EffectsMotes<MoteDualAttached>().Any(m => m.def.defName.Contains("Beam") && m.link1.Linked && m.link2.Linked) && EffectsNoise(s => s.info.Maker.Map == map),
            () => EffectsFleck(beamer.equipment.PrimaryEq.PrimaryVerb.verbProps.beamGroundFleckDef.defName),
            () => !EffectsMotes<MoteDualAttached>().Any() && !EffectsNoise(s => s.def == beamer.equipment.PrimaryEq.PrimaryVerb.verbProps.soundCastBeam) && beamer.stances.curStance is not Stance_Warmup);
        yield return EffectsCase("a word over somebody's head", "fx victim", "miss", 15f,
            () => EffectsMotes<MoteText>().Any(m => m.text == "coop miss" && m.textColor.IndistinguishableFrom(new Color(0.9f, 0.1f, 0.2f))),
            () => EffectsRight("it is there twice", EffectsMotes<MoteText>().Count(m => m.text == "coop miss") == 1), () => !EffectsMotes<MoteText>().Any(m => m.text == "coop miss"));
        yield return EffectsCase("somebody says something", "fx victim", "speak", 15f,
            () => EffectsMotes<MoteBubble>().Any(m => m.link1.Target.Thing == victim && m.iconMat?.mainTexture == InteractionDefOf.Chitchat.GetSymbol()), () => !EffectsMotes<MoteBubble>().Any(m => m.link1.Target.Thing == victim));
        yield return EffectsCase("something explodes", "fx victim", "blast", 12f, () => EffectsFleck("ExplosionFlash") || EffectsFleck("BlastDry") || EffectsFleck("Blast"), () => Find.CameraDriver.shaker.CurShakeMag > 0f || effectsPlaces.Count > 0, () => Sounds.Once > effectsHeard);
        yield return EffectsCase("somebody is hurt", "fx victim", "hurt", 10f, () => victim.Drawer.renderer.flasher.FlashingNowOrRecently && victim.Drawer.jitterer.CurrentOffset.x > 0.01f, () => victim.Drawer.jitterer.CurrentOffset == Vector3.zero);
        yield return EffectsCase("a shield is hit", "fx guarded", "graze", 10f, () => guarded.apparel.WornApparel.Select(a => a.GetComp<CompShield>()).First(c => c != null) is { } shield && Find.TickManager.TicksGame - shield.lastAbsorbDamageTick is >= 0 and < 60 && shield.energy < guarded.apparel.WornApparel[0].GetStatValue(StatDefOf.EnergyShieldEnergyMax));
        yield return EffectsCase("somebody strikes", "fx fighter", "hit", 10f, () => fighter.Drawer.jitterer.CurrentOffset.x > 0.05f, () => EffectsRight($"stands as {fighter.stances.curStance}", fighter.stances.curStance is Stance_Cooldown { ticksLeft: > 1 } rests && rests.focusTarg.Thing == Marked<Thing>("fx near wall")), () => fighter.stances.curStance is Stance_Mobile);
        yield return EffectsCase("a bird takes off", "fx bird", "fly", 15f, () => bird.flight.flightState == Pawn_FlightTracker.FlightState.TakingOff, () => bird.flight.flightState == Pawn_FlightTracker.FlightState.Flying && bird.Drawer.renderer.CurAnimation is { } wings && wings == Pawn_FlightTracker.GetBestFlyAnimation(bird));
        yield return EffectsCase("a bird lands", "fx bird", "land", 15f, () => bird.flight.flightState == Pawn_FlightTracker.FlightState.Grounded && bird.Drawer.renderer.CurAnimation == null);
        float shaken = 0f;
        yield return EffectsCase("something trembles for a while", "fx victim", "tremble", 15f, () => Find.CameraDriver.shaker.CurShakeMag > 0.02f, () => EffectsRight($"it shakes with {Find.CameraDriver.shaker.CurShakeMag}", (shaken = Mathf.Max(shaken, Find.CameraDriver.shaker.CurShakeMag)) < 0.05f) && EffectsAfter(3.5f), () => EffectsRight($"it trembled only with {shaken}", shaken > 0.02f) && Find.CameraDriver.shaker.CurShakeMag == 0f);
        MoteDualAttached? Line() => EffectsMotes<MoteDualAttached>().FirstOrDefault(m => m.link1.Target.Thing == victim);
        yield return EffectsCase("an aiming line is hidden and comes back", "fx victim", "hide", 20f, () => Line() is { paused: false }, () => Line() is { paused: true }, () => Line() is { paused: false }, () => Line() == null);
        yield return EffectsCase("somebody jumps", "fx jumper", "jump", 15f, () => EffectsMoves(EffectsFlying<PawnFlyer>(), 3), () => EffectsRight("backwards", effectsPlaces[^1].x > effectsPlaces[0].x), () => jumper.Spawned && EffectsFlying<PawnFlyer>() == null);
        yield return EffectsCase("a pod comes down", "fx victim", "pod", 20f, () => EffectsMoves(EffectsFlying<Skyfaller>(), 4), () => EffectsFlying<Skyfaller>() == null && EffectsFlying<ActiveTransporter>() != null);
        yield return EffectsCase("lightning strikes", "fx victim", "bolt", 12f, () => map.weatherManager.eventHandler.liveEvents.OfType<WeatherEvent_LightningStrike>().Any(b => b.strikeLoc == EffectsCell(20, 18) && b.boltMesh != null), () => map.weatherManager.eventHandler.liveEvents.Count == 0);
        yield return EffectsCase("shells fall from above", "fx turret", "strike from above", 25f, () => EffectsFlying<Bombardment>() is { projectiles.Count: > 0 } strike && strike.projectiles[0].LifeTime < 40, () => EffectsFlying<Bombardment>() is { } strike && strike.projectiles.All(p => p.LifeTime > 0) && Sounds.Once > effectsHeard + 1, () => EffectsFlying<Bombardment>() == null);
        yield return EffectsCase("a turret aims and shoots", "fx turret", "turret", 20f, () => turret.CurrentTarget.Thing is Pawn { Faction: { } side } && side == Faction.OfInsects, () => EffectsFlying<Projectile>() != null || EffectsFleck("ShotFlash"), () => Mathf.Abs(Mathf.DeltaAngle(turret.Top.CurRotation, 90f)) < 60f && Find.TickManager.TicksGame - turret.AttackVerb.LastShotTick < 200);
        yield return EffectsCase("a turret rests", "fx turret", "turret rests", 12f, () => !turret.CurrentTarget.IsValid);
        yield return EffectsCase("a fire crackles", "fx victim", "glow", 20f, () => EffectsNoise(s => s.def == SoundDefOf.FireBurning || s.def.defName.Contains("Fire")), () => EffectsFleck("FireGlow"));
        yield return EffectsCase("a bird takes off again", "fx bird", "fly", 15f, () => bird.flight.flightState == Pawn_FlightTracker.FlightState.Flying && bird.Drawer.renderer.CurAnimation != null);
        yield return EffectsCase("a bird is shot in the air", "fx bird", "kill", 15f, () => bird.Dead && bird.Corpse is { Spawned: true }, () => EffectsAfter(1.5f), () => EffectsRight("it is dead and beats its wings", bird.Drawer.renderer.CurAnimation == null), () => EffectsRight($"it lies at {bird.Drawer.renderer.wiggler.downedAngle}", EffectsLies(bird, 5f) < 1f));
        var lying = Marked<Pawn>("fx lying");
        yield return EffectsCase("somebody lies as they lie for the host", "fx lying", "lie down", 15f, () => lying.Downed, () => EffectsAfter(2f), () => EffectsRight($"at {lying.Drawer.renderer.wiggler.downedAngle}", EffectsLies(lying, 0f) < 40f));
        yield return EffectsCase("a wall falls on a map where the host is not", "fx below", "fall", 15f, () => Find.CurrentMap != map && Find.CameraDriver.shaker.CurShakeMag > 0f, () => EffectsFleck("DustPuffThick") && Sounds.Once > effectsHeard);
        yield return EffectsCase("an explosion on a map where the host is not", "fx below", "blast", 15f, () => Find.CurrentMap != map && (EffectsFleck("ExplosionFlash") || EffectsFleck("Blast")), () => Sounds.Once > effectsHeard);
        yield return new("host: and back", () => EffectsLook(archer), () => Find.CurrentMap == map, 5f);
    }
}
