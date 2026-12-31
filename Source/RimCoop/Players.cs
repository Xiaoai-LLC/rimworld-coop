using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>Somebody in the game, as everybody knows them. The host is number 0.</summary>
internal sealed record Player(byte Number, string Name)
{
    /// <summary>Far apart from each other, and light enough to be seen on soil, stone, snow and at night.</summary>
    static readonly Color[] colors =
    {
        new(1f, 0.82f, 0.15f), new(0.25f, 0.70f, 1f), new(1f, 0.35f, 0.72f), new(0.40f, 0.95f, 0.35f),
        new(1f, 0.45f, 0.15f), new(0.70f, 0.50f, 1f), new(0.15f, 0.95f, 0.88f), new(0.96f, 0.96f, 0.96f),
    };
    internal Color Color => colors[Number % colors.Length];

    const int MaxName = 20;
    /// <summary>A name comes from another computer and is shown in texts that may contain markup.</summary>
    internal static string Clean(string name)
    {
        var text = new string((name ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c) && "<>{}[]()\\*".IndexOf(c) < 0).ToArray()).Trim();
        return text.Length > MaxName ? text[..MaxName].Trim() : text;
    }

    /// <summary>Without a name the player gets a number, and nobody gets the name of somebody else.</summary>
    internal static string Free(string wanted, byte number, IEnumerable<Player> others)
    {
        string name = Clean(wanted); if (name == "") name = "RimCoop.PlayerNumber".Translate(number + 1);
        var taken = others.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string free = name; for (int i = 2; taken.Contains(free); i++) free = name + " " + i;
        return free;
    }

    /// <summary>What this player is called: as typed into the co-op window, otherwise as on Steam.</summary>
    internal static string OwnName
    {
        get
        {
            string typed = Clean(RimCoopMod.Settings.Name); if (typed != "") return typed;
            try { string steam = Clean(SteamUtility.SteamPersonaName); return steam == "???" ? "" : steam; } catch (Exception) { return ""; }
        }
    }
}

/// <summary>Somebody who has joined, as the host keeps track of them.</summary>
internal sealed class Guest(NetPeer peer)
{
    internal readonly NetPeer Peer = peer;
    /// <summary>Null until the two games have found that they fit together.</summary>
    internal Player? Player;
    /// <summary>Waits for the world as it is now.</summary>
    internal bool Wants; internal long WantsAt;
    /// <summary>The world has been sent, and from then on everything that changes goes there too.</summary>
    internal bool HasWorld;
    /// <summary>The world is loaded. Orders given before that were meant for another one.</summary>
    internal bool Ready;
    internal bool Welcomed;
    internal int Generation;
    internal StateHash Sent;
    /// <summary>A window that stops time is open there.</summary>
    internal bool Holds;
    /// <summary>The pawn that is selected there: its needs and health are on a screen, so it is refreshed more often.</summary>
    internal int Focus;
    /// <summary>When this one was told to go. Whoever does not is shown the door.</summary>
    internal long RefusedAt;
    internal readonly long CameAt = System.Diagnostics.Stopwatch.GetTimestamp();

    public override string ToString() => Player == null ? "somebody" : $"player {Player.Number}";
}

/// <summary>Where everybody's mouse is, drawn on the map and on the planet in the colour of the player.</summary>
[StaticConstructorOnStartup]
internal static class Pointers
{
    enum Place : byte { Nowhere, Map, Planet }

    /// <summary>One mouse on the ground. Over a window it stays where it was before and is drawn paler.</summary>
    readonly record struct Spot(Place Place, bool Aside, int Id, int Layer, float X, float Z)
    {
        internal void Write(BinaryWriter w)
        {
            w.Write((byte)((byte)Place | (Aside ? 128 : 0))); if (Place == Place.Nowhere) return;
            w.Write(Id); if (Place == Place.Planet) w.Write((short)Layer); else { w.Write(X); w.Write(Z); }
        }
        internal static Spot Read(BinaryReader r)
        {
            byte kind = r.ReadByte(); var place = (Place)(kind & 127); bool aside = kind > 127;
            return place switch
            {
                Place.Map => new Spot(place, aside, r.ReadInt32(), 0, r.ReadSingle(), r.ReadSingle()),
                Place.Planet => new Spot(place, aside, r.ReadInt32(), r.ReadInt16(), 0, 0),
                _ => default,
            };
        }
    }

    sealed class Shown { internal Spot Spot; internal Vector3 At; internal bool Placed; }

    const float Every = 0.05f, Again = 0.5f, Size = 24f;
    /// <summary>The game throws all pictures away when the player chooses another language.</summary>
    static Texture2D Arrow { get { if (arrow == null) arrow = ContentFinder<Texture2D>.Get("RimCoop/Pointer"); return arrow; } }
    static Texture2D? arrow;
    static readonly Dictionary<byte, Shown> shown = new();
    static Spot mine; static float lookedAt, sentAt; static bool changed;

