using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NBTExplorer.Model;
using Substrate.Core;
using Substrate.Nbt;

// Cubic-регионы (r2.<x>.<y>.<z>.mca, CubicChunks): маска имени, координаты, синтез файла
// через NBTModel.Data.CubicRegionFile, запись/чтение чанков и ФИКСАЦИЯ легаси-несоответствия
// размера сектора. `RegionFile` объявляет SECTOR_BYTES=4096 и SECTOR_INTS=SECTOR_BYTES/4=1024
// (Substrate/Source/Core/RegionFile.cs:17-18), а CubicRegionFile переопределяет только
// SectorBytes/EmptySector → 256 (NBTModel/Data/CubicRegionFile.cs:18-26); SectorInts НЕ
// переопределён. Следствия, проверяемые здесь побайтово:
//   1) заголовок пишется в 8192 байта (две таблицы по 1024 int), тогда как карта свободных
//      секторов считает заголовком только секторы 0 и 1 = 512 байт;
//   2) первый чанк получает сектор 2, то есть байт 512 — внутри заголовка, и затирает
//      записи таблицы смещений начиная с offset[128];
//   3) SetTimestamp пишет в SectorBytes + i*4 = 256 + i*4 — тоже внутрь таблицы смещений;
//   4) при повторном открытии ReadFile трактует затёртые байты как смещения и падает
//      ArgumentOutOfRangeException (RegionFile.cs:162-166).
// Это поведение vendored-Substrate/upstream, а не регресс порта (сверка API — report.md §2);
// production-код НЕ правим. Воспроизведение вне тестов — зонд scripts\verify\rprobe (report.md §5).

namespace NBTExplorer.Tests
{
    public class CubicRegionTests
    {
        private const string CubicName = "r2.0.0.0.mca";

        // Ожидаемая структура заголовка cubic-реализации: SectorInts не переопределён (1024),
        // SectorBytes = 256 → при создании пишется 1024*4 + 1024*4 = 8192 байт.
        private const long CreatedHeaderBytes = 8192;
        private const int SectorBytesCubic = 256;

        // Первый выделяемый сектор (0 и 1 зарезервированы под «заголовок»): offset = (2<<8)|1 = 513,
        // байтовое положение 2*256 = 512; второй чанк — сектор 3, байт 768.
        private const int FirstChunkOffset = 513;
        private const int SecondChunkOffset = 769;

        /// <summary>Компактное дерево чанка: два тега, сжатый поток заведомо короче сектора
        /// (256 B), поэтому sectorsNeeded = 1 и раскладка секторов предсказуема.</summary>
        private static NbtTree ProbeChunkTree (int value)
        {
            TagNodeCompound root = new TagNodeCompound();
            root.Add("probe", new TagNodeInt(value));
            root.Add("name", new TagNodeString("cubic"));
            return new NbtTree(root, "");
        }

        private static void WriteChunk (RegionFile region, int x, int z, int value)
        {
            using (Stream s = region.GetChunkDataOutputStream(x, z))
                ProbeChunkTree(value).WriteTo(s);
        }

        private static NbtTree ReadChunk (RegionFile region, int x, int z)
        {
            using (Stream s = region.GetChunkDataInputStream(x, z)) {
                Assert.NotNull(s, "GetChunkDataInputStream(" + x + "," + z + ")");
                NbtTree tree = new NbtTree();
                tree.ReadFrom(s);
                return tree;
            }
        }

        private static int CountChunks (RegionFile region)
        {
            int n = 0;
            for (int x = 0; x < 32; x++)
                for (int z = 0; z < 32; z++)
                    if (region.HasChunk(x, z))
                        n++;
            return n;
        }

        private static int Be32 (byte[] b, int off)
        {
            return (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];
        }

