using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NBTExplorer.Model;
using Substrate.Core;
using Substrate.Nbt;

// Round-trip через модель: открыть фикстуру NbtFileDataNode → Expand → прочитать фактические
// значения → смутить ТЕГИ через публичный API модели (edit int / add string+compound / delete /
// rename, всё через делегаты NBTModel.Interop.FormRegistry) → Save() → перечитать свежим
// экземпляром → дождаться мутаций, неизменности нетронутых поддеревьев (канонический дамп) и
// валидности gzip-обёртки. Исходная фикстура при этом обязана остаться байтово целой.

namespace NBTExplorer.Tests
{
    public class NbtFileRoundTripTests
    {
        private class LevelFacts
        {
            public string Rel;
            public int DataEntries;
            public int GameRulesEntries;
            public int PlayerEntries;      // -1 — не проверять (в level.dat_mcr блока Player нет)
            public string LevelName;
            public int GameType;
            public int Version;            // тег `version` (TAG_Int); составного Version/Id в этих фикстурах нет
            public int SpawnX;
            public int SpawnY;
            public int SpawnZ;
            public long LastPlayed;
            public string[] UntouchedPath;
        }

        [Test("round-trip 1_6_4-survival/level.dat: 24 entries в Data, LevelName/Spawn/version/LastPlayed + все 4 мутации")]
        public void LevelDat_1_6_4_RoundTrip ()
        {
            RoundTripLevel(new LevelFacts {
                Rel = "1_6_4-survival/level.dat",
                DataEntries = 24,
                GameRulesEntries = 9,
                PlayerEntries = 34,
                LevelName = "1.6.4-survival",
                GameType = 0,
                Version = 19133,
                SpawnX = 36,
                SpawnY = 64,
                SpawnZ = 252,
                LastPlayed = 1428128291671L,
                UntouchedPath = new[] { "Data", "Player" },
            }, "LevelDat_1_6_4_RoundTrip");
        }

        [Test("round-trip 1_7_10-survival/level.dat: SpawnX=-188, SpawnZ=252, LastPlayed=1428128186324")]
        public void LevelDat_1_7_10_RoundTrip ()
        {
            RoundTripLevel(new LevelFacts {
                Rel = "1_7_10-survival/level.dat",
                DataEntries = 24,
                GameRulesEntries = 9,
                PlayerEntries = 34,
                LevelName = "1.7.10-survival",
                GameType = 0,
                Version = 19133,
                SpawnX = -188,
                SpawnY = 64,
                SpawnZ = 252,
                LastPlayed = 1428128186324L,
                UntouchedPath = new[] { "Data", "Player" },
            }, "LevelDat_1_7_10_RoundTrip");
        }

        [Test("round-trip 1_8_3-survival/level.dat: 36 entries в Data, 15 гейлеров, Difficulty=2, BorderDamagePerBlock=0.2")]
        public void LevelDat_1_8_3_RoundTrip ()
        {
            LevelFacts f = new LevelFacts {
                Rel = "1_8_3-survival/level.dat",
                DataEntries = 36,
                GameRulesEntries = 15,
                PlayerEntries = 35,
                LevelName = "1.8.3-survival",
                GameType = 0,
                Version = 19133,
                SpawnX = 200,
                SpawnY = 64,
                SpawnZ = 256,
                LastPlayed = 1428128499967L,
                UntouchedPath = new[] { "Data", "Player" },
            };
            RoundTripLevel(f, "LevelDat_1_8_3_RoundTrip");

            // дополнительные конкретные значения 1.8-формата на свежей копии
            string copy = TestEnv.WorkCopy("LevelDat_1_8_3_RoundTrip", f.Rel);
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            node.Expand();
            Assert.AreEqual<byte>(2, (byte)((TagNodeByte)((TagDataNode)ModelApi.Find(node, "Data", "Difficulty")).Tag).Data, "Data/Difficulty");
            Assert.AreEqual<byte>(0, (byte)((TagNodeByte)((TagDataNode)ModelApi.Find(node, "Data", "DifficultyLocked")).Tag).Data, "Data/DifficultyLocked");
            Assert.AreNear(0.2, (double)((TagNodeDouble)((TagDataNode)ModelApi.Find(node, "Data", "BorderDamagePerBlock")).Tag).Data, 1e-12, "Data/BorderDamagePerBlock");
            Assert.AreNear(60000000.0, (double)((TagNodeDouble)((TagDataNode)ModelApi.Find(node, "Data", "BorderSize")).Tag).Data, 1e-6, "Data/BorderSize");
        }

