using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NBTExplorer.Model;

// Целостность фикстур: манифест Tests/Fixtures/FIXTURES.md (размер + sha256 каждого файла),
// читаемость, и негативные контрольные точки (session.lock и мусор не должны открываться как NBT).

namespace NBTExplorer.Tests
{
    public class FixtureIntegrityTests
    {
        private const int FixtureFileCount = 25;
        private const long FixtureTotalBytes = 174645;
        private const int NbtCorpusCount = 20;

        [Test("все 25 файлов фикстур описаны в манифесте и совпадают по размеру и sha256")]
        public void ManifestMatchesDiskByteForByte ()
        {
            List<FixtureRow> rows = TestEnv.Manifest();
            Assert.AreEqual(FixtureFileCount, rows.Count, "число строк манифеста " + TestEnv.FixturesDoc);
            Assert.AreEqual(FixtureTotalBytes, rows.Sum(r => r.Size), "суммарный размер фикстур, указанных в манифесте");

            int checkedFiles;
            List<string> problems = TestEnv.VerifyFixtures(out checkedFiles);
            Assert.AreEqual(FixtureFileCount, checkedFiles, "число проверенных файлов");
            Assert.AreEqual("", string.Join(" | ", problems), "расхождения фикстур с манифестом");

            List<string> disk = TestEnv.DiskFixtures();
            Assert.AreEqual(FixtureFileCount, disk.Count, "число файлов на диске под " + TestEnv.FixturesRoot);
            Assert.AreEqual(FixtureTotalBytes, disk.Select(p => new FileInfo(TestEnv.FixturePath(p)).Length).Sum(), "суммарный размер фикстур на диске");
        }

        [Test("каждый файл фикстуры открывается и читается целиком")]
        public void EveryFixtureIsReadable ()
        {
            foreach (string rel in TestEnv.DiskFixtures()) {
                string full = TestEnv.FixturePath(rel);
                byte[] data;
                using (FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (MemoryStream ms = new MemoryStream()) {
                    fs.CopyTo(ms);
                    data = ms.ToArray();
                }
                Assert.True(data.Length > 0, rel + " — пустой файл");
                Assert.AreEqual(new FileInfo(full).Length, (long)data.Length, rel + " — прочитано байт");
            }
        }

        [Test("4 session.lock не являются NBT: SupportedNamePattern=false и TryCreateFrom=null")]
        public void SessionLockIsNotNbt ()
        {
            List<string> locks = TestEnv.DiskFixtures().Where(p => p.EndsWith("session.lock", StringComparison.Ordinal)).ToList();
            Assert.Sequence(new[] {
                "1_6_4-survival/session.lock",
                "1_7_10-survival/session.lock",
                "1_8_3-survival/session.lock",
                "1_8_7-survival/session.lock",
            }, locks, "набор session.lock");

            foreach (string rel in locks) {
                string full = TestEnv.FixturePath(rel);
                Assert.AreEqual(8L, new FileInfo(full).Length, rel + " — размер lock-файла");
                Assert.False(NbtFileDataNode.SupportedNamePattern(full), rel + " — маска NBT-имени не должна совпадать");
                Assert.IsNull(NbtFileDataNode.TryCreateFrom(full), rel + " — NbtFileDataNode.TryCreateFrom");
                Assert.IsNull(NbtFileDataNode.TryCreateFrom(TestEnv.WorkCopy(nameof(SessionLockIsNotNbt), rel)),
                    rel + " — TryCreateFrom на копии в workdir");
            }
        }

        [Test("мусорный и пустой файлы не парсятся как NBT")]
        public void GarbageFileIsNotNbt ()
        {
            string junk = TestEnv.WorkPath(nameof(GarbageFileIsNotNbt), "junk.dat");
            File.WriteAllText(junk, "this is not an NBT stream at all\r\n");
            Assert.True(ModelApi.IsGzipFile(junk) == false, junk + " — не gzip");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(junk), "TryCreateFrom(мусор, текстовые байты)");

            string empty = TestEnv.WorkPath(nameof(GarbageFileIsNotNbt), "empty.dat");
            File.WriteAllBytes(empty, new byte[0]);
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(empty), "TryCreateFrom(пустой файл)");

            // валидный gzip, но не NBT-поток
            string gz = TestEnv.WorkPath(nameof(GarbageFileIsNotNbt), "gzip-but-not-nbt.dat");
            using (FileStream fs = new FileStream(gz, FileMode.Create, FileAccess.Write))
            using (System.IO.Compression.GZipStream outStream = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Compress))
            using (StreamWriter w = new StreamWriter(outStream))
                w.Write("plain text inside gzip");
            Assert.True(ModelApi.IsGzipFile(gz), gz + " — gzip-магическая пара");
            Assert.IsNull(NbtFileDataNode.TryCreateFrom(gz), "TryCreateFrom(gzip с текстом)");
        }

        [Test("корпус NBT-фикстур = ровно 20 файлов; region-файл не является NBT")]
        public void NbtCorpusIsExactly20Files ()
        {
            List<string> corpus = TestEnv.NbtCorpus();
            Assert.AreEqual(NbtCorpusCount, corpus.Count, "число файлов, подходящих под маску NBT " +
                "(NbtFileDataNode.SupportedNamePattern)");

            Assert.AreEqual(4, corpus.Count(p => p.EndsWith("/level.dat", StringComparison.Ordinal)), "level.dat в корпусе");
            Assert.AreEqual(4, corpus.Count(p => p.EndsWith("/level.dat_old", StringComparison.Ordinal)), "level.dat_old в корпусе");
            Assert.AreEqual(4, corpus.Count(p => p.EndsWith("/level.dat_mcr", StringComparison.Ordinal)), "level.dat_mcr в корпусе");
            Assert.AreEqual(8, corpus.Count(p => p.Contains("/data/")), "data/*.dat в корпусе");

            string region = "1_7_10-survival/region/r.0.0.mca";
            Assert.False(corpus.Contains(region), region + " — не должен попадать в NBT-корпус");
            Assert.False(NbtFileDataNode.SupportedNamePattern(TestEnv.FixturePath(region)), region + " — маска NBT");
            Assert.True(RegionFileDataNode.SupportedNamePattern(TestEnv.FixturePath(region)), region + " — маска region");

            foreach (string rel in corpus)
                Assert.NotNull(NbtFileDataNode.TryCreateFrom(TestEnv.FixturePath(rel)), "TryCreateFrom(" + rel + ")");
        }
    }
}