        private static byte[] ReadAll (string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (MemoryStream ms = new MemoryStream()) {
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static void AssertThrows<T> (Action action, string what) where T : Exception
        {
            try {
                action();
            } catch (T) {
                return;
            } catch (Exception ex) {
                throw new TestFailureException(what + " — ожидалось " + typeof(T).Name + ", фактически " + ex.GetType().Name + ": " + ex.Message);
            }
            throw new TestFailureException(what + " — ожидалось " + typeof(T).Name + ", исключение не брошено");
        }

        [Test("маска cubic-имени и разбор координат: r2.<x>.<y>.<z>.mca, Y из имени теряется")]
        public void CubicNamePatternAndCoordinates ()
        {
            Assert.True(CubicRegionDataNode.SupportedNamePattern("r2.0.0.0.mca"), "r2.0.0.0.mca");
            Assert.True(CubicRegionDataNode.SupportedNamePattern("r2.-1.0.-3.mca"), "r2.-1.0.-3.mca (отрицательные координаты)");
            Assert.True(CubicRegionDataNode.SupportedNamePattern("r2.12.34.-5.mcr"), "r2.12.34.-5.mcr (mcr входит в маску mcr|mca)");
            Assert.True(CubicRegionDataNode.SupportedNamePattern(TestEnv.WorkPath(nameof(CubicNamePatternAndCoordinates), "sub/" + CubicName)),
                "полный путь (SupportedNamePattern берает Path.GetFileName)");

            Assert.False(CubicRegionDataNode.SupportedNamePattern("r2.0.0.mca"), "r2.0.0.mca — нужны ТРИ координаты");
            Assert.False(CubicRegionDataNode.SupportedNamePattern("r.0.0.mca"), "r.0.0.mca — обычная region");
            Assert.False(CubicRegionDataNode.SupportedNamePattern("level.dat"), "level.dat");
            Assert.False(CubicRegionDataNode.SupportedNamePattern("xr2.0.0.0.mca"), "xr2.0.0.0.mca — маска узла якорирована символом ^");
            Assert.False(RegionFileDataNode.SupportedNamePattern("r2.0.0.0.mca"), "r2.0.0.0.mca — не обычная region-маска");

            // CubicRegionFile.parseCoordinatesFromName берает группы 1 и 3: средняя (Y) отбрасывается.
            using (CubicRegionFile rf = new CubicRegionFile(TestEnv.WorkPath(nameof(CubicNamePatternAndCoordinates), "r2.4.7.-2.mca"))) {
                RegionKey key = rf.parseCoordinatesFromName();
                Assert.AreEqual(4, key.X, "X из r2.4.7.-2.mca");
                Assert.AreEqual(-2, key.Z, "Z из r2.4.7.-2.mca");
                Assert.AreNotEqual(7, key.X, "Y=7 не могло стать X");
                Assert.AreNotEqual(7, key.Z, "Y=7 не могло стать Z");

                // Маска узла якорирована (^r2…), а регулярка CubicRegionFile — нет: имя с мусором
                // перед «r2» узлом модели не станет, но RegionFile всё равно разберёт координаты.
                Assert.False(CubicRegionDataNode.SupportedNamePattern("xr2.1.2.3.mca"), "xr2.1.2.3.mca для узла модели");
            }

            using (CubicRegionFile rf = new CubicRegionFile(TestEnv.WorkPath(nameof(CubicNamePatternAndCoordinates), "r.9.8.mca"))) {
                Assert.True(RegionKey.InvalidRegion == rf.parseCoordinatesFromName(), "cubic-парсер на имени обычной region → InvalidRegion");
            }
        }

        [Test("координатные границы cubic-региона: сетка 32×32 колонок; HasChunk границ не проверяет")]
        public void CubicChunkGridIs32x32AndUnboundedInHasChunk ()
        {
            string path = TestEnv.WorkPath(nameof(CubicChunkGridIs32x32AndUnboundedInHasChunk), CubicName);
            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                WriteChunk(rf, 0, 0, 100);
                WriteChunk(rf, 31, 31, 101);   // правый верхний угол сетки
                WriteChunk(rf, 0, 1, 102);

                Assert.AreEqual(3, CountChunks(rf), "число чанков в сетке 32×32");
                Assert.True(rf.HasChunk(31, 31), "чанк (31,31) — последний допустимый");
                Assert.True(rf.HasChunk(0, 1), "чанк (0,1)");

                // ФАКТ легаси: OutOfBounds() проверяется только в GetChunkData*Stream; HasChunk
                // идёт напрямую в offsets[x + z*32], поэтому x=32 читает запись колонки x=0.
                Assert.True(rf.HasChunk(32, 0), "HasChunk(32,0) читает запись чанка (0,1), а не отказывает");
                Assert.IsNull(rf.GetChunkDataInputStream(32, 0), "GetChunkDataInputStream(32,0) — OutOfBounds даёт null");
                AssertThrows<IndexOutOfRangeException>(() => rf.HasChunk(0, 32),
                    "HasChunk(0,32): индекс 1024 вне массива offsets[SectorInts=1024]");
            }
        }

        [Test("синтез cubic-файла: 8192 B заголовка, 2 чанка, чтение назад в той же сессии, sizeDelta=512")]
        public void SynthesizedCubicRoundTripInSession ()
        {
            string path = TestEnv.WorkPath(nameof(SynthesizedCubicRoundTripInSession), CubicName);
            long unixBefore = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5;

            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                Assert.AreEqual(CreatedHeaderBytes, new FileInfo(path).Length,
                    "размер созданного файла: пишутся две таблицы по SectorInts*4 = 8192 B, хотя SectorBytes = 256");

                WriteChunk(rf, 0, 0, 1234);
                WriteChunk(rf, 1, 1, 4321);

                byte[] all = ReadAll(path);
                Assert.AreEqual(FirstChunkOffset, Be32(all, 0), "смещение чанка (0,0) = (2<<8)|1");
                Assert.AreEqual(SecondChunkOffset, Be32(all, 33 * 4), "смещение чанка (1,1): запись с индексом 1 + 32*1 = 33");

                NbtTree a = ReadChunk(rf, 0, 0);
                NbtTree b = ReadChunk(rf, 1, 1);
                Assert.AreEqual(Canon.Dump(ProbeChunkTree(1234).Root), Canon.Dump(a.Root), "чанк (0,0) читается в той же сессии");
                Assert.AreEqual(Canon.Dump(ProbeChunkTree(4321).Root), Canon.Dump(b.Root), "чанк (1,1) читается в той же сессии");
                Assert.AreEqual(1234, a.Root["probe"].ToTagInt().Data, "значение probe у чанка (0,0)");
                Assert.AreEqual("cubic", a.Root["name"].ToTagString().Data, "значение name у чанка (0,0)");

                long unixAfter = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5;
                long ts = rf.GetTimestamp(0, 0);
                Assert.True(ts >= unixBefore && ts <= unixAfter, "GetTimestamp(0,0) вне диапазона unix-времени прогона, actual " + ts);
                Assert.AreEqual(0, rf.GetTimestamp(5, 5), "GetTimestamp у пустого чанка");

                Assert.AreEqual(2, CountChunks(rf), "2 чанка после записи");
                // sizeDelta считает рост как SectorBytes*2 при создании (512), хотя физически файл
                // стал 8192 B — SectorBytes и SectorInts рассогласованы.
                Assert.AreEqual(SectorBytesCubic * 2, rf.GetSizeDelta(), "GetSizeDelta() после создания файла = 256*2");
            }

            Assert.AreEqual(CreatedHeaderBytes, new FileInfo(path).Length,
                "файл не вырос: чанки легли в уже записанные 8192 B заголовка");
        }

