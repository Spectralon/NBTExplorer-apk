using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NBTExplorer.Model;
using NBTModel.Interop;
using Substrate.Core;
using Substrate.ImportExport;
using Substrate.Nbt;

// NBT-файлы без gzip и с нестандартными расширениями: idcounts.dat (несжатый), *.schematic
// (gzip), *.nbt/*.bpt/*.rc (маска имени), а также негативные точки отбора.
// Модель выбирает кодирование по СОДЕРЖИМОМУ: NbtFileDataNode.TryCreateFrom сначала пробует
// CompressionType.GZip, при неудаче — CompressionType.None (NBTModel/Data/Nodes/NbtFileDataNode.cs:28-49);
// выбранное кодирование запоминается и используется в SaveCore. Расширение имени участвует только
// в масках реестра FileTypeRegistry: \.(dat|nbt|schematic|dat_mcr|dat_old|bpt|rc)$ (NbtFileDataNode.cs:19).
// Все входные данные синтезируются в рабочем каталоге; байтовые размеры ВЫЧИСЛЕНЫ ВРУЧНУЮ по
// спецификации NBT (big-endian; имя тега = 2-байтовая длина UTF-8; конец compound'а — TAG_END = 0x00),
// а не подогнаны под вывод кода. Арифметика в константах разобрана построчно, чтобы проверку
// можно было пересчитать независимо.

namespace NBTExplorer.Tests
{
    public class UncompressedAndSchematicTests
    {
        // ---------- арифметика NBT-потока по спецификации ----------
        // idcounts.dat: корневой TAG_Compound (имя пустое) → один TAG_Compound "idcount" с 10
        // TAG_Byte-записями. Запись = 1 (тип) + 2 (длина имени) + имя + 1 (значение).
        //   10 записей = 10*4 + (3+5+5+4+11+4+6+8+8+8 = 62) = 102
        //   "idcount"  = 1 + 2 + 7 + 102 + 1 (TAG_END)       = 113
        //   корень     = 1 + 2 + 0 + 113 + 1 (TAG_END)       = 117
        private const int IdCountsRawBytes = 117;

        // после мутаций: +запись "ZZTestBlock" (1+2+11+1 = 15) − запись "Sand" (1+2+4+1 = 8)
        // + переименование "Gravel"(6)→"GravelRenamed"(13) = +7
        //   117 + 15 − 8 + 7 = 131
        private const int IdCountsMutatedRawBytes = 131;

        // schematic: TAG_Short Width/Length/Height, TAG_String Materials="Alpha",
        // TAG_Byte_Array Blocks/Data по 2048, TAG_List<TAG_Compound> Entities/TileEntities (пустые).
        //   Width 1+2+5+2=10; Length 1+2+6+2=11; Height 1+2+6+2=11; Materials 1+2+9+(2+5)=19;
        //   Blocks 1+2+6+(4+2048)=2061; Data 1+2+4+(4+2048)=2059;
        //   Entities 1+2+8+(1+4)=16; TileEntities 1+2+12+(1+4)=20; сумма записей = 4207
        //   корень = 1 + 2 + 0 + 4207 + 1 = 4211 байт НЕсжатого потока
        private const int SchematicRawBytes = 4211;

        // после мутаций schematic: Height 8→3 (тот же размер); удаление "Data" (−2059);
        // добавление string "ZoneName"="nether" (1+2+8+(2+6) = +19);
        // переименование "Materials"(9)→"MaterialsRenamed"(16) = +7
        //   4211 − 2059 + 19 + 7 = 2178
        private const int SchematicMutatedRawBytes = 2178;

        private static readonly string[] IdCountNames = {
            "Air", "Stone", "Grass", "Dirt", "Cobblestone", "Sand", "Gravel", "Gold Ore", "Iron Ore", "Oak Wood",
        };

        // ordinal-порядок имён idcount (проверяется ChildNames): 'G','o'… — "Gold Ore" < "Grass" < "Gravel"
        private static readonly string[] IdCountNamesSorted = {
            "Air", "Cobblestone", "Dirt", "Gold Ore", "Grass", "Gravel", "Iron Ore", "Oak Wood", "Sand", "Stone",
        };

