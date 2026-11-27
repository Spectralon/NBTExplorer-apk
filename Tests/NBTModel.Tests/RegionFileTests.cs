using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NBTExplorer.Model;
using Substrate.Core;
using Substrate.Nbt;

// Region-файлы (anvil .mca) на чтение и удаление чанка. Эталон — реальная фикстура
// 1_7_10-survival/region/r.0.0.mca (151 552 B): 35 чанков, timestamps 1428128187,
// у каждого чанка корневой compound Level с 12 тегами. Удаление выполняется через
// QueueDeleteChunk + Save (легаси-механика модели), перечитывание — свежим экземпляром.
// Cubic-регионы (r2.*.mca) здесь НЕ тестируются — см. report.md §2/§6 (легаси-баг 4096 vs 256).

namespace NBTExplorer.Tests
{
    public class RegionFileTests
    {
        private const string RegionRel = "1_7_10-survival/region/r.0.0.mca";
        private const long RegionSize = 151552;

        // фактический набор чанков r.0.0.mca (порядок — обход ExpandCore: x 0..31, z 0..31)
        private static readonly string[] ChunkKeys = BuildChunkKeys();

        private static string[] BuildChunkKeys ()
        {
            List<string> keys = new List<string>();
            for (int z = 3; z <= 28; z++)
                keys.Add("0." + z);
            foreach (int z in new[] { 9, 10, 11, 18, 19, 20, 22, 24, 25 })
                keys.Add("1." + z);
            return keys.ToArray();
        }

        private static List<RegionChunkDataNode> Chunks (RegionFileDataNode node)
        {
            return node.Nodes.OfType<RegionChunkDataNode>().ToList();
        }

        [Test("маска и координаты имени region-файла: r.0.0.mca/r.-1.22.mcr — да, cubic r2 и level.dat — нет")]
        public void RegionNamePatternAndCoordinates ()
        {
            Assert.True(RegionFileDataNode.SupportedNamePattern("r.0.0.mca"), "r.0.0.mca");
            Assert.True(RegionFileDataNode.SupportedNamePattern("r.-1.22.mcr"), "r.-1.22.mcr");
            Assert.True(RegionFileDataNode.SupportedNamePattern(TestEnv.FixturePath(RegionRel)), "полный путь фикстуры (SupportedNamePattern берает имя файла)");
            Assert.False(RegionFileDataNode.SupportedNamePattern("r2.-1.0.2.mca"), "cubic-имя r2.* — не обычная region-маска");
            Assert.False(RegionFileDataNode.SupportedNamePattern("level.dat"), "level.dat — не region");

            int rx, rz;
            Assert.True(RegionFileDataNode.RegionCoordinates("r.0.0.mca", out rx, out rz), "разбор r.0.0.mca");
            Assert.AreEqual(0, rx, "rx у r.0.0.mca");
            Assert.AreEqual(0, rz, "rz у r.0.0.mca");
            Assert.True(RegionFileDataNode.RegionCoordinates("r.-1.22.mcr", out rx, out rz), "разбор r.-1.22.mcr");
            Assert.AreEqual(-1, rx, "rx у r.-1.22.mcr");
            Assert.AreEqual(22, rz, "rz у r.-1.22.mcr");
            Assert.False(RegionFileDataNode.RegionCoordinates("level.dat", out rx, out rz), "разбор level.dat");
        }

        [Test("перечисление чанков: ровно 35, точный набор координат и NodePathName")]
        public void ChunkEnumerationIsExact ()
        {
            string copy = TestEnv.WorkCopy(nameof(ChunkEnumerationIsExact), RegionRel);
            Assert.AreEqual(RegionSize, new FileInfo(TestEnv.FixturePath(RegionRel)).Length, "размер фикстуры");

            RegionFileDataNode node = RegionFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(node, "RegionFileDataNode.TryCreateFrom");
            Assert.True(node.HasUnexpandedChildren, "HasUnexpandedChildren до Expand");
            Assert.AreEqual("r.0.0.mca", node.NodePathName, "NodePathName узла region");
            node.Expand();

            List<RegionChunkDataNode> chunks = Chunks(node);
            Assert.AreEqual(35, chunks.Count, "число чанков в r.0.0.mca");
            Assert.Sequence(ChunkKeys, chunks.Select(c => c.NodePathName).ToList(), "упорядоченный набор чанков");
            Assert.AreEqual(35, ChunkKeys.Length, "длина эталонного списка чанков");

            Assert.AreEqual(0, chunks[0].X, "X первого чанка");
            Assert.AreEqual(3, chunks[0].Z, "Z первого чанка");
            Assert.AreEqual(1, chunks[26].X, "X чанка #27");
            Assert.AreEqual(9, chunks[26].Z, "Z чанка #27");
            Assert.AreEqual(1, chunks[34].X, "X последнего чанка");
            Assert.AreEqual(25, chunks[34].Z, "Z последнего чанка");

            node.Release();
            Assert.AreEqual(0, node.Nodes.Count, "Nodes после Release");
        }

