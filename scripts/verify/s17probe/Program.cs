using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer.Android;
using NBTExplorer.Model;

namespace S17Probe
{
    // Headless-проверка фазы S17 (пункт меню «Select all»): ЧИСТЫЙ слой
    // `NBTExplorer.Android\NbtTreeMenuLogic.cs` (`MenuItem.SelectAll`, токен `selectall`,
    // расширение алфавита `MenuRx`), collector всех потомков `NbtBatchLogic.CollectDescendantPaths`
    // и ДИСЦИПЛИНА проводки в `MainActivity.cs` / `strings.xml`.
    //
    // S17 — Android-дополнение семейства `Confirm Delete` (S11b) / `Select children` (S16):
    // десктопного канона «select all» для дерева НЕТ (единственный SelectAll на десктопе —
    // вендорский `Be.Windows.Forms.HexBox`, на Android уже реализован кнопкой `selall`).
    // Канон: `Select all` = ВСЕ ПОТОМКИ узла (рекурсивно, DFS pre-order в порядке модели),
    // БЕЗ самого узла; включение — тот же гейт детей, что у `SelectChildren`; порядок в меню:
    // expand-блок, move-блок, SelectChildren, SelectAll; скриптовый вид `nbte-act` НЕ вводится
    // (whitelist `AllKinds` = 30 не менялся); `strings.xml` не меняется.
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s17work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона.
    internal static class Program
    {
        private static int _checks;
        private static int _failed;

        private static string _repoRoot;
        private static string _workDir;

        // ---- фикстуры (манифест Tests\Fixtures\FIXTURES.md) ----
        private const string LevelRel = "1_8_3-survival/level.dat";
        private const string LevelSha = "4858C101B70065BE3BE67268F3EA43BA2CBBAC25961119D741AF59F0CB7D3B57";
        private const string RegionRel = "1_7_10-survival/region/r.0.0.mca";
        private const string RegionSha = "0B26A4BDBFC22BB09328E009D2C48CD6458482B03035C507959C78E958B75E3D";

        // ---- ЭТАЛОН артефактов модели (report.md §5): модель НЕ правится ----
        private const string ModelReleaseRel = "NBTModel\\bin\\Release\\net8.0\\NBTModel.dll";
        private const string ModelDebugRel = "NBTModel\\bin\\Debug\\net8.0\\NBTModel.dll";
        private const string ModelReleaseSha = "21000CFF9CC47FFF5EBFE815BB2BD78D96041A5B953036C97A3F5D3CF06E6DB7";
        private const string ModelDebugSha = "864576593969BC123A5E017F82FB3654E21941798FBA01C189CD35BCDE0F1A59";
        private const long ModelReleaseSize = 61440L;
        private const long ModelDebugSize = 70144L;

        // ---- эталоны исходников ПОСЛЕ правок фазы S17 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку). Правлены фазами S17:
        //      `NbtTreeMenuLogic.cs` (+ SelectAll), `NbtBatchLogic.cs` (+ collector),
        //      `NbtProbeLog.cs` (алфавит `items=` +selectall), `MainActivity.cs` (проводка).
        //      S20: `MainActivity.cs` (ряд браузера) + `strings.xml` +1 запись `act_refresh`
        //      (тексты пунктов меню — литералы чистого слоя); `NbtEditScript.cs` ЗАМОРОЖЕН (вид `selectall` НЕ вводился) ----
        private const int MainActivityLines = 7238;
        private const long MainActivityBytes = 459346L;
        private const int MenuLines = 275;
        private const long MenuBytes = 18827L;
        private const int BatchLines = 796;
        private const long BatchBytes = 44352L;
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // NbtEditScript.cs — ЗАМОРОЖЕН (вид `selectall` НЕ вводился — меню только интерактив):
        // эталон s15probe/s16probe.
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В КОДЕ, комментарии сняты; числа
        //      ИЗМЕРЕНЫ после правок фазы S17) ----
        private const int MainSelectAllCore = 2;            // определение + вызов из диалога меню
        private const int MainSelectAllCase = 1;            // case MenuItem.SelectAll
        private const int MainCollectDescendantPaths = 1;   // вызов collector-а в SelectAllCore
        private const int MainLayerRefs = 18;               // было 17 (S16) + case SelectAll
        private const int MainBatchRefs = 8;                // было 7 (S11b/S12a) + collector
        private const int MainSelectAddKind = 4;            // было 3 (S16) + вызов в SelectAllCore
        private const int MainSelectCoreCalls = 4;          // было 3 (S16) + вызов в SelectAllCore
        private const int MainLogLiteral = 0;               // литералов logcat-форматов в MainActivity нет

        // ---- ИЗМЕРЕННЫЕ числа потомков (замер THIS-зонд, первый прогон; закреплены как
        //      эталон: Data = 113 (заведомо > 36 — внутри Player/Attributes и т.д.),
        //      Player = 62; Pos = 3 — проверяется отдельно) ----
        private const int DataDescendants = 113;
        private const int PlayerDescendants = 62;

        // число .cs в каталоге Android-проекта (фаза S17 новых файлов НЕ добавляла)
        private const int ProjectCsFiles = 20;

        // ============================================================
        //  мини-раннер
        // ============================================================

        private static void Check (bool condition, string what)
        {
            _checks++;
            if (condition) {
                Console.WriteLine ("OK   " + what);
            } else {
                _failed++;
                Console.WriteLine ("FAIL " + what);
            }
        }

        private static void EqS (string actual, string expected, string what)
        {
            bool same = (actual == null) ? expected == null : actual == expected;
            Check (same, what + "  [ожидалось=" + Show (expected) + " факт=" + Show (actual) + "]");
        }

        private static void EqI (int actual, int expected, string what)
        {
            Check (actual == expected, what + "  [ожидалось=" + Num (expected) + " факт=" + Num (actual) + "]");
        }

        private static void EqL (long actual, long expected, string what)
        {
            Check (actual == expected, what + "  [ожидалось=" + Num (expected) + " факт=" + Num (actual) + "]");
        }

        private static string Show (object value)
        {
            if (value == null)
                return "<null>";

            string s = value.ToString ();
            return "\"" + s.Replace ("\n", "\\n").Replace ("\r", "\\r").Replace ("\t", "\\t") + "\"";
        }

        private static string Num (long v)
        {
            return v.ToString (CultureInfo.InvariantCulture);
        }

        private static string Num (int v)
        {
            return v.ToString (CultureInfo.InvariantCulture);
        }

        private static int CountOccurrences (string text, string needle)
        {
            int n = 0;
            int i = 0;

            while ((i = text.IndexOf (needle, i, StringComparison.Ordinal)) >= 0) {
                n++;
                i += needle.Length;
            }

            return n;
        }

