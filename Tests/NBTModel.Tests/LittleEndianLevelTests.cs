using System;
using System.IO;
using NBTExplorer.Model;
using Substrate.Core;
using Substrate.Nbt;

// S21: `examples/level.dat` — MC PE нового поколения (little-endian NBT): открытие через
// модель `NbtFileDataNode` (детект формата в `ReadDocumentTree`: BE невалиден/пуст →
// `NbtLittleEndianReader`), канон LE-формата — журнал `.tmp\s12b-status.txt`, блок S21 шаг 1
// (заголовок 8 B: u32 LE 10 + u32 LE 3029; 8 + 3029 = 3037 = fileLength; root compound
// «»; 116 top-level ключей; Difficulty = TAG_Int 2; LevelName = «Мой мир»; DataVersion
// отсутствует — PE-аналог lastOpenedWithVersion TAG_List[5] INT).
//
// ДЕВИАЦИЯ фикстуры (зафиксирована в журнале S21 шаг 0): файл НЕ добавлен в
// `Tests\Fixtures\Substrate.Tests\` — манифест FIXTURES.md и константы FixtureIntegrityTests
// (25 файлов / 174 645 B / NBT-корпус 20) захардкожены, 26-й файл сломал бы существующие
// тесты (запрет спеки «Существующие 92 теста НЕ должны измениться»). Тест берёт копию
// `RepoRoot\examples\level.dat` в рабочую директорию; исходный пример — только чтение.
//
// Дифференциал с легаси-бинарём (References\Substrate.dll) для формата НЕ ПРИМЕНИМ —
// легаси не знает LE-формат (разбирает как пустой root / отказ) — тест ниже фиксирует.

namespace NBTExplorer.Tests
{
    public class LittleEndianLevelTests
    {
        private const string PeLevelRel = @"examples\level.dat";
        private const long PeLevelBytes = 3037;
        private const string PeLevelSha = "727123401BBBB7BB00F206668A3F6530A42711F84DF79F571728299CA259CE8F";
        private const int TopLevelKeys = 116;
        private const string BeLevelRel = "1_8_3-survival/level.dat";

        // Копия примера в рабочую директорию (исходник — только чтение, sha256 сверяется ДО).
        private static string PeCopy (string owner)
        {
            string src = Path.Combine(TestEnv.RepoRoot, PeLevelRel);
            Assert.True(File.Exists(src), "пример в репозитории: " + src);
            Assert.AreEqual(PeLevelBytes, new FileInfo(src).Length, "размер examples/level.dat");
            Assert.AreEqual(PeLevelSha, TestEnv.Sha256(src), "sha256 examples/level.dat ДО теста");

            string dst = TestEnv.WorkPath(owner, "level_pe.dat");
            File.Copy(src, dst, true);
            return dst;
        }

        [Test("LE level.dat открывается моделью полностью: TryCreateFrom + Expand = 116 top-level ключей, файл не мутируется")]
        public void PeLevelDat_ModelOpensFully ()
        {
            string copy = PeCopy(nameof(PeLevelDat_ModelOpensFully));

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(node, "TryCreateFrom(level_pe.dat) — LE-детект сработал");

            node.Expand();
            Assert.AreEqual(TopLevelKeys, node.Nodes.Count, "top-level ключей после Expand");
            Assert.True(node.NodeDisplay.Contains(TopLevelKeys + " entries"),
                "NodeDisplay со счётчиком записей: " + node.NodeDisplay);

            // открытие только для чтения: копия побайтово не изменилась
            Assert.AreEqual(PeLevelSha, TestEnv.Sha256(copy), "копия файла не мутировалась при открытии");
        }