        [Test("структура чанка: root Level с 12 тегами (Biomes 256 B, HeightMap 256 int, Sections 5, Entities/TileEntities 0) для 3 чанков")]
        public void ChunkLevelStructure ()
        {
            string copy = TestEnv.WorkCopy(nameof(ChunkLevelStructure), RegionRel);
            RegionFileDataNode node = RegionFileDataNode.TryCreateFrom(copy);
            node.Expand();

            string[] expectedLevelKeys = {
                // ChildNames возвращает имена в ordinal-порядку; фактический порядок разворачивания
                // узлов в модели — по TagKey (сначала TagType, затем имя):
                // LightPopulated, TerrainPopulated, V, xPos, zPos, InhabitedTime, LastUpdate,
                // Biomes, Entities, Sections, TileEntities, HeightMap
                "Biomes", "Entities", "HeightMap", "InhabitedTime", "LastUpdate", "LightPopulated",
                "Sections", "TerrainPopulated", "TileEntities", "V", "xPos", "zPos",
            };

            int[][] samples = { new[] { 0, 3 }, new[] { 0, 4 }, new[] { 0, 5 } };
            foreach (int[] s in samples) {
                RegionChunkDataNode chunk = Chunks(node).First(c => c.X == s[0] && c.Z == s[1]);
                Assert.True(chunk.HasUnexpandedChildren, "чанк " + s[0] + "," + s[1] + " — HasUnexpandedChildren до Expand");
                chunk.Expand();

                Assert.AreEqual(1, chunk.Nodes.Count, "чанк " + s[0] + "," + s[1] + " — количество корневых тегов");
                DataNode level = ModelApi.Find(chunk, "Level");
                Assert.AreEqual(TagType.TAG_COMPOUND, ModelApi.TagTypeOf(chunk, "Level"), "чанк " + s[0] + "," + s[1] + " — тип Level");
                Assert.AreEqual("Level: 12 entries", ModelApi.Display(chunk, "Level"), "чанк " + s[0] + "," + s[1] + " — Level");
                Assert.Sequence(expectedLevelKeys, ModelApi.ChildNames(chunk, "Level"), "чанк " + s[0] + "," + s[1] + " — порядок и состав Level");

                Assert.AreEqual("LightPopulated: 0", ModelApi.Display(chunk, "Level", "LightPopulated"), "Level/LightPopulated");
                Assert.AreEqual("TerrainPopulated: 0", ModelApi.Display(chunk, "Level", "TerrainPopulated"), "Level/TerrainPopulated");
                Assert.AreEqual("V: 1", ModelApi.Display(chunk, "Level", "V"), "Level/V (версия формата чанка)");
                Assert.AreEqual("xPos: " + s[0], ModelApi.Display(chunk, "Level", "xPos"), "Level/xPos");
                Assert.AreEqual("zPos: " + s[1], ModelApi.Display(chunk, "Level", "zPos"), "Level/zPos");
                Assert.AreEqual("InhabitedTime: 0", ModelApi.Display(chunk, "Level", "InhabitedTime"), "Level/InhabitedTime");
                Assert.AreEqual("LastUpdate: 454", ModelApi.Display(chunk, "Level", "LastUpdate"), "Level/LastUpdate (равен DayTime мира)");
                Assert.AreEqual("Biomes: 256 bytes", ModelApi.Display(chunk, "Level", "Biomes"), "Level/Biomes");
                Assert.AreEqual("HeightMap: 256 integers", ModelApi.Display(chunk, "Level", "HeightMap"), "Level/HeightMap");
                Assert.AreEqual("Entities: 0 entries", ModelApi.Display(chunk, "Level", "Entities"), "Level/Entities");
                Assert.AreEqual("TileEntities: 0 entries", ModelApi.Display(chunk, "Level", "TileEntities"), "Level/TileEntities");
                Assert.AreEqual("Sections: 5 entries", ModelApi.Display(chunk, "Level", "Sections"), "Level/Sections");
                Assert.AreEqual(TagType.TAG_LIST, ModelApi.TagTypeOf(chunk, "Level", "Sections"), "тип Sections");
                Assert.AreEqual(TagType.TAG_BYTE_ARRAY, ModelApi.TagTypeOf(chunk, "Level", "Biomes"), "тип Biomes");
                Assert.AreEqual(TagType.TAG_INT_ARRAY, ModelApi.TagTypeOf(chunk, "Level", "HeightMap"), "тип HeightMap");

                // секции чанка — список compound'ов; дальше по индексу
                Assert.AreEqual(5, ModelApi.ChildCount(chunk, "Level", "Sections"), "Level/Sections — число элементов после Expand");
                DataNode firstSection = ModelApi.Find(chunk, "Level", "Sections", "0");
                Assert.AreEqual(TagType.TAG_COMPOUND, ModelApi.TagTypeOf(chunk, "Level", "Sections", "0"), "элемент Sections — compound");
                Assert.True(ModelApi.HasChild(chunk, "Level", "Sections", "0", "Blocks"), "секция 0 содержит Blocks");
            }

            node.Release();
        }

