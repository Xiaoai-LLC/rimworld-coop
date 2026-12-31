using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimCoop;

/// <summary>
/// What single other mods need beyond what ModScan finds out by itself. Everything here is looked up by
/// name, and nothing happens when the mod is not there.
/// </summary>
internal static class ModHelp
{
    internal static bool Has(string type, out Type found) { found = AccessTools.TypeByName(type)!; return found != null; }

    // ---- faces, ears and tails: chosen by chance when a pawn is drawn for the first time, which happens in each game by itself

    static bool facesSought; static Type? face, alien, alienAnimal; static MethodInfo? chooseFace; static readonly Dictionary<Type, (FieldInfo Kind, FieldInfo Color, FieldInfo? Second)> faceFields = new();
    static FieldInfo? parts, animalParts, channels, partColors;
    static readonly ConditionalWeakTable<Pawn, object> chosen = new();

    static bool Faces()
    {
        if (facesSought) return face != null || alien != null;
        facesSought = true;
        if (Has("AlienRace.AlienPartGenerator+AlienComp", out alien!)) { parts = AccessTools.Field(alien, "addonVariants"); channels = AccessTools.Field(alien, "colorChannels"); partColors = AccessTools.Field(alien, "addonColors"); }
        if (Has("AlienRace.AnimalComp", out alienAnimal!)) animalParts = AccessTools.Field(alienAnimal, "addonVariants");
        if (Has("FacialAnimation.IFacialAnimationController", out var type) && AccessTools.Method(type, "InitializeIfNeed") is { } method) { face = type; chooseFace = method; }
        return face != null || alien != null;
    }

    /// <summary>On the host, before a pawn is sent: what would only be made up when somebody looks at it.</summary>
    internal static void Complete(Pawn pawn)
    {
        if (!Faces() || chosen.TryGetValue(pawn, out _)) return;
        chosen.Add(pawn, pawn);
        try
        {
            foreach (var comp in pawn.AllComps)
            {
                if (face?.IsInstanceOfType(comp) == true) chooseFace!.Invoke(comp, null);
                var field = alien?.IsInstanceOfType(comp) == true ? parts : alienAnimal?.IsInstanceOfType(comp) == true ? animalParts : null;
                if (field != null && field.GetValue(comp) is not System.Collections.ICollection { Count: > 0 }) pawn.Drawer.renderer.EnsureGraphicsInitialized();
            }
        }
        catch (Exception e) { RimCoopMod.Complain($"{pawn} has no looks yet: {(e.InnerException ?? e).Message}"); }
    }

    /// <summary>What else a pawn's picture depends on.</summary>
    internal static int Look(Pawn pawn)
    {
        if (!Faces()) return 0;
        var look = new HashCode();
        foreach (var comp in pawn.AllComps)
        {
            if (alien?.IsInstanceOfType(comp) == true || alienAnimal?.IsInstanceOfType(comp) == true)
            {
                if ((alien!.IsInstanceOfType(comp) ? parts : animalParts)?.GetValue(comp) is List<int> variants) foreach (int one in variants) look.Add(one);
                if (!alien.IsInstanceOfType(comp)) continue;
                if (channels?.GetValue(comp) is System.Collections.IDictionary all) foreach (System.Collections.DictionaryEntry pair in all) AddBoth(pair.Value);
                if (partColors?.GetValue(comp) is System.Collections.IEnumerable each) foreach (var both in each) AddBoth(both);
                continue;
            }
            if (face?.IsInstanceOfType(comp) != true) continue;
            if (!faceFields.TryGetValue(comp.GetType(), out var fields)) faceFields[comp.GetType()] = fields = (AccessTools.Field(comp.GetType(), "faceType"), AccessTools.Field(comp.GetType(), "color"), comp.GetType().GetField("secondColor", AccessTools.all));
            look.Add((fields.Kind?.GetValue(comp) as Def)?.shortHash ?? 0); look.Add(fields.Color?.GetValue(comp)); if (fields.Second != null) look.Add(fields.Second.GetValue(comp));
        }
        return look.ToHashCode();

        void AddBoth(object? both)
        {
            if (both == null) return;
            if (!tuples.TryGetValue(both.GetType(), out var fields)) tuples[both.GetType()] = fields = (AccessTools.Field(both.GetType(), "first"), AccessTools.Field(both.GetType(), "second"));
            look.Add(fields.First?.GetValue(both)); look.Add(fields.Second?.GetValue(both));
        }
    }

    static readonly Dictionary<Type, (FieldInfo? First, FieldInfo? Second)> tuples = new();

    // ---- what pawns say, above their heads

    static MethodInfo? bubble; static bool bubbleSought;
    /// <summary>New lines of the log have come from the host. The mod that shows them waits for the moment in which they are written down.</summary>
    internal static void Said(List<LogEntry> fresh)
    {
        if (!bubbleSought) { bubbleSought = true; bubble = Has("Bubbles.Core.Bubbler", out var type) ? AccessTools.Method(type, "Add") : null; }
        if (bubble == null || fresh.Count > 20) return;
        foreach (var entry in fresh.AsEnumerable().Reverse()) try { bubble.Invoke(null, new object[] { entry }); } catch (Exception e) { RimCoopMod.Complain($"what was said cannot be shown: {(e.InnerException ?? e).Message}"); bubble = null; return; }
    }

    static bool? fourSpeeds;
    internal static bool FourSpeeds => fourSpeeds ??= Orders.Mods.Any(m => m.GetName().Name == "SmartSpeed");

    // ---- another window for trading

    /// <summary>The window with the trade that is being put together, if it is not the game's own.</summary>
    internal static Window? TradeWindow() => Find.WindowStack.Windows.FirstOrDefault(w => w.GetType().FullName == "DynamicTradeInterface.UserInterface.Window_DynamicTrade");

    internal static void RenewTradeWindow(Window window)
    {
        var type = window.GetType();
        AccessTools.Method(type, "RefreshData")?.Invoke(window, null);
        AccessTools.Field(type, "_globalRefresh")?.SetValue(window, true);
    }
}

/// <summary>
/// How much fits into one stack can be a mod's setting, and each player has their own. In the shared colony the
/// host's counts, or the guest's game would cut off what it cannot hold.
/// </summary>
internal static class StackLimits
{
    static readonly Dictionary<ThingDef, int> own = new();
    /// <summary>Both games have the same defs, which is made sure of before this, but perhaps not in the same order.</summary>
    static IEnumerable<ThingDef> All => DefDatabase<ThingDef>.AllDefsListForReading.OrderBy(d => d.defName, StringComparer.Ordinal);

    internal static void Write(BinaryWriter w)
    {
        var body = new MemoryStream(); using (var all = new BinaryWriter(body, System.Text.Encoding.UTF8, leaveOpen: true)) foreach (var def in All) all.Write7BitEncodedInt(Math.Max(0, def.stackLimit));
        w.WriteBlock(body.ToArray());
    }

    internal static void Take(BinaryReader r)
    {
        using var body = new BinaryReader(new MemoryStream(r.ReadBlock(), writable: false)); int different = 0;
        foreach (var def in All)
        {
            int limit = body.Read7BitEncodedInt(); if (limit == Math.Max(0, def.stackLimit)) continue;
            own.TryAdd(def, def.stackLimit); def.stackLimit = limit; different++;
        }
        if (different > 0) RimCoopMod.Say($"{different} kinds of things are stacked as high as on the host for now");
    }

    internal static void PutBack() { foreach (var (def, limit) in own) def.stackLimit = limit; own.Clear(); }
}