        [Test("key facts LE-канона: Difficulty=INT 2, GameType=INT 0, LevelName=«Мой мир», Time/currentTick=LONG 1175, RandomSeed=LONG, списки версий INT[5], compounds abilities=16/experiments=2/world_policies=0, DataVersion и Data ОТСУТСТВУЮТ")]
        public void PeLevelDat_KeyFacts ()
        {
            string copy = PeCopy(nameof(PeLevelDat_KeyFacts));
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(node, "TryCreateFrom(level_pe.dat)");
            node.Expand();

            // Difficulty = TAG_Int 2
            Assert.AreEqual(TagType.TAG_INT, ModelApi.TagTypeOf(node, "Difficulty"), "Difficulty — тип");
            Assert.AreEqual(2, ((TagDataNode)ModelApi.Find(node, "Difficulty")).Tag.ToTagInt().Data, "Difficulty — значение");

            // GameType = TAG_Int 0
            Assert.AreEqual(TagType.TAG_INT, ModelApi.TagTypeOf(node, "GameType"), "GameType — тип");
            Assert.AreEqual(0, ((TagDataNode)ModelApi.Find(node, "GameType")).Tag.ToTagInt().Data, "GameType — значение");

            // LevelName = TAG_String «Мой мир» (UTF-8, 13 байт в файле)
            Assert.AreEqual(TagType.TAG_STRING, ModelApi.TagTypeOf(node, "LevelName"), "LevelName — тип");
            Assert.AreEqual("Мой мир", ((TagDataNode)ModelApi.Find(node, "LevelName")).Tag.ToTagString().Data, "LevelName — значение");

            // Time и currentTick = TAG_Long 1175
            Assert.AreEqual(TagType.TAG_LONG, ModelApi.TagTypeOf(node, "Time"), "Time — тип");
            Assert.AreEqual(1175L, ((TagDataNode)ModelApi.Find(node, "Time")).Tag.ToTagLong().Data, "Time — значение");
            Assert.AreEqual(TagType.TAG_LONG, ModelApi.TagTypeOf(node, "currentTick"), "currentTick — тип");
            Assert.AreEqual(1175L, ((TagDataNode)ModelApi.Find(node, "currentTick")).Tag.ToTagLong().Data, "currentTick — значение");

            // RandomSeed = TAG_Long 7862783945558564080; worldStartCount = TAG_Long 4294967294
            Assert.AreEqual(7862783945558564080L, ((TagDataNode)ModelApi.Find(node, "RandomSeed")).Tag.ToTagLong().Data, "RandomSeed — значение");
            Assert.AreEqual(4294967294L, ((TagDataNode)ModelApi.Find(node, "worldStartCount")).Tag.ToTagLong().Data, "worldStartCount — значение");

            // BiomeOverride = TAG_String "minecraft:"
            Assert.AreEqual("minecraft:", ((TagDataNode)ModelApi.Find(node, "BiomeOverride")).Tag.ToTagString().Data, "BiomeOverride — значение");

            // lastOpenedWithVersion = TAG_List[5] из TAG_Int [1,26,44,3,0] (PE-аналог DataVersion)
            Assert.AreEqual(TagType.TAG_LIST, ModelApi.TagTypeOf(node, "lastOpenedWithVersion"), "lastOpenedWithVersion — тип");
            TagNodeList lastOpened = ((TagDataNode)ModelApi.Find(node, "lastOpenedWithVersion")).Tag.ToTagList();
            Assert.AreEqual(5, lastOpened.Count, "lastOpenedWithVersion — число элементов");
            Assert.AreEqual((int)TagType.TAG_INT, (int)lastOpened.ValueType, "lastOpenedWithVersion — тип элементов");
            int[] lastOpenedExpected = { 1, 26, 44, 3, 0 };
            for (int i = 0; i < lastOpenedExpected.Length; i++)
                Assert.AreEqual(lastOpenedExpected[i], lastOpened[i].ToTagInt().Data, "lastOpenedWithVersion[" + i + "]");

            // MinimumCompatibleClientVersion = TAG_List[5] из TAG_Int [1,26,40,0,0]
            TagNodeList minCompat = ((TagDataNode)ModelApi.Find(node, "MinimumCompatibleClientVersion")).Tag.ToTagList();
            Assert.AreEqual(5, minCompat.Count, "MinimumCompatibleClientVersion — число элементов");
            int[] minCompatExpected = { 1, 26, 40, 0, 0 };
            for (int i = 0; i < minCompatExpected.Length; i++)
                Assert.AreEqual(minCompatExpected[i], minCompat[i].ToTagInt().Data, "MinimumCompatibleClientVersion[" + i + "]");

            // вложенные компаунды: abilities = 16, experiments = 2, world_policies = 0
            Assert.AreEqual(16, ModelApi.ChildCount(node, "abilities"), "abilities — записей");
            Assert.AreEqual(2, ModelApi.ChildCount(node, "experiments"), "experiments — записей");
            Assert.AreEqual(0, ModelApi.ChildCount(node, "world_policies"), "world_policies — записей");

            // DataVersion ОТСУТСТВУЕТ; layout PE — теги ПРЯМО в root (компаунда Data нет)
            Assert.False(ModelApi.HasChild(node, "DataVersion"), "DataVersion отсутствует (PE-формат)");
            Assert.False(ModelApi.HasChild(node, "Data"), "компаунд Data отсутствует (layout PE)");
        }