        [Test("HasChunk/GetTimestamp через Substrate.Core.RegionFile: 35 чанков с timestamp 1428128187, дыр — нет")]
        public void ChunkHeadersAndTimestamps ()
        {
            string copy = TestEnv.WorkCopy(nameof(ChunkHeadersAndTimestamps), RegionRel);
            using (RegionFile region = new RegionFile(copy)) {
                int present = 0;
                foreach (int x in Enumerable.Range(0, 32))
                    foreach (int z in Enumerable.Range(0, 32))
                        if (region.HasChunk(x, z))
                            present++;
                Assert.AreEqual(35, present, "число HasChunk==true в заголовке региона");

                foreach (string key in ChunkKeys) {
                    int[] xz = key.Split('.').Select(int.Parse).ToArray();
                    Assert.True(region.HasChunk(xz[0], xz[1]), "HasChunk(" + key + ")");
                    Assert.NotNull(region.GetChunkDataInputStream(xz[0], xz[1]), "GetChunkDataInputStream(" + key + ")");
                }

                foreach (int[] hole in new[] { new[] { 0, 0 }, new[] { 0, 2 }, new[] { 1, 0 }, new[] { 2, 2 }, new[] { 31, 31 } })
                    Assert.False(region.HasChunk(hole[0], hole[1]), "дырa в сетке чанков (" + hole[0] + "," + hole[1] + ")");

                Assert.AreEqual(1428128187, region.GetTimestamp(0, 3), "GetTimestamp(0,3)");
                Assert.AreEqual(1428128187, region.GetTimestamp(0, 4), "GetTimestamp(0,4)");
                Assert.AreEqual(1428128187, region.GetTimestamp(1, 25), "GetTimestamp(1,25)");
                Assert.AreEqual(0, region.GetTimestamp(0, 0), "GetTimestamp у отсутствующего чанка");
                Assert.AreEqual(0L, region.LastModified(), "легаси-факт: LastModified() всегда 0 — поле lastModified в ReadFile никогда не присваивается (мёртвый код upstream)");
                Assert.AreEqual(0, region.GetSizeDelta(), "GetSizeDelta сразу после открытия");
            }
        }

