using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NBTExplorer.Model;
using NBTModel.Interop;
using Substrate.Nbt;

// Буфер обмена модели без WinForms: INbtClipboardController + NBTClipboardController +
// NbtClipboardData (NBTModel/Interop/**), и операции DataNode.CopyNode/CutNode/PasteNode/
// DeleteNode/RenameNode над узлами фикстур и синтезированного дерева.
//
// In-memory реализация повторяет desktop-эталон NBTExplorer/Windows/NbtClipboardControllerWin.cs:
// копируемое дерево СЕРИАЛИЗУЕТСЯ (NbtClipboardData.SerializeNode → byte[]), а при чтении
// ДЕСЕРИАЛИЗУЕТСЯ заново — то есть каждый CopyFromClipboard выдаёт новый объект TagNode,
// и вставленный тег не алиасится с исходным. Android-реализация (фаза S8) обязана сделать то же.
//
// Что фиксируют тесты:
//   * round-trip SerializeNode/DeserializeNode по всем 13 типам тегов + побайтовая детерминированность;
//   * copy — снимок на момент копирования (последующие правки источника в буфер не попадают);
//   * cut — тег исчезает из исходного контейнера и не дублируется после вставки (проверка перечитыванием файла);
//   * paste в другой контейнер (compound ← scalar/compound/array, TAG_List ← тег подходящего типа),
//     коллизия имени даёт суффикс « (Copy N)» (TagCompoundDataNode.MakeUniqueName / NbtFileDataNode.MakeUniqueName);
//   * RenameNode передаёт в FormRegistry.RenameTag RestrictedStringFormData, где Value — ТЕКУЩЕЕ имя,
//     а RestrictedValues содержит и его тоже (ловушка report.md §6): делегат, валидирующий входящий
//     Value, отбивает сам rename;
//   * легаси-баг ListTagContainer._modifyHandler (ctor не сохраняет обработчик) — отдельный [KnownIssue].

namespace NBTExplorer.Tests
{
    public class ClipboardRoundTripTests
    {
        private const string LevelRel = "1_8_3-survival/level.dat";
        private const string MineshaftRel = "1_8_3-survival/data/Mineshaft.dat";

        private class MemoryClipboard : INbtClipboardController
        {
            private string _name;
            private byte[] _data;

            public int CopyCount;
            public int ReadCount;

            public bool ContainsData { get { return _data != null; } }

            public void CopyToClipboard (NbtClipboardData data)
            {
                CopyCount++;
                _name = data.Name;
                _data = NbtClipboardData.SerializeNode(data.Node);
            }