        [Test("побайтовые доказательства 256-vs-4096: чанк на байте 512, timestamp на байте 256 — внутри заголовка")]
        public void ChunkAndTimestampBytesLandInsideHeader ()
        {
            string path = TestEnv.WorkPath(nameof(ChunkAndTimestampBytesLandInsideHeader), CubicName);
            int tsWritten;

            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                WriteChunk(rf, 0, 0, 1234);
                tsWritten = rf.GetTimestamp(0, 0);
            }

            byte[] all = ReadAll(path);
            Assert.AreEqual(CreatedHeaderBytes, (long)all.Length, "размер файла");

            // Запись чанка: 4 байта длины (BE), байт версии 2 = VERSION_DEFLATE, затем zlib-поток.
            int chunkByte = (FirstChunkOffset >> 8) * SectorBytesCubic;   // 2 * 256 = 512
            Assert.AreEqual(512, chunkByte, "байтовое положение первого чанка");
            Assert.True(chunkByte < CreatedHeaderBytes, "первый чанк лежит СТРОГО внутри заголовка (0…8191)");
            Assert.True(Be32(all, chunkByte) > 0, "4-байтная длина чанка по байту 512, actual " + Be32(all, chunkByte));
            Assert.AreEqual(2, (int)all[chunkByte + 4], "байт версии записи чанка = VERSION_DEFLATE (2)");
            Assert.AreEqual(0x78, (int)all[chunkByte + 5], "первый байт zlib-потока (CMF = 0x78)");

            // Таблица смещений затёрта: offset[128] = первые 4 байта данных чанка.
            Assert.AreEqual(Be32(all, chunkByte), Be32(all, 128 * 4), "offset[128] затёрт длиной чанка");

            // SetTimestamp пишет в SectorBytes + i*4 → байт 256 для чанка (0,0), то есть в offset[64].
            int tsByte = SectorBytesCubic + (0 + 32 * 0) * 4;
            Assert.AreEqual(256, tsByte, "байтовое положение timestamp чанка (0,0)");
            Assert.AreEqual(tsWritten, Be32(all, tsByte), "timestamp записан в байт 256");
            Assert.AreEqual(tsWritten, Be32(all, 64 * 4), "…то есть в запись смещений offset[64] → чанк (0,2)");
        }

