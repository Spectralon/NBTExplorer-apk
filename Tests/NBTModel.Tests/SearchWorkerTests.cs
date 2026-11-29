using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NBTExplorer.Model;
using Substrate.Core;
using Substrate.Nbt;

// Общий механизм поиска модели: NBTModel/Search/SearchWorker.cs (namespace NBTExplorer,
// ISearchState / NameValueSearchState / SearchWorker) — один и тот же код у десктопа
// (NBTExplorer/Windows/MainForm.cs:345-393, Windows/SearchStateWin.cs) и Android-фазы.
// Семантика, которую фиксируют тесты (по исходному коду, без «подгонки»):
//   * обход — префиксный DFS по DataNode; узлы раскрываются лениво (Expand), а после возврата
//     сворачиваются (Collapse + InvokeCollapseCallback), если не изменены;
//   * TestNode вызывается только для TagDataNode: узел файла, чанки и каталоги не матчатся никогда;
//   * имя ищется по DataNode.NodeName, значение — по DataNode.NodeDisplay, причём NodeDisplay
//     контейнера/скаляра начинается с имени («SpawnX: 200»), поэтому value-поиск находит и имена;
//   * сравнение — подстрока, регистронезависимо, CultureInfo.InvariantCulture;
//   * TerminateOnDiscover=true → один Run() выдаёт ровно одно совпадение (итератор остаётся живым
//     в ISearchState.State, новый SearchWorker на том же state продолжает с этого места: так
//     устроен «Find Next» в десктопе); false → один Run() проходит всё дерево;
//   * лимита результатов в самом воркере нет — их ограничивают числом вызовов Run();
//   * Cancel() останавливает обход на ближайшей итерации (проверка под lock в FindNode).
// Числа совпадений по level.dat 1.8.3 выведены вручную из эталонного дампа
// `NBTUtil --printtree --types --path=…1_8_3-survival/level.dat` (117 строк вывода, report.md §4),
// а не «сняты с прогона».

namespace NBTExplorer.Tests
{
    public class SearchWorkerTests
    {
        private const string LevelRel = "1_8_3-survival/level.dat";
        private const string RegionRel = "1_7_10-survival/region/r.0.0.mca";

        // Эталон по level.dat 1.8.3 (см. вступление): 117 строк дампа = 115 узлов + 2 служебные;
        // из 115 узлов 1 — сам файл (NbtFileDataNode, не тег) ⇒ 114 тегов могут быть матчены.
        private const int LevelTagNodes = 114;
        private const int LevelNameSpawn = 4;      // SpawnX, SpawnY, SpawnZ, doMobSpawning
        private const int LevelNameBorder = 9;     // 8 тегов Border* + BorderSizeLerpTime
        private const int LevelNameBase = 4;       // 4 записи Attributes/Name+Base
        private const int LevelValueTrue = 12;     // GameRules со значением "true"
        private const int LevelValue200 = 1;       // SpawnX: 200

        // Синтезированное дерево: 7 тегов в корне + 2 элемента items + 3 элемента pos
        // + deep + deeper + deep/deeper/alpha = 14 тегов (и ещё 1 узел файла, не тег).
        private const int SynthTagNodes = 14;
        private const int SynthVisitedNodes = 15;   // 14 тегов + узел файла

        private class RecordingSearchState : NameValueSearchState
        {
            public readonly List<DataNode> Discovered = new List<DataNode>();
            public readonly List<DataNode> Collapsed = new List<DataNode>();

            // Пути снимаются В МОМЕНТ колбэка: после обхода воркер сворачивает раскрытые узлы,
            // Release() → Nodes.Clear() отвязывает детей (Parent=null), и NodePath сохранённого
            // узла вырождается в "/*" (см. отдельный тест DetachedAfterSearchKeepsOnlyStarPath).
            public readonly List<string> DiscoveredPaths = new List<string>();
            public readonly List<string> CollapsedPaths = new List<string>();

            public int ProgressCalls;
            public int EndCalls;

            public override void InvokeDiscoverCallback (DataNode node)
            {
                Discovered.Add(node);
                DiscoveredPaths.Add(node.NodePath);
            }

            public override void InvokeProgressCallback (DataNode node) { ProgressCalls++; }

