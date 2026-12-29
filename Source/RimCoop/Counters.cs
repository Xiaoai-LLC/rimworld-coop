using System;
using System.Buffers.Text;
using System.Collections.Generic;

namespace RimCoop;

/// <summary>
/// Meat rots, batteries fill and machines count down, each of them all the time. The guest only needs to know when
/// that has gone on far enough to see, so such a number counts in steps. Its last step, to nothing, always counts.
/// </summary>
internal static class Counters
{
    /// <summary>Numbers that are not in ticks, or that count from the beginning of the game.</summary>
    static readonly Dictionary<string, double> steps = new()
    {
        ["rotProg"] = 15000, ["lastFriendlyTouchTick"] = 2500, ["updateCounter"] = 2500, ["fuel"] = 0.5, ["storedPower"] = 10, ["progress"] = 0.02, ["liquifiedNutrition"] = 0.25, ["fireSize"] = 0.1,
    };
    const int Longest = 40;

    /// <param name="salt">So that a whole harvest does not take its steps in the same moment.</param>
    internal static int Hash(ReadOnlySpan<byte> xml, int salt)
    {
        var hash = new HashCode(); int from = 0; Span<char> name = stackalloc char[Longest]; var named = steps.GetAlternateLookup<ReadOnlySpan<char>>();
        double share = (salt * 0.6180339887498949) % 1.0;
        for (int i = xml.IndexOf((byte)'<'); i >= 0 && i < xml.Length;)
        {
            int n = 0, j = i + 1;
            while (j < xml.Length && xml[j] is not ((byte)'>' or (byte)' ' or (byte)'/') && n < Longest) name[n++] = (char)xml[j++];
            if (n > 0 && j < xml.Length && xml[j] == (byte)'>')
            {
                double step = named.TryGetValue(name[..n], out double own) ? own : name[..n].Contains("icks", StringComparison.Ordinal) ? 0 : -1;
                if (step >= 0 && Utf8Parser.TryParse(xml[(j + 1)..], out double value, out int read) && j + 1 + read < xml.Length && xml[j + 1 + read] == (byte)'<')
                {
                    hash.AddBytes(xml[from..(j + 1)]); from = j + 1 + read;
                    hash.Add(value <= 0 ? 0 : 1 + (long)(step > 0 ? value / step + share : Steps(value) + share));
                }
            }
            int next = xml[(i + 1)..].IndexOf((byte)'<'); if (next < 0) break;
            i += 1 + next;
        }
        hash.AddBytes(xml[from..]);
        return hash.ToHashCode();
    }

    /// <summary>A second of game time at first, then a tenth of the number, and an hour of game time at most.</summary>
    static double Steps(double ticks) => ticks < 600 ? ticks / 60 : ticks < 25000 ? 10 + 10 * Math.Log(ticks / 600) : 48 + (ticks - 25000) / 2500;
}
