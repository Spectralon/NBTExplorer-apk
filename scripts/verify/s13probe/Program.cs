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

namespace S13Probe
{
    // Headless-проверка фазы S13 (КОНТЕКСТНОЕ МЕНЮ узлов дерева): ЧИСТЫЙ слой
    // `NBTExplorer.Android\NbtTreeMenuLogic.cs` + формат `NBTE-MENU` + ДИСЦИПЛИНА проводки в
    // `MainActivity.cs` / `strings.xml`. Скриптового входа `nbte-act menu:` НЕТ (меню — только
    // интерактив), whitelist `NbtEditScript.AllKinds` = 30 не менялся.
    //
    // ФАЗА S16 РАСШИРИЛА слой пунктом `SelectChildren` (Android-дополнение: выбрать ВСЕХ прямых
    // детей узла; токен `selectchildren` добавлен в алфавит `NbtProbeLog.MenuRx`): enum — 7
    // членов, композиции меню — +selectchildren ПОСЛЕ move-блока у узлов С детьми, лист — без
    // пункта (отказ `no menu items` не меняется). Эталонные размеры/числа проводки пересняты
    // ПОСЛЕ правок S16 (MainActivity.cs, NbtProbeLog.cs, strings.xml, NbtTreeMenuLogic.cs).
    //
    // ЭТАЛОН ПОВЕДЕНИЯ — десктопный `NodeTreeController.BuildNodeContextMenu`
    // (`NBTExplorer\Controllers\NodeTreeController.cs:804-851`) и МОДЕЛЬ (`NBTModel/**`, которая
    // не правится ни строкой). Две осознанные девиации Android-адаптации (решения координатора,
    // спека S13 п.«Решения» 1-3): `Open in Explorer` не переносится (в режиме дерева
    // `DirectoryDataNode` не встречается), серых состояний во фреймворковом `AlertDialog` нет —
    // `Move Up`/`Move Down` входят в меню всегда, когда узел `CanReoderNode` (опечатка живёт в
    // модели, `DataNode.cs:287`), а отказы границы ряда остаются на `MoveNodeCore`
    // (`NBTE-MOVE … error=outrange`).
    //
    // Измеренные факты модели, которые проверяются ниже (числа сняты этим же прогоном):
    //   • `DataNode.CanReoderNode` (`DataNode.cs:287-290`) — истина у `TagDataNode` только при
    //     `TagParent.IsOrderedContainer` (`TagDataNode.cs:63` для `Container` и :173-182 для
    //     базового класса, то есть и у СКАЛЯРНЫХ детей `TAG_List`);
    //   • `HasUnexpandedChildren`: у `TagDataNode.Container` = `!IsExpanded && TagCount > 0`
    //     (`TagDataNode.cs:68-71`), у file/region/чанк/каталог-узлов = `!IsExpanded`
    //     (`NbtFileDataNode.cs:94-97`, `RegionFileDataNode.cs:57-60`, `RegionChunkDataNode.cs:50-53`,
    //     `DirectoryDataNode.cs:48-51`), у базового `DataNode` = false (`DataNode.cs:208-211`);
    //   • десктопный предикат детей = `HasUnexpandedChildren || Nodes.Count > 0`
    //     (`NodeTreeController.cs:811`), пустое меню → `null` (`:850`).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s13work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 8).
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

        // ---- ЭТАЛОН артефактов модели (report.md §5): модель НЕ правилась ----
        private const string ModelReleaseRel = "NBTModel\\bin\\Release\\net8.0\\NBTModel.dll";
        private const string ModelDebugRel = "NBTModel\\bin\\Debug\\net8.0\\NBTModel.dll";
        private const string ModelReleaseSha = "21000CFF9CC47FFF5EBFE815BB2BD78D96041A5B953036C97A3F5D3CF06E6DB7";
        private const string ModelDebugSha = "864576593969BC123A5E017F82FB3654E21941798FBA01C189CD35BCDE0F1A59";
        private const long ModelReleaseSize = 61440L;
        private const long ModelDebugSize = 70144L;

        // ---- эталоны исходников ПОСЛЕ правок фазы S17 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку). `MainActivity.cs` и
        //      `NbtProbeLog.cs` правились фазами S14…S17 (проводка сохранения состояния дерева,
        //      форматы `NBTE-STATE`/`NBTE-UNDO`/`NBTE-JSON`, кнопка `JSON`, пункт меню
        //      «Select children» и пункт «Select all»); слой S13 (`NbtTreeMenuLogic.cs`)
        //      РАСШИРЕН фазами S16/S17 пунктами `SelectChildren`/`SelectAll` (8 членов enum,
        //      токены `selectchildren`/`selectall`); S20: MainActivity (ряд браузера) +
        //      `strings.xml`: +1 запись `act_refresh`) ----
        private const int MainActivityLines = 7238;
        private const long MainActivityBytes = 459346L;
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int MenuLines = 275;
        private const long MenuBytes = 18827L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // NbtEditScript.cs — ЗАМОРОЖЕН (whitelist `menu:` не вводился): эталон s12bprobe.
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В КОДЕ, комментарии сняты; числа
        //      ИЗМЕРЕНЫ после правок фазы S13) ----
        private const int MainActMenu = 1;             // MakeAction (Resource.String.act_menu, …)
        private const int MainDoMenu = 2;              // определение + обработчик кнопки
        private const int MainMenuCore = 2;            // определение + вызов из DoMenu
        private const int MainShowDialog = 2;          // определение + вызов из RunModelAction
        private const int MainExpandChildrenCore = 2;  // определение + вызов из диалога
        private const int MainExpandTreeCore = 2;      // определение + вызов из диалога
        private const int MainCanMenu = 3;             // поле ActionState + гейт + ApplyActionState
        private const int MainMoveNodeCore = 6;        // было 4 (S12a) + два пункта меню
        private const int MainToggleCore = 3;          // определение + тап + пункт меню Collapse/Expand
        private const int MainLayerRefs = 18;          // обращений к NbtTreeMenuLogic в коде (16 S13 + case SelectChildren S16 + case SelectAll S17)
        private const int MainMenuKind = 2;            // RunModelAction ("menu", …) + Failure ("menu", …)
        private const int MainShowMenu = 4;            // поле + запись + две читки в RunModelAction
        private const int MainMenuField = 4;           // объявление + MakeAction + Apply + SetEnabled
        private const int MainDialogTitle = 1;         // литерал заголовка `Node menu: `

        // ---- языковая дисциплина комментариев слоя (значения ИЗМЕРЕНЫ этим прогоном; полнострачные
        //      комментарии слоя, то есть строки, где до `//` нет кода). Без кириллицы заведомо только
        //      разделители `// ====`, пустые `//` и строки-цитаты с идентификаторами/путями модели ----
        private const int MenuCommentLines = 141;
        private const int MenuCommentCyrillic = 106;
        private const int MenuCommentLatin = 35;
        private const int MenuCommentDecor = 25;   // пустые `//` и разделители `// =====`
        private const int MenuCommentQuote = 10;   // цитаты кода модели и идентификаторы