        [Test("round-trip 1_8_7-survival/level.dat: LevelName=1.8.7_survival (подчёркивание), SpawnX=216, Time=1907")]
        public void LevelDat_1_8_7_RoundTrip ()
        {
            LevelFacts f = new LevelFacts {
                Rel = "1_8_7-survival/level.dat",
                DataEntries = 36,
                GameRulesEntries = 15,
                PlayerEntries = 35,
                LevelName = "1.8.7_survival",
                GameType = 0,
                Version = 19133,
                SpawnX = 216,
                SpawnY = 64,
                SpawnZ = 256,
                LastPlayed = 1436041818608L,
                UntouchedPath = new[] { "Data", "Player" },
            };
            RoundTripLevel(f, "LevelDat_1_8_7_RoundTrip");

            string copy = TestEnv.WorkCopy("LevelDat_1_8_7_RoundTrip", f.Rel);
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            node.Expand();
            Assert.AreEqual("Time: 1907", ModelApi.Display(node, "Data", "Time"), "Data/Time");
            Assert.AreEqual("RandomSeed: 513649004321866851", ModelApi.Display(node, "Data", "RandomSeed"), "Data/RandomSeed");
        }

        [Test("round-trip 1_6_4-survival/level.dat_old: маска имени и Save() не зависят от имени файла (отличие от level.dat — только LastPlayed)")]
        public void LevelDatOld_1_6_4_RoundTrip ()
        {
            LevelFacts f = new LevelFacts {
                Rel = "1_6_4-survival/level.dat_old",
                DataEntries = 24,
                GameRulesEntries = 9,
                PlayerEntries = -1,
                LevelName = "1.6.4-survival",
                GameType = 0,
                Version = 19133,
                SpawnX = 36,
                SpawnY = 64,
                SpawnZ = 252,
                LastPlayed = 1428128289784L,
                UntouchedPath = new[] { "Data", "GameRules" },
            };
            Assert.True(NbtFileDataNode.SupportedNamePattern(TestEnv.FixturePath(f.Rel)), f.Rel + " — расширение из маски модели");
            RoundTripLevel(f, "LevelDatOld_1_6_4_RoundTrip");

            // level.dat_old — та же копия мира: после round-trip без изменений его дамп совпадает с исходником,
            // а Data/Player и Data/GameRules идентичны level.dat (кроме LastPlayed)
            string oldCopy = TestEnv.WorkCopy("LevelDatOld_1_6_4_RoundTrip.dump", f.Rel);
            string levCopy = TestEnv.WorkCopy("LevelDatOld_1_6_4_RoundTrip.dump", "1_6_4-survival/level.dat");
            string dOld = Canon.Dump(RawTree(oldCopy).Root.ToTagCompound()["Data"]);
            string dLev = Canon.Dump(RawTree(levCopy).Root.ToTagCompound()["Data"]);
            Assert.True(dOld.Length > 1500, "дамп Data слишком короткий: " + dOld.Length + " символов (ожидалось > 1500)");
            Assert.AreEqual(dOld.Replace("l:1428128289784", "l:1428128291671"), dLev,
                "Data/level.dat_old и Data/level.dat отличаются только LastPlayed");
        }