        [Test("подпись чанка: NodePathName '0.3', NodeDisplay 'Chunk [0, 3] … in world at (0, 3)' из имени r.0.0")]
        public void ChunkNodeIdentityAndDisplay ()
        {
            string copy = TestEnv.WorkCopy(nameof(ChunkNodeIdentityAndDisplay), RegionRel);
            RegionFileDataNode node = RegionFileDataNode.TryCreateFrom(copy);
            node.Expand();

            RegionChunkDataNode first = Chunks(node)[0];
            Assert.AreEqual("0.3", first.NodePathName, "NodePathName чанка");
            Assert.AreEqual("Chunk [0, 3]        in world at (0, 3)", first.NodeDisplay, "NodeDisplay чанка (координаты считаются из имени r.0.0)");

            RegionChunkDataNode last = Chunks(node)[34];
            Assert.AreEqual("1.25", last.NodePathName, "NodePathName последнего чанка");
            Assert.AreEqual("Chunk [1, 25]        in world at (1, 25)", last.NodeDisplay, "NodeDisplay последнего чанка");
            Assert.AreEqual("/r.0.0.mca/1.25", last.NodePath, "NodePath чанка от корня региона");
            Assert.True(ReferenceEquals(last.Root, node), "Root чанка — узел региона");
            node.Release();
        }

        [Test("удаление чанка (0,3): QueueDeleteChunk+Save → 34 чанка, сосед (0,4) читается, размер файла не меняется")]
        public void DeleteChunkRemovesItAndKeepsNeighbours ()
        {
            string original = TestEnv.FixturePath(RegionRel);
            string shaBefore = TestEnv.ManifestSha(RegionRel);
            string copy = TestEnv.WorkCopy(nameof(DeleteChunkRemovesItAndKeepsNeighbours), RegionRel);

            RegionFileDataNode node = RegionFileDataNode.TryCreateFrom(copy);
            node.Expand();
            Assert.AreEqual(35, Chunks(node).Count, "чанков до удаления");
            node.QueueDeleteChunk(0, 3);
            node.Save();
            node.Release();

            long after = new FileInfo(copy).Length;
            Assert.AreEqual(RegionSize, after, "размер region-файла после удаления чанка (легаси-поведение: файл не усекается)");
            Assert.AreEqual(0, after - RegionSize, "дельта размера файла = 0");
            Assert.AreNotEqual(shaBefore, TestEnv.Sha256(copy), "содержимое копии изменилось (заголовок и данные чанка обнулены)");

            RegionFileDataNode again = RegionFileDataNode.TryCreateFrom(copy);
            again.Expand();
            List<RegionChunkDataNode> chunks = Chunks(again);
            Assert.AreEqual(34, chunks.Count, "чанков после удаления");
            Assert.False(chunks.Any(c => c.X == 0 && c.Z == 3), "чанк (0,3) исчез из перечисления");
            Assert.True(chunks.Any(c => c.X == 0 && c.Z == 4), "сосед (0,4) на месте");
            Assert.Sequence(ChunkKeys.Where(k => k != "0.3").ToArray(), chunks.Select(c => c.NodePathName).ToList(), "остальные чанки сохранены по порядку");

            RegionChunkDataNode neighbour = chunks.First(c => c.X == 0 && c.Z == 4);
            neighbour.Expand();
            Assert.AreEqual("Level: 12 entries", ModelApi.Display(neighbour, "Level"), "соседний чанк (0,4) разворачивается в Level с 12 тегами");
            Assert.AreEqual("zPos: 4", ModelApi.Display(neighbour, "Level", "zPos"), "уровень zPos у соседа");
            again.Release();

            using (RegionFile raw = new RegionFile(copy)) {
                Assert.False(raw.HasChunk(0, 3), "HasChunk(0,3) после удаления");
                Assert.IsNull(raw.GetChunkDataInputStream(0, 3), "GetChunkDataInputStream(0,3) после удаления");
                Assert.AreEqual(0, raw.GetTimestamp(0, 3), "timestamp удалённого чанка обнулён (DeleteChunk → SetTimestamp(…,0))");
                Assert.True(raw.HasChunk(0, 4), "HasChunk(0,4)");
                Assert.AreEqual(1428128187, raw.GetTimestamp(0, 4), "timestamp соседа не тронут");
                Assert.AreEqual(34, CountChunks(raw), "пересчёт HasChunk по заголовку после удаления");
            }

            Assert.AreEqual(shaBefore, TestEnv.Sha256(original), "исходная фикстура region не изменена");
        }

