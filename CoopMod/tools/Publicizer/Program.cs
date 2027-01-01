using System;
using System.IO;
using System.Linq;
using Mono.Cecil;

// Writes a copy of an assembly with every type, method and field public, for compiling against.
// The mod can then use the game's private members like any others and the compiler checks them.
// (At runtime Mono skips access checks for assemblies built with AllowUnsafeBlocks.)
//
// Usage: Publicizer <output folder> <assembly.dll>...
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("Usage: Publicizer <output folder> <assembly.dll>..."); return 2; }
        Directory.CreateDirectory(args[0]);
        foreach (var path in args.Skip(1))
        {
            string output = Path.Combine(args[0], Path.GetFileName(path));
            if (File.Exists(output) && File.GetLastWriteTimeUtc(output) > File.GetLastWriteTimeUtc(path)
                && File.ReadAllText(output + ".source") == Stamp(path)) continue;

            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetDirectoryName(path));
            using var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = resolver });
            foreach (var type in assembly.MainModule.GetTypes()) Open(type);
            assembly.Write(output);
            File.WriteAllText(output + ".source", Stamp(path));
            Console.WriteLine($"Publicized {Path.GetFileName(path)}");
        }
        return 0;
    }

    private static string Stamp(string path) => $"{path}|{new FileInfo(path).Length}|{File.GetLastWriteTimeUtc(path):o}";

    private static void Open(TypeDefinition type)
    {
        if (type.IsNested) type.IsNestedPublic = true; else type.IsPublic = true;
        foreach (var method in type.Methods) method.IsPublic = true;
        // A field-like event keeps its private field under the event's own name; opening both is ambiguous.
        var events = type.Events.Select(e => e.Name).ToHashSet();
        foreach (var field in type.Fields)
            if (!events.Contains(field.Name)) field.IsPublic = true;
    }
}
