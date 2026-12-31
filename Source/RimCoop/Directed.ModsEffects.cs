using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>What the mods draw in ways of their own: turrets, missiles, warships, shells, lightning, warps, prefabs.</summary>
internal static partial class Directed
{
    static readonly List<float> modsEffectsSeen = new(); static int modsEffectsTick; static float modsEffectsJump;

    static void ModsEffectsPrepare()
    {
        EffectsReady();
        Setup("arena", () =>
        {
            for (int x = -3; x < 40; x++) for (int z = -3; z < 22; z++)
            {
                var cell = EffectsCell(x, z); foreach (var thing in cell.GetThingList(map).ToList()) if (thing is Pawn or not { def.destroyable: false }) thing.Destroy();
                map.roofGrid.SetRoof(cell, null); map.terrainGrid.SetTerrain(cell, TerrainDefOf.Concrete); map.fogGrid.Unfog(cell);
            }
        });
        Setup("people", () => { EffectsPawn("mfx one", 0, 0); EffectsWall("mfx wall", 14, 0); });
        Setup("turret", () => { var turret = Mark(ThingMaker.MakeThing(ThingDef.Named("MiliraTurret_Plasma"), GenStuff.DefaultStuffFor(ThingDef.Named("MiliraTurret_Plasma"))), "mfx turret"); turret.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(turret, EffectsCell(5, 14), map); });

        Setup("another map", () => { var below = EffectsBelow(); var deep = Mark(Colonist(), "mfx deep"); GenSpawn.Spawn(deep, below.Center, below); deep.drafter.Drafted = true; });

        // It has no power here, and with that it would lose its target in every tick.
        Setup("laser", () => { var laser = Mark(ThingMaker.MakeThing(ThingDef.Named("PPCHEL"), GenStuff.DefaultStuffFor(ThingDef.Named("PPCHEL"))), "mfx laser"); laser.SetFactionDirect(Faction.OfPlayer); GenSpawn.Spawn(laser, EffectsCell(26, 14), map); Find.TickManager.DeRegisterAllTickabilityFor(laser); });
        EffectsDo("mod beam", on => { ModSet(on!, "currentTargetInt", new LocalTargetInfo(Marked<Thing>("mfx wall"))); ((Building_Turret)on!).AttackVerb.burstShotsLeft = 8; });
        EffectsDo("mod beam ends", on => { ((Building_Turret)on!).AttackVerb.burstShotsLeft = 0; ModSet(on!, "beamAlpha", 0f); ModSet(on!, "currentTargetInt", LocalTargetInfo.Invalid); });
        EffectsDo("mod turret aims", on => { var wall = Marked<Thing>("mfx wall"); EffectsFor(300, () => { ModSet(on!, "currentTargetInt", new LocalTargetInfo(wall)); ModSet(on!, "burstWarmupTicksLeft", 200); }); });

        EffectsDo("mod turret turns", on => { float at = 10f; EffectsFor(400, () => ModSet(on!, "curRotationInt", (at += 0.5f) % 360f)); });
        EffectsDo("mod lightning", on =>
        {
            var bolt = (Projectile)GenSpawn.Spawn(ThingDef.Named("PLAMiliraBullet_ArcThrower"), on!.Position, map); var wall = Marked<Thing>("mfx wall"); wall.HitPoints = wall.MaxHitPoints;
            bolt.Launch(on, on.DrawPos, wall, wall, ProjectileHitFlags.IntendedTarget);
        });
        EffectsDo("mod shells", _ =>
        {
            var strike = GenSpawn.Spawn(ThingDef.Named("ApocalypseBombardment"), EffectsCell(33, 16), map);
            ModSet(strike, "warmupTicks", 30); ModSet(strike, "explosionCount", 5); ModSet(strike, "impactAreaRadius", 2f); ModSet(strike, "explosionRadiusRange", new FloatRange(1f, 1.5f));
        });
        EffectsDo("mod warship", _ =>
        {
            var ship = ThingMaker.MakeThing(ThingDef.Named("MI_ShipFlyOver_Destroyer_RoyalAid")); ModSet(ship, "startPosition", new IntVec3(10, 0, map.Center.z)); ModSet(ship, "endPosition", new IntVec3(map.Size.x - 10, 0, map.Center.z + 20));
            GenSpawn.Spawn(ship, map.Center, map); ModSet(ship, "totalHoverDuration", 200);
        });
        EffectsDo("mod missile", on => ModDo(ModType("Fortified.MissileProjectileMaker"), "LaunchDeparture", ThingDef.Named("FFF_Launch_LightLoiter"), on!.Position + new IntVec3(6, 0, 4), map, Rot4.North, on, null, 60f, null, null));
        EffectsDo("mod flare", on => { var flare = (Projectile)GenSpawn.Spawn(ThingDef.Named("FFF_FlareShell"), on!.Position, map); var at = new LocalTargetInfo(EffectsCell(20, 8)); flare.Launch(on, on.DrawPos, at, at, ProjectileHitFlags.None); });
        EffectsDo("mod warp", on => ModDo(ModType("AriandelLibrary.WarpFx"), "SpawnFxThing", map, on!.Position + new IntVec3(4, 0, 4), ThingDef.Named("AL_TeleportPawnVisual"), null, ThingDef.Named("Turret_MiniTurret"), 500));
        EffectsDo("mod print", on =>
        {
            var picture = ThingMaker.MakeThing(ThingDef.Named("AL_TeleportPawnVisual")); ModDo(picture, "InitForBuildingWarp", ThingDef.Named("Turret_MiniTurret"), Rot4.North, 600, false, 40, 1f, null, 60);
            GenSpawn.Spawn(picture, on!.Position + new IntVec3(8, 0, 4), map);
        });
        EffectsDo("mod stance", on => { var pawn = (Pawn)on!; pawn.stances.SetStance((Stance)Activator.CreateInstance(ModType("AriandelLibrary.Spell.Stance_SpellWarmup"), 600, new LocalTargetInfo(Marked<Thing>("mfx wall")), "coop", true)!); });
        EffectsDo("mod poison", on => { if (!ModGet<bool>(ModDo(ModType("AriandelLibrary.StatusEffects"), "Apply", on, GenDefDatabase.GetDef(ModType("AriandelLibrary.StatusEffectDef"), "AL_StatusEffect_Poison"), null)!, "Accepted")) throw new Exception("not poisoned"); });
        EffectsDo("mod poison on the other map", _ => ModDo(ModType("AriandelLibrary.StatusEffects"), "Apply", Marked<Pawn>("mfx one"), GenDefDatabase.GetDef(ModType("AriandelLibrary.StatusEffectDef"), "AL_StatusEffect_Poison"), null)); EffectsDo("mod nothing", _ => { });
        EffectsDo("mod cure", on => { var body = ModComp(on!, "AriandelLibrary.Comp_StatusEffects"); foreach (object one in ModsEffectsList(body, "effects").Cast<object>().ToList()) ModDo(body, "End", one); });
        static void Prefab(Vector3 at, float seconds)
        {
            var kind = ModType("AriandelLibrary.Effects.PrefabEffectDef"); var matrix = Matrix4x4.TRS(at, Quaternion.identity, Vector3.one); string said = "";
            foreach (Def def in GenDefDatabase.GetAllDefsInDatabaseForDef(kind))
            {
                if (ModDo(ModType("AriandelLibrary.Effects.PrefabWorldBinding"), "TryPlayAt", def, map, matrix, seconds, 7u) != null) { RimCoopMod.Say($"directed: the prefab is {def.defName}"); return; }
                said += def.defName + " ";
            }
            throw new Exception("none of these can be played: " + said);
        }
        // This one is there all the time, also for a guest who comes later.
        EffectsDo("mod prefab that stays", on => Prefab(on!.DrawPos + new Vector3(-2f, 5f, 3f), 100_000f));
        EffectsDo("mod prefab", on => Prefab(on!.DrawPos + new Vector3(3f, 5f, 3f), 3f));
    }