        private static TagNodeCompound IdCountsTree ()
        {
            TagNodeCompound idcount = new TagNodeCompound();
            for (int i = 0; i < IdCountNames.Length; i++)
                idcount.Add(IdCountNames[i], new TagNodeByte((byte)i));

            TagNodeCompound root = new TagNodeCompound();
            root.Add("idcount", idcount);
            return root;
        }

        private static TagNodeCompound SchematicTree ()
        {
            byte[] blocks = new byte[2048];
            for (int i = 0; i < blocks.Length; i++)
                blocks[i] = (byte)(i % 16);

            TagNodeCompound root = new TagNodeCompound();
            root.Add("Width", new TagNodeShort(16));
            root.Add("Length", new TagNodeShort(16));
            root.Add("Height", new TagNodeShort(8));
            root.Add("Materials", new TagNodeString("Alpha"));
            root.Add("Blocks", new TagNodeByteArray(blocks));
            root.Add("Data", new TagNodeByteArray(new byte[2048]));
            root.Add("Entities", new TagNodeList(TagType.TAG_COMPOUND));
            root.Add("TileEntities", new TagNodeList(TagType.TAG_COMPOUND));
            return root;
        }

        private static string WriteRaw (string owner, string name, TagNodeCompound root)
        {
            string path = TestEnv.WorkPath(owner, name);
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                new NbtTree(root, "").WriteTo(fs);
            return path;
        }

        private static string WriteGzip (string owner, string name, TagNodeCompound root)
        {
            string path = TestEnv.WorkPath(owner, name);
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            using (GZipStream gz = new GZipStream(fs, CompressionMode.Compress))
                new NbtTree(root, "").WriteTo(gz);
            return path;
        }

        private static int RawBytesOf (TagNodeCompound root)
        {
            using (MemoryStream ms = new MemoryStream()) {
                new NbtTree(root, "").WriteTo(ms);
                return (int)ms.Length;
            }
        }

        private static byte[] FirstBytes (string path, int count)
        {
            byte[] buf = new byte[count];
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                if (fs.Read(buf, 0, count) != count)
                    throw new TestFailureException(path + " — не удалось прочитать первые " + count + " байт");
            }
            return buf;
        }

        private static void AssertNotGzip (string path, string what)
        {
            byte[] head = FirstBytes(path, 2);
            Assert.False(head[0] == 0x1F && head[1] == 0x8B,
                what + " — первые байты НЕ должны быть gzip-магией 1F 8B, actual " + head[0].ToString("x2") + " " + head[1].ToString("x2"));
            Assert.AreEqual(0x0A, (int)head[0], what + " — первый байт несжатого NBT = TAG_Compound (0x0A)");
        }

        /// <summary>Добавление тега в корень файла: у NbtFileDataNode нет базового TagDataNode.Container,
        /// но есть собственный CreateNode(TagType) через FormRegistry.CreateNode (как у compound-узла).</summary>
        private static bool AddTagAtFileRoot (DataNode fileNode, TagType type, string name, TagNode tag)
        {
            FormRegistry.CreateNode = data => {
                if (data.RestrictedNames.Contains(name))
                    return false;
                data.TagName = name;
                data.TagNode = tag;
                return true;
            };
            return fileNode.CreateNode(type);
        }

