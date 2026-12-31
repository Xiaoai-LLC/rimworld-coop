using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>What one game has loaded. The host's world only means the same in a game that has loaded the same.</summary>
internal sealed record LoadedMod(string Id, string Name, uint Defs, List<(string Name, Guid Version)> Code)
{
    internal bool SameAs(LoadedMod other) => Defs == other.Defs && Code.SequenceEqual(other.Code);
}

/// <summary>Compares the mods of both games when somebody wants to join, so that the player reads which mod is the matter.</summary>
internal static class ModCheck
{
    static uint Mix(uint hash, string text) { foreach (char c in text) unchecked { hash = (hash ^ c) * 16777619; } return hash; }
    /// <summary>In whatever order they come.</summary>
    static uint Names(IEnumerable<Def> defs) { uint sum = 0; foreach (var def in defs) unchecked { sum += Mix(Mix(2166136261, def.GetType().FullName!), "/" + def.defName); } return sum; }

    /// <summary>Taken when everything is loaded and all mods have had their first turn: some add more columns and buttons once a game is running.</summary>
    [HarmonyLib.HarmonyPatch(typeof(StaticConstructorOnStartupUtility), nameof(StaticConstructorOnStartupUtility.CallAll))]
    static class WhenLoaded { [HarmonyLib.HarmonyPriority(HarmonyLib.Priority.Last)] static void Postfix() { own = null; try { _ = Own; } catch (Exception e) { RimCoopMod.Complain("the mods could not be looked at: " + e); } } }

    static List<LoadedMod>? own; static uint all;
    internal static List<LoadedMod> Own
    {
        get
        {
            if (own != null) return own;
            Orders.FinishMods(); all = 0;
            foreach (var type in GenDefDatabase.AllDefTypesWithDatabases()) unchecked { all += Names(GenDefDatabase.GetAllDefsInDatabaseForDef(type)); }
            return own = LoadedModManager.RunningModsListForReading.Select(m => new LoadedMod(m.PackageIdPlayerFacing.ToLowerInvariant(), m.Name, Names(m.AllDefs),
                m.assemblies.loadedAssemblies.Select(a => (a.GetName().Name!, a.ManifestModule.ModuleVersionId)).Distinct().OrderBy(a => a.Item1, StringComparer.Ordinal).ToList())).ToList();
        }
    }
    /// <summary>What there is to build, wear and meet. The settings of a mod can change that as well.</summary>
    internal static uint AllDefs { get { _ = Own; return all; } }

    /// <summary>For the test: to see which ones are not the same in two games.</summary>
    internal static void WriteNames(string file) => File.WriteAllLines(file, GenDefDatabase.AllDefTypesWithDatabases().SelectMany(GenDefDatabase.GetAllDefsInDatabaseForDef).Select(d => $"{d.modContentPack?.PackageId}\t{d.GetType().FullName}\t{d.defName}").OrderBy(l => l, StringComparer.Ordinal));

    internal static void Write(BinaryWriter w)
    {
        w.Write((ushort)Own.Count);
        foreach (var mod in Own) { w.Write(mod.Id); w.Write(mod.Name); w.Write(mod.Defs); w.Write((byte)mod.Code.Count); foreach (var (name, version) in mod.Code) { w.Write(name); w.Write(version.ToByteArray()); } }
    }
    internal static List<LoadedMod> Read(BinaryReader r)
    {
        var mods = new List<LoadedMod>();
        for (int n = r.ReadUInt16(); n > 0; n--)
        {
            string id = r.ReadString(), name = r.ReadString(); uint defs = r.ReadUInt32(); var code = new List<(string, Guid)>();
            for (int k = r.ReadByte(); k > 0; k--) code.Add((r.ReadString(), new Guid(r.ReadBytes(16))));
            mods.Add(new LoadedMod(id, name, defs, code));
        }
        return mods;
    }
    internal static bool Same(List<LoadedMod> a, List<LoadedMod> b) => a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.SameAs(p.Second));

    /// <summary>These do the same work in another way, and both would want to rule the same game.</summary>
    static readonly HashSet<string> others = new() { "rimworld.multiplayer", "rwmt.multiplayer", "nova.rimworldtogether" };
    internal static string? Other => LoadedModManager.RunningModsListForReading.Find(m => others.Contains(m.PackageIdPlayerFacing.ToLowerInvariant()))?.Name;
}