        [Test("round-trip 1_6_4-survival/level.dat_mcr: 23 entries, initialized=0, спавн обнулён, version=0, LevelName=1_6_4-survival")]
        public void LevelDatMcr_1_6_4_RoundTrip ()
        {
            LevelFacts f = new LevelFacts {
                Rel = "1_6_4-survival/level.dat_mcr",
                DataEntries = 23,
                GameRulesEntries = 9,
                PlayerEntries = -1,
                LevelName = "1_6_4-survival",
                GameType = 0,
                Version = 0,
                SpawnX = 0,
                SpawnY = 0,
                SpawnZ = 0,
                LastPlayed = 1428128260772L,
                UntouchedPath = new[] { "Data", "GameRules" },
            };
            Assert.True(NbtFileDataNode.SupportedNamePattern(TestEnv.FixturePath(f.Rel)), f.Rel + " — расширение dat_mcr из маски модели");
            RoundTripLevel(f, "LevelDatMcr_1_6_4_RoundTrip");

            string copy = TestEnv.WorkCopy("LevelDatMcr_1_6_4_RoundTrip", f.Rel);
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            node.Expand();
            Assert.AreEqual("initialized: 0", ModelApi.Display(node, "Data", "initialized"), "Data/initialized в mcr-снимке");
            Assert.False(ModelApi.HasChild(node, "Data", "Player"), "в mcr-снимке нет блока Player");
        }

        [Test("round-trip 1_8_3-survival/data/Mineshaft.dat: ключи compound вида [10,33], мутации внутри Features, нетронутый [26,-5] идентичен")]
        public void MineshaftDat_1_8_3_RoundTrip ()
        {
            const string rel = "1_8_3-survival/data/Mineshaft.dat";
            const string owner = "MineshaftDat_1_8_3_RoundTrip";
            string shaBefore = TestEnv.ManifestSha(rel);
            string copy = TestEnv.WorkCopy(owner, rel);

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(node, "TryCreateFrom(" + rel + ")");
            Assert.AreEqual("Mineshaft.dat", node.NodeDisplay, "NodeDisplay до Expand");
            node.Expand();
            Assert.AreEqual("Mineshaft.dat [1 entries]", node.NodeDisplay, "NodeDisplay после Expand (имени корневого compound нет)");

            Assert.AreEqual("data: 1 entry", ModelApi.Display(node, "data"), "корневой compound");
            Assert.Sequence(new[] { "Features" }, ModelApi.ChildNames(node, "data"), "дети data");
            Assert.Sequence(new[] { "[10,33]", "[21,19]", "[26,-5]", "[31,33]" },
                ModelApi.ChildNames(node, "data", "Features"), "ключи Features");

            Assert.AreEqual("ChunkX: 10", ModelApi.Display(node, "data", "Features", "[10,33]", "ChunkX"), "Features/[10,33]/ChunkX");
            Assert.AreEqual("id: Mineshaft", ModelApi.Display(node, "data", "Features", "[10,33]", "id"), "Features/[10,33]/id");
            Assert.AreEqual("Children: 88 entries", ModelApi.Display(node, "data", "Features", "[10,33]", "Children"), "Features/[10,33]/Children");
            Assert.AreEqual("BB: 6 integers", ModelApi.Display(node, "data", "Features", "[10,33]", "BB"), "Features/[10,33]/BB (TAG_Int_Array)");
            Assert.AreEqual(TagType.TAG_INT_ARRAY, ModelApi.TagTypeOf(node, "data", "Features", "[10,33]", "BB"), "тип BB");
            Assert.Sequence(new[] { "BB", "Children", "ChunkX", "ChunkZ", "id" },
                ModelApi.ChildNames(node, "data", "Features", "[21,19]"), "состав feature [21,19]");

            string untouchedBefore = ModelApi.DumpOf(node, "data", "Features", "[26,-5]");

            TagDataNode.Container features = (TagDataNode.Container)ModelApi.Find(node, "data", "Features");
            TagDataNode.Container dataNode = (TagDataNode.Container)ModelApi.Find(node, "data");
            Assert.AreEqual(4, features.TagCount, "data/Features — число feature-записей до мутаций");

            Assert.True(ModelApi.EditScalar(ModelApi.Find(node, "data", "Features", "[10,33]", "ChunkX"), 4242), "edit ChunkX");
            Assert.True(ModelApi.AddTag(dataNode, TagType.TAG_STRING, "ZZProbeTag", new TagNodeString("probe-added")), "add string в data");
            Assert.False(ModelApi.AddTag(dataNode, TagType.TAG_STRING, "ZZProbeTag", new TagNodeString("dup")), "повторное имя в data запрещено формой CreateTag");
            Assert.True(ModelApi.Delete(ModelApi.Find(node, "data", "Features", "[10,33]", "id")), "delete feature id");
            Assert.True(ModelApi.RenameTo(ModelApi.Find(node, "data", "Features", "[21,19]", "ChunkZ"), "ChunkZRename"), "rename ChunkZ");

            Assert.True(node.IsModified, "флаг IsModified после мутаций");
            node.Save();
            node.Release();

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(again, "повторное открытие сохранённого файла");
            again.Expand();
            Assert.AreEqual("data: 2 entries", ModelApi.Display(again, "data"), "после save: data получил ещё один тег");
            Assert.AreEqual("ChunkX: 4242", ModelApi.Display(again, "data", "Features", "[10,33]", "ChunkX"), "мутация int видна после перезаписи");
            Assert.False(ModelApi.HasChild(again, "data", "Features", "[10,33]", "id"), "удалённый тег исчез");
            Assert.AreEqual("ChunkZRename: 19", ModelApi.Display(again, "data", "Features", "[21,19]", "ChunkZRename"), "переименованный тег сохранил значение");
            Assert.False(ModelApi.HasChild(again, "data", "Features", "[21,19]", "ChunkZ"), "старое имя исчезло");
            Assert.AreEqual("ZZProbeTag: probe-added", ModelApi.Display(again, "data", "ZZProbeTag"), "добавленный string-тег");
            Assert.AreEqual(untouchedBefore, ModelApi.DumpOf(again, "data", "Features", "[26,-5]"), "нетронутая feature [26,-5] идентична по каноническому дампу");
            Assert.AreEqual("BB: 6 integers", ModelApi.Display(again, "data", "Features", "[10,33]", "BB"), "int-массив выжил после round-trip");

            AssertGzipStillValid(copy, again);
            Assert.AreEqual(shaBefore, TestEnv.Sha256(TestEnv.FixturePath(rel)), "исходная фикстура не изменена");
        }

