using System;
using System.Diagnostics;
using UnityEngine;
using Verse;

namespace RimCoop;

/// <summary>Moves a replica's game time along with the host's: smooth between messages, never backwards.</summary>
internal static class ReplicaClock
{
    static int hostTick;
    static long heardAt;
    internal static float Rate { get; private set; }
    internal static int Updates;

    internal static void Reset(int tick) { hostTick = tick; Rate = 0; heardAt = Stopwatch.GetTimestamp(); Updates = 0; }

    internal static void Hear(int tick, float rate, TimeSpeed speed)
    {
        hostTick = tick; Rate = rate; heardAt = Stopwatch.GetTimestamp(); Updates++;
        // Only for the speed buttons: a replica never ticks by its own speed.
        if (Current.Game != null) Find.TickManager.curTimeSpeed = speed;
    }

    internal static void Follow(TickManager ticks)
    {
        ticks.ticksThisFrame = 0;
        // A silent host must not let this game run ahead for long.
        double seconds = Math.Min(Stopwatch.GetElapsedTime(heardAt).TotalSeconds, 0.5);
        int now = hostTick + (int)(seconds * 60 * Rate);
        int passed = now - ticks.ticksGameInt;
        if (passed <= 0) return;
        ticks.ticksGameInt = now;
        // Footprints, breath and swaying look at this to know that time moved.
        ticks.ticksThisFrame = Math.Min(passed, 15);
        Shader.SetGlobalFloat(ShaderPropertyIDs.GameSeconds, now.TicksToSeconds());
        PawnMotion.Advance(passed); Effects.Tick(passed);
        Refresh.Tick(now, passed);
        // Shown on screen, worked out from what is on the map, and normally refreshed by ticking.
        if (now / 204 != (now - passed) / 204) foreach (var map in Find.Maps) map.resourceCounter.UpdateResourceCounts();
        if (now / 60 != (now - passed) / 60) Find.World.tileTemperatures.WorldComponentTick();
        foreach (var map in Find.Maps)
        {
            for (int i = 0; i < ticks.ticksThisFrame; i++) map.flecks.FleckManagerTick();
            // One weather turns into the next by its age. Rain and fog move, and can be heard; lightning is the host's.
            var sky = map.weatherManager; sky.curWeatherAge += passed;
            if (map != Find.CurrentMap) continue;
            for (int i = 0; i < ticks.ticksThisFrame; i++)
            {
                foreach (var overlay in sky.curWeather.Worker.overlays) overlay.TickOverlay(map, sky.TransitionLerpFactor);
                if (sky.TransitionLerpFactor < 1f) foreach (var overlay in sky.lastWeather.Worker.overlays) overlay.TickOverlay(map, 1f - sky.TransitionLerpFactor);
            }
            sky.AmbientSoundsTick();
        }
    }
}
