using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Substrate.Core;
using Substrate.Nbt;

// Дифференциальная сверка с легаси-бинарём References\Substrate.dll (net2.0, 1.3.11.0) как
// эталоном ИСПОЛНЕНИЯ: порт (vendored Substrate net8.0) и легаси читают один и тот же реальный
// Minecraft-файл, после чего сравниваются (а) канонический дамп дерева тегов и (б) побайтово
// каноническая повторная сериализация того же дерева. Ожидаемое число расхождений — 0.

namespace NBTExplorer.Tests
{
    public class DifferentialLegacyTests
    {
        private const long LegacySize = 353792;
        private const string LegacySha256 = "BD27F3309530A1937B068E6B9F1B5663BF5E28E4619EF25724A3290EB491E765";
        private const int CorpusFiles = 20;

        private static readonly string[] Versions = { "1_6_4-survival", "1_7_10-survival", "1_8_3-survival", "1_8_7-survival" };
        private static readonly int[] CorpusPerVersion = { 5, 5, 7, 3 };

        [Test("легаси-бинарь присутствует, цел и грузится как эталон исполнения (353 792 B, sha256 BD27F330…, 1.3.11.0)")]
        public void LegacyBinaryIsIntactAndLoadable ()
        {
            Assert.True(File.Exists(TestEnv.LegacyDll), "путь к легаси-бинарю: " + TestEnv.LegacyDll);
            Assert.AreEqual(LegacySize, new FileInfo(TestEnv.LegacyDll).Length, "размер References\\Substrate.dll");
            Assert.AreEqual(LegacySha256, TestEnv.Sha256(TestEnv.LegacyDll), "sha256 References\\Substrate.dll");

            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                AssemblyName name = legacy.Assembly.GetName();
                Assert.AreEqual("Substrate", name.Name, "имя легаси-сборки");
                Assert.AreEqual(new Version(1, 3, 11, 0), name.Version, "версия легаси-сборки");
                Assert.NotNull(legacy.Assembly.GetType("Substrate.Nbt.NbtTree"), "Substrate.Nbt.NbtTree в легаси");
                Assert.NotNull(legacy.Assembly.GetType("Substrate.Nbt.TagNodeShortArray"), "нестандартный TagNodeShortArray в легаси");
                Assert.NotNull(legacy.Assembly.GetType("Substrate.Core.RegionFile"), "Substrate.Core.RegionFile в легаси");
                Assert.NotNull(legacy.Assembly.GetType("Substrate.Core.NBTFile"), "Substrate.Core.NBTFile в легаси");
            }
        }

