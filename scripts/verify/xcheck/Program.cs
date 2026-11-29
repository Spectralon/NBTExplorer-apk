// Кросс-чек wire-формата NBT: портированная Substrate (net8.0) против легаси-бинаря (net2.0).
// Обе реализации грузятся в изолированных AssemblyLoadContext; взаимодействие только через
// байты NBT и рефлексию (типы разных сборок несовместимы).
//
// A) canonical tree -> write(new) -> read(legacy) -> write(legacy)  => байты совпадают?
// B) canonical tree -> write(legacy) -> read(new) -> write(new)     => байты совпадают?
// C) фикстура, собранная вручную по спецификации NBT (независимо от обеих реализаций):
//    read(new)+dump, read(legacy)+dump => дампы совпадают и равны ожидаемым значениям.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

class XCheck
{
    class Impl
    {
        public string Label;
        public Assembly Subst;
        public Type TagNode;
        public Type TagTypeEnum;

        public Type T(string name) => Subst.GetType(name, true);

        public object EnumVal(string name) => Enum.Parse(TagTypeEnum, name);

        public object New(string typeName, params object[] args)
        {
            var t = T(typeName);
            var ctor = t.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == args.Length
                && c.GetParameters().Select(p => p.ParameterType).SequenceEqual(args.Select(a => a.GetType())));
            if (ctor == null)
                throw new InvalidOperationException($"ctor {typeName}({string.Join(",", args.Select(a => a.GetType().Name))}) not found in {Label}");
            return ctor.Invoke(args);
        }

        public object NewByTagType(string typeName, Type paramType, object arg)
        {
            var t = T(typeName);
            var ctor = t.GetConstructors().First(c => c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType == paramType);
            return ctor.Invoke(new[] { arg });
        }

        public object MakeList(object elemTagType, object[] items)
        {
            var listType = typeof(List<>).MakeGenericType(TagNode);
            var list = Activator.CreateInstance(listType);
            foreach (var i in items) listType.GetMethod("Add").Invoke(list, new[] { i });
            return New("Substrate.Nbt.TagNodeList", elemTagType, list);
        }

        public object MakeCompound(params object[] namedChildren)
        {
            var c = New("Substrate.Nbt.TagNodeCompound");
            var add = c.GetType().GetMethod("Add", new[] { typeof(string), TagNode });
            for (int i = 0; i < namedChildren.Length; i += 2)
                add.Invoke(c, new[] { (string)namedChildren[i], namedChildren[i + 1] });
            return c;
        }

        public byte[] Write(object rootCompound)
        {
            using var ms = new MemoryStream();
            var tree = Activator.CreateInstance(T("Substrate.Nbt.NbtTree"), new object[] { rootCompound, "xcheck" });
            T("Substrate.Nbt.NbtTree").GetMethod("WriteTo", new[] { typeof(Stream) }).Invoke(tree, new object[] { ms });
            return ms.ToArray();
        }

        public object Read(byte[] data)
        {
            using var ms = new MemoryStream(data);
            var tree = Activator.CreateInstance(T("Substrate.Nbt.NbtTree"));
            T("Substrate.Nbt.NbtTree").GetMethod("ReadFrom", new[] { typeof(Stream) }).Invoke(tree, new object[] { ms });
            return T("Substrate.Nbt.NbtTree").GetProperty("Root").GetValue(tree);
        }

        public string Dump(object tag)
        {
            if (tag == null) return "<null>";
            int tt = (int)tag.GetType().GetMethod("GetTagType").Invoke(tag, null);
            string name = TagTypeName(tt);
            if (tt == 10) // TAG_Compound
            {
                var keys = (ICollection)tag.GetType().GetProperty("Keys").GetValue(tag);
                var indexer = tag.GetType().GetProperty("Item");
                var sb = new List<string>();
                foreach (string k in keys)
                    sb.Add($"  {k} = {Dump(indexer.GetValue(tag, new object[] { k })).Replace("\n", "\n  ")}");
                return "{\n" + string.Join("\n", sb) + "\n}";
            }
            if (tt == 9) // TAG_List
            {
                int count = (int)tag.GetType().GetProperty("Count").GetValue(tag);
                var indexer = tag.GetType().GetProperty("Item");
                var sb = new List<string>();
                for (int i = 0; i < count; i++) sb.Add(Dump(indexer.GetValue(tag, new object[] { i })));
                return "[" + string.Join(", ", sb) + "]";
            }
            var data = tag.GetType().GetProperty("Data").GetValue(tag);
            if (data is Array arr && !(data is string))
                return name + ":" + string.Join(",", arr.Cast<object>());
            return name + ":" + data;
        }