        // число .cs в каталоге Android-проекта (NbtTreeMenuLogic.cs фазы S13 + NbtTreeStateLogic.cs
        // фазы S14 + NbtUndoLogic.cs фазы S15 + NbtJsonLogic.cs фазы S16)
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

        private static void EqB (bool actual, bool expected, string what)
        {
            Check (actual == expected, what + "  [ожидалось=" + (expected ? "true" : "false")
                                          + " факт=" + (actual ? "true" : "false") + "]");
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
            return "\"" + s.Replace ("\n", "\\n").Replace ("\r", "\\r") + "\"";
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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s12bprobe).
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

        private static List<string> LoggedAll (Action emit)
        {
            Log.Clear ();
            emit ();

            return Log.Snapshot ();
        }

        private static void RxOk (string line, Regex rx, string what)
        {
            Check (rx.IsMatch (line ?? ""), what);
        }

        private static void RxNo (string line, Regex rx, string what)
        {
            Check (!rx.IsMatch (line ?? ""), what);
        }

        // Разбор строки ЭТАЛОННЫМ регэкспом печатателя: имя группы (по номеру) -> значение.
        private static string Group (string line, Regex rx, int number)
        {
            Match m = rx.Match (line ?? "");

            return m.Success ? m.Groups[number].Value : null;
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
        // тот же приём, что у s11bprobe/s12probe/s12bprobe.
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

        private static void TryDeleteTree (string dir)
        {
            // модель держит handle открытых файлов до сборки мусора (`NbtFileDataNode`/`RegionFile`),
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

        // Спуск по сегментам `NodePathName`: у compound-детей это имя, у детей TAG_List — индекс
        // (`TagDataNode.cs:217-229`). Каждый проходимый узел ОБЯЗАН быть раскрыт (ленивое чтение).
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

        // ============================================================
        //  СЕКЦИЯ 1. композиция меню на НАСТОЯЩИХ узлах (копии фикстур)
        // ============================================================

        private static void MenuConfigChecks ()
        {
            Console.WriteLine ("--- 1. композиция меню на настоящих узлах копий level.dat и r.0.0.mca ---");

            // ---- level.dat ----
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "menu-level"));
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom)");

