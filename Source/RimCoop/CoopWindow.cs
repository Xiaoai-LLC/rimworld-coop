using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LiteNetLib;
using System;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>Opens a room or joins one. Reached from the main menu and from the menu in a running game.</summary>
internal sealed class CoopWindow : Window
{
    public override Vector2 InitialSize => new(560f, 330f + (Session.Players.Count == 0 ? 0f : 34f + Session.Players.Count * 26f));
    int listed;
    string addresses = "";

    internal CoopWindow() { doCloseX = true; closeOnClickedOutside = true; absorbInputAroundWindow = true; forcePause = false; }

    public override void PreOpen()
    {
        base.PreOpen(); listed = Session.Players.Count;
        addresses = string.Join(", ", NetUtils.GetLocalIpList(LocalAddrType.IPv4).Where(a => !a.StartsWith("169.254.") && a != "127.0.0.1").Distinct());
    }

    static string Status => Session.Stage == Stage.Joining && Session.Progress > 0f ? "RimCoop.Receiving".Translate(Session.Progress.ToStringPercent()) : ("RimCoop." + Session.Stage switch
    {
        Stage.HostWaiting => "HostWaiting", Stage.HostPlaying => Session.HoldTicks ? "HostBusy" : "HostPlaying",
        Stage.Joining => "Joining", Stage.Loading => "Opening", Stage.Playing => "Playing", _ => "Off",
    }).Translate();

    /// <summary>Who is here, each in the colour of their pointer. A click shows where that player is.</summary>
    static void ListPlayers(Listing_Standard list)
    {
        list.Label("RimCoop.Players".Translate(Session.Players.Count, Net.MaxPlayers));
        foreach (var player in Session.Players)
        {
            var row = list.GetRect(24f, 1f); bool own = player.Number == Session.Me;
            Widgets.DrawBoxSolid(new Rect(row.x + 4f, row.y + 5f, 14f, 14f), player.Color);
            string text = player.Name + (own ? "RimCoop.You".Translate().ToString() : player.Number == 0 ? "RimCoop.TheHost".Translate().ToString() : "");
            Widgets.Label(new Rect(row.x + 28f, row.y, row.width - 32f, row.height), text);
            if (own || !Pointers.CanJumpTo(player.Number)) continue;
            Widgets.DrawHighlightIfMouseover(row); TooltipHandler.TipRegion(row, "RimCoop.JumpTo".Translate());
            if (Widgets.ButtonInvisible(row)) Pointers.JumpTo(player.Number);
        }
    }

    public override void DoWindowContents(Rect inRect)
    {
        if (listed != Session.Players.Count) { listed = Session.Players.Count; windowRect.height = InitialSize.y; }
        var settings = RimCoopMod.Settings;
        var list = new Listing_Standard(); list.Begin(inRect);
        Text.Font = GameFont.Medium; list.Label("RimCoop.Menu".Translate()); Text.Font = GameFont.Small;
        list.Label(Status); list.GapLine();
        if (Session.Stage == Stage.Off && ModCheck.Other is { } other) { GUI.color = ColorLibrary.RedReadable; list.Label("RimCoop.OtherMultiplayer".Translate(other)); GUI.color = Color.white; }
        else if (Session.Stage != Stage.Off)
        {
            if (Session.Stage is Stage.HostWaiting or Stage.HostPlaying) list.Label("RimCoop.LocalAddresses".Translate(addresses + "  :" + settings.Port));
            if (Session.Players.Count > 0) ListPlayers(list);
            list.Gap(); if (list.ButtonText("RimCoop.LeaveButton".Translate())) Session.Leave(null);
        }
        else if (Current.ProgramState == ProgramState.Playing)
        {
            Name(list, settings);
            settings.Port = list.TextEntryLabeled("RimCoop.Port".Translate(), settings.Port);
            list.Label("RimCoop.LocalAddresses".Translate(addresses)); list.Gap();
            if (list.ButtonText("RimCoop.HostButton".Translate())) Host(settings);
        }
        else
        {
            Name(list, settings);
            settings.Address = list.TextEntryLabeled("RimCoop.Address".Translate(), settings.Address); list.Gap();
            if (list.ButtonText("RimCoop.JoinButton".Translate())) Join(settings);
            list.Gap(); list.Label("RimCoop.HostHint".Translate());
        }
        list.Gap(); GUI.color = Color.gray; list.Label("RimCoop.NetworkHint".Translate()); GUI.color = Color.white;
        list.End();
    }