        // Снять комментарии: запретительные проверки обязаны смотреть на КОД, а не на комментарии,
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s16probe).
        private static string StripComments (string text)
        {
            StringBuilder sb = new StringBuilder ();

            foreach (string line in (text ?? "").Replace ("\r\n", "\n").Split ('\n')) {
                int idx = line.IndexOf ("//", StringComparison.Ordinal);

                if (idx >= 0)
                    sb.Append (line.Substring (0, idx));
                else
                    sb.Append (line);

                sb.Append ('\n');
            }

            return sb.ToString ();
        }

        private static string[] LinesOf (string text)
        {
            return (text ?? "").Replace ("\r\n", "\n").Split ('\n');
        }

        // Снять XML-комментарии (для csproj): запретительные проверки обязаны смотреть на ЭЛЕМЕНТЫ.
        private static string StripXmlComments (string text)
        {
            string s = text ?? "";
            StringBuilder sb = new StringBuilder ();
            int i = 0;

            while (i < s.Length) {
                int open = s.IndexOf ("<!--", i, StringComparison.Ordinal);

                if (open < 0) {
                    sb.Append (s.Substring (i));
                    break;
                }

                sb.Append (s.Substring (i, open - i));
                int close = s.IndexOf ("-->", open + 4, StringComparison.Ordinal);

                if (close < 0)
                    break;

                i = close + 3;
            }

            return sb.ToString ().Replace ("\r\n", "\n");
        }

        private static string ReadSource (string rel)
        {
            string path = RepoPath (rel.Replace ('\\', Path.DirectorySeparatorChar));

            if (!File.Exists (path))
                return null;

            return File.ReadAllText (path);
        }

        private static string LoggedEmit (Action emit)
        {
            Log.Clear ();
            emit ();

            return Log.Last ();
        }

        private static void RxOk (string line, Regex rx, string what)
        {
            Check (rx.IsMatch (line ?? ""), what);
        }

        private static void RxNo (string line, Regex rx, string what)
        {
            Check (!rx.IsMatch (line ?? ""), what);
        }

        // ============================================================
        //  инфраструктура: репозиторий, временный каталог, фикстуры
        // ============================================================

        private static string FindRepoRoot ()
        {
            DirectoryInfo dir = new DirectoryInfo (AppContext.BaseDirectory);

            while (dir != null) {
                if (File.Exists (Path.Combine (dir.FullName, "NBTExplorer.sln")))
                    return dir.FullName;

                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException ("NBTExplorer.sln не найден выше " + AppContext.BaseDirectory);
        }

        private static string RepoPath (params string[] parts)
        {
            string[] full = new string[parts.Length + 1];
            full[0] = _repoRoot;
            for (int i = 0; i < parts.Length; i++)
                full[i + 1] = parts[i];

            return Path.Combine (full);
        }

        private static string Fixture (string rel)
        {
            return RepoPath ("Tests", "Fixtures", "Substrate.Tests", rel.Replace ('/', Path.DirectorySeparatorChar));
        }

        private static string TempCopy (string rel, string sub)
        {
            string src = Fixture (rel);
            string dir = string.IsNullOrEmpty (sub) ? _workDir : Path.Combine (_workDir, sub);
            Directory.CreateDirectory (dir);

            string dst = Path.Combine (dir, Path.GetFileName (src));
            File.Copy (src, dst, true);

            return dst;
        }

        private static string Sha256 (string path)
        {
            if (!File.Exists (path))
                return null;

            using (FileStream s = File.OpenRead (path))
            using (SHA256 sha = SHA256.Create ()) {
                byte[] h = sha.ComputeHash (s);
                StringBuilder sb = new StringBuilder (h.Length * 2);

                for (int i = 0; i < h.Length; i++)
                    sb.Append (h[i].ToString ("X2", CultureInfo.InvariantCulture));

                return sb.ToString ();
            }
        }

        // Хеш файла, который ДЕРЖИТ ОТКРЫТЫМ модель region-файла (`RegionFile` не закрывает handle):
        // тот же приём, что у s11bprobe…s16probe.
        private static string Sha256Shared (string path)
        {
            try {
                using (FileStream s = new FileStream (path, FileMode.Open, FileAccess.Read,
                                                      FileShare.ReadWrite | FileShare.Delete))
                using (SHA256 sha = SHA256.Create ()) {
                    byte[] h = sha.ComputeHash (s);
                    StringBuilder sb = new StringBuilder (h.Length * 2);

                    for (int i = 0; i < h.Length; i++)
                        sb.Append (h[i].ToString ("X2", CultureInfo.InvariantCulture));

                    return sb.ToString ();
                }
            } catch (Exception) {
                return null;
            }
        }

        private static long SizeOf (string path)
        {
            return File.Exists (path) ? new FileInfo (path).Length : -1;
        }

        private static byte[] FirstThree (string path)
        {
            if (!File.Exists (path))
                return new byte[3];

            byte[] all = File.ReadAllBytes (path);

            if (all.Length < 3)
                return all;

            return new byte[] { all[0], all[1], all[2] };
        }

        // Побайговое равенство (без LINQ — дисциплина явных циклов проекта).
        private static bool ByteEquals (byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;

            for (int i = 0; i < a.Length; i++) {
                if (a[i] != b[i])
                    return false;
            }

            return true;
        }

        private static void TryDeleteTree (string dir)
        {
            // модель держит handle открытых файлов до сборки мусора (`NbtFileDataNode`),
            // поэтому перед удалением временного каталога принудительно освобождаем конечные объекты
            for (int attempt = 0; attempt < 3; attempt++) {
                try {
                    if (!Directory.Exists (dir))
                        return;

                    Directory.Delete (dir, true);
                    return;
                } catch (Exception e) {
                    if (attempt == 2) {
                        Console.WriteLine ("NOTE   не удалён временный каталог " + dir + ": " + e.Message);
                        return;
                    }

                    GC.Collect ();
                    GC.WaitForPendingFinalizers ();
                    GC.Collect ();
                }
            }
        }

        // ============================================================
        //  работа с моделью (только штатные операции модели)
        // ============================================================

        // Спуск по сегментам `NodePathName`: у compound-детей это имя, у детей TAG_List — индекс.
        // Каждый проходимый узел ОБЯЗАН быть раскрыт (ленивое чтение).
        private static DataNode Child (DataNode parent, string pathName)
        {
            if (parent == null)
                return null;

            parent.Expand ();

            foreach (DataNode c in parent.Nodes) {
                if (c.NodePathName == pathName)
                    return c;
            }

            return null;
        }

        private static DataNode Walk (DataNode root, params string[] segs)
        {
            DataNode node = root;

            for (int i = 0; i < segs.Length; i++) {
                node = Child (node, segs[i]);

                if (node == null)
                    return null;
            }

            return node;
        }

        private static DataNode FirstChild (DataNode node)
        {
            if (node == null)
                return null;

            foreach (DataNode c in node.Nodes)
                return c;

            return null;
        }

        // Композиция меню узла в каноне лога: токены через запятую (`items=`), отказ — отдельно.
        private static string MenuTokens (DataNode node, out string refusal)
        {
            List<NbtTreeMenuLogic.MenuItem> items = NbtTreeMenuLogic.BuildMenu (node, out refusal);

            return NbtTreeMenuLogic.MenuItemsText (items);
        }

        // НЕЗАВИСИМЫЙ ручной обход потомков для сверки порядка collector-а: явный стек (в
        // отличие от рекурсивного collector-а), дети в стек кладутся в ОБРАТНОМ порядке,
        // чтобы снятие с вершины давало порядок модели (DFS pre-order). Узел-корень в
        // результат НЕ кладётся (тот же канон, что у collector-а).
        private static List<string> ReferenceDescendantPaths (DataNode node)
        {
            List<string> result = new List<string> ();

            if (node == null)
                return result;

            List<DataNode> stack = new List<DataNode> ();

            // Дети корня: в обратном порядке — вершина стека снимается первой, значит
            // порядок снятия совпадёт с порядком модели. `DataNodeCollection` не индексируется —
            // дети копируются в массив явным циклом.
            DataNode[] rootChildren = new DataNode[node.Nodes.Count];
            int rootCount = 0;

            foreach (DataNode c in node.Nodes)
                rootChildren[rootCount++] = c;

            for (int i = rootCount - 1; i >= 0; i--)
                stack.Add (rootChildren[i]);

            while (stack.Count > 0) {
                DataNode current = stack[stack.Count - 1];
                stack.RemoveAt (stack.Count - 1);

                current.Expand ();
                result.Add (current.NodePath);

                DataNode[] children = new DataNode[current.Nodes.Count];
                int count = 0;

                foreach (DataNode c in current.Nodes)
                    children[count++] = c;

                for (int i = count - 1; i >= 0; i--)
                    stack.Add (children[i]);
            }

            return result;
        }

        // ============================================================
        //  СЕКЦИЯ 1. композиция меню после расширения S17 (+selectall)
        // ============================================================

        private static void MenuConfigChecks ()
        {
            Console.WriteLine ("--- 1. композиция меню после расширения S17 (+selectall; узлы копий level.dat и r.0.0.mca) ---");

            // ---- level.dat ----
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "menu17-level"));
            Check (doc != null, "копия level.dat открыта");