            if (doc != null) {
                string refusal;

                // (А) корень файла, СВЁРНУТ: дети есть (ленивое чтение: `HasUnexpandedChildren` =
                // `!IsExpanded`, `NbtFileDataNode.cs:94-97`), не reorderable → `expand` +
                // `selectchildren` (Android-дополнение S16: пункт включается у узла С детьми,
                // идёт ПОСЛЕ move-блока)
                EqS (MenuTokens (doc, out refusal), "expand,selectchildren,selectall",
                     "корень level.dat (свёрнут): дети есть, не reorderable → [expand, selectchildren, selectall]");
                EqS (refusal, null, "корень level.dat: отказа нет");

                // (Б) Data (compound, свёрнут) → [expand, selectchildren]
                DataNode data = Walk (doc, "Data");
                Check (data != null, "узел Data найден под корнем level.dat");
                EqS (MenuTokens (data, out refusal), "expand,selectchildren,selectall", "Data (compound, свёрнут): [expand, selectchildren, selectall]");

                // (В) Player (compound, свёрнут) → [expand, selectchildren]
                DataNode player = Walk (doc, "Data", "Player");
                Check (player != null, "узел Player найден под Data");
                EqS (MenuTokens (player, out refusal), "expand,selectchildren,selectall", "Player (compound, свёрнут): [expand, selectchildren, selectall]");

                // (Г) Pos (TAG_List, свёрнут, дети есть) → [expand, selectchildren]; сам Pos НЕ
                // reorderable (родитель — compound, `TagDataNode.cs:63`) — move-блока нет.
                // УТОЧНЕНИЕ (S16, замер): пример спеки S16 «свёрнутый Pos → [Expand, MoveUp,
                // MoveDown, SelectChildren]» моделью НЕ подтверждается: reorderable-контейнер
                // с детьми — это ребёнок TAG_List (секция (С) ниже), а не Pos.
                DataNode pos = Walk (doc, "Data", "Player", "Pos");
                Check (pos != null, "список Pos найден под Player");
                EqS (MenuTokens (pos, out refusal), "expand,selectchildren,selectall", "Pos (TAG_List, свёрнут, дети есть, НЕ reorderable): [expand, selectchildren, selectall]");
                Check (!pos.CanReoderNode, "Pos сам не reorderable (родитель — compound, не список)");

                // (Д) листовой скаляр Difficulty (TAG_BYTE под compound): детей нет (у базового
                // `DataNode.HasUnexpandedChildren` = false, скаляр не `Container`), не
                // reorderable → ПУСТОЕ меню = отказ `no menu items` (пункт `Select children`
                // фазы S16 на листе НЕ включается — отказ не меняется)
                DataNode diff = Walk (doc, "Data", "Difficulty");
                Check (diff != null, "тег Difficulty найден под Data");
                string diffTokens = MenuTokens (diff, out refusal);
                EqI (NbtTreeMenuLogic.BuildMenu (diff, out refusal).Count, 0,
                     "Difficulty (листовой скаляр): меню пусто");
                EqS (refusal, NbtTreeMenuLogic.NoMenuItemsError,
                     "Difficulty: отказ `no menu items` (десктопное меню при пустом составе не показывают)");
                EqS (diffTokens, "-", "Difficulty: канон `items=` пустого списка — `-`");

                // (Е) null-узел → отказ `node required` (десктоп: `NodeTreeController.cs:806-807`)
                List<NbtTreeMenuLogic.MenuItem> nullMenu = NbtTreeMenuLogic.BuildMenu (null, out refusal);
                EqI (nullMenu.Count, 0, "null-узел: меню пусто");
                EqS (refusal, NbtTreeMenuLogic.NodeRequiredError, "null-узел: отказ `node required`");

                // (Ж) корень файла ПОСЛЕ Expand → [collapse, expandchildren, expandtree, selectchildren]
                doc.Expand ();
                EqS (MenuTokens (doc, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "корень level.dat (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (И) Data ПОСЛЕ Expand → тот же состав
                data.Expand ();
                EqS (MenuTokens (data, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "Data (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (К) Pos ПОСЛЕ Expand → [collapse, expandchildren, expandtree, selectchildren]
                pos.Expand ();
                EqS (MenuTokens (pos, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "Pos (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (Л) ребёнок Pos (TAG_Double, лист, reorderable — родитель TAG_List,
                // `TagDataNode.cs:173-182`): детей нет → только перемещение
                DataNode posChild = FirstChild (pos);
                Check (posChild != null, "ребёнок списка Pos найден");

                if (posChild != null) {
                    EqS (MenuTokens (posChild, out refusal), "moveup,movedown",
                         "ребёнок Pos (скаляр, лист, reorderable): [moveup, movedown]");
                    EqS (refusal, null, "ребёнок Pos: отказа нет");
                }
            }

            // ---- r.0.0.mca ----
            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (TempCopy (RegionRel, "menu-region"));
            Check (reg != null, "копия r.0.0.mca открыта (RegionFileDataNode.TryCreateFrom)");

            if (reg != null) {
                string refusal;

                // (М) корень region, свёрнут → [expand, selectchildren] (дети есть: `!IsExpanded`,
                // `RegionFileDataNode.cs:57-60`; не reorderable: Capabilities = Search|Refresh)
                EqS (MenuTokens (reg, out refusal), "expand,selectchildren,selectall", "корень region (свёрнут): [expand, selectchildren, selectall]");

                // (Н) чанок 0.3 (свёрнут) → [expand, selectchildren] (`RegionChunkDataNode.cs:50-53`);
                // имя чанка фикстуры — через точку (`RegionChunkDataNode.NodePathName` = `x.z`),
                // чанок `0.3` использует s12bprobe (тот же замеренный факт)
                DataNode chunk = Walk (reg, "0.3");
                Check (chunk != null, "чанок 0.3 найден под корнем region (имена чанков фикстуры — через точку)");

                if (chunk != null) {
                    EqS (MenuTokens (chunk, out refusal), "expand,selectchildren,selectall", "чанок 0.3 (свёрнут): [expand, selectchildren, selectall]");

                    // (О) чанок ПОСЛЕ Expand → [collapse, expandchildren, expandtree, selectchildren]
                    chunk.Expand ();
                    EqS (MenuTokens (chunk, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                         "чанок 0.3 (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                    // (П) Level (compound под чанком, свёрнут) → [expand, selectchildren]
                    DataNode level = Walk (chunk, "Level");
                    Check (level != null, "compound Level найден под чанком 0.0");
                    EqS (MenuTokens (level, out refusal), "expand,selectchildren,selectall", "Level (compound, свёрнут): [expand, selectchildren, selectall]");

                    // (Р) листовой скаляр V (TAG_BYTE под Level) → отказ `no menu items`
                    DataNode v = Walk (chunk, "Level", "V");
                    Check (v != null, "тег V найден под Level");
                    EqS (MenuTokens (v, out refusal), "-", "V (листовой скаляр): меню пусто");
                    EqS (refusal, NbtTreeMenuLogic.NoMenuItemsError, "V: отказ `no menu items`");

                    // (С) СВЁРНУТЫЙ СПИСОК С ДЕТЬМИ И REORDERABLE: Sections → первый ребёнок
                    // (compound, свёрнут, дети есть; родитель — TAG_List → reorderable) →
                    // [expand, moveup, movedown, selectchildren] (порядок S16: expand-блок,
                    // move-блок, SelectChildren — у узла ЕСТЬ дети, пункт включается)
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
                }
            }
        }

        // ============================================================
        //  СЕКЦИЯ 2. канон токенов и текстов
        // ============================================================

        private static void CanonChecks ()
        {
            Console.WriteLine ("--- 2. канон токенов и текстов (Token/ItemText/MenuItemsText + алфавит MenuRx) ---");

            // ---- enum: ровно ВОСЕМЬ членов в порядке объявления (S16: + SelectChildren, S17: + SelectAll) ----
            string[] names = Enum.GetNames (typeof (NbtTreeMenuLogic.MenuItem));
            EqI (names.Length, 8, "enum MenuItem: ровно восемь членов (S16: + SelectChildren, S17: + SelectAll)");
            string[] expectedOrder = new string[] { "Collapse", "ExpandChildren", "ExpandTree", "Expand", "MoveUp", "MoveDown", "SelectChildren", "SelectAll" };

            for (int i = 0; i < expectedOrder.Length; i++)
                EqS (names[i], expectedOrder[i], "порядок членов enum MenuItem #" + Num (i));

            // ---- Token: канон для поля `items=` ----
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.Collapse), "collapse", "Token (Collapse) = `collapse`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.ExpandChildren), "expandchildren", "Token (ExpandChildren) = `expandchildren`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.ExpandTree), "expandtree", "Token (ExpandTree) = `expandtree`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.Expand), "expand", "Token (Expand) = `expand`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.MoveUp), "moveup", "Token (MoveUp) = `moveup`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.MoveDown), "movedown", "Token (MoveDown) = `movedown`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.SelectChildren), "selectchildren", "Token (SelectChildren) = `selectchildren` (S16)");

            // ---- ItemText: десктопные тексты БЕЗ мнемоник и с КАПИТАЛИЗАЦИЕЙ десктопа ----
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.Collapse), "Collapse", "ItemText (Collapse) = `Collapse`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.ExpandChildren), "Expand Children", "ItemText (ExpandChildren) = `Expand Children`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.ExpandTree), "Expand Tree", "ItemText (ExpandTree) = `Expand Tree`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.Expand), "Expand", "ItemText (Expand) = `Expand`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.MoveUp), "Move Up", "ItemText (MoveUp) = `Move Up`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.MoveDown), "Move Down", "ItemText (MoveDown) = `Move Down`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.SelectChildren), "Select children", "ItemText (SelectChildren) = `Select children` (S16)");

            // ---- MenuItemsText: склейка токенов через запятую ----
            List<NbtTreeMenuLogic.MenuItem> all = new List<NbtTreeMenuLogic.MenuItem> ();

            foreach (NbtTreeMenuLogic.MenuItem item in Enum.GetValues (typeof (NbtTreeMenuLogic.MenuItem)))
                all.Add (item);

            EqS (NbtTreeMenuLogic.MenuItemsText (all), "collapse,expandchildren,expandtree,expand,moveup,movedown,selectchildren,selectall",
                 "MenuItemsText (все ВОСЕМЬ): токены через запятую в порядке списка");

            List<NbtTreeMenuLogic.MenuItem> single = new List<NbtTreeMenuLogic.MenuItem> ();
            single.Add (NbtTreeMenuLogic.MenuItem.MoveUp);
            EqS (NbtTreeMenuLogic.MenuItemsText (single), "moveup", "MenuItemsText (один пункт): `moveup`");

            EqS (NbtTreeMenuLogic.MenuItemsText (new List<NbtTreeMenuLogic.MenuItem> ()), "-",
                 "MenuItemsText (пустой список): `-`");
            EqS (NbtTreeMenuLogic.MenuItemsText (null), "-", "MenuItemsText (null): `-`");

            // ---- каждый токен принадлежит алфавиту MenuRx (один источник алфавита) ----
            foreach (NbtTreeMenuLogic.MenuItem item in all) {
                string token = NbtTreeMenuLogic.Token (item);
                RxOk ("NBTE-MENU /x items=" + token, NbtProbeLog.MenuRx,
                      "токен `" + token + "` принадлежит алфавиту MenuRx");
            }

            // ---- константы отказов (канон соседних слоёв) ----
            EqS (NbtTreeMenuLogic.NoMenuItemsError, "no menu items", "NoMenuItemsError = `no menu items`");
            EqS (NbtTreeMenuLogic.NodeRequiredError, "node required", "NodeRequiredError = `node required`");
        }

        // ============================================================
        //  СЕКЦИЯ 3. строгость MenuRx
        // ============================================================

        private static void MenuRxStrictChecks ()
        {
            Console.WriteLine ("--- 3. строгость MenuRx (чужой алфавит, пустое items=, лишние поля, похожие префиксы) ---");

            // ---- законные строки (в том числе те, что печатает собственный печататель) ----
            string ok1 = "NBTE-MENU /level.dat items=expand";
            RxOk (ok1, NbtProbeLog.MenuRx, "одиночный токен: строка законна");
            EqS (Group (ok1, NbtProbeLog.MenuRx, 1), "/level.dat", "группа 1 = путь");
            EqS (Group (ok1, NbtProbeLog.MenuRx, 2), "expand", "группа 2 = items");

            RxOk ("NBTE-MENU /level.dat/Data/Player/Pos items=collapse,expandchildren,expandtree",
                  NbtProbeLog.MenuRx, "состав раскрытого compound: законен");
            RxOk ("NBTE-MENU /x items=moveup,movedown", NbtProbeLog.MenuRx, "состав reorderable-листа: законен");
            RxOk ("NBTE-MENU /x items=expand,moveup,movedown", NbtProbeLog.MenuRx,
                  "состав свёрнутого reorderable-контейнера: законен");

            // составы с пунктом S16 `selectchildren` (алфавит MenuRx расширен фазой S16)
            RxOk ("NBTE-MENU /x items=selectchildren", NbtProbeLog.MenuRx,
                  "состав S16 (только selectchildren): законен");
            RxOk ("NBTE-MENU /x items=expand,selectchildren", NbtProbeLog.MenuRx,
                  "состав S16 (дети есть, не reorderable): законен");
            RxOk ("NBTE-MENU /x items=collapse,expandchildren,expandtree,selectchildren", NbtProbeLog.MenuRx,
                  "состав раскрытого compound + selectchildren (S16): законен");
            RxOk ("NBTE-MENU /x items=expand,moveup,movedown,selectchildren", NbtProbeLog.MenuRx,
                  "порядок expand, move, selectchildren (S16): законен");
            RxNo ("NBTE-MENU /x items=selectkid", NbtProbeLog.MenuRx, "выдуманный токен S16 отвергнут");

            RxOk ("NBTE-MENU /x items=-", NbtProbeLog.MenuRx, "`-` (пустой список): законен");
            RxOk ("NBTE-MENU /level.dat/Data items=expandchildren", NbtProbeLog.MenuRx, "`expandchildren`: законен");
            RxOk ("NBTE-MENU /level.dat/Data items=expandtree", NbtProbeLog.MenuRx, "`expandtree`: законен");
            RxOk ("NBTE-MENU /level.dat/Data/Player/Pos/1 items=movedown", NbtProbeLog.MenuRx, "`movedown`: законен");

            // ---- чужой алфавит пунктов (домены других фаз) ----
            RxNo ("NBTE-MENU /x items=clear", NbtProbeLog.MenuRx, "токен S9 `clear` отвергнут");
            RxNo ("NBTE-MENU /x items=delmatch", NbtProbeLog.MenuRx, "токен S9 `delmatch` отвергнут");
            RxNo ("NBTE-MENU /x items=add", NbtProbeLog.MenuRx, "токен S11b `add` отвергнут");
            RxNo ("NBTE-MENU /x items=toggle", NbtProbeLog.MenuRx, "токен S11b `toggle` отвергнут");
            RxNo ("NBTE-MENU /x items=delete", NbtProbeLog.MenuRx, "токен `delete` отвергнут");

            // ---- пустое и битое items= ----
            RxNo ("NBTE-MENU /x items=", NbtProbeLog.MenuRx, "пустое `items=` отвергнуто");
            RxNo ("NBTE-MENU  items=expand", NbtProbeLog.MenuRx, "пустой путь (два пробела) отвергнут");
            RxNo ("NBTE-MENU /x items=collapse,", NbtProbeLog.MenuRx, "хвостовая запятая отвергнута");
            RxNo ("NBTE-MENU /x items=,expand", NbtProbeLog.MenuRx, "ведущая запятая отвергнута");
            RxNo ("NBTE-MENU /x items=collapse,,expand", NbtProbeLog.MenuRx, "двойная запятая отвергнута");
            RxNo ("NBTE-MENU /x items=collapse expand", NbtProbeLog.MenuRx, "пробел вместо запятой отвергнут");

            // ---- лишние поля и похожие префиксы ----
            RxNo ("NBTE-MENU /x items=expand extra=1", NbtProbeLog.MenuRx, "лишнее поле отвергнуто");
            RxNo ("NBTE-MENU /x items=expand extra", NbtProbeLog.MenuRx, "хвост без `=` отвергнут");
            RxNo ("NBTE-MENU /x", NbtProbeLog.MenuRx, "строка без поля `items=` отвергнута");
            RxNo ("NBTE-MENUX /x items=expand", NbtProbeLog.MenuRx, "похожий префикс `NBTE-MENUX` отвергнут");
            RxNo ("NBTE-MENU-FOO /x items=expand", NbtProbeLog.MenuRx, "префикс `NBTE-MENU-FOO` отвергнут");
            RxNo ("XXNBTE-MENU /x items=expand", NbtProbeLog.MenuRx, "префикс с мусором слева отвергнут");

            // ---- регистр и пробелы в значениях ----
            RxNo ("NBTE-MENU /x items=Expand", NbtProbeLog.MenuRx, "капитализация вне алфавита отвергнута");
            RxNo ("NBTE-MENU /x items=MOVEUP", NbtProbeLog.MenuRx, "верхний регистр отвергнут");
            RxNo ("NBTE-MENU /x items=move up", NbtProbeLog.MenuRx, "пробел внутри значения отвергнут");

            // ---- чужие строки форматов MenuRx не ловит ----
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok", NbtProbeLog.MenuRx, "NBTE-CLEAR не матчится MenuRx");
            RxNo ("NBTE-MOVE /x dir=up old=1 new=0 result=ok", NbtProbeLog.MenuRx, "NBTE-MOVE не матчится MenuRx");
            RxNo ("NBTE-EXPAND /x children=3", NbtProbeLog.MenuRx, "NBTE-EXPAND не матчится MenuRx");
            RxNo ("NBTE-FAIL menu error=no menu items", NbtProbeLog.MenuRx, "NBTE-FAIL не матчится MenuRx");
        }

        // ============================================================
        //  СЕКЦИЯ 4. формат NBTE-MENU эталонным печатателем + санитайз
        // ============================================================

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 4. формат NBTE-MENU ЭТАЛОННЫМ печатателем (LogStub) + санитайз пути ---");

            // ---- ровно одна строка на показ, группы регэкспа ----
            List<string> lines = LoggedAll (delegate {
                NbtProbeLog.Menu ("/level.dat/Data", "collapse,expandchildren,expandtree");
            });

            EqI (lines.Count, 1, "печататель даёт РОВНО ОДНУ строку на показ");
            string line = lines[0];
            RxOk (line, NbtProbeLog.MenuRx, "строка показа меню матчится MenuRx");
            EqS (Group (line, NbtProbeLog.MenuRx, 1), "/level.dat/Data", "группа 1 = путь узла");
            EqS (Group (line, NbtProbeLog.MenuRx, 2), "collapse,expandchildren,expandtree", "группа 2 = состав меню");
            EqS (Log.LastTag (), NbtProbeLog.Tag, "tag logcat = NBTExplorer");

            // ---- санитайз: пробел → `_`, перевод строки → `¶`, пусто/null → `-` ----
            string san1 = LoggedEmit (delegate { NbtProbeLog.Menu ("/sdcard/My Docs/level.dat", "expand"); });
            EqS (san1, "NBTE-MENU /sdcard/My_Docs/level.dat items=expand", "путь: пробел → `_`");
            RxOk (san1, NbtProbeLog.MenuRx, "санитизированный путь матчится MenuRx");

            string san2 = LoggedEmit (delegate { NbtProbeLog.Menu ("a\nb", "expand"); });
            EqS (san2, "NBTE-MENU a¶b items=expand", "путь: перевод строки → `¶`");

            string san3 = LoggedEmit (delegate { NbtProbeLog.Menu (null, null); });
            EqS (san3, "NBTE-MENU - items=-", "null-путь и null-items → `-`");

            string san4 = LoggedEmit (delegate { NbtProbeLog.Menu ("", ""); });
            EqS (san4, "NBTE-MENU - items=-", "пустые путь и items → `-`");

            // ---- строки отказа домена `menu` (ровно одна NBTE-FAIL, формата MenuRx НЕ является) ----
            string fail = LoggedEmit (delegate {
                NbtProbeLog.Failure ("menu", NbtTreeMenuLogic.NoMenuItemsError);
            });
            Check ((fail ?? "").StartsWith ("NBTE-FAIL menu error=", StringComparison.Ordinal),
                   "отказ: строка `NBTE-FAIL menu error=…`");
            Check ((fail ?? "").EndsWith ("no menu items", StringComparison.Ordinal),
                   "отказ: текст = канон слоя `no menu items`");
            RxNo (fail, NbtProbeLog.MenuRx, "отказная строка НЕ является строкой меню");
        }

        // ============================================================
        //  СЕКЦИЯ 5. неизменность прежних форматов и whitelist `nbte-act`
        // ============================================================

        private static void PriorFormatsChecks ()
        {
            Console.WriteLine ("--- 5. прежние форматы (NBTE-CLEAR/NBTE-MOVE эталонными печатателями) + whitelist без вида `menu:` ---");

            // ---- NBTE-CLEAR по-прежнему печатается и разбирается своим регэкспом ----
            string clearLine = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data/Player/Pos", 3, 0, true, null);
            });
            RxOk (clearLine, NbtProbeLog.ClearRx, "NBTE-CLEAR матчится ClearRx");
            RxNo (clearLine, NbtProbeLog.MenuRx, "NBTE-CLEAR не матчится MenuRx");

            string clearFail = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data", -1, -1, false, "notclearable");
            });
            RxOk (clearFail, NbtProbeLog.ClearRx, "отказная NBTE-CLEAR матчится ClearRx");

            // ---- NBTE-MOVE по-прежнему печатается и разбирается своим регэкспом ----
            string moveLine = LoggedEmit (delegate {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/1", "up", 1, 0, true, null);
            });
            RxOk (moveLine, NbtProbeLog.MoveRx, "NBTE-MOVE матчится MoveRx");
            RxNo (moveLine, NbtProbeLog.MenuRx, "NBTE-MOVE не матчится MenuRx");

            string moveFail = LoggedEmit (delegate {
                NbtProbeLog.Move ("/x", "down", 0, -1, false, "outrange");
            });
            RxOk (moveFail, NbtProbeLog.MoveRx, "отказная NBTE-MOVE матчится MoveRx");

            // ---- whitelist `nbte-act`: вида `menu:` НЕТ (меню — только интерактив) ----
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            EqI (CountOccurrences (scriptCode, "\"menu\""), 0,
                 "в коде NbtEditScript.cs нет вида `menu` (whitelist не расширялся)");
            EqI (NbtEditScript.KnownKinds.Length, 18, "KnownKinds = 18 (эталон s8probe, не менялся)");
            EqI (NbtEditScript.AllKinds.Length, 30, "AllKinds = 30 (вид `menu:` НЕ добавлен)");
            Check (!NbtEditScript.IsKnownKind ("menu"), "IsKnownKind (\"menu\") = false");
            Check (NbtEditScript.IsKnownKind ("clearlist"), "прежний вид `clearlist` (S12b) на месте");
            Check (NbtEditScript.IsKnownKind ("moveup") && NbtEditScript.IsKnownKind ("movedown"),
                   "виды перемещения (S12a) на месте");
        }

        // ============================================================
        //  СЕКЦИЯ 6. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 6. дисциплина исходников: литерал NBTE-MENU только в NbtProbeLog.cs, чистота NbtTreeMenuLogic.cs, проводка S13 в MainActivity.cs и strings.xml ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            EqI (projectCs.Length, ProjectCsFiles,
                 "в каталоге проекта ровно " + Num (ProjectCsFiles) + " исходников (добавлен NbtTreeMenuLogic.cs S13 + NbtTreeStateLogic.cs S14 + NbtUndoLogic.cs S15 + NbtJsonLogic.cs S16)");

            string menuText = ReadSource (@"NBTExplorer.Android\NbtTreeMenuLogic.cs");
            string menuCode = StripComments (menuText ?? "");
            string logText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs");
            string logCode = StripComments (logText ?? "");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");
            string moveCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtMoveLogic.cs") ?? "");
            string batchCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtBatchLogic.cs") ?? "");
            string confirmCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtConfirmLogic.cs") ?? "");
            string hostCode = StripComments (ReadSource (@"NBTExplorer.Android\AndroidFormHost.cs") ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (menuText != null, "файл NBTExplorer.Android\\NbtTreeMenuLogic.cs существует (новый слой фазы S13)");
            Check (logText != null && scriptText != null && mainText != null, "сопоставляемые исходники прочитаны");

            // ---- (1) литерал нового формата живёт ТОЛЬКО в NbtProbeLog.cs ----
            int scanned = 0;
            int filesWithLiteral = 0;
            string foundIn = "";

            foreach (string path in projectCs) {
                string name = Path.GetFileName (path);

                if (name == "NbtProbeLog.cs")
                    continue;

                scanned++;
                string body = StripComments (File.ReadAllText (path));

                if (body.Contains ("NBTE-MENU")) {
                    filesWithLiteral++;
                    foundIn += name + " ";
                }
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            EqI (filesWithLiteral, 0, "литерала `NBTE-MENU` нет ни в одном другом исходнике проекта (чужие файлы: " + Show (foundIn) + ")");
            Check (logCode.Contains ("NBTE-MENU"), "печататель NBTE-MENU находится в NbtProbeLog.cs");
            EqI (CountOccurrences (logCode, "NBTE-MENU"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал `NBTE-MENU` ровно дважды: константа MenuPattern + печататель");
            EqI (CountOccurrences (logCode, "NBTE-MENU \" +"), 1,
                 "печатющий литерал формата РОВНО ОДИН (строка не дублируется)");
            EqI (CountOccurrences (menuCode, "NBTE-MENU"), 0, "в коде NbtTreeMenuLogic.cs литерала формата нет");
            EqI (CountOccurrences (scriptCode, "NBTE-MENU"), 0, "в коде NbtEditScript.cs литерала формата нет");
            EqI (CountOccurrences (mainCode, "NBTE-MENU"), 0, "в коде MainActivity.cs литерала формата нет");
            EqI (CountOccurrences (moveCode, "NBTE-MENU"), 0, "в коде NbtMoveLogic.cs литерала формата нет");
            EqI (CountOccurrences (batchCode, "NBTE-MENU"), 0, "в коде NbtBatchLogic.cs литерала формата нет");
            EqI (CountOccurrences (confirmCode ?? "", "NBTE-MENU"), 0, "в коде NbtConfirmLogic.cs литерала формата нет");
            EqI (CountOccurrences (hostCode, "NBTE-MENU"), 0, "в коде AndroidFormHost.cs литерала формата нет");

            // прежние литералы не размножены и не удалены
            EqI (CountOccurrences (logCode, "NBTE-CLEAR \" +"), 1, "печатающих NBTE-CLEAR по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-MOVE \" +"), 1, "печатающих NBTE-MOVE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-DELETE \" +"), 1, "печатающих NBTE-DELETE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-BATCHDEL \" +"), 1, "печатающих NBTE-BATCHDEL по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-SELECT \" +"), 2, "печатающих NBTE-SELECT по-прежнему два");
            EqI (CountOccurrences (logCode, "NBTE-COLLAPSE \" +"), 1, "прежние форматы S7 на месте");
            EqI (CountOccurrences (logCode, "NBTE-FAIL \" +"), 1, "NBTE-FAIL по-прежнему один");

            // ---- (2) ЧИСТОТА нового слоя ----
            Check (!menuCode.Contains ("Android."), "в КОДЕ NbtTreeMenuLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)");
            Check (!menuCode.Contains ("Java."), "в КОДЕ NbtTreeMenuLogic.cs нет `Java.`");
            Check (!menuCode.Contains ("System.Drawing"), "в КОДЕ NbtTreeMenuLogic.cs нет `System.Drawing`");
            Check (!menuCode.Contains ("Log."), "в КОДЕ NbtTreeMenuLogic.cs нет обращений к логгеру (печати нет вовсе)");
            Check (!menuCode.Contains ("Console."), "в КОДЕ NbtTreeMenuLogic.cs нет прямой печати");
            Check (!menuCode.Contains ("System.IO"), "в КОДЕ NbtTreeMenuLogic.cs нет файлового доступа");
            Check (!menuCode.Contains ("NBTE-"), "в КОДЕ NbtTreeMenuLogic.cs нет литералов logcat-форматов");
            Check (!menuCode.Contains ("AndroidX"), "в КОДЕ NbtTreeMenuLogic.cs нет AndroidX");
            EqI (CountOccurrences (menuCode, "using "), 4, "у слоя ровно четыре using: System, Collections.Generic, Text, NBTExplorer.Model");
            Check (menuCode.Contains ("using NBTExplorer.Model;"), "слой работает только с платформо-независимой моделью");

            Check (menuCode.Contains ("enum MenuItem"), "объявлен `enum MenuItem`");
            string[] itemNames = new string[] { "Collapse", "ExpandChildren", "ExpandTree", "Expand", "MoveUp", "MoveDown" };

            for (int i = 0; i < itemNames.Length; i++)
                Check (menuCode.Contains (itemNames[i]), "в слое есть пункт `" + itemNames[i] + "`");

            Check (menuCode.Contains ("public static List<MenuItem> BuildMenu (DataNode node, out string refusal)"),
                   "подпись composition-функции `BuildMenu (DataNode, out string)` — как в ТЗ");
            Check (menuCode.Contains ("public static string MenuItemsText (IList<MenuItem> items)"),
                   "подпись `MenuItemsText (IList<MenuItem>)` — как в ТЗ");
            Check (menuCode.Contains ("public static string Token (MenuItem item)"), "подпись `Token (MenuItem)`");
            Check (menuCode.Contains ("public static string ItemText (MenuItem item)"), "подпись `ItemText (MenuItem)`");
            Check (menuCode.Contains ("NoMenuItemsError = \"no menu items\""), "константа отказа `no menu items` объявлена в слое");
            Check (menuCode.Contains ("NodeRequiredError = \"node required\""), "константа отказа `node required` объявлена в слое");

            // состав меню строится ТОЛЬКО на публичных признаках модели (десктопный предикат)
            Check (menuCode.Contains ("HasUnexpandedChildren") && menuCode.Contains ("Nodes.Count") &&
                   menuCode.Contains ("IsExpanded") && menuCode.Contains ("CanReoderNode"),
                   "composition читает `HasUnexpandedChildren || Nodes.Count > 0`, `IsExpanded` и `CanReoderNode` (десктопный канон)");
            Check (menuCode.Contains ("node.HasUnexpandedChildren || node.Nodes.Count > 0"),
                   "предикат детей один-в-один как у десктопа (`NodeTreeController.cs:811`)");

            // слой НЕ мутирует модель и НЕ переносит `Open in Explorer` / серые состояния
            Check (!menuCode.Contains (".Expand (") && !menuCode.Contains (".Collapse ("),
                   "слой НЕ вызывает `Expand ()`/`Collapse ()` модели (только чтение признаков)");
            Check (!menuCode.Contains ("DirectoryDataNode"),
                   "в КОДЕ слоя нет `DirectoryDataNode`: `Open in Explorer` не перенесён (решение 1)");
            Check (!menuCode.Contains ("CanMoveNodeUp") && !menuCode.Contains ("CanMoveNodeDown"),
                   "в КОДЕ слоя нет гейтов `CanMoveNodeUp`/`CanMoveNodeDown`: серых состояний в AlertDialog нет (решение 3)");

            // ---- (3) комментарии слоя: русские и со ссылками на модель (текстовая дисциплина) ----
            Check (menuText != null && menuText.Contains ("NodeTreeController.cs:804-851"),
                   "в комментариях есть отсылка к десктопному эталону `NodeTreeController.cs:804-851`");
            Check (menuText != null && menuText.Contains ("DataNode.cs:287"),
                   "в комментариях есть отсылка к `DataNode.cs:287` (опечатка `CanReoderNode` живёт в модели)");
            Check (menuText != null && menuText.Contains ("Open in Explorer"),
                   "в комментариях зафиксирована девиация: `Open in Explorer` не переносится");
            Check (menuText != null && Regex.IsMatch (menuText, @"[а-яА-Я]"), "комментарии слоя — на русском");

            int commentAll = 0;
            int commentCyrillic = 0;
            int commentNoCyrillic = 0;
            int commentDecor = 0;

            foreach (string line in LinesOf (menuText ?? "")) {
                string t = line.TrimStart ();

                if (!t.StartsWith ("//", StringComparison.Ordinal))
                    continue;

                if (StripComments (line).Trim ().Length > 0)
                    continue;

                commentAll++;

                if (Regex.IsMatch (line, @"[а-яА-Я]")) {
                    commentCyrillic++;
                } else {
                    commentNoCyrillic++;

                    string body = t.Substring (2).Trim ();

                    if (body.Length == 0 || Regex.IsMatch (body, @"^[=\-]+$"))
                        commentDecor++;
                }
            }

            Check (commentAll > 0 && commentCyrillic * 2 >= commentAll,
                   "комментарии слоя по-русски: строк С кириллицей не меньше 50% всех полнострачных комментариев (всего="
                   + Num (commentAll) + ", с кириллицей=" + Num (commentCyrillic) + ", без кириллицы=" + Num (commentNoCyrillic) + ")");
            EqI (commentAll, MenuCommentLines, "полнострачных комментариев в слое (эталон ИЗМЕРЕН)");
            EqI (commentCyrillic, MenuCommentCyrillic, "из них строк С кириллицей (эталон ИЗМЕРЕН)");
            EqI (commentNoCyrillic, MenuCommentLatin,
                 "из них строк БЕЗ кириллицы: только разделители и цитаты идентификаторов/путей модели (эталон ИЗМЕРЕН)");
            EqI (commentDecor, MenuCommentDecor, "декоративных разделителей и пустых `//` в слое (эталон ИЗМЕРЕН)");
            EqI (commentNoCyrillic - commentDecor, MenuCommentQuote,
                 "строк-цитат кода модели и идентификаторов без кириллицы (эталон ИЗМЕРЕН)");

            // ---- (4) эталонные размеры изменённых и новых файлов ПОСЛЕ правок S14 (слой S13 не менялся) ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtTreeMenuLogic.cs")), MenuBytes,
                 "NbtTreeMenuLogic.cs побайтовый размер " + Num (MenuBytes) + " B (эталон после S16: + SelectChildren)");
            EqI (LinesOf (menuText ?? "").Length, MenuLines + 1,
                 "NbtTreeMenuLogic.cs: строк " + Num (MenuLines) + " (эталон после S16: + SelectChildren)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (эталон после добавления формата S16 `NBTE-JSON` + алфавит `items=` +selectchildren)");
            EqI (LinesOf (logText ?? "").Length, ProbeLogLines + 1,
                 "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (эталон после добавления формата S16 `NBTE-JSON` + алфавит `items=` +selectchildren)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (ЗАМОРОЖЕН: вид `menu:` не вводился)");
            EqI (LinesOf (scriptText ?? "").Length, ScriptLines + 1,
                 "NbtEditScript.cs: строк " + Num (ScriptLines) + " (ЗАМОРОЖЕН)");
            Check ((menuText ?? "").Replace ("\r\n", "\n") == (menuText ?? ""), "NbtTreeMenuLogic.cs — только LF");
            Check ((logText ?? "").Replace ("\r\n", "\n") == (logText ?? ""), "NbtProbeLog.cs — только LF");
            Check ((scriptText ?? "").Replace ("\r\n", "\n") == (scriptText ?? ""), "NbtEditScript.cs — только LF");

            // ---- (5) новый слой подключён к Android-проекту и пакетов нет ----
            Check (csproj.Contains ("ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная зависимость Android-проекта — ProjectReference на NBTModel");
            EqI (CountOccurrences (csproj, "PackageReference"), 0, "в Android-проекте нет PackageReference (офлайн-кэш, report.md §3)");
            Check (!csproj.Contains ("<Compile"), "Android-проект подключает .cs глобом SDK: новый файл входит в сборку без правки csproj");
            Check (File.Exists (RepoPath ("NBTExplorer.Android", "NbtTreeMenuLogic.cs")),
                   "NbtTreeMenuLogic.cs лежит в каталоге проекта (то есть входит в глоб SDK и в APK)");

            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s13probe\s13probe.csproj") ?? "");
            Check (probeCsproj.Contains ("NbtTreeMenuLogic.cs"), "s13probe подключает NbtTreeMenuLogic.cs (тот же исходник, что и APK)");
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s13probe подключает NbtProbeLog.cs (настоящий печататель)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s13probe подключает NbtEditScript.cs (whitelist `nbte-act`)");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда нет PackageReference");

            // ---- (6) ПРОВОДКА S13 в MainActivity.cs ВЫПОЛНЕНА (активные проверки, числа ИЗ ЗАМЕРА) ----
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + Num (MainActivityLines) + " (эталон ПОСЛЕ проводки S20; проводка S13 сохранена)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainActivityBytes) + " B (эталон ПОСЛЕ проводки S20; проводка S13 сохранена)");
            EqI (CountOccurrences (mainCode, "act_menu"), MainActMenu,
                 "ресурсная подпись `act_menu` в MainActivity.cs РОВНО один раз (кнопка `Menu`)");
            EqI (CountOccurrences (mainCode, "DoMenu ("), MainDoMenu, "DoMenu: определение + обработчик кнопки");
            EqI (CountOccurrences (mainCode, "MenuCore ("), MainMenuCore, "MenuCore: определение + вызов из DoMenu");
            EqI (CountOccurrences (mainCode, "ShowNodeMenuDialog ("), MainShowDialog,
                 "ShowNodeMenuDialog: определение + вызов из UI-продолжения RunModelAction");
            EqI (CountOccurrences (mainCode, "ExpandChildrenCore ("), MainExpandChildrenCore,
                 "ExpandChildrenCore: определение + вызов из диалога меню");
            EqI (CountOccurrences (mainCode, "ExpandTreeCore ("), MainExpandTreeCore,
                 "ExpandTreeCore: определение + вызов из диалога меню");
            EqI (CountOccurrences (mainCode, "CanMenu"), MainCanMenu,
                 "CanMenu: поле ActionState + гейт CaptureActionState + ApplyActionState");
            EqI (CountOccurrences (mainCode, "MoveNodeCore ("), MainMoveNodeCore,
                 "MoveNodeCore: было 4 (S12a) + два пункта меню `Move Up`/`Move Down`");
            EqI (CountOccurrences (mainCode, "ToggleTreeNodeCore ("), MainToggleCore,
                 "ToggleTreeNodeCore: определение + короткий тап + пункт меню Collapse/Expand");
            EqI (CountOccurrences (mainCode, "NbtTreeMenuLogic"), MainLayerRefs,
                 "обращений к чистому слою NbtTreeMenuLogic в коде активности (BuildMenu/Token/ItemText/MenuItemsText/MenuItem)");
            EqI (CountOccurrences (mainCode, "\"menu\""), MainMenuKind,
                 "домен `menu` в коде активности РОВНО дважды: RunModelAction кнопки + Failure отказа");
            EqI (CountOccurrences (mainCode, "ShowMenu"), MainShowMenu,
                 "ShowMenu: поле ActionOutcome + запись в MenuCore + две читки в RunModelAction");
            EqI (CountOccurrences (mainCode, "_menuAction"), MainMenuField,
                 "_menuAction: объявление + MakeAction + ApplyActionState + SetActionsEnabled");
            EqI (CountOccurrences (mainCode, "Node menu: "), MainDialogTitle,
                 "заголовок диалога меню — ЛИТЕРАЛ `Node menu: ` (урок §6: окна со SetItems)");
            Check (mainCode.Contains ("builder.SetItems (labels,"),
                   "диалог меню строится через `AlertDialog.Builder` + `SetItems` (решение 3)");
            Check (mainCode.Contains ("NbtMoveLogic.OffsetUp") && mainCode.Contains ("NbtMoveLogic.OffsetDown"),
                   "пункты `Move Up`/`Move Down` ведут в `MoveNodeCore` с каноном смещений S12a");
            Check (mainCode.Contains ("ToggleTreeNodeCore (target)"),
                   "пункты `Collapse`/`Expand` переиспользуют ядро короткого тапа");

            // ---- (7) strings.xml: подпись `Menu` добавлена, тексты пунктов диалога — ОТСУТСТВУЮТ ----
            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ проводки S20)");
            EqI (LinesOf (strings ?? "").Length, StringsLines + 1,
                 "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ проводки S20)");
            EqI (CountOccurrences (strings ?? "", "<string"), StringsRecords,
                 "в strings.xml ровно " + Num (StringsRecords) + " записей (эталон ПОСЛЕ S20: 69 прежних + `act_refresh`)");
            EqI (CountOccurrences (strings ?? "", "name=\"act_menu\""), 1, "ключ `act_menu` объявлен РОВНО один раз");
            Match menuRecord = Regex.Match (strings ?? "", "<string\\s+name=\"act_menu\">([^<]*)</string>");
            Check (menuRecord.Success, "запись `act_menu` разобрана из ресурсов");

            if (menuRecord.Success)
                EqS (menuRecord.Groups[1].Value, "Menu", "`act_menu` = ровно `Menu` (контракт смока `text=`)");

            // тексты пунктов диалога в ресурсах быть НЕ ДОЛЖНЫ (канон живёт в чистом слое,
            // решение координатора S13 п.3): значения ресурсов не совпадают с ними полностью
            // (список расширен фазой S16 текстом пункта «Select children»)
            string[] dialogTexts = new string[] { ">Collapse<", ">Expand<", ">Expand Children<", ">Expand Tree<", ">Move Up<", ">Move Down<", ">Select children<" };

            foreach (string dialogText in dialogTexts)
                EqI (CountOccurrences (strings ?? "", dialogText), 0,
                     "значение диалога " + Show (dialogText.Trim ('>', '<')) + " в strings.xml ОТСУТСТВУЕТ");

            // прежние подписи не затронуты
            Check (strings != null && strings.Contains ("Move up") && strings.Contains ("Move down") && strings.Contains ("Clear list"),
                   "прежние подписи S12a/S12b в ресурсах на месте");
            Check ((strings ?? "").Replace ("\r\n", "\n") == (strings ?? ""), "strings.xml — только LF");
        }

        // ============================================================
        //  СЕКЦИЯ 7. артефакты модели (модель не менялась)
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 7. эталонные sha256 NBTModel.dll (модель не менялась) ---");

            string relPath = RepoPath (ModelReleaseRel);
            string dbgPath = RepoPath (ModelDebugRel);

            EqS (Sha256Shared (relPath), ModelReleaseSha, "NBTModel.dll (net8.0, Release) совпал с эталоном report.md §5");
            EqL (SizeOf (relPath), ModelReleaseSize, "NBTModel.dll Release: размер 61 440 B");
            EqS (Sha256Shared (dbgPath), ModelDebugSha, "NBTModel.dll (net8.0, Debug) совпал с эталоном report.md §5");
            EqL (SizeOf (dbgPath), ModelDebugSize, "NBTModel.dll Debug: размер 70 144 B");

            string modelCsproj = ReadSource (@"NBTModel\NBTModel.csproj");
            Check (modelCsproj != null && modelCsproj.Contains ("net8.0;net8.0-android"),
                   "NBTModel.csproj не тронут: тот же двухflavor'ный TFM");

            // ---- текстовые эталоны мест модели, на которых стоит слой (не правились) ----
            string dataNode = ReadSource (@"NBTModel\Data\Nodes\DataNode.cs");
            string tagNode = ReadSource (@"NBTModel\Data\Nodes\TagDataNode.cs");
            string controller = ReadSource (@"NBTExplorer\Controllers\NodeTreeController.cs");

            EqI (LinesOf (dataNode ?? "").Length, 412 + 1, "DataNode.cs: строк 412 (модель не менялась)");
            EqI (LinesOf (tagNode ?? "").Length, 465 + 1, "TagDataNode.cs: строк 465 (модель не менялась)");
            Check (dataNode != null && dataNode.Contains ("public virtual bool CanReoderNode"),
                   "опечатка `CanReoderNode` по-прежнему живёт в модели (DataNode.cs:287)");
            Check (tagNode != null && tagNode.Contains ("NodeCapabilities.Reorder"),
                   "признак Reorder в Capabilities модели на месте");
            Check (controller != null && controller.Contains ("BuildNodeContextMenu"),
                   "десктопный эталон `BuildNodeContextMenu` на месте (NodeTreeController.cs:804-851)");
            Check (controller != null && controller.Contains ("Open in E&xplorer"),
                   "десктопный пункт `Open in E&xplorer` на месте (девиация Android — НЕ перенос)");
        }

        // ============================================================
        //  СЕКЦИЯ 8. неизменность исходных фикстур
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                    long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 8. побайтовая неизменность исходных фикстур после прогона ---");

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s13work)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s13work")),
                   "временный каталог прогона лежит в .tmp\\s13work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s13work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s13probe: контекстное меню узлов дерева (чистый слой NbtTreeMenuLogic + формат NBTE-MENU + проводка MainActivity)");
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
            CanonChecks ();
            MenuRxStrictChecks ();
            FormatChecks ();
            PriorFormatsChecks ();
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