        [Test("маски расширений модели и реестр FileTypeRegistry: dat/nbt/schematic/dat_mcr/dat_old/bpt/rc")]
        public void NameMasksAndRegistry ()
        {
            string[] accepted = {
                "level.dat", "level.dat_old", "level.dat_mcr", "probe.nbt", "build.schematic",
                "map.bpt", "village.rc", "idcounts.dat",
            };
            foreach (string name in accepted)
                Assert.True(NbtFileDataNode.SupportedNamePattern(name), name + " — входит в маску модели");

            string[] rejected = { "plane.mca", "plane.mcr", "session.lock", "idcounts.foo", "level.dat.gz", "LEVEL.DAT", "readme.txt" };
            foreach (string name in rejected)
                Assert.False(NbtFileDataNode.SupportedNamePattern(name), name + " — вне маски (регистр чувствителен, .gz не входит)");

            // region-маски не пересекаются с NBT-маской
            Assert.True(RegionFileDataNode.SupportedNamePattern("r.0.0.mca"), "r.0.0.mca — region");
            Assert.False(NbtFileDataNode.SupportedNamePattern("r.0.0.mca"), "r.0.0.mca — не NBT, несмотря на '.mca'");
            Assert.True(NbtFileDataNode.SupportedNamePattern("level.dat_mcr"), "level.dat_mcr попадает в альтернативу dat_mcr");
            Assert.False(NbtFileDataNode.SupportedNamePattern("x_mcr"), "x_mcr — без точки перед dat_mcr не попадает");

            FileTypeRecord rec = FileTypeRegistry.Lookup(typeof(NbtFileDataNode));
            Assert.NotNull(rec, "реестр регистрирует NbtFileDataNode");
            Assert.True(rec.NamePatternTest(TestEnv.FixturePath("1_8_3-survival/level.dat")), "NamePatternTest из реестра");
            Assert.NotNull(rec.NodeCreate(TestEnv.FixturePath("1_8_3-survival/level.dat")), "NodeCreate из реестра");
            Assert.AreEqual("SupportedNamePattern", rec.NamePatternTest.Method.Name, "делегат NamePatternTest = NbtFileDataNode.SupportedNamePattern");
            Assert.AreEqual("TryCreateFrom", rec.NodeCreate.Method.Name, "делегат NodeCreate = NbtFileDataNode.TryCreateFrom");

            List<string> registered = FileTypeRegistry.RegisteredTypes.Select(kv => kv.Key.Name)
                .OrderBy(n => n, StringComparer.Ordinal).ToList();
            Assert.Sequence(new[] { "CubicRegionDataNode", "NbtFileDataNode", "RegionFileDataNode" }, registered, "состав реестра типов");
        }

        [Test("несжатый idcounts.dat: распознаётся, читается, остаётся несжатым (117 B, 0x0A…0x00)")]
        public void UncompressedIdCountsReadsAsRawNbt ()
        {
            string path = WriteRaw(nameof(UncompressedIdCountsReadsAsRawNbt), "idcounts.dat", IdCountsTree());

            // независимая проверка арифметики: побайтовая длина дерева равна 117
            Assert.AreEqual(IdCountsRawBytes, RawBytesOf(IdCountsTree()), "длина NBT-потока idcounts.dat по спецификации");
            Assert.AreEqual(IdCountsRawBytes, new FileInfo(path).Length, "размер записанного файла");
            AssertNotGzip(path, path);
            byte[] all = File.ReadAllBytes(path);
            Assert.AreEqual(0x00, (int)all[all.Length - 1], "последний байт — TAG_END (0x00); у gzip здесь был бы crc32+isize");
            Assert.False(ModelApi.IsGzipFile(path), "ModelApi.IsGzipFile");

            Assert.True(NbtFileDataNode.SupportedNamePattern(path), "маска имени idcounts.dat");
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(node, "TryCreateFrom(несжатый idcounts.dat) — отбор по содержимому, а не по магическим байтам");

            Assert.AreEqual("idcounts.dat", node.NodeDisplay, "NodeDisplay до Expand");
            node.Expand();
            Assert.AreEqual("idcounts.dat [1 entries]", node.NodeDisplay, "NodeDisplay после Expand");
            Assert.AreEqual(Canon.Dump(IdCountsTree()), ModelApi.RootDump(node), "канонический дамп корня совпадает с исходным деревом");

            Assert.AreEqual("idcount: 10 entries", ModelApi.Display(node, "idcount"), "состав idcount");
            Assert.AreEqual(TagType.TAG_COMPOUND, ModelApi.TagTypeOf(node, "idcount"), "тип idcount");
            Assert.AreEqual(TagType.TAG_BYTE, ModelApi.TagTypeOf(node, "idcount", "Air"), "тип Air");
            Assert.Sequence(IdCountNamesSorted, ModelApi.ChildNames(node, "idcount"), "имена тегов idcount (ordinal-сортировка)");
            Assert.AreEqual("Grass: 2", ModelApi.Display(node, "idcount", "Grass"), "значение Grass");
            Assert.AreEqual("Oak Wood: 9", ModelApi.Display(node, "idcount", "Oak Wood"), "значение Oak Wood (пробел в имени тега)");

            NbtTree direct = new NbtTree();
            direct.ReadFrom(new NBTFile(path).GetDataInputStream(CompressionType.None));
            Assert.AreEqual(Canon.Dump(direct.Root), ModelApi.RootDump(node), "прямое чтение CompressionType.None равно дереву модели");
        }

