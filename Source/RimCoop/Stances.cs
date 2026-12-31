using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>
/// How somebody fights: who is aimed at, the kick of the gun, the lunge, the red flash of whoever is hit, the shield. All of it is over long before
/// the whole pawn is sent again, and half of it is in no save at all.
/// </summary>
internal static class Stances
{
    static readonly HashSet<Pawn> changed = new(); static readonly HashSet<Building_TurretGun> turned = new(); static readonly Dictionary<int, (int Target, bool Warm)> aims = new();
    internal static long Records;

    internal static void End() { changed.Clear(); turned.Clear(); aims.Clear(); broken.Clear(); Records = 0; }

    static bool Seen(Thing? thing) => Effects.Watched && thing is { Spawned: true } && Pointers.Sees(thing.Map);

    // ---- host

    [HarmonyPatch(typeof(Pawn_StanceTracker), nameof(Pawn_StanceTracker.SetStance))]
    static class SeeStance { static void Postfix(Pawn_StanceTracker __instance) { if (Effects.Watched) changed.Add(__instance.pawn); } }

    [HarmonyPatch(typeof(Building_TurretGun), nameof(Building_TurretGun.TryStartShootSomething))]
    static class SeeTurret { static void Postfix(Building_TurretGun __instance) { if (Effects.Watched) turned.Add(__instance); } }
    [HarmonyPatch(typeof(Building_TurretGun), "ResetCurrentTarget")]
    static class SeeTurretRest { static void Postfix(Building_TurretGun __instance) { if (Effects.Watched) turned.Add(__instance); } }
    [HarmonyPatch(typeof(CompTurretGun), nameof(CompTurretGun.CompTick))]
    static class SeeGun
    {
        static void Postfix(CompTurretGun __instance)
        {
            if (!Seen(__instance.parent)) return;
            int key = __instance.parent.thingIDNumber ^ (__instance.parent.comps.IndexOf(__instance) + 1) << 24; var now = (Number(__instance.currentTarget), __instance.burstWarmupTicksLeft > 0);
            if (aims.TryGetValue(key, out var last) && last == now) return; aims[key] = now;
            Aim(__instance.parent, __instance.parent.comps.IndexOf(__instance), __instance.currentTarget, __instance.burstWarmupTicksLeft, __instance.burstCooldownTicksLeft);
        }
    }

    /// <summary>A turret of a mod that is none of the game's kind keeps its target to itself. What it draws while it fires, a beam or a pie, points there.</summary>
    static readonly Dictionary<Type, AccessTools.FieldRef<object, LocalTargetInfo>?> targets = new();
    static AccessTools.FieldRef<object, LocalTargetInfo>? TargetOf(Thing? thing)
    {
        if (thing is not Building_Turret || thing is Building_TurretGun) return null; var type = thing.GetType(); if (targets.TryGetValue(type, out var known)) return known;
        return targets[type] = AccessTools.Field(type, "currentTargetInt") is { } field && field.FieldType == typeof(LocalTargetInfo) ? AccessTools.FieldRefAccess<object, LocalTargetInfo>(field) : null;
    }
    static readonly Action<Building_Turret> other = Other;
    static void Other(Building_Turret turret)
    {
        if (TargetOf(turret) is not { } target || !Pointers.Sees(turret.Map)) return;
        int shots = turret.AttackVerb is { Bursting: true } verb ? verb.burstShotsLeft : 0; var now = (Number(target(turret)), shots > 0);
        if (aims.TryGetValue(turret.thingIDNumber, out var last) && last == now) return; aims[turret.thingIDNumber] = now;
        Aim(turret, -2, target(turret), shots, 0);
    }
    static readonly HashSet<Building_Turret> broken = new();

    static int Number(LocalTargetInfo target) => target.Thing is { } thing ? thing.thingIDNumber : target.Cell.IsValid ? -2 - target.Cell.GetHashCode() : -1;
    static TargetInfo Whole(LocalTargetInfo target, Map map) => target.Thing is { } thing ? new TargetInfo(thing) : target.Cell.IsValid ? new TargetInfo(target.Cell, map) : TargetInfo.Invalid;

