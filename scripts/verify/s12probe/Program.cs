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
using Substrate.Nbt;

namespace S12Probe
{
    // Headless-проверка фазы S12a (перемещение тегов ВВЕРХ/ВНИЗ внутри упорядоченного контейнера):
    // ЧИСТЫЙ слой `NBTExplorer.Android\NbtMoveLogic.cs` + формат `NBTE-MOVE` + разбор
    // `nbte-act moveup:`/`movedown:` + ПРОВОДКА S12a-2 в `MainActivity` (кнопки `Move up`/
    // `Move down`, ядро `MoveNodeCore`, групповой запрет перемещения, ресурсные подписи) и
    // коррекция путей набора выбора (`NbtSelection.TryReplacePath`, секция 8a).
    //
    // ЭТАЛОН переноса — десктоп (только чтение, десктоп не правится):
    //   `NBTExplorer\Controllers\NodeTreeController.cs:499-512`  `MoveNodeUp (TreeNode)`
    //   `:514-527`  `MoveNodeDown (TreeNode)` — гейт `CanMoveNodeUp/Down`, затем
    //                `if (ChangeRelativePosition (±1)) { RefreshChildNodes; OnSelectionInvalidated; }`
    //   `:529-535`  `MoveSelectionUp/Down` — операция ОДИНОЧНАЯ
    //   `:1002-1012` `Predicates.MoveNodeUpPred` / `MoveNodeDownPred` (`caps = dataNode.ReorderNodeCapabilities`)
    //   `:1053-1065` + `:1067-1094` + `:1149-1165` — групповой гейт МЕНЮ (`CanOperateOnSelection`,
    //                `CanOperateOnNodesEx`, `SufficientCapabilities`)
    //   `NBTExplorer\Windows\MainForm.cs:541-542` — включение пунктов `MoveUp`/`MoveDown`
    // Модель (`NBTModel/**`) НЕ правится ни строкой: эталонные sha256 `NBTModel.dll` (секция 7) и
    // текстовая сверка `TagDataNode.cs` (секция 6) это доказывают.
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s12work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 7).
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

        // ---- эталонный размер MainActivity.cs ПОСЛЕ проводки S16 (JSON-экспорт: кнопка `JSON`
        //      второго ряда, ActionState.CanJson, DoJson/JsonExportCore; пункт меню «Select
        //      children» и SelectChildrenCore; прежние проводки S12a/S12b/S13/S14/S15 сохранены):
        //      побайтовая сверка не даёт незаметным дополнительным правкам пройти мимо зонда ----
        private const int MainActivityLines = 6762;
        private const long MainActivityBytes = 423744L;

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

        private static void EqOp (NbtMoveLogic.MoveOp actual, NbtMoveLogic.MoveOp expected, string what)
        {
            Check (actual == expected, what + "  [ожидалось=" + expected + " факт=" + actual + "]");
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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe/s11probe/s11bprobe).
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

        // Снять XML-комментарии (для csproj): запретительные проверки обязаны смотреть на ЭЛЕМЕНТЫ,
        // а не на комментарий-запрет (в `NBTExplorer.Android.csproj` слово PackageReference встречается
        // только в комментарии — report.md §3).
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

        private static int CountWith (List<string> lines, string needle)
        {
            int n = 0;

            foreach (string s in lines) {
                if ((s ?? "").StartsWith (needle, StringComparison.Ordinal))
                    n++;
            }

            return n;
        }

        private static void RxOk (string line, Regex rx, string what)
        {
            Check (rx.IsMatch (line ?? ""), what);
        }

        private static void RxOk (string line, string pattern, string what)
        {
            Check (Regex.IsMatch (line ?? "", pattern), what);
        }

        private static void RxNo (string line, Regex rx, string what)
        {
            Check (!rx.IsMatch (line ?? ""), what);
        }

        private static void RxNo (string line, string pattern, string what)
        {
            Check (!Regex.IsMatch (line ?? "", pattern), what);
        }

        // Разбор строки ЭТАЛОННЫМ регэкспом печатателя: имя группы -> значение.
        private static string Group (string line, Regex rx, string name)
        {
            Match m = rx.Match (line ?? "");

            return m.Success ? m.Groups[name].Value : null;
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
        // тот же приём, что у s11bprobe.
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
        //  работа с моделью (только чтение и штатные операции модели)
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

        // Флаг `IsOrderedContainer` снаружи: узел должен быть `IMetaTagContainer`
        // (`NbtFileDataNode` и `RegionChunkDataNode` реализуют его сами, `RegionFileDataNode` — нет,
        // поэтому для него флаг = `-`).
        private static string OrderedFlag (DataNode node)
        {
            if (node == null)
                return "<null>";

            IMetaTagContainer mtc = node as IMetaTagContainer;
            if (mtc == null)
                return "-";

            return mtc.IsOrderedContainer ? "true" : "false";
        }

        // Подпись порядка тегов ВНУТРИ TAG_List по САМОМУ тегу (`TagNodeList`) — это то, что реально
        // уйдёт в файл. Формат инвариантен к культуре (`R`/инвариантный разделитель), чтобы вывод не
        // зависел от локали гостя.
        private static string TagSig (TagNode t)
        {
            if (t == null)
                return "-";

            switch (t.GetTagType ()) {
                case TagType.TAG_BYTE:
                    return "b" + ((TagNodeByte)t).Data.ToString (CultureInfo.InvariantCulture);
                case TagType.TAG_SHORT:
                    return "s" + ((TagNodeShort)t).Data.ToString (CultureInfo.InvariantCulture);
                case TagType.TAG_INT:
                    return "i" + ((TagNodeInt)t).Data.ToString (CultureInfo.InvariantCulture);
                case TagType.TAG_LONG:
                    return "l" + ((TagNodeLong)t).Data.ToString (CultureInfo.InvariantCulture);
                case TagType.TAG_FLOAT:
                    return "f" + ((TagNodeFloat)t).Data.ToString ("R", CultureInfo.InvariantCulture);
                case TagType.TAG_DOUBLE:
                    return "d" + ((TagNodeDouble)t).Data.ToString ("R", CultureInfo.InvariantCulture);
                case TagType.TAG_STRING:
                    return "T" + ((TagNodeString)t).Data;
                case TagType.TAG_COMPOUND: {
                        TagNodeCompound c = (TagNodeCompound)t;
                        TagNode name;
                        if (c.TryGetValue ("Name", out name))
                            return "C:" + name;
                        TagNode y;
                        if (c.TryGetValue ("Y", out y))
                            return "C:Y=" + y;
                        return "C{" + c.Count + "}";
                    }
                default:
                    return t.GetTagType ().ToString ();
            }
        }

        // Порядок по тегам контейнера (то, что сериализуется).
        private static string ListSig (TagListDataNode list)
        {
            if (list == null || list.Tag == null)
                return "<null>";

            StringBuilder sb = new StringBuilder ();

            foreach (TagNode t in list.Tag) {
                if (sb.Length > 0)
                    sb.Append (',');

                sb.Append (TagSig (t));
            }

            return sb.ToString ();
        }

        // Порядок по узлам модели (`DataNode.Nodes`) — то, что видит дерево на экране.
        private static string NodeListSig (DataNode list)
        {
            if (list == null)
                return "<null>";

            list.Expand ();

            StringBuilder sb = new StringBuilder ();

            foreach (DataNode c in list.Nodes) {
                if (sb.Length > 0)
                    sb.Append (',');

                TagDataNode tag = c as TagDataNode;
                sb.Append (c.NodePathName + "=" + ((tag != null) ? TagSig (tag.Tag) : "-"));
            }

            return sb.ToString ();
        }

        // Порядок детей compound-узла (имена сегментов путей).
        private static List<string> ChildNames (DataNode parent)
        {
            List<string> names = new List<string> ();

            if (parent == null)
                return names;

            parent.Expand ();

            foreach (DataNode child in parent.Nodes)
                names.Add (child.NodePathName ?? "");

            return names;
        }

        private static string Join (IEnumerable<string> items, string sep)
        {
            StringBuilder sb = new StringBuilder ();

            foreach (string s in items) {
                if (sb.Length > 0)
                    sb.Append (sep);

                sb.Append (s ?? "-");
            }

            return sb.ToString ();
        }

        // Снимок «исходные ли фикстуры» для секции 3: флаги изменений всего документa.
        private static bool AnyModified (DataNode node)
        {
            if (node == null)
                return false;

            if (node.IsModified)
                return true;

            foreach (DataNode c in node.Nodes) {
                if (AnyModified (c))
                    return true;
            }

            return false;
        }

        // ============================================================
        //  СЕКЦИЯ 1. матрица возможностей на настоящих узлах
        // ============================================================

        private sealed class MatrixRow
        {
            public string Label;
            public DataNode Node;
            public string Ordered;   // "true" | "false" | "-" (узел вообще не контейнер тегов)
            public bool Reorder;
            public bool Up;
            public bool Down;
            public int Index;        // ожидаемый индекс в упорядоченном контейнере, -1 — «не вычисляется»
            public int Count;        // ожидаемое число тегов в контейнере, -1 — «не вычисляется»

            public MatrixRow (string label, DataNode node, string ordered, bool reorder, bool up, bool down,
                              int index, int count)
            {
                Label = label;
                Node = node;
                Ordered = ordered;
                Reorder = reorder;
                Up = up;
                Down = down;
                Index = index;
                Count = count;
            }
        }

        private static void MatrixChecks ()
        {
            Console.WriteLine ("--- 1. матрица IsOrderedContainer / CanReoderNode / CanMoveNodeUp / CanMoveNodeDown и предикатов-обёрток на копиях level.dat и r.0.0.mca ---");

            string levelPath = TempCopy (LevelRel, "matrix-level");
            string regionPath = TempCopy (RegionRel, "matrix-region");

            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom)");

            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (regionPath);
            Check (reg != null, "копия r.0.0.mca открыта (RegionFileDataNode.TryCreateFrom)");

            List<MatrixRow> rows = new List<MatrixRow> ();

            if (doc != null) {
                doc.Expand ();
                EqI (doc.Nodes.Count, 1, "фикстура level.dat: у корня ОДИН ребёнок (`Data`)");

                DataNode data = Child (doc, "Data");
                DataNode rulesProbe = Child (data, "GameRules");
                if (rulesProbe != null)
                    rulesProbe.Expand ();
                EqI (rulesProbe != null ? rulesProbe.Nodes.Count : -1, 15,
                     "фикстура: `Data/GameRules` = 15 тегов (эталон report.md §4)");

                rows.Add (new MatrixRow ("/level.dat (корень файла)", doc, "false", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data (compound)", data, "false", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Difficulty (TAG_Byte в compound, ЛИСТ)", Child (data, "Difficulty"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/LevelName (TAG_String в compound, ЛИСТ)", Child (data, "LevelName"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/GameRules (compound)", Child (data, "GameRules"), "false", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/GameRules/doDaylightCycle (TAG_String, ЛИСТ)", Child (Child (data, "GameRules"), "doDaylightCycle"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player (compound)", Walk (doc, "Data", "Player"), "false", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/Pos (TAG_List, 3)", Walk (doc, "Data", "Player", "Pos"), "true", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/Pos/0 (первый в списке)", Walk (doc, "Data", "Player", "Pos", "0"), "-", true, false, true, 0, 3));
                rows.Add (new MatrixRow ("Data/Player/Pos/1 (середина)", Walk (doc, "Data", "Player", "Pos", "1"), "-", true, true, true, 1, 3));
                rows.Add (new MatrixRow ("Data/Player/Pos/2 (последний)", Walk (doc, "Data", "Player", "Pos", "2"), "-", true, true, false, 2, 3));
                rows.Add (new MatrixRow ("Data/Player/Rotation (TAG_List, 2)", Walk (doc, "Data", "Player", "Rotation"), "true", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/Rotation/0 (первый)", Walk (doc, "Data", "Player", "Rotation", "0"), "-", true, false, true, 0, 2));
                rows.Add (new MatrixRow ("Data/Player/Rotation/1 (последний)", Walk (doc, "Data", "Player", "Rotation", "1"), "-", true, true, false, 1, 2));
                rows.Add (new MatrixRow ("Data/Player/Motion/1 (середина, значения-дубли)", Walk (doc, "Data", "Player", "Motion", "1"), "-", true, true, true, 1, 3));
                rows.Add (new MatrixRow ("Data/Player/Attributes (TAG_List compoundов, 4)", Walk (doc, "Data", "Player", "Attributes"), "true", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/Attributes/0 (compound ВНУТРИ списка, первый)", Walk (doc, "Data", "Player", "Attributes", "0"), "false", true, false, true, 0, 4));
                rows.Add (new MatrixRow ("Data/Player/Attributes/3 (последний)", Walk (doc, "Data", "Player", "Attributes", "3"), "false", true, true, false, 3, 4));
                rows.Add (new MatrixRow ("Data/Player/Attributes/0/Base (TAG_Double в compound внутри списка)",
                                         Walk (doc, "Data", "Player", "Attributes", "0", "Base"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/Attributes/0/Name (TAG_String)",
                                         Walk (doc, "Data", "Player", "Attributes", "0", "Name"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/Inventory (ПУСТОЙ TAG_List)", Walk (doc, "Data", "Player", "Inventory"), "true", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("Data/Player/abilities (compound)", Walk (doc, "Data", "Player", "abilities"), "false", false, false, false, -1, -1));
            }

            if (reg != null) {
                reg.Expand ();
                EqI (reg.Nodes.Count, 35, "фикстура r.0.0.mca: 35 чанков (эталон report.md §4)");

                DataNode chunk = null;
                foreach (DataNode c in reg.Nodes) {
                    chunk = c;
                    break;
                }

                Check (chunk != null, "первый чанок найден: " + Show (chunk != null ? chunk.NodePath : null));

                rows.Add (new MatrixRow ("r.0.0.mca (корень region)", reg, "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow (chunk != null ? chunk.NodePathName + " (чанок)" : "чанок", chunk, "false", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("чанок/Level (compound)", Child (chunk, "Level"), "false", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("чанок/Level/V (TAG_Byte, ЛИСТ модели)", Child (Child (chunk, "Level"), "V"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("чанок/Level/Biomes (TAG_Byte_Array = ЛИСТ модели)",
                                         Child (Child (chunk, "Level"), "Biomes"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("чанок/Level/Sections (TAG_List, 5)", Walk (chunk, "Level", "Sections"), "true", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("чанок/Level/Sections/0", Walk (chunk, "Level", "Sections", "0"), "false", true, false, true, 0, 5));
                rows.Add (new MatrixRow ("чанок/Level/Sections/2 (середина)", Walk (chunk, "Level", "Sections", "2"), "false", true, true, true, 2, 5));
                rows.Add (new MatrixRow ("чанок/Level/Sections/4 (последний)", Walk (chunk, "Level", "Sections", "4"), "false", true, true, false, 4, 5));
                rows.Add (new MatrixRow ("чанок/Level/Sections/0/Y (TAG_Byte внутри compound внутри списка)", Walk (chunk, "Level", "Sections", "0", "Y"), "-", false, false, false, -1, -1));
                rows.Add (new MatrixRow ("чанок/Level/Entities (ПУСТОЙ TAG_List)", Walk (chunk, "Level", "Entities"), "true", false, false, false, -1, -1));
            }

            EqI (rows.Count, 33, "составлено строк матрицы: 22 по level.dat + 11 по r.0.0.mca");

            int nullRows = 0;
            for (int i = 0; i < rows.Count; i++) {
                MatrixRow r = rows[i];

                if (r.Node == null) {
                    nullRows++;
                    Check (false, "узел строки матрицы найден: " + r.Label);
                    continue;
                }

                EqS (OrderedFlag (r.Node), r.Ordered, "IsOrderedContainer: " + r.Label);
                EqB (r.Node.CanReoderNode, r.Reorder, "CanReoderNode (легаси-опечатка имени модели): " + r.Label);
                EqB (r.Node.CanMoveNodeUp, r.Up, "CanMoveNodeUp модели: " + r.Label);
                EqB (r.Node.CanMoveNodeDown, r.Down, "CanMoveNodeDown модели: " + r.Label);
                EqB (NbtMoveLogic.IsReorderable (r.Node), r.Reorder, "NbtMoveLogic.IsReorderable совпадает с флагом модели: " + r.Label);

                GroupCapabilities caps;
                EqB (NbtMoveLogic.MoveNodeUpPred (r.Node, out caps), r.Up, "обёртка MoveNodeUpPred == CanMoveNodeUp: " + r.Label);
                EqS (caps.ToString (), "Single", "MoveNodeUpPred отдаёт caps = ReorderNodeCapabilities (Single): " + r.Label);
                EqB (NbtMoveLogic.MoveNodeDownPred (r.Node, out caps), r.Down, "обёртка MoveNodeDownPred == CanMoveNodeDown: " + r.Label);
                EqS (caps.ToString (), "Single", "MoveNodeDownPred отдаёт caps = Single: " + r.Label);

                int index;
                int count;
                bool got = NbtMoveLogic.TryGetTagIndex (r.Node, out index, out count);

                EqI (got ? index : -1, r.Index, "TryGetTagIndex: индекс узла: " + r.Label);
                EqI (got ? count : -1, r.Count, "TryGetTagIndex: TagCount упорядоченного контейнера: " + r.Label);
                EqI (NbtMoveLogic.TagIndexOf (r.Node), r.Index, "TagIndexOf (обёртка над TryGetTagIndex): " + r.Label);
            }

            EqI (nullRows, 0, "все узлы матрицы найдены в копиях фикстур");

            // ---- легаси-факт: групповой гейт МЕНЮ закрывает любую группу (одиночность операции) ----
            GroupCapabilities single = GroupCapabilities.Single;
            EqI ((int)single, 0, "GroupCapabilities.Single == 0x0 (NodeCapabilities.cs:24) — это НЕ «разрешено всё»");

            DataNode pos1 = Walk (doc, "Data", "Player", "Pos", "1");
            DataNode pos2 = Walk (doc, "Data", "Player", "Pos", "2");

            if (pos1 != null && pos2 != null) {
                GroupCapabilities c1;
                GroupCapabilities c2;
                bool p1 = NbtMoveLogic.MoveNodeUpPred (pos1, out c1);
                bool p2 = NbtMoveLogic.MoveNodeUpPred (pos2, out c2);
                Check (p1 && p2, "одиночные предикаты для Pos/1 и Pos/2 истинны (оба перемещаемы вверх)");

                GroupCapabilities inter = c1 & c2;
                EqI ((int)inter, 0, "пересечение caps группы (десктоп `CanOperateOnNodesEx:1081`) = Single = 0");
                Check ((inter & GroupCapabilities.SiblingSameType) != GroupCapabilities.SiblingSameType,
                       "группе из двух соседних одинаковых тегов НЕ хватает SiblingSameType → `SufficientCapabilities` (:1149-1165) отказывает");
                Check ((inter & GroupCapabilities.All) != GroupCapabilities.All,
                       "дополнение `GroupCapabilities.All` из пересечения не появляется: меню MoveUp для группы закрыто");
            }

            // ---- предикаты на null (десктоп туда null не передаёт, обёртка обязана выдержать) ----
            GroupCapabilities nullCaps;
            EqB (NbtMoveLogic.MoveNodeUpPred (null, out nullCaps), false, "MoveNodeUpPred(null) == false без исключения");
            EqS (nullCaps.ToString (), "Single", "MoveNodeUpPred(null) отдаёт caps = Single");
            EqB (NbtMoveLogic.MoveNodeDownPred (null, out nullCaps), false, "MoveNodeDownPred(null) == false без исключения");
            EqB (NbtMoveLogic.IsReorderable (null), false, "IsReorderable(null) == false");
        }

        // ============================================================
        //  СЕКЦИЯ 2. исход операции TryMove
        // ============================================================

        private static void TryMoveChecks ()
        {
            Console.WriteLine ("--- 2. TryMove: успех, граница ряда, неупорядоченный контейнер, null и неразыменованный путь, нулевое смещение и направление ---");

            string levelPath = TempCopy (LevelRel, "trymove-level");
            string regionPath = TempCopy (RegionRel, "trymove-region");

            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (regionPath);
            Check (doc != null && reg != null, "копии открыты для проверок TryMove");

            NbtMoveLogic.MoveOp op;
            int oldIndex;
            int newIndex;

            // ---- успех: середина вверх ----
            DataNode pos1 = Walk (doc, "Data", "Player", "Pos", "1");
            string pos1Path = (pos1 != null) ? pos1.NodePath : null;
            EqS (pos1Path, "/level.dat/Data/Player/Pos/1", "путь узла до перемещения (сегмент = индекс)");

            bool ok = NbtMoveLogic.TryMove (pos1, NbtMoveLogic.OffsetUp, out op, out oldIndex, out newIndex);
            EqB (ok, true, "Pos/1 вверх: успех");
            EqOp (op, NbtMoveLogic.MoveOp.Applied, "Pos/1 вверх: исход Applied");
            EqI (oldIndex, 1, "Pos/1 вверх: oldIndex снят ДО мутации");
            EqI (newIndex, 0, "Pos/1 вверх: newIndex = фактическая позиция ПОСЛЕ");
            EqI (NbtMoveLogic.TagIndexOf (pos1), 0, "Pos/1 вверх: индекс узла ПОСЛЕ = 0");
            EqS (pos1 != null ? pos1.NodePath : null, "/level.dat/Data/Player/Pos/0",
                 "легаси-факт: путь узла ПОСЛЕ перемещения уже ДРУГОЙ (сегмент — индекс)");

            // ---- успех: середина вниз ----
            ok = NbtMoveLogic.TryMove (pos1, NbtMoveLogic.OffsetDown, out op, out oldIndex, out newIndex);
            EqB (ok, true, "тот же узел вниз: успех");
            EqOp (op, NbtMoveLogic.MoveOp.Applied, "вниз: исход Applied");
            EqI (oldIndex, 0, "вниз: oldIndex = 0");
            EqI (newIndex, 1, "вниз: newIndex = 1");

            // ---- граница ряда: первый вверх, последний вниз ----
            DataNode pos0 = Walk (doc, "Data", "Player", "Pos", "0");
            ok = NbtMoveLogic.TryMove (pos0, -1, out op, out oldIndex, out newIndex);
            EqB (ok, false, "первый элемент вверх: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "первый элемент вверх: OutOfRange, а НЕ NotReorderable (узел перемещаем)");
            EqI (oldIndex, 0, "первый элемент вверх: oldIndex = 0");
            EqI (newIndex, -1, "первый элемент вверх: newIndex = ЗАПРОШЕННАЯ позиция (-1), вне границ");
            EqI (NbtMoveLogic.TagIndexOf (pos0), 0, "первый элемент вверх: индекс НЕ изменился");

            DataNode pos2 = Walk (doc, "Data", "Player", "Pos", "2");
            ok = NbtMoveLogic.TryMove (pos2, +1, out op, out oldIndex, out newIndex);
            EqB (ok, false, "последний элемент вниз: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "последний элемент вниз: OutOfRange");
            EqI (oldIndex, 2, "последний элемент вниз: oldIndex = 2");
            EqI (newIndex, 3, "последний элемент вниз: newIndex = 3 = TagCount (запрошенная позиция)")
            ;
            EqI (NbtMoveLogic.TagIndexOf (pos2), 2, "последний элемент вниз: индекс НЕ изменился");

            // ---- «дальше, чем сосед»: та же граница, что проверяет модель ----
            DataNode rot1 = Walk (doc, "Data", "Player", "Rotation", "1");
            ok = NbtMoveLogic.TryMove (rot1, -5, out op, out oldIndex, out newIndex);
            EqB (ok, false, "Rotation/1 на -5: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "Rotation/1 на -5: OutOfRange (формула модели: newIndex < 0)");
            EqI (oldIndex, 1, "Rotation/1 на -5: oldIndex = 1");
            EqI (newIndex, -4, "Rotation/1 на -5: newIndex = -4");
            EqI (NbtMoveLogic.TagIndexOf (rot1), 1, "Rotation/1 на -5: ничего не сдвинулось");

            ok = NbtMoveLogic.TryMove (rot1, +5, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "Rotation/1 на +5: OutOfRange (формула модели: newIndex >= TagCount)");
            EqI (NbtMoveLogic.TagIndexOf (rot1), 1, "Rotation/1 на +5: ничего не сдвинулось");

            // ---- «нельзя перемещать в принципе»: compound, корень, список, чанок ----
            DataNode difficulty = Child (Child (doc, "Data"), "Difficulty");
            ok = NbtMoveLogic.TryMove (difficulty, -1, out op, out oldIndex, out newIndex);
            EqB (ok, false, "TAG_Byte внутри compound: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "compound-сосед: NotReorderable (нет флага Reorder — родитель неупорядочен)");
            EqI (oldIndex, -1, "compound-сосед: oldIndex = -1 (индекс в упорядоченном контейнере не вычисляется)");
            EqI (newIndex, -1, "compound-сосед: newIndex = -1");
            EqB (difficulty != null && difficulty.ChangeRelativePosition (1), false,
                 "тот же отказ даёт и САМА модель (`ChangeRelativePosition` гейтится тем же флагом) — слой модель не обходит");

            ok = NbtMoveLogic.TryMove (doc, -1, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "корень документа: NotReorderable (у `NbtFileDataNode` нет Reorder, IsOrderedContainer=false)");

            DataNode posList = Walk (doc, "Data", "Player", "Pos");
            ok = NbtMoveLogic.TryMove (posList, -1, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "сам TAG_List: NotReorderable (его родитель — compound, хотя сам он упорядоченный контейнер)");
            EqS (OrderedFlag (posList), "true", "…но именно ОН и есть упорядоченный контейнер (`TagListDataNode.cs:87-90`)");

            DataNode attributes0 = Walk (doc, "Data", "Player", "Attributes", "0");
            ok = NbtMoveLogic.TryMove (attributes0, -1, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "compound ВНУТРИ списка: нельзя ВВЕРХ (он первый), но перемещаем — см. ниже");
            ok = NbtMoveLogic.TryMove (attributes0, +1, out op, out oldIndex, out newIndex);
            EqB (ok, true, "compound ВНУТРИ списка вниз: успех (перемещаются и составные дети списка)");
            EqOp (op, NbtMoveLogic.MoveOp.Applied, "compound ВНУТРИ списка вниз: Applied");
            EqI (oldIndex, 0, "compound ВНУТРИ списка вниз: oldIndex = 0");
            EqI (newIndex, 1, "compound ВНУТРИ списка вниз: newIndex = 1");

            DataNode chunk = null;
            if (reg != null) {
                reg.Expand ();
                foreach (DataNode c in reg.Nodes) {
                    chunk = c;
                    break;
                }
            }

            ok = NbtMoveLogic.TryMove (chunk, -1, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "чанок region: NotReorderable (не тег; родитель `RegionFileDataNode` вообще не IMetaTagContainer)");
            EqI (NbtMoveLogic.TagIndexOf (chunk), -1, "чанок: индекс тега не вычисляется (`TryGetTagIndex` false)");

            ok = NbtMoveLogic.TryMove (Child (chunk, "Level"), -1, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "чанок/Level: NotReorderable (`RegionChunkDataNode.IsOrderedContainer` = false, :124-127)");

            DataNode sec2 = Walk (chunk, "Level", "Sections", "2");
            ok = NbtMoveLogic.TryMove (sec2, -1, out op, out oldIndex, out newIndex);
            EqB (ok, true, "чанок/Level/Sections/2 вверх: успех (TAG_List внутри чанка)")
            ;
            EqOp (op, NbtMoveLogic.MoveOp.Applied, "Sections/2 вверх: Applied");
            EqI (oldIndex, 2, "Sections/2 вверх: oldIndex = 2");
            EqI (newIndex, 1, "Sections/2 вверх: newIndex = 1");

            DataNode sec4 = Walk (chunk, "Level", "Sections", "4");
            ok = NbtMoveLogic.TryMove (sec4, +1, out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "Sections/4 вниз: OutOfRange (последний в списке 5)");

            // ---- null и «узел не разыменован» ----
            ok = NbtMoveLogic.TryMove (null, -1, out op, out oldIndex, out newIndex);
            EqB (ok, false, "TryMove(null): отказ");
            EqOp (op, NbtMoveLogic.MoveOp.NodeNotFound, "TryMove(null): NodeNotFound (десктопный `node == null` → `return`, :501-506)");
            EqI (oldIndex, -1, "TryMove(null): oldIndex = -1");
            EqI (newIndex, -1, "TryMove(null): newIndex = -1");

            string resolveError;
            ok = NbtMoveLogic.TryMoveByPath (doc, "/level.dat/Data/Player/NoSuchTag", "up", out op, out oldIndex, out newIndex, out resolveError);
            EqB (ok, false, "TryMoveByPath по несуществующему пути: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.NodeNotFound, "TryMoveByPath: исход NodeNotFound (путь не разыменовался)");
            EqS (NbtMoveLogic.ErrorText (op, "/level.dat/Data/Player/NoSuchTag", "up"),
                 "node not found: /level.dat/Data/Player/NoSuchTag", "текст отказа «нет узла» содержит путь");
            Check (string.IsNullOrEmpty (resolveError), "неразыменованный путь: `FindByPath` диагноз пуст (`node not found:` формирует вызывающий код — как в S8…S11b)");

            ok = NbtMoveLogic.TryMoveByPath (doc, "", "up", out op, out oldIndex, out newIndex, out resolveError);
            EqB (ok, false, "TryMoveByPath без пути: отказ");
            EqS (resolveError, "node path is required", "пустой путь → прежний диагноз `node path is required`");
            EqOp (op, NbtMoveLogic.MoveOp.NodeNotFound, "пустой путь: исход NodeNotFound");

            ok = NbtMoveLogic.TryMoveByPath (null, "/level.dat/Data/Player/Pos/1", "up", out op, out oldIndex, out newIndex, out resolveError);
            EqB (ok, false, "TryMoveByPath без корневого узла: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.NodeNotFound, "нет корня: NodeNotFound");

            ok = NbtMoveLogic.TryMoveByPath (doc, "/level.dat/Data/Player/Pos/1", "down", out op, out oldIndex, out newIndex, out resolveError);
            EqB (ok, true, "TryMoveByPath + `down`: успех (тот же разыменованный узел, что и для `edit:`/`delete:`)");
            EqI (oldIndex, 1, "TryMoveByPath: oldIndex = 1 (ряд к этому шагу в этой копии не менялся)");
            EqI (newIndex, 2, "TryMoveByPath: newIndex = 2");
            Check (string.IsNullOrEmpty (resolveError), "успешный разымен — диагноза нет");

            // ---- узел вне дерева (не «нет узла», а «нельзя перемещать») ----
            TagByteDataNode detached = new TagByteDataNode (new TagNodeByte ((byte)7));
            ok = NbtMoveLogic.TryMove (detached, -1, out op, out oldIndex, out newIndex);
            EqB (ok, false, "оторванный узел (Parent == null): отказ");
            EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "оторванный узел: NotReorderable, а НЕ NodeNotFound (узел ЕСТЬ, просто ни к чему не привязан)");
            Check (detached.NodePath == "/*", "легаси-факт: у узла без родителя путь — `/*` (тот же дефект, что ловили в S11b)")
            ;

            // ---- смещение и направление ----
            ok = NbtMoveLogic.TryMove (pos2, 0, out op, out oldIndex, out newIndex);
            EqB (ok, false, "смещение 0: отказ");
            EqOp (op, NbtMoveLogic.MoveOp.InvalidArgument, "смещение 0: InvalidArgument (перемещения «никуда» нет)")
            ;

            DataNode motion1 = Walk (doc, "Data", "Player", "Motion", "1");
            Check (motion1 != null, "найден Data/Player/Motion/1 (середина списка из 3, значения-дубли 0/-0.078/0)");

            ok = NbtMoveLogic.TryMoveDirection (motion1, "up", out op, out oldIndex, out newIndex);
            EqB (ok, true, "TryMoveDirection(`up`): успех");
            EqI (oldIndex, 1, "TryMoveDirection(`up`): oldIndex = 1");
            EqI (newIndex, 0, "TryMoveDirection(`up`): newIndex = 0");

            ok = NbtMoveLogic.TryMoveDirection (motion1, " DOWN ", out op, out oldIndex, out newIndex);
            EqB (ok, true, "TryMoveDirection(` DOWN `): регистр и пробелы не значимы");
            EqI (oldIndex, 0, "TryMoveDirection(` DOWN `): oldIndex = 0");

            string[] badDirs = new string[] { "", "  ", null, "left", "upward", "UP_DOWN", "up down", "0", "1", "-1", "+1", "вверх" };
            for (int i = 0; i < badDirs.Length; i++) {
                ok = NbtMoveLogic.TryMoveDirection (motion1, badDirs[i], out op, out oldIndex, out newIndex);
                EqB (ok, false, "чужое направление " + Show (badDirs[i]) + ": отказ");
                EqOp (op, NbtMoveLogic.MoveOp.InvalidArgument, "чужое направление " + Show (badDirs[i]) + ": InvalidArgument");
                EqI (oldIndex, -1, "чужое направление " + Show (badDirs[i]) + ": индексы не вычисляются");
            }

            ok = NbtMoveLogic.TryMoveDirection (motion1, "up", out op, out oldIndex, out newIndex);
            EqB (ok, true, "Motion: `up` после цикла отказов — успех (отказные вызовы НЕ двигали узел)")
            ;
            EqOp (op, NbtMoveLogic.MoveOp.Applied, "…исход Applied");
            EqI (oldIndex, 1, "…oldIndex = 1: отказные вызовы не сдвинули узел");
            EqI (newIndex, 0, "…newIndex = 0");

            ok = NbtMoveLogic.TryMoveDirection (motion1, "up", out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "Motion: тот же узел вверх ещё раз → OutOfRange (упёрлось в начало)")
            ;
            EqI (oldIndex, 0, "Motion: oldIndex = 0 (позиция видна и в отказе)")
            ;

            int offset;
            EqB (NbtMoveLogic.TryDirection ("up", out offset), true, "TryDirection(`up`)");
            EqI (offset, -1, "TryDirection(`up`) → смещение -1 (десктоп `MoveNodeUp` → `ChangeRelativePosition (-1)`)");
            EqB (NbtMoveLogic.TryDirection ("Down", out offset), true, "TryDirection(`Down`)");
            EqI (offset, 1, "TryDirection(`Down`) → смещение +1");
            EqB (NbtMoveLogic.TryDirection ("up", out offset) && NbtMoveLogic.TryDirection ("down", out offset), true, "оба канонических направления различимы");
            EqB (NbtMoveLogic.TryDirection ("", out offset), false, "TryDirection(пустая строка) == false");
            EqI (offset, 0, "при отказе TryDirection смещение = 0");
            EqB (NbtMoveLogic.IsDirectionToken (" Up "), true, "IsDirectionToken нормализует");
            EqB (NbtMoveLogic.IsDirectionToken ("upward"), false, "IsDirectionToken(`upward`) == false");
            EqS (NbtMoveLogic.DirectionToken (-1), "up", "DirectionToken(-1) = up");
            EqS (NbtMoveLogic.DirectionToken (1), "down", "DirectionToken(+1) = down");
            Check (NbtMoveLogic.DirectionToken (0) == null, "DirectionToken(0) = null (направления нет — печатать `dir=` нечем)");
            EqI (NbtMoveLogic.OffsetForDirection ("up"), -1, "OffsetForDirection(`up`) = -1");
            EqI (NbtMoveLogic.OffsetForDirection ("nope"), 0, "OffsetForDirection(чужое) = 0");
            EqI (NbtMoveLogic.OffsetUp, -1, "канон смещения вверх = -1");
            EqI (NbtMoveLogic.OffsetDown, 1, "канон смещения вниз = +1");
            EqI (NbtMoveLogic.NoIndex, -1, "канон «индекса нет» = -1");

            // ---- сопоставимость вида `nbte-act` и смещения модели ----
            EqI (NbtEditScript.MoveOffsetOf ("moveup"), NbtMoveLogic.OffsetUp, "вид `moveup` → смещение канона слоя");
            EqI (NbtEditScript.MoveOffsetOf ("movedown"), NbtMoveLogic.OffsetDown, "вид `movedown` → смещение канона слоя");
            EqI (NbtEditScript.MoveOffsetOf ("edit"), 0, "чужой вид → смещения нет");
            ok = NbtMoveLogic.TryMove (motion1, NbtEditScript.MoveOffsetOf ("edit"), out op, out oldIndex, out newIndex);
            EqOp (op, NbtMoveLogic.MoveOp.InvalidArgument, "смещение чужого вида (0) → InvalidArgument, а не тихий успех");

            // ---- тексты и токены отказа ----
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.NotReorderable, "/x", "up"), "not reorderable", "текст отказа «нельзя перемещать»")
            ;
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.OutOfRange, "/x", "up"), "out of range", "текст отказа «за границей»");
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.NodeNotFound, "/x/y", "up"), "node not found: /x/y", "текст «нет узла» + путь");
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.NodeNotFound, null, "up"), "node not found: -", "пустой путь в тексте → `-`");
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.InvalidArgument, "/x", "frobnicate"), "unknown direction: frobnicate", "текст «чужое направление» + значение");
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.InvalidArgument, "/x", null), "unknown direction: -", "пустое направление в тексте → `-`");
            EqS (NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.Applied, "/x", "up"), "", "у успеха текста отказа нет");

            string[] toks = new string[] {
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.Applied),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NotReorderable),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.OutOfRange),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NodeNotFound),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.InvalidArgument),
            };
            EqS (toks[0], "", "токен успеха пуст (в строке нет `error=`)")
            ;
            EqS (toks[1], "notreorderable", "токен «нельзя перемещать»");
            EqS (toks[2], "outrange", "токен «за границей»");
            EqS (toks[3], "notfound", "токен «нет узла»");
            EqS (toks[4], "baddirection", "токен «чужое направление»");
            for (int i = 1; i < toks.Length; i++)
                Check (Regex.IsMatch (toks[i], "^[a-z]+$"), "токен " + Show (toks[i]) + " проходит алфавит поля `error=` (только строчные буквы, без пробелов)");

            EqS (NbtMoveLogic.ErrorToken ((NbtMoveLogic.MoveOp)99), "fail", "неизвестное значение enum → нейтральный токен");
            EqS (NbtMoveLogic.OpToken (NbtMoveLogic.MoveOp.Applied), "applied", "OpToken(Applied)");
            EqS (NbtMoveLogic.OpToken (NbtMoveLogic.MoveOp.NotReorderable), "notreorderable", "OpToken(NotReorderable)");
            EqS (NbtMoveLogic.OpToken (NbtMoveLogic.MoveOp.OutOfRange), "outrange", "OpToken(OutOfRange)");
            EqS (NbtMoveLogic.OpToken (NbtMoveLogic.MoveOp.NodeNotFound), "notfound", "OpToken(NodeNotFound)");
            EqS (NbtMoveLogic.OpToken (NbtMoveLogic.MoveOp.InvalidArgument), "badarg", "OpToken(InvalidArgument)");
            EqS (NbtMoveLogic.NodePathText (null), "-", "NodePathText(null) = -");
            EqS (NbtMoveLogic.NodePathText (difficulty), "/level.dat/Data/Difficulty", "NodePathText снимает путь узла модели");
            EqS (NbtMoveLogic.NodePathText (pos2), "/level.dat/Data/Player/Pos/1",
                 "легаси-факт: путь СМЕЩЁННОГО соседа тоже поменялся (сегмент пути детей списка = текущий индекс)")
            ;

            // значения enum закреплены (порядок в логах и в коде смоука зависит от них)
            EqI ((int)NbtMoveLogic.MoveOp.Applied, 0, "MoveOp.Applied = 0");
            EqI ((int)NbtMoveLogic.MoveOp.NotReorderable, 1, "MoveOp.NotReorderable = 1");
            EqI ((int)NbtMoveLogic.MoveOp.OutOfRange, 2, "MoveOp.OutOfRange = 2");
            EqI ((int)NbtMoveLogic.MoveOp.NodeNotFound, 3, "MoveOp.NodeNotFound = 3");
            EqI ((int)NbtMoveLogic.MoveOp.InvalidArgument, 4, "MoveOp.InvalidArgument = 4");

            // разные отказы дают РАЗНЫЕ токены — тот урок S11b про булеву подмену
            Check (NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NotReorderable) != NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.OutOfRange),
                   "«нельзя в принципе» и «упёрлось в границу» — РАЗНЫЕ токены (булева подмена запрещена)");
        }

        // ============================================================
        //  СЕКЦИЯ 3. фактическое поведение модели
        // ============================================================

        private static void ModelBehaviorChecks ()
        {
            Console.WriteLine ("--- 3. фактическое поведение модели: порядок тегов ДО/ПОСЛЕ, Parent.IsModified при IsModified=false у узла, отсутствие побочных изменений при отказе ---");

            // ---- (А) TAG_List скаляров: Pos (195.5, 76, 253.5) ----
            string pathA = TempCopy (LevelRel, "model-pos");
            NbtFileDataNode docA = NbtFileDataNode.TryCreateFrom (pathA);
            Check (docA != null, "(А) копия level.dat открыта (перемещение в TAG_List скаляров)");

            if (docA != null) {
                DataNode listA = Walk (docA, "Data", "Player", "Pos");
                TagListDataNode posA = listA as TagListDataNode;
                Check (posA != null, "(А) `Data/Player/Pos` — TAG_List модели (`TagListDataNode`)");
                EqS (ListSig (posA), "d195.5,d76,d253.5", "(А) фикстура: порядок значений `Pos` ДО");
                EqS (NodeListSig (listA), "0=d195.5,1=d76,2=d253.5", "(А) порядок узлов дерева ДО (сегмент пути = индекс)");
                EqI (listA != null ? listA.Nodes.Count : -1, 3, "(А) детей 3");

                DataNode moved = Walk (docA, "Data", "Player", "Pos", "1");
                string movedPath = (moved != null) ? moved.NodePath : null;

                NbtMoveLogic.MoveOp op;
                int oldIndex;
                int newIndex;
                bool ok = NbtMoveLogic.TryMove (moved, -1, out op, out oldIndex, out newIndex);
                EqB (ok, true, "(А) Pos/1 вверх: успех");
                EqI (oldIndex, 1, "(А) Pos/1 вверх: old=1");
                EqI (newIndex, 0, "(А) Pos/1 вверх: new=0");

                EqS (ListSig (posA), "d76,d195.5,d253.5", "(А) порядок ЗНАЧЕНИЙ ПОСЛЕ (мутация в самом теге-списке)")
                ;
                EqS (NodeListSig (listA), "0=d76,1=d195.5,2=d253.5", "(А) порядок УЗЛОВ дерева ПОСЛЕ (и `Nodes`, и контейнер тегов)")
                ;
                EqI (listA.Nodes.IndexOf (moved), 0, "(А) перемещённый узел реально стоит в `Nodes[0]` (ссылочное сравнение)");
                Check (moved != null && movedPath != null
                       && moved.NodePath == movedPath.Substring (0, movedPath.LastIndexOf ('/')) + "/0",
                       "(А) путь перемещённого узла изменился только последним сегментом (сегмент = индекс)")
                ;

                // легаси-факт модели: помечается РОДИТЕЛЬ (`IsParentModified`), а не сам узел
                EqB (listA.IsModified, true, "(А) LEGACY: помечен РОДИТЕЛЬ (`IsParentModified = true` → `Parent.IsDataModified`, TagDataNode.cs:312) — им оказался сам TAG_List");
                EqB (moved.IsModified, false, "(А) LEGACY: у ПЕРЕМЕЩЁННОГО узла `IsModified` осталось false (модель его не выставляет)")
                ;
                DataNode playerA = Walk (docA, "Data", "Player");
                DataNode dataA = Child (docA, "Data");
                EqB (playerA.IsModified, true, "(А) признак изменения всплывает до предков (`CalculateChildModifiedState`, DataNode.cs:113-122)");
                EqB (dataA.IsModified, true, "(А) и до `Data`");
                EqB (docA.IsModified, true, "(А) и до корня: документ «грязный» для `Save` и подтверждений S11a");
                Check (AnyModified (docA), "(А) обход дерева видит изменение");

                // запись на диск и перечитывание — порядок дошёл до файла
                docA.Save ();
                Check (Sha256 (pathA) != LevelSha, "(А) байты копии ИЗМЕНИЛИСЬ (перезапись дошла до файла)")
                ;

                NbtFileDataNode againA = NbtFileDataNode.TryCreateFrom (pathA);
                Check (againA != null, "(А) сохранённая копия перечитана");
                if (againA != null) {
                    TagListDataNode posR = Walk (againA, "Data", "Player", "Pos") as TagListDataNode;
                    EqS (ListSig (posR), "d76,d195.5,d253.5", "(А) ПЕРЕЧИТЫВАНИЕ С ДИСКА: новый порядок значений зафиксирован в файле");
                    EqI (posR != null && posR.Tag != null ? posR.Tag.Count : -1, 3, "(А) число элементов не изменилось (3)");
                }
            }

            // ---- (Б) TAG_List составных: Attributes (4 compoundа с `Name`) ----
            string pathB = TempCopy (LevelRel, "model-attributes");
            NbtFileDataNode docB = NbtFileDataNode.TryCreateFrom (pathB);
            Check (docB != null, "(Б) копия level.dat открыта (перемещение compound-детей TAG_List)")
            ;

            if (docB != null) {
                DataNode attrsB = Walk (docB, "Data", "Player", "Attributes");
                TagListDataNode attrsList = attrsB as TagListDataNode;
                EqS (ListSig (attrsList),
                     "C:generic.maxHealth,C:generic.knockbackResistance,C:generic.movementSpeed,C:generic.attackDamage",
                     "(Б) фикстура: порядок compoundов `Attributes` ДО (по тегу `Name`)");

                DataNode last = Walk (docB, "Data", "Player", "Attributes", "3");
                string lastPath = (last != null) ? last.NodePath : null;

                NbtMoveLogic.MoveOp op;
                int oldIndex;
                int newIndex;
                bool ok = NbtMoveLogic.TryMove (last, -1, out op, out oldIndex, out newIndex);
                EqB (ok, true, "(Б) Attributes/3 вверх: успех");
                EqOp (op, NbtMoveLogic.MoveOp.Applied, "(Б) Attributes/3 вверх: Applied");
                EqI (oldIndex, 3, "(Б) old=3");
                EqI (newIndex, 2, "(Б) new=2");

                EqS (ListSig (attrsList),
                     "C:generic.maxHealth,C:generic.knockbackResistance,C:generic.attackDamage,C:generic.movementSpeed",
                     "(Б) порядок compoundов ПОСЛЕ: последний переехал на предпоследнюю позицию")
                ;
                EqS (last != null ? last.NodePathName : null, "2", "(Б) сегмент пути перемещённого узла стал `2`")
                ;
                EqS (lastPath, "/level.dat/Data/Player/Attributes/3", "(Б) СНЯТЫЙ ДО мутации путь остался прежним (по нему и печатается лог)")
                ;
                EqB (attrsB.IsModified, true, "(Б) список-родитель помечен изменённым");
                EqB (last.IsModified, false, "(Б) сам перемещённый compound — НЕ изменён");
            }

            // ---- (В) отказ НЕ должен менять ничего (десктоп: при false побочных эффектов нет) ----
            string pathC = TempCopy (LevelRel, "model-refuse");
            NbtFileDataNode docC = NbtFileDataNode.TryCreateFrom (pathC);
            Check (docC != null, "(В) копия level.dat открыта (отказ без побочных эффектов)")
            ;

            if (docC != null) {
                DataNode listC = Walk (docC, "Data", "Player", "Pos");
                DataNode firstC = Walk (docC, "Data", "Player", "Pos", "0");
                TagListDataNode posC = listC as TagListDataNode;
                string sigBefore = ListSig (posC);
                string nodesBefore = NodeListSig (listC);
                List<string> dataNamesBefore = ChildNames (Child (docC, "Data"));

                NbtMoveLogic.MoveOp op;
                int oldIndex;
                int newIndex;
                bool ok = NbtMoveLogic.TryMove (firstC, -1, out op, out oldIndex, out newIndex);
                EqB (ok, false, "(В) Pos/0 вверх: отказ (граница)");
                EqOp (op, NbtMoveLogic.MoveOp.OutOfRange, "(В) исход OutOfRange");
                EqS (ListSig (posC), sigBefore, "(В) ПОСЛЕ отказа порядок значений НЕ изменился");
                EqS (NodeListSig (listC), nodesBefore, "(В) ПОСЛЕ отказа порядок узлов НЕ изменился");
                EqI (NbtMoveLogic.TagIndexOf (firstC), 0, "(В) индекс того же узла НЕ изменился");
                EqB (listC.IsModified, false, "(В) список НЕ помечен изменённым");
                EqB (firstC.IsModified, false, "(В) узел НЕ помечен изменённым");
                EqB (docC.IsModified, false, "(В) документ НЕ стал «грязным» — ключевое требование к отказу");
                EqS (Join (ChildNames (Child (docC, "Data")), ","), Join (dataNamesBefore, ","),
                     "(В) набор тегов `Data` не изменился (36 имён на месте)");
                Check (Sha256 (pathC) == LevelSha, "(В) файл копии НЕ перезаписывался (байты совпадают с исходной фикстурой)")
                ;

                ok = NbtMoveLogic.TryMove (Child (Child (docC, "Data"), "Difficulty"), +1, out op, out oldIndex, out newIndex);
                EqOp (op, NbtMoveLogic.MoveOp.NotReorderable, "(В) compound-сосед: NotReorderable");
                EqB (docC.IsModified, false, "(В) и здесь документ остался чистым");
                EqS (Join (ChildNames (Child (docC, "Data")), ","), Join (dataNamesBefore, ","),
                     "(В) порядок тегов compoundа модель НЕ меняет (перемещение в compound запрещено флагом Reorder)");
            }

            // ---- (Г) прямой вызов модели: слой не подменяет и не обходит мутацию ----
            string pathD = TempCopy (LevelRel, "model-direct");
            NbtFileDataNode docD = NbtFileDataNode.TryCreateFrom (pathD);
            Check (docD != null, "(Г) копия level.dat открыта (прямые вызовы модели)")
            ;

            if (docD != null) {
                DataNode listD = Walk (docD, "Data", "Player", "Motion");
                TagListDataNode motionD = listD as TagListDataNode;
                EqS (ListSig (motionD), "d0,d-0.0784000015258789,d0", "(Г) фикстура: `Motion` = (0, -0.0784…, 0) — ДВА одинаковых значения");

                DataNode motionLast = Walk (docD, "Data", "Player", "Motion", "2");
                EqI (NbtMoveLogic.TagIndexOf (motionLast), 2,
                     "(Г) GetTagIndex различает ДУБЛИ значений: индекс снят по ссылке (у Substrate.Nbt.TagNode* нет Equals)");

                EqB (motionLast.ChangeRelativePosition (1), false, "(Г) motion/2 вниз: модель отказала (последний элемент, :303-304)");
                EqS (ListSig (motionD), "d0,d-0.0784000015258789,d0", "(Г) после отказа модели порядок не изменился");
                EqB (motionLast.ChangeRelativePosition (-2), true,
                     "(Г) LEGACY: модель ДОПУСКАЕТ смещение |offset|>1 (граница проверяется формулой, а не «±1») — слой этого не чинит, а только предпроверяет ту же границу")
                ;
                EqS (ListSig (motionD), "d0,d0,d-0.0784000015258789", "(Г) фактический порядок после ПРЯМОГО вызова модели (узел уехал на 0)")
                ;
                EqB (motionLast.ChangeRelativePosition (-1), false, "(Г) motion/0 вверх: модель отказала (уже первый)");
                EqS (ListSig (motionD), "d0,d0,d-0.0784000015258789", "(Г) и здесь порядок не изменился");
                EqI (NbtMoveLogic.TagIndexOf (motionLast), 0, "(Г) слой видит новую позицию того же узла (индекс по ссылке, дубли значений не мешают)");

                DataNode diffD = Child (Child (docD, "Data"), "Difficulty");
                EqB (diffD.ChangeRelativePosition (1), false, "(Г) compound-сосед: `ChangeRelativePosition` ложен и у модели (гейт `CanReoderNode`, :299)");
                EqB (docD.IsModified, true, "(Г) прямое перемещение тоже делает документ «грязным» (тот же `IsParentModified`)");
            }

            // ---- (Д) region: Sections (5 compoundов с `Y`) + сохранение и перечитывание ----
            string pathE = TempCopy (RegionRel, "model-region");
            RegionFileDataNode regE = RegionFileDataNode.TryCreateFrom (pathE);
            Check (regE != null, "(Д) копия r.0.0.mca открыта (перемещение внутри чанка)")
            ;

            if (regE != null) {
                regE.Expand ();
                DataNode chunkE = null;
                foreach (DataNode c in regE.Nodes) {
                    chunkE = c;
                    break;
                }
                Check (chunkE != null, "(Д) первый чанок найден: " + Show (chunkE != null ? chunkE.NodePath : null));

                DataNode sectionsE = Walk (chunkE, "Level", "Sections");
                TagListDataNode sectionsList = sectionsE as TagListDataNode;
                EqS (ListSig (sectionsList), "C:Y=0,C:Y=1,C:Y=2,C:Y=3,C:Y=4", "(Д) фикстура: `Level/Sections` = Y 0…4 ДО");
                EqB (regE.IsModified, false, "(Д) ДО перемещения region-документ чист");

                DataNode sec2E = Walk (chunkE, "Level", "Sections", "2");
                NbtMoveLogic.MoveOp op;
                int oldIndex;
                int newIndex;
                bool ok = NbtMoveLogic.TryMove (sec2E, -1, out op, out oldIndex, out newIndex);
                EqB (ok, true, "(Д) Sections/2 вверх: успех");
                EqI (oldIndex, 2, "(Д) old=2");
                EqI (newIndex, 1, "(Д) new=1");
                EqS (ListSig (sectionsList), "C:Y=0,C:Y=2,C:Y=1,C:Y=3,C:Y=4", "(Д) порядок секций ПОСЛЕ: Y=2 встала на место Y=1");
                EqB (sectionsE.IsModified, true, "(Д) список-родитель помечен");
                EqB (chunkE.IsModified, true, "(Д) чанок помечен (всплытие) → `Save()` его перезапишет");
                EqB (regE.IsModified, true, "(Д) region-документ «грязный»");

                regE.Save ();

                RegionFileDataNode againE = RegionFileDataNode.TryCreateFrom (pathE);
                Check (againE != null, "(Д) сохранённый region перечитан");
                if (againE != null) {
                    againE.Expand ();
                    DataNode chunkR = null;
                    foreach (DataNode c in againE.Nodes) {
                        if (c.NodePathName == chunkE.NodePathName) {
                            chunkR = c;
                            break;
                        }
                    }
                    DataNode sectionsR = Walk (chunkR, "Level", "Sections");
                    EqS (ListSig (sectionsR as TagListDataNode), "C:Y=0,C:Y=2,C:Y=1,C:Y=3,C:Y=4",
                         "(Д) ПЕРЕЧИТЫВАНИЕ С ДИСКА: новый порядок секций записан в чанок")
                    ;
                }

                string regAfter = Sha256Shared (pathE);
                if (regAfter == null) {
                    Console.WriteLine ("NOTE   хеш копии region снять нельзя (модель держит handle): сравнение идёт по перечитыванию");
                } else {
                    Check (regAfter != RegionSha, "(Д) байты копии region ИЗМЕНИЛИСЬ")
                    ;
                }
            }
        }

        // ============================================================
        //  СЕКЦИЯ 4. whitelist и разбор `nbte-act`
        // ============================================================

        private static void ScriptParseChecks ()
        {
            Console.WriteLine ("--- 4. nbte-act: MoveKinds (2), AllKinds = 30 (после S12b), KnownKinds = 18 без изменений, разбор moveup:/movedown: ---");

            EqI (NbtEditScript.KnownKinds.Length, 18, "базовый whitelist KnownKinds остался равным 18 (эталон s8probe не сломан)");
            EqI (NbtEditScript.ConfirmKinds.Length, 3, "ConfirmKinds фазы S11a не тронут (3)");
            EqI (NbtEditScript.BatchKinds.Length, 6, "BatchKinds фазы S11b не тронут (6)");
            EqI (NbtEditScript.MoveKinds.Length, 2, "MoveKinds фазы S12a: ровно 2 новых вида");
            // ЭТАЛОН 29 ПЕРЕПИСАН ФАЗОЙ S12b (задача S12b-1, разрешено постановкой): добавлен список
            // `ClearKinds` (1 вид, `clearlist`), прежние 29 видов не тронуты.
            EqI (NbtEditScript.AllKinds.Length, 30, "полный whitelist: 18 + 3 + 6 + 2 (S12a) + 1 (S12b) = 30");

            EqS (NbtEditScript.MoveKinds[0], "moveup", "MoveKinds[0] = `moveup` (первым — вверх, как в паре десктопных команд)")
            ;
            EqS (NbtEditScript.MoveKinds[1], "movedown", "MoveKinds[1] = `movedown`");

            foreach (string kind in NbtEditScript.AllKinds)
                Check (NbtEditScript.IsKnownKind (kind), "whitelist принимает вид `" + kind + "`");

            foreach (string kind in NbtEditScript.MoveKinds) {
                Check (NbtEditScript.IsMoveKind (kind), "IsMoveKind(`" + kind + "`) == true");
                Check (Array.IndexOf (NbtEditScript.AllKinds, kind) >= 0, "новый вид `" + kind + "` входит в полный AllKinds");
                Check (Array.IndexOf (NbtEditScript.KnownKinds, kind) < 0,
                       "новый вид `" + kind + "` НЕ добавлен в эталонный KnownKinds (бейзлайн s8probe сохранён)");
                Check (Array.IndexOf (NbtEditScript.ConfirmKinds, kind) < 0, "новый вид `" + kind + "` НЕ в ConfirmKinds фазы S11a");
                Check (Array.IndexOf (NbtEditScript.BatchKinds, kind) < 0, "новый вид `" + kind + "` НЕ в BatchKinds фазы S11b");
            }

            string[] foreign = new string[] {
                "edit", "rename", "create", "delete", "copy", "cut", "paste", "save", "ruleset", "search",
                "searchall", "findnext", "replace", "replaceall", "repladd", "repldel", "replclear", "delmatch",
                "confirm", "setmodified", "touch", "selectadd", "selectdel", "selecttoggle", "selectprimary",
                "selectclear", "deleteselected",
            };
            for (int i = 0; i < foreign.Length; i++)
                Check (!NbtEditScript.IsMoveKind (foreign[i]), "IsMoveKind(`" + foreign[i] + "`) == false (чужие виды не в списке)");

            EqB (NbtEditScript.IsMoveKind (null), false, "IsMoveKind(null) == false");
            EqB (NbtEditScript.IsMoveKind (""), false, "IsMoveKind(\"\") == false");
            EqB (NbtEditScript.IsMoveKind ("move"), false, "IsMoveKind(`move`) == false (усечённое имя не принимается)")
            ;
            EqB (NbtEditScript.IsMoveKind ("moveups"), false, "IsMoveKind(`moveups`) == false (прироста нет)");
            EqB (NbtEditScript.IsMoveKind ("move_up"), false, "IsMoveKind(`move_up`) == false (подчёркивание не канон)");
            EqB (NbtEditScript.IsMoveKind ("MoveUp"), true, "регистр вида не влияет (нормализация перед сверкой)")
            ;
            Check (NbtEditScript.IsMoveKind (" MoveDown "), "пробелы вокруг вида нормализуются тримом");

            // AllKinds = объединение списков фаз S8…S12b без дублей
            HashSet<string> union = new HashSet<string> (StringComparer.Ordinal);
            int total = 0;

            foreach (string k in NbtEditScript.KnownKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.ConfirmKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.BatchKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.MoveKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.ClearKinds) { union.Add (k); total++; }

            EqI (total, 30, "суммарно пять списков дают 30 записей (18 + 3 + 6 + 2 + 1, S12b)");
            EqI (union.Count, 30, "дублей в списках нет (AllKinds = объединение без пересечений)");
            EqB (union.Count == NbtEditScript.AllKinds.Length, true, "AllKinds ровно такой же по составу, как объединение списков");

            // прежние 27 видов не перемещались и не пропали: порядок = преждний список + два новых
            for (int i = 0; i < 27; i++)
                Check (NbtEditScript.AllKinds[i] != "moveup" && NbtEditScript.AllKinds[i] != "movedown",
                       "первые 27 позиций AllKinds не содержат новых видов (добавлены в конец, порядок прежних сохранён)");
            EqS (NbtEditScript.AllKinds[27], "moveup", "AllKinds[27] = `moveup`");
            EqS (NbtEditScript.AllKinds[28], "movedown", "AllKinds[28] = `movedown`");

            // ---- разбор: moveup/movedown — обычные узловые виды ----
            string samplePath = "/level.dat/Data/Player/Pos/1";

            for (int i = 0; i < NbtEditScript.MoveKinds.Length; i++) {
                string kind = NbtEditScript.MoveKinds[i];

                List<NbtEditScript.EditAction> a = NbtEditScript.Parse (kind + ":" + samplePath);

                EqI (a.Count, 1, "разбор `" + kind + ":<путь>` даёт одну операцию");
                Check (a.Count == 1, "разбор `" + kind + "` не потерял операцию");

                if (a.Count == 1) {
                    EqS (a[0].Kind, kind, "Kind == `" + kind + "`");
                    EqS (a[0].Path, samplePath, "Path == канонический путь узла (то же поле, что у `edit:`/`delete:`)");
                    Check (NbtEditScript.IsKnownKind (a[0].Kind), "разобранный вид проходит whitelist");
                    Check (NbtEditScript.IsMoveKind (a[0].Kind), "разобранный вид проходит проверку домена S12a");
                    EqI (NbtEditScript.MoveOffsetOf (a[0].Kind), (kind == "moveup") ? -1 : 1, "вид → смещение модели");
                    Check (a[0].Value == null, "у `" + kind + "` нет поля значения");
                    Check (a[0].Type == null, "у `" + kind + "` нет поля типа");
                    Check (a[0].Extra == null, "у `" + kind + "` нет поля Extra");
                }
            }

            List<NbtEditScript.EditAction> norm = NbtEditScript.Parse ("  MoveUp : /level.dat/Data/Player/Attributes/2 ");
            EqI (norm.Count, 1, "разбор с пробелами вокруг `:` даёт одну операцию");
            if (norm.Count == 1) {
                EqS (norm[0].Kind, "moveup", "вид нормализован (регистр+трим)");
                EqS (norm[0].Path, "/level.dat/Data/Player/Attributes/2", "путь потримлен (в adb пробелы вокруг ':' — обычное дело)");
            }

            List<NbtEditScript.EditAction> emptyPath = NbtEditScript.Parse ("moveup:");
            EqI (emptyPath.Count, 1, "`moveup:` разбирается в одну операцию (отказ даёт исполнитель, не разбор)")
            ;
            if (emptyPath.Count == 1) {
                EqS (emptyPath[0].Path, "", "пустой путь → Path = пустая строка → прежний диагноз `node path is required: moveup` (печатает исполнитель)");
                Check (NbtEditScript.IsMoveKind (emptyPath[0].Kind), "вид распознан, хотя пути нет (гейт вида идёт ДО поиска узла — правило S8)")
                ;
            }

            List<NbtEditScript.EditAction> noPath = NbtEditScript.Parse ("movedown");
            EqI (noPath.Count, 1, "`movedown` без двоеточия — одна операция");
            if (noPath.Count == 1) {
                Check (noPath[0].Path == null, "пути нет вовсе → Path = null (тот же контракт, что у `delete`)");
                Check (NbtEditScript.IsMoveKind (noPath[0].Kind), "вид распознан");
            }

            // путь с цифрами и точками, путь чанка (пробелов в NodePath у region-чанков нет: сегмент = `x.z`)
            List<NbtEditScript.EditAction> regionPath = NbtEditScript.Parse ("movedown:/r.0.0.mca/0.3/Level/Sections/0");
            EqI (regionPath.Count, 1, "разбор пути внутри region-чанка");
            if (regionPath.Count == 1)
                EqS (regionPath[0].Path, "/r.0.0.mca/0.3/Level/Sections/0", "путь сегментов чанка сохранён целиком (сегмент чанка = `x.z`)");

            // цепочка из двух перемещений через `;` (скриптовый вход умеет несколько операций)
            List<NbtEditScript.EditAction> chain = NbtEditScript.Parse ("moveup:/level.dat/Data/Player/Pos/1;movedown:/level.dat/Data/Player/Pos/2");
            EqI (chain.Count, 2, "цепочка `moveup:…;movedown:…` разбирается в две операции");
            if (chain.Count == 2) {
                EqS (chain[0].Kind, "moveup", "первая операция — вверх");
                EqS (chain[1].Kind, "movedown", "вторая операция — вниз");
                Check (NbtEditScript.IsMoveKind (chain[0].Kind) && NbtEditScript.IsMoveKind (chain[1].Kind), "обе операции — домен S12a");
            }

            // ---- отказ неизвестного вида ----
            List<NbtEditScript.EditAction> frob = NbtEditScript.Parse ("moveupward:" + samplePath);
            EqI (frob.Count, 1, "неизвестный вид всё равно попадает в разбор (решает вызывающая сторона)")
            ;
            if (frob.Count == 1) {
                Check (!NbtEditScript.IsKnownKind (frob[0].Kind), "whitelist отвергает `moveupward`");
                Check (!NbtEditScript.IsMoveKind (frob[0].Kind), "домен S12a его тоже не принимает");
                EqS (NbtEditScript.UnknownOperationError (frob[0].Kind), "unknown operation: moveupward",
                     "диагноз неизвестного вида не изменился (эталон S8)")
                ;
            }

            Check (!NbtEditScript.IsKnownKind ("up"), "отказ на виде `up` (направление — НЕ вид операции)");
            Check (!NbtEditScript.IsKnownKind ("down"), "отказ на виде `down`");
            Check (!NbtEditScript.IsKnownKind ("moveupdown"), "отказ на склеенном `moveupdown`");
            Check (!NbtEditScript.IsKnownKind ("moveup2"), "отказ на `moveup2`");
            EqI (NbtEditScript.Parse (null).Count, 0, "пустая спека → ноль операций");
            EqI (NbtEditScript.Parse ("").Count, 0, "пустая строка → ноль операций");
        }

        // ============================================================
        //  СЕКЦИЯ 5. формат NBTE-MOVE (эталонный печататель + строгость + санитайз)
        // ============================================================

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 5. формат NBTE-MOVE настоящим печатателем: точные строки, группы MoveRx, прежнее поведение остальных форматов ---");

            // ---- успех ----
            string okLine = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/1", "up", 1, 0, true, null);
            });
            EqS (okLine, "NBTE-MOVE /level.dat/Data/Player/Pos/1 dir=up old=1 new=0 result=ok",
                 "ЭТАЛОН строки перемещения (успех, `dir=up`)");
            RxOk (okLine, NbtProbeLog.MoveRx, "эталонная строка разбирается эталонным MoveRx");
            RxOk (okLine, NbtProbeLog.MovePattern, "тот же текст совпадает с эталонным шаблоном MovePattern");
            EqS (Group (okLine, NbtProbeLog.MoveRx, "1"), "/level.dat/Data/Player/Pos/1", "группа 1 = путь узла (снят ДО мутации)")
            ;
            EqS (Group (okLine, NbtProbeLog.MoveRx, "2"), "up", "группа 2 = направление");
            EqS (Group (okLine, NbtProbeLog.MoveRx, "3"), "1", "группа 3 = old");
            EqS (Group (okLine, NbtProbeLog.MoveRx, "4"), "0", "группа 4 = new");
            EqS (Group (okLine, NbtProbeLog.MoveRx, "5"), "ok", "группа 5 = result");
            EqS (Group (okLine, NbtProbeLog.MoveRx, "6"), "", "поля `error=` при успехе нет");
            Check (!okLine.Contains ("error="), "при успехе хвост `error=` НЕ печатается (печататель добавляет его только при непустом тексте)")
            ;

            string okDown = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/level.dat/Data/Player/Attributes/3", "down", 3, 2, true, "");
            });
            EqS (okDown, "NBTE-MOVE /level.dat/Data/Player/Attributes/3 dir=down old=3 new=2 result=ok",
                 "ЭТАЛОН `dir=down` (пустой error = то же, что null)");
            RxOk (okDown, NbtProbeLog.MoveRx, "`dir=down` разбирается");

            // ---- отказы ----
            string range = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/0", "up", 0, -1, false, NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.OutOfRange));
            });
            EqS (range, "NBTE-MOVE /level.dat/Data/Player/Pos/0 dir=up old=0 new=-1 result=fail error=outrange",
                 "ЭТАЛОН границы ряда: `new=-1` (запрошенная позиция) и токен `outrange`");
            RxOk (range, NbtProbeLog.MoveRx, "отказной эталон разбирается MoveRx");
            EqS (Group (range, NbtProbeLog.MoveRx, "6"), "outrange", "токен отказа в группе `error=`");
            EqS (Group (range, NbtProbeLog.MoveRx, "5"), "fail", "result=fail");

            string notreorderable = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/level.dat/Data/Difficulty", "up", -1, -1, false, NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NotReorderable));
            });
            EqS (notreorderable, "NBTE-MOVE /level.dat/Data/Difficulty dir=up old=-1 new=-1 result=fail error=notreorderable",
                 "ЭТАЛОН «нельзя перемещать в принципе»: индексы -1 и отдельный токен (НЕ тот же, что у границы)")
            ;
            RxOk (notreorderable, NbtProbeLog.MoveRx, "этот отказ тоже разбирается");

            string notfound = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/level.dat/Data/Player/NoSuchTag", "down", -1, -1, false, NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NodeNotFound));
            });
            EqS (notfound, "NBTE-MOVE /level.dat/Data/Player/NoSuchTag dir=down old=-1 new=-1 result=fail error=notfound",
                 "ЭТАЛОН «нет узла»");
            RxOk (notfound, NbtProbeLog.MoveRx, "и он разбирается");

            string baddir = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/1", "-", -1, -1, false, NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.InvalidArgument));
            });
            EqS (baddir, "NBTE-MOVE /level.dat/Data/Player/Pos/1 dir=- old=-1 new=-1 result=fail error=baddirection",
                 "защитная ветка: пустое направление печатается как `-`…")
            ;
            RxNo (baddir, NbtProbeLog.MoveRx, "…и MoveRx такую строку ОТВЕРГАЕТ (значит «чужое направление» обязан ловить исполнитель до печати, а не попадать в лог)")
            ;

            // ---- алфавит поля `error=` = токены слоя ----
            string[] tokens = new string[] {
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NotReorderable),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.OutOfRange),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NodeNotFound),
                NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.InvalidArgument),
            };
            for (int i = 0; i < tokens.Length; i++) {
                string line = LoggedEmit (delegate () {
                    NbtProbeLog.Move ("/x/y", "up", -1, -1, false, tokens[i]);
                });
                RxOk (line, NbtProbeLog.MoveRx, "токен `" + tokens[i] + "` проходит формат (печататель + MoveRx — одна связка)")
                ;
                EqS (Group (line, NbtProbeLog.MoveRx, "6"), tokens[i], "токен `" + tokens[i] + "` читается обратно из группы `error=`");
            }

            // ---- направление = канон слоя ----
            EqS (NbtMoveLogic.DirUp, "up", "константа направления up совпадает с алфавитом MoveRx");
            EqS (NbtMoveLogic.DirDown, "down", "константа направления down совпадает с алфавитом MoveRx");

            // ---- прецеденты больших/нулевых индексов ----
            string big = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/r.0.0.mca/0.3/Level/Sections/4", "down", 4, 5, false, "outrange");
            });
            EqS (big, "NBTE-MOVE /r.0.0.mca/0.3/Level/Sections/4 dir=down old=4 new=5 result=fail error=outrange",
                 "путь чанка region (сегмент `0.3`) и new = TagCount — печатаются как есть");
            RxOk (big, NbtProbeLog.MoveRx, "и разбираются");

            string zero = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/a", "up", 0, 0, true, null);
            });
            RxOk (zero, NbtProbeLog.MoveRx, "`old=0 new=0` различимы (это НЕ пропущенные значения)")
            ;

            // ---- прежние форматы НЕ затронуты добавкой нового ----
            string legacyDelete = LoggedEmit (delegate () {
                NbtProbeLog.Delete ("/level.dat/Data/Difficulty", "ok");
            });
            EqS (legacyDelete, "NBTE-DELETE /level.dat/Data/Difficulty result=ok", "строка удаления S8 печатается БЕЗ изменений");
            RxOk (legacyDelete, @"^NBTE-DELETE (\S+) result=(ok|fail)$", "прежний S8-шаблон удаления принимает строку как раньше");

            string legacySelect = LoggedEmit (delegate () {
                NbtProbeLog.SelectionState ("/level.dat", NbtProbeLog.SelOpToggle, "/level.dat/Data/Difficulty", 1, "/level.dat/Data/Difficulty", "/level.dat/Data/Difficulty");
            });
            EqS (legacySelect, "NBTE-SELECT /level.dat action=toggle node=/level.dat/Data/Difficulty count=1 primary=/level.dat/Data/Difficulty paths=/level.dat/Data/Difficulty",
                 "строка состояния выбора S11b не изменилась");
            RxOk (legacySelect, NbtProbeLog.SelectRx, "её по-прежнему разбирает SelectRx");

            string legacyConfirm = LoggedEmit (delegate () {
                NbtProbeLog.Confirm ("/sdcard/level.dat", "openfile", true, false);
            });
            EqS (legacyConfirm, "NBTE-CONFIRM /sdcard/level.dat action=openfile modified=true result=cancel",
                 "строка подтверждения S11a не изменилась");
            RxOk (legacyConfirm, NbtProbeLog.ConfirmRx, "её по-прежнему разбирает ConfirmRx");

            string legacyBatch = LoggedEmit (delegate () {
                NbtProbeLog.BatchDelete ("/level.dat", true, 3, 1, 0, 2, "ok");
            });
            EqS (legacyBatch, "NBTE-BATCHDEL /level.dat confirm=ok requested=3 deleted=1 failed=0 elided=2 result=ok",
                 "сводная строка пакетного удаления S11b не изменилась");
            RxOk (legacyBatch, NbtProbeLog.BatchDelRx, "её по-прежнему разбирает BatchDelRx");

            string legacyHex = LoggedEmit (delegate () {
                NbtProbeLog.Hex ("Blocks", 4096, 16, 12, 0, "ok");
            });
            EqS (legacyHex, "NBTE-HEX Blocks bytes=4096 per=16 caret=12 sel=0 result=ok", "строка hex-редактора S10 не изменилась");
            RxOk (legacyHex, NbtProbeLog.HexRx, "её по-прежнему разбирает HexRx");

            EqI (CountOccurrences (legacySelect, "NBTE-MOVE"), 0, "в прежние строки новое имя формата не попало");
        }

        private static void StrictFormatChecks ()
        {
            Console.WriteLine ("--- 6. строгость MoveRx: чужое направление, лишние и пропущенные поля, похожие префиксы, чужие форматы ---");

            string good = "NBTE-MOVE /level.dat/Data/Player/Pos/1 dir=up old=1 new=0 result=ok";
            string goodFail = "NBTE-MOVE /level.dat/Data/Player/Pos/0 dir=up old=0 new=-1 result=fail error=outrange";

            RxOk (good, NbtProbeLog.MoveRx, "эталон успеха принимается");
            RxOk (goodFail, NbtProbeLog.MoveRx, "эталон отказа принимается");

            // похожие префиксы
            RxNo ("NBTE-MOVEX /a dir=up old=1 new=0 result=ok", NbtProbeLog.MoveRx, "похожий префикс `NBTE-MOVEX` отвергается");
            RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=okx", NbtProbeLog.MoveRx, "хвостовой мусор после токена отвергается");
            RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=ok trailing", NbtProbeLog.MoveRx, "лишний хвост отвергается");
            RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=ok  ", NbtProbeLog.MoveRx, "пробелы на конце отвергаются (значения санитизируются)")
            ;
            RxNo ("NBTE-MOVES /a dir=up old=1 new=0 result=ok error=outrange", NbtProbeLog.MoveRx, "префикс `NBTE-MOVES` отвергается");
            RxNo ("NBTE-DELETE /a result=ok", NbtProbeLog.MoveRx, "строка удаления не похожа на перемещение");
            RxNo ("NBTE-CONFIRM /a action=close modified=true result=cancel", NbtProbeLog.MoveRx, "строка подтверждения не похожа на перемещение");
            RxNo (goodSelectLine (), NbtProbeLog.MoveRx, "строка состояния выбора не похожа на перемещение");
            RxNo ("NBTE-SELECT /a action=add node=/b count=1 primary=/b paths=/b", NbtProbeLog.MoveRx, "тот же отказ для другой формы SELECT");
            RxNo (good, NbtProbeLog.SelectRx, "обратно: MoveRx-строка НЕ разбирается SelectRx");
            RxNo (good, NbtProbeLog.DelConfirmRx, "MoveRx-строка НЕ разбирается DelConfirmRx");
            RxNo (good, NbtProbeLog.BatchDelRx, "MoveRx-строка НЕ разбирается BatchDelRx");
            RxNo (good, NbtProbeLog.ConfirmRx, "MoveRx-строка НЕ разбирается ConfirmRx");
            RxNo (good, NbtProbeLog.HexRx, "MoveRx-строка НЕ разбирается HexRx");

            // пропущенные поля
            RxNo ("NBTE-MOVE /a old=1 new=0 result=ok", NbtProbeLog.MoveRx, "без `dir=` не принимается");
            RxNo ("NBTE-MOVE /a dir=up new=0 result=ok", NbtProbeLog.MoveRx, "без `old=` не принимается");
            RxNo ("NBTE-MOVE /a dir=up old=1 result=ok", NbtProbeLog.MoveRx, "без `new=` не принимается");
            RxNo ("NBTE-MOVE /a dir=up old=1 new=0", NbtProbeLog.MoveRx, "без `result=` не принимается");
            RxNo ("NBTE-MOVE dir=up old=1 new=0 result=ok", NbtProbeLog.MoveRx, "без пути не принимается (`-` обязателен, если пути нет)")
            ;
            RxOk ("NBTE-MOVE - dir=up old=-1 new=-1 result=fail error=notfound", NbtProbeLog.MoveRx,
                  "путь-заглушка `-` и индексы `-1` допустимы форматом");

            // лишние поля
            RxNo (good + " modified=true", NbtProbeLog.MoveRx, "лишнее поле `modified=` отвергается (это не NBTE-CONFIRM)")
            ;
            RxNo (good + " count=1", NbtProbeLog.MoveRx, "лишнее поле `count=` отвергается (это не NBTE-DELCONFIRM)")
            ;
            RxNo (good + " node=/a", NbtProbeLog.MoveRx, "лишнее поле `node=` отвергается (это не NBTE-SELECT)")
            ;
            RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=ok error=outrange extra=x", NbtProbeLog.MoveRx,
                  "два хвостовых поля отвергаются");

            // чужие значения направления и итога
            string[] badDirs = new string[] { "", " ", "UP", "Up", "left", "downward", "up-down", "up_down", "in", "out", "вверх", "up up", "-", "null" };
            for (int i = 0; i < badDirs.Length; i++)
                RxNo ("NBTE-MOVE /a dir=" + (badDirs[i] ?? "@") + " old=1 new=0 result=ok", NbtProbeLog.MoveRx,
                      "чужое `dir=" + Show (badDirs[i]) + "` отвергается");

            for (int i = 0; i < 2; i++) {
                string d = (i == 0) ? "up" : "down";
                RxOk ("NBTE-MOVE /a dir=" + d + " old=0 new=0 result=ok", NbtProbeLog.MoveRx,
                      "каноническое `dir=" + d + "` принимается");
            }

            string[] badResults = new string[] { "", " ", "yes", "no", "OK", "Fail", "applied", "ok ", "cancelled", "partial" };
            for (int i = 0; i < badResults.Length; i++)
                RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=" + (badResults[i] ?? "@"), NbtProbeLog.MoveRx,
                      "чужой `result=" + Show (badResults[i]) + "` отвергается");

            // чужие токены отказа: алфавит — только строчные буквы
            string[] badTokens = new string[] { "", " ", "OutOfRange", "out_of_range", "out of range", "not-reorderable", "err1", "123", "не", "OUTRANGE", "out.range" };
            for (int i = 0; i < badTokens.Length; i++)
                RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=fail error=" + (badTokens[i] ?? "@"), NbtProbeLog.MoveRx,
                      "чужой токен `error=" + Show (badTokens[i]) + "` отвергается (алфавит поля = [a-z]+)")
            ;
            RxNo ("NBTE-MOVE /a dir=up old=1 new=0 result=ok error=", NbtProbeLog.MoveRx, "пустой `error=` отвергается");

            // человекочитаемые тексты отказа НЕ годятся в поле `error=` (для них — NBTE-FAIL)
            string human = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/a", "up", 0, -1, false, NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.OutOfRange, "/a", "up"));
            });
            EqS (human, "NBTE-MOVE /a dir=up old=0 new=-1 result=fail error=out_of_range",
                 "текст с пробелами санитизируется в `out_of_range`…")
            ;
            RxNo (human, NbtProbeLog.MoveRx, "…и MoveRx его отвергает: в лог обязан идти токен из ErrorToken, а текст — в NBTE-FAIL");

            string human2 = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/a", "up", -1, -1, false, NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.NodeNotFound, "/a/b", "up"));
            });
            RxNo (human2, NbtProbeLog.MoveRx, "текст `node not found: <путь>` в `error=` тоже отвергается (двоеточие и слэш вне алфавита)")
            ;

            // числовые поля: только целые, без разделителей и показательной формы
            string[] badNumbers = new string[] { "1,0", "1.0", "+1", " 1", "1 ", "0x1", "e1", "1e0", "1-" };
            for (int i = 0; i < badNumbers.Length; i++)
                RxNo ("NBTE-MOVE /a dir=up old=" + badNumbers[i] + " new=0 result=ok", NbtProbeLog.MoveRx,
                      "чужое числовое значение `old=" + Show (badNumbers[i]) + "` отвергается");
            RxNo ("NBTE-MOVE /a dir=up old=--1 new=0 result=ok", NbtProbeLog.MoveRx, "двойной минус отвергается");
            RxOk ("NBTE-MOVE /a dir=up old=1430 new=1429 result=ok", NbtProbeLog.MoveRx, "большие индексы принимаются (без групповых разделителей)")
            ;

            // пустой `result=`-регистр и порядок полей зафиксирован
            RxNo ("NBTE-MOVE /a result=ok dir=up old=1 new=0", NbtProbeLog.MoveRx, "переставленные поля отвергаются (порядок зафиксирован)")
            ;
        }

        // Строка состояния выбора для сверки кросс-форматов (печататель не трогаем — берёмLiteral).
        private static string goodSelectLine ()
        {
            return "NBTE-SELECT /a action=add node=/b count=1 primary=/b paths=/b";
        }

        private static void SanitizeChecks ()
        {
            Console.WriteLine ("--- 7. санитайз значений NBTE-MOVE (пробел → _, перевод строки → ¶, пусто → -) и NBTE-FAIL вне санитайза ---");

            string spaced = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/sdcard/Download/my dir/level.dat/Data/Player/my Pos/1", "up", 1, 0, true, null);
            });
            EqS (spaced, "NBTE-MOVE /sdcard/Download/my_dir/level.dat/Data/Player/my_Pos/1 dir=up old=1 new=0 result=ok",
                 "пробелы в пути заменены на `_` (тот же санитайз, что у NBTE-SAVE)")
            ;
            RxOk (spaced, NbtProbeLog.MoveRx, "путь с подчёркиваниями разбирается");

            string nl = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/a\nb", "up", 1, 0, true, null);
            });
            EqS (nl, "NBTE-MOVE /a¶b dir=up old=1 new=0 result=ok", "перевод строки → `¶` (одна строка в logcat гарантирована)")
            ;
            RxOk (nl, NbtProbeLog.MoveRx, "строка с `¶` остаётся разборной");

            string tabbed = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/a\tb", "up", 1, 0, true, null);
            });
            EqS (tabbed, "NBTE-MOVE /a_b dir=up old=1 new=0 result=ok", "табуляция тоже `_` (IsWhiteSpace)")
            ;

            string empties = LoggedEmit (delegate () {
                NbtProbeLog.Move (null, null, -1, -1, false, null);
            });
            EqS (empties, "NBTE-MOVE - dir=- old=-1 new=-1 result=fail",
                 "null-путь и null-направление → `-` (печататель не роняется на пустых аргументах)")
            ;
            RxNo (empties, NbtProbeLog.MoveRx, "такое направление вне алфавита → строка НЕразборна (ошибка вызывающей стороны)")
            ;

            string crlf = LoggedEmit (delegate () {
                NbtProbeLog.Move ("/a\r\nb", "up", 1, 0, false, "out\r\nrange");
            });
            EqS (crlf, "NBTE-MOVE /a¶¶b dir=up old=1 new=0 result=fail error=out¶¶range",
                 "CRLF даёт два `¶` — и в путь, и в токен (печататель не фильтрует токен отдельно)")
            ;
            RxNo (crlf, NbtProbeLog.MoveRx, "…поэтому токены обязан давать ErrorToken, а не сырой текст)")
            ;

            // NBTE-FAIL — единственная строка БЕЗ санитайза (диагноз с пробелами остаётся читаемым)
            List<string> both = LoggedAll (delegate () {
                NbtProbeLog.Failure ("nbte-act moveup", NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.NotReorderable, "/level.dat/Data/Difficulty", "up"));
                NbtProbeLog.Move ("/level.dat/Data/Difficulty", "up", -1, -1, false, NbtMoveLogic.ErrorToken (NbtMoveLogic.MoveOp.NotReorderable));
            });
            EqI (both.Count, 2, "диагноз + строка операции = ровно две строки (печататель лога не дублирует строки)")
            ;
            EqS (both[0], "NBTE-FAIL nbte-act moveup error=not reorderable",
                 "NBTE-FAIL печатает человекочитаемый текст БЕЗ санитайза (единственный такой формат — report.md §3)")
            ;
            EqS (both[1], "NBTE-MOVE /level.dat/Data/Difficulty dir=up old=-1 new=-1 result=fail error=notreorderable",
                 "в строке операции — токен; пара «диагноз + итог» читается машиной и человеком одновременно");
            RxOk (both[1], NbtProbeLog.MoveRx, "строка операции разборна");
            RxNo (both[0], NbtProbeLog.MoveRx, "строка диагноза НЕ разбирается MoveRx (это другой формат)")
            ;
        }

        // ============================================================
        //  СЕКЦИЯ 8. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 8. дисциплина исходников: чистота NbtMoveLogic.cs, литерал формата только в NbtProbeLog.cs, ПРОВОДКА S12a-2 в MainActivity присутствует ---");

            string moveText = ReadSource (@"NBTExplorer.Android\NbtMoveLogic.cs");
            string moveCode = StripComments (moveText ?? "");
            string logText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs");
            string logCode = StripComments (logText ?? "");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");
            string hostCode = StripComments (ReadSource (@"NBTExplorer.Android\AndroidFormHost.cs") ?? "");
            string adapterCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtTreeAdapter.cs") ?? "");
            string batchCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtBatchLogic.cs") ?? "");
            string confirmCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtConfirmLogic.cs") ?? "");
            string hexCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtHexModel.cs") ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (moveText != null, "файл NBTExplorer.Android\\NbtMoveLogic.cs существует (новый слой фазы S12a)");
            Check (logText != null && scriptText != null && mainText != null, "сопоставляемые исходники прочитаны");

            // ---- ЧИСТОТА СЛОЯ ----
            Check (!moveCode.Contains ("Android."), "в КОДЕ NbtMoveLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)")
            ;
            Check (!moveCode.Contains ("Java."), "в КОДЕ NbtMoveLogic.cs нет `Java.`");
            Check (!moveCode.Contains ("Log."), "в КОДЕ NbtMoveLogic.cs нет обращений к логгеру (печати нет вовсе)")
            ;
            Check (!moveCode.Contains ("System.IO"), "в КОДЕ NbtMoveLogic.cs нет файлового доступа");
            Check (!moveCode.Contains ("NBTE-"), "в КОДЕ NbtMoveLogic.cs нет литералов logcat-форматов");
            Check (!moveCode.Contains ("Console."), "в КОДЕ NbtMoveLogic.cs нет прямой печати");
            EqI (CountOccurrences (moveCode, "using "), 2, "у слоя ровно два using: System и NBTExplorer.Model")
            ;
            Check (moveCode.Contains ("using NBTExplorer.Model;"), "слой работает только с платформо-независимой моделью");
            Check (moveCode.Contains ("enum MoveOp"), "объявлен `enum MoveOp`");
            foreach (string name in new string[] { "Applied", "NotReorderable", "OutOfRange", "NodeNotFound", "InvalidArgument" })
                Check (moveCode.Contains (name), "в слое есть исход `" + name + "`");
            Check (moveCode.Contains ("TryMove (DataNode node, int offset, out MoveOp op, out int oldIndex, out int newIndex)"),
                   "подпись исполнителя `TryMove (DataNode, int, out MoveOp, out int, out int)` — как в ТЗ");
            Check (moveCode.Contains ("ChangeRelativePosition"), "мутацию выполняет модель (`ChangeRelativePosition`), а не слой");
            Check (moveCode.Contains ("CanReoderNode"), "слой читает легаси-флаг модели под ЕЁ ЖЕ именем с опечаткой (`CanReoderNode`)");
            Check (moveCode.Contains ("CanMoveNodeUp") && moveCode.Contains ("CanMoveNodeDown"),
                   "границы ряда берутся из модели (`CanMoveNodeUp`/`CanMoveNodeDown`), а не вычисляются «своим умом»");
            Check (moveCode.Contains ("MoveNodeUpPred") && moveCode.Contains ("MoveNodeDownPred"),
                   "предикаты-обёртки перенесены под десктопными именами");
            Check (moveCode.Contains ("ReorderNodeCapabilities"), "обёртки отдают `caps` из модели (`ReorderNodeCapabilities`)");
            Check (moveCode.Contains ("GroupCapabilities"), "обёртки работают с `GroupCapabilities` (гейт меню десктопа)")
            ;
            Check (moveCode.Contains ("OrderedTagContainer") && moveCode.Contains ("GetTagIndex"),
                   "индекс снимается через публичный контракт контейнера модели (`OrderedTagContainer.GetTagIndex`)");
            Check (moveCode.Contains ("IMetaTagContainer"), "родитель рассматривается как `IMetaTagContainer` (тот же контракт, что у модели)");
            Check (!moveCode.Contains ("IsModified = ") && !moveCode.Contains ("IsDataModified"),
                   "слой НЕ выставляет флаги изменения сам (это делает модель через `IsParentModified`)");

            // ---- литерат формата живёт только в логгере ----
            EqI (CountOccurrences (moveCode, "NBTE-MOVE"), 0, "в коде NbtMoveLogic.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (mainCode, "NBTE-MOVE"), 0, "в коде MainActivity.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (hostCode, "NBTE-MOVE"), 0, "в коде AndroidFormHost.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (adapterCode, "NBTE-MOVE"), 0, "в коде NbtTreeAdapter.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (batchCode, "NBTE-MOVE"), 0, "в коде NbtBatchLogic.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (confirmCode, "NBTE-MOVE"), 0, "в коде NbtConfirmLogic.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (scriptCode, "NBTE-MOVE"), 0, "в коде NbtEditScript.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (hexCode, "NBTE-MOVE"), 0, "в коде NbtHexModel.cs литерала `NBTE-MOVE` нет");
            EqI (CountOccurrences (logCode, "NBTE-MOVE"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал `NBTE-MOVE` ровно дважды: константа MovePattern + печататель");
            EqI (CountOccurrences (logCode, "NBTE-MOVE \" +"), 1,
                 "печатающий литерал формата РОВНО ОДИН (строка не дублируется в другом месте)")
            ;

            // ---- печататель и регэксп объявлены в логгере ----
            Check (logCode.Contains ("public const string MovePattern"), "MovePattern — публичная константа-эталон");
            Check (logCode.Contains ("public static readonly Regex MoveRx = new Regex (MovePattern"),
                   "MoveRx собран из той же константы (одна точка истины)")
            ;
            Check (logCode.Contains ("public static void Move (string nodePath, string dir, int oldIndex, int newIndex, bool ok, string error)"),
                   "подпись печатателя `Move (nodePath, dir, oldIndex, newIndex, ok, error)` — как в ТЗ");
            Check (logCode.Contains ("result=\" + (ok ? \"ok\" : \"fail\")"), "итог строки — `ok|fail` по булеву исходу");
            Check (logCode.Contains ("if (!string.IsNullOrEmpty (error))"), "`error=` добавляется только при непустом тексте")
            ;
            EqI (CountOccurrences (logCode, "NBTE-DELETE \" +"), 1, "литерал NBTE-DELETE по-прежнему один (прежние форматы не размножены)")
            ;
            EqI (CountOccurrences (logCode, "NBTE-BATCHDEL \" +"), 1, "литерал NBTE-BATCHDEL по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-SELECT \" +"), 2, "печатающих вызовов SELECT по-прежнему два (S8-одиночный и состояние S11b)")
            ;

            // ---- разбор: новые виды в скриптовом слое ----
            Check (scriptCode.Contains ("public static readonly string[] MoveKinds"), "список `MoveKinds` объявлен отдельным списком");
            Check (scriptCode.Contains ("\"moveup\", \"movedown\","), "два новых вида объявлены в MoveKinds")
            ;
            Check (scriptCode.Contains ("public static bool IsMoveKind (string kind)"), "IsMoveKind объявлен");
            Check (scriptCode.Contains ("foreach (string known in MoveKinds)"), "IsMoveKind перебирает именно MoveKinds");
            Check (scriptCode.Contains ("public static int MoveOffsetOf (string kind)"), "разбор отдаёт смещение вида (`MoveOffsetOf`)");
            Check (scriptCode.Contains ("case \"moveup\":") && scriptCode.Contains ("case \"movedown\":"),
                   "разбор знает оба новых вида (иначе они ушли бы в `default` без пути)")
            ;
            Check (scriptCode.Contains ("public static readonly string[] AllKinds"), "полный whitelist AllKinds на месте");
            Check (scriptCode.Contains ("foreach (string known in AllKinds)"), "IsKnownKind проверяет ПОЛНЫЙ список");
            Check (scriptCode.Contains ("\"edit\", \"rename\", \"create\", \"delete\", \"copy\", \"cut\", \"paste\", \"save\","),
                   "базовый перечень KnownKinds (эталон s8probe) не изменён")
            ;
            EqI (CountOccurrences (scriptCode, "\"moveup\""), 4, "вид `moveup` в коде разбора: MoveKinds + AllKinds + case + MoveOffsetOf (дублей нет)")
            ;
            EqI (CountOccurrences (scriptCode, "\"movedown\""), 4, "вид `movedown` — те же четыре места");
            EqI (CountOccurrences (scriptCode, "NbtProbeLog"), 0, "скриптовый слой ничего не печатает")
            ;
            EqI (CountOccurrences (scriptCode, "NBTE-"), 0, "в скриптовом слое нет литералов формата");

            // ---- MainActivity: ПРОВОДКА S12a-2 ОБЯЗАНА БЫТЬ (кнопки, ядро, диспетчер) ----
            Check (mainText != null, "MainActivity.cs прочитан (сверка проводки S12a-2)");
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + MainActivityLines + " (эталонный размер после проводки S14)")
            ;
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + MainActivityBytes + " B (эталон после проводки S14)");
            Check (mainCode.Contains ("case \"moveup\":") && mainCode.Contains ("case \"movedown\":"),
                   "в диспетчере есть оба узловых вида перемещения (разыменование общим `FindByPath`, диагноз `node not found:` корректен)");
            EqI (CountOccurrences (mainCode, "MoveNodeCore ("), 6,
                 "MoveNodeCore: определение + кнопки `DoMoveUp`/`DoMoveDown` + диспетчер + два пункта меню `Move Up`/`Move Down` (S13) — ЕДИНОЕ ядро для всех входов");
            EqI (CountOccurrences (mainCode, "DoMoveUp ("), 2, "DoMoveUp: определение + единственный обработчик кнопки");
            EqI (CountOccurrences (mainCode, "DoMoveDown ("), 2, "DoMoveDown: определение + единственный обработчик кнопки");
            Check (mainCode.Contains ("NbtEditScript.MoveOffsetOf (action.Kind)"),
                   "направление берётся из вида разбора (`MoveOffsetOf`), а не пересчитывается в активности");
            Check (mainCode.Contains ("NbtMoveLogic.TryMove ("),
                   "мутацию выполняет ЧИСТЫЙ слой (`NbtMoveLogic.TryMove`), а не произвольный код активности");
            Check (mainCode.Contains ("NbtProbeLog.Move ("),
                   "печать идёт ЭТАЛОННЫМ печатателем (литерал `NBTE-MOVE` в MainActivity по-прежнему 0)");
            Check (mainCode.Contains ("NbtMoveLogic.MoveNodeUpPred") && mainCode.Contains ("NbtMoveLogic.MoveNodeDownPred"),
                   "активность кнопок считается предикатами-обёртками слоя, а не чтением свойств модели напрямую");
            Check (mainCode.Contains ("NbtMoveLogic.OffsetUp") && mainCode.Contains ("NbtMoveLogic.OffsetDown"),
                   "кнопки несут канон смещений слоя (`OffsetUp`/`OffsetDown`)");
            Check (mainCode.Contains ("Resource.String.act_move_up") && mainCode.Contains ("Resource.String.act_move_down"),
                   "подписи кнопок — из ресурсов strings.xml (контракт смока `text=`)");
            EqI (CountOccurrences (mainCode, "_moveUpAction = MakeAction ("), 1, "кнопка `Move up` создаётся РОВНО одним местом");
            EqI (CountOccurrences (mainCode, "_moveDownAction = MakeAction ("), 1, "кнопка `Move down` создаётся РОВНО одним местом");
            Check (mainCode.Contains ("_moveUpAction.Enabled = enabled") && mainCode.Contains ("_moveDownAction.Enabled = enabled"),
                   "новые кнопки входят в `SetActionsEnabled` (гасятся на время рабочего потока `BeginBusy`)");
            Check (mainCode.Contains ("_moveUpAction.Enabled = state.CanMoveUp") && mainCode.Contains ("_moveDownAction.Enabled = state.CanMoveDown"),
                   "активность выставляется из `ActionState.CanMoveUp`/`CanMoveDown` (посчитаны рабочим потоком)");
            Check (mainCode.Contains ("_selection.TryReplacePath ("),
                   "после успеха коррекция пути выбора идёт методом `TryReplacePath` (иначе набор хранил бы висячий путь)")
            ;
            EqI (CountOccurrences (mainCode, "NbtProbeLog.SelectionState ("), 1,
                 "коррекция пути НЕ печатает строку состояния выбора: вызов печатателя по-прежнему один (правило «одна строка на изменение»)")
            ;
            EqI (CountOccurrences (hostCode, "NbtMoveLogic"), 0, "хост форм не затронут фазой");
            EqI (CountOccurrences (confirmCode, "NbtMoveLogic"), 0, "слой S11a не затронут");
            EqI (CountOccurrences (batchCode, "NbtMoveLogic"), 0,
                 "слой S11b сам перемещением не занят: `TryReplacePath` оперирует только строками путей")
            ;

            // ---- csproj не тронут: новые .cs подхватываются glob'ом ----
            Check (csproj != null && csproj.Length > 0, "NBTExplorer.Android.csproj прочитан");
            Check (!csproj.Contains ("<Compile Include"), "в csproj Android-слоя НЕТ точечных Compile Include (новый файл подхвачен glob'ом)")
            ;
            Check (!csproj.Contains ("<PackageReference"),
                   "в csproj нет ни одного PackageReference (слово в комментарии-запрете не считается — report.md §3)");
            Check (csproj.Contains ("ProjectReference"), "ProjectReference на NBTModel сохранён");

            // ---- модель не правилась (текстовая сверка швов) ----
            string tagNode = ReadSource (@"NBTModel\Data\Nodes\TagDataNode.cs");
            Check (tagNode != null, "TagDataNode.cs прочитан для сверки (модель только читается)")
            ;
            Check (tagNode != null && tagNode.Contains ("public override bool ChangeRelativePosition (int offset)"),
                   "шов модели `ChangeRelativePosition` объявлен как был");
            Check (tagNode != null && tagNode.Contains ("if (CanReoderNode && TagParent != null) {"),
                   "гейт модели с легаси-опечаткой `CanReoderNode` не «починен»");
            Check (tagNode != null && tagNode.Contains ("IsParentModified = true;"),
                   "модель по-прежнему помечает `IsParentModified` (не `IsModified`)")
            ;
            Check (tagNode != null && tagNode.Contains ("TagParent.OrderedTagContainer.TagCount"),
                   "граница модели — `OrderedTagContainer.TagCount` (та же, что предпроверяет слой)");
        }

        // ============================================================
        //  СЕКЦИЯ 8a. коррекция путей набора выбора (фаза S12a-2, п.2)
        // ============================================================

        private static void SelectionPathFixChecks ()
        {
            Console.WriteLine ("--- 8a. NbtSelection.TryReplacePath: замена пути, Primary, Version, отказы + сценарий `Pos/1 вверх → набор хранит Pos/0` ---");

            // ---- юнит-слой: чистый набор, без модели ----
            NbtBatchLogic.NbtSelection sel = new NbtBatchLogic.NbtSelection ();

            Check (!sel.TryReplacePath (null, "/x"), "null старый путь → отказ без исключения");
            Check (!sel.TryReplacePath ("/x", null), "null новый путь → отказ без исключения");
            Check (!sel.TryReplacePath ("", "/x"), "пустой старый путь → отказ");
            Check (!sel.TryReplacePath ("/x", ""), "пустой новый путь → отказ");

            long v0 = sel.Version;

            sel.Add ("/level.dat/Data/Player/Pos/1");
            sel.Add ("/level.dat/Data/Player/Pos/2");   // первичный — последний добавленный
            long v1 = sel.Version;

            Check (!sel.TryReplacePath ("/level.dat/Data/Player/Pos/0", "/level.dat/Data/Player/Pos/9"),
                   "отсутствие старого пути в наборе → отказ (не «успех с пустой работой»)");
            EqL (sel.Version, v1, "отказ замены НЕ поднимает Version");

            Check (sel.TryReplacePath ("/level.dat/Data/Player/Pos/1", "/level.dat/Data/Player/Pos/0"),
                   "замена Pos/1 → Pos/0 успешна");
            EqL (sel.Version, v1 + 1, "успешная замена поднимает Version на 1 (набор изменился)");
            Check (sel.Contains ("/level.dat/Data/Player/Pos/0"), "новый путь в наборе");
            Check (!sel.Contains ("/level.dat/Data/Player/Pos/1"), "старый путь из набора исчез");
            EqS (sel.Paths ()[0], "/level.dat/Data/Player/Pos/0", "запись встала на ЖИВОЮ позицию (порядок добавления сохранён)");
            EqI (sel.Count, 2, "размер набора замена не меняет");
            EqS (sel.Primary, "/level.dat/Data/Player/Pos/2", "чужой Primary замена не трогает");

            Check (sel.TryReplacePath ("/level.dat/Data/Player/Pos/2", "/level.dat/Data/Player/Pos/3"),
                   "замена первичного пути успешна");
            EqS (sel.Primary, "/level.dat/Data/Player/Pos/3", "первичный путь обновился вместе с записью");

            Check (!sel.TryReplacePath ("/level.dat/Data/Player/Pos/3", "/level.dat/Data/Player/Pos/3"),
                   "old == new: замены нет (перемещение вне TAG_List путь не меняет) → false");
            long v2 = sel.Version;
            Check (!sel.TryReplacePath ("/level.dat/Data/Player/Pos/0", "/level.dat/Data/Player/Pos/3"),
                   "новый путь УЖЕ в наборе → отказ (дубликантов набор хранить не может)")
            ;
            EqL (sel.Version, v2, "отказ (дубль/old==new) Version не двигает");
            EqI (sel.Count, 2, "отказ состава не касался");

            // ---- сценарий на НАСТОЯЩЕЙ копии level.dat: ровно та последовательность, что делает
            //      `MainActivity.MoveNodeCore` (пре-снимок пути → TryMove → TryReplacePath) ----
            string levelPath = TempCopy (LevelRel, "selfix");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            Check (doc != null, "копия level.dat открыта для сценария коррекции");

            DataNode pos = Walk (doc, "Data", "Player", "Pos");
            DataNode pos1 = (pos != null) ? Child (pos, "1") : null;
            DataNode pos2 = (pos != null) ? Child (pos, "2") : null;
            Check (pos1 != null && pos2 != null, "`Pos/1` и `Pos/2` разыменованы");

            string path1 = pos1.NodePath;
            string path2 = pos2.NodePath;
            EqS (path1, "/level.dat/Data/Player/Pos/1", "пре-снимок: путь `Pos/1`");
            EqS (path2, "/level.dat/Data/Player/Pos/2", "пре-снимок: путь `Pos/2`");

            NbtBatchLogic.NbtSelection live = new NbtBatchLogic.NbtSelection ();
            live.Add (path1);
            live.Add (path2);
            Check (live.TrySetPrimary (path1) == NbtBatchLogic.NbtSelection.SelectionOp.Applied,
                   "первичным сделан перемещаемый узел (`Pos/1`)")
            ;
            long vLive = live.Version;

            NbtMoveLogic.MoveOp op;
            int oldIndex;
            int newIndex;
            bool ok = NbtMoveLogic.TryMove (pos1, NbtMoveLogic.OffsetUp, out op, out oldIndex, out newIndex);
            Check (ok, "сценарий: `Pos/1` перемещён вверх (Applied)");
            EqS (pos1.NodePath, "/level.dat/Data/Player/Pos/0",
                 "путь перемещённого узла изменился ТОЛЬКО последним сегментом: Pos/1 → Pos/0")
            ;

            Check (live.TryReplacePath (path1, pos1.NodePath),
                   "коррекция пути вызвана ровно как в `MoveNodeCore` (пре-снимок → новый NodePath)")
            ;
            EqL (live.Version, vLive + 1, "коррекция подняла Version ровно на 1");
            EqS (live.Primary, "/level.dat/Data/Player/Pos/0", "Primary переведён на новый путь того же узла");
            Check (live.Contains ("/level.dat/Data/Player/Pos/0") && !live.Contains ("/level.dat/Data/Player/Pos/1"),
                   "набор хранит Pos/0, а НЕ висячий Pos/1 — иначе запись описывала бы ДРУГОЙ узел (тот, что сдвинулся на индекс 1)")
            ;

            // разрешение путей набора назад в модель — ссылочная идентичность ожидаемым узлам
            string errA;
            string errB;
            DataNode r0 = NbtEditScript.FindByPath (doc, live.Paths ()[0], out errA);
            DataNode r1 = NbtEditScript.FindByPath (doc, live.Paths ()[1], out errB);
            Check (r0 == pos1, "строка Pos/0 из набора разыменовывается в ТОТ ЖЕ узел (ссылка), который двигали");
            Check (r1 == pos2, "вторая запись Pos/2 не затронута и ведёт себя как прежде");

            // тихий отказ: коррекция для НЕвыбранного узла ничего не ломает
            Check (!live.TryReplacePath ("/level.dat/Data/Player/Pos/1", "/level.dat/Data/Player/Pos/0"),
                   "висячего Pos/1 в наборе больше нет: повторная коррекция — тихий отказ без побочных эффектов")
            ;
        }

        // ============================================================
        //  СЕКЦИЯ 8b. ресурсы (strings.xml) и политика «один выбран — можно, группа — нельзя»
        // ============================================================

        private static void ResourceAndGateChecks ()
        {
            Console.WriteLine ("--- 8b. strings.xml: две новые подписи без коллизий text= + гейт кнопок (текстовая дисциплина и предикаты слоя на копии level.dat) ---");

            string stringsText = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            Check (stringsText != null, "strings.xml прочитан");

            // ---- эталон записи и новые ключи ----
            EqI (CountOccurrences (stringsText, "<string"), 67,
                 "в strings.xml ровно 67 записей: 61 прежняя + 2 подписи перемещения S12a-2 + 1 кнопка `Clear list` S12b-2 + 1 кнопка `Menu` S13 + 1 кнопка `Undo` S15 + 1 кнопка `JSON` S16")
            ;
            EqI (CountOccurrences (stringsText, "name=\"act_move_up\""), 1, "ключ `act_move_up` объявлен РОВНО один раз");
            EqI (CountOccurrences (stringsText, "name=\"act_move_down\""), 1, "ключ `act_move_down` объявлен РОВНО один раз");

            // ---- разбор пар name → value (тот же приём, что у s10probe) ----
            List<string> names = new List<string> ();
            List<string> values = new List<string> ();

            foreach (Match m in Regex.Matches (stringsText ?? "", "<string\\s+name=\"([^\"]+)\">([^<]*)</string>")) {
                names.Add (m.Groups[1].Value);
                values.Add (m.Groups[2].Value);
            }

            int iUp = names.IndexOf ("act_move_up");
            int iDown = names.IndexOf ("act_move_down");
            Check (iUp >= 0 && iDown >= 0, "обе новые подписи разобраны из ресурсов");

            if (iUp >= 0)
                EqS (values[iUp], "Move up", "`act_move_up` = ровно `Move up` (контракт смока `text=`)")
            ;
            if (iDown >= 0)
                EqS (values[iDown], "Move down", "`act_move_down` = ровно `Move down` (контракт смока `text=`)")
            ;

            // ---- коллизии ПОЛНЫХ значений text= в `uiautomator dump` ----
            // смоук ищет виджет по полному атрибуту `text=`, поэтому опасна не подстрока, а ровно
            // равное значение. В дампе навигационного ряда живут литеральные `Up`/`Files`/`Tree`/
            // `Storage access` (MainActivity.cs, не ресурсы) и `up`/`down` hex-клавиатуры S10b.
            EqI (CountOccurrences (stringsText, ">Move up<"), 1, "значение `Move up` встречается ровно один раз (дублей нет)");
            EqI (CountOccurrences (stringsText, ">Move down<"), 1, "значение `Move down` встречается ровно один раз (дублей нет)");

            int clash = 0;

            for (int i = 0; i < values.Count; i++) {
                if (i == iUp || i == iDown)
                    continue;

                if (values[i] == "Move up" || values[i] == "Move down")
                    clash++;
            }

            EqI (clash, 0, "ни одна прежняя подпись не совпадает с новыми значениями полностью");
            Check (!values.Contains ("Up") && !values.Contains ("Down"),
                   "навигационные `Up`/`Down` в ресурсах отсутствуют (литералы кода, см. `_upButton.Text`) — коллизия с `Move up` в дампе исключена")
            ;
            Check (values.Contains ("up") && values.Contains ("down"),
                   "подписи hex-клавиатуры `up`/`down` на месте и ОТЛИЧАЮТСЯ от `Move up`/`Move down` (полное значение `text=` разное)")
            ;
            Check (ReadSource (@"NBTExplorer.Android\MainActivity.cs").Contains ("_upButton.Text = \"Up\""),
                   "навигационная кнопка `Up` — прежний литерал кода, в проводку S12a-2 не вовлечена");

            // ---- текстовая дисциплина гейта: групповой запрет живит в расчёте активности ----
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");

            int startCapture = mainCode.IndexOf ("private static ActionState CaptureActionState", StringComparison.Ordinal);
            int endCapture = (startCapture >= 0) ? mainCode.IndexOf ("private static bool GroupDeleteAllowed", StringComparison.Ordinal) : -1;
            Check (startCapture >= 0 && endCapture > startCapture, "тело CaptureActionState найдено для сверки гейта");

            if (startCapture >= 0 && endCapture > startCapture) {
                string body = mainCode.Substring (startCapture, endCapture - startCapture);

                Check (body.Contains ("NbtMoveLogic.MoveNodeUpPred") && body.Contains ("NbtMoveLogic.MoveNodeDownPred"),
                       "одиночный гейт кнопок считается ПРЕДИКАТАМИ СЛОЯ в CaptureActionState (рабочий поток)")
                ;
                Check (body.Contains ("GroupMoveBlocked ("),
                       "групповой запрет применён ДО предикатов в том же расчёте активности");
                Check (body.Contains ("state.CanMoveUp") && body.Contains ("state.CanMoveDown"),
                       "поля активности заполняются именно здесь");
            }

            int startGate = mainCode.IndexOf ("private static bool GroupMoveBlocked", StringComparison.Ordinal);
            Check (startGate >= 0, "GroupMoveBlocked объявлен");

            if (startGate >= 0) {
                int endGate = mainCode.IndexOf ("private void ApplyActionState", StringComparison.Ordinal);

                Check (endGate > startGate, "тело GroupMoveBlocked отделено от следующего метода");
                string gate = mainCode.Substring (startGate, endGate - startGate);
                Check (gate.Contains ("paths.Count > 1"),
                       "групповой запрет ровно десктопный: отказ только при числе узлов > 1 (`NodeTreeController.cs:1090-1091`)")
                ;
            }

            // ---- предикаты слоя на РЕАЛЬНОЙ копии level.dat: «один — можно / нельзя», группа — закрыта ----
            string levelPath = TempCopy (LevelRel, "gate");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            Check (doc != null, "копия level.dat открыта для проверок гейта");

            DataNode pos = Walk (doc, "Data", "Player", "Pos");
            DataNode pos0 = (pos != null) ? Child (pos, "0") : null;
            DataNode pos1 = (pos != null) ? Child (pos, "1") : null;
            DataNode pos2 = (pos != null) ? Child (pos, "2") : null;
            DataNode difficulty = Child (Child (doc, "Data"), "Difficulty");

            GroupCapabilities capsA;
            GroupCapabilities capsB;

            Check (NbtMoveLogic.MoveNodeUpPred (pos1, out capsA) && NbtMoveLogic.MoveNodeDownPred (pos1, out capsB),
                   "один выбранный `Pos/1`: двигается и вверх, и вниз — кнопки активны по предикатам слоя")
            ;
            Check (NbtMoveLogic.MoveNodeUpPred (pos0, out capsA) == false && NbtMoveLogic.MoveNodeDownPred (pos0, out capsB),
                   "один выбранный `Pos/0`: вверх нельзя (граница), вниз можно — предикаты различают положение");
            Check (NbtMoveLogic.MoveNodeDownPred (pos2, out capsA) == false && NbtMoveLogic.MoveNodeUpPred (pos2, out capsB),
                   "один выбранный `Pos/2` (последний): вниз нельзя (граница), вверх можно");
            Check (!NbtMoveLogic.MoveNodeUpPred (difficulty, out capsA) && !NbtMoveLogic.MoveNodeDownPred (difficulty, out capsB),
                   "compound-ребёнок (`Difficulty`): обе кнопки погашены (нет флага Reorder)")
            ;

            // групповой гейт ДЕСКТОПНОЙ ФОРМУЛОЙ: узлы двигаются поодиночке, но `caps` у обоих —
            // `Single` (0x0), пересечение даёт `Single`, и `SufficientCapabilities` при паре ОТКАЗЫВАЕТ.
            // Значит «один выбран — можно, группа — нельзя» следует из перенесённых швов, а не из
            // произвольной проверки в активности.
            List<DataNode> pair = new List<DataNode> { pos1, pos2 };

            bool p1 = NbtMoveLogic.MoveNodeUpPred (pos1, out capsA);
            bool p2 = NbtMoveLogic.MoveNodeUpPred (pos2, out capsB);
            Check (p1 && p2, "пара `Pos/1`+`Pos/2`: каждый узел по отдельности двигается вверх");
            Check (capsA == GroupCapabilities.Single && capsB == GroupCapabilities.Single,
                   "у обоих узлов `caps` = `GroupCapabilities.Single` (`ReorderNodeCapabilities`)")
            ;
            GroupCapabilities inter = capsA & capsB;
            Check (inter == GroupCapabilities.Single,
                   "пересечение `caps &=` (десктоп :1081) остаётся `Single` (0x0) — группового флага перемещения нет")
            ;
            Check (!NbtBatchLogic.SufficientCapabilities (pair, inter),
                   "`SufficientCapabilities` (:1149-1165) для пары отказывает — групповой гейт закрыт, кнопки на группе погашены")
            ;
            Check (NbtBatchLogic.CommonContainer (pair) && NbtBatchLogic.CommonType (pair),
                   "отказ НЕ из-за разных контейнеров/типов: узлы из одного списка и одного типа — закрывает именно отсутствие групповых флагов")
            ;
        }

        // ============================================================
        //  СЕКЦИЯ 9. артефакты модели
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 9. эталонные sha256 NBTModel.dll (модель не менялась) ---");

            string relPath = RepoPath (ModelReleaseRel);
            string dbgPath = RepoPath (ModelDebugRel);

            EqS (Sha256 (relPath), ModelReleaseSha, "NBTModel.dll (net8.0, Release) совпал с эталоном report.md §5");
            EqL (SizeOf (relPath), ModelReleaseSize, "NBTModel.dll Release: размер 61 440 B");
            EqS (Sha256 (dbgPath), ModelDebugSha, "NBTModel.dll (net8.0, Debug) совпал с эталоном report.md §5");
            EqL (SizeOf (dbgPath), ModelDebugSize, "NBTModel.dll Debug: размер 70 144 B");

            string modelCsproj = ReadSource (@"NBTModel\NBTModel.csproj");
            Check (modelCsproj != null && modelCsproj.Contains ("net8.0;net8.0-android"),
                   "NBTModel.csproj не тронут: тот же двухflavor'ный TFM");
        }

        // ============================================================
        //  СЕКЦИЯ 10. неизменность исходных фикстур
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                    long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 10. побайтовая неизменность исходных фикстур после прогона ---");

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s12work)")
            ;
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((Path.Combine (_workDir) ?? "").Contains (Path.Combine (".tmp", "s12work")),
                   "временный каталог прогона лежит в .tmp\\s12work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s12work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s12probe: перемещение тегов (чистый слой NbtMoveLogic + формат NBTE-MOVE + разбор moveup:/movedown:)");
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

            MatrixChecks ();
            TryMoveChecks ();
            ModelBehaviorChecks ();
            ScriptParseChecks ();
            FormatChecks ();
            StrictFormatChecks ();
            SanitizeChecks ();
            SourceDisciplineChecks ();
            SelectionPathFixChecks ();
            ResourceAndGateChecks ();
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