        [Test("фактическое поведение повторного открытия: ArgumentOutOfRangeException, узел без чанков")]
        public void ReopenOfSynthesizedCubicThrowsAndNodeExpandsToNothing ()
        {
            string path = TestEnv.WorkPath(nameof(ReopenOfSynthesizedCubicThrowsAndNodeExpandsToNothing), CubicName);
            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                WriteChunk(rf, 0, 0, 1234);
                WriteChunk(rf, 1, 1, 4321);
            }

            AssertThrows<ArgumentOutOfRangeException>(() => { using (new CubicRegionFile(path)) { } },
                "повторное открытие синтезированного cubic-файла (ParamName=index, RegionFile.ReadFile:162-166)");

            // Узел модели проглатывает исключение: catch в CubicRegionDataNode.ExpandCore зовёт
            // FormRegistry.MessageBox, дерево молча остаётся без чанков.
            List<string> messages = new List<string>();
            NBTModel.Interop.FormRegistry.MessageBox = messages.Add;
            try {
                CubicRegionDataNode node = CubicRegionDataNode.TryCreateFrom(path);
                Assert.NotNull(node, "CubicRegionDataNode.TryCreateFrom не валидирует содержимое");
                node.Expand();
                Assert.AreEqual(0, node.Nodes.Count, "чанков у узла после падения ReadFile");
                Assert.Sequence(new[] { "Not a valid cubic region file." }, messages,
                    "cubic-ветка ExpandCore достижима (в отличие от мусорного region-файла, где catch недостижим)");
                node.Release();
            } finally {
                NBTModel.Interop.FormRegistry.MessageBox = msg => { };
            }