            public override void InvokeCollapseCallback (DataNode node)
            {
                Collapsed.Add(node);
                CollapsedPaths.Add(node.NodePath);
            }

            public override void InvokeEndCallback (DataNode node) { EndCalls++; }

            public string[] PathsOfMatches ()
            {
                return DiscoveredPaths.ToArray();
            }
        }

        // ---------- синтезированное дерево фикстуры ----------

        private static TagNodeCompound SynthTree ()
        {
            TagNodeCompound deeper = new TagNodeCompound();
            deeper.Add("alpha", new TagNodeInt(30));
            TagNodeCompound deep = new TagNodeCompound();
            deep.Add("deeper", deeper);

            TagNodeList items = new TagNodeList(TagType.TAG_STRING);
            items.Add(new TagNodeString("apple"));
            items.Add(new TagNodeString("apple pie"));

            TagNodeList pos = new TagNodeList(TagType.TAG_DOUBLE);
            pos.Add(new TagNodeDouble(195.5));
            pos.Add(new TagNodeDouble(76));
            pos.Add(new TagNodeDouble(253.5));

            TagNodeCompound root = new TagNodeCompound();
            root.Add("flag", new TagNodeByte(1));
            root.Add("alpha", new TagNodeInt(10));
            root.Add("alphabeta", new TagNodeInt(20));
            root.Add("note", new TagNodeString("Hello World"));
            root.Add("items", items);
            root.Add("pos", pos);
            root.Add("deep", deep);
            return root;
        }

        private static string WriteSynthFile (string owner)
        {
            string path = TestEnv.WorkPath(owner, "search-probe.dat");
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                new NbtTree(SynthTree(), "").WriteTo(fs);
            return path;
        }

        private static NbtFileDataNode OpenSynth (string owner)
        {
            NbtFileDataNode node = NbtFileDataNode.TryCreateFrom(WriteSynthFile(owner));
            Assert.NotNull(node, "TryCreateFrom(search-probe.dat)");
            return node;
        }

        /// <summary>Полный обход «за один кадр»: TerminateOnDiscover=false, как «Replace All» в десктопном
        /// FindReplace.cs:212-225.</summary>
        private static RecordingSearchState RunContinuous (DataNode root, string name, string value)
        {
            RecordingSearchState st = new RecordingSearchState {
                RootNode = root,
                SearchName = name,
                SearchValue = value,
                TerminateOnDiscover = false,
            };
            new SearchWorker(st).Run();
            return st;
        }

        // ---------- тесты ----------

        [Test("уровни семантики NameValueSearchState: значения по умолчанию и TestNode без фильтров")]
        public void SearchStateDefaultsAndSemantics ()
        {
            RecordingSearchState st = new RecordingSearchState();
            Assert.True(st.TerminateOnDiscover, "TerminateOnDiscover по умолчанию true (десктопный Find Next)");
            Assert.AreEqual(0.5f, st.ProgressRate, "ProgressRate по умолчанию 0.5 сек");
            Assert.False(st.IsTerminated, "IsTerminated по умолчанию false");
            Assert.IsNull(st.State, "итератор обхода по умолчанию null — Run() его создаст");

            NbtFileDataNode file = OpenSynth(nameof(SearchStateDefaultsAndSemantics));
            file.Expand();
            DataNode alpha = ModelApi.Find(file, "alpha");

            // без заданных фильтров TestNode истинен для любого узла-тега
            st.SearchName = null;
            st.SearchValue = null;
            Assert.True(st.TestNode(alpha), "оба фильтра null → true");
            Assert.True(st.TestNode(file), "узел файла тоже «проходит» TestNode, но воркер его не проверяет");

            // имя и значение — И (оба фильтра должны сработать)
            st.SearchName = "alpha";
            st.SearchValue = "неткого";
            Assert.False(st.TestNode(alpha), "один фильтр выполнен, второй нет → false");
            st.SearchValue = "10";
            Assert.True(st.TestNode(alpha), "оба фильтра выполнены → true");

            // регистронезависимость и подстрока
            st.SearchName = "ALPHA";
            st.SearchValue = null;
            Assert.True(st.TestNode(alpha), "имя ALPHa против alpha — регистронезависимо");
            st.SearchName = "lph";
            Assert.True(st.TestNode(alpha), "поиск подстроки, а не точного имени");
            st.SearchName = "alpha";
            st.SearchValue = "phabeta";
            Assert.False(st.TestNode(alpha), "у alpha значение 'alpha: 10' не содержит phabeta");

            // элемент TAG_List: NodeName == null ⇒ имя matching невозможен
            DataNode item0 = ModelApi.Find(file, "items", "0");
            Assert.IsNull(item0.NodeName, "у элемента TAG_List имени нет");
            st.SearchName = "apple";
            st.SearchValue = null;
            Assert.False(st.TestNode(item0), "элемент списка не может совпасть по имени");
            st.SearchName = null;
            st.SearchValue = "apple";
            Assert.True(st.TestNode(item0), "элемент списка совпадает по значению (NodeDisplay = значение тега)");
        }