        [Test("round-trip 1_8_3-survival/data/villages.dat: Tick=717, пустой Villages; add compound + string, delete, rename")]
        public void VillagesDat_1_8_3_RoundTrip ()
        {
            const string rel = "1_8_3-survival/data/villages.dat";
            const string owner = "VillagesDat_1_8_3_RoundTrip";
            string shaBefore = TestEnv.ManifestSha(rel);
            string copy = TestEnv.WorkCopy(owner, rel);

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(node, "TryCreateFrom(" + rel + ")");
            node.Expand();
            Assert.AreEqual("data: 2 entries", ModelApi.Display(node, "data"), "корневой compound");
            Assert.Sequence(new[] { "Tick", "Villages" }, ModelApi.ChildNames(node, "data"), "дети data");
            Assert.AreEqual("Tick: 717", ModelApi.Display(node, "data", "Tick"), "data/Tick");
            Assert.AreEqual("Villages: 0 entries", ModelApi.Display(node, "data", "Villages"), "data/Villages (пустой TAG_List)");
            Assert.AreEqual(TagType.TAG_LIST, ModelApi.TagTypeOf(node, "data", "Villages"), "тип Villages");

            TagDataNode.Container data = (TagDataNode.Container)ModelApi.Find(node, "data");
            Assert.True(ModelApi.EditScalar(ModelApi.Find(node, "data", "Tick"), 424242), "edit Tick");
            Assert.True(ModelApi.RenameTo(ModelApi.Find(node, "data", "Tick"), "TickRenamed"), "rename Tick");
            Assert.True(ModelApi.AddTag(data, TagType.TAG_COMPOUND, "ZZBox", new TagNodeCompound()), "add compound в data");
            TagDataNode.Container zzbox = (TagDataNode.Container)ModelApi.Find(node, "data", "ZZBox");
            Assert.True(ModelApi.AddTag(zzbox, TagType.TAG_STRING, "Inner", new TagNodeString("in")), "add string внутрь добавленного compound");
            Assert.True(ModelApi.Delete(ModelApi.Find(node, "data", "Villages")), "delete Villages");

            node.Save();
            node.Release();

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
            again.Expand();
            Assert.AreEqual("data: 2 entries", ModelApi.Display(again, "data"), "состав data после round-trip (2 удалено/переименовано, 1 добавлено)");
            Assert.Sequence(new[] { "TickRenamed", "ZZBox" },
                ModelApi.ChildNames(again, "data"), "точный набор тегов data (Villages удалён, Tick переименован, ZZBox добавлен)");
            Assert.AreEqual("TickRenamed: 424242", ModelApi.Display(again, "data", "TickRenamed"), "edit+rename видны после перезаписи");
            Assert.False(ModelApi.HasChild(again, "data", "Tick"), "старое имя Tick исчезло");
            Assert.False(ModelApi.HasChild(again, "data", "Villages"), "удалённый список исчез");
            Assert.AreEqual("Inner: in", ModelApi.Display(again, "data", "ZZBox", "Inner"), "вложенный тег добавленного compound");
            Assert.AreEqual("ZZBox: 1 entry", ModelApi.Display(again, "data", "ZZBox"), "счётчик добавленного compound");

            AssertGzipStillValid(copy, again);
            Assert.AreEqual(shaBefore, TestEnv.Sha256(TestEnv.FixturePath(rel)), "исходная фикстура не изменена");
        }

