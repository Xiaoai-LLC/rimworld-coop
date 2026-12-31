// Development only. Runs the search for orders in other mods (ModScan) without the game and writes down what it finds.
//   Scan <game folder> <Harmony folder> <RimCoop.dll> <list of assemblies: mod TAB path> <output file>
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

internal static class Program
{
    static int Main(string[] args)
    {
        var files = File.ReadLines(args[3]).Select(l => l.Split('\t')).ToList();
        var folders = new[] { args[0], args[1], Path.GetDirectoryName(Path.GetFullPath(args[2]))! }.Concat(files.Select(f => Path.GetDirectoryName(f[1])!)).Distinct().ToList();
        AssemblyLoadContext.Default.Resolving += (context, name) => folders.Select(f => Path.Combine(f, name.Name + ".dll")).FirstOrDefault(File.Exists) is { } path ? context.LoadFromAssemblyPath(path) : null;
        // Most mods were written for Unity itself. The game has its types in a library of its own.
        AppDomain.CurrentDomain.AssemblyResolve += (_, e) => new AssemblyName(e.Name).Name is { } name && name.StartsWith("Unity") ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(args[0], "UnityStubs.dll")) : null;
        return Run(files, args[2], args[4]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(System.Collections.Generic.List<string[]> files, string mod, string output)
    {
        var coop = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(mod));
        var mods = files.Select(f => { try { return AssemblyLoadContext.Default.LoadFromAssemblyPath(f[1]); } catch (Exception e) { Console.WriteLine($"{f[1]}: {e.Message}"); return null; } }).OfType<Assembly>().Distinct().ToList();
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var orders = coop.GetType("RimCoop.Orders")!; orders.GetMethod("ReadList", any)!.Invoke(null, null);
        var known = ((System.Collections.IEnumerable)orders.GetProperty("All", any)!.GetValue(null)!).Cast<object>().Select(o => (MethodBase)o.GetType().GetProperty("Method", any)!.GetValue(o)!).ToList();
        var scan = coop.GetType("RimCoop.ModScan")!; long before = GC.GetTotalMemory(true);
        var result = scan.GetMethod("Run", any)!.Invoke(null, new object[] { mods, known })!;
        object Get(string name) => scan.GetField(name, any)!.GetValue(result)!;
        var report = (System.Collections.Generic.List<string[]>)Get("Report");
        File.WriteAllLines(output, report.OrderBy(r => r[1], StringComparer.Ordinal).ThenBy(r => r[2], StringComparer.Ordinal).ThenBy(r => r[0], StringComparer.Ordinal).ThenBy(r => r[3], StringComparer.Ordinal).Select(r => string.Join("\t", r)).Distinct());
        Console.WriteLine($"{mods.Count} assemblies, {Get("Methods")} methods, {Get("Ms"):N0} ms, {(GC.GetTotalMemory(true) - before) / 1048576} MB more; {known.Count} orders of the game");
        foreach (var kind in report.GroupBy(r => r[0]).OrderByDescending(g => g.Count())) Console.WriteLine($"{kind.Count(),6} {kind.Key}");
        return 0;
    }
}