        static string TagTypeName(int t) => t switch
        {
            1 => "Byte", 2 => "Short", 3 => "Int", 4 => "Long", 5 => "Float", 6 => "Double",
            7 => "ByteArray", 8 => "String", 9 => "List", 10 => "Compound",
            11 => "IntArray", 12 => "ShortArray", 13 => "LongArray", _ => "TT" + t,
        };
    }

    static Impl Load(string label, string path)
    {
        var ctx = new AssemblyLoadContext(label, true);
        var asm = ctx.LoadFromAssemblyPath(Path.GetFullPath(path));
        return new Impl
        {
            Label = label,
            Subst = asm,
            TagNode = asm.GetType("Substrate.Nbt.TagNode", true),
            TagTypeEnum = asm.GetType("Substrate.Nbt.TagType", true),
        };
    }

    static object Canonical(Impl i)
    {
        return i.MakeCompound(
            "b", i.New("Substrate.Nbt.TagNodeByte", (byte)253),
            "s", i.New("Substrate.Nbt.TagNodeShort", (short)-300),
            "i", i.New("Substrate.Nbt.TagNodeInt", -70000),
            "l", i.New("Substrate.Nbt.TagNodeLong", -9223372036854775000L),
            "f", i.New("Substrate.Nbt.TagNodeFloat", 3.5f),
            "d", i.New("Substrate.Nbt.TagNodeDouble", -2.125),
            "str", i.NewByTagType("Substrate.Nbt.TagNodeString", typeof(string), "привет NBT"),
            "ba", i.NewByTagType("Substrate.Nbt.TagNodeByteArray", typeof(byte[]), new byte[] { 1, 2, 250 }),
            "ia", i.NewByTagType("Substrate.Nbt.TagNodeIntArray", typeof(int[]), new[] { 10, -11, 12 }),
            "sa", i.NewByTagType("Substrate.Nbt.TagNodeShortArray", typeof(short[]), new short[] { 20, -21 }),
            "la", i.NewByTagType("Substrate.Nbt.TagNodeLongArray", typeof(long[]), new long[] { 30, -31 }),
            "lst", i.MakeList(i.EnumVal("TAG_INT"), new[] { i.New("Substrate.Nbt.TagNodeInt", 7), i.New("Substrate.Nbt.TagNodeInt", 8) }),
            "nested", i.MakeCompound("inner", i.New("Substrate.Nbt.TagNodeByte", (byte)42),
                                     "deep", i.MakeCompound("x", i.New("Substrate.Nbt.TagNodeString", "y")))
        );
    }

    // фикстура по спецификации NBT (big-endian), собрана вручную независимо от обеих реализаций
    static byte[] SpecBytes()
    {
        var ms = new MemoryStream();
        void W(params byte[] b) => ms.Write(b);
        byte[] Nm(string n)
        {
            var p = System.Text.Encoding.UTF8.GetBytes(n);
            return new byte[] { (byte)(p.Length >> 8), (byte)p.Length }.Concat(p).ToArray();
        }
        W(0x0A); W(Nm("xcheck"));                                     // TAG_Compound "xcheck"
        W(0x01); W(Nm("b")); W(0x02);                                  // TAG_Byte 2
        W(0x03); W(Nm("i")); W(0x00, 0x01, 0x02, 0x03);                // TAG_Int 66051
        W(0x08); W(Nm("str")); W(Nm("hi"));                            // TAG_String "hi"
        W(0x07); W(Nm("ba")); W(0x00, 0x00, 0x00, 0x03); W(0x01, 0x02, 0x03); // TAG_ByteArray
        W(0x0B); W(Nm("ia")); W(0x00, 0x00, 0x00, 0x02); W(0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x01, 0x00); // TAG_IntArray [-1,256]
        W(0x09); W(Nm("lst")); W(0x0A); W(0x00, 0x00, 0x00, 0x01);     // TAG_List<TAG_Compound> count 1
        W(0x02); W(Nm("sh")); W(0x12, 0x34);                           //   {sh: 4660}
        W(0x00);                                                         // end compound
        W(0x00);                                                         // end root
        return ms.ToArray();
    }

    static int Main()
    {
        var nw = Load("new", @"Substrate\bin\Debug\net8.0\Substrate.dll");
        var lg = Load("legacy", @"References\Substrate.dll");

        int fail = 0;

        // A/B: байтовое совпадение round-trip между реализациями
        var bytesNew = nw.Write(Canonical(nw));
        var bytesViaLegacy = lg.Write(lg.Read(bytesNew));
        Console.WriteLine($"A) write(new)  = {bytesNew.Length} B; read->write(legacy) = {bytesViaLegacy.Length} B; identical = {bytesNew.SequenceEqual(bytesViaLegacy)}");
        if (!bytesNew.SequenceEqual(bytesViaLegacy)) fail++;

        var bytesLegacy = lg.Write(Canonical(lg));
        var bytesViaNew = nw.Write(nw.Read(bytesLegacy));
        Console.WriteLine($"B) write(legacy) = {bytesLegacy.Length} B; read->write(new) = {bytesViaNew.Length} B; identical = {bytesLegacy.SequenceEqual(bytesViaNew)}");
        if (!bytesLegacy.SequenceEqual(bytesViaNew)) fail++;
        Console.WriteLine($"   cross: bytes(new canonical) == bytes(legacy canonical) = {bytesNew.SequenceEqual(bytesLegacy)}");
        if (!bytesNew.SequenceEqual(bytesLegacy)) fail++;

        // C: независимая фикстура по спецификации
        var spec = SpecBytes();
        var dumpNew = nw.Dump(nw.Read(spec));
        var dumpLegacy = lg.Dump(lg.Read(spec));
        Console.WriteLine($"C) spec fixture {spec.Length} B; dumps identical = {dumpNew == dumpLegacy}");
        Console.WriteLine(dumpNew.Replace("\n", "\n   "));
        if (dumpNew != dumpLegacy) fail++;

        string expect = "{\n  b = Byte:2\n  i = Int:66051\n  str = String:hi\n  ba = ByteArray:1,2,3\n  ia = IntArray:-1,256\n  lst = [{\n  sh = Short:4660\n}]\n}";
        string norm(string s) => new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        Console.WriteLine($"   expected fixture values match = {norm(dumpNew) == norm(expect)}");
        if (norm(dumpNew) != norm(expect)) fail++;

        Console.WriteLine(fail == 0 ? "RESULT: OK — портированная Substrate байтово совместима с легаси-бинарём и со спецификацией NBT"
                                   : $"RESULT: FAIL ({fail})");
        return fail == 0 ? 0 : 1;
    }
}