        [Test("порт и легаси живут в разных AssemblyLoadContext: одинаковое имя сборки Substrate, разные версии и Type")]
        public void PortAndLegacyAreIsolatedInTwoAlcs ()
        {
            Assembly port = typeof(NbtTree).Assembly;
            AssemblyLoadContext portAlc = AssemblyLoadContext.GetLoadContext(port);
            Assert.True(ReferenceEquals(portAlc, AssemblyLoadContext.Default), "порт (ProjectReference) грузится в default ALC");
            Assert.AreEqual(new Version(1, 3, 9, 0), port.GetName().Version, "версия vendored-порта Substrate (Substrate/legacy/AssemblyInfo.cs)");

            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                Assembly l = legacy.Assembly;
                AssemblyLoadContext lAlc = AssemblyLoadContext.GetLoadContext(l);
                Assert.NotNull(lAlc, "у легаси-сборки есть свой ALC");
                Assert.AreEqual("substrate-legacy", lAlc.Name, "имя ALC легаси");
                Assert.False(ReferenceEquals(lAlc, portAlc), "легаси и порт не должны сидеть в одном ALC (иначе LoadFromAssemblyPath вернул бы уже загруженную сборку)");
                Assert.AreEqual("Substrate", l.GetName().Name, "совпадающее имя сборки — тот же identity, другая версия");
                Assert.AreEqual(LegacySize, new FileInfo(l.Location).Length, "грузится именно легаси-бинарь, а не vendored Substrate.dll из выходного каталога");
                Assert.False(typeof(NbtTree) == l.GetType("Substrate.Nbt.NbtTree"), "Type порта и Type легаси — разные объекты");
            }
        }

        [Test("корпус = ровно 20 NBT-фикстур; каждая открывается и портом, и легаси (GZip→None, как в модели)")]
        public void EveryCorpusFileParsesOnBothSides ()
        {
            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                List<string> corpus = TestEnv.NbtCorpus();
                Assert.AreEqual(CorpusFiles, corpus.Count, "размер корпуса NBT-фикстур");
                Assert.AreEqual(CorpusPerVersion.Sum(), Versions.Sum(v => TestEnv.CorpusIn(v).Count), "сумма корпусов по каталогам версий");

                List<string> problems = new List<string>();
                foreach (string rel in corpus) {
                    string path = TestEnv.FixturePath(rel);
                    string comp;
                    NbtTree port = ReadPort(path, out comp);
                    if (port == null) {
                        problems.Add(rel + " — порт не открыл ни GZip, ни None");
                        continue;
                    }
                    object ltree;
                    string lname;
                    if (!legacy.TryReadTree(path, comp, out ltree, out lname))
                        problems.Add(rel + " — легаси не открыл (" + comp + ")");
                }
                Assert.AreEqual("", string.Join(" | ", problems), "ошибки открытия корпуса");
            }
        }

        [Test("1_6_4-survival: канонические дампы 5 файлов идентичны порту и легаси")]
        public void CanonicalDumpIdentical_1_6_4 ()
        {
            CompareDumps("1_6_4-survival", 5);
        }

        [Test("1_7_10-survival: канонические дампы 5 файлов идентичны порту и легаси")]
        public void CanonicalDumpIdentical_1_7_10 ()
        {
            CompareDumps("1_7_10-survival", 5);
        }

        [Test("1_8_3-survival: канонические дампы 7 файлов идентичны порту и легаси")]
        public void CanonicalDumpIdentical_1_8_3 ()
        {
            CompareDumps("1_8_3-survival", 7);
        }

        [Test("1_8_7-survival: канонические дампы 3 файлов идентичны порту и легаси")]
        public void CanonicalDumpIdentical_1_8_7 ()
        {
            CompareDumps("1_8_7-survival", 3);
        }

        [Test("1_6_4-survival: повторная wire-сериализация байт-в-байт совпадает (5 файлов)")]
        public void WireBytesIdentical_1_6_4 ()
        {
            CompareWire("1_6_4-survival", 5);
        }

        [Test("1_7_10-survival: повторная wire-сериализация байт-в-байт совпадает (5 файлов)")]
        public void WireBytesIdentical_1_7_10 ()
        {
            CompareWire("1_7_10-survival", 5);
        }

        [Test("1_8_3-survival: повторная wire-сериализация байт-в-байт совпадает (7 файлов)")]
        public void WireBytesIdentical_1_8_3 ()
        {
            CompareWire("1_8_3-survival", 7);
        }

        [Test("1_8_7-survival: повторная wire-сериализация байт-в-байт совпадает (3 файла)")]
        public void WireBytesIdentical_1_8_7 ()
        {
            CompareWire("1_8_7-survival", 3);
        }

        [Test("имена корневых compound-тегов и число тегов в корне совпадают у порта и легаси на всём корпусе")]
        public void RootNamesAndRootCountsMatch ()
        {
            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                List<string> problems = new List<string>();
                int total = 0;
                foreach (string rel in TestEnv.NbtCorpus()) {
                    string path = TestEnv.FixturePath(rel);
                    string comp;
                    NbtTree port = ReadPort(path, out comp);
                    Assert.NotNull(port, "порт не открыл " + rel);
                    object ltree;
                    string lname;
                    Assert.True(legacy.TryReadTree(path, comp, out ltree, out lname), "легаси не открыл " + rel + " (" + comp + ")");

                    int portCount = port.Root.Count;
                    int legacyCount = (int)legacy.Assembly.GetType("Substrate.Nbt.TagNodeCompound")
                        .GetProperty("Count").GetValue(legacy.RootOf(ltree), null);
                    if (portCount != legacyCount)
                        problems.Add(rel + " — число тегов в корне: порт " + portCount + ", легаси " + legacyCount);
                    if (!string.Equals(port.Name ?? "", lname ?? "", StringComparison.Ordinal))
                        problems.Add(rel + " — имя корневого compound: порт <" + port.Name + ">, легаси <" + lname + ">");
                    total++;
                }
                Assert.AreEqual(CorpusFiles, total, "число проверенных файлов");
                Assert.AreEqual("", string.Join(" | ", problems), "расхождения имён/корней");
            }
        }

        // ---------- сравнение ----------

        private static void CompareDumps (string version, int expectedFiles)
        {
            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                List<string> files = TestEnv.CorpusIn(version);
                Assert.AreEqual(expectedFiles, files.Count, "файлов в каталоге " + version);

                List<string> problems = new List<string>();
                long dumpChars = 0;
                foreach (string rel in files) {
                    string path = TestEnv.FixturePath(rel);
                    string comp;
                    NbtTree port = ReadPort(path, out comp);
                    Assert.NotNull(port, "порт не открыл " + rel);
                    object ltree;
                    string lname;
                    Assert.True(legacy.TryReadTree(path, comp, out ltree, out lname), "легаси не открыл " + rel + " (" + comp + ")");

                    string a = Canon.Dump(port.Root);
                    string b = legacy.Dump(legacy.RootOf(ltree));
                    dumpChars += a.Length;
                    if (a != b)
                        problems.Add(rel + " — дампы различаются (" + FirstDifference(a, b) + ")");
                }
                Assert.AreEqual("", string.Join(" | ", problems), version + ": сверка канонических дампов порта и легаси");
                Console.WriteLine("      DIFF " + version + ": файлов " + files.Count + ", дампы " + dumpChars + " символов, расхождений 0");
                Assert.True(dumpChars > 1000, version + ": суммарный объём сравненных дампов, символов = " + dumpChars);
            }
        }

        private static void CompareWire (string version, int expectedFiles)
        {
            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                List<string> files = TestEnv.CorpusIn(version);
                Assert.AreEqual(expectedFiles, files.Count, "файлов в каталоге " + version);

                List<string> problems = new List<string>();
                long wireBytes = 0;
                foreach (string rel in files) {
                    string path = TestEnv.FixturePath(rel);
                    string comp;
                    NbtTree port = ReadPort(path, out comp);
                    Assert.NotNull(port, "порт не открыл " + rel);
                    object ltree;
                    string lname;
                    Assert.True(legacy.TryReadTree(path, comp, out ltree, out lname), "легаси не открыл " + rel + " (" + comp + ")");

                    byte[] a = WritePort(port);
                    byte[] b = legacy.WriteTree(ltree);
                    wireBytes += a.Length;
                    if (a.Length != b.Length)
                        problems.Add(rel + " — длина wire-потока: порт " + a.Length + " B, легаси " + b.Length + " B");
                    else if (!a.SequenceEqual(b))
                        problems.Add(rel + " — побайтовое расхождение wire-потока на " + FirstByteDifference(a, b) + " байте");
                }
                Assert.AreEqual("", string.Join(" | ", problems), version + ": повторная сериализация NBT-потока порт vs легаси");
                Console.WriteLine("      WIRE " + version + ": файлов " + files.Count + ", wire " + wireBytes + " B, расхождений 0");
                Assert.True(wireBytes > 1000, version + ": суммарно сравнено wire-байт = " + wireBytes);
            }
        }

        /// <summary>Чтение порта так же, как это делает NbtFileDataNode.TryCreateFrom: GZip, затем None.</summary>
        private static NbtTree ReadPort (string path, out string compression)
        {
            foreach (CompressionType type in new[] { CompressionType.GZip, CompressionType.None }) {
                try {
                    NBTFile file = new NBTFile(path);
                    NbtTree tree = new NbtTree();
                    tree.ReadFrom(file.GetDataInputStream(type));
                    if (tree.Root != null) {
                        compression = type.ToString();
                        return tree;
                    }
                } catch {
                    // следующая попытка — как в модели
                }
            }
            compression = null;
            return null;
        }

        private static byte[] WritePort (NbtTree tree)
        {
            using (MemoryStream ms = new MemoryStream()) {
                tree.WriteTo(ms);
                return ms.ToArray();
            }
        }

        private static string FirstDifference (string a, string b)
        {
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
                if (a[i] != b[i])
                    return "позиция " + i + ": порт <" + Window(a, i) + "> легаси <" + Window(b, i) + ">";
            return "общий префикс совпадает, длины " + a.Length + " vs " + b.Length + " (окно у конца: <" + Window(a.Substring(Math.Max(0, n - 40)), 0) + ">)";
        }

        private static string FirstByteDifference (byte[] a, byte[] b)
        {
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
                if (a[i] != b[i])
                    return i + " (порт " + a[i].ToString("x2") + ", легаси " + b[i].ToString("x2") + ")";
            return "первый differing-байт не найден, длины " + a.Length + " vs " + b.Length;
        }

        private static string Window (string s, int i)
        {
            int from = Math.Max(0, i - 20);
            int to = Math.Min(s.Length, i + 40);
            return s.Substring(from, to - from);
        }
    }
}