        [Test("два удаления за один Save: (1,18) и (1,19) исчезают, (1,20) остаётся читаемым")]
        public void TwoDeletionsInOneSave ()
        {
            string copy = TestEnv.WorkCopy(nameof(TwoDeletionsInOneSave), RegionRel);
            RegionFileDataNode node = RegionFileDataNode.TryCreateFrom(copy);
            node.Expand();
            node.QueueDeleteChunk(1, 18);
            node.QueueDeleteChunk(1, 19);
            node.QueueDeleteChunk(1, 19);   // повтор не должен удваивать очередь
            node.Save();
            node.Release();

            RegionFileDataNode again = RegionFileDataNode.TryCreateFrom(copy);
            again.Expand();
            List<RegionChunkDataNode> chunks = Chunks(again);
            Assert.AreEqual(33, chunks.Count, "чанков после двух удалений");
            Assert.False(chunks.Any(c => c.X == 1 && (c.Z == 18 || c.Z == 19)), "оба чанка исчезли");
            RegionChunkDataNode survivor = chunks.First(c => c.X == 1 && c.Z == 20);
            survivor.Expand();
            Assert.AreEqual("xPos: 1", ModelApi.Display(survivor, "Level", "xPos"), "выживший чанк (1,20): xPos");
            Assert.AreEqual("zPos: 20", ModelApi.Display(survivor, "Level", "zPos"), "выживший чанк (1,20): zPos");
            Assert.AreEqual(RegionSize, new FileInfo(copy).Length, "размер файла не изменился и после двух удалений");
            again.Release();
        }

        [Test("битый файл с именем r.0.0.mca: ExpandCore молча даёт 0 чанков (catch/MessageBox в легаси не срабатывает)")]
        public void BogusRegionFileExpandsSilentlyToNoChunks ()
        {
            string bogus = TestEnv.WorkPath(nameof(BogusRegionFileExpandsSilentlyToNoChunks), "r.0.0.mca");
            File.WriteAllText(bogus, "this is not a region file, but the name says otherwise");

            List<string> messages = new List<string>();
            NBTModel.Interop.FormRegistry.MessageBox = messages.Add;
            try {
                RegionFileDataNode node = RegionFileDataNode.TryCreateFrom(bogus);
                Assert.NotNull(node, "TryCreateFrom у region-узла не валидирует содержимое (легаси-поведение)");
                node.Expand();
                Assert.AreEqual(0, Chunks(node).Count, "чанков у битого region-файла");
                // Легаси-факт: catch в ExpandCore (и FormRegistry.MessageBox «Not a valid region file.»)
                // для такого файла недостижим — Substrate.RegionFile.ReadFile на мусоре не бросает
                // исключение, а молча читает пустой заголовок. Проверено фактическим прогоном.
                Assert.AreEqual(0, messages.Count, "FormRegistry.MessageBox не вызывался (мёртвый catch для этого входа)");
                node.Release();

                using (RegionFile raw = new RegionFile(bogus)) {
                    Assert.AreEqual(0, CountChunks(raw), "Substrate.Core.RegionFile на мусоре: 0 чанков, без исключения");
                }
            } finally {
                NBTModel.Interop.FormRegistry.MessageBox = msg => { };
            }
        }

        [Test("легаси-костыль: RegionCoordinates не работает для полного пути (якорь ^ в регулярке)")]
        [KnownIssue("легаси-несоответствие: RegionFileDataNode.SupportedNamePattern берает Path.GetFileName, а RegionCoordinates матчит регулярку ^r\\.(…) по всему пути → для полного пути всегда false. Production-код не правим (S4a).")]
        public void RegionCoordinatesDoesNotAcceptFullPath ()
        {
            int rx, rz;
            Assert.True(RegionFileDataNode.RegionCoordinates(TestEnv.FixturePath(RegionRel), out rx, out rz),
                "RegionCoordinates(<полный путь …\\r.0.0.mca>) должен разбирать координаты, как SupportedNamePattern разбирает имя");
        }

        private static int CountChunks (RegionFile region)
        {
            int n = 0;
            foreach (int x in Enumerable.Range(0, 32))
                foreach (int z in Enumerable.Range(0, 32))
                    if (region.HasChunk(x, z))
                        n++;
            return n;
        }
    }
}