    static void Aim(Thing gun, int part, LocalTargetInfo target, int warmup, int cooldown)
    {
        var w = Effects.Add(Effects.Once.Aim, gun.Map); w.Write(gun.thingIDNumber); w.Write((sbyte)part); Effects.Write(w, Whole(target, gun.Map)); w.Write7BitEncodedInt(warmup); w.Write7BitEncodedInt(cooldown); Records++;
    }

    /// <summary>However often somebody has changed in this frame, the last time counts.</summary>
    internal static void Write()
    {
        foreach (var pawn in changed) if (pawn.Spawned && pawn.stances != null) Effects.Whole(pawn, stance);
        changed.Clear();
        foreach (var turret in turned)
        {
            if (!turret.Spawned) continue; var now = (Number(turret.currentTargetInt), turret.burstWarmupTicksLeft > 0);
            if (aims.TryGetValue(turret.thingIDNumber, out var last) && last == now) continue; aims[turret.thingIDNumber] = now;
            Aim(turret, -1, turret.currentTargetInt, turret.burstWarmupTicksLeft, turret.burstCooldownTicksLeft);
        }
        turned.Clear();
        foreach (var turret in Flights.Turrets()) if (!broken.Contains(turret) && !Effects.Whole(turret, other)) broken.Add(turret);
    }

    static readonly Action<Pawn> stance = Write;
    static void Write(Pawn pawn)
    {
        var w = Effects.Add(Effects.Once.Stance, pawn.Map); w.Write(pawn.thingIDNumber); Records++;
        var busy = pawn.stances.curStance as Stance_Busy; bool special = busy != null && busy.GetType().Assembly != typeof(Thing).Assembly; w.Write((byte)(busy == null ? 0 : special ? 3 : busy is Stance_Warmup ? 1 : 2)); if (busy == null) return;
        w.Write((byte)((busy.neverAimWeapon ? 1 : 0) | (busy is Stance_Warmup { drawAimPie: true } ? 2 : 0))); w.Write7BitEncodedInt(busy.ticksLeft); Effects.Write(w, Whole(busy.focusTarg, pawn.Map));
        string? verb = null; try { verb = busy.verb?.GetUniqueLoadID(); } catch (NullReferenceException) { }
        w.Write(verb ?? ""); w.Write((byte)Mathf.Clamp(busy.verb == null ? 255 : Find.TickManager.TicksGame - busy.verb.lastShotTick, 0, 255));
        var lean = pawn.Drawer.leaner.shootSourceOffset; w.Write((sbyte)lean.x); w.Write((sbyte)lean.z);
        // A mod has drawn something of its own for it.
        if (special) { w.Write(busy.GetType().FullName!); Parts.WriteWhole(w, busy, typeof(Stance)); }
    }