    /// <summary>What a guest has on the screen. Nobody needs to hear of a spark that nobody sees.</summary>
    readonly record struct Eye(int Map, short Left, short Bottom, short Right, short Top)
    {
        internal static Eye Look()
        {
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || LongEventHandler.AnyEventNowOrWaiting || Find.CurrentMap is not { } map) return new Eye(-1, 0, 0, 0, 0);
            var rect = Find.CameraDriver.CurrentViewRect; static short Near(int at) => (short)Mathf.Clamp(at, -1000, 2000); return new Eye(map.uniqueID, Near(rect.minX), Near(rect.minZ), Near(rect.maxX), Near(rect.maxZ));
        }
        internal void Write(BinaryWriter w) { w.Write(Map); w.Write(Left); w.Write(Bottom); w.Write(Right); w.Write(Top); }
        internal static Eye Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt16(), r.ReadInt16(), r.ReadInt16(), r.ReadInt16());
    }
    static Eye myEye; static readonly Dictionary<byte, Eye> eyes = new(); static Eye[] open = Array.Empty<Eye>();
    const int Margin = 6;
    /// <summary>Once a frame, on the host. Whoever is still loading sees nothing yet, and hears afterwards of what still lasts.</summary>
    internal static void LookAround() => open = eyes.Values.Where(e => e.Map >= 0).ToArray();
    /// <summary>A guest looks at this map.</summary>
    internal static bool Sees(Map? map) { if (map == null) return false; foreach (var eye in open) if (eye.Map == map.uniqueID) return true; return false; }
    internal static bool Sees(Map? map, IntVec3 cell)
    {
        if (map == null) return false;
        foreach (var eye in open) if (eye.Map == map.uniqueID && cell.x >= eye.Left - Margin && cell.x <= eye.Right + Margin && cell.z >= eye.Bottom - Margin && cell.z <= eye.Top + Margin) return true;
        return false;
    }
    /// <summary>What a guest sees of this map.</summary>
    internal static CellRect? View(Map map) { foreach (var eye in open) if (eye.Map == map.uniqueID) return CellRect.FromLimits(eye.Left, eye.Bottom, eye.Right, eye.Top); return null; }
    /// <summary>For the test.</summary>
    internal static int Heard;
    internal static Func<Vector2>? Pretend;

    internal static void Reset() { shown.Clear(); mine = default; changed = false; Heard = 0; eyes.Clear(); open = Array.Empty<Eye>(); myEye = default; }
    internal static void Forget(byte number) { eyes.Remove(number); if (shown.Remove(number)) changed = true; }

    static Spot Look()
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null || LongEventHandler.AnyEventNowOrWaiting) return default;
        bool aside = Pretend == null && (!Application.isFocused || Find.WindowStack.GetWindowAt(UI.MousePositionOnUIInverted) != null);
        if (aside) return mine with { Aside = true };
        if (RimWorld.Planet.WorldRendererUtility.WorldSelected)
        {
            var tile = RimWorld.GenWorld.MouseTile();
            return tile.Valid ? new Spot(Place.Planet, false, tile.tileId, tile.Layer.LayerID, 0, 0) : mine with { Aside = true };
        }
        if (Find.CurrentMap is not { } map) return default;
        var at = Pretend is { } pretend ? new Vector3(pretend().x, 0, pretend().y) : UI.MouseMapPosition();
        return new Spot(Place.Map, false, map.uniqueID, 0, Mathf.Clamp(at.x, -20f, map.Size.x + 20f), Mathf.Clamp(at.z, -20f, map.Size.z + 20f));
    }

    /// <summary>Tells the others, twenty times a second while something moves.</summary>
    internal static void Frame()
    {
        float now = Time.realtimeSinceStartup;
        if (now - lookedAt < Every) return;
        lookedAt = now;
        var spot = Look(); if (spot != mine) { mine = spot; changed = true; }
        if (Session.Stage == Stage.Playing && Eye.Look() is var eye && eye != myEye) { myEye = eye; changed = true; }
        // One of these can get lost, also the last one before the mouse stands still.
        if (!changed && now - sentAt < Again) return;
        changed = false; sentAt = now;
        if (Session.Stage == Stage.Playing) { Session.SendLoose(Msg.Pointer, w => { mine.Write(w); myEye.Write(w); }); return; }
        var all = shown.Select(s => (s.Key, s.Value.Spot)).Append((Key: (byte)0, Spot: mine)).ToList();
        Session.SendLoose(Msg.Pointers, w => { w.Write((byte)all.Count); foreach (var (number, one) in all) { w.Write(number); one.Write(w); } });
    }

    static void Hear(byte number, Spot spot)
    {
        if (!shown.TryGetValue(number, out var one)) shown[number] = one = new Shown();
        // Somewhere else altogether: it does not fly there.
        if (one.Spot.Place != spot.Place || one.Spot.Id != spot.Id && spot.Place == Place.Map || one.Spot.Layer != spot.Layer) one.Placed = false;
        if (one.Spot != spot) changed = true;
        one.Spot = spot; Heard++;
    }

    /// <summary>On the host: from one guest.</summary>
    internal static void HearOne(byte number, BinaryReader r)
    {
        var spot = Spot.Read(r); if (!float.IsFinite(spot.X) || !float.IsFinite(spot.Z)) throw new InvalidDataException("a pointer is nowhere");
        Hear(number, spot); eyes[number] = Eye.Read(r);
    }

    /// <summary>On a guest: from the host, with everybody's.</summary>
    internal static void HearAll(BinaryReader r)
    {
        var there = new HashSet<byte>();
        for (int n = r.ReadByte(); n > 0; n--) { byte number = r.ReadByte(); var spot = Spot.Read(r); if (number == Session.Me) continue; there.Add(number); Hear(number, spot); }
        foreach (byte gone in shown.Keys.Where(k => !there.Contains(k)).ToList()) shown.Remove(gone);
    }

    static Map? MapOf(Spot spot) => spot.Place == Place.Map ? Find.Maps.Find(m => m.uniqueID == spot.Id) : null;
    static RimWorld.Planet.PlanetTile TileOf(Spot spot) => spot.Place == Place.Planet && Find.WorldGrid.PlanetLayers.TryGetValue(spot.Layer, out var layer) && layer.InBounds(spot.Id) ? new RimWorld.Planet.PlanetTile(spot.Id, spot.Layer) : RimWorld.Planet.PlanetTile.Invalid;

    /// <summary>Shows this player what that one is looking at.</summary>
    internal static void JumpTo(byte number)
    {
        if (!shown.TryGetValue(number, out var one)) return;
        if (MapOf(one.Spot) is { } map) CameraJumper.TryJump(new Vector3(one.Spot.X, 0, one.Spot.Z).ToIntVec3().ClampInsideMap(map), map);
        else if (TileOf(one.Spot) is { Valid: true } tile) CameraJumper.TryJump(tile);
    }
    internal static bool CanJumpTo(byte number) => shown.TryGetValue(number, out var one) && one.Spot.Place != Place.Nowhere;

    internal static void Draw()
    {
        if (Event.current.type != EventType.Repaint || shown.Count == 0 || Session.Stage is not (Stage.HostPlaying or Stage.Playing) || Find.UIRoot.screenshotMode.FiltersCurrentEvent) return;
        bool planet = RimWorld.Planet.WorldRendererUtility.WorldSelected;
        foreach (var player in Session.Players)
        {
            if (player.Number == Session.Me || !shown.TryGetValue(player.Number, out var one)) continue;
            Vector3 goal; Vector2 at;
            if (!planet && MapOf(one.Spot) is { } map && map == Find.CurrentMap) goal = new Vector3(one.Spot.X, 0, one.Spot.Z);
            else if (planet && TileOf(one.Spot) is { Valid: true } tile && tile.Layer == RimWorld.Planet.PlanetLayer.Selected) goal = Find.WorldGrid.GetTileCenter(tile);
            else { one.Placed = false; continue; }
            // Between two messages it glides.
            one.At = one.Placed ? Vector3.Lerp(one.At, goal, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 18f)) : goal; one.Placed = true;
            if (!planet) at = one.At.MapToUIPosition();
            else if (!RimWorld.Planet.WorldRendererUtility.HiddenBehindTerrainNow(one.At)) at = RimWorld.Planet.GenWorldUI.WorldToUIPosition(one.At);
            else continue;
            if (at.x < -Size || at.y < -Size || at.x > UI.screenWidth || at.y > UI.screenHeight) continue;
            var color = player.Color; if (one.Spot.Aside) color.a = 0.45f;
            GUI.color = color; GUI.DrawTexture(new Rect(at.x, at.y, Size, Size), Arrow); GUI.color = Color.white;
            Text.Font = GameFont.Tiny; float width = Text.CalcSize(player.Name).x; Text.Font = GameFont.Small;
            GenMapUI.DrawThingLabel(new Vector2(at.x + 18f + width / 2f, at.y + 19f), player.Name, color);
        }
    }

    /// <summary>For the test: who points where.</summary>
    internal static string Describe() => $"pointers heard {Heard}: " + string.Join(", ", shown.OrderBy(s => s.Key).Select(s => $"{s.Key} {s.Value.Spot.Place} {s.Value.Spot.Id} ({s.Value.Spot.X:N0}, {s.Value.Spot.Z:N0}){(s.Value.Spot.Aside ? " aside" : "")}"));
}

/// <summary>Above the map and below the windows.</summary>
[HarmonyLib.HarmonyPatch(typeof(RimWorld.MapInterface), nameof(RimWorld.MapInterface.MapInterfaceOnGUI_BeforeMainTabs))]
internal static class PointersOnMap { static void Postfix() { if (!RimWorld.Planet.WorldRendererUtility.WorldSelected) Pointers.Draw(); } }
[HarmonyLib.HarmonyPatch(typeof(RimWorld.WorldInterface), nameof(RimWorld.WorldInterface.WorldInterfaceOnGUI))]
internal static class PointersOnPlanet { static void Postfix() { if (RimWorld.Planet.WorldRendererUtility.WorldSelected) Pointers.Draw(); } }
