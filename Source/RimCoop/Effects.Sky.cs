using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>Lightning. Some of it does damage while it ages, so a guest only gets what is nothing but a picture. What it sets on fire comes by itself.</summary>
internal static partial class Effects
{
    /// <summary>Strike: the game's own bolt. Flash: any that has nothing but fields. Cell and Column: those of the Ariandel library, which work out their picture when they are made.</summary>
    enum Sky : byte { Strike, Flash, Cell, Column }

    static readonly Dictionary<Type, Sky?> skies = new();
    static Sky? KindOf(Type type)
    {
        if (skies.TryGetValue(type, out var known)) return known; Sky? kind = null;
        if (type.FullName!.StartsWith("AriandelLibrary.", StringComparison.Ordinal))
            kind = type.Name == "WeatherEvent_LightningStrikeVisual" ? Sky.Column : type.Name.Contains("LightningWrapper") && AccessTools.Field(type, "customLightning") != null && AccessTools.Constructor(type, new[] { typeof(IntVec3), typeof(Map) }) != null ? Sky.Cell : null;
        // One with a step of its own may do more in it than grow old.
        else if (type != typeof(WeatherEvent_LightningStrike) && typeof(WeatherEvent_LightningFlash).IsAssignableFrom(type) && type.GetMethod(nameof(WeatherEvent.WeatherEventTick))?.DeclaringType == typeof(WeatherEvent_LightningFlash) && Parts.Of(type, typeof(WeatherEvent)).Strange.Length == 0) kind = Sky.Flash;
        return skies[type] = kind;
    }

    /// <summary>Also the one that a bolt with a delay has been waiting for.</summary>
    [HarmonyPatch(typeof(WeatherEvent_LightningStrike), nameof(WeatherEvent_LightningStrike.DoStrike))]
    static class SeeStrike
    {
        static bool Prefix() => !Session.IsReplica;
        static void Postfix(IntVec3 __0, Map __1) { if (!Recording || !Pointers.Sees(__1)) return; var w = Add(Once.Sky, __1); w.Write((byte)Sky.Strike); w.Write(__0); }
    }

    [HarmonyPatch(typeof(WeatherEventHandler), nameof(WeatherEventHandler.AddEvent))]
    static class SeeLightning
    {
        static bool Prefix() => !Session.IsReplica;
        static void Postfix(WeatherEvent __0)
        {
            if (!Recording || !Pointers.Sees(__0.map) || KindOf(__0.GetType()) is not { } kind) return;
            object Of(object one, string field) => AccessTools.Field(one.GetType(), field).GetValue(one)!;
            try
            {
                using var body = new MemoryStream(); using var b = new BinaryWriter(body); b.Write((byte)kind); b.Write(__0.GetType().FullName!);
                if (kind == Sky.Flash) Parts.WriteWhole(b, __0, typeof(WeatherEvent));
                else if (kind == Sky.Cell) b.Write((IntVec3)Of(Of(__0, "customLightning"), "strikeLoc"));
                else
                {
                    var place = (Matrix4x4)Of(Of(__0, "column"), "matrix"); b.Write(place.m03); b.Write(place.m23); b.Write((uint)((float)Of(__0, "seed") * 64f));
                    foreach (string part in columns) b.Write((AccessTools.Field(Of(__0, part).GetType(), "def").GetValue(Of(__0, part)) as Def)?.defName ?? "");
                }
                b.Flush(); Add(Once.Sky, __0.map).Write(body.GetBuffer(), 0, (int)body.Length);
            }
            catch (Exception e) { skies[__0.GetType()] = null; RimCoopMod.Complain($"lightning {__0.GetType()} cannot be sent: {e.Message}"); }
        }
    }
    static readonly string[] columns = { "column", "impact", "sparks" };

    static void ReadSky(BinaryReader r, Map? map)
    {
        var kind = (Sky)r.ReadByte(); if (kind == Sky.Strike) { var at = r.ReadCell(); Show(map, () => new WeatherEvent_LightningStrike(map, at) { boltMesh = LightningBoltMeshPool.RandomBoltMesh }); return; }
        var type = AccessTools.TypeByName(r.ReadString());
        if (kind == Sky.Flash)
        {
            var data = r.ReadBytes(r.ReadUInt16()); if (type == null || KindOf(type) != kind) return;
            Show(map, () => { var one = (WeatherEvent)RuntimeHelpers.GetUninitializedObject(type); Parts.ReadWhole(data, one, typeof(WeatherEvent), map); one.map = map; return one; });
        }
        else if (kind == Sky.Cell) { var at = r.ReadCell(); if (type != null && KindOf(type) == kind) Show(map, () => (WeatherEvent)Activator.CreateInstance(type, at, map)!); }
        else if (kind == Sky.Column)
        {
            var at = new Vector3(r.ReadSingle(), 0f, r.ReadSingle()); uint seed = r.ReadUInt32(); var names = new[] { r.ReadString(), r.ReadString(), r.ReadString() }; if (type == null || KindOf(type) != kind) return;
            var make = AccessTools.GetDeclaredConstructors(type).Find(c => c.GetParameters().Length == 6); var needs = make.GetParameters();
            Def? Part(int i) => names[i] == "" ? null : GenDefDatabase.GetDefSilentFail(needs[i + 2].ParameterType, names[i]);
            Show(map, () => (WeatherEvent)make.Invoke(new object?[] { map, at, Part(0), Part(1), Part(2), seed }));
        }
        else throw new InvalidDataException($"lightning of kind {(byte)kind}");
    }

    /// <summary>What it throws around while it is made is sent as well, each spark by itself.</summary>
    static void Show(Map? map, Func<WeatherEvent> make)
    {
        if (map == null) return; bool before = Taking; Taking = true; Rand.PushState();
        try { map.weatherManager.eventHandler.liveEvents.Add(make()); } finally { Rand.PopState(); Taking = before; }
    }
}