        [Test("полный обход синтезированного дерева: 14 тегов, DFS-порядок и все пути NodePath")]
        public void FullTraversalOrderIsDepthFirst ()
        {
            NbtFileDataNode file = OpenSynth(nameof(FullTraversalOrderIsDepthFirst));
            RecordingSearchState st = RunContinuous(file, null, null);

            Assert.AreEqual(SynthTagNodes, st.Discovered.Count, "число совпадений = все теги дерева");
            Assert.True(st.IsTerminated, "обход завершён → IsTerminated=true");
            Assert.AreEqual(1, st.EndCalls, "EndCallback ровно один раз");

            // Порядок — префиксный DFS; дети compound'а идут по TagKey (сначала TagType, затем имя),
            // дети TAG_List — по индексу. Имена в фикстуре подобраны так, что culture- и ordinal-сравнение совпадают.
            Assert.Sequence(new[] {
                "/search-probe.dat/flag",
                "/search-probe.dat/alpha",
                "/search-probe.dat/alphabeta",
                "/search-probe.dat/note",
                "/search-probe.dat/items",
                "/search-probe.dat/items/0",
                "/search-probe.dat/items/1",
                "/search-probe.dat/pos",
                "/search-probe.dat/pos/0",
                "/search-probe.dat/pos/1",
                "/search-probe.dat/pos/2",
                "/search-probe.dat/deep",
                "/search-probe.dat/deep/deeper",
                "/search-probe.dat/deep/deeper/alpha",
            }, st.PathsOfMatches(), "полный обход: DFS + TagKey-сортировка детей compound + индексные пути TAG_List");

            // сам узел файла никогда не матчится (он не TagDataNode)
            Assert.False(st.Discovered.Any(n => ReferenceEquals(n, file)), "узловой файл в результатах отсутствует");
        }

        [Test("лимит результата = число вызовов Run(): TerminateOnDiscover=true даёт по совпадению за кадр")]
        public void OneDiscoveryPerRunCallIsTheResultLimit ()
        {
            NbtFileDataNode file = OpenSynth(nameof(OneDiscoveryPerRunCallIsTheResultLimit));
            RecordingSearchState st = new RecordingSearchState {
                RootNode = file,
                SearchName = "alpha",
            };
            Assert.True(st.TerminateOnDiscover, "режим «Find Next» включён по умолчанию");

            int frames = 0;
            while (!st.IsTerminated && frames < 10) {
                new SearchWorker(st).Run();   // десктоп создаёт новый воркер на тот же state (MainForm.cs:373-393)
                frames++;
            }

            Assert.AreEqual(4, frames, "кадры: 3 совпадения + финальный прогон до EndCallback");
            Assert.AreEqual(3, st.Discovered.Count, "число найденных узлов");
            Assert.Sequence(new[] {
                "/search-probe.dat/alpha",
                "/search-probe.dat/alphabeta",
                "/search-probe.dat/deep/deeper/alpha",
            }, st.PathsOfMatches(), "совпадения по имени 'alpha' в порядке DFS");
            Assert.AreEqual(1, st.EndCalls, "EndCallback только в последнем кадре");
            Assert.True(st.IsTerminated, "после исчерпания итератора — IsTerminated");
        }