        [Test("выбор кодирования по содержимому: gzip-попытка падает на raw, raw-попытка не читает gzip")]
        public void CompressionIsDetectedFromContent ()
        {
            TagNodeCompound tree = IdCountsTree();
            string raw = WriteRaw(nameof(CompressionIsDetectedFromContent), "raw.dat", tree);
            string gz = WriteGzip(nameof(CompressionIsDetectedFromContent), "same.dat", tree);

            Exception gzipError = null;
            try {
                NbtTree t = new NbtTree();
                t.ReadFrom(new NBTFile(raw).GetDataInputStream(CompressionType.GZip));
            } catch (Exception ex) {
                gzipError = ex;
            }
            Assert.NotNull(gzipError, "первая попытка TryCreateFrom (GZip) на несжатом файле обязана сорваться в исключение, иначе None-ветка недостижима; " +
                "фактически поток GZip прочитался без ошибки");

            // Вторая попытка (None) на gzip-файле НЕ бросает: ReadRoot видит первый байт 0x1F ≠ TAG_Compound
            // и возвращает null → TryCreateFrom отбраковывает файл по null-корню.
            NbtTree noneOnGzip = new NbtTree();
            noneOnGzip.ReadFrom(new NBTFile(gz).GetDataInputStream(CompressionType.None));
            Assert.IsNull(noneOnGzip.Root, "NbtTree.ReadFrom(CompressionType.None) на gzip-файле даёт Root=null без исключения");

            NbtFileDataNode a = NbtFileDataNode.TryCreateFrom(raw);
            NbtFileDataNode b = NbtFileDataNode.TryCreateFrom(gz);
            Assert.NotNull(a, "TryCreateFrom(raw)");
            Assert.NotNull(b, "TryCreateFrom(gzip)");
            a.Expand();
            b.Expand();
            Assert.AreEqual(ModelApi.RootDump(a), ModelApi.RootDump(b), "одно и то же дерево в gzip и без gzip даёт одинаковый дамп модели");

            Assert.False(ModelApi.IsGzipFile(raw), raw + " — не gzip");
            Assert.True(ModelApi.IsGzipFile(gz), gz + " — gzip");
            Assert.AreEqual(IdCountsRawBytes, ModelApi.Gunzip(gz).Length, "содержимое gzip-файла — тот же raw-поток в 117 B");
            // На таком коротком дереве gzip длиннее несжатого: 10-байтный заголовок + 8-байтный трейлер
            // перевешивают экономию deflate — проверка «gzip всегда короче» была бы ложной.
            Assert.True(new FileInfo(gz).Length > new FileInfo(raw).Length,
                "gzip-обёртка tiny-дерева длиннее raw-файла (" + new FileInfo(gz).Length + " > " + new FileInfo(raw).Length + ")");
        }