            if (doc != null) {
                string refusal;

                // (А) Data (compound, СВЁРНУТ) → [expand, selectchildren, selectall]
                //     (порядок S17: expand-блок, move-блок (нет — не reorderable),
                //      SelectChildren, SelectAll — от узкого к широкому)
                DataNode data = Walk (doc, "Data");
                Check (data != null, "узел Data найден под корнем level.dat");
                EqS (MenuTokens (data, out refusal), "expand,selectchildren,selectall",
                     "Data (compound, свёрнут): [expand, selectchildren, selectall]");
                EqS (refusal, null, "Data: отказа нет");

                // (Б) Player (compound, свёрнут) → тот же состав
                DataNode player = Walk (doc, "Data", "Player");
                EqS (MenuTokens (player, out refusal), "expand,selectchildren,selectall",
                     "Player (compound, свёрнут): [expand, selectchildren, selectall]");

                // (В) листовой скаляр Difficulty: детей нет → ПУСТОЕ меню = отказ `no menu items`
                //     ( Select all на листе НЕ включается — отказ не меняется)
                DataNode diff = Walk (doc, "Data", "Difficulty");
                EqI (NbtTreeMenuLogic.BuildMenu (diff, out refusal).Count, 0,
                     "Difficulty (листовой скаляр): меню пусто (Select all НЕ включается)");
                EqS (refusal, NbtTreeMenuLogic.NoMenuItemsError, "Difficulty: отказ `no menu items`");
                EqS (MenuTokens (diff, out refusal), "-", "Difficulty: канон `items=` пустого списка — `-`");

                // (Г) null-узел → отказ `node required` (не меняется)
                List<NbtTreeMenuLogic.MenuItem> nullMenu = NbtTreeMenuLogic.BuildMenu (null, out refusal);
                EqI (nullMenu.Count, 0, "null-узел: меню пусто");
                EqS (refusal, NbtTreeMenuLogic.NodeRequiredError, "null-узел: отказ `node required`");

                // (Д) Data ПОСЛЕ Expand → [collapse, expandchildren, expandtree, selectchildren, selectall]
                data.Expand ();
                EqS (MenuTokens (data, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "Data (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (Е) reorderable-ЛИСТ без детей (ребёнок Pos, TAG_Double; родитель TAG_List):
                //     [moveup, movedown] — select-пунктов НЕТ (гейт детей не пройден)
                DataNode pos = Walk (doc, "Data", "Player", "Pos");
                pos.Expand ();
                DataNode posChild = FirstChild (pos);
                Check (posChild != null, "ребёнок списка Pos найден");
                EqS (MenuTokens (posChild, out refusal), "moveup,movedown",
                     "ребёнок Pos (скаляр, лист, reorderable, БЕЗ детей): [moveup, movedown] — select-пунктов НЕТ");
                EqS (refusal, null, "ребёнок Pos: отказа нет");
            }

            // ---- r.0.0.mca ----
            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (TempCopy (RegionRel, "menu17-region"));
            Check (reg != null, "копия r.0.0.mca открыта");

            if (reg != null) {
                string refusal;

                // (Ж) reorderable-ребёнок списка Sections (compound, свёрнут, С детьми;
                //     родитель TAG_List → reorderable):
                //     [expand, moveup, movedown, selectchildren, selectall]
                DataNode chunk = Walk (reg, "0.3");
                Check (chunk != null, "чанок 0.3 найден под корнем region");

                if (chunk != null) {
                    DataNode sections = Walk (chunk, "Level", "Sections");
                    Check (sections != null, "список Sections найден под Level");

                    if (sections != null) {
                        sections.Expand ();
                        DataNode section0 = FirstChild (sections);
                        Check (section0 != null, "первый ребёнок списка Sections найден");

                        if (section0 != null) {
                            EqS (MenuTokens (section0, out refusal), "expand,moveup,movedown,selectchildren,selectall",
                                 "ребёнок Sections (compound, свёрнут, reorderable, С детьми): [expand, moveup, movedown, selectchildren, selectall]");
                            EqS (refusal, null, "ребёнок Sections: отказа нет");
                        }
                    }

                    // (З) листовой скаляр V → отказ (не меняется)
                    DataNode v = Walk (chunk, "Level", "V");
                    EqS (MenuTokens (v, out refusal), "-", "V (листовой скаляр): меню пусто");
                    EqS (refusal, NbtTreeMenuLogic.NoMenuItemsError, "V: отказ `no menu items`");
                }
            }

            // ---- канон enum/Token/ItemText/MenuItemsText (8 членов) ----
            string[] names = Enum.GetNames (typeof (NbtTreeMenuLogic.MenuItem));
            EqI (names.Length, 8, "enum MenuItem: ровно ВОСЕМЬ членов (добавлен SelectAll — S17)");
            string[] expectedOrder = new string[] { "Collapse", "ExpandChildren", "ExpandTree", "Expand", "MoveUp", "MoveDown", "SelectChildren", "SelectAll" };

            for (int i = 0; i < expectedOrder.Length; i++)
                EqS (names[i], expectedOrder[i], "порядок членов enum MenuItem #" + Num (i));

            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.SelectAll), "selectall",
                 "Token (SelectAll) = `selectall`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.SelectAll), "Select all",
                 "ItemText (SelectAll) = `Select all`");