        [Test("повторный запуск: State=null перезапускает обход, изменённое дерево не сворачивается")]
        public void RestartAndModifiedTreeKeepsExpanded ()
        {
            NbtFileDataNode file = OpenSynth(nameof(RestartAndModifiedTreeKeepsExpanded));

            RecordingSearchState first = RunContinuous(file, "note", null);
            Assert.AreEqual(1, first.Discovered.Count, "первый обход: одно совпадение");
            Assert.False(file.IsExpanded, "после обхода незакрытые узлы свёрнуты (легаси-механика Collapse)");

            // сброс состояния — новый обход даёт то же совпадение
            first.State = null;
            first.IsTerminated = false;
            first.Discovered.Clear();
            new SearchWorker(first).Run();
            Assert.AreEqual(1, first.Discovered.Count, "перезапуск обхода тем же state");

            // изменённое дерево: Collapse() молча отказывает (DataNode.Collapse требует !IsModified)
            file.Expand();
            Assert.True(ModelApi.EditScalar(ModelApi.Find(file, "deep", "deeper", "alpha"), 999), "правка внутри deep/deeper");
            RecordingSearchState second = RunContinuous(file, "alpha", null);
            Assert.AreEqual(3, second.Discovered.Count, "правка не мешает поиску");
            Assert.True(file.IsExpanded, "изменённый корневой узел не сворачивается после поиска");
            Assert.True(file.Nodes.OfType<TagDataNode.Container>().First(c => c.NodeName == "deep").IsExpanded,
                "изменённая ветка deep остаётся раскрытой");
            file.Release();
        }

        [Test("сворачивание после поиска: CollapseCallback на каждый раскрытый воркером узел (15 из 15)")]
        public void WorkerCollapsesWhatItExpanded ()
        {
            NbtFileDataNode file = OpenSynth(nameof(WorkerCollapsesWhatItExpanded));
            Assert.False(file.IsExpanded, "файл до поиска не раскрыт");

            RecordingSearchState st = RunContinuous(file, null, null);
            Assert.AreEqual(SynthVisitedNodes, st.Collapsed.Count,
                "узлов, раскрытых воркером (14 тегов + узел файла), и все они свёрнуты");
            Assert.Sequence(st.CollapsedPaths.OrderBy(p => p, StringComparer.Ordinal).ToList(),
                (new[] { "/search-probe.dat" }.Concat(st.DiscoveredPaths))
                    .OrderBy(p => p, StringComparer.Ordinal).ToList(),
                "свёрнуты ровно те же узлы, что обойдены (плюс корень файла)");
            Assert.False(file.IsExpanded, "узел файла свёрнут");
        }

        [Test("легаси-ловушка: после обхода сохранённые узлы отвязаны — их NodePath вырождается в '/*'")]
        public void DetachedAfterSearchKeepsOnlyStarPath ()
        {
            NbtFileDataNode file = OpenSynth(nameof(DetachedAfterSearchKeepsOnlyStarPath));
            RecordingSearchState st = RunContinuous(file, "alphabeta", null);

            Assert.AreEqual(1, st.Discovered.Count, "одно совпадение");
            Assert.AreEqual("/search-probe.dat/alphabeta", st.DiscoveredPaths[0], "путь в момент колбэка корректен");

            DataNode match = st.Discovered[0];
            Assert.IsNull(match.Parent, "после сворачивания ветки узел отвязан от родителя (Release → Nodes.Clear)");
            Assert.AreEqual("/*", match.NodePath, "NodePath сохранённого узла после обхода — '/*' (имя тоже потеряно)");
            Assert.IsNull(match.NodeName, "NodeName требует родителя-контейнера");
            // UI (десктоп/Android) обязан использовать узел сразу в момент discovery либо перевыбирать
            // его по сохранённому пути, а не держать ссылку между кадрами.
            Assert.True(ReferenceEquals(match.Root, match), "Root отвязанного узла — он сам");
        }