        [Test("Save() несжатого файла перезаписывает его остаётся несжатым: байты 0x0A…0x00, длина 131 B")]
        public void UncompressedSaveRewritesFileAndStaysRaw ()
        {
            string path = WriteRaw(nameof(UncompressedSaveRewritesFileAndStaysRaw), "idcounts.dat", IdCountsTree());
            AssertNotGzip(path, path + " до Save()");

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(path);
            node.Expand();
            TagDataNode.Container idcount = (TagDataNode.Container)ModelApi.Find(node, "idcount");
            Assert.AreEqual(10, idcount.TagCount, "TagCount до мутаций");
            Assert.True(ModelApi.EditScalar(ModelApi.Find(node, "idcount", "Grass"), 40), "правка byte Grass 2→40");
            Assert.True(ModelApi.AddTag(idcount, TagType.TAG_BYTE, "ZZTestBlock", new TagNodeByte(42)), "добавление byte ZZTestBlock");
            Assert.True(ModelApi.Delete(ModelApi.Find(node, "idcount", "Sand")), "удаление Sand");
            Assert.True(ModelApi.RenameTo(ModelApi.Find(node, "idcount", "Gravel"), "GravelRenamed"), "rename Gravel→GravelRenamed");
            Assert.True(node.IsModified, "IsModified после мутаций");
            node.Save();
            node.Release();

            byte[] saved = File.ReadAllBytes(path);
            Assert.AreEqual(IdCountsMutatedRawBytes, (long)saved.Length,
                "длина файла после Save() = 117 + 15 − 8 + 7 = 131 (кодирование None сохранено)");
            Assert.AreEqual(IdCountsMutatedRawBytes, RawBytesOf(MutatedIdCountsTree()),
                "та же длина получается независимой сериализацией замутированного дерева");
            AssertNotGzip(path, path + " после Save()");
            Assert.AreEqual(0x00, (int)saved[saved.Length - 1], "файл кончается TAG_END, а не gzip-трейлером");

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(again, "повторное открытие сохранённого несжатого файла");
            again.Expand();
            Assert.Sequence(new[] { "Air", "Cobblestone", "Dirt", "Gold Ore", "Grass", "GravelRenamed", "Iron Ore", "Oak Wood", "Stone", "ZZTestBlock" },
                ModelApi.ChildNames(again, "idcount"), "точный набор тегов idcount после round-trip");
            Assert.AreEqual("Grass: 40", ModelApi.Display(again, "idcount", "Grass"), "правка byte видна в перечитанном файле");
            Assert.AreEqual("ZZTestBlock: 42", ModelApi.Display(again, "idcount", "ZZTestBlock"), "добавленный тег виден в файле");
            Assert.AreEqual("GravelRenamed: 6", ModelApi.Display(again, "idcount", "GravelRenamed"), "переименованный тег сохранил значение");
            Assert.False(ModelApi.HasChild(again, "idcount", "Sand"), "удалённый тег исчез");
            Assert.False(ModelApi.HasChild(again, "idcount", "Gravel"), "старое имя исчезло");
        }

        private static TagNodeCompound MutatedIdCountsTree ()
        {
            TagNodeCompound idcount = new TagNodeCompound();
            foreach (string name in IdCountNames)
                idcount.Add(name, new TagNodeByte((byte)Array.IndexOf(IdCountNames, name)));
            idcount["Grass"] = new TagNodeByte(40);
            idcount.Remove("Sand");
            idcount.Remove("Gravel");
            idcount.Add("GravelRenamed", new TagNodeByte(6));
            idcount.Add("ZZTestBlock", new TagNodeByte(42));

            TagNodeCompound root = new TagNodeCompound();
            root.Add("idcount", idcount);
            return root;
        }