            public NbtClipboardData CopyFromClipboard ()
            {
                if (_data == null)
                    return null;
                ReadCount++;
                return new NbtClipboardData(_name, NbtClipboardData.DeserializeNode(_data));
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

        // ---------- синтезированное дерево для списков и массивов ----------

        private static TagNodeCompound ClipTree ()
        {
            TagNodeCompound box = new TagNodeCompound();
            box.Add("a", new TagNodeInt(1));
            box.Add("b", new TagNodeString("two"));

            TagNodeList ints = new TagNodeList(TagType.TAG_INT);
            ints.Add(new TagNodeInt(1));
            ints.Add(new TagNodeInt(2));
            ints.Add(new TagNodeInt(3));

            TagNodeCompound root = new TagNodeCompound();
            root.Add("box", box);
            root.Add("ints", ints);
            root.Add("empty", new TagNodeList(TagType.TAG_BYTE));
            root.Add("bits", new TagNodeByteArray(new byte[] { 1, 2, 3 }));
            root.Add("intsArr", new TagNodeIntArray(new int[] { 7, 8 }));
            root.Add("shortsArr", new TagNodeShortArray(new short[] { -1, 2 }));
            root.Add("longsArr", new TagNodeLongArray(new long[] { 9, 10 }));
            root.Add("text", new TagNodeString("hello"));
            return root;
        }

        private static NbtFileDataNode OpenClipFile (string owner)
        {
            string path = TestEnv.WorkPath(owner, "clip-probe.dat");
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                new Substrate.Nbt.NbtTree(ClipTree(), "").WriteTo(fs);
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(node, "TryCreateFrom(clip-probe.dat)");
            node.Expand();
            return node;
        }

        // ---------- сериализация буфера ----------

        [Test("NbtClipboardData.SerializeNode/DeserializeNode: round-trip всех 13 типов тегов и детерминированность байтов")]
        public void ClipboardSerializationRoundTripAllTagTypes ()
        {
            TagNodeList list = new TagNodeList(TagType.TAG_INT);
            list.Add(new TagNodeInt(1));
            list.Add(new TagNodeInt(2));

            TagNodeCompound nested = new TagNodeCompound();
            nested.Add("inner", new TagNodeByte(7));

            TagNode[] tags = {
                new TagNodeByte(200),
                new TagNodeShort(-300),
                new TagNodeInt(70000),
                new TagNodeLong(-90000000000L),
                new TagNodeFloat(1.5f),
                new TagNodeDouble(-2.25),
                new TagNodeString("str\r\ning"),
                new TagNodeByteArray(new byte[] { 0, 1, 254, 255 }),
                list,
                nested,
                new TagNodeIntArray(new int[] { -1, 0, 256 }),
                new TagNodeLongArray(new long[] { long.MinValue, 42 }),
                new TagNodeShortArray(new short[] { short.MinValue, -1, 3 }),
            };

            foreach (TagNode tag in tags) {
                byte[] bytes = NbtClipboardData.SerializeNode(tag);
                Assert.True(bytes.Length > 1, "сериализовано байт для " + tag.GetTagType() + ": " + bytes.Length);

                TagNode back = NbtClipboardData.DeserializeNode(bytes);
                Assert.NotNull(back, "DeserializeNode(" + tag.GetTagType() + ")");
                Assert.AreEqual(tag.GetTagType(), back.GetTagType(), "тип тега после round-trip " + tag.GetTagType());
                Assert.AreEqual(Canon.Dump(tag), Canon.Dump(back), "канонический дамп после round-trip " + tag.GetTagType());

                byte[] again = NbtClipboardData.SerializeNode(back);
                Assert.AreEqual(BitConverter.ToString(bytes), BitConverter.ToString(again),
                    "повторная сериализация побайтово совпадает (" + tag.GetTagType() + ")");
            }

            // оболочка «root» — часть формата буфера: без неё DeserializeNode возвращает null
            Assert.IsNull(NbtClipboardData.DeserializeNode(new byte[] { 0x0A, 0x00, 0x00, 0x00 }),
                "пустой compound без ключа «root» — не является буфером модели");
            Assert.IsNull(NbtClipboardData.DeserializeNode(new byte[0]), "пустой массив байт → null");
            AssertThrows<NullReferenceException>(() => NbtClipboardData.SerializeNode(null),
                "сериализация null-тега: легаси падает в WriteValue (TagNodeCompound.Add(«root», null) проходит)");

            // пустой список нетипизирован (TAG_End) → Substrate читает его как TAG_Byte-список
            byte[] emptyList = NbtClipboardData.SerializeNode(new TagNodeList(TagType.TAG_END));
            TagNodeList readBack = (TagNodeList)NbtClipboardData.DeserializeNode(emptyList);
            Assert.AreEqual(0, readBack.Count, "пустой список сохраняется пустым");
            Assert.AreEqual(TagType.TAG_BYTE, readBack.ValueType,
                "легаси-факт: список с ValueType=TAG_End при чтении становится TAG_Byte (NbtTree.ReadList)");
        }

        [Test("копирование узла: буфер пуст до копирования, CanCopyNode/CanPasteIntoNode и снимок значения")]
        public void CopyNodeSnapshotsValueAndDrivesPasteCapabilities ()
        {
            WithClipboard(LevelRel, (clip, owner) => {
                NbtFileDataNode level = NbtFileDataNode.TryCreateFrom(TestEnv.WorkCopy(owner, LevelRel));
                Assert.False(NbtClipboardController.ContainsData, "свежий буфер пуст");

                DataNode difficulty = ModelApi.Find(level, "Data", "Difficulty");
                Assert.True(difficulty.CanCopyNode, "скалярный тег копируем");
                Assert.True(difficulty.CanCutNode, "скалярный тег вырезаем");
                Assert.True(difficulty.CanDeleteNode, "скалярный тег удаляем");
                Assert.False(level.CanCopyNode, "узел файла НЕ копируется (NodeCapabilities.Copy не заявлен)");
                Assert.False(level.CanCutNode, "узел файла не вырезается");
                Assert.Sequence(new[] { "Data" }, ModelApi.ChildNames(level), "единственный корневой тег level.dat");
                Assert.AreEqual(TagType.TAG_COMPOUND, ModelApi.TagTypeOf(level, "Data"), "корневой ребёнок level.dat — compound Data");

                Assert.True(difficulty.CopyNode(), "CopyNode");
                Assert.AreEqual(1, clip.CopyCount, "контроллер вызван один раз");
                Assert.True(NbtClipboardController.ContainsData, "буфер содержит данные");

                NbtClipboardData clip1 = NbtClipboardController.CopyFromClipboard();
                Assert.AreEqual("Difficulty", clip1.Name, "имя в буфере — имя тега");
                Assert.AreEqual(TagType.TAG_BYTE, clip1.Node.GetTagType(), "тип в буфере");
                Assert.AreEqual(Canon.Dump(((TagDataNode)difficulty).Tag), Canon.Dump(clip1.Node), "снимок значения в буфере");

                // снимок: правка источника ПОСЛЕ копирования не меняет буфер (сериализация на CopyToClipboard)
                Assert.True(ModelApi.EditScalar(difficulty, 3), "правка Difficulty 2→3 после копирования");
                NbtClipboardData clip2 = NbtClipboardController.CopyFromClipboard();
                Assert.AreEqual("b:2", Canon.Dump(clip2.Node), "в буфере осталось старое значение 2");
                Assert.AreEqual("b:3", Canon.Dump(((TagDataNode)difficulty).Tag), "источник при этом изменён");

                // каждый CopyFromClipboard — новый объект (десериализация), никакого алиасинга
                Assert.False(ReferenceEquals(clip1.Node, clip2.Node), "два чтения буфера дают разные объекты");

                int readsBeforeProbe = clip.ReadCount;
                Assert.AreEqual(2, readsBeforeProbe, "до проверки вставки было ровно 2 явных чтения буфера");
                TagDataNode.Container data = (TagDataNode.Container)ModelApi.Find(level, "Data");
                Assert.True(data.CanPasteIntoNode, "compound принимает вставку");
                Assert.AreEqual(readsBeforeProbe, clip.ReadCount,
                    "легаси-факт: TagCompoundDataNode.CanPasteIntoNode ограничивается ContainsData и НЕ вызывает CopyFromClipboard");
                return 0;
            });
        }

        private T WithClipboard<T> (string rel, Func<MemoryClipboard, string, T> body)
        {
            MemoryClipboard clip = new MemoryClipboard();
            NbtClipboardController.Initialize(clip);
            try {
                return body(clip, nameof(CopyNodeSnapshotsValueAndDrivesPasteCapabilities) + rel);
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }

        [Test("paste в другой контейнер: scalar в compound, коллизия имени даёт суффикс « (Copy 1)», всё сохраняется в файл")]
        public void PasteIntoAnotherContainerAndNameCollision ()
        {
            MemoryClipboard clip = new MemoryClipboard();
            NbtClipboardController.Initialize(clip);
            try {
                string copy = TestEnv.WorkCopy(nameof(PasteIntoAnotherContainerAndNameCollision), LevelRel);
                int countBefore = CountBytes(copy);
                NbtFileDataNode level = NbtFileDataNode.TryCreateFrom(copy);
                level.Expand();

                Assert.True(ModelApi.Find(level, "Data", "Difficulty").CopyNode(), "copy Data/Difficulty");

                TagDataNode.Container gameRules = (TagDataNode.Container)ModelApi.Find(level, "Data", "GameRules");
                int grBefore = gameRules.TagCount;
                Assert.AreEqual(15, grBefore, "гейлеров в 1.8.3 level.dat по эталонному дампу");
                Assert.True(gameRules.PasteNode(), "paste в GameRules");
                Assert.AreEqual(grBefore + 1, gameRules.TagCount, "TagCount вырос на 1");
                Assert.AreEqual("Difficulty: 2", ModelApi.Display(gameRules, "Difficulty"),
                    "вставленный тег носит имя и значение из буфера (снимок на момент copy)");

                // коллизия: вставка того же имени в Data, где Difficulty уже есть
                TagDataNode.Container data = (TagDataNode.Container)ModelApi.Find(level, "Data");
                Assert.True(data.PasteNode(), "paste в Data (имя занято)");
                Assert.AreEqual("Difficulty (Copy 1): 2", ModelApi.Display(data, "Difficulty (Copy 1)"),
                    "TagCompoundDataNode/NbtFileDataNode.MakeUniqueName добавляет « (Copy N)»");
                Assert.True(data.PasteNode(), "второй paste в тот же контейнер");
                Assert.AreEqual("Difficulty (Copy 2): 2", ModelApi.Display(data, "Difficulty (Copy 2)"), "счётчик суффикса растёт");

                level.Save();
                level.Release();

                NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
                again.Expand();
                Assert.AreEqual(16, ModelApi.ChildCount(again, "Data", "GameRules"), "GameRules после round-trip содержит вставленный тег");
                Assert.AreEqual("Difficulty: 2", ModelApi.Display(again, "Data", "GameRules", "Difficulty"), "вставка в другой контейнер сохранилась в файл");
                Assert.True(ModelApi.HasChild(again, "Data", "Difficulty (Copy 1)"), "первая вставка с суффиксом сохранена");
                Assert.True(ModelApi.HasChild(again, "Data", "Difficulty (Copy 2)"), "вторая вставка сохранена");
                Assert.AreEqual(2, (int)((TagNodeByte)((TagDataNode)ModelApi.Find(again, "Data", "Difficulty")).Tag).Data,
                    "исходный Difficulty не тронут копированием");
                Assert.True(countBefore < CountBytes(copy), "файл вырос после вставок");
                Assert.AreEqual(TestEnv.ManifestSha(LevelRel), TestEnv.Sha256(TestEnv.FixturePath(LevelRel)), "исходная фикстура не изменена");
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }

        private static int CountBytes (string path)
        {
            return (int)new FileInfo(path).Length;
        }

        [Test("cut не дублирует узел: тег исчезает из источника и появляется ровно один раз после вставки и сохранения")]
        public void CutThenPasteMovesNodeWithoutDuplication ()
        {
            MemoryClipboard clip = new MemoryClipboard();
            NbtClipboardController.Initialize(clip);
            try {
                string copy = TestEnv.WorkCopy(nameof(CutThenPasteMovesNodeWithoutDuplication), LevelRel);
                NbtFileDataNode level = NbtFileDataNode.TryCreateFrom(copy);
                level.Expand();

                TagDataNode.Container data = (TagDataNode.Container)ModelApi.Find(level, "Data");
                DataNode locked = ModelApi.Find(level, "Data", "DifficultyLocked");
                Assert.AreEqual(36, data.TagCount, "тегов в Data до вырезания (эталонный дамп NBTUtil)");
                Assert.True(locked.CutNode(), "CutNode");

                Assert.False(ModelApi.HasChild(level, "Data", "DifficultyLocked"), "тег исчез из контейнера сразу после вырезания");
                Assert.AreEqual(35, data.TagCount, "TagCount уменьшился");
                Assert.IsNull(locked.Parent, "вырезанный узел отвязан от родителя");
                Assert.True(NbtClipboardController.ContainsData, "буфер заполнен вырезанным тегом");
                Assert.AreEqual("b:0", Canon.Dump(NbtClipboardController.CopyFromClipboard().Node), "снимок вырезанного значения");

                TagDataNode.Container gameRules = (TagDataNode.Container)ModelApi.Find(level, "Data", "GameRules");
                gameRules.Expand();
                int childrenBeforePaste = gameRules.Nodes.Count;
                Assert.AreEqual(15, childrenBeforePaste, "узлов GameRules в дереве до вставки");
                Assert.True(gameRules.PasteNode(), "paste в GameRules");
                Assert.AreEqual(16, gameRules.TagCount, "в GameRules добавлен вырезанный тег");
                Assert.True(ReferenceEquals(((IList<DataNode>)gameRules.Nodes)[childrenBeforePaste].Parent, gameRules),
                    "вставленный узел добавлен в конец Nodes, а не в отсортированный порядок раскрытия");
                Assert.AreEqual("DifficultyLocked", ((IList<DataNode>)gameRules.Nodes)[childrenBeforePaste].NodeName,
                    "последний узел — вставленный тег");

                level.Save();
                level.Release();

                NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
                again.Expand();
                Assert.False(ModelApi.HasChild(again, "Data", "DifficultyLocked"), "после round-trip в Data тега нет");
                Assert.AreEqual(35, ModelApi.ChildCount(again, "Data"), "Data потерял один тег");
                Assert.AreEqual(16, ModelApi.ChildCount(again, "Data", "GameRules"), "GameRules приобрёл один тег");
                Assert.AreEqual("DifficultyLocked: 0", ModelApi.Display(again, "Data", "GameRules", "DifficultyLocked"), "перемещённый тег читаем в новом контейнере");
                Assert.AreEqual(1, CountNamed(again, "Data", "DifficultyLocked") + CountNamed(again, "Data", "GameRules", "DifficultyLocked"),
                    "дублирования нет: тег существует ровно в одном контейнере");
                Assert.AreEqual(TestEnv.ManifestSha(LevelRel), TestEnv.Sha256(TestEnv.FixturePath(LevelRel)), "исходная фикстура не изменена");
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }

        private static int CountNamed (DataNode root, params string[] path)
        {
            return ModelApi.HasChild(root, path) ? 1 : 0;
        }

        [Test("буфер и TAG_List: вставка подходящего типа, отказ по типу, пустой список меняет ValueType, индекс нового элемента")]
        public void PasteIntoListTypeChecksAndIndexes ()
        {
            MemoryClipboard clip = new MemoryClipboard();
            NbtClipboardController.Initialize(clip);
            try {
                NbtFileDataNode file = OpenClipFile(nameof(PasteIntoListTypeChecksAndIndexes));

                TagListDataNode ints = (TagListDataNode)ModelApi.Find(file, "ints");
                ints.Expand();
                Assert.AreEqual(3, ints.TagCount, "элементов в TAG_List<Int>");

                // copy элемента списка: NodeName == null ⇒ в буфере имя null, paste в compound даст «UNNAMED»
                DataNode first = ModelApi.Find(file, "ints", "0");
                Assert.IsNull(first.NodeName, "элемента TAG_List не имеет имени");
                Assert.True(first.CopyNode(), "copy элемента списка");
                Assert.IsNull(NbtClipboardController.CopyFromClipboard().Name,
                    "легаси-факт: в буфере Name = null, а не пустая строка");

                TagDataNode.Container box = (TagDataNode.Container)ModelApi.Find(file, "box");
                Assert.True(box.PasteNode(), "paste безымянного элемента списка в compound box");
                Assert.AreEqual("i:1", ModelApi.DumpOf(file, "box", "UNNAMED"),
                    "TagCompoundDataNode.PasteNode подставляет имя «UNNAMED» вместо пустого имени из буфера");

                int readsBeforeProbe = clip.ReadCount;
                Assert.True(ints.CanPasteIntoNode, "тип элемента совпадает с ValueType списка");
                Assert.AreEqual(readsBeforeProbe + 1, clip.ReadCount,
                    "легаси-факт: TagListDataNode.CanPasteIntoNode вызывает CopyFromClipboard() — полная десериализация на каждое чтение свойства");
                Assert.True(ints.PasteNode(), "paste в тот же список");
                Assert.AreEqual(4, ints.TagCount, "элемент добавлен в конец");
                Assert.Sequence(new[] { "0", "1", "2", "3" }, ints.Nodes.Cast<DataNode>().Select(n => n.NodePathName).ToList(),
                    "NodePathName элементов списка — индекс, новый элемент получил индекс 3");
                Assert.AreEqual("i:1", Canon.Dump(((TagDataNode)((IList<DataNode>)ints.Nodes)[3]).Tag), "значение добавленного элемента равно скопированному");

                // тип не подходит: byte-массив в список интов
                Assert.True(ModelApi.Find(file, "bits").CopyNode(), "copy TAG_Byte_Array");
                Assert.False(ints.CanPasteIntoNode, "массив не совпадает с ValueType=TAG_Int");
                Assert.False(ints.PasteNode(), "paste отклонён");
                Assert.AreEqual(4, ints.TagCount, "список не изменился");

                // compound в список интов — тоже отказ
                Assert.True(ModelApi.Find(file, "box").CopyNode(), "copy TAG_Compound");
                Assert.False(ints.CanPasteIntoNode, "compound не подходит в TAG_List<Int>");
                Assert.False(ints.PasteNode(), "paste compound отклонён");

                // пустой список принимает любой тег и меняет свой ValueType (легаси-поведение TagListDataNode.PasteNode)
                TagListDataNode empty = (TagListDataNode)ModelApi.Find(file, "empty");
                Assert.AreEqual(TagType.TAG_BYTE, empty.Tag.ValueType, "исходный ValueType пустого списка — TAG_Byte");
                Assert.True(empty.CanPasteIntoNode, "пустой список принимает любой тип");
                Assert.True(empty.PasteNode(), "paste compound в пустой список");
                Assert.AreEqual(1, empty.TagCount, "элемент добавлен");
                Assert.AreEqual(TagType.TAG_COMPOUND, empty.Tag.ValueType, "ValueType изменён на тип вставленного тега");

                file.Save();
                file.Release();

                NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(TestEnv.WorkPath(nameof(PasteIntoListTypeChecksAndIndexes), "clip-probe.dat"));
                again.Expand();
                Assert.AreEqual(4, ModelApi.ChildCount(again, "ints"), "четвёртый элемент списка сохранён в файл");
                Assert.AreEqual("i:1", ModelApi.DumpOf(again, "ints", "3"), "значение сохранённого элемента");
                Assert.AreEqual(1, ModelApi.ChildCount(again, "empty"), "пустой список стал непустым после round-trip");
                Assert.AreEqual(TagType.TAG_COMPOUND, ((TagListDataNode)ModelApi.Find(again, "empty")).Tag.ValueType,
                    "сохранённый ValueType списка — compound (TagNodeList пишется по первому элементу)");
                Assert.AreEqual(TagType.TAG_COMPOUND, ModelApi.TagTypeOf(again, "empty", "0"), "тип элемента сохранённого списка");
                Assert.False(ModelApi.HasChild(again, "bits", "UNNAMED"), "массив не «вставился» внутрь себя");
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }

        [Test("copy/paste массивов: byte[], int[], short[] (нестандартный TAG_Short_Array) и compound-поддерево")]
        public void CopyPasteArraysAndSubtrees ()
        {
            MemoryClipboard clip = new MemoryClipboard();
            NbtClipboardController.Initialize(clip);
            try {
                NbtFileDataNode file = OpenClipFile(nameof(CopyPasteArraysAndSubtrees));

                foreach (string name in new[] { "bits", "intsArr", "shortsArr", "longsArr" }) {
                    Assert.True(ModelApi.Find(file, name).CopyNode(), "copy " + name);
                    TagDataNode.Container box = (TagDataNode.Container)ModelApi.Find(file, "box");
                    int before = box.TagCount;
                    Assert.True(box.PasteNode(), "paste " + name + " в compound box");
                    Assert.AreEqual(before + 1, box.TagCount, "TagCount box после вставки " + name);
                    Assert.AreEqual(ModelApi.DumpOf(file, name), ModelApi.DumpOf(file, "box", name),
                        "вставленный " + name + " побайтово-канонически равен источнику");
                }

                // копия compound-поддерева целиком (вложенность сохраняется)
                Assert.True(ModelApi.Find(file, "box").CopyNode(), "copy compound box");
                NbtClipboardData sub = NbtClipboardController.CopyFromClipboard();
                Assert.AreEqual("box", sub.Name, "имя compound-поддерева");
                Assert.AreEqual(TagType.TAG_COMPOUND, sub.Node.GetTagType(), "в буфере — compound");
                TagNodeCompound subBox = (TagNodeCompound)sub.Node;
                Assert.AreEqual(6, subBox.Count, "копия compound содержит 2 исходных тега + 4 принятых массива");
                Assert.True(subBox.ContainsKey("a") && subBox.ContainsKey("b"), "вложенные теги «a» и «b» есть в копии");
                Assert.AreEqual("I:2:7,8", Canon.Dump(subBox["intsArr"]), "вложенный int-массив скопирован целиком");
                Assert.AreEqual(Canon.Dump(((TagDataNode)ModelApi.Find(file, "box")).Tag), Canon.Dump(sub.Node), "поддерево целиком попало в буфер");

                file.Save();
                file.Release();

                NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(TestEnv.WorkPath(nameof(CopyPasteArraysAndSubtrees), "clip-probe.dat"));
                again.Expand();
                Assert.AreEqual(6, ModelApi.ChildCount(again, "box"),
                    "box принял 4 массива: исходные a, b + bits, intsArr, shortsArr, longsArr = 6 детей после round-trip");
                Assert.AreEqual("I:2:7,8", ModelApi.DumpOf(again, "box", "intsArr"), "int-массив в compound после round-trip");
                Assert.AreEqual("H:2:-1,2", ModelApi.DumpOf(again, "box", "shortsArr"), "нестандартный short-массив пережил буфер и файл");
                Assert.AreEqual("Q:2:9,10", ModelApi.DumpOf(again, "box", "longsArr"), "long-массив пережил буфер и файл");
                Assert.AreEqual("B:3:01,02,03,", ModelApi.DumpOf(again, "box", "bits"), "byte-массив пережил буфер и файл");
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }

        [Test("удаление узла через DeleteNode: тег исчезает из TagNode-дерева и из файла, IsModified поднимается вверх")]
        public void DeleteNodeRemovesFromTagTreeAndFile ()
        {
            string copy = TestEnv.WorkCopy(nameof(DeleteNodeRemovesFromTagTreeAndFile), MineshaftRel);
            NbtFileDataNode file = NbtFileDataNode.TryCreateFrom(copy);
            file.Expand();

            DataNode feature = ModelApi.Find(file, "data", "Features", "[10,33]");
            TagDataNode.Container features = (TagDataNode.Container)ModelApi.Find(file, "data", "Features");
            Assert.AreEqual(4, features.TagCount, "feature-записей до удаления");
            Assert.False(file.IsModified, "свежий узел не изменён");

            Assert.True(ModelApi.Find(feature, "id").DeleteNode(), "DeleteNode дочернего тега");
            Assert.True(file.IsModified, "флаг изменённости поднялся до узла файла");
            Assert.False(ModelApi.HasChild(feature, "id"), "тег исчез из дерева");

            file.Save();
            file.Release();

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
            again.Expand();
            Assert.False(ModelApi.HasChild(again, "data", "Features", "[10,33]", "id"), "удаление сохранилось в файле");
            Assert.True(ModelApi.HasChild(again, "data", "Features", "[10,33]", "BB"), "соседний тег той же записи цел");
            Assert.AreEqual(TestEnv.ManifestSha(MineshaftRel), TestEnv.Sha256(TestEnv.FixturePath(MineshaftRel)), "исходная фикстура не изменена");
        }

        [Test("RenameNode: форма даёт занятые имена и ТЕКУЩЕЕ имя в Value; корректный делегат переименовывает")]
        public void RenameUsesRestrictedFormDataAndOccupiedNames ()
        {
            string copy = TestEnv.WorkCopy(nameof(RenameUsesRestrictedFormDataAndOccupiedNames), LevelRel);
            NbtFileDataNode level = NbtFileDataNode.TryCreateFrom(copy);
            level.Expand();

            List<NBTModel.Interop.RestrictedStringFormData> seen = new List<NBTModel.Interop.RestrictedStringFormData>();
            List<string> incomingValue = new List<string>();
            TagDataNode.Container gameRules = (TagDataNode.Container)ModelApi.Find(level, "Data", "GameRules");

            // Делегат «как десктопная форма»: подставляет новое имя и ТОЛЬКО ПОТОМ проверяет RestrictedValues
            NBTModel.Interop.FormRegistry.EditString = data => { data.Value = "keepInventory"; return true; };
            NBTModel.Interop.FormRegistry.RenameTag = data => {
                seen.Add(data);
                incomingValue.Add(data.Value);       // RestrictedStringFormData мутируется самим делегатом — снимаем значение на входе
                data.Value = "mobGriefing";          // занятое имя внутри GameRules
                return !data.RestrictedValues.Contains(data.Value);
            };

            DataNode keepInventory = ModelApi.Find(level, "Data", "GameRules", "keepInventory");
            Assert.True(keepInventory.CanRenameNode, "тег внутри named-контейнера переименовуем");
            Assert.False(keepInventory.RenameNode(), "переименование в занятое имя отклонено");
            Assert.AreEqual(1, seen.Count, "делегат вызван один раз");

            NBTModel.Interop.RestrictedStringFormData form = seen[0];
            Assert.AreEqual("keepInventory", incomingValue[0],
                "легаси-факт: в RestrictedStringFormData кладётся ТЕКУЩЕЕ имя (делегат обязан его заменить); " +
                "сам объект формы делегат мутирует на месте, поэтому значение фиксируется на входе в делегат");
            Assert.False(form.AllowEmpty, "у тега пустое имя не разрешено (в отличие от имени корневого compound)");
            Assert.AreEqual(15, form.RestrictedValues.Count, "RestrictedValues = все имена контейнера");
            Assert.True(form.RestrictedValues.Contains("keepInventory"),
                "легаси-факт: текущее имя тоже входит в RestrictedValues → наивная валидация входящего Value убивает rename");
            Assert.True(form.RestrictedValues.Contains("mobGriefing"), "и все соседние имена");

            // наивный делегат, который проверяет входящий Value, отбивает сам rename (report.md §6)
            NBTModel.Interop.FormRegistry.EditString = data => true;
            NBTModel.Interop.FormRegistry.RenameTag = data => !data.RestrictedValues.Contains(data.Value);
            Assert.False(keepInventory.RenameNode(),
                "наивная проверка сравнивает data.Value = ТЕКУЩЕЕ имя с занятыми именами → rename отклонён");
            Assert.True(ModelApi.HasChild(gameRules, "keepInventory"), "имя не изменилось");

            // корректный делегат: новое имя, затем проверка
            NBTModel.Interop.FormRegistry.RenameTag = data => {
                data.Value = "keepInventoryRenamed";
                return !data.RestrictedValues.Contains(data.Value);
            };
            Assert.True(keepInventory.RenameNode(), "rename через корректный делегат");
            // keepInventory в 1_8_3-survival/level.dat — TAG_String со значением «false» (в 1.8 игровые правила хранятся строками)
            Assert.AreEqual("keepInventoryRenamed: false", keepInventory.NodeDisplay, "узел переименован на месте");
            Assert.False(ModelApi.HasChild(gameRules, "keepInventory"), "старое имя исчезло");

            level.Save();
            level.Release();

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(copy);
            again.Expand();
            Assert.AreEqual("keepInventoryRenamed: false", ModelApi.Display(again, "Data", "GameRules", "keepInventoryRenamed"),
                "переименование записано в файл");
            Assert.AreEqual(TestEnv.ManifestSha(LevelRel), TestEnv.Sha256(TestEnv.FixturePath(LevelRel)), "исходная фикстура не изменена");
        }

        [Test("переименование невозможно у элемента TAG_List и у корневого compound файла требует иного набора данных формы")]
        public void RenameCapabilitiesByContainerKind ()
        {
            NbtFileDataNode file = OpenClipFile(nameof(RenameCapabilitiesByContainerKind));

            DataNode elem = ModelApi.Find(file, "ints", "1");
            Assert.False(elem.CanRenameNode, "элемент TAG_List не переименовуем (родитель — ordered-контейнер)");
            Assert.True(elem.CanReoderNode, "но перемещаем (легаси-опечатка в имени свойства CanReoderNode)");
            Assert.False(elem.RenameNode(), "RenameNode отказывает без изменения дерева");

            // корневой compound файла: AllowEmpty=true и пустой список занятых имён — не RestrictedValues
            List<NBTModel.Interop.RestrictedStringFormData> seen = new List<NBTModel.Interop.RestrictedStringFormData>();
            List<string> incomingValue = new List<string>();
            NBTModel.Interop.FormRegistry.EditString = data => true;
            NBTModel.Interop.FormRegistry.RenameTag = data => { seen.Add(data); incomingValue.Add(data.Value); data.Value = "RootName"; return true; };
            Assert.True(file.CanRenameNode, "узел файла поддерживает Rename (корневой compound)");
            Assert.True(file.RenameNode(), "rename корневого compound");
            Assert.AreEqual(1, seen.Count, "делегат вызван");
            Assert.AreEqual("", incomingValue[0], "легаси: исходное имя корневого compound пустое (NbtTree.Name = «»)");
            Assert.AreEqual("RootName", seen[0].Value, "форму мутирует сам делегат: после выхода в ней новое имя");
            Assert.True(seen[0].AllowEmpty, "у имени корневого compound пустое значение допустимо");
            Assert.AreEqual(0, seen[0].RestrictedValues.Count, "ограниченных имён для корня нет");
            Assert.AreEqual("clip-probe.dat [RootName: 8 entries]", file.NodeDisplay, "NodeDisplay файла с именованным корневым compound");
        }

        [Test("легаси-факт: удаление элемента через контейнер списка не помечает узел изменённым (компенсация — DeleteNode)")]
        public void ListContainerDeleteDoesNotMarkModified ()
        {
            NbtFileDataNode file = OpenClipFile(nameof(ListContainerDeleteDoesNotMarkModified));

            TagListDataNode ints = (TagListDataNode)ModelApi.Find(file, "ints");
            ints.Expand();
            TagNode second = ints.Tag[1];

            Assert.True(ints.DeleteTag(second), "легаси-факт: контейнер списка удаляет элемент из TagNodeList");
            Assert.AreEqual(2, ints.TagCount, "элементов стало меньше");
            Assert.AreEqual(3, ints.Nodes.Count,
                "легаси-факт: контейнер ничего не знает про DataNode — устаревший дочерний узел остаётся в дереве");
            Assert.AreEqual("-1", ((IList<DataNode>)ints.Nodes)[1].NodePathName,
                "легаси-факт: у отвязанного тега GetTagIndex = -1, поэтому NodePathName становится «-1»");
            Assert.False(ints.IsModified,
                "легаси-факт: узел списка НЕ помечен изменённым — ListTagContainer ctor теряет modifyHandler (report.md §2/§6)");
            Assert.False(file.IsModified, "и файл не получает сигнал «есть несохранённые изменения»");

            // компенсация: удаление через узел (TagDataNode.DeleteNode ставит IsParentModified) — как в тестах S4a
            DataNode stale = ((IList<DataNode>)ints.Nodes)[1];
            Assert.True(stale.DeleteNode(),
                "легаси-факт: DeleteNode устаревшего узла возвращает true, хотя TagParent.DeleteTag уже ничего не находит");
            Assert.AreEqual(2, ints.TagCount, "в TagNodeList удалять было нечего — количество элементов не изменилось");
            Assert.True(ints.IsModified, "контейнер помечен изменённым через IsParentModified");
            Assert.True(file.IsModified, "изменённость дошла до узла файла");

            // AppendTag/Clear помечают узел сами (это делает TagListDataNode, а не контейнер)
            Assert.True(((TagListDataNode)ModelApi.Find(file, "empty")).AppendTag(new TagNodeByte(5)), "AppendTag пустого списка");
            Assert.AreEqual(1, ((TagListDataNode)ModelApi.Find(file, "empty")).TagCount, "элемент добавлен");

            file.Save();
            file.Release();

            NbtFileDataNode again = NbtFileDataNode.TryCreateFrom(TestEnv.WorkPath(nameof(ListContainerDeleteDoesNotMarkModified), "clip-probe.dat"));
            again.Expand();
            Assert.AreEqual("L:3:2:i:1|i:3|", ModelApi.DumpOf(again, "ints"),
                "TagNodeList всё равно мутирован (контейнер работает по настоящему списку) — теряется только флаг изменённости");
            Assert.AreEqual("L:1:1:b:5|", ModelApi.DumpOf(again, "empty"), "AppendTag добавил элемент в пустой список (ValueType TAG_Byte = 1)");
        }

        [Test("легаси: изменение списка через контейнер обязано помечать дерево изменённым")]
        [KnownIssue("легаси-несоответствие (upstream-баг, report.md §2/§6): ListTagContainer ctor принимает Action<bool> modifyHandler и НЕ сохраняет его (поле _modifyHandler всегда null), поэтому DeleteTag/InsertTag/AppendTag внутри контейнера не уведомляют родительский узел; узел списка и узел файла остаются IsModified=false, и «несохранённые изменения» в UI по ним не видны. Production-код не правим (S4b) — компенсируется явными DeleteNode/IsParentModified.")]
        public void ListContainerMutationMustMarkNodeModified ()
        {
            NbtFileDataNode file = OpenClipFile(nameof(ListContainerMutationMustMarkNodeModified));

            TagListDataNode ints = (TagListDataNode)ModelApi.Find(file, "ints");
            ints.Expand();
            TagNode second = ints.Tag[1];
            ints.OrderedTagContainer.DeleteTag(second);

            Assert.True(ints.IsModified, "удаление элемента через IOrderedTagContainer обязано пометить узел списка изменённым");
            Assert.True(file.IsModified, "и узел файла тоже");
        }

        [Test("легаси: PasteNode читает буфер заново на каждую вставку; две вставки одного тега создают независимые копии")]
        public void PasteTwiceCreatesIndependentTags ()
        {
            MemoryClipboard clip = new MemoryClipboard();
            NbtClipboardController.Initialize(clip);
            try {
                NbtFileDataNode file = OpenClipFile(nameof(PasteTwiceCreatesIndependentTags));

                Assert.True(ModelApi.Find(file, "text").CopyNode(), "copy строкового тега");
                int readsAfterCopy = clip.ReadCount;
                Assert.AreEqual(0, readsAfterCopy, "само копирование буфер не читает");

                TagDataNode.Container box = (TagDataNode.Container)ModelApi.Find(file, "box");
                Assert.True(box.CanPasteIntoNode, "compound принимает вставку, когда буфер не пуст");
                Assert.AreEqual(readsAfterCopy, clip.ReadCount,
                    "легаси-факт: TagCompoundDataNode.CanPasteIntoNode НЕ вызывает CopyFromClipboard (буфер читает только TagListDataNode)");

                Assert.True(box.PasteNode(), "первая вставка");
                Assert.True(box.PasteNode(), "вторая вставка");
                Assert.AreEqual(readsAfterCopy + 2, clip.ReadCount,
                    "легаси-факт: каждый PasteNode вызывает CopyFromClipboard — повторная полная десериализация на вставку");
                Assert.AreEqual(4, box.TagCount, "2 исходных тега + 2 вставки");
                Assert.Sequence(new[] { "a", "b", "text", "text (Copy 1)" }, ModelApi.ChildNames(file, "box"),
                    "вторая вставка того же имени получает суффикс « (Copy 1)»");

                // две вставки — независимые TagNode: правка одной не задевает другую
                TagDataNode t1 = (TagDataNode)ModelApi.Find(file, "box", "text");
                DataNode t2node = ((IList<DataNode>)box.Nodes)[box.Nodes.Count - 1];
                Assert.AreEqual("text (Copy 1)", t2node.NodeName, "последний узел — вторая вставка");
                Assert.False(ReferenceEquals(t1.Tag, ((TagDataNode)t2node).Tag), "вставленные теги — разные объекты");
                // TagStringDataNode.EditNode идёт через FormRegistry.EditString, а не через EditTagScalar
                Assert.True(ModelApi.EditStringTag(t1, "changed"), "правка первой копии");
                Assert.AreEqual("T:hello", Canon.Dump(((TagDataNode)t2node).Tag), "вторая копия не затронута");
                Assert.AreEqual("T:changed", Canon.Dump(t1.Tag), "первая копия изменена");
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }

        [Test("без инициализации контроллера операции буфера молча отказывают")]
        public void ClipboardFacadeWithoutInitializationIsInert ()
        {
            NbtClipboardController.Initialize(null);
            try {
                Assert.False(NbtClipboardController.IsInitialized, "IsInitialized false после Initialize(null)");
                Assert.False(NbtClipboardController.ContainsData, "ContainsData false");
                Assert.IsNull(NbtClipboardController.CopyFromClipboard(), "CopyFromClipboard возвращает null");

                NbtFileDataNode file = OpenClipFile(nameof(ClipboardFacadeWithoutInitializationIsInert));
                DataNode text = ModelApi.Find(file, "text");
                Assert.True(text.CanCopyNode, "узел сам по себе копируем");
                Assert.True(text.CopyNode(), "CopyNode возвращает true, но данные никуда не попадают");
                Assert.False(NbtClipboardController.ContainsData, "фасад без контроллера отбрасывает данные");
                Assert.False(((TagDataNode.Container)ModelApi.Find(file, "box")).CanPasteIntoNode, "вставка недоступна");
                Assert.False(((TagDataNode.Container)ModelApi.Find(file, "box")).PasteNode(), "PasteNode возвращает false");
            } finally {
                NbtClipboardController.Initialize(null);
            }
        }
    }
}
