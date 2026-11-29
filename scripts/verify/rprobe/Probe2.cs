using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Substrate.Core;
using Substrate.Nbt;

class RProbe2
{
    static void Main(string[] args)
    {
        string src = @"Tests\Fixtures\Substrate.Tests\1_7_10-survival\region\r.0.0.mca";
        string work = @".tmp\rprobe-work\region";
        Directory.CreateDirectory(work);
        string path = Path.Combine(work, "r.0.0.mca");
        File.Copy(src, path, true);

        // --- dump chunk internals 0,3 ---
        using (var rf = new RegionFile(path))
        {
            var s = rf.GetChunkDataInputStream(0, 3);
            var tree = new NbtTree();
            tree.ReadFrom(s);
            var lvl = tree.Root["Level"].ToTagCompound();
            Console.WriteLine("0,3 xPos=" + lvl["xPos"].ToTagInt().Data + " zPos=" + lvl["zPos"].ToTagInt().Data);
            foreach (var kv in lvl.OrderBy(k => k.Key, StringComparer.Ordinal))
                Console.WriteLine("  0,3 " + kv.Key + " type=" + kv.Value.GetTagType()
                    + (kv.Value.GetTagType() == TagType.TAG_BYTE_ARRAY ? " len=" + kv.Value.ToTagByteArray().Length : "")
                    + (kv.Value.GetTagType() == TagType.TAG_INT_ARRAY ? " len=" + kv.Value.ToTagIntArray().Length : "")
                    + (kv.Value.GetTagType() == TagType.TAG_LIST ? " list<" + ((TagNodeList)kv.Value).ValueType + "> n=" + ((TagNodeList)kv.Value).Count : "")
                    + (kv.Value.GetTagType() == TagType.TAG_STRING ? " val=" + kv.Value.ToTagString().Data : "")
                    + (kv.Value.GetTagType() == TagType.TAG_LONG ? " val=" + kv.Value.ToTagLong().Data : "")
                    + (kv.Value.GetTagType() == TagType.TAG_BYTE ? " val=" + kv.Value.ToTagByte().Data : ""));
            var secs = lvl["Sections"].ToTagList();
            var sec0 = secs[0].ToTagCompound();
            Console.WriteLine("sec0 keys: " + string.Join(",", sec0.Keys.OrderBy(k => k, StringComparer.Ordinal)));
            foreach (var kv in sec0)
                Console.WriteLine("  sec0 " + kv.Key + " type=" + kv.Value.GetTagType()
                    + (kv.Value.GetTagType() == TagType.TAG_BYTE_ARRAY ? " len=" + kv.Value.ToTagByteArray().Length : "")
                    + (kv.Value.GetTagType() == TagType.TAG_SHORT_ARRAY ? " len=" + kv.Value.ToTagShortArray().Length : "")
                    + (kv.Value.GetTagType() == TagType.TAG_INT_ARRAY ? " len=" + kv.Value.ToTagIntArray().Length : "")
                    + (kv.Value.GetTagType() == TagType.TAG_LIST ? " list<" + ((TagNodeList)kv.Value).ValueType + "> n=" + ((TagNodeList)kv.Value).Count : "")
                    + (kv.Value.GetTagType() == TagType.TAG_BYTE ? " val=" + kv.Value.ToTagByte().Data : ""));
            if (sec0.ContainsKey("Y")) Console.WriteLine("sec0 Y=" + sec0["Y"].ToTagByte().Data);
            Console.WriteLine("0,3 HasChunk=" + rf.HasChunk(0, 3) + " ts=" + rf.GetTimestamp(0, 3));
            Console.WriteLine("sizeDelta(before delete)=" + rf.GetSizeDelta());
            Console.WriteLine("size before delete=" + new FileInfo(path).Length);
            rf.DeleteChunk(0, 3);
            Console.WriteLine("0,3 after delete HasChunk=" + rf.HasChunk(0, 3) + " ts=" + rf.GetTimestamp(0, 3));
            Console.WriteLine("sizeDelta(after delete)=" + rf.GetSizeDelta());
            Console.WriteLine("stream after delete null? " + (rf.GetChunkDataInputStream(0, 3) == null));
        }
        Console.WriteLine("size on disk after close=" + new FileInfo(path).Length);

        // --- reopen, verify parse of all remaining ---
        using (var rf = new RegionFile(path))
        {
            int n = 0, ok = 0;
            for (int x = 0; x < 32; x++)
                for (int z = 0; z < 32; z++)
                    if (rf.HasChunk(x, z))
                    {
                        n++;
                        var st = rf.GetChunkDataInputStream(x, z);
                        var t = new NbtTree();
                        t.ReadFrom(st);
                        if (t.Root != null && t.Root.ContainsKey("Level")) ok++;
                    }
            Console.WriteLine("after reload: chunks=" + n + " parse-ok=" + ok + " HasChunk(0,3)=" + rf.HasChunk(0, 3) + " size=" + new FileInfo(path).Length);
            Console.WriteLine("ts(0,3) after reload=" + rf.GetTimestamp(0, 3));
            Console.WriteLine("ts(0,4) after reload=" + rf.GetTimestamp(0, 4));
        }

        // --- rewrite a chunk via model-like stream (deflate), check size delta ---
        using (var rf = new RegionFile(path))
        {
            var st = rf.GetChunkDataInputStream(0, 4);
            var t = new NbtTree();
            t.ReadFrom(st);
            t.Root["Level"].ToTagCompound()["xPos"] = new TagNodeInt(4242);
            using (var os = rf.GetChunkDataOutputStream(0, 4))
                t.WriteTo(os);
            Console.WriteLine("sizeDelta after rewrite chunk=" + rf.GetSizeDelta());
            Console.WriteLine("size after rewrite=" + new FileInfo(path).Length);
            var st2 = rf.GetChunkDataInputStream(0, 4);
            var t2 = new NbtTree();
            t2.ReadFrom(st2);
            Console.WriteLine("rewrite roundtrip xPos=" + t2.Root["Level"].ToTagCompound()["xPos"].ToTagInt().Data + " ts(0,4)=" + rf.GetTimestamp(0, 4));
        }
    }
}