        [Test("re-read equality: два свежих открытия + Release/Expand того же экземпляра — канонический дамп идентичен")]
        public void PeLevelDat_RereadEquality ()
        {
            string copy = PeCopy(nameof(PeLevelDat_RereadEquality));

            NbtFileDataNode first = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(first, "первое открытие");
            first.Expand();
            string dumpFirst = ModelApi.RootDump(first);

            NbtFileDataNode second = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(second, "второе (свежее) открытие");
            second.Expand();
            Assert.AreEqual(dumpFirst, ModelApi.RootDump(second), "дампы двух свежих открытий");

            // Release → Expand того же экземпляра: ExpandCore перечитывает файл через тот же
            // детект формата (S21 ReadDocumentTree) — дамп должен совпасть
            first.Release();
            first.Expand();
            Assert.AreEqual(dumpFirst, ModelApi.RootDump(first), "дамп после Release/Expand (перечитывание)");
        }

        [Test("BE-разбор LE-файла (Substrate NbtTree, None) даёт ПУСТОЙ root — «0 entries» до S21; триггер LE-попытки")]
        public void PeLevelDat_BeParseYieldsEmptyRoot ()
        {
            string copy = PeCopy(nameof(PeLevelDat_BeParseYieldsEmptyRoot));

            NBTFile file = new NBTFile(copy);
            NbtTree tree = new NbtTree();
            tree.ReadFrom(file.GetDataInputStream(CompressionType.None));

            // канон BE-разбора LE-файла: type@0 = 0x0A (compound), nameLen@1..2 = 0x0000,
            // байт@3 = 0x00 = TAG_END → пустой компаунд (НЕ исключение — поэтому гейт
            // детекта S21 трактует пустой BE-root как «BE невалиден»)
            Assert.NotNull(tree.Root, "BE-разбор LE-файла не бросает исключение (root non-null)");
            Assert.AreEqual(0, tree.Root.Count, "BE-root пуст («0 entries» — симптом до S21)");
        }

        [Test("BE-фикстуры НЕ детектируются как LE: gzip-фикстура 1_8_3 — LE-ридер null; модель открывает её как BE (Data = 36 entries)")]
        public void PeLevelDat_BeFixtureNotDetectedAsLittleEndian ()
        {
            string be = TestEnv.FixturePath(BeLevelRel);
            Assert.True(File.Exists(be), "BE-фикстура на месте: " + be);

            Assert.IsNull(NbtLittleEndianReader.TryReadFile(be),
                "gzip-BE фикстура: LE-ридер = null (гейт заголовка: u32 LE@4 + 8 != длина файла)");

            // модель по-прежнему открывает BE-фикстуру каноническим BE-путём (без LE-ветки)
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(be);
            Assert.NotNull(node, "TryCreateFrom(BE-фикстуры)");
            node.Expand();
            Assert.NotNull(ModelApi.Find(node, "Data"), "BE-фикстура: компаунд Data на месте");
            Assert.AreEqual(36, ModelApi.ChildCount(node, "Data"), "BE-фикстура: Data = 36 записей (канон до S21)");
        }

        [Test("дифференциал с легаси НЕПРИМЕНИМ (фиксация): легаси разбирает LE-файл как пустой root (None) / отказ (GZip)")]
        public void PeLevelDat_LegacyDifferentialNotApplicable ()
        {
            string copy = PeCopy(nameof(PeLevelDat_LegacyDifferentialNotApplicable));

            using (LegacySubstrate legacy = LegacySubstrate.Load()) {
                object tree;
                string rootName;

                // None: легаси НЕ бросает — разбирает LE-файл как пустой компаунд
                // (тот же BE-канон, что и у порта: type@0=0x0A, nameLen=0, TAG_END@3)
                bool okNone = legacy.TryReadTree(copy, "None", out tree, out rootName);
                Assert.True(okNone, "легаси None: файл «разобран» (как пустой root — без исключения)");
                Assert.AreEqual("C:0:", legacy.Dump(legacy.RootOf(tree)),
                    "легаси None: root пуст («C:0:») — легаси не знает LE-формат");

                // GZip: отказ (поток не gzip)
                bool okGzip = legacy.TryReadTree(copy, "GZip", out tree, out rootName);
                Assert.False(okGzip, "легаси GZip: отказ");
            }

            // ВЫВОД (фиксация для журнала/отчёта): wire-дифференциал порта vs легаси для
            // LE-формата НЕПРИМЕНИМ — легаси-бинарь (References\Substrate.dll, net2.0)
            // знает только BE NBT; корректность LE-разбора доказана полным разбором до EOF
            // (прототип S21 + зонд s21probe) и re-read equality модели, а не дифференциалом.
        }
    }
}