            Assert.AreEqual(CreatedHeaderBytes, new FileInfo(path).Length, "файл после неудачного открытия не изменён по размеру");
        }

        [Test("cubic-файл с предразмеченными секторами: чанк уезжает за таблицу смещений и выживает после перезапуска")]
        public void PreallocatedSectorsMakeReopenSurvivable ()
        {
            // Файл собирается руками: SectorBytes=256, заголовок 8192 B; запись offset[1] = (2<<8)|14
            // помечает занятыми секторы 2..15, поэтому аллокатор Substrate отдаёт под чанк сектор 16
            // (байт 4096) — уже за таблицей смещений (0..4095), но внутри таблицы timestamp'ов.
            string path = TestEnv.WorkPath(nameof(PreallocatedSectorsMakeReopenSurvivable), "r2.-1.0.-3.mca");
            byte[] header = new byte[CreatedHeaderBytes];
            int dummy = (2 << 8) | 14;
            header[4] = (byte)(dummy >> 24);
            header[5] = (byte)(dummy >> 16);
            header[6] = (byte)(dummy >> 8);
            header[7] = (byte)dummy;
            File.WriteAllBytes(path, header);

            int tsWritten;
            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                Assert.True(rf.HasChunk(1, 0), "фиктивная запись offset[1] даёт чанк (1,0) с нулевыми данными");
                Assert.IsNull(rf.GetChunkDataInputStream(1, 0), "у фиктивного чанка нет заголовка записи → поток null");

                WriteChunk(rf, 0, 0, 777);
                tsWritten = rf.GetTimestamp(0, 0);
                int firstChunkSector = Be32(ReadAll(path), 0) >> 8;
                Assert.AreEqual(16, firstChunkSector, "первый свободный сектор после 2..15");
                Assert.AreEqual(1, Be32(ReadAll(path), 0) & 0xFF, "низшие 8 бит offset[0] = число секторов чанка");
                Assert.AreEqual(4096, firstChunkSector * SectorBytesCubic, "данные чанка легли ровно за таблицей смещений");
            }

            byte[] all = ReadAll(path);
            Assert.AreEqual(CreatedHeaderBytes, (long)all.Length, "файл не вырос");

            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                Assert.True(rf.HasChunk(0, 0), "чанк (0,0) виден после перезапуска");
                NbtTree tree = ReadChunk(rf, 0, 0);
                Assert.AreEqual(Canon.Dump(ProbeChunkTree(777).Root), Canon.Dump(tree.Root), "чанк читается после перезапуска");

                // SetTimestamp(0,0) написал unix-время в байт 256 = offset[64] → фантомный чанк (0,2).
                Assert.True(rf.HasChunk(0, 2), "ФАНТОМ: HasChunk(0,2) из-за timestamp'а, попавшего в offset[64]");
                Assert.False(rf.HasChunk(0, 1), "лишних записей в таблице смещений больше нет");
                Assert.AreEqual(3, CountChunks(rf), "чанков после перезапуска: реальный (0,0) + фантомы (0,2) и (1,0)");

                // Данные чанка затёрли таблицу timestamp'ов: chunkTimestamps[0] = первые 4 байта чанка.
                Assert.AreEqual(Be32(all, 4096), rf.GetTimestamp(0, 0), "timestamp чанка (0,0) = заголовок длины его записи");
                Assert.AreNotEqual(tsWritten, rf.GetTimestamp(0, 0), "записанный unix-timestamp потерян");
            }

            CubicRegionDataNode node = CubicRegionDataNode.TryCreateFrom(path);
            node.Expand();
            List<RegionChunkDataNode> chunks = node.Nodes.OfType<RegionChunkDataNode>().ToList();
            Assert.AreEqual(3, chunks.Count, "узел перечислил чанки по сетке x=0..31, z=0..31");
            Assert.Sequence(new[] { "0.0", "0.2", "1.0" }, chunks.Select(c => c.NodePathName).ToList(),
                "NodePathName чанков в порядке обхода ExpandCore (сначала x, затем z)");
            Assert.AreEqual("Chunk [0, 0]        in world at (-32, -96)", chunks[0].NodeDisplay,
                "мировые координаты = key*32 + x (Y из имени r2.-1.0.-3 не участвует)");

            chunks[0].Expand();
            Assert.Sequence(new[] { "name", "probe" }, ModelApi.ChildNames(chunks[0]), "состав тегов чанка после Expand");
            Assert.AreEqual("probe: 777", ModelApi.Display(chunks[0], "probe"), "значение probe в узле чанка");
            node.Release();
        }

        [Test("легаси-баг: после перезапуска видны фантомные чанки вместо записанных")]
        [KnownIssue("легаси-несоответствие cubic-sector 256 vs 4096: CubicRegionFile переопределяет SectorBytes/EmptySector в 256, но SectorInts остаётся 1024, поэтому 8192-байтный заголовок перекрывается данными чанков (сектор 2 = байт 512) и записями timestamp (SectorBytes + i*4 = 256 + i*4); при повторном открытии ReadFile трактует эти байты как смещения и падает ArgumentOutOfRangeException (Substrate/Source/Core/RegionFile.cs:162-166) вместо двух прочитанных чанков. Production-код не правим (S4b).")]
        public void ReopenMustSeeExactlyTheWrittenChunks ()
        {
            string path = TestEnv.WorkPath(nameof(ReopenMustSeeExactlyTheWrittenChunks), CubicName);
            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                WriteChunk(rf, 0, 0, 1234);
                WriteChunk(rf, 1, 1, 4321);
            }

            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                Assert.True(rf.HasChunk(0, 0), "HasChunk(0,0) после перезапуска");
                Assert.True(rf.HasChunk(1, 1), "HasChunk(1,1) после перезапуска");
                Assert.AreEqual(2, CountChunks(rf), "ни одного лишнего чанка после перезапуска");
                Assert.AreEqual(1234, ReadChunk(rf, 0, 0).Root["probe"].ToTagInt().Data, "чанк (0,0) читается после перезапуска");
                Assert.AreEqual(4321, ReadChunk(rf, 1, 1).Root["probe"].ToTagInt().Data, "чанк (1,1) читается после перезапуска");
            }
        }

        [Test("легаси: чанк cubic-региона разрешает удаление, но DeleteNode падает (RegionParent — не RegionFileDataNode)")]
        [KnownIssue("легаси-несоответствие: RegionChunkDataNode.Capabilities включает Delete, а RegionChunkDataNode.DeleteNode() обращается к RegionParent (= Parent as RegionFileDataNode), который для детей CubicRegionDataNode равен null → NullReferenceException. У CubicRegionDataNode нет ни SaveCore, ни очереди удаления чанков (QueueDeleteChunk есть только у RegionFileDataNode). Production-код не правим (S4b).")]
        public void CubicChunkDeleteIsNotSupportedCleanly ()
        {
            string path = TestEnv.WorkPath(nameof(CubicChunkDeleteIsNotSupportedCleanly), CubicName);
            bool threw = false;
            using (CubicRegionFile rf = new CubicRegionFile(path)) {
                WriteChunk(rf, 0, 0, 1234);

                CubicRegionDataNode node = CubicRegionDataNode.TryCreateFrom(path);
                RegionChunkDataNode chunk = new RegionChunkDataNode(rf, 0, 0);
                node.Nodes.Add(chunk);

                Assert.True(chunk.CanDeleteNode, "узел объявляет возможность удаления чанка");
                try {
                    chunk.DeleteNode();
                } catch (NullReferenceException) {
                    threw = true;
                }
                Assert.False(threw, "DeleteNode() чанка cubic-региона не должен бросать NullReferenceException");
            }
        }
    }
}
