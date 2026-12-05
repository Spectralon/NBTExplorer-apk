// .tmp/apidiff — сверка публичного API новой (vendored, net8.0) Substrate с легаси-бинарём References\Substrate.dll.
// Только метаданные (PEReader), выполнение кода нет. Аргументы: <legacy.dll> <modern.dll> [фильтр по namespace/type]
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

class ApiDiff
{
    static HashSet<string> Read(string path)
    {
        var set = new HashSet<string>();
        using var fs = File.OpenRead(path);
        using var pe = new PEReader(fs);
        var md = pe.GetMetadataReader();

        foreach (var th in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(th);
            var ns = md.GetString(td.Namespace);
            var name = md.GetString(td.Name);
            var attrs = td.Attributes;

            var vis = attrs & TypeAttributes.VisibilityMask;
            if (vis != TypeAttributes.Public)
                continue;
            if (vis == TypeAttributes.NestedPrivate || vis == TypeAttributes.NestedAssembly)
                continue;

            var full = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            set.Add("T " + full);

            foreach (var mh in td.GetMethods())
            {
                var m = md.GetMethodDefinition(mh);
                var acc = m.Attributes & MethodAttributes.MemberAccessMask;
                if (acc != MethodAttributes.Public && acc != MethodAttributes.Family)
                    continue;
                var mname = md.GetString(m.Name);
                if (mname == ".cctor")
                    continue;
                if (mname.StartsWith("get_") || mname.StartsWith("set_") || mname.StartsWith("add_") || mname.StartsWith("remove_"))
                    continue;
                var pc = Math.Max(0, m.GetParameters().Count() - 1); // первый handle — return-параметр
                set.Add("M " + full + "::" + mname + "/" + pc);
            }

            foreach (var fh in td.GetFields())
            {
                var f = md.GetFieldDefinition(fh);
                var acc = f.Attributes & FieldAttributes.FieldAccessMask;
                if (acc != FieldAttributes.Public && acc != FieldAttributes.Family)
                    continue;
                set.Add("F " + full + "::" + md.GetString(f.Name));
            }

            foreach (var ph in td.GetProperties())
            {
                var p = md.GetPropertyDefinition(ph);
                set.Add("P " + full + "::" + md.GetString(p.Name));
            }
        }
        return set;
    }

    static void Main(string[] args)
    {
        var legacy = Read(args[0]);
        var modern = Read(args[1]);
        string filter = args.Length > 2 ? args[2] : "";

        Func<string, bool> want = s => string.IsNullOrEmpty(filter) || s.Contains(filter, StringComparison.Ordinal);

        var l = legacy.Where(want).ToList();
        var m = modern.Where(want).ToList();

        var missing = l.Where(x => !modern.Contains(x)).OrderBy(x => x).ToList();
        var added = m.Where(x => !legacy.Contains(x)).OrderBy(x => x).ToList();

        Console.WriteLine($"legacy entries={l.Count} modern entries={m.Count} filter='{filter}'");
        Console.WriteLine($"\n=== ЕСТЬ В ЛЕГАСИ, НЕТ В НОВОЙ ({missing.Count}) ===");
        foreach (var x in missing.Take(500)) Console.WriteLine("  " + x);
        Console.WriteLine($"\n=== ЕСТЬ В НОВОЙ, НЕТ В ЛЕГАСИ ({added.Count}) ===");
        foreach (var x in added.Take(300)) Console.WriteLine("  " + x);
    }
}