    [HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_DamageApplied))]
    static class SeeHurt { static void Postfix(Pawn ___pawn, DamageInfo __0) { if (Seen(___pawn)) Hit(Effects.Once.Hurt, ___pawn, __0); } }
    [HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_DamageDeflected))]
    static class SeeDeflected { static void Postfix(Pawn ___pawn, DamageInfo __0) { if (Seen(___pawn)) Hit(Effects.Once.Deflected, ___pawn, __0); } }
    static void Hit(Effects.Once kind, Pawn pawn, DamageInfo hit) { if (hit.Def == null) return; var w = Effects.Add(kind, pawn.Map); w.Write(pawn.thingIDNumber); w.Write(hit.Def.shortHash); w.Write((Half)hit.Angle); Records++; }

    [HarmonyPatch(typeof(Pawn_DrawTracker), nameof(Pawn_DrawTracker.Notify_MeleeAttackOn))]
    static class SeeBlow
    {
        static void Postfix(Pawn ___pawn, Thing __0)
        {
            if (!Seen(___pawn)) return;
            bool apart = __0.Position != ___pawn.Position; float to = apart ? (__0.Position - ___pawn.Position).AngleFlat : (__0.DrawPos - ___pawn.DrawPos).AngleFlat();
            var w = Effects.Add(Effects.Once.Blow, ___pawn.Map); w.Write(___pawn.thingIDNumber); w.Write(apart); w.Write((Half)to); Records++;
        }
    }

    /// <summary>The kick of a turret. That of a pawn comes with its stance, which changes with every shot.</summary>
    [HarmonyPatch(typeof(Verb), "TryCastNextBurstShot")]
    static class SeeShot
    {
        static void Postfix(Verb __instance)
        {
            if (__instance.caster is not Building_TurretGun turret || !Seen(turret) || __instance.lastShotTick != Find.TickManager.TicksGame) return;
            Effects.Add(Effects.Once.Shot, turret.Map).Write(turret.thingIDNumber); Records++;
        }
    }

    [HarmonyPatch(typeof(CompShield), "AbsorbedDamage")] static class SeeShieldHit { static void Postfix(CompShield __instance) => Shield(__instance, true); }
    [HarmonyPatch(typeof(CompShield), "Break")] static class SeeShieldBreak { static void Postfix(CompShield __instance) => Shield(__instance, false); }
    [HarmonyPatch(typeof(CompShield), "Reset")] static class SeeShieldBack { static void Postfix(CompShield __instance) => Shield(__instance, false); }
    static void Shield(CompShield shield, bool hit)
    {
        if (!Effects.Watched || shield.PawnOwner is not { Spawned: true } owner || !Pointers.Sees(owner.Map)) return;
        var w = Effects.Add(Effects.Once.Shield, owner.Map); w.Write(shield.parent.thingIDNumber); w.Write((Half)shield.energy); w.Write(shield.ticksToReset); w.Write(hit); if (hit) w.Write((Half)shield.impactAngleVect.AngleFlat()); Records++;
    }

    [HarmonyPatch(typeof(CompProjectileInterceptor), nameof(CompProjectileInterceptor.CheckIntercept))]
    static class SeeDome
    {
        static void Postfix(CompProjectileInterceptor __instance, bool __result)
        {
            if (!__result || !Seen(__instance.parent)) return;
            var w = Effects.Add(Effects.Once.Dome, __instance.parent.Map); w.Write(__instance.parent.thingIDNumber); w.Write((Half)__instance.lastInterceptAngle); w.Write(__instance.currentHitPoints); Records++;
        }
    }

    // ---- guest

    internal static void Read(Effects.Once kind, BinaryReader r, Map? map, bool late)
    {
        var thing = Known.Thing(r.ReadInt32()); var pawn = thing as Pawn; int now = Find.TickManager.TicksGame;
        switch (kind)
        {
            case Effects.Once.Hurt or Effects.Once.Deflected:
                var def = DefDatabase<DamageDef>.GetByShortHash(r.ReadUInt16()); float angle = (float)r.ReadHalf(); if (late || def == null || pawn is not { Spawned: true }) return;
                var hit = new DamageInfo(def, 0f, 0f, angle); if (kind == Effects.Once.Hurt) pawn.Drawer.Notify_DamageApplied(hit); else pawn.Drawer.Notify_DamageDeflected(hit);
                break;
            case Effects.Once.Blow: bool apart = r.ReadBoolean(); float to = (float)r.ReadHalf(); if (!late && pawn is { Spawned: true }) pawn.Drawer.jitterer.AddOffset(apart ? 0.5f : 0.25f, to); break;
            case Effects.Once.Shot: if (!late && thing is Building_TurretGun { Spawned: true, AttackVerb: { } gun }) gun.lastShotTick = now; break;
            case Effects.Once.Shield:
                float energy = (float)r.ReadHalf(); int reset = r.ReadInt32(); float from = r.ReadBoolean() ? (float)r.ReadHalf() : float.NaN; if (thing.TryGetComp<CompShield>() is not { } shield) return;
                shield.energy = energy; shield.ticksToReset = reset; if (late || float.IsNaN(from)) return;
                shield.impactAngleVect = Vector3Utility.HorizontalVectorFromAngle(from); shield.lastAbsorbDamageTick = now; shield.KeepDisplaying();
                break;
            case Effects.Once.Dome:
                float side = (float)r.ReadHalf(); int left = r.ReadInt32(); if (thing.TryGetComp<CompProjectileInterceptor>() is not { } dome) return;
                dome.currentHitPoints = left; if (late) return; dome.lastInterceptAngle = side; dome.lastInterceptTicks = now; dome.drawInterceptCone = true;
                break;
            case Effects.Once.Aim:
                int part = r.ReadSByte(); var target = Local(Effects.ReadTarget(r, map)); int warmup = r.Read7BitEncodedInt(), cooldown = r.Read7BitEncodedInt();
                if (part == -1 && thing is Building_TurretGun turret) { turret.currentTargetInt = target; turret.burstWarmupTicksLeft = warmup; turret.burstCooldownTicksLeft = cooldown; }
                else if (part == -2 && TargetOf(thing) is { } own) { own(thing!) = target; if (((Building_Turret)thing!).AttackVerb is { } verb) verb.burstShotsLeft = warmup; }
                else if (part >= 0 && thing is ThingWithComps whole && part < whole.comps.Count && whole.comps[part] is CompTurretGun one) { one.currentTarget = target; one.burstWarmupTicksLeft = warmup; one.burstCooldownTicksLeft = cooldown; }
                break;
            case Effects.Once.Stance: ReadStance(r, pawn, map, now); break;
        }
    }

    /// <summary>The laser of Rimatomics draws its beam to what it shoots at, without a look whether that is still known. Here a shell may be gone a moment before the host says that the shot is over.</summary>
    [HarmonyPatch]
    static class Beam
    {
        static MethodInfo? draw; static bool Prepare() => (draw ??= Effects.Named.Method("Rimatomics.Building_HEL", "DrawAt")) != null; static MethodBase TargetMethod() => draw!;
        static void Prefix(Building_Turret __instance, ref float ___beamAlpha)
        {
            if (!Session.IsReplica || TargetOf(__instance) is not { } target || target(__instance).Thing != null) return;
            ___beamAlpha = 0f; if (__instance.AttackVerb is { } verb) verb.burstShotsLeft = 0;
        }
    }

    static LocalTargetInfo Local(TargetInfo target) => target.HasThing ? target.Thing : target.IsValid ? target.Cell : LocalTargetInfo.Invalid;

    static readonly HashSet<string> odd = new();
    static void ReadStance(BinaryReader r, Pawn? pawn, Map? map, int now)
    {
        byte kind = r.ReadByte(); if (kind == 0) { if (pawn?.stances is { } free) free.curStance = new Stance_Mobile { stanceTracker = free }; return; }
        byte flags = r.ReadByte(); int left = r.Read7BitEncodedInt(); var target = Local(Effects.ReadTarget(r, map)); string name = r.ReadString(); byte shot = r.ReadByte(); var lean = new IntVec3(r.ReadSByte(), 0, r.ReadSByte());
        string kindName = kind == 3 ? r.ReadString() : ""; var parts = kind == 3 ? r.ReadBytes(r.ReadUInt16()) : null;
        if (pawn?.stances is not { } stances) return;
        var verb = name == "" ? null : Known.Resolve(name) as Verb; if (verb != null && shot < 255) verb.lastShotTick = now - shot;
        // Not the constructors that take a target: those begin to aim, with all that can be seen and heard of it.
        Stance_Busy? busy = null;
        if (parts != null) try { if (AccessTools.TypeByName(kindName) is { } type && typeof(Stance_Busy).IsAssignableFrom(type)) { busy = (Stance_Busy)Activator.CreateInstance(type, nonPublic: true)!; Parts.ReadWhole(parts, busy, typeof(Stance), map); } } catch (Exception e) { busy = null; if (odd.Add(kindName)) RimCoopMod.Complain($"{pawn} cannot stand as {kindName}: {e.Message}"); }
        busy ??= kind == 1 ? new Stance_Warmup { drawAimPie = (flags & 2) != 0 } : new Stance_Cooldown();
        busy.stanceTracker = stances; busy.ticksLeft = left; busy.startedTick = now; busy.focusTarg = target; busy.verb = verb; busy.neverAimWeapon = (flags & 1) != 0; busy.SetPieSizeFactor();
        stances.curStance = busy; pawn.Drawer.leaner.shootSourceOffset = lean;
    }

    /// <summary>The end of the warm-up is the shot, and that is the host's. After it, or when the gun has cooled down, nobody waits for another message.</summary>
    internal static void GoOn(Pawn pawn, int passed)
    {
        if (pawn.stances is not { curStance: Stance_Busy busy } stances || stances.stunner.Stunned) return;
        busy.ticksLeft -= passed; if (busy.ticksLeft > 0) return;
        if (busy is Stance_Warmup || busy.GetType().Assembly != typeof(Thing).Assembly) busy.ticksLeft = 1; else stances.curStance = new Stance_Mobile { stanceTracker = stances };
    }
}
