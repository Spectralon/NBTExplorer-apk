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

namespace S12BProbe
{
    // Headless-проверка фазы S12b-1 (ОЧИСТКА тега-списка `TAG_List`): ЧИСТЫЙ слой
    // `NBTExplorer.Android\NbtClearLogic.cs` + формат `NBTE-CLEAR` + разбор `nbte-act
    // clearlist:<путь>` + дисциплина исходников. ПРОВОДКА В UI (кнопка, `ActionState`-гейт, ядро
    // `ClearListCore`, extra) — подфаза S12b-2 ВЫПОЛНЕНА, поэтому `MainActivity.cs` и `strings.xml`
    // здесь сверяются как ПРАВЛЕННЫЕ (их эталонные размеры зафиксированы «после проводки»).
    //
    // ЭТАЛОН ПОВЕДЕНИЯ — ТОЛЬКО модель (десктоп такой операции не имеет вовсе: в
    // `NBTExplorer\Controllers\NodeTreeController.cs` нет ни одного вызова модели `Clear ()`, а есть
    // только чистка WinForms-`TreeNode` — :218, :555, :586, :685, :699, :721). Модель не правится ни
    // строкой: это доказывают эталонные sha256 `NBTModel.dll` (секция 8) и текстовая сверка
    // `TagListDataNode.cs`/`TagDataNode.cs` (секция 7).
    //
    // Измеренные факты модели, которые проверяются ниже (числа сняты этим же прогоном, а не
    // переписаны из spec):
    //   • `TagDataNode.cs:48-49` — `public virtual void Clear () { }` (ПУСТОЙ no-op, объявлен внутри
    //     `TagDataNode.Container`), единственный override — `TagListDataNode.cs:107-116`;
    //   • `IsOrderedContainer == true` во всей модели тоже только у `TagListDataNode` (:87-90);
    //   • очистка помечает `IsDataModified` на САМОМ узле списка (`DataNode.cs:78-91`), а ход фазы
    //     S12a помечает родителя (`TagDataNode.cs:297-317` `IsParentModified`);
    //   • пустой список — ранний возврат модели (:109-110) БЕЗ флага;
    //   • список НЕ открепляется (путь узла после очистки прежний), открепляются только его дети
    //     (`DataNodeCollection.cs:91-98` обнуляет `Parent` у детей) — в отличие от `DeleteNode`, где
    //     `NodePath` детей `TAG_List` строится по индексу (`TagDataNode.cs:217-229`) и сдвигается.
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s12bwork\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 9).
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

        // ---- эталоны исходников ПОСЛЕ правок подфазы S12b-1 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку). `NbtProbeLog.cs` правился
        //      фазами S13/S14/S15/S16/S17 (форматы `NBTE-MENU`/`NBTE-STATE`/`NBTE-UNDO`/`NBTE-JSON`
        //      + алфавит `items=` +selectchildren+selectall) — эталон переснят ПОСЛЕ правки S17 ----
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;
        private const int ClearLines = 397;
        private const long ClearBytes = 26594L;

        // ---- языковая дисциплина комментариев слоя (значения ИЗМЕРЕНЫ этим прогоном; полнострачные
        //      комментарии слоя, то есть строки, где до `//` нет кода). Без кириллицы заведомо только
        //      разделители `// ====`, пустые `//` и строки-цитаты с идентификаторами/путями модели ----
        private const int ClearCommentLines = 189;
        private const int ClearCommentCyrillic = 145;
        private const int ClearCommentLatin = 44;
        private const int ClearCommentDecor = 35;   // пустые `//` и разделители `// =====`
        private const int ClearCommentQuote = 9;    // цитаты кода модели и идентификаторы

        // ---- эталоны MainActivity.cs и strings.xml ПОСЛЕ проводки S20 (браузер: поле ввода имени
        //      с подсказками + кнопка Refresh; проводки S12b-2…S19 сохранены; значения ИЗМЕРЕНЫ;
        //      strings.xml S20: +1 запись `act_refresh`) ----
        private const int MainActivityLines = 7238;
        private const long MainActivityBytes = 459346L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;

        // ---- модель: эталоны текстовых размеров (не правятся) ----
        private const int TagListDataNodeLines = 135;
        private const int TagDataNodeLines = 465;
        private const int DataNodeLines = 412;

        // число .cs в каталоге Android-проекта (NbtClearLogic.cs фазы S12b + NbtTreeMenuLogic.cs
        // фазы S13 + NbtTreeStateLogic.cs фазы S14 + NbtUndoLogic.cs фазы S15 + NbtJsonLogic.cs
        // фазы S16)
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

        private static void EqOp (NbtClearLogic.ClearOp actual, NbtClearLogic.ClearOp expected, string what)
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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s12probe).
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
        // тот же приём, что у s11bprobe/s12probe.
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

        // Сигнатура списка ПО САМОМУ тегу (`TagNodeList`): тип элементов и их перечень. Именно это
        // уходит в файл, поэтому по нему сверяется запись и перечитывание. Инвариантно к культуре.
        private static string ListSig (DataNode node)
        {
            TagListDataNode list = node as TagListDataNode;
            if (list == null)
                return "<не TAG_List>";

            StringBuilder sb = new StringBuilder ();
            sb.Append ("vt=");
            sb.Append (list.Tag.ValueType.ToString ());
            sb.Append (" n=");
            sb.Append (Num (list.Tag.Count));
            sb.Append (" [");

            foreach (TagNode t in list.Tag) {
                if (sb.Length > 0 && sb[sb.Length - 1] != '[')
                    sb.Append (',');

                sb.Append (TagSig (t));
            }

            sb.Append (']');

            return sb.ToString ();
        }

        private static string TagSig (TagNode t)
        {
            if (t == null)
                return "-";

            // Только ТИП (и структура compoundа): числовых значений в сигнатуре нет намеренно —
            // они зависимы от культуры и округления, а проверяется здесь именно СОСТАВ списка.
            switch (t.GetTagType ()) {
                case TagType.TAG_BYTE:
                    return "B";
                case TagType.TAG_SHORT:
                    return "S";
                case TagType.TAG_INT:
                    return "I";
                case TagType.TAG_LONG:
                    return "L";
                case TagType.TAG_FLOAT:
                    return "F";
                case TagType.TAG_DOUBLE:
                    return "D";
                case TagType.TAG_STRING:
                    return "T";
                case TagType.TAG_BYTE_ARRAY:
                    return "ba(" + Num (t.ToTagByteArray ().Data.Length) + ")";
                case TagType.TAG_INT_ARRAY:
                    return "ia(" + Num (t.ToTagIntArray ().Data.Length) + ")";
                case TagType.TAG_LIST:
                    return "list(" + Num (((TagNodeList)t).Count) + ")";
                case TagType.TAG_COMPOUND:
                    return "C:" + Num (t.ToTagCompound ().Keys.Count);
                default:
                    return t.GetTagType ().ToString ();
            }
        }

        // Полный обход раскрытого поддерева: число узлов и перечень очищаемых узлов (`NodePath=TagCount`).
        private static void CountTree (DataNode node, ref int nodes, ref int clearable, StringBuilder paths)
        {
            nodes++;
            node.Expand ();

            if (NbtClearLogic.IsClearable (node)) {
                clearable++;

                if (paths.Length > 0)
                    paths.Append (';');

                paths.Append (node.NodePath + "=" + Num (((IMetaTagContainer)node).TagCount));
            }

            foreach (DataNode c in node.Nodes)
                CountTree (c, ref nodes, ref clearable, paths);
        }

        // Признак «узел — контейнер тегов модели» снаружи (`IMetaTagContainer`).
        private static bool IsTagContainer (DataNode node)
        {
            return node is IMetaTagContainer;
        }

        // Чанок фикстуры `r.0.0.mca` с именем `0.3` (имена чанков модель даёт через точку).
        private static DataNode Chunk (DataNode regRoot, string name)
        {
            if (regRoot == null)
                return null;

            regRoot.Expand ();

            foreach (DataNode c in regRoot.Nodes) {
                if (c.NodePathName == name)
                    return c;
            }

            return null;
        }

        // ============================================================
        //  СЕКЦИЯ 1. матрица IsClearable / TagCountOf на настоящих узлах
        // ============================================================

        private sealed class MatrixRow
        {
            public string Label;
            public DataNode Node;
            public bool Clearable;     // ожидаемый NbtClearLogic.IsClearable
            public int Count;          // ожидаемый NbtClearLogic.TagCountOf (-1 — «считать нечего»)
            public bool Container;     // ожидаемый признак «узел — IMetaTagContainer»

            public MatrixRow (string label, DataNode node, bool clearable, int count, bool container)
            {
                Label = label;
                Node = node;
                Clearable = clearable;
                Count = count;
                Container = container;
            }
        }

        private static void MatrixChecks ()
        {
            Console.WriteLine ("--- 1. матрица IsClearable / TagCountOf / TryGetTagCount на копиях level.dat и r.0.0.mca ---");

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

                DataNode rulesProbe = Child (doc, "Data");
                rulesProbe = Child (rulesProbe, "GameRules");
                if (rulesProbe != null)
                    rulesProbe.Expand ();
                EqI (rulesProbe != null ? rulesProbe.Nodes.Count : -1, 15,
                     "фикстура: `Data/GameRules` = 15 тегов (эталон report.md §4)");

                // Корень сверяется ПОСЛЕ Expand: `NbtFileDataNode.TagCount` (=243-246) читает
                // `_container.TagCount`, а контейнер наполняется только при раскрытии.
                rows.Add (new MatrixRow ("/level.dat (корень файла)", doc, false, 1, true));
                rows.Add (new MatrixRow ("Data (compound)", Child (doc, "Data"), false, 36, true));
                rows.Add (new MatrixRow ("Data/Difficulty (TAG_Byte, ЛИСТ)", Child (Child (doc, "Data"), "Difficulty"), false, -1, false));
                rows.Add (new MatrixRow ("Data/GameType (TAG_Int, ЛИСТ)", Child (Child (doc, "Data"), "GameType"), false, -1, false));
                rows.Add (new MatrixRow ("Data/GameRules (compound)", Child (Child (doc, "Data"), "GameRules"), false, 15, true));
                rows.Add (new MatrixRow ("Data/GameRules/doDaylightCycle (TAG_String)",
                                         Walk (doc, "Data", "GameRules", "doDaylightCycle"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player (compound)", Walk (doc, "Data", "Player"), false, 35, true));
                rows.Add (new MatrixRow ("Data/Player/abilities (compound)", Walk (doc, "Data", "Player", "abilities"), false, 7, true));
                rows.Add (new MatrixRow ("Data/Player/Pos (TAG_List двойных, 3)", Walk (doc, "Data", "Player", "Pos"), true, 3, true));
                rows.Add (new MatrixRow ("Data/Player/Pos/0 (TAG_Double внутри списка)", Walk (doc, "Data", "Player", "Pos", "0"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player/Pos/2 (TAG_Double внутри списка)", Walk (doc, "Data", "Player", "Pos", "2"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player/Rotation (TAG_List двойных, 2)", Walk (doc, "Data", "Player", "Rotation"), true, 2, true));
                rows.Add (new MatrixRow ("Data/Player/Rotation/1 (TAG_Float внутри списка)", Walk (doc, "Data", "Player", "Rotation", "1"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player/Motion (TAG_List двойных, 3)", Walk (doc, "Data", "Player", "Motion"), true, 3, true));
                rows.Add (new MatrixRow ("Data/Player/Motion/1 (TAG_Double внутри списка)", Walk (doc, "Data", "Player", "Motion", "1"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player/Attributes (TAG_List compoundов, 4)", Walk (doc, "Data", "Player", "Attributes"), true, 4, true));
                rows.Add (new MatrixRow ("Data/Player/Attributes/0 (compound ВНУТРИ списка)", Walk (doc, "Data", "Player", "Attributes", "0"), false, 2, true));
                rows.Add (new MatrixRow ("Data/Player/Attributes/0/Base (TAG_Double)",
                                         Walk (doc, "Data", "Player", "Attributes", "0", "Base"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player/Attributes/0/Name (TAG_String)",
                                         Walk (doc, "Data", "Player", "Attributes", "0", "Name"), false, -1, false));
                rows.Add (new MatrixRow ("Data/Player/Inventory (ПУСТОЙ TAG_List)", Walk (doc, "Data", "Player", "Inventory"), true, 0, true));
                rows.Add (new MatrixRow ("Data/Player/EnderItems (ПУСТОЙ TAG_List)", Walk (doc, "Data", "Player", "EnderItems"), true, 0, true));
                rows.Add (new MatrixRow ("Data/Version (НЕТ в этой фикстуре)", Walk (doc, "Data", "Version"), false, -1, false));
            }

            if (reg != null) {
                reg.Expand ();
                EqI (reg.Nodes.Count, 35, "фикстура r.0.0.mca: 35 чанков (эталон report.md §4)");

                DataNode chunk = null;
                foreach (DataNode c in reg.Nodes) {
                    if (c.NodePathName == "0.3") {
                        chunk = c;
                        break;
                    }
                }
                Check (chunk != null, "чанок `0.3` найден (в фикстуре имена чанков через точку): "
                       + Show (chunk != null ? chunk.NodePath : null));

                rows.Add (new MatrixRow ("r.0.0.mca (корень region)", reg, false, -1, false));
                rows.Add (new MatrixRow ("чанок 0.3 (RegionChunkDataNode)", chunk, false, 1, true));
                rows.Add (new MatrixRow ("чанок/Level (compound)", Child (chunk, "Level"), false, 12, true));
                rows.Add (new MatrixRow ("чанок/Level/V (TAG_Byte, ЛИСТ модели)", Child (Child (chunk, "Level"), "V"), false, -1, false));
                rows.Add (new MatrixRow ("чанок/Level/Biomes (TAG_Byte_Array = ЛИСТ модели)",
                                         Child (Child (chunk, "Level"), "Biomes"), false, -1, false));
                rows.Add (new MatrixRow ("чанок/Level/Sections (TAG_List compoundов, 5)",
                                         Walk (chunk, "Level", "Sections"), true, 5, true));
                rows.Add (new MatrixRow ("чанок/Level/Sections/0 (compound ВНУТРИ списка)",
                                         Walk (chunk, "Level", "Sections", "0"), false, 5, true));
                rows.Add (new MatrixRow ("чанок/Level/Sections/2 (compound ВНУТРИ списка)",
                                         Walk (chunk, "Level", "Sections", "2"), false, 5, true));
                rows.Add (new MatrixRow ("чанок/Level/Sections/2/Y (TAG_Byte)",
                                         Walk (chunk, "Level", "Sections", "2", "Y"), false, -1, false));
                rows.Add (new MatrixRow ("чанок/Level/Entities (ПУСТОЙ TAG_List)",
                                         Child (Child (chunk, "Level"), "Entities"), true, 0, true));
                rows.Add (new MatrixRow ("чанок/Level/TileEntities (ПУСТОЙ TAG_List)",
                                         Child (Child (chunk, "Level"), "TileEntities"), true, 0, true));
                rows.Add (new MatrixRow ("чанок/Level/Tiles (НЕТ в этом чанке)",
                                         Child (Child (chunk, "Level"), "Tiles"), false, -1, false));
            }

            EqI (rows.Count, 34, "составлено строк матрицы: 22 по level.dat + 12 по r.0.0.mca");

            int nullRows = 0;
            int consistentWithListType = 0;
            for (int i = 0; i < rows.Count; i++) {
                MatrixRow r = rows[i];

                if (r.Node == null) {
                    nullRows++;
                    continue;
                }

                EqB (NbtClearLogic.IsClearable (r.Node), r.Clearable, "IsClearable: " + r.Label);
                EqI (NbtClearLogic.TagCountOf (r.Node), r.Count, "TagCountOf: " + r.Label);

                int count;
                bool got = NbtClearLogic.TryGetTagCount (r.Node, out count);
                EqB (got, r.Container, "TryGetTagCount «есть ли публичный контейнер тегов»: " + r.Label);
                EqI (got ? count : -1, r.Count, "TryGetTagCount отдаёт то же число, что TagCountOf: " + r.Label);

                // ИЗМЕРЕННЫЙ ФАКТ модели: на всех реальных узлах фикстур признак слоя совпадает с
                // «узел — TagListDataNode» (единственный класс с реальным `Clear()`).
                EqB (NbtClearLogic.IsClearable (r.Node), r.Node is TagListDataNode,
                     "IsClearable == (узел is TagListDataNode) на реальном узле: " + r.Label);

                if (NbtClearLogic.IsClearable (r.Node) == (r.Node is TagListDataNode))
                    consistentWithListType++;
            }

            EqI (nullRows, 2, "две строки матрицы — заведомо отсутствующие узлы (`Data/Version`, `Level/Tiles`)");
            EqI (consistentWithListType, rows.Count - nullRows,
                 "признак слоя совпадает с типовым признаком модели на ВСЕХ найденных узлах фикстур");

            // ---- счётчики по всему дереву (числа ИЗМЕРЕНЫ, а не заданы) ----
            int levelNodes = 0;
            int levelClearable = 0;
            StringBuilder levelPaths = new StringBuilder ();
            CountTree (doc, ref levelNodes, ref levelClearable, levelPaths);
            EqI (levelNodes, 115, "level.dat: всего узлов в дереве (после полного раскрытия)");
            EqI (levelClearable, 6, "level.dat: очищаемых узлов (ровно все TAG_List)");
            EqS (levelPaths.ToString (),
                 "/level.dat/Data/Player/Attributes=4;/level.dat/Data/Player/EnderItems=0;"
                 + "/level.dat/Data/Player/Inventory=0;/level.dat/Data/Player/Motion=3;"
                 + "/level.dat/Data/Player/Pos=3;/level.dat/Data/Player/Rotation=2",
                 "level.dat: точный перечень очищаемых путей с числом элементов");

            DataNode chunkForCount = null;
            if (reg != null) {
                foreach (DataNode c in reg.Nodes) {
                    if (c.NodePathName == "0.3") {
                        chunkForCount = c;
                        break;
                    }
                }
            }

            int chunkNodes = 0;
            int chunkClearable = 0;
            StringBuilder chunkPaths = new StringBuilder ();
            CountTree (chunkForCount, ref chunkNodes, ref chunkClearable, chunkPaths);
            EqI (chunkNodes, 44, "чанок `0.3`: всего узлов в поддереве (после полного раскрытия)");
            EqI (chunkClearable, 3, "чанок `0.3`: очищаемых узлов (Sections, Entities, TileEntities)");
            EqS (chunkPaths.ToString (),
                 "/r.0.0.mca/0.3/Level/Entities=0;/r.0.0.mca/0.3/Level/Sections=5;"
                 + "/r.0.0.mca/0.3/Level/TileEntities=0",
                 "чанок `0.3`: точный перечень очищаемых путей с числом элементов");

            // ---- null и «не узел» ----
            EqB (NbtClearLogic.IsClearable (null), false, "IsClearable(null) == false без исключения");
            EqI (NbtClearLogic.TagCountOf (null), -1, "TagCountOf(null) == -1 («считать нечего»)");
            int nullCount;
            EqB (NbtClearLogic.TryGetTagCount (null, out nullCount), false, "TryGetTagCount(null) == false");
            EqI (nullCount, -1, "TryGetTagCount(null) оставляет -1 в out-параметре");

            // ---- сам признак не зависит от содержимого: пустой список всё ещё «clearable» ----
            DataNode inv = Walk (doc, "Data", "Player", "Inventory");
            EqI (NbtClearLogic.TagCountOf (inv), 0, "пустой `Inventory`: TagCount 0");
            EqB (NbtClearLogic.IsClearable (inv), true,
                 "IsClearable отвечает за ТИП/МЕХАНИЗМ, а не за содержимое: пустой TAG_List очищаем "
                 + "(исход будет AlreadyEmpty, см. секцию 2)");

            // ---- служебная константа и тексты путей ----
            EqI (NbtClearLogic.NoCount, -1, "NbtClearLogic.NoCount == -1 («числа нет» для old=/new=)");
            EqS (NbtClearLogic.NodePathText (inv), "/level.dat/Data/Player/Inventory", "NodePathText(узел) == NodePath модели");
            EqS (NbtClearLogic.NodePathText (null), "-", "NodePathText(null) == `-`");
        }

        // ============================================================
        //  СЕКЦИЯ 2. исход операций TryClear / TryClearByPath
        // ============================================================

        private static void ClearOpChecks ()
        {
            Console.WriteLine ("--- 2. TryClear/TryClearByPath: успех, AlreadyEmpty, NotClearable, NodeNotFound, InvalidArgument, токены и тексты ---");

            string levelPath = TempCopy (LevelRel, "op-level");
            string regionPath = TempCopy (RegionRel, "op-region");

            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (regionPath);
            Check (doc != null && reg != null, "копии фикстур открыты");

            // ---- (А) успех: Pos (3 TAG_Double) ----
            DataNode pos = Walk (doc, "Data", "Player", "Pos");
            pos.Expand ();   // дети списка появляются только после Expand (ленивое чтение модели)
            int countBefore = NbtClearLogic.TagCountOf (pos);
            int nodesBefore = pos.Nodes.Count;
            EqI (countBefore, 3, "(А) `Pos`: TagCount ДО = 3");
            EqI (nodesBefore, 3, "(А) `Pos`: узлов-детей ДО = 3 (список раскрыт явно)")
            ;
            EqB (doc.IsModified, false, "(А) ДО операции документ чист");

            NbtClearLogic.ClearOp op;
            int removed;
            int remaining;
            string resolveError;

            bool ok = NbtClearLogic.TryClear (pos, out op, out removed, out remaining);
            EqB (ok, true, "(А) очистка `Pos`: true");
            EqOp (op, NbtClearLogic.ClearOp.Applied, "(А) исход Applied");
            EqI (removed, countBefore, "(А) `removed` == TagCount ДО (снят ДО мутации)");
            EqI (removed, 3, "(А) `removed` = 3 (измерено на фикстуре)");
            EqI (remaining, 0, "(А) `remaining` (фактический замер ПОСЛЕ) = 0");
            EqI (((TagListDataNode)pos).TagCount, 0, "(А) ПОСЛЕ: TagCount модели = 0");
            EqI (pos.Nodes.Count, 0, "(А) ПОСЛЕ: Nodes.Count = 0 (дети списка сняты моделью)")
            ;
            EqS (ListSig (pos), "vt=TAG_DOUBLE n=0 []", "(А) ПОСЛЕ: тип элементов списка СОХРАНЁН (модель не меняет ValueType)")
            ;
            EqB (pos.IsModified, true, "(А) ПОСЛЕ: сам узел списка помечен (`TagListDataNode.cs:115`)");
            EqB (doc.IsModified, true, "(А) ПОСЛЕ: документ «грязный» (признак идёт от корня)")
            ;
            EqS (NbtClearLogic.NodePathText (pos), "/level.dat/Data/Player/Pos", "(А) путь очищенного узла НЕ изменился");
            Check (pos.Parent != null && pos.Parent.Nodes.IndexOf (pos) >= 0,
                   "(А) очищенный список НЕ откреплён от родителя (в отличие от `DeleteNode`)");
            EqI (pos.Parent.Nodes.Count, 35, "(А) детей у `Player` по-прежнему 35 (список на месте)")
            ;

            // ---- (Б) повторная очистка: AlreadyEmpty, модель не меняется ----
            int nodesAfter1 = pos.Nodes.Count;
            ok = NbtClearLogic.TryClear (pos, out op, out removed, out remaining);
            EqB (ok, false, "(Б) повторная очистка: false");
            EqOp (op, NbtClearLogic.ClearOp.AlreadyEmpty, "(Б) исход AlreadyEmpty (НЕ NotClearable и НЕ отказ узла)");
            EqI (removed, 0, "(Б) `removed` = 0 (снимать нечего, но измерить есть что)");
            EqI (remaining, 0, "(Б) `remaining` = 0");
            EqI (pos.Nodes.Count, nodesAfter1, "(Б) модель не изменена: Nodes.Count тот же");
            EqB (pos.IsModified, true, "(Б) флаг не «сбрасывается» и не выставляется заново: узел остаётся помеченным");
            EqS (NbtClearLogic.ErrorToken (op), "alreadyempty", "(Б) токен отказа alreadyempty");
            EqS (NbtClearLogic.ErrorText (op, pos.NodePath), "already empty", "(Б) текст отказа «already empty»");

            // ---- (В) пустой список из ФАЙЛА: AlreadyEmpty БЕЗ флага (ранний возврат модели) ----
            DataNode inv = Walk (doc, "Data", "Player", "Inventory");
            EqB (NbtClearLogic.IsClearable (inv), true, "(В) пустой `Inventory` — очищаемый тип (TAG_List)");
            EqI (NbtClearLogic.TagCountOf (inv), 0, "(В) пустой `Inventory`: TagCount 0");
            ok = NbtClearLogic.TryClear (inv, out op, out removed, out remaining);
            EqB (ok, false, "(В) очистка пустого списка: false");
            EqOp (op, NbtClearLogic.ClearOp.AlreadyEmpty, "(В) исход AlreadyEmpty");
            EqI (removed, 0, "(В) removed 0");
            EqB (inv.IsModified, false, "(В) флаг НЕ выставлен: модель вышла по `TagCount == 0` (TagListDataNode.cs:109-110)")
            ;
            EqS (ListSig (inv), "vt=TAG_BYTE n=0 []", "(В) список не тронут вовсе (тип элементов прежний)");

            // чистый документ после двух отказов и одной успешной операции: «грязный» только из-за (А)
            DataNode fresh = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "op-level-clean"));
            DataNode freshInv = Walk (fresh, "Data", "Player", "Inventory");
            NbtClearLogic.TryClear (freshInv, out op, out removed, out remaining);
            EqB (fresh.IsModified, false, "(В) после AlreadyEmpty документ ЧИСТОЙ (ни одного флага нигде)")
            ;

            // ---- (Г) compound: NotClearable, модель не тронута (ЧИСТЫЙ документ: `IsModified`
            //      включает и детей, поэтому сверка идёт на отдельной копии без изменений) ----
            NbtFileDataNode cleanDoc = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "op-level-clean2"));
            DataNode data = Walk (cleanDoc, "Data");
            int dataNodes = data.Nodes.Count;
            ok = NbtClearLogic.TryClear (data, out op, out removed, out remaining);
            EqB (ok, false, "(Г) очистка compound `Data`: false");
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(Г) исход NotClearable (базовый no-op `TagDataNode.cs:48-49`)");
            EqI (removed, -1, "(Г) removed = -1 («снять нечего»)")
            ;
            EqI (remaining, -1, "(Г) remaining = -1");
            EqI (data.Nodes.Count, dataNodes, "(Г) детей compound НЕ тронуто");
            EqI (NbtClearLogic.TagCountOf (data), 36, "(Г) TagCount compound прежний");
            EqB (data.IsModified, false, "(Г) compound не помечен");
            EqB (cleanDoc.IsModified, false, "(Г) документ после отказа ЧИСТОЙ");
            EqS (NbtClearLogic.ErrorToken (op), "notclearable", "(Г) токен notclearable");
            EqS (NbtClearLogic.ErrorText (op, data.NodePath), "not clearable", "(Г) текст «not clearable»");

            // ---- (Д) листовой тег, корень файла, корень region, чанок ----
            ok = NbtClearLogic.TryClear (Walk (doc, "Data", "Difficulty"), out op, out removed, out remaining);
            EqB (ok, false, "(Д) листовая `Difficulty`: false");
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(Д) NotClearable (у листового `TagDataNode` метода `Clear` нет вовсе)");
            EqI (removed, -1, "(Д) removed = -1");

            ok = NbtClearLogic.TryClear (doc, out op, out removed, out remaining);
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(Д) корень файла `NbtFileDataNode`: NotClearable (он не `TagDataNode.Container`)");
            EqI (removed, -1, "(Д) корень файла: removed = -1 хотя TagCount = 1");

            ok = NbtClearLogic.TryClear (reg, out op, out removed, out remaining);
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(Д) корень region `RegionFileDataNode`: NotClearable");

            DataNode chunk = Chunk (reg, "0.3");
            Check (chunk != null, "(Д) чанок `0.3` найден (после `Expand()` корня region)");
            ok = NbtClearLogic.TryClear (chunk, out op, out removed, out remaining);
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(Д) чанок `RegionChunkDataNode`: NotClearable");
            ok = NbtClearLogic.TryClear (Child (chunk, "Level"), out op, out removed, out remaining);
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(Д) `Level` внутри чанка: NotClearable");

            // ---- (Е) region-список: Sections (5 compoundов) ----
            DataNode sections = Walk (chunk, "Level", "Sections");
            ok = NbtClearLogic.TryClear (sections, out op, out removed, out remaining);
            EqB (ok, true, "(Е) очистка `Sections`: true");
            EqOp (op, NbtClearLogic.ClearOp.Applied, "(Е) исход Applied");
            EqI (removed, 5, "(Е) removed = 5 (TagCount ДО)")
            ;
            EqI (remaining, 0, "(Е) remaining = 0");
            EqI (sections.Nodes.Count, 0, "(Е) детей списка больше нет");
            EqS (ListSig (sections), "vt=TAG_COMPOUND n=0 []", "(Е) тип элементов сохранён");
            ok = NbtClearLogic.TryClear (sections, out op, out removed, out remaining);
            EqOp (op, NbtClearLogic.ClearOp.AlreadyEmpty, "(Е) повторная очистка `Sections`: AlreadyEmpty");
            DataNode entities = Child (Child (chunk, "Level"), "Entities");
            ok = NbtClearLogic.TryClear (entities, out op, out removed, out remaining);
            EqOp (op, NbtClearLogic.ClearOp.AlreadyEmpty, "(Е) пустой `Entities` в чанке: AlreadyEmpty");

            // ---- (Ж) null и «нечего разыменовывать» ----
            ok = NbtClearLogic.TryClear (null, out op, out removed, out remaining);
            EqB (ok, false, "(Ж) TryClear(null): false");
            EqOp (op, NbtClearLogic.ClearOp.InvalidArgument, "(Ж) исход InvalidArgument (аргумента нет вовсе)");
            EqI (removed, -1, "(Ж) removed = -1");
            EqI (remaining, -1, "(Ж) remaining = -1");
            EqS (NbtClearLogic.ErrorToken (op), "badarg", "(Ж) токен badarg");
            EqS (NbtClearLogic.ErrorText (op, null), "node required", "(Ж) текст «node required»");

            // ---- (З) вход по пути ----
            ok = NbtClearLogic.TryClearByPath (doc, "/level.dat/Data/Player/Motion", out op, out removed);
            EqB (ok, true, "(З) TryClearByPath(`/level.dat/Data/Player/Motion`): true");
            EqOp (op, NbtClearLogic.ClearOp.Applied, "(З) Applied");
            EqI (removed, 3, "(З) removed = 3");

            ok = NbtClearLogic.TryClearByPath (doc, "/level.dat/Data/Player/Motion", out op, out removed, out remaining, out resolveError);
            EqB (ok, false, "(З) тот же путь второй раз: false");
            EqOp (op, NbtClearLogic.ClearOp.AlreadyEmpty, "(З) AlreadyEmpty (разыменование удалось, снимать нечего)");
            EqS (resolveError, null, "(З) диагноз разыменования пуст: узел найден");

            ok = NbtClearLogic.TryClearByPath (doc, "/level.dat/Data/Player/Nope", out op, out removed, out remaining, out resolveError);
            EqB (ok, false, "(И) неразыменованный путь: false");
            EqOp (op, NbtClearLogic.ClearOp.NodeNotFound, "(И) исход NodeNotFound");
            EqI (removed, -1, "(И) removed = -1");
            EqI (remaining, -1, "(И) remaining = -1");
            EqS (NbtClearLogic.ErrorToken (op), "notfound", "(И) токен notfound");
            EqS (NbtClearLogic.ErrorText (op, "/level.dat/Data/Player/Nope"), "node not found: /level.dat/Data/Player/Nope",
                 "(И) текст отказа содержит ЗАПРОШЕННЫЙ путь");
            EqS (NbtClearLogic.ErrorText (op, null), "node not found: -", "(И) текст отказа при пустом пути оканчивается на `-`");

            // НЕканонический (относительный) путь не разыменовывается: та же семантика, что у S8…S12a
            ok = NbtClearLogic.TryClearByPath (doc, "Data/Player/Rotation", out op, out removed, out remaining, out resolveError);
            EqB (ok, false, "(И) относительный путь `Data/Player/Rotation` не разыменовывается");
            EqOp (op, NbtClearLogic.ClearOp.NodeNotFound, "(И) NodeNotFound (нужен канонический `NodePath`)");

            // compound по пути — отказ по типу, а не по пути
            ok = NbtClearLogic.TryClearByPath (doc, "/level.dat/Data", out op, out removed, out remaining, out resolveError);
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(И) compound по пути: NotClearable");

            ok = NbtClearLogic.TryClearByPath (doc, "", out op, out removed, out remaining, out resolveError);
            EqB (ok, false, "(К) пустой путь: false");
            EqOp (op, NbtClearLogic.ClearOp.InvalidArgument, "(К) InvalidArgument (искать негде)");
            EqS (resolveError, NbtClearLogic.NodePathRequiredError, "(К) диагноз «node path is required»");
            EqS (NbtClearLogic.NodePathRequiredError, "node path is required", "(К) канон текста совпадает с диагнозом S11a/S11b/S12a");

            ok = NbtClearLogic.TryClearByPath (null, "/level.dat/Data/Player/Rotation", out op, out removed, out remaining, out resolveError);
            EqB (ok, false, "(К) пустой корень документа: false");
            EqOp (op, NbtClearLogic.ClearOp.InvalidArgument, "(К) InvalidArgument");
            EqS (resolveError, "node path is required", "(К) тот же диагноз");

            // короткий перегруз (подпись из ТЗ) обязан совпадать с расширенным по исходу
            ok = NbtClearLogic.TryClearByPath (doc, "/level.dat/Data/Difficulty", out op, out removed);
            NbtClearLogic.ClearOp op2;
            int removed2;
            int remaining2;
            string err2;
            bool ok2 = NbtClearLogic.TryClearByPath (doc, "/level.dat/Data/Difficulty", out op2, out removed2, out remaining2, out err2);
            EqB (ok, ok2, "(К) короткий и расширенный перегрузы согласованы по исходу");
            EqOp (op, op2, "(К) …и по ClearOp");
            EqI (removed, removed2, "(К) …и по removed");
            EqOp (op, NbtClearLogic.ClearOp.NotClearable, "(К) листовая `Difficulty` по пути: NotClearable");

            // ---- (Л) токены операций и отказов: полный перебор ----
            NbtClearLogic.ClearOp[] allOps = new NbtClearLogic.ClearOp[] {
                NbtClearLogic.ClearOp.Applied, NbtClearLogic.ClearOp.AlreadyEmpty,
                NbtClearLogic.ClearOp.NotClearable, NbtClearLogic.ClearOp.NodeNotFound,
                NbtClearLogic.ClearOp.InvalidArgument,
            };
            string[] wantOpTokens = new string[] { "applied", "alreadyempty", "notclearable", "notfound", "badarg" };
            string[] wantErrTokens = new string[] { "", "alreadyempty", "notclearable", "notfound", "badarg" };
            string[] wantTexts = new string[] {
                "", "already empty", "not clearable", "node not found: /p", "node required",
            };

            for (int i = 0; i < allOps.Length; i++) {
                EqS (NbtClearLogic.OpToken (allOps[i]), wantOpTokens[i], "OpToken(" + allOps[i] + ")");
                EqS (NbtClearLogic.ErrorToken (allOps[i]), wantErrTokens[i], "ErrorToken(" + allOps[i] + ")");
                EqS (NbtClearLogic.ErrorText (allOps[i], "/p"), wantTexts[i], "ErrorText(" + allOps[i] + ", /p)");
                Check (Regex.IsMatch (NbtClearLogic.OpToken (allOps[i]), @"^[a-z]+$"),
                       "OpToken(" + allOps[i] + ") проходит алфавит поля `error=`/диагноза ^[a-z]+$");

                string et = NbtClearLogic.ErrorToken (allOps[i]);
                Check (et.Length == 0 || Regex.IsMatch (et, @"^[a-z]+$"),
                       "ErrorToken(" + allOps[i] + ") — только строчные латинские буквы (поле `error=` формата)");
            }

            EqI ((int)NbtClearLogic.ClearOp.Applied, 0, "ClearOp.Applied == 0");
            EqI ((int)NbtClearLogic.ClearOp.AlreadyEmpty, 1, "ClearOp.AlreadyEmpty == 1");
            EqI ((int)NbtClearLogic.ClearOp.NotClearable, 2, "ClearOp.NotClearable == 2");
            EqI ((int)NbtClearLogic.ClearOp.NodeNotFound, 3, "ClearOp.NodeNotFound == 3");
            EqI ((int)NbtClearLogic.ClearOp.InvalidArgument, 4, "ClearOp.InvalidArgument == 4");
            EqS (NbtClearLogic.OpToken ((NbtClearLogic.ClearOp)99), "fail", "OpToken(вне диапазона) == fail (подмены нет)");
            EqS (NbtClearLogic.ErrorToken ((NbtClearLogic.ClearOp)99), "fail", "ErrorToken(вне диапазона) == fail");
            EqS (NbtClearLogic.ErrorText ((NbtClearLogic.ClearOp)99, null), "", "ErrorText(вне диапазона) == пусто");

            EqS (NbtClearLogic.NotClearableError, "not clearable", "константа текста NotClearableError");
            EqS (NbtClearLogic.AlreadyEmptyError, "already empty", "константа текста AlreadyEmptyError");
            EqS (NbtClearLogic.NodeNotFoundError, "node not found", "константа текста NodeNotFoundError");
            EqS (NbtClearLogic.NodeRequiredError, "node required", "константа текста NodeRequiredError");

            // ---- (М) отказ НЕ меняет модель и НЕ делает документ «грязным» ----
            string cleanCopy = TempCopy (LevelRel, "op-level-refuse");
            NbtFileDataNode docM2 = NbtFileDataNode.TryCreateFrom (cleanCopy);
            long before = SizeOf (cleanCopy);
            DataNode mdata = Walk (docM2, "Data");

            // ИЗМЕРЕННЫЙ ФАКТ модели: у нераскрытого узла детей НЕ видно (`Nodes` наполняется только
            // в `ExpandCore()`), поэтому снимок числа детей compound снимается ПОСЛЕ явного `Expand ()`:
            // иначе сравнивались бы два нуля и проверка ничего бы не доказывала.
            int mchildrenClosed = mdata.Nodes.Count;
            mdata.Expand ();
            int mchildren = mdata.Nodes.Count;
            EqI (mchildrenClosed, 0, "(М) ИЗМЕРЕНО: у нераскрытого `Data` детей не видно (Nodes.Count = 0 до `Expand ()`)");
            EqI (mchildren, 36, "(М) после `Expand ()` у `Data` видно 36 детей — снимок снят ДО отказов");

            NbtClearLogic.TryClear (mdata, out op, out removed, out remaining);
            NbtClearLogic.TryClear (Walk (docM2, "Data", "GameType"), out op, out removed, out remaining);
            NbtClearLogic.TryClearByPath (docM2, "/level.dat/Nope", out op, out removed, out remaining, out resolveError);
            NbtClearLogic.TryClear (null, out op, out removed, out remaining);
            EqB (docM2.IsModified, false, "(М) после четырёх отказов документ ЧИСТОЙ");
            EqI (mdata.Nodes.Count, mchildren, "(М) детей compound не тронуты (сравнение с числом ПОСЛЕ раскрытия `Data`)");
            EqL (before, SizeOf (cleanCopy), "(М) файл-копия не менялся (модель не вызывалась)");
        }

        // ============================================================
        //  СЕКЦИЯ 3. фактические факты модели: флаги, путь, дети, запись и перечитывание
        // ============================================================

        private static void ModelBehaviorChecks ()
        {
            Console.WriteLine ("--- 3. факты модели: IsModified на самом узле, неизменность пути, открепление детей, запись копии и перечитывание пустого TAG_List ---");

            // ---- (А) флаг на САМОМ узле — в отличие от перемещения фазы S12a ----
            string pathA = TempCopy (LevelRel, "model-flags");
            NbtFileDataNode docA = NbtFileDataNode.TryCreateFrom (pathA);
            DataNode rotation = Walk (docA, "Data", "Player", "Rotation");
            DataNode rotParent = rotation.Parent;

            EqB (rotation.IsModified, false, "(А) ДО: список не помечен");
            EqB (rotParent.IsModified, false, "(А) ДО: родитель списка не помечен");

            NbtClearLogic.ClearOp op;
            int removed;
            int remaining;
            string resolveError;
            bool ok = NbtClearLogic.TryClear (rotation, out op, out removed, out remaining);
            EqB (ok, true, "(А) очистка `Rotation`: успех");
            EqB (rotation.IsModified, true, "(А) ПОСЛЕ: помечен САМ узел списка (`IsDataModified` в `TagListDataNode.cs:115`)");
            EqB (rotParent.IsModified, true, "(А) ПОСЛЕ: помечен и родитель — признак «всплывает» через `CalculateChildModifiedState`");

            // контраст: ход фазы S12a помечает РОДИТЕЛЯ, а сам узел — нет (`IsParentModified`)
            string pathA2 = TempCopy (LevelRel, "model-flags-move");
            NbtFileDataNode docA2 = NbtFileDataNode.TryCreateFrom (pathA2);
            DataNode motion1 = Walk (docA2, "Data", "Player", "Motion", "1");
            NbtMoveLogic.MoveOp mop;
            int oldIndex;
            int newIndex;
            bool moved = NbtMoveLogic.TryMove (motion1, NbtMoveLogic.OffsetUp, out mop, out oldIndex, out newIndex);
            EqB (moved, true, "(А) контраст S12a: `Motion/1` вверх — успех");
            EqB (motion1.IsModified, false, "(А) контраст S12a: у ПЕРЕМЕЩЁННОГО узла флаг остаётся false (модель ставит `IsParentModified`)");
            EqB (motion1.Parent.IsModified, true, "(А) контраст S12a: помечен родитель (упорядоченный контейнер)");

            // ---- (Б) путь очищенного узла НЕ меняется; дети открепляются ----
            string pathB = TempCopy (LevelRel, "model-paths");
            NbtFileDataNode docB = NbtFileDataNode.TryCreateFrom (pathB);
            DataNode attributes = Walk (docB, "Data", "Player", "Attributes");
            DataNode attr0 = Walk (docB, "Data", "Player", "Attributes", "0");
            DataNode attr0Name = Walk (docB, "Data", "Player", "Attributes", "0", "Name");
            DataNode abilities = Walk (docB, "Data", "Player", "abilities");
            DataNode abilitiesItem = Child (abilities, "flying");
            string listPathBefore = attributes.NodePath;
            string childPathBefore = attr0.NodePath;
            string grandPathBefore = attr0Name.NodePath;
            string siblingPathBefore = abilitiesItem != null ? abilitiesItem.NodePath : "-";
            int parentChildrenBefore = attributes.Parent.Nodes.Count;

            ok = NbtClearLogic.TryClear (attributes, out op, out removed, out remaining);
            EqB (ok, true, "(Б) очистка `Attributes` (4 compoundа): успех");
            EqI (removed, 4, "(Б) removed = 4");
            EqS (attributes.NodePath, listPathBefore, "(Б) путь очищенного СПИСКА не изменился (в отличие от `DeleteNode`)");
            Check (attributes.Parent != null, "(Б) список не откреплён: родитель на месте");
            EqI (attributes.Parent.Nodes.Count, parentChildrenBefore, "(Б) набор детей родителя списка не изменился");
            EqS (attr0.NodePath, "/*", "(Б) ИЗМЕРЕНО: у откреплённого ребёнка списка путь вырождается в `/*` (`DataNodeCollection.cs:91-98` обнуляет `Parent`)");
            Check (attr0.Parent == null, "(Б) ребёнок списка откреплён (Parent == null)");
            EqS (attr0Name.NodePath, "/*/Name",
                 "(Б) ИЗМЕРЕНО: у внука путь тоже становится относительным к откреплённому поддереву");
            Check (attr0Name.Parent != null && attr0Name.Parent == attr0,
                   "(Б) составной ребёнок внутри откреплённого compound сохраняет свою связь");

            string staleError;
            Check (NbtEditScript.FindByPath (docB, childPathBefore, out staleError) == null,
                   "(Б) старый путь ребёнка после очистки НЕ разыменовывается (набор выбора обязан правиться в S12b-2)");

            // ребёнок compound-контейнера (не участника очистки) путь НЕ меняет: в compound адреса —
            // ИМЕНА, а не индексы, поэтому очистка списка соседей не сдвигает
            EqS (abilitiesItem != null ? abilitiesItem.NodePath : "-", siblingPathBefore,
                 "(Б) у ребёнка compound-контейнера (`Player/abilities/flying`) путь остаётся прежним");
            Check (NbtEditScript.FindByPath (docB, siblingPathBefore, out staleError) != null,
                   "(Б) этот путь по-прежнему разыменовывается");
            EqB (docB.IsModified, true, "(Б) документ «грязный» после успех");

            // контраст: DeleteNode сдвигает пути соседей (у детей TAG_List сегмент — ИНДЕКС).
            // Доказательство снимается по ССЫЛКЕ на узла-соседа, а не по строке пути: строка пути
            // соседа ДО удаления после удаления становится неверной (под ней лежит другой элемент),
            // тогда как ссылка остаётся валидной и её `NodePath` пересчитывается моделью.
            string pathB2 = TempCopy (LevelRel, "model-paths-delete");
            NbtFileDataNode docB2 = NbtFileDataNode.TryCreateFrom (pathB2);
            DataNode pos2 = Walk (docB2, "Data", "Player", "Pos");
            DataNode pos21 = Walk (docB2, "Data", "Player", "Pos", "1");
            DataNode posSib = Walk (docB2, "Data", "Player", "Pos", "2");
            string sibPathBefore = posSib.NodePath;
            EqS (pos21.NodePath, "/level.dat/Data/Player/Pos/1", "(Б) контраст: до удаления у удаляемого узла путь `Pos/1`");
            EqS (sibPathBefore, "/level.dat/Data/Player/Pos/2", "(Б) контраст: до удаления у соседа путь `Pos/2`");
            EqB (pos21.DeleteNode (), true, "(Б) контраст: `DeleteNode` модели выполнен");
            EqS (posSib.NodePath, "/level.dat/Data/Player/Pos/1",
                 "(Б) контраст: путь ТОГО ЖЕ узла-соседа СДВИНУЛСЯ `Pos/2` → `Pos/1` (сегмент ребёнка `TAG_List` — индекс, `TagDataNode.cs:217-229`)");
            Check (posSib != pos21, "(Б) контраст: сосед — ДРУГОЙ узел, а не удалённый (ссылка не подменена)");
            Check (posSib.Parent == pos2, "(Б) контраст: сосед не откреплён, он по-прежнему ребёнок того же списка");
            EqI (NbtClearLogic.TagCountOf (pos2), 2, "(Б) контраст: в списке осталось 2 элемента (3 − 1)");
            Check (NbtEditScript.FindByPath (docB2, sibPathBefore, out staleError) == null,
                   "(Б) контраст: СТАРАЯ строка пути соседа после удаления НЕ разыменовывается (нужен пересчёт канона, как в `TryReplacePath` фазы S12a)");
            EqS (pos2.NodePath, "/level.dat/Data/Player/Pos", "(Б) контраст: сам список при удалении соседа не перепривязывается (его путь прежний)");

            // ---- (В) запись КОПИИ level.dat и перечитывание пустого TAG_List ----
            string pathC = TempCopy (LevelRel, "model-write-level");
            NbtFileDataNode docC = NbtFileDataNode.TryCreateFrom (pathC);
            long sizeBefore = SizeOf (pathC);
            string shaBefore = Sha256 (pathC);
            EqL (sizeBefore, 1140L, "(В) копия level.dat ДО записи: 1 140 B");
            EqS (shaBefore, LevelSha, "(В) копия level.dat ДО записи побайтово равна фикстуре");

            DataNode posC = Walk (docC, "Data", "Player", "Pos");
            ok = NbtClearLogic.TryClear (posC, out op, out removed, out remaining);
            EqB (ok, true, "(В) очистка `Pos` в копии: успех");
            EqB (docC.IsModified, true, "(В) документ «грязный» → есть что сохранять");
            docC.Save ();

            long sizeAfter = SizeOf (pathC);
            EqL (sizeAfter, 1128L, "(В) ИЗМЕРЕНО: копия level.dat ПОСЛЕ записи = 1 128 B (на 12 B меньше: три TAG_Double сняты)");
            Check (sizeAfter < sizeBefore, "(В) файл стал МЕНЬШЕ (очистка реальна, а не «нулевые значения»)");
            EqB (docC.IsModified, false, "(В) после записи документ снова чист");

            GC.Collect ();
            GC.WaitForPendingFinalizers ();
            NbtFileDataNode againC = NbtFileDataNode.TryCreateFrom (pathC);
            Check (againC != null, "(В) записанная копия перечитана (пустой TAG_List не ломает файл)");
            if (againC != null) {
                // ИЗМЕРЕННЫЙ ФАКТ модели (он же нужен драйверу смоука и `NbtDocumentOpener`):
                // у СВЕЖЕОТКРЫТОГО корня детей не видно, пока не вызван `Expand ()`. Дальнейший обход
                // через `Walk`/`FindByPath` раскрывает узлы сам, поэтому остальные проверки секции
                // проходят и без явного раскрытия — но число детей ДО раскрытия всегда 0.
                int rootKidsClosed = againC.Nodes.Count;
                againC.Expand ();
                int rootKidsOpen = againC.Nodes.Count;
                EqI (rootKidsClosed, 0, "(В) ИЗМЕРЕНО: у свежеоткрытого корня ДО `Expand ()` детей НЕ видно (`Nodes.Count` = 0)");
                EqI (rootKidsOpen, 1, "(В) ПОСЛЕ `Expand ()` у перечитанного корня ОДИН ребёнок (`Data`)");
                Check (againC.IsExpanded, "(В) корень помечен раскрытым после явного `Expand ()`");
                DataNode posR = Walk (againC, "Data", "Player", "Pos");
                Check (posR != null, "(В) перечитанный `Pos` найден");
                Check (posR is TagListDataNode, "(В) перечитанный `Pos` — по-прежнему `TAG_List`");
                EqI (NbtClearLogic.TagCountOf (posR), 0, "(В) перечитанный `Pos`: TagCount = 0")
                ;
                EqI (posR.Nodes.Count, 0, "(В) перечитанный `Pos`: детей 0");
                EqS (ListSig (posR), "vt=TAG_DOUBLE n=0 []", "(В) тип элементов пустого списка сохранён (TAG_Double) — список пуст, но НЕ «сломан»");
                EqS (posR.NodeDisplay, "Pos: 0 entries", "(В) отображение модели: `Pos: 0 entries`");
                EqB (NbtClearLogic.IsClearable (posR), true, "(В) перечитанный пустой список остаётся очищаемым по типу");
                EqB (((TagListDataNode)posR).CanCreateTag (TagType.TAG_DOUBLE), true,
                     "(В) в перечитанный пустой список можно добавить тег прежнего типа (модель его принимает)");
                EqB (posR.IsModified, false, "(В) перечитанный узел чист (флаг не «закрался» в файл)");
                EqB (againC.IsModified, false, "(В) перечитанный документ чист");
                DataNode motionR = Walk (againC, "Data", "Player", "Motion");
                Check (ListSig (motionR).StartsWith ("vt=TAG_DOUBLE n=3 [", StringComparison.Ordinal),
                       "(В) СОСЕДНИЙ список `Motion` не затронут: 3 элемента прежнего типа (факт=" + Show (ListSig (motionR)) + ")");
                EqI (NbtClearLogic.TagCountOf (Walk (againC, "Data", "Player", "Rotation")), 2,
                     "(В) соседний `Rotation` не затронут");
                EqI (NbtClearLogic.TagCountOf (Walk (againC, "Data")), 36, "(В) набор тегов `Data` не изменился (36)");
            }

            // пустой список, полученный из файла, чистится в AlreadyEmpty БЕЗ записи
            NbtClearLogic.TryClearByPath (againC, "/level.dat/Data/Player/Pos", out op, out removed, out remaining, out resolveError);
            EqOp (op, NbtClearLogic.ClearOp.AlreadyEmpty, "(В) перечитанный пустой список: AlreadyEmpty (а не NotClearable)")
            ;

            // ---- (Г) region-случай: Sections + сохранение чанка ----
            string pathD = TempCopy (RegionRel, "model-write-region");
            RegionFileDataNode regD = RegionFileDataNode.TryCreateFrom (pathD);
            Check (regD != null, "(Г) копия r.0.0.mca открыта");
            long regSizeBefore = SizeOf (pathD);
            EqL (regSizeBefore, 151552L, "(Г) копия region ДО: 151 552 B");

            DataNode chunkD = null;
            if (regD != null) {
                regD.Expand ();
                foreach (DataNode c in regD.Nodes) {
                    if (c.NodePathName == "0.3") {
                        chunkD = c;
                        break;
                    }
                }
            }
            Check (chunkD != null, "(Г) чанок `0.3` найден");

            DataNode sectionsD = Walk (chunkD, "Level", "Sections");
            DataNode otherD = null;
            foreach (DataNode c in regD.Nodes) {
                if (c.NodePathName == "0.4") {
                    otherD = c;
                    break;
                }
            }
            string otherSigBefore = ListSig (Walk (otherD, "Level", "Sections"));

            string sectionsPathBefore = sectionsD.NodePath;
            Check (ListSig (sectionsD).StartsWith ("vt=TAG_COMPOUND n=5 [", StringComparison.Ordinal),
                   "(Г) ДО: `Sections` = 5 compoundов (факт=" + Show (ListSig (sectionsD)) + ")");
            ok = NbtClearLogic.TryClear (sectionsD, out op, out removed, out remaining);
            EqB (ok, true, "(Г) очистка `Sections` в чанке: успех");
            EqI (removed, 5, "(Г) removed = 5");
            EqS (sectionsD.NodePath, sectionsPathBefore, "(Г) путь `Sections` после очистки не изменился");
            EqB (sectionsD.IsModified, true, "(Г) помечен сам список");
            EqB (chunkD.IsModified, true, "(Г) помечен чанок (всплытие) → `Save()` его перезапишет");
            EqB (regD.IsModified, true, "(Г) region-документ «грязный»");

            regD.Save ();
            EqL (SizeOf (pathD), 151552L, "(Г) ПОСЛЕ записи размер region-файла прежний (контейнер чанков, padding 4 KiB)");
            GC.Collect ();
            GC.WaitForPendingFinalizers ();
            string regCopySha = Sha256Shared (pathD);
            if (regCopySha == null) {
                Console.WriteLine ("NOTE   хеш копии region снять нельзя (модель держит handle): сравнение идёт по перечитыванию");
            } else {
                Check (regCopySha != RegionSha, "(Г) байты копии region ИЗМЕНИЛИСЬ");
            }

            RegionFileDataNode againD = RegionFileDataNode.TryCreateFrom (pathD);
            Check (againD != null, "(Г) записанный region перечитан (пустой TAG_List в чанке читается)");
            if (againD != null) {
                againD.Expand ();
                EqI (againD.Nodes.Count, 35, "(Г) перечитанный region: 35 чанков (структура файла цела)");
                DataNode chunkR = null;
                DataNode otherR = null;
                foreach (DataNode c in againD.Nodes) {
                    if (c.NodePathName == "0.3")
                        chunkR = c;
                    else if (c.NodePathName == "0.4")
                        otherR = c;
                }
                DataNode sectionsR = Walk (chunkR, "Level", "Sections");
                Check (sectionsR is TagListDataNode, "(Г) перечитанные `Sections` — по-прежнему TAG_List");
                EqI (NbtClearLogic.TagCountOf (sectionsR), 0, "(Г) перечитанные `Sections`: 0 элементов");
                EqS (ListSig (sectionsR), "vt=TAG_COMPOUND n=0 []", "(Г) тип элементов пустого списка сохранён (TAG_Compound)");
                EqB (sectionsR.IsModified, false, "(Г) перечитанный узел чист");
                EqB (NbtClearLogic.IsClearable (sectionsR), true, "(Г) перечитанные пустые `Sections` очищаемы по типу");
                EqI (NbtClearLogic.TagCountOf (Child (chunkR, "Level")), 12, "(Г) тегов `Level` в чанке по-прежнему 12");
                EqS (ListSig (Walk (otherR, "Level", "Sections")), otherSigBefore,
                     "(Г) СОСЕДНИЙ чанок `0.4` НЕ затронут (его `Sections` целы: " + Show (otherSigBefore) + ")");
            }

            // ---- (Д) отказ не оставляет следов: ни флагов, ни байтов ----
            string pathE = TempCopy (LevelRel, "model-refuse");
            NbtFileDataNode docE = NbtFileDataNode.TryCreateFrom (pathE);
            DataNode rulesE = Walk (docE, "Data", "GameRules");
            NbtClearLogic.TryClear (rulesE, out op, out removed, out remaining);
            NbtClearLogic.TryClearByPath (docE, "/level.dat/Data/Player/Pos/9", out op, out removed, out remaining, out resolveError);
            EqB (docE.IsModified, false, "(Д) после отказов документ чист (модель не вызывалась)");
            EqB (rulesE.IsModified, false, "(Д) compound-узел не помечен");
            EqB (AnyModified (docE), false, "(Д) ни один узел дерева не помечен");
            EqS (Sha256 (pathE), LevelSha, "(Д) копия файла побайтово равна фикстуре");
            EqI (NbtClearLogic.TagCountOf (Walk (docE, "Data", "Player", "Pos")), 3, "(Д) `Pos` цел: 3 элемента");
        }

        // ============================================================
        //  СЕКЦИЯ 4. whitelist и разбор `nbte-act` (вид `clearlist`)
        // ============================================================

        private static void ScriptParseChecks ()
        {
            Console.WriteLine ("--- 4. nbte-act: ClearKinds (1), AllKinds = 30, KnownKinds = 18 без изменений, разбор clearlist:<путь> ---");

            EqI (NbtEditScript.KnownKinds.Length, 18, "базовый whitelist KnownKinds остался равным 18 (эталон s8probe не сломан)");
            EqI (NbtEditScript.ConfirmKinds.Length, 3, "ConfirmKinds фазы S11a не тронут (3)");
            EqI (NbtEditScript.BatchKinds.Length, 6, "BatchKinds фазы S11b не тронут (6)");
            EqI (NbtEditScript.MoveKinds.Length, 2, "MoveKinds фазы S12a не тронут (2)");
            EqI (NbtEditScript.ClearKinds.Length, 1, "ClearKinds фазы S12b: ровно 1 новый вид");
            EqS (NbtEditScript.ClearKinds[0], "clearlist", "ClearKinds[0] = `clearlist`");
            EqI (NbtEditScript.AllKinds.Length, 30, "полный whitelist: 18 + 3 + 6 + 2 + 1 (S12b) = 30");

            // полный состав AllKinds — позиция за позицией (порядок прежних 29 не менялся)
            string[] wantAll = new string[] {
                "edit", "rename", "create", "delete", "copy", "cut", "paste", "save",
                "ruleset", "search", "searchall", "findnext", "replace", "replaceall",
                "repladd", "repldel", "replclear", "delmatch",
                "confirm", "setmodified", "touch",
                "selectadd", "selectdel", "selecttoggle", "selectprimary", "selectclear", "deleteselected",
                "moveup", "movedown",
                "clearlist",
            };
            EqI (wantAll.Length, NbtEditScript.AllKinds.Length, "эталонный перечень видов задан полностью");
            for (int i = 0; i < wantAll.Length; i++)
                EqS (NbtEditScript.AllKinds[i], wantAll[i], "AllKinds[" + Num (i) + "] = `" + wantAll[i] + "`");

            string[] wantKnown = new string[] {
                "edit", "rename", "create", "delete", "copy", "cut", "paste", "save",
                "ruleset", "search", "searchall", "findnext", "replace", "replaceall",
                "repladd", "repldel", "replclear", "delmatch",
            };
            for (int i = 0; i < wantKnown.Length; i++)
                EqS (NbtEditScript.KnownKinds[i], wantKnown[i], "KnownKinds[" + Num (i) + "] = `" + wantKnown[i] + "` (эталон s8probe)");

            // AllKinds = объединение пяти списков фаз без дублей
            HashSet<string> union = new HashSet<string> (StringComparer.Ordinal);
            int total = 0;
            foreach (string k in NbtEditScript.KnownKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.ConfirmKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.BatchKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.MoveKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.ClearKinds) { union.Add (k); total++; }
            EqI (total, 30, "суммарно пять списков дают 30 записей");
            EqI (union.Count, 30, "дублей в списках нет");
            EqB (union.Count == NbtEditScript.AllKinds.Length, true, "AllKinds = объединение списков фаз");
            foreach (string k in union)
                Check (Array.IndexOf (NbtEditScript.AllKinds, k) >= 0, "AllKinds содержит вид `" + k + "`");

            foreach (string kind in NbtEditScript.AllKinds)
                Check (NbtEditScript.IsKnownKind (kind), "whitelist принимает вид `" + kind + "`");

            // новый вид НЕ добавлен ни в один прежний список
            Check (Array.IndexOf (NbtEditScript.KnownKinds, "clearlist") < 0,
                   "`clearlist` НЕ добавлен в эталонный KnownKinds (бейзлайн s8probe сохранён)");
            Check (Array.IndexOf (NbtEditScript.ConfirmKinds, "clearlist") < 0, "`clearlist` НЕ в ConfirmKinds");
            Check (Array.IndexOf (NbtEditScript.BatchKinds, "clearlist") < 0, "`clearlist` НЕ в BatchKinds");
            Check (Array.IndexOf (NbtEditScript.MoveKinds, "clearlist") < 0, "`clearlist` НЕ в MoveKinds");
            EqI (Array.IndexOf (NbtEditScript.AllKinds, "clearlist"), 29, "`clearlist` — последняя позиция AllKinds (добавлен в конец)");

            // прежние списки не «протекают» в новый предикат и наоборот
            EqB (NbtEditScript.IsClearKind ("clearlist"), true, "IsClearKind(`clearlist`) == true");
            EqB (NbtEditScript.IsClearKind (" ClearList "), true, "регистр и пробелы вида не влияют (нормализация)");
            string[] foreignKinds = new string[] {
                "clear", "clearlist2", "clearlists", "clear_list", "cleearlist", "listclear",
                "edit", "delete", "deleteselected", "selectclear", "replclear", "moveup", "movedown",
                "confirm", "touch", "setmodified", "save", "frobnicate",
            };
            for (int i = 0; i < foreignKinds.Length; i++)
                EqB (NbtEditScript.IsClearKind (foreignKinds[i]), false, "IsClearKind(`" + foreignKinds[i] + "`) == false");
            EqB (NbtEditScript.IsClearKind (null), false, "IsClearKind(null) == false");
            EqB (NbtEditScript.IsClearKind (""), false, "IsClearKind(\"\") == false");

            EqB (NbtEditScript.IsMoveKind ("clearlist"), false, "вид очистки НЕ является видом перемещения");
            EqB (NbtEditScript.IsBatchKind ("clearlist"), false, "вид очистки НЕ является видом выбора/пакетного удаления");
            EqB (NbtEditScript.IsConfirmKind ("clearlist"), false, "вид очистки НЕ является видом подтверждения");
            EqI (NbtEditScript.MoveOffsetOf ("clearlist"), 0, "MoveOffsetOf(`clearlist`) == 0 (смещения нет)")
            ;

            // ---- разбор: clearlist — обычный узловой вид ----
            string samplePath = "/level.dat/Data/Player/Pos";
            List<NbtEditScript.EditAction> a = NbtEditScript.Parse ("clearlist:" + samplePath);
            EqI (a.Count, 1, "разбор `clearlist:<путь>` даёт одну операцию");
            if (a.Count == 1) {
                EqS (a[0].Kind, "clearlist", "Kind = `clearlist`");
                EqS (a[0].Path, samplePath, "Path = узел СПИСКА (канонический `DataNode.NodePath`)");
                Check (a[0].Value == null, "дополнительного поля значения у вида нет");
                Check (a[0].Type == null, "дополнительного поля типа у вида нет");
                Check (a[0].Size == null, "дополнительного поля размера у вида нет");
                Check (a[0].Extra == null, "дополнительного поля Extra у вида нет");
                Check (NbtEditScript.IsClearKind (a[0].Kind), "разобранный вид проходит проверку домена");
                Check (NbtEditScript.IsKnownKind (a[0].Kind), "разобранный вид проходит полный whitelist");
            }

            // пустой путь: разбор оставляет Path пустым — отказ («node path is required: <вид>») за исполнителем
            a = NbtEditScript.Parse ("clearlist:");
            EqI (a.Count, 1, "`clearlist:` без пути всё равно разбирается в одну операцию");
            if (a.Count == 1) {
                EqS (a[0].Path, "", "Path пуст (узла нет) — отказ за исполнителем");
                Check (NbtEditScript.IsClearKind (a[0].Kind), "вид при этом остаётся известным");
            }
            a = NbtEditScript.Parse ("clearlist");
            EqI (a.Count, 1, "`clearlist` без двоеточия разбирается");
            if (a.Count == 1)
                Check (a[0].Path == null, "Path не выставлен вовсе (двоеточия не было)");

            a = NbtEditScript.Parse (" clearlist : /level.dat/Data/Player/Rotation ");
            EqI (a.Count, 1, "пробелы вокруг вида и пути нормализуются");
            if (a.Count == 1) {
                EqS (a[0].Kind, "clearlist", "Kind нормализован (трим + нижний регистр)");
                EqS (a[0].Path, "/level.dat/Data/Player/Rotation", "Path потримлен");
            }

            a = NbtEditScript.Parse ("clearlist:/level.dat/a:b");
            EqI (a.Count, 1, "путь со двоеточием разбирается одной операцией");
            if (a.Count == 1) {
                EqS (a[0].Path, "/level.dat/a",
                     "путь берётся вторым полем целиком, как у `edit:`/`moveup:` (сегменты NBT-путей `:` не содержат)")
                ;
                List<NbtEditScript.EditAction> mv = NbtEditScript.Parse ("moveup:/level.dat/a:b");
                EqI (mv.Count, 1, "тот же путь у вида `moveup:`");
                if (mv.Count == 1)
                    EqS (mv[0].Path, a[0].Path, "узловые виды разбирают путь ОДИНАКОВО (паритет с S12a)");
            }

            a = NbtEditScript.Parse ("clearlist:/level.dat/Data/Player/Pos;clearlist:/level.dat/Data/Player/Rotation");
            EqI (a.Count, 2, "две операции через `;` разбираются");
            if (a.Count == 2) {
                EqS (a[0].Path, "/level.dat/Data/Player/Pos", "первая операция");
                EqS (a[1].Path, "/level.dat/Data/Player/Rotation", "вторая операция");
            }

            a = NbtEditScript.Parse ("moveup:/level.dat/Data/Player/Pos/1;clearlist:/level.dat/Data/Player/Pos");
            EqI (a.Count, 2, "ходы S12a и очистка S12b сосуществуют в одной спеке");
            if (a.Count == 2) {
                EqS (a[0].Kind, "moveup", "первый вид — ход");
                EqS (a[1].Kind, "clearlist", "второй вид — очистка");
            }

            // неизвестный вид: прежний диагноз не изменился
            Check (!NbtEditScript.IsKnownKind ("clearlistx"), "опечатка `clearlistx` отвергается");
            Check (!NbtEditScript.IsKnownKind ("clear list"), "пробел внутри имени отвергается");
            EqS (NbtEditScript.UnknownOperationError ("clearlst"), "unknown operation: clearlst",
                 "диагноз неизвестного вида не изменился (эталон S8)");
            EqS (NbtEditScript.UnknownOperationError (null), "unknown operation: -", "диагноз при пустом виде");

            // ---- сквозной сценарий: разбор → разыменование → очистка на реальном узле ----
            string levelPath = TempCopy (LevelRel, "script-level");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            a = NbtEditScript.Parse ("clearlist:/level.dat/Data/Player/Attributes");
            if (a.Count == 1) {
                NbtClearLogic.ClearOp op;
                int removed;
                int remaining;
                string resolveError;
                bool ok = NbtClearLogic.TryClearByPath (doc, a[0].Path, out op, out removed, out remaining, out resolveError);
                EqB (ok, true, "сквозной сценарий: разобранный путь очистился");
                EqI (removed, 4, "сквозной сценарий: снято 4 элемента");
                EqS (NbtClearLogic.NodePathText (NbtEditScript.FindByPath (doc, a[0].Path, out resolveError)),
                     "/level.dat/Data/Player/Attributes", "сквозной сценарий: узел по-прежнему разыменовывается по своему пути");
                EqI (NbtClearLogic.TagCountOf (NbtEditScript.FindByPath (doc, a[0].Path, out resolveError)), 0,
                     "сквозной сценарий: перечитать узел по тому же пути = пустой список");
            }
            if (a.Count == 1) {
                NbtClearLogic.ClearOp op2;
                int r2;
                int rem2;
                string err2;
                NbtClearLogic.TryClearByPath (doc, a[0].Path, out op2, out r2, out rem2, out err2);
                EqOp (op2, NbtClearLogic.ClearOp.AlreadyEmpty, "сквозной сценарий: повтор та же операция → AlreadyEmpty");
            }
        }

        // ============================================================
        //  СЕКЦИЯ 5. формат NBTE-CLEAR ЭТАЛОННЫМ печатателем + санитайз
        // ============================================================

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 5. формат NBTE-CLEAR настоящим печатателем: точные строки, группы ClearRx, санитайз, прежние форматы ---");

            // ---- эталонные строки (успех и четыре отказа) ----
            string ok = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data/Player/Pos", 3, 0, true, null);
            });
            EqS (ok, "NBTE-CLEAR /level.dat/Data/Player/Pos old=3 new=0 result=ok",
                 "эталонная строка успеха печатателя `NbtProbeLog.Clear`");
            RxOk (ok, NbtProbeLog.ClearRx, "строка успеха проходит эталонный `ClearRx`");
            EqS (Group (ok, NbtProbeLog.ClearRx, 1), "/level.dat/Data/Player/Pos", "группа 1 = путь узла списка");
            EqS (Group (ok, NbtProbeLog.ClearRx, 2), "3", "группа 2 = old=");
            EqS (Group (ok, NbtProbeLog.ClearRx, 3), "0", "группа 3 = new=");
            EqS (Group (ok, NbtProbeLog.ClearRx, 4), "ok", "группа 4 = result=");
            EqS (Group (ok, NbtProbeLog.ClearRx, 5), "", "группа 5 (`error=`) при успехе пуста");
            EqI (Log.Count, 1, "один вызов печатателя = РОВНО ОДНА строка лога");

            string lineEmpty = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data/Player/Inventory", 0, 0, false,
                                   NbtClearLogic.ErrorToken (NbtClearLogic.ClearOp.AlreadyEmpty));
            });
            EqS (lineEmpty, "NBTE-CLEAR /level.dat/Data/Player/Inventory old=0 new=0 result=fail error=alreadyempty",
                 "эталонная строка AlreadyEmpty (числа измеримы: old=new=0)")
            ;
            RxOk (lineEmpty, NbtProbeLog.ClearRx, "строка AlreadyEmpty проходит `ClearRx`");
            EqS (Group (lineEmpty, NbtProbeLog.ClearRx, 5), "alreadyempty", "токен `error=alreadyempty`");

            string lineNotClear = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data", -1, -1, false,
                                   NbtClearLogic.ErrorToken (NbtClearLogic.ClearOp.NotClearable));
            });
            EqS (lineNotClear, "NBTE-CLEAR /level.dat/Data old=-1 new=-1 result=fail error=notclearable",
                 "эталонная строка NotClearable (old=new=-1: «снять нечего»)")
            ;
            RxOk (lineNotClear, NbtProbeLog.ClearRx, "строка NotClearable проходит `ClearRx`");
            EqS (Group (lineNotClear, NbtProbeLog.ClearRx, 2), "-1", "old=-1 читается регэкспом как отрицательное")
            ;

            string lineNotFound = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data/Player/Nope", -1, -1, false,
                                   NbtClearLogic.ErrorToken (NbtClearLogic.ClearOp.NodeNotFound));
            });
            EqS (lineNotFound, "NBTE-CLEAR /level.dat/Data/Player/Nope old=-1 new=-1 result=fail error=notfound",
                 "эталонная строка NodeNotFound");
            RxOk (lineNotFound, NbtProbeLog.ClearRx, "строка NodeNotFound проходит `ClearRx`");

            string lineBadArg = LoggedEmit (delegate {
                NbtProbeLog.Clear (null, -1, -1, false, NbtClearLogic.ErrorToken (NbtClearLogic.ClearOp.InvalidArgument));
            });
            EqS (lineBadArg, "NBTE-CLEAR - old=-1 new=-1 result=fail error=badarg",
                 "эталонная строка InvalidArgument: пустой/null путь → `-`")
            ;
            RxOk (lineBadArg, NbtProbeLog.ClearRx, "строка InvalidArgument проходит `ClearRx`");

            // ---- эталонный шаблон и его дословное совпадение с комментарием формата ----
            EqS (NbtProbeLog.ClearPattern,
                 @"^NBTE-CLEAR (\S+) old=(-?\d+) new=(-?\d+) result=(ok|fail)(?: error=([a-z]+))?$",
                 "константа `ClearPattern` — дословно контракт ТЗ");
            EqS (NbtProbeLog.ClearRx.ToString (), NbtProbeLog.ClearPattern, "`ClearRx` собран из той же константы");
            EqB (NbtProbeLog.ClearRx.Options.HasFlag (RegexOptions.CultureInvariant), true, "`ClearRx` — CultureInvariant")
            ;
            RxOk (NbtProbeLog.ClearPattern, @"^\^", "шаблон заякорен в начале");
            RxOk (NbtProbeLog.ClearPattern, @"\$$", "шаблон заякорен в конце");

            // ---- санитайз значений (тот же, что у всех строк S8…S12a) ----
            string lineSan = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/a b\nc/x", 45, 0, true, null);
            });
            EqS (lineSan, "NBTE-CLEAR /a_b¶c/x old=45 new=0 result=ok",
                 "путь: пробел → `_`, перевод строки → `¶`");
            RxOk (lineSan, NbtProbeLog.ClearRx, "после санитайза строка разборна");

            string lineTabs = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/dir with space/Tag\tName", 1, 0, true, null);
            });
            EqS (lineTabs, "NBTE-CLEAR /dir_with_space/Tag_Name old=1 new=0 result=ok",
                 "табуляция и прочие пробелы тоже сворачиваются в `_`");

            string lineEmptyPath = LoggedEmit (delegate {
                NbtProbeLog.Clear ("", 7, 0, true, null);
            });
            EqS (lineEmptyPath, "NBTE-CLEAR - old=7 new=0 result=ok", "пустой путь → `-`");

            string lineErrSan = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/x", -1, -1, false, "not clearable");
            });
            EqS (lineErrSan, "NBTE-CLEAR /x old=-1 new=-1 result=fail error=not_clearable",
                 "если вызывающая сторона передаст текст С ПРОБЕЛОМ, санитайз сохранит разборность (но формат токена — за вызывающим кодом)")
            ;

            // ---- NBTE-FAIL по-прежнему БЕЗ санитайза (единственное исключение) ----
            string lineFail = LoggedEmit (delegate {
                NbtProbeLog.Failure ("/level.dat", NbtClearLogic.ErrorText (NbtClearLogic.ClearOp.NotClearable, "/level.dat/Data"));
            });
            EqS (lineFail, "NBTE-FAIL /level.dat error=not clearable",
                 "диагностическая строка отказа (NBTE-FAIL) печатается без санитайза — прежнее правило");

            // ---- тег логгера не изменился ----
            Log.Clear ();
            NbtProbeLog.Clear ("/level.dat/Data/Player/Pos", 3, 0, true, null);
            EqS (Log.LastTag (), NbtProbeLog.Tag, "печататель идёт через тот же тег `NBTExplorer`");
            EqS (NbtProbeLog.Tag, "NBTExplorer", "тег лога не изменился (эталон S6)");

            // ---- сквозной сценарий: числа в строке равны измеренным числам модели ----
            string levelPath = TempCopy (LevelRel, "format-level");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelPath);
            DataNode inv = Walk (doc, "Data", "Player", "Inventory");
            NbtClearLogic.ClearOp op;
            int removed;
            int remaining;
            NbtClearLogic.TryClear (inv, out op, out removed, out remaining);
            string realLine = LoggedEmit (delegate {
                NbtProbeLog.Clear (NbtClearLogic.NodePathText (inv), NbtClearLogic.TagCountOf (inv),
                                   remaining, op == NbtClearLogic.ClearOp.Applied, NbtClearLogic.ErrorToken (op));
            });
            EqS (realLine, "NBTE-CLEAR /level.dat/Data/Player/Inventory old=0 new=0 result=fail error=alreadyempty",
                 "строка, собранная ИЗ ФАКТИЧЕСКИХ чисел модели, совпадает с эталоном AlreadyEmpty");

            DataNode pos = Walk (doc, "Data", "Player", "Pos");
            int oldCount = NbtClearLogic.TagCountOf (pos);
            List<string> pair = LoggedAll (delegate {
                bool applied = NbtClearLogic.TryClear (pos, out op, out removed, out remaining);
                NbtProbeLog.Clear (NbtClearLogic.NodePathText (pos), oldCount, remaining, applied, NbtClearLogic.ErrorToken (op));
                NbtProbeLog.Tree ("/level.dat", 0, 0, 0);
            });
            EqI (pair.Count, 2, "операция + пересборка дерева = ровно две строки (печататель не дублирует)");
            EqI (CountWith (pair, "NBTE-CLEAR"), 1, "ровно одна NBTE-CLEAR на операцию");
            EqI (CountWith (pair, "NBTE-TREE"), 1, "ровно одна NBTE-TREE на пересборку (печататель S7 не затронут)");
            if (pair.Count == 2)
                EqS (pair[0], "NBTE-CLEAR /level.dat/Data/Player/Pos old=3 new=0 result=ok",
                     "строка из реального сценария: old=3 new=0 result=ok");
        }

        // ============================================================
        //  СЕКЦИЯ 6. строгость ClearRx и неприкосновенность прежних форматов
        // ============================================================

        private static void StrictFormatChecks ()
        {
            Console.WriteLine ("--- 6. строгость ClearRx: лишние и пропущенные поля, чужой result=, текст вместо токена, похожие префиксы ---");

            string good = "NBTE-CLEAR /level.dat/Data/Player/Pos old=3 new=0 result=ok";

            RxOk (good, NbtProbeLog.ClearRx, "эталон проходит");
            RxOk ("NBTE-CLEAR /x old=-1 new=-1 result=fail error=badarg", NbtProbeLog.ClearRx, "минимальный путь и полный набор полей");
            RxOk ("NBTE-CLEAR - old=-1 new=-1 result=fail error=notfound", NbtProbeLog.ClearRx, "путь-заглушка `-`");
            RxOk ("NBTE-CLEAR /* old=0 new=0 result=fail error=alreadyempty", NbtProbeLog.ClearRx, "путь anonymous-узла `*`");
            RxOk ("NBTE-CLEAR /level.dat/Data/Player/Attributes old=999999 new=0 result=ok", NbtProbeLog.ClearRx,
                  "большие числа принимаются (счётчик не ограничен разрядом)");
            RxOk ("NBTE-CLEAR /r.0.0.mca/0.3/Level/Sections old=5 new=0 result=ok", NbtProbeLog.ClearRx,
                  "путь region-узла с точками в сегментах");

            // пропущенные поля
            RxNo ("NBTE-CLEAR /x result=ok", NbtProbeLog.ClearRx, "пропущены `old=` и `new=` — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 result=ok", NbtProbeLog.ClearRx, "пропущено `new=` — отвергается");
            RxNo ("NBTE-CLEAR /x new=0 result=ok", NbtProbeLog.ClearRx, "пропущено `old=` — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0", NbtProbeLog.ClearRx, "пропущен `result=` — отвергается");
            RxNo ("NBTE-CLEAR old=3 new=0 result=ok", NbtProbeLog.ClearRx, "пропущен путь — отвергается");
            RxNo ("NBTE-CLEAR  old=3 new=0 result=ok", NbtProbeLog.ClearRx, "пустой путь (два пробела) — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=", NbtProbeLog.ClearRx, "пустой `result=` — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok error=", NbtProbeLog.ClearRx, "пустой `error=` — отвергается");
            RxNo ("NBTE-CLEAR /x old= new= result=ok", NbtProbeLog.ClearRx, "пустые числа — отвергаются");

            // лишние поля и порядок
            RxNo (good + " extra=x", NbtProbeLog.ClearRx, "лишнее поле в конце — отвергается");
            RxNo ("NBTE-CLEAR /x dir=up old=3 new=0 result=ok", NbtProbeLog.ClearRx,
                  "поле `dir=` (формат S12a) в строке очистки — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok dir=up", NbtProbeLog.ClearRx, "лишнее `dir=` в конце — отвергается");
            RxNo ("NBTE-CLEAR /x new=0 old=3 result=ok", NbtProbeLog.ClearRx, "переставленные поля — отвергаются");
            RxNo ("NBTE-CLEAR /x  old=3 new=0 result=ok", NbtProbeLog.ClearRx, "двойной пробел — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok ", NbtProbeLog.ClearRx, "пробел в конце строки — отвергается");
            RxNo (" NBTE-CLEAR /x old=3 new=0 result=ok", NbtProbeLog.ClearRx, "пробел в начале строки — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok error=not clearable", NbtProbeLog.ClearRx,
                  "пробел в `error=` (не санитизированный текст) — отвергается");

            // чужие значения result= и токенов
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=success", NbtProbeLog.ClearRx, "чужое значение `result=` — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=OK", NbtProbeLog.ClearRx, "регистр `result=` значим");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=cancel", NbtProbeLog.ClearRx,
                  "токена `cancel` у формата очистки НЕТ (окошка подтверждения в этой подфазе нет)")
            ;
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=partial", NbtProbeLog.ClearRx, "токена `partial` нет (групповой операции нет)")
            ;
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=fail error=NotClearable", NbtProbeLog.ClearRx,
                  "Верхний регистр в токене отказа — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=fail error=not-clearable", NbtProbeLog.ClearRx,
                  "дефис в токене — отвергается (алфавит `[a-z]+`)");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=fail error=not_clearable", NbtProbeLog.ClearRx,
                  "подчёркивание в токене — отвергается");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=fail error=err42", NbtProbeLog.ClearRx,
                  "цифры в токене — отвергаются");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=fail error=notclearable!", NbtProbeLog.ClearRx,
                  "небуквенный символ в конце токена — отвергается");
            RxNo ("NBTE-CLEAR /x old=+3 new=0 result=ok", NbtProbeLog.ClearRx, "плюс перед числом — отвергается (`-?\\d+`)");
            RxNo ("NBTE-CLEAR /x old=3.0 new=0 result=ok", NbtProbeLog.ClearRx, "дробное число — отвергается");
            RxNo ("NBTE-CLEAR /x old=03 new=0 result=ok new=0", NbtProbeLog.ClearRx, "дублирующее поле — отвергается");

            // похожие префиксы и чужие форматы
            RxNo ("NBTE-CLEARX /x old=3 new=0 result=ok", NbtProbeLog.ClearRx, "префикс `NBTE-CLEARX` отвергается");
            RxNo ("NBTE-CLEE /x old=3 new=0 result=ok", NbtProbeLog.ClearRx, "усечённый префикс отвергается");
            RxNo ("XNBTE-CLEAR /x old=3 new=0 result=ok", NbtProbeLog.ClearRx, "префикс с шумом перед литералом отвергается");
            RxNo ("nbte-clear /x old=3 new=0 result=ok", NbtProbeLog.ClearRx, "нижний регистр литерала отвергается");
            RxNo ("NBTE-MOVE /x old=3 new=0 result=ok", NbtProbeLog.ClearRx, "чужой литерал с полями очистки отвергается");

            // строки очистки НЕ разбираются прежними регэкспами и наоборот
            RxNo (good, NbtProbeLog.MoveRx, "строка NBTE-CLEAR не разбирается `MoveRx` (фазы S12a)");
            RxNo (good, NbtProbeLog.SelectRx, "строка NBTE-CLEAR не разбирается `SelectRx`");
            RxNo (good, NbtProbeLog.BatchDelRx, "строка NBTE-CLEAR не разбирается `BatchDelRx`");
            RxNo (good, NbtProbeLog.DelConfirmRx, "строка NBTE-CLEAR не разбирается `DelConfirmRx`");
            RxNo (good, NbtProbeLog.ConfirmRx, "строка NBTE-CLEAR не разбирается `ConfirmRx`");
            RxNo (good, NbtProbeLog.HexRx, "строка NBTE-CLEAR не разбирается `HexRx`");
            RxNo ("NBTE-MOVE /x dir=up old=1 new=0 result=ok", NbtProbeLog.ClearRx, "строка NBTE-MOVE не разбирается `ClearRx`");
            RxNo ("NBTE-DELETE /x result=ok", NbtProbeLog.ClearRx, "строка NBTE-DELETE не разбирается `ClearRx`");

            // прежние форматы печатаются как прежде (эталонные строки + их же регэкспы)
            string moveLine = LoggedEmit (delegate {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/1", "up", 1, 0, true, null);
            });
            EqS (moveLine, "NBTE-MOVE /level.dat/Data/Player/Pos/1 dir=up old=1 new=0 result=ok",
                 "прежняя строка NBTE-MOVE не изменилась");
            RxOk (moveLine, NbtProbeLog.MoveRx, "NBTE-MOVE по-прежнему проходит `MoveRx`");

            string moveFail = LoggedEmit (delegate {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/0", "up", 0, -1, false, "outrange");
            });
            EqS (moveFail, "NBTE-MOVE /level.dat/Data/Player/Pos/0 dir=up old=0 new=-1 result=fail error=outrange",
                 "прежняя отказная строка NBTE-MOVE не изменилась");

            string delLine = LoggedEmit (delegate {
                NbtProbeLog.Delete ("/level.dat/Data/Player/Pos/0", "ok");
            });
            EqS (delLine, "NBTE-DELETE /level.dat/Data/Player/Pos/0 result=ok", "прежняя строка NBTE-DELETE не изменилась");
            RxOk (delLine, @"^NBTE-DELETE (\S+) result=(ok|cancel|fail)$", "NBTE-DELETE по-прежнему разборен прежним шаблоном");

            string selLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState ("/level.dat", "add", "/level.dat/Data/Player/Pos", 1, "/level.dat/Data/Player/Pos",
                                            "/level.dat/Data/Player/Pos");
            });
            EqS (selLine,
                 "NBTE-SELECT /level.dat action=add node=/level.dat/Data/Player/Pos count=1 "
                 + "primary=/level.dat/Data/Player/Pos paths=/level.dat/Data/Player/Pos",
                 "прежняя строка NBTE-SELECT … action= не изменилась");
            RxOk (selLine, NbtProbeLog.SelectRx, "NBTE-SELECT по-прежнему проходит `SelectRx`");

            string delConfLine = LoggedEmit (delegate {
                NbtProbeLog.DeleteConfirm ("/level.dat", 3, true);
            });
            EqS (delConfLine, "NBTE-DELCONFIRM /level.dat count=3 result=ok", "прежняя строка NBTE-DELCONFIRM не изменилась");
            RxOk (delConfLine, NbtProbeLog.DelConfirmRx, "NBTE-DELCONFIRM по-прежнему проходит `DelConfirmRx`");

            string batchLine = LoggedEmit (delegate {
                NbtProbeLog.BatchDelete ("/level.dat", true, 3, 3, 0, 0, "ok");
            });
            EqS (batchLine, "NBTE-BATCHDEL /level.dat confirm=ok requested=3 deleted=3 failed=0 elided=0 result=ok",
                 "прежняя сводная строка NBTE-BATCHDEL не изменилась");
            RxOk (batchLine, NbtProbeLog.BatchDelRx, "NBTE-BATCHDEL по-прежнему проходит `BatchDelRx`");

            string confLine = LoggedEmit (delegate {
                NbtProbeLog.Confirm ("/level.dat", "openfile", true, true);
            });
            EqS (confLine, "NBTE-CONFIRM /level.dat action=openfile modified=true result=ok",
                 "прежняя строка NBTE-CONFIRM не изменилась");
            RxOk (confLine, NbtProbeLog.ConfirmRx, "NBTE-CONFIRM по-прежнему проходит `ConfirmRx`");

            string hexLine = LoggedEmit (delegate {
                NbtProbeLog.Hex ("/level.dat/Data/blocks", 256, 16, 8, 0, "ok");
            });
            EqS (hexLine, "NBTE-HEX /level.dat/Data/blocks bytes=256 per=16 caret=8 sel=0 result=ok",
                 "прежняя строка NBTE-HEX не изменилась");
            RxOk (hexLine, NbtProbeLog.HexRx, "NBTE-HEX по-прежнему проходит `HexRx`");

            string rulesLine = LoggedEmit (delegate {
                NbtProbeLog.Rules ("/level.dat", "name:Foo", 1, 0, 0, "ok", null);
            });
            RxOk (rulesLine, @"^NBTE-RULES (\S+) expr=(\S+) leaves=(-?\d+) groups=(-?\d+) maxdepth=(-?\d+) result=(ok|error)( error=\S+)?$",
                   "прежний формат NBTE-RULES печатается без изменений: " + Show (rulesLine));

            string searchLine = LoggedEmit (delegate {
                NbtProbeLog.Search ("/level.dat", "name", "Foo", 0, "-", "empty", null);
            });
            RxOk (searchLine, @"^NBTE-SEARCH (\S+) mode=(name|value|rule) query=(\S+) matches=(-?\d+) cursor=(\S+) result=(ok|empty|error)( error=\S+)?$",
                   "прежний формат NBTE-SEARCH печатается без изменений: " + Show (searchLine));

            string treeLine = LoggedEmit (delegate {
                NbtProbeLog.Tree ("/level.dat", 71, 36, 2);
            });
            EqS (treeLine, "NBTE-TREE /level.dat visible=71 expanded=36 maxDepth=2", "прежняя строка NBTE-TREE не изменилась");

            string openLine = LoggedEmit (delegate {
                NbtProbeLog.Opened ("/sdcard/Download/level.dat", Walk (NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "strict-open")), "Data"), 1);
            });
            RxOk (openLine, @"^NBTE-OPEN (.+) node=(\S+) rootChildren=(\d+)$", "прежний формат NBTE-OPEN не изменился: " + Show (openLine));
        }



        // Флаг изменения узла или любого из его (раскрытых) детей.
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
        //  СЕКЦИЯ 7. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 7. дисциплина исходников: литерал NBTE-CLEAR только в NbtProbeLog.cs, чистота NbtClearLogic.cs, проводка S12b-2 в MainActivity.cs и strings.xml ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            Check (projectCs.Length == ProjectCsFiles,
                   "в каталоге проекта ровно " + Num (ProjectCsFiles) + " исходников (NbtClearLogic.cs S12b + NbtTreeMenuLogic.cs S13 + NbtTreeStateLogic.cs S14), факт=" + Num (projectCs.Length));

            string clearText = ReadSource (@"NBTExplorer.Android\NbtClearLogic.cs");
            string clearCode = StripComments (clearText ?? "");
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
            string adapterCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtTreeAdapter.cs") ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (clearText != null, "файл NBTExplorer.Android\\NbtClearLogic.cs существует (новый слой фазы S12b-1)");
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

                if (body.Contains ("NBTE-CLEAR")) {
                    filesWithLiteral++;
                    foundIn += name + " ";
                }
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            EqI (filesWithLiteral, 0, "литерала `NBTE-CLEAR` нет ни в одном другом исходнике проекта (чужие файлы: " + Show (foundIn) + ")");
            Check (logCode.Contains ("NBTE-CLEAR"), "печататель NBTE-CLEAR находится в NbtProbeLog.cs");
            EqI (CountOccurrences (logCode, "NBTE-CLEAR"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал `NBTE-CLEAR` ровно дважды: константа ClearPattern + печататель");
            EqI (CountOccurrences (logCode, "NBTE-CLEAR \" +"), 1,
                 "печатающий литерал формата РОВНО ОДИН (строка не дублируется)");
            EqI (CountOccurrences (clearCode, "NBTE-CLEAR"), 0, "в коде NbtClearLogic.cs литерала формата нет");
            EqI (CountOccurrences (scriptCode, "NBTE-CLEAR"), 0, "в коде NbtEditScript.cs литерала формата нет");
            EqI (CountOccurrences (mainCode, "NBTE-CLEAR"), 0, "в коде MainActivity.cs литерала формата нет");
            EqI (CountOccurrences (moveCode, "NBTE-CLEAR"), 0, "в коде NbtMoveLogic.cs литерала формата нет");
            EqI (CountOccurrences (batchCode, "NBTE-CLEAR"), 0, "в коде NbtBatchLogic.cs литерала формата нет");
            EqI (CountOccurrences (confirmCode, "NBTE-CLEAR"), 0, "в коде NbtConfirmLogic.cs литерала формата нет");
            EqI (CountOccurrences (hostCode, "NBTE-CLEAR"), 0, "в коде AndroidFormHost.cs литерала формата нет");
            EqI (CountOccurrences (adapterCode, "NBTE-CLEAR"), 0, "в коде NbtTreeAdapter.cs литерала формата нет");

            // прежние литералы не размножены и не удалены
            EqI (CountOccurrences (logCode, "NBTE-MOVE \" +"), 1, "печатающих NBTE-MOVE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-DELETE \" +"), 1, "печатающих NBTE-DELETE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-BATCHDEL \" +"), 1, "печатающих NBTE-BATCHDEL по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-SELECT \" +"), 2, "печатающих NBTE-SELECT по-прежнему два");
            EqI (CountOccurrences (logCode, "NBTE-COLLAPSE \" +"), 1, "прежние форматы S7 на месте");
            EqI (CountOccurrences (logCode, "NBTE-FAIL \" +"), 1, "NBTE-FAIL по-прежнему один");

            // ---- (2) ЧИСТОТА нового слоя ----
            Check (!clearCode.Contains ("Android."), "в КОДЕ NbtClearLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)");
            Check (!clearCode.Contains ("Java."), "в КОДЕ NbtClearLogic.cs нет `Java.`");
            Check (!clearCode.Contains ("System.Drawing"), "в КОДЕ NbtClearLogic.cs нет `System.Drawing`");
            Check (!clearCode.Contains ("Log."), "в КОДЕ NbtClearLogic.cs нет обращений к логгеру (печати нет вовсе)");
            Check (!clearCode.Contains ("Console."), "в КОДЕ NbtClearLogic.cs нет прямой печати");
            Check (!clearCode.Contains ("System.IO"), "в КОДЕ NbtClearLogic.cs нет файлового доступа");
            Check (!clearCode.Contains ("NBTE-"), "в КОДЕ NbtClearLogic.cs нет литералов logcat-форматов");
            Check (!clearCode.Contains ("AndroidX"), "в КОДЕ NbtClearLogic.cs нет AndroidX");
            EqI (CountOccurrences (clearCode, "using "), 2, "у слоя ровно два using: System и NBTExplorer.Model");
            Check (clearCode.Contains ("using NBTExplorer.Model;"), "слой работает только с платформо-независимой моделью");

            Check (clearCode.Contains ("enum ClearOp"), "объявлен `enum ClearOp`");
            string[] opNames = new string[] { "Applied", "AlreadyEmpty", "NotClearable", "NodeNotFound", "InvalidArgument" };
            for (int i = 0; i < opNames.Length; i++)
                Check (clearCode.Contains (opNames[i]), "в слое есть исход `" + opNames[i] + "`");
            Check (clearCode.Contains ("public static bool IsClearable (DataNode node)"),
                   "подпись предиката `IsClearable (DataNode)` — как в ТЗ");
            Check (clearCode.Contains ("public static bool TryClear (DataNode node, out ClearOp op, out int removed)"),
                   "подпись исполнителя `TryClear (DataNode, out ClearOp, out int)` — как в ТЗ");
            Check (clearCode.Contains ("public static bool TryClearByPath (DataNode docRoot, string path, out ClearOp op, out int removed)"),
                   "подпись входа `TryClearByPath (DataNode, string, out ClearOp, out int)` — как в ТЗ");
            // ФАКТИЧЕСКИЙ исходник слоя (`NbtClearLogic.cs:265`): вызов записан как `container.Clear();`
            // без пробела перед скобкой — эталон снят с реального текста, смысл тот же: единственный
            // исполнитель мутации — модель, слой ничего не «доделывает» за неё.
            Check (clearCode.Contains ("container.Clear();"),
                   "мутацию выполняет модель (`Clear ()` узла), а не слой: в КОДЕ есть вызов `container.Clear();`");
            EqI (CountOccurrences (clearCode, "container.Clear();"), 1,
                 "вызов `container.Clear();` в КОДЕ слоя ровно ОДИН (больше мутаций у слоя нет)");
            Check (clearCode.Contains ("TagDataNode.Container") && clearCode.Contains ("IsOrderedContainer"),
                   "признак очищаемости построен на публичных признаках модели, а не на имени класса");
            Check (!clearCode.Contains ("is TagListDataNode") && !clearCode.Contains ("as TagListDataNode"),
                   "слой НЕ завязан на ИМЯ класса TagListDataNode (проверяются признаки модели)");
            Check (clearCode.Contains ("NbtEditScript.FindByPath"),
                   "разыменование пути идёт общим `NbtEditScript.FindByPath` (обязательный Expand)");
            Check (!clearCode.Contains ("IsDataModified") && !clearCode.Contains ("IsModified = "),
                   "слой НЕ выставляет флаги изменения сам (это делает модель в `TagListDataNode.cs:115`)");
            Check (!clearCode.Contains ("Nodes.Clear") && !clearCode.Contains ("Tag.Clear"),
                   "слой НЕ лезет внутрь структуры узла — только вызов `Clear ()` модели");
            Check (clearCode.Contains ("NoCount = -1"), "служебное «числа нет» = -1 объявлено в слое");

            // ---- (3) комментарии слоя: русские и со ссылками на модель (текстовая дисциплина) ----
            Check (clearText != null && clearText.Contains ("TagListDataNode.cs:107-116"),
                   "в комментариях есть отсылка к `TagListDataNode.cs:107-116` (единственный реальный `Clear ()`)");
            Check (clearText != null && clearText.Contains ("TagDataNode.cs:48-49"),
                   "в комментариях есть отсылка к `TagDataNode.cs:48-49` (базовый no-op)");
            Check (clearText != null && clearText.Contains ("DataNodeCollection.cs:91-98"),
                   "в комментариях есть отсылка к `DataNodeCollection.cs:91-98` (открепление детей)");
            Check (clearText != null && clearText.Contains ("Android-дополнение"),
                   "в комментариях зафиксировано, что операции на десктопе нет (Android-дополнение)");
            Check (clearText != null && Regex.IsMatch (clearText, @"[а-яА-Я]"), "комментарии слоя — на русском");

            // Языковая дисциплина комментариев измеряется ЧЕСТНО: считаем ВСЕ полнострачные
            // комментарии слоя и делим их на «с кириллицей» и «без кириллицы». Без кириллицы в слое
            // заведомо только декоративные разделители (`// ====`, пустые `//`) и строки-цитаты с
            // идентификаторами и путями модели (`TagListDataNode.cs:107-116`, `Nodes.Clear();` и т.п.),
            // поэтому корректная метрика — ДОЛЯ строк с кириллицей, а не абсолютный лимит.
            // Порог 50% зафиксирован по измеренному значению (145 из 189 = 76%), а не на глаз.
            int commentAll = 0;
            int commentCyrillic = 0;
            int commentNoCyrillic = 0;
            int commentDecor = 0;

            foreach (string line in LinesOf (clearText ?? "")) {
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
            EqI (commentAll, ClearCommentLines, "полнострачных комментариев в слое (эталон ИЗМЕРЕН)");
            EqI (commentCyrillic, ClearCommentCyrillic, "из них строк С кириллицей (эталон ИЗМЕРЕН)");
            EqI (commentNoCyrillic, ClearCommentLatin,
                 "из них строк БЕЗ кириллицы: только разделители и цитаты идентификаторов/путей модели (эталон ИЗМЕРЕН)");
            Check (commentDecor <= commentNoCyrillic,
                   "все декоративные разделители (`// ====` и пустые `//`) учтены среди строк без кириллицы: "
                   + Num (commentDecor) + " из " + Num (commentNoCyrillic));
            EqI (commentDecor, ClearCommentDecor, "декоративных разделителей и пустых `//` в слое (эталон ИЗМЕРЕН)");
            EqI (commentNoCyrillic - commentDecor, ClearCommentQuote,
                 "строк-цитат кода модели и идентификаторов без кириллицы (эталон ИЗМЕРЕН): остальной текст комментариев — русский");

            // ---- (4) эталонные размеры изменённых и новых файлов ПОСЛЕ правок ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtClearLogic.cs")), ClearBytes,
                 "NbtClearLogic.cs побайтовый размер " + Num (ClearBytes) + " B (эталон после S12b-1)");
            EqI (LinesOf (clearText ?? "").Length, ClearLines + 1,
                 "NbtClearLogic.cs: строк " + Num (ClearLines) + " (эталон после S12b-1)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (эталон после добавления формата S14; S12b-формат не менялся)");
            EqI (LinesOf (logText ?? "").Length, ProbeLogLines + 1,
                 "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (эталон после добавления формата S14; S12b-формат не менялся)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (эталон после добавления вида clearlist)");
            EqI (LinesOf (scriptText ?? "").Length, ScriptLines + 1,
                 "NbtEditScript.cs: строк " + Num (ScriptLines) + " (эталон после добавления вида clearlist)");
            Check ((clearText ?? "").Replace ("\r\n", "\n") == (clearText ?? ""), "NbtClearLogic.cs — только LF");
            Check ((logText ?? "").Replace ("\r\n", "\n") == (logText ?? ""), "NbtProbeLog.cs — только LF");
            Check ((scriptText ?? "").Replace ("\r\n", "\n") == (scriptText ?? ""), "NbtEditScript.cs — только LF");

            // ---- (5) новый вид в скриптовом слое ----
            Check (scriptCode.Contains ("public static readonly string[] ClearKinds"), "список `ClearKinds` объявлен ОТДЕЛЬНЫМ списком");
            Check (scriptCode.Contains ("\"clearlist\","), "вид `clearlist` объявлен литеральной строкой");
            Check (scriptCode.Contains ("public static bool IsClearKind (string kind)"), "IsClearKind объявлен");
            Check (scriptCode.Contains ("foreach (string known in ClearKinds)"), "IsClearKind перебирает именно ClearKinds");
            Check (scriptCode.Contains ("case \"clearlist\":"), "разбор знает новый вид (иначе он ушёл бы в `default` без пути)");
            Check (scriptCode.Contains ("public static readonly string[] AllKinds"), "полный whitelist AllKinds на месте");
            Check (scriptCode.Contains ("foreach (string known in AllKinds)"), "IsKnownKind проверяет ПОЛНЫЙ список");
            Check (scriptCode.Contains ("\"edit\", \"rename\", \"create\", \"delete\", \"copy\", \"cut\", \"paste\", \"save\","),
                   "базовый перечень KnownKinds (эталон s8probe) не изменён");
            EqI (CountOccurrences (scriptCode, "\"clearlist\""), 3,
                 "вид `clearlist` в коде разбора: ClearKinds + AllKinds + case (дублей нет)");
            EqI (CountOccurrences (scriptCode, "\"moveup\""), 4, "вид `moveup` по-прежнему в четырёх местах (S12a не затронут)");
            EqI (CountOccurrences (scriptCode, "NbtProbeLog"), 0, "скриптовый слой ничего не печатает");
            EqI (CountOccurrences (scriptCode, "NBTE-"), 0, "в скриптовом слое нет литералов формата");
            EqI (CountOccurrences (scriptCode, "NbtClearLogic"), 0,
                 "разбор НЕ зависит от нового слоя (тот же мотив, что у литералов смещений в `MoveOffsetOf`)");

            // ---- (6) новый слой подключён к Android-проекту и пакетов нет ----
            Check (csproj.Contains ("ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная зависимость Android-проекта — ProjectReference на NBTModel");
            EqI (CountOccurrences (csproj, "PackageReference"), 0, "в Android-проекте нет PackageReference (офлайн-кэш, report.md §3)");
            Check (!csproj.Contains ("<Compile"), "Android-проект подключает .cs глобом SDK: новый файл входит в сборку без правки csproj");
            Check (File.Exists (RepoPath ("NBTExplorer.Android", "NbtClearLogic.cs")),
                   "NbtClearLogic.cs лежит в каталоге проекта (то есть входит в глоб SDK и в APK)");

            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s12bprobe\s12bprobe.csproj") ?? "");
            Check (probeCsproj.Contains ("NbtClearLogic.cs"), "s12bprobe подключает NbtClearLogic.cs (тот же исходник, что и APK)")
            ;
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s12bprobe подключает NbtProbeLog.cs (настоящий печататель)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s12bprobe подключает NbtEditScript.cs (разбор `nbte-act`)");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда нет PackageReference");

            // ---- (7) проводка S12b-2 в MainActivity.cs и strings.xml ВЫПОЛНЕНА ----
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + Num (MainActivityLines) + " (эталон ПОСЛЕ проводки S20; проводка S12b-2 сохранена)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainActivityBytes) + " B (эталон ПОСЛЕ проводки S20; проводка S12b-2 сохранена)");
            EqI (CountOccurrences (mainCode, "clearlist"), 2,
                 "в MainActivity.cs вид `clearlist` РОВНО дважды: RunModelAction кнопки + case диспетчера");
            EqI (CountOccurrences (mainCode, "ClearListCore"), 3,
                 "ядра `ClearListCore` в активности ТРИ места: определение + DoClearList + диспетчер");
            EqI (CountOccurrences (mainCode, "NbtClearLogic"), 6,
                 "слой очистки в активности: IsClearable + ClearOp + TryClear + ErrorToken + ErrorText + OpToken");
            EqI (CountOccurrences (mainCode, "MoveNodeCore ("), 6,
                 "проводка S12a в MainActivity сохранена + два вызова из диалога меню `Move Up`/`Move Down` (S13)");

            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ проводки S20: +1 запись `act_refresh`)");
            EqI (LinesOf (strings ?? "").Length, StringsLines + 1, "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ проводки S20)");
            Check (strings != null && strings.Contains ("Move up") && strings.Contains ("Move down"),
                   "прежние подписи S12a в ресурсах на месте");
            Check (strings != null && strings.Contains ("Clear list"),
                   "ресурсная подпись кнопки очистки `Clear list` добавлена (S12b-2)");

            // ---- (8) модель не правилась (текстовая сверка эталонных мест) ----
            string tagList = ReadSource (@"NBTModel\Data\Nodes\TagListDataNode.cs");
            string tagNode = ReadSource (@"NBTModel\Data\Nodes\TagDataNode.cs");
            string dataNode = ReadSource (@"NBTModel\Data\Nodes\DataNode.cs");
            EqI (LinesOf (tagList ?? "").Length, TagListDataNodeLines + 1,
                 "TagListDataNode.cs: строк " + Num (TagListDataNodeLines) + " (модель не менялась)");
            EqI (LinesOf (tagNode ?? "").Length, TagDataNodeLines + 1, "TagDataNode.cs: строк " + Num (TagDataNodeLines) + " (модель не менялась)");
            EqI (LinesOf (dataNode ?? "").Length, DataNodeLines + 1, "DataNode.cs: строк " + Num (DataNodeLines) + " (модель не менялась)");
            Check (tagList != null && tagList.Contains ("public override void Clear ()"),
                   "у модели по-прежнему есть override `Clear ()`");
            Check (tagList != null && tagList.Contains ("IsDataModified = true;"), "override помечает узел сам (`IsDataModified`)");
            Check (tagNode != null && tagNode.Contains ("public virtual void Clear ()"),
                   "базовое объявление `virtual void Clear ()` в TagDataNode.cs на месте");
            Check (tagList != null && tagList.Contains ("public override bool IsOrderedContainer"),
                   "признак упорядоченности списка в модели на месте");

            int modelCs = 0;
            int modelClearOverrides = 0;
            foreach (string path in Directory.GetFiles (RepoPath ("NBTModel"), "*.cs", SearchOption.AllDirectories)) {
                string body = StripComments (File.ReadAllText (path));
                modelCs++;

                if (body.Contains ("override void Clear ()"))
                    modelClearOverrides++;
            }
            Check (modelCs >= 40, "просмотрено исходников модели: " + Num (modelCs));
            EqI (modelClearOverrides, 1, "override `Clear ()` во всей модели РОВНО ОДИН (замерено динамически)");
        }

        // ============================================================
        //  СЕКЦИЯ 8. артефакты модели
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 8. эталонные sha256 NBTModel.dll (модель не менялась) ---");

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
        //  СЕКЦИЯ 9. неизменность исходных фикстур
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                   long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 9. побайтовая неизменность исходных фикстур после прогона ---");

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s12bwork)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s12bwork")),
                   "временный каталог прогона лежит в .tmp\\s12bwork: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s12bwork", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s12bprobe: очистка TAG_List (чистый слой NbtClearLogic + формат NBTE-CLEAR + разбор clearlist:)");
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
            ClearOpChecks ();
            ModelBehaviorChecks ();
            ScriptParseChecks ();
            FormatChecks ();
            StrictFormatChecks ();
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