        [Test("переименование корневого compound (NbtFileDataNode.RenameNode) сохраняется: NodeDisplay = level.dat [RootRenamed: 1 entries]")]
        public void RootCompoundRenameSurvivesSave ()
        {
            const string rel = "1_8_3-survival/level.dat";
            const string owner = "RootCompoundRenameSurvivesSave";
            string shaBefore = TestEnv.ManifestSha(rel);
            string copy = TestEnv.WorkCopy(owner, rel);

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            node.Expand();
            Assert.AreEqual("level.dat [1 entries]", node.NodeDisplay, "имя корневого compound в этих фикстурах пустое");
            string dataDump = ModelApi.DumpOf(node, "Data");

            Assert.True(node.CanRenameNode, "CanRenameNode у открытого файла");
            Assert.True(ModelApi.RenameTo(node, "RootRenamed"), "RenameNode через FormRegistry.EditString/RenameTag");
            Assert.AreEqual("level.dat [RootRenamed: 1 entries]", node.NodeDisplay, "NodeDisplay после переименования");
            node.Save();
            node.Release();

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
            again.Expand();
            Assert.AreEqual("level.dat [RootRenamed: 1 entries]", again.NodeDisplay, "имя корневого compound перечиталось из файла");
            Assert.AreEqual(dataDump, ModelApi.DumpOf(again, "Data"), "содержимое Data не изменилось от rename");
            Assert.AreEqual(shaBefore, TestEnv.Sha256(TestEnv.FixturePath(rel)), "исходная фикстура не изменена");
        }

        [Test("Save() без мутаций сохраняет канонический дамп всего дерева 1_8_3/level.dat (no-op round-trip)")]
        public void NoOpSavePreservesCanonicalTree ()
        {
            const string rel = "1_8_3-survival/level.dat";
            const string owner = "NoOpSavePreservesCanonicalTree";
            string shaBefore = TestEnv.ManifestSha(rel);
            string originalDump = Canon.Dump(RawTree(TestEnv.FixturePath(rel)).Root);
            string originalName = RawTree(TestEnv.FixturePath(rel)).Name ?? "";

            string copy = TestEnv.WorkCopy(owner, rel);
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            node.Expand();
            Assert.False(node.IsModified, "свежий узел не модифицирован");
            node.Save();
            node.Release();

            NbtTree saved = RawTree(copy);
            Assert.AreEqual(originalDump, Canon.Dump(saved.Root), "канонический дамп дерева после no-op Save");
            Assert.AreEqual(originalName, saved.Name ?? "", "имя корневого compound после no-op Save");
            Assert.True(ModelApi.IsGzipFile(copy), "файл остался gzip");
            Assert.AreEqual(shaBefore, TestEnv.Sha256(TestEnv.FixturePath(rel)), "исходная фикстура не изменена");
        }

        // ---------- общий сценарий для level.dat/level.dat_old/level.dat_mcr ----------

