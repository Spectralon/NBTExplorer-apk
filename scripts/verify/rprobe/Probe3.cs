using System;
using System.IO;
using System.Linq;
using Substrate.Nbt;
using NBTExplorer.Model;

class Probe3
{
    static int Be32(byte[] b, int off) => (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];

    static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] all = new byte[fs.Length];
        fs.Read(all, 0, all.Length);
        return all;
    }

    static void Main()
    {
        string dir = @".tmp\cubic-work";
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "r2.0.0.0.mca");
        if (File.Exists(path)) File.Delete(path);

        Console.WriteLine("SupportedNamePattern r2.0.0.0.mca=" + CubicRegionDataNode.SupportedNamePattern("r2.0.0.0.mca")
            + " r2.0.0.mca=" + CubicRegionDataNode.SupportedNamePattern("r2.0.0.mca")
            + " r2.-1.0.-3.mca=" + CubicRegionDataNode.SupportedNamePattern("r2.-1.0.-3.mca"));

        using (var rf = new CubicRegionFile(path))
        {
            var key = rf.parseCoordinatesFromName();
            Console.WriteLine("ctor created size=" + new FileInfo(path).Length + " coords x=" + key.X + " z=" + key.Z);

            var root = new TagNodeCompound();
            root.Add("probe", new TagNodeInt(1234));
            root.Add("name", new TagNodeString("cubic"));
            var tree = new NbtTree(root, "");

            using (var s = rf.GetChunkDataOutputStream(0, 0))
                tree.WriteTo(s);
            using (var s = rf.GetChunkDataOutputStream(1, 1))
                tree.WriteTo(s);

            Console.WriteLine("after write size=" + new FileInfo(path).Length + " sizeDelta=" + rf.GetSizeDelta());
            Console.WriteLine("mem: HasChunk(0,0)=" + rf.HasChunk(0, 0) + " HasChunk(1,1)=" + rf.HasChunk(1, 1)
                + " HasChunk(0,2)=" + rf.HasChunk(0, 2) + " HasChunk(1,3)=" + rf.HasChunk(1, 3));
            int ts00 = rf.GetTimestamp(0, 0);
            Console.WriteLine("mem ts(0,0)=" + ts00);

            byte[] all = ReadShared(path);
            Console.WriteLine("hdr off[0]=" + Be32(all, 0) + " sector=" + (Be32(all, 0) >> 8) + " nsect=" + (Be32(all, 0) & 0xFF));
            Console.WriteLine("hdr off[33]=" + Be32(all, 33 * 4) + " sector=" + (Be32(all, 33 * 4) >> 8) + " nsect=" + (Be32(all, 33 * 4) & 0xFF));
            Console.WriteLine("hdr off[64]=" + Be32(all, 64 * 4) + " (=ts of chunk0,0 stomp)");
            Console.WriteLine("hdr off[97]=" + Be32(all, 97 * 4));
            Console.WriteLine("chunk0 hdr: len=" + Be32(all, 512) + " ver=" + all[516] + " zlib=" + all[517].ToString("x2") + "," + all[518].ToString("x2"));
            Console.WriteLine("chunk1 hdr: len=" + Be32(all, 768) + " ver=" + all[772]);
            Console.WriteLine("tstable@4096 first=" + Be32(all, 4096) + " second=" + Be32(all, 4100));
        }

        Console.WriteLine("--- header after close ---");
        byte[] after = ReadShared(path);
        Console.WriteLine("size=" + after.Length);
        for (int i = 0; i < 1024; i++)
        {
            int v = Be32(after, i * 4);
            if (v != 0)
                Console.WriteLine($"  off[{i}]={v} sector={v >> 8} nsect={v & 0xFF} guard={(v != 0 && (v >> 8) + (v & 0xFF) <= after.Length / 256)}");
        }
        Console.WriteLine("tstable@4096: " + Be32(after, 4096) + ", " + Be32(after, 4100));

        Console.WriteLine("--- reload ---");
        try
        {
            using (var rf2 = new CubicRegionFile(path))
            {
                Console.WriteLine("reload: HasChunk(0,0)=" + rf2.HasChunk(0, 0) + " (1,1)=" + rf2.HasChunk(1, 1)
                    + " (0,2)=" + rf2.HasChunk(0, 2) + " (1,3)=" + rf2.HasChunk(1, 3));
                Console.WriteLine("reload ts(0,0)=" + rf2.GetTimestamp(0, 0) + " ts(0,2)=" + rf2.GetTimestamp(0, 2));
                var s = rf2.GetChunkDataInputStream(0, 0);
                var t = new NbtTree();
                t.ReadFrom(s);
                Console.WriteLine("reload chunk00 probe=" + t.Root["probe"].ToTagInt().Data + " name='" + t.Root["name"].ToTagString().Data + "'");
                Console.WriteLine("reload stream(0,2) null=" + (rf2.GetChunkDataInputStream(0, 2) == null));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("RELOAD THROWS: " + ex.GetType().Name + ": " + ex.Message);
        }

        Console.WriteLine("--- via CubicRegionDataNode ---");
        try
        {
            var node = CubicRegionDataNode.TryCreateFrom(path);
            node.Expand();
            Console.WriteLine("node children=" + node.Nodes.Count + string.Join(",", node.Nodes.Cast<RegionChunkDataNode>().Select(n => n.X + "," + n.Z)));
            foreach (var n in node.Nodes.Cast<RegionChunkDataNode>())
            {
                n.Expand();
                Console.WriteLine($"  chunk {n.X},{n.Z}: childnodes={n.Nodes.Count} display='{n.NodeDisplay}'");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("NODE EXPAND THROWS: " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}