    /// <summary>Starts with the name on Steam, if there is one.</summary>
    static void Name(Listing_Standard list, RimCoopSettings settings)
    {
        if (settings.Name == "" && !named) settings.Name = Player.OwnName;
        named = true; settings.Name = list.TextEntryLabeled("RimCoop.Name".Translate(), settings.Name);
        if (settings.Name.Length > 20) settings.Name = settings.Name[..20];
    }
    static bool named;

    /// <summary>The key that confirms does what the button does, and does not only close the window.</summary>
    public override void OnAcceptKeyPressed()
    {
        if (Session.Stage != Stage.Off || ModCheck.Other != null) { base.OnAcceptKeyPressed(); return; }
        Event.current.Use(); if (Current.ProgramState == ProgramState.Playing) Host(RimCoopMod.Settings); else Join(RimCoopMod.Settings);
    }

    static void Host(RimCoopSettings settings)
    {
        if (!int.TryParse(settings.Port, out int port) || port is <= 0 or >= 65536) { Refuse("RimCoop.NoPort".Translate()); return; }
        settings.Write();
        try { Session.Host(port); }
        catch (InvalidOperationException e) { Refuse(e.Message); }
        catch (Exception e) when (IsNetwork(e)) { RimCoopMod.Say("cannot host: " + e.Message); Refuse("RimCoop.NoPort".Translate()); }
    }

    static void Join(RimCoopSettings settings)
    {
        string text = settings.Address.Trim(); int colon = text.LastIndexOf(':'), port = 27100;
        string host = colon < 0 ? text : text[..colon];
        if (host == "" || colon >= 0 && !(int.TryParse(text[(colon + 1)..], out port) && port is > 0 and < 65536))
        { Messages.Message("RimCoop.BadAddress".Translate(), MessageTypeDefOf.RejectInput, historical: false); return; }
        settings.Write();
        try { Session.Join(host, port); } catch (Exception e) when (IsNetwork(e)) { RimCoopMod.Say("cannot join: " + e.Message); Refuse("RimCoop.NoAddress".Translate()); }
    }

    static bool IsNetwork(Exception e) => e is System.IO.IOException or System.Net.Sockets.SocketException or ArgumentException;
    static void Refuse(string why) => Messages.Message(why, MessageTypeDefOf.RejectInput, historical: false);
}

[HarmonyPatch(typeof(MainMenuDrawer), nameof(MainMenuDrawer.DoMainMenuControls))]
internal static class InMainMenu
{
    internal static bool First;
    static void Prefix() => First = true;
    static void Finalizer() => First = false;
}

/// <summary>The first list that the menu draws is the one with "New colony" and "Options".</summary>
[HarmonyPatch(typeof(OptionListingUtility), nameof(OptionListingUtility.DrawOptionListing))]
internal static class AddMenuEntry
{
    static void Prefix(List<ListableOption> __1)
    {
        if (!InMainMenu.First) return;
        InMainMenu.First = false;
        int at = __1.FindIndex(o => o.label == "Options".Translate().ToString());
        __1.Insert(at < 0 ? __1.Count : at, new ListableOption("RimCoop.Menu".Translate(), () =>
        {
            if (Current.ProgramState == ProgramState.Playing) Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
            Find.WindowStack.Add(new CoopWindow());
        }));
    }
}