        [Test("поиск по реальной фикстуре level.dat 1.8.3: числа совпадений из эталонного дампа")]
        public void SearchOnLevelDatMatchesReferenceDump ()
        {
            string copy = TestEnv.WorkCopy(nameof(SearchOnLevelDatMatchesReferenceDump), LevelRel);
            NbtFileDataNode file = NbtFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(file, "TryCreateFrom(level.dat)");

            Assert.AreEqual(LevelTagNodes, RunContinuous(file, null, null).Discovered.Count,
                "все теги level.dat = 114 (115 узлов дампа NBTUtil минус узел файла)");
            Assert.AreEqual(LevelNameSpawn, RunContinuous(file, "Spawn", null).Discovered.Count,
                "имена, содержащие 'Spawn': SpawnX, SpawnY, SpawnZ, doMobSpawning");
            Assert.AreEqual(LevelNameSpawn, RunContinuous(file, "spawn", null).Discovered.Count,
                "тот же поиск в нижнем регистре");
            Assert.AreEqual(LevelNameBorder, RunContinuous(file, "Border", null).Discovered.Count,
                "имена, содержащие 'Border'");
            Assert.AreEqual(LevelNameBase, RunContinuous(file, "Base", null).Discovered.Count,
                "теги Base в 4 compound'ах Player/Attributes");
            Assert.AreEqual(LevelValueTrue, RunContinuous(file, null, "true").Discovered.Count,
                "значения 'true' в GameRules");
            Assert.AreEqual(LevelValue200, RunContinuous(file, null, "200").Discovered.Count,
                "единственное отображение с '200' — SpawnX: 200");
            Assert.AreEqual(0, RunContinuous(file, "NoSuchTagAtAll", null).Discovered.Count,
                "несуществующее имя даёт пустой результат");
        }

        [Test("поиск по level.dat: имя И значение, value-поиск по NodeDisplay и индексные пути TAG_List")]
        public void NameAndValueCombosAndListPaths ()
        {
            string copy = TestEnv.WorkCopy(nameof(NameAndValueCombosAndListPaths), LevelRel);
            NbtFileDataNode file = NbtFileDataNode.TryCreateFrom(copy);

            // ОБА фильтра (И): Border* со значением 60000000
            RecordingSearchState both = RunContinuous(file, "Border", "60000000");
            Assert.Sequence(new[] { "/level.dat/Data/BorderSize", "/level.dat/Data/BorderSizeLerpTarget" },
                both.PathsOfMatches(), "фильтры имени И значения (оба должны выполниться)");

            // value-поиск находит и ИМЕНА, потому что NodeDisplay скаляра = «имя: значение»
            Assert.Sequence(new[] { "/level.dat/Data/SpawnX" },
                RunContinuous(file, null, "SpawnX").PathsOfMatches(),
                "поиск по значению 'SpawnX' находит узел с таким именем (ловушка NodeDisplay)");

            // список Player/Pos — элементы матчатся только по значению, путь = индекс
            RecordingSearchState pos = RunContinuous(file, null, "195");
            Assert.Sequence(new[] { "/level.dat/Data/Player/Pos/0" }, pos.PathsOfMatches(),
                "элемент TAG_List найден по значению, NodePath использует индекс (report.md §6)");
            Assert.Sequence(new[] { "/level.dat/Data/Player/Pos" },
                RunContinuous(file, "Pos", null).PathsOfMatches(),
                "по имени матчится только сам тег-список, но не его элементы");

            // имя+значение, которые пересекаются только у разных узлов → пустой результат
            Assert.AreEqual(0, RunContinuous(file, "Spawn", "60000000").Discovered.Count,
                "у SpawnX нет подстроки 60000000 → И-условие не выполнено");
        }

        [Test("поиск внутри region-дерева (r.0.0.mca): 35 чанков × Level/xPos, обход раскрывает чанки лениво")]
        public void SearchTraversesRegionChunkTree ()
        {
            string copy = TestEnv.WorkCopy(nameof(SearchTraversesRegionChunkTree), RegionRel);
            RegionFileDataNode region = RegionFileDataNode.TryCreateFrom(copy);
            Assert.NotNull(region, "TryCreateFrom(r.0.0.mca)");

            RecordingSearchState xp = RunContinuous(region, "xPos", null);
            Assert.AreEqual(35, xp.Discovered.Count, "по одному Level/xPos на каждый из 35 чанков фикстуры");
            Assert.Sequence(new[] { "/r.0.0.mca/0.3/Level/xPos" },
                xp.PathsOfMatches().Take(1).ToList(), "путь первого совпадения: чанк 0.3 (индексные имена чанков)");
            Assert.AreEqual(35, RunContinuous(region, "Level", null).Discovered.Count, "35 тегов Level");
            Assert.AreEqual(0, RunContinuous(region, "SessionIcon", null).Discovered.Count, "несуществующего имени в region нет");
            Assert.False(region.IsExpanded, "после обхода узел region свёрнут обратно");
        }