        [Test("gzip-*.schematic читается моделью: Width/Height/Length short, Blocks/Data byte[], raw-поток 4211 B")]
        public void SchematicGzipReadsAndValidatesAgainstSubstrateSchematic ()
        {
            string path = WriteGzip(nameof(SchematicGzipReadsAndValidatesAgainstSubstrateSchematic), "build.schematic", SchematicTree());

            byte[] raw = ModelApi.Gunzip(path);
            Assert.True(ModelApi.IsGzipFile(path), path + " — gzip-магия 1F 8B (schematic Minecraft сжатые)");
            Assert.AreEqual(0x1F, (int)FirstBytes(path, 1)[0], "первый байт gzip");
            Assert.AreEqual(0x8B, (int)FirstBytes(path, 2)[1], "второй байт gzip");
            Assert.AreEqual(SchematicRawBytes, raw.Length, "длина распакованного NBT-потока = 4211 B (посчитана по спецификации)");
            Assert.AreEqual(0x0A, (int)raw[0], "первый байт raw-потока = TAG_Compound");
            Assert.AreEqual(0x00, (int)raw[raw.Length - 1], "последний байт raw-потока = TAG_END");

            // независимая проверка формата: схема Substrate.ImportExport.Schematic требует
            // Width/Length/Height (short), Materials="Alpha", Blocks/Data (массивы), Entities/TileEntities
            Assert.NotNull(Schematic.Import(path), "схема Substrate.ImportExport.Schematic принимает файл");

            Assert.True(NbtFileDataNode.SupportedNamePattern(path), "расширение .schematic входит в маску модели");
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(node, "TryCreateFrom(.schematic)");
            node.Expand();
            Assert.AreEqual(Canon.Dump(SchematicTree()), ModelApi.RootDump(node), "дамп модели = исходное дерево schematic");

            Assert.Sequence(new[] { "Blocks", "Data", "Entities", "Height", "Length", "Materials", "TileEntities", "Width" },
                ModelApi.ChildNames(node), "состав корневого compound schematic");
            Assert.AreEqual("Width: 16", ModelApi.Display(node, "Width"), "Width");
            Assert.AreEqual("Height: 8", ModelApi.Display(node, "Height"), "Height");
            Assert.AreEqual("Length: 16", ModelApi.Display(node, "Length"), "Length");
            Assert.AreEqual("Materials: Alpha", ModelApi.Display(node, "Materials"), "Materials");
            Assert.AreEqual("Blocks: 2048 bytes", ModelApi.Display(node, "Blocks"), "Blocks");
            Assert.AreEqual("Data: 2048 bytes", ModelApi.Display(node, "Data"), "Data");
            Assert.AreEqual("Entities: 0 entries", ModelApi.Display(node, "Entities"), "Entities (пустой TAG_List)");
            Assert.AreEqual("TileEntities: 0 entries", ModelApi.Display(node, "TileEntities"), "TileEntities (пустой TAG_List)");
            Assert.AreEqual(TagType.TAG_SHORT, ModelApi.TagTypeOf(node, "Width"), "тип Width");
            Assert.AreEqual(TagType.TAG_BYTE_ARRAY, ModelApi.TagTypeOf(node, "Blocks"), "тип Blocks");
            Assert.AreEqual(TagType.TAG_LIST, ModelApi.TagTypeOf(node, "Entities"), "тип Entities");

            TagNodeByteArray blocks = (TagNodeByteArray)((TagDataNode)ModelApi.Find(node, "Blocks")).Tag;
            Assert.AreEqual(2048, blocks.Data.Length, "длина массива Blocks");
            Assert.AreEqual(0, (int)blocks.Data[0], "Blocks[0]");
            Assert.AreEqual(15, (int)blocks.Data[15], "Blocks[15]");
            Assert.AreEqual(0, (int)blocks.Data[16], "Blocks[16] (шаблон i % 16)");
        }

        [Test("мутации schematic сохраняются, файл остаётся gzip (raw-длина после мутаций 2178 B)")]
        public void SchematicMutationsSurviveSaveAndStayGzip ()
        {
            string path = WriteGzip(nameof(SchematicMutationsSurviveSaveAndStayGzip), "build.schematic", SchematicTree());

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(path);
            node.Expand();

            Assert.True(ModelApi.EditScalar(ModelApi.Find(node, "Height"), (short)3), "правка short Height 8→3");
            Assert.True(ModelApi.Delete(ModelApi.Find(node, "Data")), "удаление Data");
            Assert.True(AddTagAtFileRoot(node, TagType.TAG_STRING, "ZoneName", new TagNodeString("nether")), "добавление string ZoneName в корень файла");
            Assert.True(ModelApi.RenameTo(ModelApi.Find(node, "Materials"), "MaterialsRenamed"), "rename Materials");

            node.Save();
            node.Release();

            Assert.True(ModelApi.IsGzipFile(path), path + " — после Save() всё ещё gzip: кодирование запоминается при открытии");
            byte[] raw = ModelApi.Gunzip(path);
            Assert.AreEqual(SchematicMutatedRawBytes, raw.Length, "длина raw-потока после мутаций = 4211 − 2059 + 19 + 7 = 2178");
            Assert.AreEqual(0x0A, (int)raw[0], "raw-поток внутри gzip начинается с TAG_Compound");

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(again, "повторное открытие сохранённого schematic");
            again.Expand();
            Assert.Sequence(new[] { "Blocks", "Entities", "Height", "Length", "MaterialsRenamed", "TileEntities", "Width", "ZoneName" },
                ModelApi.ChildNames(again), "состав после round-trip (Data удалён, MaterialsRenamed, ZoneName добавлен)");
            Assert.AreEqual("Height: 3", ModelApi.Display(again, "Height"), "правка short видна после перезаписи");
            Assert.AreEqual("ZoneName: nether", ModelApi.Display(again, "ZoneName"), "добавленный string");
            Assert.False(ModelApi.HasChild(again, "Data"), "удалённый массив исчез");
            Assert.AreEqual("Blocks: 2048 bytes", ModelApi.Display(again, "Blocks"), "массив Blocks не изменён");
            Assert.AreEqual(2048, ((TagNodeByteArray)((TagDataNode)ModelApi.Find(again, "Blocks")).Tag).Data.Length, "длина Blocks после round-trip");
        }