    static ICollection ModsEffectsList(object of, string name) => (ICollection)ModGet(of, name)!;
    static Thing? ModsEffectsOf(string type) => map.listerThings.AllThings.FirstOrDefault(t => t.GetType().FullName == type) ?? map.dynamicDrawManager.drawThings.FirstOrDefault(t => t.GetType().FullName == type);
    /// <summary>A number of it takes many values, one after the other.</summary>
    static bool ModsEffectsChanges(Func<float> now, int often) { float value = now(); if (modsEffectsSeen.Count == 0 || Mathf.Abs(value - modsEffectsSeen[^1]) > 0.0001f) modsEffectsSeen.Add(value); return modsEffectsSeen.Count >= often; }
    static bool ModsEffectsFresh() { modsEffectsSeen.Clear(); modsEffectsJump = 0f; modsEffectsTick = 0; return true; }

    static IEnumerable<Case> ModsEffectsCases()
    {
        EffectsHook(); var one = Marked<Pawn>("mfx one"); var turret = Marked<Thing>("mfx turret"); const string elc = "PLAMilira.PLA_Link_Elc_Perlin", shells = "MiliraImperium.ApocalypseBombardment", ship = "MiliraImperium.OrbitalStrikeShip", flare = "Fortified.Projectile_FFF_Flare", warp = "AriandelLibrary.AL_TeleportPawnVisual";
        yield return EffectsCase("a prefab stays", "mfx one", "mod prefab that stays", 70f, () => Effects.PrefabsShown == 1);
        yield return EffectsCase("the barrel of a turret of a mod turns", "mfx turret", "mod turret turns", 15f, ModsEffectsFresh, () => ModsEffectsChanges(() => ModGet<float>(turret, "curRotationInt"), 12));
        // At the speed of these tests it is over within a frame or two.
        // The pie never points anywhere else.
        bool astray = false;
        yield return EffectsCase("a turret of a mod aims", "mfx turret", "mod turret aims", 15f, () => ((Building_Turret)turret).CurrentTarget.Thing == Marked<Thing>("mfx wall") && ModGet<int>(turret, "burstWarmupTicksLeft") > 100, () => { astray |= ModGet<int>(turret, "burstWarmupTicksLeft") > 100 && !((Building_Turret)turret).CurrentTarget.IsValid; return EffectsAfter(1f); }, () => EffectsRight("it aimed at nothing", !astray));
        var laser = Marked<Thing>("mfx laser");
        yield return EffectsCase("a laser of a mod has its beam", "mfx laser", "mod beam", 15f, () => ((Building_Turret)laser).CurrentTarget.Thing == Marked<Thing>("mfx wall") && ModGet<float>(laser, "beamAlpha") > 0.9f);
        yield return EffectsCase("and the beam goes out", "mfx laser", "mod beam ends", 15f, () => !((Building_Turret)laser).CurrentTarget.IsValid && ModGet<float>(laser, "beamAlpha") == 0f);
        int bolts = Effects.ChainsShown;
        yield return EffectsCase("lightning of a mod jumps", "mfx one", "mod lightning", 15f, () => Effects.ChainsShown > bolts, () => ModsEffectsOf(elc) == null);
        int falling = 0;
        yield return EffectsCase("shells of a mod fall", "mfx one", "mod shells", 25f, () => { falling = 0; return true; },
            () => ModsEffectsOf(shells) is { } strike && ModsEffectsList(strike, "projectiles") is { Count: > 0 } all && all.Cast<object>().First() is var first && ModGet<int>(first, "lifeTime") is > 0 and var left && (falling == 0 ? (falling = left) < 0 : left < falling),
            () => ModsEffectsOf(shells) == null);
        // The ship never jumps: what it has gone since the last frame fits the ticks that have passed. The guest's clock may be ten ticks beside the host's.
        yield return EffectsCase("a warship flies over", "mfx one", "mod warship", 40f, ModsEffectsFresh,
            () =>
            {
                if (ModsEffectsOf(ship) is not { } flies) return false; int now = Find.TickManager.TicksGame; float at = ModGet<float>(flies, "currentProgress");
                if (modsEffectsSeen.Count > 0) modsEffectsJump = Mathf.Max(modsEffectsJump, Mathf.Abs(at - modsEffectsSeen[^1]) - 0.0012f * (now - modsEffectsTick)); modsEffectsTick = now;
                return ModsEffectsChanges(() => ModGet<float>(flies, "currentProgress"), 150) && at > 0.8f;
            },
            () => EffectsRight($"it jumped by {modsEffectsJump}", modsEffectsJump < 0.012f), () => ModsEffectsOf(ship) == null);
        yield return EffectsCase("a missile cruises", "mfx one", "mod missile", 40f, ModsEffectsFresh,
            () => map.listerThings.AllThings.FirstOrDefault(t => t.def.defName == "FFF_Launch_LightLoiter") is { } missile && ModGet<bool>(ModGet(missile, "cruise")!, "active") && ModsEffectsChanges(() => missile.DrawPos.x + missile.DrawPos.z, 12),
            () => !map.listerThings.AllThings.Any(t => t.def.defName == "FFF_Launch_LightLoiter"));
        float lit = 0f;
        yield return EffectsCase("a flare gives light", "mfx one", "mod flare", 40f, () => { lit = 0f; return true; },
            () => ModsEffectsOf(flare) is ThingWithComps burns && ModGet<bool>(burns, "ignited") && EffectsRight("it burns without light", map.glowGrid.litGlowers.Contains(burns.GetComp<CompGlower>()) || lit++ < 3) && ModGet<int>(burns, "igniteTicksLeft") < 100,
            () => ModsEffectsOf(flare) == null && !map.glowGrid.litGlowers.Any(g => g.parent.def.defName == "FFF_FlareShell"));
        yield return EffectsCase("something warps in", "mfx one", "mod warp", 15f, () => ModsEffectsOf(warp) is { } comes && ModGet<int>(comes, "ageTicks") > 20 && ModGet(comes, "sourceThingDef") == ThingDef.Named("Turret_MiniTurret"), () => ModsEffectsOf(warp) == null);
        yield return EffectsCase("a building is printed", "mfx one", "mod print", 15f, () => ModsEffectsOf(warp) is { } comes && ModGet<bool>(comes, "buildingVisual") && ModGet<int>(comes, "ageTicks") > 60, () => EffectsRight("it is there twice", map.dynamicDrawManager.drawThings.Count(t => t.GetType().FullName == warp) <= 1) && ModsEffectsOf(warp) == null);
        yield return EffectsCase("somebody stands as a mod wants", "mfx one", "mod stance", 15f, () => one.stances.curStance.GetType().Name == "Stance_SpellWarmup" && one.stances.curStance is Stance_Busy { ticksLeft: < 560 and > 1 } busy && busy.focusTarg.Thing == Marked<Thing>("mfx wall") && ModGet<int>(busy, "totalTicks") == 600 && ModGet<bool>(busy, "drawAimPie"), () => one.stances.curStance is Stance_Mobile);
        yield return EffectsCase("a prefab is shown", "mfx one", "mod prefab", 20f, () => Effects.PrefabsShown == 2, () => Effects.PrefabsShown == 1);
        yield return EffectsCase("a mark on a map where the host is not", "mfx deep", "mod poison", 15f, () => Find.CurrentMap != map && Effects.PrefabsShown > 1, () => EffectsAfter(3f), () => EffectsRight("it went away", Effects.PrefabsShown > 1));
        yield return EffectsCase("and it goes away", "mfx deep", "mod cure", 15f, () => Effects.PrefabsShown == 1);
        // Nobody of the guests looks when this one begins, unless there is another one who looks on.
        yield return EffectsCase("a mark that nobody has seen from its beginning", "mfx deep", "mod poison on the other map", 20f, () => EffectsAfter(2.5f), () => EffectsRight($"{Effects.PrefabsShown} are here already", Effects.PrefabsShown == 1 || Session.Players.Count > 2), Once(() => EffectsLook(one)));
        yield return EffectsCase("is seen all the same", "mfx one", "mod nothing", 15f, () => Effects.PrefabsShown > 1);
        yield return EffectsCase("and goes away as well", "mfx one", "mod cure", 15f, () => Effects.PrefabsShown == 1);
    }
}