        [Test("отмена и пустой корень: Cancel() до Run() завершает обход без совпадений")]
        public void CancelAndEmptyRootTerminatesWithoutMatches ()
        {
            NbtFileDataNode file = OpenSynth(nameof(CancelAndEmptyRootTerminatesWithoutMatches));
            RecordingSearchState st = new RecordingSearchState {
                RootNode = file,
                SearchName = "alpha",
            };
            SearchWorker worker = new SearchWorker(st);
            worker.Cancel();
            worker.Run();

            Assert.AreEqual(0, st.Discovered.Count, "отменённый обход не даёт совпадений");
            Assert.AreEqual(1, st.EndCalls, "EndCallback вызван (MoveNext сразу false)");
            Assert.True(st.IsTerminated, "обход помечен завершённым");

            RecordingSearchState empty = new RecordingSearchState { RootNode = null, SearchName = "any" };
            new SearchWorker(empty).Run();
            Assert.AreEqual(0, empty.Discovered.Count, "пустой корень: 0 совпадений");
            Assert.AreEqual(1, empty.EndCalls, "пустой корень завершается EndCallback");
        }

        [Test("ProgressRate отсекает ProgressCallback; Collapse/Discover не зависят от прогресса")]
        public void ProgressCallbacksAreRateGated ()
        {
            NbtFileDataNode file = OpenSynth(nameof(ProgressCallbacksAreRateGated));
            RecordingSearchState st = new RecordingSearchState {
                RootNode = file,
                SearchName = null,
                SearchValue = null,
                TerminateOnDiscover = false,
                ProgressRate = float.MaxValue,     // никогда не превысить накопленное время
            };
            new SearchWorker(st).Run();
            Assert.AreEqual(0, st.ProgressCalls, "ProgressRate=float.MaxValue → ProgressCallback не вызывается");
            Assert.AreEqual(SynthTagNodes, st.Discovered.Count, "на число совпадений прогресс не влияет");
            Assert.AreEqual(SynthVisitedNodes, st.Collapsed.Count, "и на сворачивание тоже");
        }

        [Test("поиск от дочернего узла как корня: matчатся только поддеревья ниже корня поиска")]
        public void SearchFromNestedRootSeesOnlySubtree ()
        {
            NbtFileDataNode file = OpenSynth(nameof(SearchFromNestedRootSeesOnlySubtree));
            file.Expand();
            DataNode deep = ModelApi.Find(file, "deep");

            RecordingSearchState st = RunContinuous(deep, null, null);
            Assert.Sequence(new[] { "/search-probe.dat/deep", "/search-probe.dat/deep/deeper", "/search-probe.dat/deep/deeper/alpha" },
                st.PathsOfMatches(), "обход от compound-узла глубже: 3 совпадения, пути полные от корня файла");

            RecordingSearchState list = RunContinuous(ModelApi.Find(file, "items"), null, null);
            Assert.Sequence(new[] { "/search-probe.dat/items", "/search-probe.dat/items/0", "/search-probe.dat/items/1" },
                list.PathsOfMatches(), "обход от TAG_List: сам список и его элементы по индексам");
        }

        [Test("легаси: TerminateOnDiscover=true не даёт EndCallback, пока итератор не исчерпан; IsTerminated выставляют вручную")]
        public void TerminatedFlagOnlySetAtIteratorEnd ()
        {
            NbtFileDataNode file = OpenSynth(nameof(TerminatedFlagOnlySetAtIteratorEnd));
            RecordingSearchState st = new RecordingSearchState { RootNode = file, SearchName = "alpha" };

            new SearchWorker(st).Run();
            Assert.AreEqual(1, st.Discovered.Count, "первый кадр — одно совпадение");
            Assert.AreEqual(0, st.EndCalls, "EndCallback не вызван: итератор ещё жив");
            Assert.False(st.IsTerminated, "IsTerminated=false, хотя «найдено» уже есть");
            Assert.NotNull(st.State, "итератор сохранён в state для следующего кадра");

            // легаси-особенность: десктоп при отмене просто выбрасывает state (worker.Cancel(); _searchState = null),
            // повторный Run() на «незавершённом» state продолжает с того же места
            new SearchWorker(st).Run();
            Assert.AreEqual(2, st.Discovered.Count, "второй кадр продолжает обход");
        }
    }
}