        [Test("негативы: битый gzip, пустой файл, мусор, не-compound корень, обрыв потока — TryCreateFrom=null")]
        public void BrokenAndUnsuitableFilesAreRejected ()
        {
            const string owner = nameof(BrokenAndUnsuitableFilesAreRejected);

            // 1) gzip-магия есть, содержимое битое
            string brokenGzip = TestEnv.WorkPath(owner, "broken-gzip.dat");
            File.WriteAllBytes(brokenGzip, new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFE, 0x9A, 0xBC });
            Assert.True(ModelApi.IsGzipFile(brokenGzip), brokenGzip + " — gzip-магия по первым байтам");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(brokenGzip), "битый gzip-поток: обе попытки (GZip, None) провалились");

            // 2) пустой файл (в двух расширениях)
            string empty = TestEnv.WorkPath(owner, "empty.dat");
            File.WriteAllBytes(empty, new byte[0]);
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(empty), "пустой файл");
            string emptySchematic = TestEnv.WorkPath(owner, "empty.schematic");
            File.WriteAllBytes(emptySchematic, new byte[0]);
            Assert.True(NbtFileDataNode.SupportedNamePattern(emptySchematic), "маска .schematic проходит");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(emptySchematic), "пустой .schematic");

            // 3) текстовый мусор с расширением .dat
            string junk = TestEnv.WorkPath(owner, "junk.dat");
            File.WriteAllText(junk, "This is not NBT at all, just text.");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(junk), "текстовый мусор");

            // 4) валидный NBT, но корень не TAG_Compound: TAG_Int с пустым именем
            string intRoot = TestEnv.WorkPath(owner, "introot.dat");
            File.WriteAllBytes(intRoot, new byte[] { 0x03, 0x00, 0x00, 0x00, 0x00, 0x2A });
            NbtTree nonCompound = new NbtTree();
            nonCompound.ReadFrom(new NBTFile(intRoot).GetDataInputStream(CompressionType.None));
            Assert.IsNull(nonCompound.Root, "NbtTree.ReadRoot для не-compound корня возвращает null (без исключения)");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(intRoot), "TryCreateFrom отбраковывает файл по null-корню");

            // 5) обрыв: обещан TAG_Byte с именем "abc", но значения и TAG_END нет
            string truncated = TestEnv.WorkPath(owner, "truncated.dat");
            File.WriteAllBytes(truncated, new byte[] { 0x0A, 0x00, 0x00, 0x01, 0x00, 0x03, 0x61, 0x62, 0x63 });
            bool threw = false;
            string message = null;
            try {
                NbtTree t = new NbtTree();
                t.ReadFrom(new NBTFile(truncated).GetDataInputStream(CompressionType.None));
            } catch (NBTException ex) {
                threw = true;
                message = ex.Message;
            }
            Assert.True(threw, "Substrate обязана бросить NBTException на обрыве потока");
            Assert.AreEqual(NBTException.MSG_GZIP_ENDOFSTREAM, message, "текст ошибки обрыва потока");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(truncated), "TryCreateFrom глотает NBTException и возвращает null");

            // 6) мусор вместо TAG_END: после имени тега идёт байт 0xFF, которого нет в TagType
            string badType = TestEnv.WorkPath(owner, "badtagtype.dat");
            File.WriteAllBytes(badType, new byte[] { 0x0A, 0x00, 0x00, 0xFF });
            Exception badTypeError = null;
            try {
                NbtTree t = new NbtTree();
                t.ReadFrom(new NBTFile(badType).GetDataInputStream(CompressionType.None));
            } catch (Exception ex) {
                badTypeError = ex;
            }
            Assert.NotNull(badTypeError, "0xFF вместо TAG_END (0x00) обязывает быть ошибкой разбора, фактически " +
                (badTypeError == null ? "исключения нет" : badTypeError.GetType().Name));
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(badType), "TryCreateFrom отбраковывает файл с неизвестным типом тега");
        }

        [Test("позитивный контроль формата: минимальный валидный NBT = 4 байта 0A-00-00-00")]
        public void MinimalValidNbtIsFourBytes ()
        {
            string min = TestEnv.WorkPath(nameof(MinimalValidNbtIsFourBytes), "minimal.dat");
            // TAG_Compound, длина имени 0x0000, сразу TAG_END (0x00)
            File.WriteAllBytes(min, new byte[] { 0x0A, 0x00, 0x00, 0x00 });

            NbtFileDataNode tiny = NbtFileDataNode.TryCreateFrom(min);
            Assert.NotNull(tiny, "4-байтовый пустой compound — валидный NBT");
            tiny.Expand();
            Assert.AreEqual(0, tiny.Nodes.Count, "тегов в пустом compound");
            Assert.AreEqual("minimal.dat [0 entries]", tiny.NodeDisplay, "NodeDisplay пустого файла");
            Assert.AreEqual("0A-00-00-00", BitConverter.ToString(File.ReadAllBytes(min)), "байтовое представление пустого NBT-файла");

            // пустой compound в корне — тоже валидный файл для мутаций
            Assert.True(AddTagAtFileRoot(tiny, TagType.TAG_INT, "Answer", new TagNodeInt(42)), "CreateNode в пустой корень");
            tiny.Save();
            tiny.Release();

            // спецификационный поток: 0A 00 00 | 03 00 06 "Answer" 00 00 00 2A | 00 (TAG_END корня)
            Assert.AreEqual("0A-00-00-03-00-06-41-6E-73-77-65-72-00-00-00-2A-00",
                BitConverter.ToString(File.ReadAllBytes(min)), "после добавления TAG_Int Answer=42 файл = 17 байт");
            Assert.AreEqual(17, new FileInfo(min).Length, "1 (compound) + 2 (длина имени) + 0 + [1+2+6+4] ('Answer'=42) + 1 (TAG_END) = 17");

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(min);
            again.Expand();
            Assert.AreEqual("Answer: 42", ModelApi.Display(again, "Answer"), "перечитанный тег");
        }

        [Test("TryCreateFrom игнорирует расширение: валидный NBT с именем *.foo открывается, но реестром не выбирается")]
        public void ContentIsValidButExtensionIsNotRegistered ()
        {
            string path = WriteRaw(nameof(ContentIsValidButExtensionIsNotRegistered), "idcounts.foo", IdCountsTree());

            Assert.False(NbtFileDataNode.SupportedNamePattern(path), "маска не знает расширение .foo");
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(node, "TryCreateFrom смотрит только на содержимое (легаси-поведение модели)");
            node.Expand();
            Assert.AreEqual(Canon.Dump(IdCountsTree()), ModelApi.RootDump(node), "содержимое читается как обычный idcounts.dat");

            List<string> matched = FileTypeRegistry.RegisteredTypes
                .Where(kv => kv.Value.NamePatternTest != null && kv.Value.NamePatternTest(path))
                .Select(kv => kv.Key.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            Assert.AreEqual(0, matched.Count, "ни одна маска из FileTypeRegistry не выбирает этот файл → десктоп/Android его не откроют");
        }
    }
}