        private void RoundTripLevel (LevelFacts f, string owner)
        {
            string shaBefore = TestEnv.ManifestSha(f.Rel);
            string copy = TestEnv.WorkCopy(owner, f.Rel);

            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(node, "NbtFileDataNode.TryCreateFrom(" + f.Rel + ")");
            Assert.AreEqual(Path.GetFileName(f.Rel), node.NodeDisplay, "NodeDisplay до Expand (дерево ещё не прочитано)");
            Assert.False(node.IsModified, "IsModified до мутаций");
            node.Expand();
            Assert.AreEqual(Path.GetFileName(f.Rel) + " [1 entries]", node.NodeDisplay, "NodeDisplay после Expand (корневой compound без имени)");

            Assert.AreEqual(1, node.Nodes.Count, "число корневых тегов");
            Assert.AreEqual("Data: " + f.DataEntries + ((f.DataEntries == 1) ? " entry" : " entries"),
                ModelApi.Display(node, "Data"), "Data — число тегов");
            Assert.AreEqual("LevelName: " + f.LevelName, ModelApi.Display(node, "Data", "LevelName"), "Data/LevelName");
            Assert.AreEqual("GameType: " + f.GameType, ModelApi.Display(node, "Data", "GameType"), "Data/GameType");
            Assert.AreEqual("version: " + f.Version, ModelApi.Display(node, "Data", "version"), "Data/version (TAG_Int, составного Version/Id в фикстурах нет)");
            Assert.AreEqual("SpawnX: " + f.SpawnX, ModelApi.Display(node, "Data", "SpawnX"), "Data/SpawnX");
            Assert.AreEqual("SpawnY: " + f.SpawnY, ModelApi.Display(node, "Data", "SpawnY"), "Data/SpawnY");
            Assert.AreEqual("SpawnZ: " + f.SpawnZ, ModelApi.Display(node, "Data", "SpawnZ"), "Data/SpawnZ");
            Assert.AreEqual("LastPlayed: " + f.LastPlayed, ModelApi.Display(node, "Data", "LastPlayed"), "Data/LastPlayed");
            Assert.AreEqual(TagType.TAG_INT, ModelApi.TagTypeOf(node, "Data", "SpawnX"), "тип SpawnX");
            Assert.AreEqual(TagType.TAG_LONG, ModelApi.TagTypeOf(node, "Data", "LastPlayed"), "тип LastPlayed");
            Assert.AreEqual(TagType.TAG_STRING, ModelApi.TagTypeOf(node, "Data", "LevelName"), "тип LevelName");
            Assert.AreEqual(f.GameRulesEntries, ModelApi.ChildCount(node, "Data", "GameRules"), "Data/GameRules — число тегов");
            if (f.PlayerEntries >= 0)
                Assert.AreEqual(f.PlayerEntries, ModelApi.ChildCount(node, "Data", "Player"), "Data/Player — число тегов");

            string untouchedBefore = ModelApi.DumpOf(node, f.UntouchedPath);
            string spawnYDump = Canon.Dump(((TagDataNode)ModelApi.Find(node, "Data", "SpawnY")).Tag);

            // 1) изменить int-тег через EditNode + FormRegistry.EditTagScalar
            Assert.True(ModelApi.EditScalar(ModelApi.Find(node, "Data", "SpawnX"), -12345), "EditNode(SpawnX)");
            Assert.AreEqual(-12345, ((TagNodeInt)((TagDataNode)ModelApi.Find(node, "Data", "SpawnX")).Tag).Data, "значение SpawnX в памяти после правки");

            // 2) добавить string-тег через CreateNode + FormRegistry.CreateNode
            TagDataNode.Container data = (TagDataNode.Container)ModelApi.Find(node, "Data");
            Assert.True(ModelApi.AddTag(data, TagType.TAG_STRING, "ZZProbeTag", new TagNodeString("probe-added")), "CreateNode(TAG_STRING)");
            Assert.AreEqual(f.DataEntries + 1, data.TagCount, "TagCount после добавления");
            Assert.False(ModelApi.AddTag(data, TagType.TAG_STRING, "SpawnY", new TagNodeString("dup")), "именованная коллизия отклонена формой CreateTag");
            Assert.AreEqual(f.DataEntries + 1, data.TagCount, "TagCount не изменился от коллизии");

            // 3) удалить тег через DeleteNode
            Assert.True(ModelApi.HasChild(node, "Data", "SizeOnDisk"), "SizeOnDisk присутствует до удаления");
            Assert.True(ModelApi.Delete(ModelApi.Find(node, "Data", "SizeOnDisk")), "DeleteNode(SizeOnDisk)");
            Assert.AreEqual(f.DataEntries, data.TagCount, "TagCount после добавления и удаления");

            // 4) переименовать тег через RenameNode + FormRegistry.EditString/RenameTag
            Assert.True(ModelApi.RenameTo(ModelApi.Find(node, "Data", "GameType"), "GameTypeRenamed"), "RenameNode(GameType)");
            Assert.False(ModelApi.RenameTo(ModelApi.Find(node, "Data", "SpawnY"), "SpawnX"), "rename в занятое имя отклонён");

            Assert.True(node.IsModified, "IsModified после мутаций");
            node.Save();
            node.Release();

            // перечитывание свежим экземпляром
            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(again, "повторное открытие сохранённой копии");
            again.Expand();
            Assert.AreEqual(f.DataEntries, ModelApi.ChildCount(again, "Data"), "число тегов в Data после round-trip (1 удалён, 1 добавлен)");
            Assert.AreEqual("SpawnX: -12345", ModelApi.Display(again, "Data", "SpawnX"), "правка int видна в перечитанном файле");
            Assert.AreEqual("GameTypeRenamed: " + f.GameType, ModelApi.Display(again, "Data", "GameTypeRenamed"), "переименованный тег носит старое значение");
            Assert.False(ModelApi.HasChild(again, "Data", "GameType"), "старое имя GameType исчезло");
            Assert.False(ModelApi.HasChild(again, "Data", "SizeOnDisk"), "удалённый тег исчез из файла");
            Assert.AreEqual("ZZProbeTag: probe-added", ModelApi.Display(again, "Data", "ZZProbeTag"), "добавленный string виден в файле");
            Assert.AreEqual("SpawnY: " + f.SpawnY, ModelApi.Display(again, "Data", "SpawnY"), "незатронутый int сохранён");
            Assert.AreEqual(spawnYDump, Canon.Dump(((TagDataNode)ModelApi.Find(again, "Data", "SpawnY")).Tag), "дамп SpawnY не изменился");

            Assert.AreEqual(untouchedBefore, ModelApi.DumpOf(again, f.UntouchedPath),
                "нетронутые поддеревья (" + string.Join("/", f.UntouchedPath) + ") идентичны по каноническому дампу");

            AssertGzipStillValid(copy, again);
            Assert.AreEqual(shaBefore, TestEnv.Sha256(TestEnv.FixturePath(f.Rel)), "исходная фикстура " + f.Rel + " не изменена");
        }

        private static void AssertGzipStillValid (string copy, NbtFileDataNode again)
        {
            Assert.True(ModelApi.IsGzipFile(copy), copy + " — магическая пара 1F 8B после Save()");
            byte[] raw = ModelApi.Gunzip(copy);
            Assert.True(raw.Length >= 20, copy + " — размер распакованного NBT-потока = " + raw.Length + " B");
            Assert.AreEqual<byte>(10, raw[0], copy + " — первый байт raw-потока = TAG_Compound (0x0A)");
            Assert.AreEqual<byte>(0, raw[raw.Length - 1], copy + " — последний байт raw-потока = TAG_END");
            NbtTree direct = new NbtTree();
            direct.ReadFrom(new MemoryStream(raw));
            Assert.AreEqual(Canon.Dump(direct.Root), ModelApi.RootDump(again),
                copy + " — дамп прямой gzip-распаковки совпадает с деревом модели");
        }

        private static NbtTree RawTree (string path)
        {
            NBTFile file = new NBTFile(path);
            NbtTree tree = new NbtTree();
            tree.ReadFrom(file.GetDataInputStream(CompressionType.GZip));
            return tree;
        }
    }
}