/// <summary>Tells the guest what the host has and this game has not, and the other way round.</summary>
internal sealed class DifferentModsWindow : Window
{
    readonly List<LoadedMod> theirs; readonly List<(string Text, Color Color)> rows = new(); readonly bool canSwitch; Vector2 scroll;
    public override Vector2 InitialSize => new(640f, 560f);

    internal DifferentModsWindow(List<LoadedMod> theirs)
    {
        this.theirs = theirs; doCloseX = true; absorbInputAroundWindow = true; forcePause = true;
        var own = ModCheck.Own; var mine = own.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First()); var host = theirs.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        Color bad = new(1f, 0.55f, 0.5f), off = new(1f, 0.85f, 0.5f), extra = new(0.7f, 0.85f, 1f);
        foreach (var mod in theirs) if (!mine.ContainsKey(mod.Id)) { bool here = ModLister.GetModWithIdentifier(mod.Id, ignorePostfix: true) != null; rows.Add(((here ? "RimCoop.ModOff" : "RimCoop.ModMissing").Translate(mod.Name).ToString(), here ? off : bad)); }
        foreach (var mod in own) if (!host.ContainsKey(mod.Id)) rows.Add(("RimCoop.ModExtra".Translate(mod.Name), extra));
        // Mods add to what others have brought, even to the game's own. Only with the same list does that say something about each of them.
        bool alike = rows.Count == 0;
        foreach (var mod in theirs) if (mine.TryGetValue(mod.Id, out var same) && (alike ? !same.SameAs(mod) : !same.Code.SequenceEqual(mod.Code))) rows.Add(("RimCoop.ModVersion".Translate(mod.Name), bad));
        bool order = rows.Count == 0; if (order) rows.Add(("RimCoop.ModOrder".Translate(), off));
        canSwitch = (order || rows.Exists(r => r.Color != bad)) && theirs.All(m => ModLister.GetModWithIdentifier(m.Id, ignorePostfix: true) != null);
        foreach (var (text, _) in rows) RimCoopMod.Say("  " + text);
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium; Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), "RimCoop.ModsDiffer".Translate()); Text.Font = GameFont.Small;
        string hint = (canSwitch ? "RimCoop.ModsDifferSwitch" : "RimCoop.ModsDifferHint").Translate(); float height = Text.CalcHeight(hint, inRect.width);
        Widgets.Label(new Rect(0f, 40f, inRect.width, height), hint);
        var outer = new Rect(0f, 50f + height, inRect.width, inRect.height - height - 100f); var inner = new Rect(0f, 0f, outer.width - 16f, rows.Count * 26f);
        Widgets.DrawMenuSection(outer); Widgets.BeginScrollView(outer, ref scroll, inner);
        for (int i = 0; i < rows.Count; i++)
        {
            var row = new Rect(6f, i * 26f, inner.width - 6f, 26f); if (row.yMax < scroll.y || row.y > scroll.y + outer.height) continue;
            GUI.color = rows[i].Color; Widgets.Label(row, rows[i].Text.Truncate(row.width)); GUI.color = Color.white; TooltipHandler.TipRegion(row, rows[i].Text);
        }
        Widgets.EndScrollView();
        if (Widgets.ButtonText(new Rect(0f, inRect.height - 38f, 160f, 38f), "CloseButton".Translate())) Close();
        if (canSwitch && Widgets.ButtonText(new Rect(inRect.width - 300f, inRect.height - 38f, 300f, 38f), "RimCoop.ModsSwitch".Translate()))
            Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("RimCoop.ModsSwitchSure".Translate(), Switch, destructive: true));
    }

    /// <summary>The way the game itself does it when a save was made with other mods.</summary>
    void Switch()
    {
        var ids = theirs.Select(m => ModLister.GetModWithIdentifier(m.Id, ignorePostfix: true)!.PackageId).ToList();
        ModsConfig.SetActiveToList(ids); ModsConfig.SaveFromList(ids); ModsConfig.RestartFromChangedMods();
    }
}