            // прежние токены/тексты не тронуты
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.SelectChildren), "selectchildren",
                 "Token (SelectChildren) = `selectchildren` (S16, не тронут)");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.SelectChildren), "Select children",
                 "ItemText (SelectChildren) = `Select children` (S16, не тронут)");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.Collapse), "collapse", "Token (Collapse) = `collapse`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.MoveDown), "Move Down", "ItemText (MoveDown) = `Move Down`");

            List<NbtTreeMenuLogic.MenuItem> all = new List<NbtTreeMenuLogic.MenuItem> ();

            foreach (NbtTreeMenuLogic.MenuItem item in Enum.GetValues (typeof (NbtTreeMenuLogic.MenuItem)))
                all.Add (item);

            EqS (NbtTreeMenuLogic.MenuItemsText (all), "collapse,expandchildren,expandtree,expand,moveup,movedown,selectchildren,selectall",
                 "MenuItemsText (все ВОСЕМЬ): токены через запятую в порядке списка");
            EqI (CountOccurrences (NbtTreeMenuLogic.MenuItemsText (all), ","), 7,
                 "MenuItemsText (все восемь): ровно семь запятых (8 токенов)");
            EqS (NbtTreeMenuLogic.MenuItemsText (new List<NbtTreeMenuLogic.MenuItem> ()), "-",
                 "MenuItemsText (пустой список): `-`");

            // каждый токен принадлежит алфавиту MenuRx (один источник алфавита)
            foreach (NbtTreeMenuLogic.MenuItem item in all) {
                string token = NbtTreeMenuLogic.Token (item);
                RxOk ("NBTE-MENU /x items=" + token, NbtProbeLog.MenuRx,
                      "токен `" + token + "` принадлежит алфавиту MenuRx");
            }
        }

        // ============================================================
        //  СЕКЦИЯ 2. CollectDescendantPaths на фикстуре level.dat (копии)
        // ============================================================

        private static void CollectorChecks ()
        {
            Console.WriteLine ("--- 2. CollectDescendantPaths (NbtBatchLogic): числа потомков, порядок DFS, канон путей ---");

            // ---- замер на СВЕЖЕЙ копии: Expand не падает на никогда не раскрытом поддереве ----
            NbtFileDataNode fresh = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "collect17-fresh"));
            Check (fresh != null, "свежая копия level.dat открыта (ни один узел не раскрыт)");

            if (fresh != null) {
                DataNode freshData = Walk (fresh, "Data");
                Check (freshData != null, "узел Data найден в свежей копии");

                if (freshData != null) {
                    // Канон executor-а (SelectAllCore): корень раскрыт вызывающим кодом; всё
                    // поддерево ПОД Data никогда не раскрывалось — collector обязан лениво
                    // прочитать его через Expand () на каждом ребёнке без падения.
                    freshData.Expand ();
                    List<string> freshPaths = new List<string> ();
                    int freshAdded = NbtBatchLogic.CollectDescendantPaths (freshData, freshPaths);

                    Check (true, "CollectDescendantPaths на никогда не раскрытом поддереве: ленивое чтение не упало");
                    EqI (freshAdded, DataDescendants, "число потомков Data (СВЕЖАЯ копия, поддерево никогда не раскрыто) = эталон");
                    EqI (freshPaths.Count, freshAdded, "возвращённое число = числу добавленных путей");
                    Check (!freshPaths.Contains (freshData.NodePath), "сам узел Data в список НЕ входит");
                    Check (freshPaths.Count > 36, "потомков Data заведомо > 36 (внутри Player/Attributes и т.д.): " + Num (freshPaths.Count));
                }
            }

            // ---- замер на основной копии + сверка порядка с НЕЗАВИСИМЫМ ручным обходом ----
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "collect17-level"));
            Check (doc != null, "копия level.dat открыта");

            if (doc != null) {
                DataNode data = Walk (doc, "Data");
                Check (data != null, "узел Data найден");

                if (data != null) {
                    // канон executor-а: корень раскрыт вызывающим кодом (как SelectAllCore)
                    data.Expand ();

                    List<string> paths = new List<string> ();
                    int added = NbtBatchLogic.CollectDescendantPaths (data, paths);

                    Console.WriteLine ("MEASURE  Data descendants = " + Num (added));
                    EqI (added, DataDescendants, "число потомков Data = эталон (ИЗМЕРЕНО и закреплено)");
                    EqI (paths.Count, added, "возвращённое число = числу добавленных путей");

                    // порядок = DFS pre-order: сверка с НЕЗАВИСИМЫМ ручным обходом (явный стек)
                    List<string> reference = ReferenceDescendantPaths (data);
                    EqI (reference.Count, paths.Count, "длина списка = длине эталонного обхода");

                    bool sameOrder = (reference.Count == paths.Count);

                    for (int i = 0; i < paths.Count && sameOrder; i++) {
                        if (reference[i] != paths[i])
                            sameOrder = false;
                    }

                    Check (sameOrder, "порядок = DFS pre-order в порядке модели (сверка с ручным обходом на явном стеке)");

                    // первый элемент — ПЕРВЫЙ ребёнок (pre-order: ребёнок раньше своих потомков)
                    DataNode firstChild = FirstChild (data);
                    EqS (paths[0], firstChild.NodePath, "первый путь = NodePath первого ребёнка");

                    // сам узел отсутствует
                    Check (!paths.Contains (data.NodePath), "сам узел Data в списке отсутствует");

                    // пути каноничны: нет переводов строки и разделителя канона состояния
                    bool canon = true;

                    for (int i = 0; i < paths.Count; i++) {
                        if (paths[i].Contains ("\n") || paths[i].Contains ("\r") || paths[i].Contains ("\u001F"))
                            canon = false;
                    }

                    Check (canon, "все пути каноничны: нет `\\n`/`\\r`/`\\u001F`");

                    // повторный вызов идемпотентен: тот же список (Expand повторный — no-op)
                    List<string> again = new List<string> ();
                    int againAdded = NbtBatchLogic.CollectDescendantPaths (data, again);
                    EqI (againAdded, added, "повторный вызов: то же число");

                    bool sameAgain = (again.Count == paths.Count);

                    for (int i = 0; i < paths.Count && sameAgain; i++) {
                        if (again[i] != paths[i])
                            sameAgain = false;
                    }

                    Check (sameAgain, "повторный вызов идемпотентен: тот же список в том же порядке");

                    // потомки Player
                    DataNode player = Walk (doc, "Data", "Player");
                    Check (player != null, "узел Player найден");

                    if (player != null) {
                        List<string> playerPaths = new List<string> ();
                        int playerAdded = NbtBatchLogic.CollectDescendantPaths (player, playerPaths);

                        Console.WriteLine ("MEASURE  Player descendants = " + Num (playerAdded));
                        EqI (playerAdded, PlayerDescendants, "число потомков Player = эталон (ИЗМЕРЕНО и закреплено)");
                        Check (!playerPaths.Contains (player.NodePath), "сам узел Player в списке отсутствует");
                        EqI (NbtBatchLogic.CollectDescendantPaths (player, new List<string> ()), playerAdded,
                             "повторный вызов для Player: то же число");
                    }

                    // потомки Pos = 3 скаляра (X/Y/Z — TAG_Double children TAG_List)
                    DataNode pos = Walk (doc, "Data", "Player", "Pos");
                    Check (pos != null, "список Pos найден под Player");

                    if (pos != null) {
                        List<string> posPaths = new List<string> ();
                        int posAdded = NbtBatchLogic.CollectDescendantPaths (pos, posPaths);

                        EqI (posAdded, 3, "потомков Pos = 3 (скаляры X/Y/Z)");

                        bool posScalars = true;

                        for (int i = 0; i < posPaths.Count; i++) {
                            if (!posPaths[i].Contains ("/Pos/"))
                                posScalars = false;
                        }

                        Check (posScalars, "пути потомков Pos ведут через /Pos/ (дети списка — индексы)");
                    }

                    // лист → 0
                    DataNode diff = Walk (doc, "Data", "Difficulty");
                    EqI (NbtBatchLogic.CollectDescendantPaths (diff, new List<string> ()), 0,
                         "листовой скаляр Difficulty: потомков 0");

                    // защита null
                    EqI (NbtBatchLogic.CollectDescendantPaths (null, new List<string> ()), 0,
                         "null-узел: 0 без исключения");
                    EqI (NbtBatchLogic.CollectDescendantPaths (data, null), 0,
                         "null-список: 0 без исключения");
                }
            }
        }

        // ============================================================
        //  СЕКЦИЯ 3. MenuRx: составы с selectall + прежние форматы не тронуты
        // ============================================================

        private static void MenuRxChecks ()
        {
            Console.WriteLine ("--- 3. MenuRx принимает составы с selectall; прежние форматы NBTE-MENU/CLEAR/MOVE/UNDO/STATE/JSON не меняются ---");

            // ---- законные составы S17 (все композиции секции 1) ----
            RxOk ("NBTE-MENU /level.dat/Data items=expand,selectchildren,selectall", NbtProbeLog.MenuRx,
                  "состав свёрнутого Data + selectall: законен");
            RxOk ("NBTE-MENU /level.dat/Data items=collapse,expandchildren,expandtree,selectchildren,selectall",
                  NbtProbeLog.MenuRx, "состав раскрытого Data + selectall: законен");
            RxOk ("NBTE-MENU /r.0.0.mca/0.3/Level/Sections/1 items=expand,moveup,movedown,selectchildren,selectall",
                  NbtProbeLog.MenuRx, "состав reorderable-ребёнка Sections + selectall: законен");
            RxOk ("NBTE-MENU /x items=selectall", NbtProbeLog.MenuRx, "одиночный `selectall`: законен");
            RxOk ("NBTE-MENU /x items=moveup,movedown", NbtProbeLog.MenuRx, "прежний состав reorderable-листа законен");
            RxOk ("NBTE-MENU /x items=-", NbtProbeLog.MenuRx, "`-` законен");

            // прежние составы S16 по-прежнему законны (расширение алфавита их не сломало)
            RxOk ("NBTE-MENU /x items=expand,selectchildren", NbtProbeLog.MenuRx,
                  "прежний состав S16 `expand,selectchildren` законен");
            RxOk ("NBTE-MENU /x items=collapse,expandchildren,expandtree,selectchildren", NbtProbeLog.MenuRx,
                  "прежний состав раскрытого compound S16 законен");
            RxOk ("NBTE-MENU /x items=expand,moveup,movedown,selectchildren", NbtProbeLog.MenuRx,
                  "прежний порядок expand, move, selectchildren (S16) законен");

            // ---- отвергаемые составы ----
            RxNo ("NBTE-MENU /x items=selectall2", NbtProbeLog.MenuRx, "выдуманный `selectall2` отвергнут");
            RxNo ("NBTE-MENU /x items=selectkid", NbtProbeLog.MenuRx, "выдуманный `selectkid` отвергнут");
            RxNo ("NBTE-MENU /x items=SELECTALL", NbtProbeLog.MenuRx, "верхний регистр отвергнут");
            RxNo ("NBTE-MENU /x items=SelectAll", NbtProbeLog.MenuRx, "капитализация отвергнута");
            RxNo ("NBTE-MENU /x items=select all", NbtProbeLog.MenuRx, "пробел внутри значения отвергнут");
            RxNo ("NBTE-MENU /x items=selectall,", NbtProbeLog.MenuRx, "хвостовая запятая отвергнута");
            RxNo ("NBTE-MENU /x items=,selectall", NbtProbeLog.MenuRx, "ведущая запятая отвергнута");
            RxNo ("NBTE-MENU /x items=expand selectall", NbtProbeLog.MenuRx, "пробел вместо запятой отвергнут");
            RxNo ("NBTE-MENU /x items=selectall extra=1", NbtProbeLog.MenuRx, "лишнее поле отвергнуто");
            RxNo ("NBTE-MENU /x items=clear,selectall", NbtProbeLog.MenuRx, "чужой токен S9 `clear` в составе отвергнут");

            // ---- прежние форматы печатаются и разбираются СВОИМИ регэкспами (эталонные печататели) ----
            string menuLine = LoggedEmit (delegate { NbtProbeLog.Menu ("/x", "expand,selectchildren,selectall"); });
            RxOk (menuLine, NbtProbeLog.MenuRx, "NBTE-MENU (состав S17) матчится MenuRx");
            RxNo (menuLine, NbtProbeLog.JsonRx, "NBTE-MENU не матчится JsonRx");

            string clearLine = LoggedEmit (delegate { NbtProbeLog.Clear ("/x", 3, 0, true, null); });
            RxOk (clearLine, NbtProbeLog.ClearRx, "NBTE-CLEAR матчится ClearRx");
            RxNo (clearLine, NbtProbeLog.MenuRx, "NBTE-CLEAR не матчится MenuRx");
            RxNo (clearLine, NbtProbeLog.JsonRx, "NBTE-CLEAR не матчится JsonRx");

            string moveLine = LoggedEmit (delegate { NbtProbeLog.Move ("/x", "up", 1, 0, true, null); });
            RxOk (moveLine, NbtProbeLog.MoveRx, "NBTE-MOVE матчится MoveRx");
            RxNo (moveLine, NbtProbeLog.MenuRx, "NBTE-MOVE не матчится MenuRx");

            string undoLine = LoggedEmit (delegate { NbtProbeLog.Undo ("/x", true, null); });
            RxOk (undoLine, NbtProbeLog.UndoRx, "NBTE-UNDO матчится UndoRx");
            RxNo (undoLine, NbtProbeLog.MenuRx, "NBTE-UNDO не матчится MenuRx");

            string stateLine = LoggedEmit (delegate { NbtProbeLog.State ("/x", "save", 1, 2, true, null); });
            RxOk (stateLine, NbtProbeLog.StateRx, "NBTE-STATE матчится StateRx");
            RxNo (stateLine, NbtProbeLog.MenuRx, "NBTE-STATE не матчится MenuRx");

            string jsonLine = LoggedEmit (delegate { NbtProbeLog.Json ("/x", 123, true, null); });
            RxOk (jsonLine, NbtProbeLog.JsonRx, "NBTE-JSON матчится JsonRx");
            RxNo (jsonLine, NbtProbeLog.MenuRx, "NBTE-JSON не матчится MenuRx");

            // строка состояния выбора (S11b) — формат не тронут и MenuRx не ловит
            string selectLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState ("/x", "add", "/x/Data", 1, "/x/Data", "/x/Data/a");
            });
            RxOk (selectLine, NbtProbeLog.SelectRx, "NBTE-SELECT action= матчится SelectRx");
            RxNo (selectLine, NbtProbeLog.MenuRx, "NBTE-SELECT не матчится MenuRx");

            // ---- whitelist `nbte-act`: вида `selectall` НЕТ (меню — только интерактив) ----
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            EqI (NbtEditScript.KnownKinds.Length, 18, "KnownKinds = 18 (эталон s8probe, не менялся)");
            EqI (NbtEditScript.AllKinds.Length, 30, "AllKinds = 30 (вид `selectall` НЕ добавлен)");
            Check (!NbtEditScript.IsKnownKind ("selectall"), "IsKnownKind (\"selectall\") = false");
            Check (NbtEditScript.IsKnownKind ("selectadd"), "прежний вид `selectadd` (S11b) на месте");
            EqI (CountOccurrences (scriptCode, "\"selectall\""), 0,
                 "в коде NbtEditScript.cs нет вида `selectall` (whitelist не расширялся)");
            EqI (CountOccurrences (scriptCode, "selectall"), 0,
                 "в коде NbtEditScript.cs нет подстроки `selectall` вовсе");
        }

        // ============================================================
        //  СЕКЦИЯ 4. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 4. дисциплина исходников: алфавит selectall только в NbtProbeLog.cs, чистота слоёв, проводка S17 в MainActivity.cs, strings.xml НЕ менялся ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            EqI (projectCs.Length, ProjectCsFiles,
                 "в каталоге проекта ровно " + Num (ProjectCsFiles) + " исходников (фаза S17 новых файлов НЕ добавляла)");

            string menuText = ReadSource (@"NBTExplorer.Android\NbtTreeMenuLogic.cs");
            string menuCode = StripComments (menuText ?? "");
            string batchText = ReadSource (@"NBTExplorer.Android\NbtBatchLogic.cs");
            string batchCode = StripComments (batchText ?? "");
            string logText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs");
            string logCode = StripComments (logText ?? "");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (menuText != null && batchText != null && logText != null && mainText != null,
                   "сопоставляемые исходники прочитаны");

            // ---- (1) алфавит `selectchildren|selectall` живёт ТОЛЬКО в NbtProbeLog.cs ----
            int scanned = 0;
            int filesWithAlphabet = 0;
            string foundIn = "";

            foreach (string path in projectCs) {
                string name = Path.GetFileName (path);
                string body = StripComments (File.ReadAllText (path));

                if (!body.Contains ("selectchildren|selectall"))
                    continue;

                if (name == "NbtProbeLog.cs")
                    continue;

                filesWithAlphabet++;
                foundIn += name + " ";
            }

            foreach (string path in projectCs)
                scanned++;

            EqI (scanned, projectCs.Length, "просмотрены все .cs проекта (включая NbtProbeLog.cs)");
            EqI (filesWithAlphabet, 0, "алфавита `selectchildren|selectall` нет ни в одном другом исходнике проекта (чужие файлы: " + Show (foundIn) + ")");
            EqI (CountOccurrences (logCode, "selectchildren|selectall"), 2,
                 "в КОДЕ NbtProbeLog.cs алфавит `selectchildren|selectall` ровно дважды: константа MenuPattern (обе альтернативы)");
            Check (logCode.Contains ("selectall"), "алфавит `selectall` присутствует в MenuPattern");

            // ---- (2) ЧИСТОТА слоя NbtTreeMenuLogic.cs (расширен S17) ----
            Check (!menuCode.Contains ("Android."), "в КОДЕ NbtTreeMenuLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)");
            Check (!menuCode.Contains ("Java."), "в КОДЕ NbtTreeMenuLogic.cs нет `Java.`");
            Check (!menuCode.Contains ("System.Drawing"), "в КОДЕ NbtTreeMenuLogic.cs нет `System.Drawing`");
            Check (!menuCode.Contains ("Log."), "в КОДЕ NbtTreeMenuLogic.cs нет обращений к логгеру (печати нет вовсе)");
            Check (!menuCode.Contains ("NBTE-"), "в КОДЕ NbtTreeMenuLogic.cs нет литералов logcat-форматов");
            Check (!menuCode.Contains (".Expand ("), "слой НЕ вызывает `Expand ()` модели (только чтение признаков)");
            EqI (CountOccurrences (menuCode, "using "), 4, "у слоя ровно четыре using: System, Collections.Generic, Text, NBTExplorer.Model");
            Check (menuCode.Contains ("SelectAll"), "в слое есть пункт `SelectAll` (S17)");
            Check (menuCode.Contains ("\"selectall\""), "в слое есть токен `selectall` (S17)");
            Check (menuCode.Contains ("\"Select all\""), "в слое есть текст `Select all` (S17)");
            Check (Regex.IsMatch (menuText ?? "", @"[а-яА-Я]"), "комментарии NbtTreeMenuLogic.cs — на русском");

            // ---- (3) ЧИСТОТА collector-а в NbtBatchLogic.cs (S17) ----
            Check (!batchCode.Contains ("Android."), "в КОДЕ NbtBatchLogic.cs нет `Android.`");
            Check (!batchCode.Contains ("Java."), "в КОДЕ NbtBatchLogic.cs нет `Java.`");
            Check (!batchCode.Contains ("System.Drawing"), "в КОДЕ NbtBatchLogic.cs нет `System.Drawing`");
            Check (!batchCode.Contains ("System.IO"), "в КОДЕ NbtBatchLogic.cs нет `System.IO` (слой не трогает ФС)");
            Check (!batchCode.Contains ("NbtProbeLog"), "в КОДЕ NbtBatchLogic.cs нет обращений к печатателю (collector без логгера)");
            Check (!batchCode.Contains ("Log."), "в КОДЕ NbtBatchLogic.cs нет обращений к логгеру");
            Check (!batchCode.Contains ("Console."), "в КОДЕ NbtBatchLogic.cs нет прямой печати");
            Check (!batchCode.Contains ("NBTE-"), "в КОДЕ NbtBatchLogic.cs нет литералов logcat-форматов");
            Check (batchCode.Contains ("public static int CollectDescendantPaths (DataNode node, List<string> paths)"),
                   "подпись collector-а `CollectDescendantPaths (DataNode, List<string>)`");
            Check (batchCode.Contains ("child.Expand ()"), "collector раскрывает каждого ребёнка (ленивое чтение, приём S16)");
            Check (batchCode.Contains ("child.NodePath"), "collector добавляет канонический `child.NodePath`");
            Check (batchText.Contains ("collector") || batchText.Contains ("Collector"),
                   "в комментариях NbtBatchLogic.cs collector поименован (фаза S17)");

            // ---- (4) ПРОВОДКА S17 в MainActivity.cs ВЫПОЛНЕНА (активные проверки, числа ИЗ ЗАМЕРА) ----
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + Num (MainActivityLines) + " (эталон ПОСЛЕ проводки S20)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainActivityBytes) + " B (эталон ПОСЛЕ проводки S20)");
            EqI (CountOccurrences (mainCode, "SelectAllCore ("), MainSelectAllCore,
                 "SelectAllCore: определение + вызов из диалога меню");
            EqI (CountOccurrences (mainCode, "MenuItem.SelectAll"), MainSelectAllCase,
                 "case `MenuItem.SelectAll` в диалоге меню — один");
            EqI (CountOccurrences (mainCode, "CollectDescendantPaths ("), MainCollectDescendantPaths,
                 "collector вызван РОВНО один раз (SelectAllCore)");
            EqI (CountOccurrences (mainCode, "NbtTreeMenuLogic"), MainLayerRefs,
                 "обращений к чистому слою NbtTreeMenuLogic в коде активности (было 17 + case S17)");
            EqI (CountOccurrences (mainCode, "NbtBatchLogic"), MainBatchRefs,
                 "обращений к чистому слою NbtBatchLogic в коде активности (было 7 + collector S17)");
            EqI (CountOccurrences (mainCode, "\"selectadd\""), MainSelectAddKind,
                 "\"selectadd\": было 3 (S16) + вызов в SelectAllCore");
            EqI (CountOccurrences (mainCode, "SelectCore ("), MainSelectCoreCalls,
                 "SelectCore: было 3 (S16) + вызов в SelectAllCore");
            EqI (CountOccurrences (mainCode, "NBTE-"), MainLogLiteral,
                 "в коде MainActivity.cs литералов logcat-форматов нет вовсе");
            Check (mainCode.Contains ("NbtBatchLogic.CollectDescendantPaths (node, paths)"),
                   "SelectAllCore собирает потомков collector-ом чистого слоя");
            Check (mainCode.Contains ("SelectCore (scope, \"selectadd\", paths[i])"),
                   "SelectAllCore ведёт выбор тем же core, что у скриптового selectadd:");
            Check (mainCode.Contains ("node.Expand ()"),
                   "SelectAllCore раскрывает узел перед обходом (рабочий поток)");
            Check (mainCode.Contains ("outcome.Rebuild = true"),
                   "пересборка дерева после выбора потомков присутствует (Rebuild = true)");
            // прежняя проводка S16 сохранена
            EqI (CountOccurrences (mainCode, "SelectChildrenCore ("), 2,
                 "SelectChildrenCore: определение + вызов из диалога меню (S16 сохранена)");
            EqI (CountOccurrences (mainCode, "MenuItem.SelectChildren"), 1,
                 "case `MenuItem.SelectChildren` — один (S16 сохранена)");

            // ---- (5) эталонные размеры изменённых файлов ПОСЛЕ правок S17 ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtTreeMenuLogic.cs")), MenuBytes,
                 "NbtTreeMenuLogic.cs побайтовый размер " + Num (MenuBytes) + " B (эталон после S17: + SelectAll)");
            EqI (LinesOf (menuText ?? "").Length, MenuLines + 1,
                 "NbtTreeMenuLogic.cs: строк " + Num (MenuLines) + " (эталон после S17: + SelectAll)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtBatchLogic.cs")), BatchBytes,
                 "NbtBatchLogic.cs побайтовый размер " + Num (BatchBytes) + " B (эталон после S17: + collector)");
            EqI (LinesOf (batchText ?? "").Length, BatchLines + 1,
                 "NbtBatchLogic.cs: строк " + Num (BatchLines) + " (эталон после S17: + collector)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (эталон после алфавита S17)");
            EqI (LinesOf (logText ?? "").Length, ProbeLogLines + 1,
                 "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (эталон после алфавита S17)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (ЗАМОРОЖЕН: вид `selectall` не вводился)");
            EqI (LinesOf (scriptText ?? "").Length, ScriptLines + 1,
                 "NbtEditScript.cs: строк " + Num (ScriptLines) + " (ЗАМОРОЖЕН)");
            Check ((menuText ?? "").Replace ("\r\n", "\n") == (menuText ?? ""), "NbtTreeMenuLogic.cs — только LF");
            Check ((batchText ?? "").Replace ("\r\n", "\n") == (batchText ?? ""), "NbtBatchLogic.cs — только LF");
            Check ((logText ?? "").Replace ("\r\n", "\n") == (logText ?? ""), "NbtProbeLog.cs — только LF");
            Check ((mainText ?? "").Replace ("\r\n", "\n") == (mainText ?? ""), "MainActivity.cs — только LF");
            Check ((scriptText ?? "").Replace ("\r\n", "\n") == (scriptText ?? ""), "NbtEditScript.cs — только LF");

            // BOM нет (UTF-8 без BOM — требование спеки)
            Check (!ByteEquals (new UTF8Encoding (true).GetPreamble (), FirstThree (RepoPath ("NBTExplorer.Android", "NbtTreeMenuLogic.cs"))),
                   "NbtTreeMenuLogic.cs — без BOM");
            Check (!ByteEquals (new UTF8Encoding (true).GetPreamble (), FirstThree (RepoPath ("NBTExplorer.Android", "NbtBatchLogic.cs"))),
                   "NbtBatchLogic.cs — без BOM");
            Check (!ByteEquals (new UTF8Encoding (true).GetPreamble (), FirstThree (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs"))),
                   "NbtProbeLog.cs — без BOM");
            Check (!ByteEquals (new UTF8Encoding (true).GetPreamble (), FirstThree (RepoPath ("NBTExplorer.Android", "MainActivity.cs"))),
                   "MainActivity.cs — без BOM");

            // ---- (6) strings.xml НЕ менялся (тексты пунктов — литералы чистого слоя) ----
            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ проводки S20)");
            EqI (LinesOf (strings ?? "").Length, StringsLines + 1,
                 "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ проводки S20)");
            EqI (CountOccurrences (strings ?? "", "<string"), StringsRecords,
                 "в strings.xml ровно " + Num (StringsRecords) + " записей (S17 не добавлял; +2 переключателя S18, +1 `act_refresh` S20)");
            EqI (CountOccurrences (strings ?? "", ">Select all<"), 0,
                 "значение диалога `Select all` в strings.xml ОТСУТСТВУЕТ (канон — NbtTreeMenuLogic.ItemText)");
            EqI (CountOccurrences (strings ?? "", ">Select children<"), 0,
                 "значение диалога `Select children` в strings.xml ОТСУТСТВУЕТ (канон S16 не менялся)");
            Check ((strings ?? "").Replace ("\r\n", "\n") == (strings ?? ""), "strings.xml — только LF");

            // ---- (7) csproj: продукт без пакетов и без ручных <Compile>, зонд без пакетов ----
            Check (csproj.Contains ("ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная зависимость Android-проекта — ProjectReference на NBTModel");
            EqI (CountOccurrences (csproj, "PackageReference"), 0, "в Android-проекте нет PackageReference");
            Check (!csproj.Contains ("<Compile"), "Android-проект подключает .cs глобом SDK (collector входит в сборку без правки csproj)");

            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s17probe\s17probe.csproj") ?? "");
            Check (probeCsproj.Contains ("NbtTreeMenuLogic.cs"), "s17probe подключает NbtTreeMenuLogic.cs (тот же исходник, что и APK)");
            Check (probeCsproj.Contains ("NbtBatchLogic.cs"), "s17probe подключает NbtBatchLogic.cs (collector — тот же исходник)");
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s17probe подключает NbtProbeLog.cs (настоящий печататель)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s17probe подключает NbtEditScript.cs (whitelist `nbte-act`)");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда нет PackageReference");
        }

        // ============================================================
        //  СЕКЦИЯ 5. артефакты модели (модель не менялась)
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 5. эталонные sha256 NBTModel.dll (модель не менялась) ---");

            string relPath = RepoPath (ModelReleaseRel);
            string dbgPath = RepoPath (ModelDebugRel);

            EqS (Sha256Shared (relPath), ModelReleaseSha, "NBTModel.dll (net8.0, Release) совпал с эталоном report.md §5");
            EqL (SizeOf (relPath), ModelReleaseSize, "NBTModel.dll Release: размер 61 440 B");
            EqS (Sha256Shared (dbgPath), ModelDebugSha, "NBTModel.dll (net8.0, Debug) совпал с эталоном report.md §5");
            EqL (SizeOf (dbgPath), ModelDebugSize, "NBTModel.dll Debug: размер 70 144 B");

            string modelCsproj = ReadSource (@"NBTModel\NBTModel.csproj");
            Check (modelCsproj != null && modelCsproj.Contains ("net8.0;net8.0-android"),
                   "NBTModel.csproj не тронут: тот же двухflavor'ный TFM");
        }

        // ============================================================
        //  СЕКЦИЯ 6. неизменность исходных фикстур
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                    long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 6. побайтовая неизменность исходных фикстур после прогона ---");

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s17work)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s17work")),
                   "временный каталог прогона лежит в .tmp\\s17work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s17work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s17probe: пункт меню «Select all» (NbtTreeMenuLogic.SelectAll + collector CollectDescendantPaths + проводка)");
            Console.WriteLine ("контекст: культура процесса = " + CultureInfo.CurrentCulture.Name
                               + ", CodePage=" + Encoding.Default.WebName);
            Console.WriteLine ("временный каталог (все мутации только здесь): " + _workDir);
            Console.WriteLine ();

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            string levelShaBefore = Sha256 (levelPath);
            string regionShaBefore = Sha256 (regionPath);
            long levelSizeBefore = SizeOf (levelPath);
            long regionSizeBefore = SizeOf (regionPath);

            EqL (levelSizeBefore, 1140L, "фикстура level.dat 1_8_3: размер 1140 B");
            EqS (levelShaBefore, LevelSha, "фикстура level.dat: sha256 совпал с манифестом Tests\\Fixtures\\FIXTURES.md ДО прогона");
            EqL (regionSizeBefore, 151552L, "фикстура r.0.0.mca 1_7_10: размер 151 552 B");
            EqS (regionShaBefore, RegionSha, "фикстура r.0.0.mca: sha256 совпал с манифестом ДО прогона");

            MenuConfigChecks ();
            CollectorChecks ();
            MenuRxChecks ();
            SourceDisciplineChecks ();
            BuildArtifactChecks ();

            try {
                FixtureIntegrityChecks (levelShaBefore, regionShaBefore, levelSizeBefore, regionSizeBefore);
            } finally {
                TryDeleteTree (_workDir);
            }

            Console.WriteLine ("Проверок: " + Num (_checks) + ", провалено: " + Num (_failed));

            if (_failed == 0) {
                Console.WriteLine ("RESULT: OK");
                return 0;
            }

            Console.WriteLine ("RESULT: FAIL (" + Num (_failed) + ")");
            return _failed;
        }
    }
}