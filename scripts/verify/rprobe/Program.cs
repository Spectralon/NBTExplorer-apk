using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Substrate.Core;
using Substrate.Nbt;

class RProbe
{
    static void Main(string[] args)
    {
        string path = args.Length > 0 ? args[0] : @"Tests\Fixtures\Substrate.Tests\1_7_10-survival\region\r.0.0.mca";
        Console.WriteLine("FILE: " + path + " size=" + new FileInfo(path).Length);
        using (var rf = new RegionFile(path))
        {
            var chunks = new List<(int x, int z)>();
            for (int x = 0; x < 32; x++)
                for (int z = 0; z < 32; z++)
                    if (rf.HasChunk(x, z))
                        chunks.Add((x, z));
            Console.WriteLine("HASCHUNK count=" + chunks.Count);
            foreach (var (x, z) in chunks)
                Console.WriteLine($"  chunk {x},{z} ts={rf.GetTimestamp(x, z)}");

            foreach (var (x, z) in chunks.Take(4))
            {
                var s = rf.GetChunkDataInputStream(x, z);
                if (s == null) { Console.WriteLine($"  chunk {x},{z}: stream NULL"); continue; }
                var tree = new NbtTree();
                tree.ReadFrom(s);
                Console.WriteLine($"  chunk {x},{z} name='{tree.Name}' rootEntries={tree.Root.Count}");
                foreach (var kvp in tree.Root)
                    Console.WriteLine($"    key={kvp.Key} type={kvp.Value.GetTagType()}");
                if (tree.Root.ContainsKey("Level"))
                {
                    var lvl = tree.Root["Level"].ToTagCompound();
                    var keys = lvl.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                    Console.WriteLine("    Level keys(" + keys.Count + "): " + string.Join(",", keys));
                    foreach (string kk in new[] { "Sections", "Entities", "TileEntities", "Tiles", "PendingTicks", "DataVersion" })
                        if (lvl.ContainsKey(kk))
                        {
                            var v = lvl[kk];
                            string extra = v.GetTagType() == TagType.TAG_LIST ? $" (list<{((TagNodeList)v).ValueType}> n={((TagNodeList)v).Count})" : "";
                            Console.WriteLine($"    Level/{kk}: {v.GetTagType()}{extra}");
                        }
                }
                if (tree.Root.ContainsKey("DataVersion"))
                    Console.WriteLine("    ROOT DataVersion: " + tree.Root["DataVersion"].ToTagInt().Data);
            }
        }
    }
}
