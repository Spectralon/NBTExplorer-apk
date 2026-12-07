using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer.Android;
using NBTExplorer.Model;
using NBTModel.Interop;
using Substrate.Nbt;

namespace S11BProbe
{
    // Headless-проверка фазы S11b: множественный выбор и пакетное удаление с подтверждением.
    //
    // ЭТАЛОН переноса — десктоп (только чтение, десктоп не правится):
    //   `NBTExplorer\Controllers\NodeTreeController.cs:350-356`  `DeleteSelection ()`
    //   `:299-324`   `private bool DeleteNode (IList<TreeNode> nodes)` — гейт + `ElideChildren` + цикл
    //   `:996-1000`  `Predicates.DeleteNodePred`
    //   `:1053-1065` `CanOperateOnSelection` / `CanOperateOnNodes`
    //   `:1067-1094` `CanOperateOnNodesEx` — пересечение `caps &=`, смешивание `ElideChildren`,
    //                `nodes.Count > 1 && !SufficientCapabilities (nodes, caps)`
    //   `:1096-1117` `ElideChildren`, `:1119-1132` `CommonContainer`, `:1134-1147` `CommonType`,
    //   `:1149-1165` `SufficientCapabilities`
    // Модель (`NBTModel/**`) НЕ правится ни строкой; это отдельно доказывают эталонные sha256
    // `NBTModel.dll` (секция 13). Синтетические узлы этого зонда — ТОЛЬКО наследники `DataNode`
    // внутри зонда: они нужны, чтобы увидеть ветки гейта, которые на реальных узлах модели
    // недостижимы (в `NBTModel/**` `DeleteNodeCapabilities` не переопределён ни разу).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s11bwork\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 14).
    //
    // НЕ ПОКРЫВАЕТСЯ ЭТОЙ ФАЗОЙ (осознанно): живой диалог `AndroidFormHost.ConfirmDelete` (нужен
    // Android: окно, кнопки `Yes`/`No`, «назад», `Abandon ()`) и обвязка `MainActivity` — они
    // проверяются текстовой дисциплиной (секция 12) и смоуком на устройстве.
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

        // ---- канон текстов подтверждения удаления (Android-дополнение, на десктопе их нет) ----
        private const string DelTitle = "Confirm Delete";
        private const string DelSingle = "Delete the selected tag?";
        private const string DelPlural = "Delete the {0} selected tags?";

        // ---- алфавиты новых строк формата ----
        private static readonly string[] SelOps = new string[] {
            "add", "remove", "toggle", "clear", "primary",
        };

        private static readonly string[] BatchResults = new string[] {
            "ok", "partial", "cancel", "fail",
        };

        private static readonly string[] ForeignSelOps = new string[] {
            "", " ", "insert", "unselect", "ADD", "Toggle", "clearall", "add remove", "delete", null,
        };

        private static readonly string[] ForeignResults = new string[] {
            "", " ", "yes", "no", "accepted", "denied", "OK", "cancelled", "ok ", null,
        };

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

        private static void EqB (bool actual, bool expected, string what)
        {
            Check (actual == expected, what + "  [ожидалось=" + (expected ? "true" : "false")
                                          + " факт=" + (actual ? "true" : "false") + "]");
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

        // Число совпадений РЕГЭКСПА по тексту (нужно для «имя переименовано полностью»: подстрока
        // `SetPrimary` живёт внутри `TrySetPrimary`, поэтому обычного CountOccurrences мало).
        private static int CountRegexMatches (string text, string pattern)
        {
            return Regex.Matches (text ?? "", pattern).Count;
        }

        // Снять комментарии: запретительные проверки обязаны смотреть на КОД, а не на комментарии,
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe и s11probe).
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

        // Строки исходника нумерованные (1-based) — для проверок «что и на какой строке».
        private static string[] LinesOf (string text)
        {
            return (text ?? "").Replace ("\r\n", "\n").Split ('\n');
        }

        // Номер строки (1-based), где впервые встречается `needle`, либо -1.
        private static int LineOf (string text, string needle)
        {
            string[] lines = LinesOf (text);

            for (int i = 0; i < lines.Length; i++) {
                if (lines[i].IndexOf (needle, StringComparison.Ordinal) >= 0)
                    return i + 1;
            }

            return -1;
        }

        // Все номера строк (1-based), где встречается `needle`.
        private static List<int> LinesWith (string text, string needle)
        {
            List<int> found = new List<int> ();
            string[] lines = LinesOf (text);

            for (int i = 0; i < lines.Length; i++) {
                if (lines[i].IndexOf (needle, StringComparison.Ordinal) >= 0)
                    found.Add (i + 1);
            }

            return found;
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

        private static void RxOk (string line, string pattern, string what)
        {
            Check (Regex.IsMatch (line ?? "", pattern), what);
        }

        private static void RxNo (string line, string pattern, string what)
        {
            Check (!Regex.IsMatch (line ?? "", pattern), what);
        }

        private static void RxNo (string line, Regex rx, string what)
        {
            Check (!rx.IsMatch (line ?? ""), what);
        }

        // Разбор строки ЭТАЛОННЫМ регэкспом печатателя: имя группы -> значение.
        private static string Group (string line, Regex rx, string name)
        {
            Match m = rx.Match (line ?? "");

            return m.Success ? m.Groups[name].Value : null;
        }

        // ============================================================
        //  инфраструктура: репозиторий, временный каталог, фикстуры, модель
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

        private static long SizeOf (string path)
        {
            return File.Exists (path) ? new FileInfo (path).Length : -1;
        }

        // Хеш файла, который ДЕРЖИТ ОТКРЫТЫМ модель region-файла (`RegionFile` не закрывает
        // handle до `Release`). Обычный `File.OpenRead` на таком файле падает по sharing
        // violation, поэтому здесь явный `FileShare.ReadWrite | Delete`; при неудаче возвращается
        // null, и проверка формулируется честнее (сравнение по числа чанков после перечитывания).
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

        // Тег-корень открытого NBT-файла: единственный compound-ребёнок (`Data` у level.dat) — та же
        // семантика, что у `NbtDocumentOpener.ResolveTagsRoot`.
        private static DataNode TagsRoot (DataNode doc)
        {
            doc.Expand ();

            if (doc.Nodes.Count == 1) {
                IList<DataNode> list = doc.Nodes;
                TagCompoundDataNode only = list[0] as TagCompoundDataNode;
                if (only != null)
                    return only;
            }

            return doc;
        }

        private static DataNode ChildByName (DataNode parent, string name)
        {
            if (parent == null)
                return null;

            parent.Expand ();

            foreach (DataNode child in parent.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag != null && tag.NodeName == name)
                    return child;
            }

            return null;
        }

        // Порядок детей compound-узла (имена) — ровно в том виде, в каком их обходит модель.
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

        // Список путей узлов (снимок ДО мутаций: удалённый узел теряет `Parent`, а значит и путь).
        private static List<string> PathsOf (IEnumerable<DataNode> nodes)
        {
            List<string> paths = new List<string> ();

            foreach (DataNode node in nodes)
                paths.Add ((node != null) ? node.NodePath : "-");

            return paths;
        }

        // Имя типа тега — тот же источник, что у `MainActivity.TagTypeNameOf` (поле `type=` строк
        // `NBTE-CLIP`/`NBTE-CREATE`): `TagNode.GetTagType()`, для не-теговых узлов `-`.
        private static string TagTypeOf (DataNode node)
        {
            TagDataNode tag = node as TagDataNode;

            if (tag != null && tag.Tag != null)
                return tag.Tag.GetTagType ().ToString ();

            return "-";
        }

        // ---- «форма» зонда: делегаты модели нужны, чтобы поднимать IsModified штатной правкой ----
        private static string _formText = "";

        private static void InstallFormDelegates ()
        {
            _formText = "";

            FormRegistry.EditTagScalar = delegate (TagScalarFormData data) {
                if (data == null || data.Tag == null)
                    return false;

                string error;
                return NbtEditLogic.TryParseScalar (data.Tag, _formText, out error);
            };

            FormRegistry.EditString = delegate (StringFormData data) {
                if (data == null)
                    return false;

                data.Value = (_formText ?? "").Trim ();
                return true;
            };

            FormRegistry.RenameTag = null;
            FormRegistry.EditByteArray = null;
            FormRegistry.CreateNode = null;
            FormRegistry.MessageBox = delegate (string message) { };
        }

        private static void ClearFormDelegates ()
        {
            FormRegistry.EditTagScalar = null;
            FormRegistry.EditString = null;
            FormRegistry.RenameTag = null;
            FormRegistry.EditByteArray = null;
            FormRegistry.CreateNode = null;
            FormRegistry.MessageBox = null;
        }

        private static bool HasMember (Type t, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic
                                       | BindingFlags.Instance | BindingFlags.Static;

            try {
                if (t.GetProperty (name, flags) != null)
                    return true;

                if (t.GetMethod (name, flags) != null)
                    return true;

                if (t.GetField (name, flags) != null)
                    return true;

                // вложенные типы (NbtSelection, DeletePlan, EditAction) — тоже члены класса
                if (t.GetNestedType (name, flags) != null)
                    return true;
            } catch (AmbiguousMatchException) {
                // перегруженные методы (BuildDeletePlan: по NbtSelection и по перечню путей) —
                // это тоже «член существует», причём именно как пара вариантов из ТЗ
                return true;
            }

            return false;
        }

        // ============================================================
        //  синтетический узел (ТОЛЬКО внутри зонда: NBTModel/** не правится)
        // ============================================================
        //
        // Нужен, чтобы увидеть ветки группового гейта, которые на узлах модели недостижимы:
        // `DeleteNodeCapabilities` в `NBTModel/**` переопределён НОЛЬ раз, то есть каждый реальный
        // узел даёт `MultiMixedType | ElideChildren`, и флаги группы всегда пересекаются в `All`.
        // Проверяется при этом НАСТОЯЩИЙ порт десктопной логики, а не его копия: `CapNode` проходит
        // через `NbtBatchLogic.CanOperateOnNodesEx` так же, как узел десктопа через оригинал.
        private sealed class CapNode : DataNode
        {
            private readonly GroupCapabilities _caps;
            private readonly bool _canDelete;
            private readonly string _name;

            public CapNode (string name, GroupCapabilities caps, bool canDelete)
            {
                _name = name;
                _caps = caps;
                _canDelete = canDelete;
            }

            public override string NodeName {
                get { return _name; }
            }

            public override GroupCapabilities DeleteNodeCapabilities {
                get { return _caps; }
            }

            public override bool CanDeleteNode {
                get { return _canDelete; }
            }
        }

        // ---- клипборд-контроллер зонда (ТОЛЬКО внутри зонда) ----
        //
        // Нужен, чтобы `TagDataNode.CutNode ()` отработал ШТАТНО: без контроллера модель молча
        // ничего не сохраняет (`NBTModel\Interop\NbtClipboardController.cs:36-41`), и тогда нельзя
        // показать ключевую легаси-асимметрию — тег, попавший в буфер, сохраняет ИМЯ, а сам
        // откреплённый узел его теряет.
        private sealed class ProbeClipboard : INbtClipboardController
        {
            private NbtClipboardData _data;

            public bool ContainsData {
                get { return _data != null; }
            }

            public void CopyToClipboard (NbtClipboardData data)
            {
                _data = data;
            }

            public NbtClipboardData CopyFromClipboard ()
            {
                return _data;
            }
        }

        private static List<DataNode> NodesOf (params DataNode[] nodes)
        {
            return new List<DataNode> (nodes);
        }

        // Тестовая цепочка: parent → child (модельный обход родителя обязателен, `Nodes` — это
        // `IList<DataNode>`, который сам проставляет `Parent`).
        private static DataNode Attach (DataNode parent, DataNode child)
        {
            parent.Nodes.Add (child);

            return child;
        }

        // ============================================================
        //  1. Канон текстов подтверждения удаления + доказательство, что десктоп вопроса не задаёт
        // ============================================================

        private static void DeleteTextCanonChecks ()
        {
            Console.WriteLine ("--- 1. канон текстов подтверждения удаления (Android-дополнение) и сверка швов десктопа ---");

            EqS (NbtBatchLogic.DeleteTitle, DelTitle, "заголовок окна = `Confirm Delete`");
            EqS (NbtBatchLogic.DeleteSingleMessage, DelSingle, "одиночный вопрос = `Delete the selected tag?`");
            EqS (NbtBatchLogic.DeletePluralFormat, DelPlural, "множественный вопрос = `Delete the {0} selected tags?`");

            EqS (NbtBatchLogic.DeleteMessage (1), "Delete the selected tag?", "DeleteMessage(1) — единственное число БЕЗ счётчика");
            EqS (NbtBatchLogic.DeleteMessage (2), "Delete the 2 selected tags?", "DeleteMessage(2) — множественное число с числом 2");
            EqS (NbtBatchLogic.DeleteMessage (3), "Delete the 3 selected tags?", "DeleteMessage(3)");
            EqS (NbtBatchLogic.DeleteMessage (11), "Delete the 11 selected tags?", "DeleteMessage(11) — счётчик десятичный");
            EqS (NbtBatchLogic.DeleteMessage (1234), "Delete the 1234 selected tags?", "DeleteMessage(1234) — разделителей тысяч НЕТ (инвариантная культура)");
            EqS (NbtBatchLogic.DeleteMessage (0), null, "DeleteMessage(0) = null: спрашивать не о чём, окна показывать нельзя");
            EqS (NbtBatchLogic.DeleteMessage (-1), null, "DeleteMessage(-1) = null: отрицательное число — не вопрос, а ошибка вызывающей стороны");

            Check (NbtBatchLogic.DeleteMessage (2).EndsWith ("?", StringComparison.Ordinal), "вопрос заканчивается знаком вопроса");
            Check (NbtBatchLogic.DeleteMessage (7).StartsWith ("Delete the ", StringComparison.Ordinal), "вопрос начинается с `Delete the `");
            EqI (CountChar (NbtBatchLogic.DeleteMessage (7), ' '), 4, "в вопросе про 7 тегов ровно четыре пробела (`Delete the 7 selected tags?`)");
            EqI (CountOccurrences (NbtBatchLogic.DeletePluralFormat, "{0}"), 1, "в шаблоне РОВНО один подстановочный маркер `{0}`");

            // инвариантность культуры: счётчик не должен получать разделители групп в другой локали
            CultureInfo saved = CultureInfo.CurrentCulture;

            try {
                CultureInfo.CurrentCulture = new CultureInfo ("ru-RU");
                EqS (NbtBatchLogic.DeleteMessage (1234), "Delete the 1234 selected tags?",
                     "в русской культуре счётчик всё равно `1234` (без неразрывного разделителя тысяч)");

                CultureInfo.CurrentCulture = new CultureInfo ("en-US");
                EqS (NbtBatchLogic.DeleteMessage (1234), "Delete the 1234 selected tags?",
                     "в en-US тоже без разделителя (CultureInfo.InvariantCulture внутри)");
            } catch (Exception e) {
                Check (false, "смена культуры процесса не удалась: " + e.GetType ().Name);
            } finally {
                CultureInfo.CurrentCulture = saved;
            }

            // Десктоп: подтверждения удаления НЕТ вовсе. Доказательство — текстовый разбор шва
            // `DeleteSelection ()` → `DeleteNode (IList<TreeNode>)`: там нет ни MessageBox, ни Confirm.
            string desk = File.ReadAllText (RepoPath ("NBTExplorer", "Controllers", "NodeTreeController.cs"));
            int start = LineOf (desk, "public void DeleteSelection ()");
            int single = LineOf (desk, "private bool DeleteNode (IList<TreeNode> nodes)");
            int nextMember = LineOf (desk, "private bool RemoveNodeFromSelection (TreeNode node)");

            Check (start > 0, "десктопный `DeleteSelection ()` найден (строка " + Num (start) + ", ожидается 350)");
            EqI (start, 350, "шов десктопа `DeleteSelection ()` стоит на строке 350");
            Check (single > 0, "десктопный `DeleteNode (IList<TreeNode>)` найден (строка " + Num (single) + ", ожидается 299)");
            EqI (single, 299, "шов десктопа `DeleteNode (IList<TreeNode>)` стоит на строке 299");

            string[] deskLines = LinesOf (desk);
            string deleteSelection = (start > 0 && start + 6 <= deskLines.Length)
                ? string.Join ("\n", deskLines, start - 1, 7)
                : "";
            string deleteNodeBody = (single > 0 && nextMember > single)
                ? string.Join ("\n", deskLines, single - 1, nextMember - single + 1)
                : "";

            Check (deleteSelection.Contains ("DeleteNode(_multiTree.SelectedNodes)"),
                   "десктоп удаляет ВЕСЬ набор `SelectedNodes` (мультиселект существует и на десктопе)");
            Check (!deleteSelection.Contains ("Confirm") && !deleteSelection.Contains ("MessageBox"),
                   "в `DeleteSelection ()` НЕТ подтверждения: окно `Confirm Delete` — Android-дополнение, а не паритет");
            Check (!deleteNodeBody.Contains ("Confirm") && !deleteNodeBody.Contains ("MessageBox")
                          && !deleteNodeBody.Contains ("ShowDialog"),
                   "в `DeleteNode (IList<TreeNode>)` НЕТ подтверждения и нет диалога — цикл удаления начинается сразу после гейта");

            Check (deleteNodeBody.Contains ("if (!CanOperateOnNodesEx(nodes, Predicates.DeleteNodePred, out elideChildren))"),
                   "гейт группы в десктопной цепочке — `CanOperateOnNodesEx (…, Predicates.DeleteNodePred, out elideChildren)`");
            Check (deleteNodeBody.Contains ("if (elideChildren == true)") && deleteNodeBody.Contains ("nodes = ElideChildren(nodes)"),
                   "схлопывание детей применяется ТОЛЬКО при `elideChildren == true` (строки 305-306)");
            Check (deleteNodeBody.Contains ("dataNode.DeleteNode()") && deleteNodeBody.Contains ("UpdateNodeText(node.Parent)"),
                   "цикл удаления: `DeleteNode()` + обновление текста родителя (роль этого шага на Android — пересборка списка)");

            EqI (LineOf (desk, "public static bool DeleteNodePred (DataNode dataNode, out GroupCapabilities caps)"), 996,
                 "предикат `DeleteNodePred` — строка 996");
            EqI (LineOf (desk, "private bool CanOperateOnNodesEx (IList<TreeNode> nodes, DataNodePredicate pred, out bool? elideChildren)"), 1067,
                 "`CanOperateOnNodesEx` — строка 1067");
            EqI (LineOf (desk, "private IList<TreeNode> ElideChildren (IList<TreeNode> nodes)"), 1096, "`ElideChildren` — строка 1096");
            EqI (LineOf (desk, "private bool CommonContainer (IEnumerable<TreeNode> nodes)"), 1119, "`CommonContainer` — строка 1119");
            EqI (LineOf (desk, "private bool CommonType (IEnumerable<TreeNode> nodes)"), 1134, "`CommonType` — строка 1134");
            EqI (LineOf (desk, "private bool SufficientCapabilities (IEnumerable<TreeNode> nodes, GroupCapabilities commonCaps)"), 1149,
                 "`SufficientCapabilities` — строка 1149");
            EqI (LineOf (desk, "public bool CanOperateOnSelection (DataNodePredicate pred)"), 1053, "`CanOperateOnSelection` — строка 1053");

            Check (desk.Contains ("caps &= dataCaps;"), "оригинал пересекает флаги группы оператором `caps &= dataCaps;`");
            Check (desk.Contains ("if (nodes.Count > 1 && !SufficientCapabilities(nodes, caps))"),
                   "оригинал зовёт `SufficientCapabilities` ТОЛЬКО при `nodes.Count > 1`");
            Check (desk.Contains ("bool elideChildrenFlag = (dataNode.DeleteNodeCapabilities & GroupCapabilities.ElideChildren) == GroupCapabilities.ElideChildren;"),
                   "оригинал берёт флаг схлопывания из `DeleteNodeCapabilities`, каким бы предикат ни передали (нюанс перенесён)");
            Check (desk.Contains ("if (elideChildren != elideChildrenFlag)") && desk.Contains ("return false;"),
                   "расхождение флага `ElideChildren` внутри одной группы — отказ оригинала");
            Check (desk.Contains ("if (nodes.Contains(parent))"), "оригинал ищет предка среди ВЫБРАННЫХ узлов (`nodes.Contains (parent)`)");

            Console.WriteLine ();
        }

        // ============================================================
        //  2. `NbtSelection`: набор путей, порядок, первичный узел, счётчик
        // ============================================================

        private static void SelectionChecks ()
        {
            Console.WriteLine ("--- 2. NbtSelection: add/remove/toggle/primary/clear, порядок путей, идемпотентность, счётчик ---");

            NbtBatchLogic.NbtSelection s = new NbtBatchLogic.NbtSelection ();

            EqI (s.Count, 0, "пустой набор: Count = 0");
            Check (s.IsEmpty, "пустой набор: IsEmpty = true");
            EqS (s.Primary, null, "пустой набор: Primary = null");
            EqS (s.Describe (), "-", "пустой набор: Describe = `-` (то же значение, что печатает `paths=`)");
            EqI (s.Paths ().Count, 0, "пустой набор: Paths пустой список");
            EqL (s.Version, 0, "пустой набор: счётчик изменений Version = 0");

            // ---- исходы мутаций: ОДИН тип `SelectionOp` вместо булева «да/нет» ----
            //
            // Булев возврат смешивал два РАЗНЫХ смысла («менять нечего» и «такого узла в наборе
            // нет»), и на устройстве это дало ложный `NBTE-FAIL … not in selection` при
            // `selectprimary` по уже первичному пути. Теперь исход явный, и активность печатает
            // ровно то, что произошло.
            NbtBatchLogic.NbtSelection.SelectionOp op;

            op = s.Add ("/level.dat/Data/Difficulty");
            EqS (op.ToString (), "Applied", "Add нового пути → Applied");
            op = s.Add ("/level.dat/Data/GameType");
            EqS (op.ToString (), "Applied", "Add второго пути → Applied");
            EqI (s.Count, 2, "после двух Add: Count = 2");
            EqS (s.Primary, "/level.dat/Data/GameType", "Add делает добавленный узел ПЕРВИЧНЫМ");
            EqS (Join (s.Paths (), ","), "/level.dat/Data/Difficulty,/level.dat/Data/GameType",
                 "Paths — порядок ДОБАВЛЕНИЯ (старые первыми), а не порядок первичности");

            long v2 = s.Version;
            op = s.Add ("/level.dat/Data/GameType");
            EqS (op.ToString (), "NoChange",
                 "повторный Add того же пути, который УЖЕ первичный → NoChange (это НЕ отказ)")
            ;
            EqI (s.Count, 2, "повторный Add не удвоил узел (это МНОЖЕСТВО)");
            EqL (s.Version, v2, "NoChange НЕ поднимает счётчик изменений");

            s.Add ("/level.dat/Data/LevelName");
            op = s.Add ("/level.dat/Data/GameType");
            EqS (op.ToString (), "Applied",
                 "Add уже выбранного пути, который ещё НЕ первичный → Applied (сменился Primary — состояние изменилось)")
            ;
            EqS (s.Primary, "/level.dat/Data/GameType", "Primary продвинут на переизбранный путь");
            EqI (s.Count, 3, "состав набора при этом не изменился");

            Check (s.Contains ("/level.dat/Data/Difficulty"), "Contains для добавленного пути");
            EqB (s.Contains ("/level.dat/Data/Nope"), false, "Contains для отсутствующего пути = false");
            EqB (s.Contains (null), false, "Contains(null) = false (без исключения)");
            EqB (s.Contains (""), false, "Contains(\"\") = false");

            op = s.Add (null);
            EqS (op.ToString (), "InvalidArgument", "Add(null) → InvalidArgument (отказ на уровне аргумента)")
            ;
            op = s.Add ("");
            EqS (op.ToString (), "InvalidArgument", "Add(\"\") → InvalidArgument");
            EqI (s.Count, 3, "после Add(null)/Add(\"\") размер набора не изменился");

            op = s.Remove ("/level.dat/Data/Difficulty");
            EqS (op.ToString (), "Applied", "Remove состоящего пути → Applied");
            EqS (s.Primary, "/level.dat/Data/GameType", "Remove НЕ тронул первичный узел (он не удалялся)");
            EqI (s.Count, 2, "Remove уменьшил набор до 2");

            op = s.Remove ("/level.dat/Data/Difficulty");
            EqS (op.ToString (), "NotInSelection",
                 "повторное снятие того же пути → NotInSelection (ОТКАЗ, а не «ничего не изменилось»)")
            ;
            op = s.Remove (null);
            EqS (op.ToString (), "InvalidArgument", "Remove(null) → InvalidArgument");
            op = s.Remove ("");
            EqS (op.ToString (), "InvalidArgument", "Remove(\"\") → InvalidArgument");

            s.Add ("/level.dat/Data/LevelName");
            op = s.Remove ("/level.dat/Data/LevelName");
            EqS (op.ToString (), "Applied", "Remove первичного узла → Applied");
            EqS (s.Primary, "/level.dat/Data/GameType",
                 "при уходе первичного узла первичным становится ПОСЛЕДНИЙ оставшийся в порядке добавления");
            EqS (Join (s.Paths (), ","), "/level.dat/Data/GameType", "оставшийся набор — ровно один путь");

            // первичность без изменения состава набора
            s.Add ("/level.dat/Data/SpawnX");
            s.Add ("/level.dat/Data/SpawnY");
            EqS (s.Primary, "/level.dat/Data/SpawnY", "после двух Add первичный — последний добавленный");

            long beforePrimary = s.Version;
            op = s.TrySetPrimary ("/level.dat/Data/SpawnX");
            EqS (op.ToString (), "Applied", "TrySetPrimary состоящего в наборе пути → Applied");
            EqS (s.Primary, "/level.dat/Data/SpawnX", "Primary = выбранный узел");
            EqI (s.Count, 3, "TrySetPrimary НЕ меняет состав набора");
            Check (s.Version > beforePrimary, "Applied поднял счётчик изменений (это видимое изменение состояния)");

            // ГЛАВНЫЙ СЛУЧАЙ ИЗ СМОКА: узел УЖЕ первичный → менять нечего, отказа нет
            op = s.TrySetPrimary ("/level.dat/Data/SpawnX");
            EqS (op.ToString (), "NoChange",
                 "TrySetPrimary по УЖЕ первичному пути → NoChange (запрошенное состояние уже выполнено)")
            ;
            EqS (s.Primary, "/level.dat/Data/SpawnX", "NoChange не тронул Primary");
            EqI (s.Count, 3, "NoChange не тронул набор");

            op = s.TrySetPrimary ("/level.dat/Data/NotSelected");
            EqS (op.ToString (), "NotInSelection", "TrySetPrimary НЕвыбранного пути → NotInSelection (отказ)")
            ;
            EqS (s.Primary, "/level.dat/Data/SpawnX", "отказ не тронул Primary");
            op = s.TrySetPrimary (null);
            EqS (op.ToString (), "InvalidArgument", "TrySetPrimary(null) → InvalidArgument");

            EqS (Join (s.Paths (), ","), "/level.dat/Data/GameType,/level.dat/Data/SpawnX,/level.dat/Data/SpawnY",
                 "Paths после смены Primary не переставился (первичность не меняет порядок — детерминизм для `paths=`)");

            // Toggle: ОДИН осмысленный исход в обе стороны; направление активности читает через Contains
            EqB (s.Contains ("/level.dat/Data/GameRules"), false, "долгий тап: узел ещё не выбран");
            op = s.Toggle ("/level.dat/Data/GameRules");
            EqS (op.ToString (), "Applied", "Toggle нового пути → Applied (стал выбранным)");
            EqI (s.Count, 4, "Toggle добавил узел");
            EqS (s.Primary, "/level.dat/Data/GameRules", "Toggle нового пути делает его первичным");
            EqB (s.Contains ("/level.dat/Data/GameRules"), true, "после Toggle узел в наборе");

            op = s.Toggle ("/level.dat/Data/GameRules");
            EqS (op.ToString (), "Applied", "Toggle выбранного пути → Applied (снят); направление — не исход операции")
            ;
            EqI (s.Count, 3, "Toggle снял узел");
            EqS (s.Primary, "/level.dat/Data/SpawnY",
                 "снятие первичного узла передаёт первичность последнему оставшемуся (не последнему ТАПУ)");
            op = s.Toggle (null);
            EqS (op.ToString (), "InvalidArgument", "Toggle(null) → InvalidArgument");

            // снимок Paths изолирован от набора
            List<string> snapshot = s.Paths ();
            snapshot.Add ("/подделка");
            snapshot.RemoveAt (0);
            EqI (s.Paths ().Count, 3, "мутация возвращённого списка НЕ портит набор (Paths отдаёт копию)");

            EqS (s.Describe (), Join (s.Paths (), ","), "Describe совпадает с `paths=` через запятую");
            EqI (CountChar (s.Describe (), ','), s.Count - 1, "в Describe разделителей на один меньше, чем путей");

            // Clear: Applied | NoChange, отказа нет
            long beforeClear = s.Version;
            op = s.Clear ();
            EqS (op.ToString (), "Applied", "Clear непустого набора → Applied");
            EqI (s.Count, 0, "после Clear набор пуст");
            EqS (s.Primary, null, "после Clear Primary = null");
            EqS (s.Describe (), "-", "после Clear Describe = `-`");
            Check (s.Version > beforeClear, "Applied поднял счётчик изменений");

            op = s.Clear ();
            EqS (op.ToString (), "NoChange", "повторный Clear пустого набора → NoChange (не отказ и не изменение)")
            ;
            EqL (s.Version, beforeClear + 1, "счётчик поднят РОВНО на 1 за два Clear");

            // счётчик считает ИЗМЕНЕНИЯ, а не операции
            long beforeSeq = s.Version;
            s.Add ("/a");
            s.Add ("/a");
            s.Remove ("/b");
            s.Add ("/a");
            EqL (s.Version, beforeSeq + 1, "идемпотентные и отказные операции счётчик не двигают");

            // булевой двойник в слое запрещён (иначе смешение исходов вернётся)
            EqI (CountOccurrences (StripComments (File.ReadAllText (RepoPath ("NBTExplorer.Android", "NbtBatchLogic.cs"))), "public bool Add ("), 0,
                 "у Add нет булевой перегрузки-двойника (один источник истины)")
            ;
            EqI (CountOccurrences (StripComments (File.ReadAllText (RepoPath ("NBTExplorer.Android", "NbtBatchLogic.cs"))), "public bool Remove ("), 0,
                 "у Remove нет булевой перегрузки-двойника");
            EqI (CountOccurrences (StripComments (File.ReadAllText (RepoPath ("NBTExplorer.Android", "NbtBatchLogic.cs"))), "public bool Toggle ("), 0,
                 "у Toggle нет булевой перегрузки-двойника");
            EqI (CountOccurrences (StripComments (File.ReadAllText (RepoPath ("NBTExplorer.Android", "NbtBatchLogic.cs"))), "public bool Clear ("), 0,
                 "у Clear нет булевой перегрузки-двойника");

            Console.WriteLine ();
        }

        private static int CountChar (string text, char c)
        {
            int n = 0;

            for (int i = 0; i < text.Length; i++)
                if (text[i] == c)
                    n++;

            return n;
        }

        // ============================================================
        //  3. Групповой гейт на НАСТОЯЩЕЙ модели: предикат, пересечение флагов, четыре ветки
        // ============================================================

        private static void GroupGateChecks ()
        {
            Console.WriteLine ("--- 3. групповой гейт: DeleteNodePred, пересечение GroupCapabilities, CommonContainer/CommonType/SufficientCapabilities ---");

            string level = TempCopy (LevelRel, "gate");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom) для проверки гейта");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            DataNode data = TagsRoot (doc);
            DataNode difficulty = ChildByName (data, "Difficulty");
            DataNode gameType = ChildByName (data, "GameType");
            DataNode levelName = ChildByName (data, "LevelName");
            DataNode gameRules = ChildByName (data, "GameRules");

            Check (difficulty != null && gameType != null && levelName != null && gameRules != null,
                   "фикстура: Difficulty/GameType/LevelName/GameRules найдены");
            if (difficulty == null || gameType == null || levelName == null || gameRules == null) {
                Console.WriteLine ();
                return;
            }

            // --- предикат удаления на РЕАЛЬНЫХ узлах ---
            GroupCapabilities caps;

            EqB (NbtBatchLogic.DeleteNodePred (difficulty, out caps), true, "DeleteNodePred(TAG_Byte) истинен: у узла есть `NodeCapabilities.Delete`");
            EqS (caps.ToString (), (GroupCapabilities.MultiMixedType | GroupCapabilities.ElideChildren).ToString (),
                 "флаги предиката взяты у модели: `DeleteNodeCapabilities` = MultiMixedType|ElideChildren");
            EqB (NbtBatchLogic.DeleteNodePred (gameRules, out caps), true, "DeleteNodePred(TAG_Compound) истинен");
            EqB (NbtBatchLogic.DeleteNodePred (doc, out caps), false, "DeleteNodePred(узла документа) ложен: у `NbtFileDataNode` НЕТ `NodeCapabilities.Delete`");
            EqB (NbtBatchLogic.DeleteNodePred (null, out caps), false, "DeleteNodePred(null) = false без исключения");

            // сверка с НАСТОЯЩИМ поведением модели: предикат не выдумывает флаги
            NbtBatchLogic.DeleteNodePred (difficulty, out caps);
            EqS (caps.ToString (), difficulty.DeleteNodeCapabilities.ToString (),
                 "предикат возвращает РОВНО то, что отдаёт модель (`DataNode.DeleteNodeCapabilities`)");
            EqB (difficulty.CanDeleteNode, true, "модель: TAG_Byte CanDeleteNode = true");
            EqB (doc.CanDeleteNode, false, "модель: узел документа CanDeleteNode = false (файл не удаляется из самого себя)");

            // --- CommonContainer / CommonType на реальных узлах ---
            EqB (NbtBatchLogic.CommonContainer (NodesOf (difficulty, gameType)), true,
                 "соседи одного compoundа: CommonContainer = true (сравнение `DataNode.Parent` ссылкой)");
            EqB (NbtBatchLogic.CommonType (NodesOf (difficulty, gameType)), false,
                 "Difficulty — TAG_Byte, GameType — TAG_Int: CommonType = false (сравнивается точный GetType)");

            DataNode spawnX = ChildByName (data, "SpawnX");
            DataNode spawnY = ChildByName (data, "SpawnY");
            bool? elideT;
            string reasonT;
            Check (spawnX != null && spawnY != null, "фикстура: SpawnX и SpawnY найдены (оба TAG_Int)");

            if (spawnX != null && spawnY != null) {
                EqB (NbtBatchLogic.CommonType (NodesOf (spawnX, spawnY)), true,
                     "SpawnX и SpawnY — один и тот же тип узла (TagIntDataNode): CommonType = true");
                EqB (NbtBatchLogic.CommonContainer (NodesOf (spawnX, spawnY)), true, "общий родитель у них тоже есть");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (spawnX, spawnY), GroupCapabilities.SiblingSameType), true,
                     "ветка container+type: SiblingSameType достаточно");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (spawnX, spawnY), GroupCapabilities.SiblingMixedType), true,
                     "SiblingMixedType включает SiblingSameType (0x2|0x1) → тоже достаточно");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (spawnX, spawnY), GroupCapabilities.MultiSameType), true,
                     "MultiSameType тоже включает бит SiblingSameType (0x4|0x1) → формально проходит (перенос десктопной формулы, без «улучшений»)");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (spawnX, spawnY), GroupCapabilities.ElideChildren), false,
                     "один только бит ElideChildren группового допуска не даёт");
                EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (spawnX, spawnY), out elideT, out reasonT), true,
                     "два одно-типовых соседа проходят полный гейт");
                EqB (elideT == true, true, "и у них флаг схлопывания = true (модель его даёт всегда)");
            }

            DataNode ruleA = null;
            DataNode ruleB = null;
            List<string> ruleNames = ChildNames (gameRules);

            if (ruleNames.Count >= 2) {
                ruleA = ChildByName (gameRules, ruleNames[0]);
                ruleB = ChildByName (gameRules, ruleNames[1]);
            }

            Check (ruleA != null && ruleB != null, "фикстура: два ребёнка GameRules найдены (" + Show (Join (ruleNames, ",")) + ")");

            if (ruleA != null && ruleB != null) {
                EqB (NbtBatchLogic.CommonContainer (NodesOf (difficulty, ruleA)), false,
                     "Difficulty (из Data) и ребёнок GameRules: CommonContainer = false (разные родители)");
                EqB (NbtBatchLogic.CommonType (NodesOf (difficulty, ruleA)), false,
                     "TAG_Int и TAG_String: CommonType = false → ветка MultiMixedType");

                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, gameType), GroupCapabilities.All), true,
                     "ветка container+type: `All` содержит SiblingSameType → достаточно");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, levelName), GroupCapabilities.All), true,
                     "ветка container+!type: `All` содержит SiblingMixedType → достаточно");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, ruleA), GroupCapabilities.All), true,
                     "ветка !container+!type: `All` содержит MultiMixedType → достаточно");

                // та же группа, но флагов не хватает → отказ (проверка веток перенесена честно)
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, gameType), GroupCapabilities.SiblingMixedType), true,
                     "SiblingMixedType ВКЛЮЧАЕТ SiblingSameType (0x2|0x1), поэтому годится и для одно-типовой пары");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, gameType), GroupCapabilities.MultiSameType), false,
                     "РАЗНОТИПНЫХ соседей MultiSameType не устраивает: ветка `container && !type` требует SiblingMixedType (0x2), а его в MultiSameType нет");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, levelName), GroupCapabilities.SiblingSameType), false,
                     "разнотипных соседей SiblingSameType не устраивает — нужен SiblingMixedType");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, ruleA), GroupCapabilities.SiblingMixedType), false,
                     "узлы из разных compoundов не устраивает соседский флаг — нужен MultiMixedType");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, gameType), GroupCapabilities.Single), false,
                     "GroupCapabilities.Single = 0x0: ни один бит не выставлен → отказ (проверка `(caps & X) == X`)");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (difficulty, gameType), GroupCapabilities.ElideChildren), false,
                     "бит ElideChildren сам по себе групповых флагов не даёт");
                EqB (NbtBatchLogic.SufficientCapabilities (NodesOf (ruleA, difficulty), GroupCapabilities.MultiMixedType), true,
                     "MultiMixedType покрывает все четыре комбинации (пересекающие флаги 0x8|MultiSameType|SiblingMixedType)");
            }

            // --- полный гейт CanOperateOnNodesEx на реальных узлах ---
            bool? elide;
            string reason;

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (difficulty, gameType, levelName), out elide, out reason), true,
                 "три соседних тега Data проходят групповой гейт (как на десктопе: `All` покрывает ветку соседей)");
            EqB (elide == true, true, "флаг `elideChildren` = true: модель его даёт (`ElideChildren` в `DeleteNodeCapabilities`)");
            EqS (reason, null, "у успешного прохода отказа нет");

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (difficulty, gameType, doc), out elide, out reason), false,
                 "узел документа в группе ломает гейт (у него нет `CanDeleteNode`)");
            Check ((reason ?? "").StartsWith ("delete refused", StringComparison.Ordinal),
                   "диагноз отказа предикатом начинается с `delete refused (not deletable):`  [факт=" + Show (reason) + "]");
            Check ((reason ?? "").IndexOf (doc.NodePath, StringComparison.Ordinal) >= 0,
                   "диагноз называет путь отказавшего узла (" + Show (doc.NodePath) + ")");

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (), out elide, out reason), false,
                 "пустая группа отвергается");
            EqS (reason, "no nodes selected", "диагноз пустой группы = `no nodes selected`");

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf ((DataNode) null), out elide, out reason), false,
                 "null-узел в списке отвергается (десктопная проверка `!(node.Tag is DataNode)`, :1073-1074)");
            EqS (reason, "node is not a data node", "диагноз null-узла = `node is not a data node`");

            // одиночный узел: SufficientCapabilities НЕ вызывается (десктопный guard `Count > 1`)
            GroupCapabilities savedDiff = difficulty.DeleteNodeCapabilities;
            Console.WriteLine ("  флаги реальной модели: Difficulty → " + savedDiff + " (переопределений `DeleteNodeCapabilities` в NBTModel нет)");

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (difficulty), out elide, out reason), true,
                 "одиночный узел проходит гейт (ветка `nodes.Count > 1` не задействуется)");
            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (doc), out elide, out reason), false,
                 "одиночный узел документа отвергается предикатом, а не групповой проверкой");

            // --- синтетические узлы: ветки, которых реальная модель не даёт ---
            CapNode singleA = new CapNode ("singleA", GroupCapabilities.Single, true);
            CapNode singleB = new CapNode ("singleB", GroupCapabilities.Single, true);

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (singleA), out elide, out reason), true,
                 "узел с `GroupCapabilities.Single` (0x0) ОДИН проходит гейт — групповая проверка не запускается");
            EqB (elide == false, true, "у такого узла флага `ElideChildren` нет → elideChildren = false (план не станет схлопывать детей)");

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (singleA, singleB), out elide, out reason), false,
                 "ДВА узла с `Single` — отказ: пересечение флагов пустое, групповая проверка его не принимает");
            Check ((reason ?? "").StartsWith ("insufficient group capabilities", StringComparison.Ordinal),
                   "диагноз = `insufficient group capabilities: …`  [факт=" + Show (reason) + "]");
            Check ((reason ?? "").Contains ("common=0x0"), "в диагнозе пересечение показано как `common=0x0`");

            CapNode noElide = new CapNode ("noElide", GroupCapabilities.MultiMixedType, true);
            CapNode withElide = new CapNode ("withElide", GroupCapabilities.MultiMixedType | GroupCapabilities.ElideChildren, true);

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (withElide, noElide), out elide, out reason), false,
                 "СМЕШИВАНИЕ флага `ElideChildren` внутри одной группы — отказ (десктоп, :1084-1087)");
            Check ((reason ?? "").StartsWith ("mixed ElideChildren capability", StringComparison.Ordinal),
                   "диагноз смешивания начинается с `mixed ElideChildren capability`  [факт=" + Show (reason) + "]");

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (noElide, noElide), out elide, out reason), true,
                 "два узла без `ElideChildren` проходят: смешивания нет, флагов Multi* хватает");
            EqB (elide == false, true, "и в этом случае elideChildren = false");

            CapNode notDeletable = new CapNode ("notDeletable", GroupCapabilities.MultiMixedType | GroupCapabilities.ElideChildren, false);
            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (noElide, notDeletable), out elide, out reason), false,
                 "узел с CanDeleteNode = false ломает группу (предикат, а не групповая проверка)");

            // разные compound-родители + флаги только Sibling* → отказ (ветка !container)
            CapNode parentA = new CapNode ("parentA", GroupCapabilities.MultiMixedType, true);
            CapNode parentB = new CapNode ("parentB", GroupCapabilities.MultiMixedType, true);
            CapNode childA = new CapNode ("childA", GroupCapabilities.SiblingSameType, true);
            CapNode childB = new CapNode ("childB", GroupCapabilities.SiblingSameType, true);
            Attach (parentA, childA);
            Attach (parentB, childB);

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (childA, childB), out elide, out reason), false,
                 "два узла из РАЗНЫХ compoundов с флагами SiblingSameType — отказ (`!container && type` требует MultiSameType)");

            CapNode sameParent = new CapNode ("childA2", GroupCapabilities.SiblingSameType, true);
            Attach (parentA, sameParent);

            EqB (NbtBatchLogic.CanOperateOnNodesEx (NodesOf (childA, sameParent), out elide, out reason), true,
                 "та же пара флагов, но ОБЩИЙ compound — проход (ветка `container && type` требует SiblingSameType)");
            EqS (reason, null, "у успешного прохода диагноз пустой (нет отказа)");

            Console.WriteLine ();
        }
        // ============================================================
        //  4. `ElideChildren` и план удаления
        // ============================================================

        // Удаление по плану — ровно как шаг 4 в `MainActivity.DeleteSelectionCore`: цикл по
        // `plan.Targets` с `DataNode.DeleteNode ()` (это делает и `DeleteNodeCore`) и счётчиками
        // `Deleted`/`Failed` в плане. Печати здесь нет: печататели проверяются секциями 6-9.
        private static void ExecutePlan (NbtBatchLogic.DeletePlan plan)
        {
            for (int i = 0; i < plan.Targets.Count; i++) {
                DataNode node = plan.Targets[i];
                bool ok = false;

                try {
                    ok = (node != null) && node.DeleteNode ();
                } catch (Exception) {
                    // легаси-дефект cubic-чанка (`RegionParent == null` → NRE) считается провалом,
                    // как и в `DeleteNodeCore`
                    ok = false;
                }

                if (ok)
                    plan.Deleted++;
                else
                    plan.Failed++;
            }
        }

        private static void ElisionAndPlanChecks ()
        {
            Console.WriteLine ("--- 4. ElideChildren и план удаления: схлопывание детей, порядок, счётчики, токены отказа ---");

            GroupCapabilities del = GroupCapabilities.MultiMixedType | GroupCapabilities.ElideChildren;

            CapNode p = new CapNode ("p", del, true);
            CapNode c = new CapNode ("c", del, true);
            CapNode gc = new CapNode ("gc", del, true);
            Attach (p, c);
            Attach (c, gc);

            IList<DataNode> elided = NbtBatchLogic.ElideChildren (NodesOf (p, c, gc));
            EqI (elided.Count, 1, "цепочка p→c→gc: из трёх выбранных остаётся ОДИН узел (десктоп, :1096-1117)");
            Check (elided.Count > 0 && ReferenceEquals (elided[0], p), "выжил ВЕРХНИЙ узел цепочки, а не последний по тапу");

            elided = NbtBatchLogic.ElideChildren (NodesOf (c, gc));
            EqI (elided.Count, 1, "только c→gc: остаётся c (его предков в списке нет)");

            elided = NbtBatchLogic.ElideChildren (NodesOf (gc));
            EqI (elided.Count, 1, "один внук: ничего не схлопнуто (предок не выбран)");

            elided = NbtBatchLogic.ElideChildren (NodesOf (c, p));
            EqI (elided.Count, 1, "порядок списка не важен: (c, p) тоже даёт один узел");
            Check (elided.Count > 0 && ReferenceEquals (elided[0], p), "выжившие идут в ПОРЯДКЕ исходного списка (детерминизм целей удаления)");

            elided = NbtBatchLogic.ElideChildren (NodesOf (gc, p, c));
            EqI (elided.Count, 1, "любой порядок тапов даёт тот же результат");
            Check (elided.Count > 0 && ReferenceEquals (elided[0], p), "и тот же выживший узел");

            elided = NbtBatchLogic.ElideChildren (new List<DataNode> ());
            EqI (elided.Count, 0, "пустой список: пустой результат (без исключения)");
            elided = NbtBatchLogic.ElideChildren (null);
            EqI (elided.Count, 0, "null-список: пустой результат");

            // сравнение ССЫЛКАМИ, а не именами: одноимённые дети разных родителей не схлопываются
            CapNode pa = new CapNode ("pa", del, true);
            CapNode pb = new CapNode ("pb", del, true);
            CapNode ca = new CapNode ("x", del, true);
            CapNode cb = new CapNode ("x", del, true);
            Attach (pa, ca);
            Attach (pb, cb);

            elided = NbtBatchLogic.ElideChildren (NodesOf (ca, cb));
            EqI (elided.Count, 2, "одноимённые узлы из разных родителей НЕ схлопываются (`nodes.Contains (parent)` сравнивает ссылки)");
            elided = NbtBatchLogic.ElideChildren (NodesOf (pa, ca));
            EqI (elided.Count, 1, "родитель и ЕГО ребёнок: схлопывание есть");
            elided = NbtBatchLogic.ElideChildren (NodesOf (pa, cb));
            EqI (elided.Count, 2, "родитель и чужой одноимённый ребёнок: схлопывания нет");

            // ---- план на реальной фикстуре ----
            string level = TempCopy (LevelRel, "plan");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта для проверки плана удаления");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            DataNode data = TagsRoot (doc);
            data.Expand ();
            int entriesBefore = data.Nodes.Count;
            Console.WriteLine ("  фикстура: `Data` детей = " + Num (entriesBefore) + " (эталон дампа NBTUtil: 36)");
            EqI (entriesBefore, 36, "фикстура: 36 детей у `Data` (бейзлайн report.md §4)");

            NbtBatchLogic.DeletePlan one = NbtBatchLogic.BuildDeletePlan (doc, new string[] { "/level.dat/Data/Difficulty" });
            EqI (one.Requested, 1, "план: Requested = размер запроса (1)");
            EqI (one.Resolved, 1, "план: путь разыменован (FindByPath с обязательным Expand)");
            EqI (one.Missing.Count, 0, "план: отсутствующих путей нет");
            EqB (one.GatePassed, true, "план: групповой гейт пройден");
            EqB (one.ElideChildrenApplied, true, "план: схлопывание детей применено (модель даёт флаг)");
            EqI (one.TargetCount, 1, "план: одна цель");
            EqI (one.Elided, 0, "план: схлопнуто ноль");
            EqS (one.Refusal, "", "план: отказа нет (пустой токен)");
            EqI (one.Blocked.Count, 0, "план: список причин пуст");
            EqB (one.IsExecutable, true, "план исполним");
            Check (one.Targets.Count > 0 && one.Targets[0].NodeName == "Difficulty", "цель — узел Difficulty (разыменован по канону NodePath)");

            // разыменование строго по канону путей: лишний слегмент или предок-не-компаунд не находится
            NbtBatchLogic.DeletePlan bogus = NbtBatchLogic.BuildDeletePlan (doc, new string[] { "/level.dat/Data/Difficulty/x" });
            EqS (bogus.Refusal, "notfound", "путь-потомок скаляра: отказ `notfound`");
            EqI (bogus.Missing.Count, 1, "путь ушёл в Missing");
            EqI (bogus.Blocked.Count, 1, "диагноз один");
            Check (bogus.Blocked.Count > 0 && bogus.Blocked[0].StartsWith ("node not found: ", StringComparison.Ordinal),
                   "диагноз начинается с `node not found: `  [факт=" + Show (bogus.Blocked.Count > 0 ? bogus.Blocked[0] : null) + "]");
            EqB (bogus.IsExecutable, false, "такой план не исполним");

            NbtBatchLogic.DeletePlan wrongCase = NbtBatchLogic.BuildDeletePlan (doc, new string[] { "/level.dat/Data/difficulty" });
            EqB (wrongCase.Resolved == 0, true, "регистр имени значим: `difficulty` не найден (пути сравниваются ordinal)");

            // пустой набор
            NbtBatchLogic.DeletePlan empty = NbtBatchLogic.BuildDeletePlan (doc, new string[0] { });
            EqI (empty.Requested, 0, "пустой запрос: Requested = 0");
            EqS (empty.Refusal, "empty", "пустой запрос: токен отказа `empty`");
            EqS (empty.Blocked.Count > 0 ? empty.Blocked[0] : null, "no nodes selected", "диагноз пустого набора = `no nodes selected`");
            EqI (empty.TargetCount, 0, "целей нет");

            NbtBatchLogic.DeletePlan nullDoc = NbtBatchLogic.BuildDeletePlan (null, new string[] { "/level.dat/Data/Difficulty" });
            EqS (nullDoc.Refusal, "notfound", "без открытого документа: отказ `notfound`");
            Check (nullDoc.Blocked.Count > 0 && nullDoc.Blocked[0] == "document is not open",
                   "диагноз: `document is not open`");

            // родитель + потомки: элизация в плане
            NbtBatchLogic.DeletePlan nested = NbtBatchLogic.BuildDeletePlan (doc, new string[] {
                "/level.dat/Data/GameRules",
                "/level.dat/Data/GameRules/commandBlockOutput",
                "/level.dat/Data/GameRules/doDaylightCycle",
            });

            DataNode rules = ChildByName (data, "GameRules");
            if (rules != null)
                rules.Expand ();
            int rulesChildren = (rules != null) ? rules.Nodes.Count : -1;
            Console.WriteLine ("  фикстура: `GameRules` детей = " + Num (rulesChildren));

            EqI (nested.Requested, 3, "запрошено три пути (родитель + два его ребёнка)");
            EqI (nested.Resolved, 3, "все три разыменованы");
            EqI (nested.SelectedNodes.Count, 3, "в списке операций три узла (до схлопывания)");
            EqB (nested.GatePassed, true, "групповой гейт пройден (все узлы удаляемы)");
            EqB (nested.ElideChildrenApplied, true, "схлопывание применено");
            EqI (nested.Elided, 2, "схлопнуто ДВА узла (они уйдут вместе с родителем)");
            EqI (nested.TargetCount, 1, "удаление будет ОДНО — родитель с поддеревом (десктопная семантика, не «улучшение»)");
            Check (nested.Targets.Count > 0 && nested.Targets[0].NodeName == "GameRules", "цель — родитель `GameRules`");
            EqB (nested.IsExecutable, true, "план исполним");

            // смешанный запрос: один путь отсутствует → отказ ВСЕЙ группы (десктопный `return false`)
            NbtBatchLogic.DeletePlan mixed = NbtBatchLogic.BuildDeletePlan (doc, new string[] {
                "/level.dat/Data/Difficulty",
                "/level.dat/Data/__нет__такого__",
            });
            EqS (mixed.Refusal, "notfound", "один потерянный путь блокирует всю группу");
            EqI (mixed.Resolved, 1, "найденный узел посчитан (диагноз честный)");
            EqI (mixed.TargetCount, 0, "целей нет: молча удалить «что-то одно» нельзя");

            // не удаляемый узел в группе (узел документа)
            NbtBatchLogic.DeletePlan gate = NbtBatchLogic.BuildDeletePlan (doc, new string[] { "/level.dat", "/level.dat/Data" });
            EqB (gate.GatePassed, false, "групповой гейт отверг группу (узел документа не удаляется)");
            EqS (gate.Refusal, "notdeletable", "токен отказа — `notdeletable`");
            EqI (gate.TargetCount, 0, "целей нет");
            Check (gate.Blocked.Count > 0 && gate.Blocked[0].StartsWith ("delete refused (not deletable): ", StringComparison.Ordinal),
                   "диагноз предиката с путём узла  [факт=" + Show (gate.Blocked.Count > 0 ? gate.Blocked[0] : null) + "]");

            // узел с флагом Single: схлопывание НЕ применяется (десктопный `elideChildren == true`)
            NbtBatchLogic.DeletePlan selfRoot = NbtBatchLogic.BuildDeletePlan (parentForPlan (), new string[] { "/root/keep", "/root/keep/deep" });
            EqB (selfRoot.ElideChildrenApplied, false, "узлы без флага `ElideChildren` не схлопываются (`elideChildren == true` — единственная ветка применения)");
            EqI (selfRoot.TargetCount, 2, "обе цели остались в списке (2 удаления)");
            EqI (selfRoot.Elided, 0, "схлопнутых нет");

            // план по NbtSelection (тот же путь, что у интерактивной кнопки)
            NbtBatchLogic.NbtSelection sel = new NbtBatchLogic.NbtSelection ();
            sel.Add ("/level.dat/Data/Difficulty");
            sel.Add ("/level.dat/Data/GameType");
            sel.Add ("/level.dat/Data/LevelName");

            NbtBatchLogic.DeletePlan viaSel = NbtBatchLogic.BuildDeletePlan (doc, sel);
            EqI (viaSel.Requested, 3, "план из NbtSelection: Requested = 3");
            EqS (PathsOf (viaSel.Targets)[0], "/level.dat/Data/Difficulty", "порядок целей = порядок добавления в набор");
            EqS (Join (PathsOf (viaSel.Targets), ","),
                 "/level.dat/Data/Difficulty,/level.dat/Data/GameType,/level.dat/Data/LevelName",
                 "все три цели идут в порядке выбора (детерминизм для `NBTE-DELETE`)");

            // токен сводной строки — таблица исходов
            EqS (NbtBatchLogic.ResultToken (false, true, 3, 3, 0, 0), "cancel", "отказ подтверждения → `cancel` (счётчики не важны)");
            EqS (NbtBatchLogic.ResultToken (false, false, 3, 0, 0, 0), "cancel", "отказ подтверждения приоритетнее отказа гейта");
            EqS (NbtBatchLogic.ResultToken (true, false, 3, 0, 0, 0), "fail", "гейт отверг группу → `fail`");
            EqS (NbtBatchLogic.ResultToken (true, true, 3, 3, 0, 0), "ok", "все три удалены → `ok`");
            EqS (NbtBatchLogic.ResultToken (true, true, 3, 2, 1, 0), "partial", "2 удалено, 1 провалено → `partial`");
            EqS (NbtBatchLogic.ResultToken (true, true, 3, 0, 3, 0), "fail", "ни один не удалён → `fail`");
            EqS (NbtBatchLogic.ResultToken (true, true, 3, 0, 0, 0), "fail", "гейт пройден, но удалено ноль → `fail`");
            EqS (NbtBatchLogic.ResultToken (true, true, 3, 1, 0, 2), "ok", "1 удалён + 2 схлопнуто = запрошено 3 → `ok` (схлопнутые НЕ провал)");
            EqS (NbtBatchLogic.ResultToken (true, true, 4, 1, 2, 0), "partial", "есть и успех, и провал → `partial`");
            EqS (NbtBatchLogic.ResultToken (true, true, 4, 1, 0, 2), "partial", "1+2 из 4 — неполный результат → `partial`");
            EqS (NbtBatchLogic.ResultToken (true, true, 1, 1, 0, 0), "ok", "одиночное удаление → `ok`");

            Console.WriteLine ();
        }

        // Синтетическое дерево для плана: узлы БЕЗ флага `ElideChildren` (реальная модель такой не
        // даёт — переопределений `DeleteNodeCapabilities` в NBTModel нет, поэтому дерево синтетическое).
        private static DataNode parentForPlan ()
        {
            GroupCapabilities noElide = GroupCapabilities.MultiMixedType;
            CapNode root = new CapNode ("root", noElide, true);
            CapNode keep = new CapNode ("keep", noElide, true);
            CapNode deep = new CapNode ("deep", noElide, true);

            Attach (root, keep);
            Attach (keep, deep);

            return root;
        }
        // ============================================================
        //  5. Скриптовый вход `nbte-act`: шесть новых видов и whitelist 27
        // ============================================================

        private static void ScriptParseChecks ()
        {
            Console.WriteLine ("--- 5. nbte-act: BatchKinds (6), AllKinds = 30 (после S12b), KnownKinds = 18, ConfirmKinds = 3, разбор select*/deleteselected ---");

            EqI (NbtEditScript.KnownKinds.Length, 18, "базовый whitelist KnownKinds остался равным 18 (эталон s8probe не сломан)");
            EqI (NbtEditScript.ConfirmKinds.Length, 3, "ConfirmKinds фазы S11a не тронут (3 вида)");
            EqI (NbtEditScript.BatchKinds.Length, 6, "BatchKinds фазы S11b: ровно 6 новых видов");
            // ЭТАЛОН 27 ПЕРЕПИСАН ФАЗОЙ S12a: добавлен список `MoveKinds` (2 вида), прежние 27 видов
            // не тронуты. Тот же пересчёт, что разрешён для s11probe (см. его секцию 9).
            // ПЕРЕПИСАН ФАЗОЙ S12b: добавлен список `ClearKinds` (1 вид, `clearlist`) — итого 30.
            EqI (NbtEditScript.AllKinds.Length, 30, "полный whitelist: 18 + 3 + 6 + 2 (S12a) + 1 (S12b) = 30");

            string[] wantBatch = new string[] {
                "selectadd", "selectdel", "selecttoggle", "selectprimary", "selectclear", "deleteselected",
            };

            for (int i = 0; i < wantBatch.Length; i++)
                EqS (NbtEditScript.BatchKinds[i], wantBatch[i], "BatchKinds[" + Num (i) + "] = `" + wantBatch[i] + "` (порядок ТЗ)");

            foreach (string kind in NbtEditScript.AllKinds)
                Check (NbtEditScript.IsKnownKind (kind), "whitelist принимает вид `" + kind + "`");

            foreach (string kind in wantBatch) {
                Check (NbtEditScript.IsBatchKind (kind), "IsBatchKind(`" + kind + "`) == true");
                Check (Array.IndexOf (NbtEditScript.KnownKinds, kind) < 0,
                       "новый вид `" + kind + "` НЕ добавлен в эталонный KnownKinds (бейзлайн s8probe сохранён)");
                Check (Array.IndexOf (NbtEditScript.ConfirmKinds, kind) < 0,
                       "новый вид `" + kind + "` НЕ добавлен в ConfirmKinds фазы S11a");
                Check (Array.IndexOf (NbtEditScript.AllKinds, kind) >= 0, "новый вид `" + kind + "` входит в полный AllKinds");
            }

            foreach (string kind in new string[] { "edit", "delete", "save", "confirm", "touch", "setmodified", "ruleset", "replaceall" })
                Check (!NbtEditScript.IsBatchKind (kind), "IsBatchKind(`" + kind + "`) == false (чужие виды не в списке)");

            EqB (NbtEditScript.IsBatchKind (null), false, "IsBatchKind(null) == false");
            EqB (NbtEditScript.IsBatchKind (""), false, "IsBatchKind(\"\") == false");
            EqB (NbtEditScript.IsBatchKind ("frobnicate"), false, "IsBatchKind(`frobnicate`) == false");
            Check (NbtEditScript.IsBatchKind (" SelectClear "), "регистр и пробелы вида не влияют (нормализация перед сверкой)");

            // AllKinds = объединение списков фаз S8…S12a без дублей (список `MoveKinds` фазы S12a
            // добавлен в пересчёт; состав прежних 27 видов не менялся)
            HashSet<string> union = new HashSet<string> (StringComparer.Ordinal);
            int total = 0;

            foreach (string k in NbtEditScript.KnownKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.ConfirmKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.BatchKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.MoveKinds) { union.Add (k); total++; }
            foreach (string k in NbtEditScript.ClearKinds) { union.Add (k); total++; }

            EqI (total, 30, "суммарно пять списков дают 30 записей (18 + 3 + 6 + 2 + 1)");
            EqI (union.Count, 30, "дублей в списках нет (AllKinds = объединение без пересечений)");
            EqB (union.Count == NbtEditScript.AllKinds.Length, true, "AllKinds ровно такой же по составу, как объединение списков");

            foreach (string k in union)
                Check (Array.IndexOf (NbtEditScript.AllKinds, k) >= 0, "AllKinds содержит вид `" + k + "`");

            Check (!NbtEditScript.IsKnownKind ("select"), "отказ на усечённом виде `select` (в списке только полные имена)");
            Check (!NbtEditScript.IsKnownKind ("selectadds"), "отказ на опечатке `selectadds`");
            Check (!NbtEditScript.IsKnownKind ("delete_selected"), "отказ на `delete_selected` (подчёркивание не канон)");
            Check (NbtEditScript.IsKnownKind ("deleteselected "), "вид с пробелом на конце нормализуется тримом → принят");
            Check (!NbtEditScript.IsKnownKind ("deleteselectedx"), "опечатка `deleteselectedx` отвергается (приростов у имени нет)");

            EqS (NbtEditScript.UnknownOperationError ("deleteselect"), "unknown operation: deleteselect",
                 "диагноз неизвестного вида не изменился (эталон S8)");

            // ---- разбор: четыре узловых вида выбора ----
            string[] pathKinds = new string[] { "selectadd", "selectdel", "selecttoggle", "selectprimary" };
            string samplePath = "/level.dat/Data/GameRules/commandBlockOutput";

            for (int i = 0; i < pathKinds.Length; i++) {
                List<NbtEditScript.EditAction> a = NbtEditScript.Parse (pathKinds[i] + ":" + samplePath);

                EqI (a.Count, 1, "разбор `" + pathKinds[i] + ":<путь>` даёт одну операцию");
                EqS (a[0].Kind, pathKinds[i], "Kind == `" + pathKinds[i] + "`");
                EqS (a[0].Path, samplePath, "Path == канонический путь узла (то же поле, что у `delete:`)");
                EqS (a[0].Value, null, "Value не используется");
                EqS (a[0].Extra, null, "Extra не используется");
                EqS (a[0].Type, null, "Type не используется");
            }

            // трим пути (в `adb shell` пробелы вокруг ':' — обычное дело)
            List<NbtEditScript.EditAction> trimmed = NbtEditScript.Parse (" selectadd : /level.dat/Data/Difficulty ");
            EqS (trimmed.Count > 0 ? trimmed[0].Kind : null, "selectadd", "пробелы вокруг вида не мешают (Kind нормализуется)");
            EqS (trimmed.Count > 1 ? "<пусто>" : (trimmed[0].Path ?? "-"), "/level.dat/Data/Difficulty",
                 "пробелы вокруг пути срезаются (тот же режим, что у `delete:`)");

            // два безаргументных вида
            List<NbtEditScript.EditAction> clear = NbtEditScript.Parse ("selectclear");
            EqI (clear.Count, 1, "`selectclear` разбирается");
            EqS (clear[0].Kind, "selectclear", "Kind == selectclear");
            EqS (clear[0].Path, null, "`selectclear` не имеет пути");
            EqS (clear[0].Value, null, "`selectclear` не имеет значения");

            List<NbtEditScript.EditAction> del = NbtEditScript.Parse ("deleteselected");
            EqI (del.Count, 1, "`deleteselected` разбирается");
            EqS (del[0].Kind, "deleteselected", "Kind == deleteselected");
            EqS (del[0].Path, null, "`deleteselected` не имеет пути (работает с набором)")
            ;
            EqS (del[0].Value, null, "`deleteselected` не имеет значения");

            // лишние сегменты у безаргументных видов игнорируются (как у `save`/`replclear`)
            List<NbtEditScript.EditAction> clearExtra = NbtEditScript.Parse ("selectclear:/level.dat/Data");
            EqI (clearExtra.Count, 1, "`selectclear:<путь>` — одна операция");
            EqS (clearExtra[0].Path, null, "лишний сегмент у selectclear НЕ уходит в Path (путь не имеет смысла)");

            // пустой путь у узлового вида: Path == "" (исполнитель обязан отверть)
            List<NbtEditScript.EditAction> emptyPath = NbtEditScript.Parse ("selectadd:");
            EqI (emptyPath.Count, 1, "`selectadd:` без пути всё равно разбирается");
            EqS (emptyPath[0].Path, "", "у `selectadd:` без второго сегмента Path — пустая строка (пустой сегмент после `:`)")
            ;
            List<NbtEditScript.EditAction> blankPath = NbtEditScript.Parse ("selectadd:   ");
            EqS (blankPath[0].Path, "", "пробельный путь тримом становится пустым (исполнитель отвергает)");

            // путь, содержащий ':', трактуется ровно как у `delete:` (консистентность разбора)
            List<NbtEditScript.EditAction> colonDel = NbtEditScript.Parse ("delete:/level.dat/Data/a:b");
            List<NbtEditScript.EditAction> colonSel = NbtEditScript.Parse ("selectadd:/level.dat/Data/a:b");
            EqS (colonSel[0].Path, colonDel[0].Path,
                 "путь с ':' разбирается ОДИНАКОВО у `delete:` и `selectadd:` (общая каноническая форма)");

            // цепочка: выбор → выбор → первичный → пакетное удаление
            List<NbtEditScript.EditAction> chain = NbtEditScript.Parse (
                "selectadd:/level.dat/Data/allowCommands;selectadd:/level.dat/Data/Difficulty;"
                + "selectadd:/level.dat/Data/DifficultyLocked;selectprimary:/level.dat/Data/allowCommands;deleteselected");

            EqI (chain.Count, 5, "цепочка из пяти операций разобрана");
            Check (chain[0].Kind == "selectadd" && chain[1].Kind == "selectadd" && chain[2].Kind == "selectadd"
                   && chain[3].Kind == "selectprimary" && chain[4].Kind == "deleteselected",
                   "порядок и виды цепочки сохранены");
            EqS (chain[3].Path, "/level.dat/Data/allowCommands", "selectprimary несёт путь в Path");
            EqS (chain[4].Path, null, "deleteselected в цепочке без пути");

            // прежние сценарии S8 не изменились: `delete:` по-прежнему одиночный вид с путём
            List<NbtEditScript.EditAction> s8 = NbtEditScript.Parse ("edit:/level.dat/Data/Difficulty:7;delete:/level.dat/Data/DifficultyLocked;save");
            EqI (s8.Count, 3, "прежняя S8-цепочка разбирается как раньше");
            Check (s8[0].Kind == "edit" && s8[0].Value == "7" && s8[1].Kind == "delete" && s8[2].Kind == "save",
                   "виды и поля S8-цепочки не тронуты");

            EqI (NbtEditScript.Parse (null).Count, 0, "Parse(null) — пустой список (без исключения)");
            EqI (NbtEditScript.Parse ("   ;  ;").Count, 0, "пустые сегменты игнорируются");

            Console.WriteLine ();
        }

        // ============================================================
        //  6. Форматы трёх новых строк — ЭТАЛОННЫМИ печатателями NbtProbeLog
        // ============================================================

        private const string Doc = "/sdcard/Download/NBTExplorerTest/level.dat";

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 6. форматы NBTE-SELECT (состояние), NBTE-DELCONFIRM, NBTE-BATCHDEL настоящими печатателями ---");

            // ---- NBTE-SELECT (состояние набора) ----
            EqS (NbtProbeLog.SelOpAdd, "add", "токен SelOpAdd");
            EqS (NbtProbeLog.SelOpRemove, "remove", "токен SelOpRemove");
            EqS (NbtProbeLog.SelOpToggle, "toggle", "токен SelOpToggle");
            EqS (NbtProbeLog.SelOpClear, "clear", "токен SelOpClear");
            EqS (NbtProbeLog.SelOpPrimary, "primary", "токен SelOpPrimary");
            EqS (NbtProbeLog.DelResultCancel, "cancel", "токен DelResultCancel (новое значение прежнего формата удаления)");

            string addLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpAdd, "/level.dat/Data/Difficulty", 1,
                                            "/level.dat/Data/Difficulty", "/level.dat/Data/Difficulty");
            });

            EqS (addLine,
                 "NBTE-SELECT " + Doc + " action=add node=/level.dat/Data/Difficulty count=1 primary=/level.dat/Data/Difficulty paths=/level.dat/Data/Difficulty",
                 "ЭТАЛОН строки выбора после add");
            RxOk (addLine, NbtProbeLog.SelectRx, "строка add разбирается эталонным SelectRx");
            EqI (Log.Count, 1, "один вызов печатателя = РОВНО ОДНА строка");
            EqS (Group (addLine, NbtProbeLog.SelectRx, "1"), Doc, "группа 1 = путь документа (файл, не узел)");
            EqS (Group (addLine, NbtProbeLog.SelectRx, "2"), "add", "группа 2 = action=");
            EqS (Group (addLine, NbtProbeLog.SelectRx, "3"), "/level.dat/Data/Difficulty", "группа 3 = node=");
            EqS (Group (addLine, NbtProbeLog.SelectRx, "4"), "1", "группа 4 = count=");
            EqS (Group (addLine, NbtProbeLog.SelectRx, "5"), "/level.dat/Data/Difficulty", "группа 5 = primary=");
            EqS (Group (addLine, NbtProbeLog.SelectRx, "6"), "/level.dat/Data/Difficulty", "группа 6 = paths=");

            string multiLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpToggle, "/level.dat/Data/SpawnY", 3,
                                            "/level.dat/Data/SpawnX",
                                            "/level.dat/Data/Difficulty,/level.dat/Data/SpawnX,/level.dat/Data/SpawnY");
            });

            EqS (multiLine,
                 "NBTE-SELECT " + Doc + " action=toggle node=/level.dat/Data/SpawnY count=3 primary=/level.dat/Data/SpawnX"
                 + " paths=/level.dat/Data/Difficulty,/level.dat/Data/SpawnX,/level.dat/Data/SpawnY",
                 "ЭТАЛОН строки выбора после toggle (несколько путей через запятую)");
            RxOk (multiLine, NbtProbeLog.SelectRx, "множественная строка выбора разбирается SelectRx");
            EqS (Group (multiLine, NbtProbeLog.SelectRx, "4"), "3", "count= — размер набора ПОСЛЕ операции");
            EqI (CountChar (Group (multiLine, NbtProbeLog.SelectRx, "6"), ','), 2, "в paths= три пути → два разделителя");

            string clearLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpClear, null, 0, null, "-");
            });

            EqS (clearLine, "NBTE-SELECT " + Doc + " action=clear node=- count=0 primary=- paths=-",
                 "ЭТАЛОН сброса набора: node/primary/paths = `-`");
            RxOk (clearLine, NbtProbeLog.SelectRx, "строка clear разбирается SelectRx");
            EqS (Group (clearLine, NbtProbeLog.SelectRx, "3"), "-", "node=- для операции без узла");
            EqS (Group (clearLine, NbtProbeLog.SelectRx, "5"), "-", "primary=- для пустого набора");

            string primaryLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpPrimary, "/level.dat/Data/GameType", 2,
                                            "/level.dat/Data/GameType", "/level.dat/Data/GameType,/level.dat/Data/SpawnX");
            });
            RxOk (primaryLine, NbtProbeLog.SelectRx, "строка primary разбирается SelectRx");
            Check (primaryLine.Contains ("action=primary"), "первичность — отдельный токен `action=primary` (набор не менялся)");

            string removeLine = LoggedEmit (delegate {
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpRemove, "/level.dat/Data/GameType", 1,
                                            "/level.dat/Data/SpawnX", "/level.dat/Data/SpawnX");
            });
            RxOk (removeLine, NbtProbeLog.SelectRx, "строка remove разбирается SelectRx");
            Check (removeLine.Contains ("action=remove"), "снятие узла — токен `action=remove`");

            foreach (string op in SelOps) {
                string line = LoggedEmit (delegate {
                    NbtProbeLog.SelectionState (Doc, op, "/level.dat/Data/Difficulty", 1, "/level.dat/Data/Difficulty", "/level.dat/Data/Difficulty");
                });

                Check (line != null && line.Contains ("action=" + op + " "), "печататель принимает токен `" + op + "`");
                RxOk (line, NbtProbeLog.SelectPattern, "строка с `" + op + "` совпадает с эталонным шаблоном SelectPattern");
            }

            // ---- NBTE-DELCONFIRM ----
            string confOk1 = LoggedEmit (delegate { NbtProbeLog.DeleteConfirm (Doc, 1, true); });
            EqS (confOk1, "NBTE-DELCONFIRM " + Doc + " count=1 result=ok", "ЭТАЛОН подтверждения (одиночный тег, согласие)");
            RxOk (confOk1, NbtProbeLog.DelConfirmRx, "строка подтверждения разбирается DelConfirmRx");
            EqI (Log.Count, 1, "одно подтверждение = РОВНО ОДНА строка");
            EqS (Group (confOk1, NbtProbeLog.DelConfirmRx, "1"), Doc, "первое поле — путь ФАЙЛА документа");
            EqS (Group (confOk1, NbtProbeLog.DelConfirmRx, "2"), "1", "count= — сколько тегов ЗАПРОШЕНО");
            EqS (Group (confOk1, NbtProbeLog.DelConfirmRx, "3"), "ok", "result=ok");

            string confCancel3 = LoggedEmit (delegate { NbtProbeLog.DeleteConfirm (Doc, 3, false); });
            EqS (confCancel3, "NBTE-DELCONFIRM " + Doc + " count=3 result=cancel", "ЭТАЛОН отказа подтверждения (3 тега)");
            RxOk (confCancel3, NbtProbeLog.DelConfirmRx, "отказ разбирается тем же регэкспом");

            string confZero = LoggedEmit (delegate { NbtProbeLog.DeleteConfirm (Doc, 0, false); });
            EqS (confZero, "NBTE-DELCONFIRM " + Doc + " count=0 result=cancel", "count=0 легален формату (пустой набор печатает вызывающая сторона)")
            ;

            string confBig = LoggedEmit (delegate { NbtProbeLog.DeleteConfirm (Doc, 1430, true); });
            EqS (confBig, "NBTE-DELCONFIRM " + Doc + " count=1430 result=ok", "счётчик без разделителей групп (region-максимум)");

            // ---- NBTE-BATCHDEL ----
            string batchOk = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 3, 3, 0, 0, "ok"); });
            EqS (batchOk, "NBTE-BATCHDEL " + Doc + " confirm=ok requested=3 deleted=3 failed=0 elided=0 result=ok",
                 "ЭТАЛОН сводки: всё удалено");
            RxOk (batchOk, NbtProbeLog.BatchDelRx, "сводка разбирается эталонным BatchDelRx");
            EqI (Log.Count, 1, "пакет = РОВНО ОДНА сводная строка");
            EqS (Group (batchOk, NbtProbeLog.BatchDelRx, "2"), "ok", "confirm=ok");
            EqS (Group (batchOk, NbtProbeLog.BatchDelRx, "3"), "3", "requested=");
            EqS (Group (batchOk, NbtProbeLog.BatchDelRx, "4"), "3", "deleted=");
            EqS (Group (batchOk, NbtProbeLog.BatchDelRx, "5"), "0", "failed=");
            EqS (Group (batchOk, NbtProbeLog.BatchDelRx, "6"), "0", "elided=");
            EqS (Group (batchOk, NbtProbeLog.BatchDelRx, "7"), "ok", "result=");

            string batchElided = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 3, 1, 0, 2, "ok"); });
            EqS (batchElided, "NBTE-BATCHDEL " + Doc + " confirm=ok requested=3 deleted=1 failed=0 elided=2 result=ok",
                 "ЭТАЛОН сводки со схлопыванием детей (родитель + 2 потомка = ОДНО удаление)");

            string batchPartial = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 3, 2, 1, 0, "partial"); });
            EqS (batchPartial, "NBTE-BATCHDEL " + Doc + " confirm=ok requested=3 deleted=2 failed=1 elided=0 result=partial",
                 "ЭТАЛОН сводки с проваленным удалением (легаси-дефект cubic)");

            string batchCancel = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, false, 3, 0, 0, 0, "cancel"); });
            EqS (batchCancel, "NBTE-BATCHDEL " + Doc + " confirm=cancel requested=3 deleted=0 failed=0 elided=0 result=cancel",
                 "ЭТАЛОН сводки на отказе подтверждения");

            string batchGateFail = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 2, 0, 0, 0, "fail"); });
            EqS (batchGateFail, "NBTE-BATCHDEL " + Doc + " confirm=ok requested=2 deleted=0 failed=0 elided=0 result=fail",
                 "ЭТАЛОН сводки, когда согласие получено, но группу отверг гейт");

            foreach (string token in BatchResults) {
                string line = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 2, 1, 1, 0, token); });
                RxOk (line, NbtProbeLog.BatchDelPattern, "сводка принимает токен result=`" + token + "`");
            }

            // ---- прежние форматы не тронуты ----
            string level = TempCopy (LevelRel, "fmt");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);

            if (doc != null) {
                DataNode data = TagsRoot (doc);
                DataNode difficulty = ChildByName (data, "Difficulty");
                Check (difficulty != null, "фикстура: Difficulty найден (для сверки прежних форматов S8)");

                if (difficulty != null) {
                    string selLegacy = LoggedEmit (delegate { NbtProbeLog.Selected (difficulty); });
                    EqS (selLegacy, "NBTE-SELECT " + difficulty.NodePath, "одиночная строка выбора S8 печатается БЕЗ изменений");
                    RxOk (selLegacy, @"^NBTE-SELECT (\S+)$", "прежний эталон `^NBTE-SELECT (\\S+)$` по-прежнему принимает её");
                    RxNo (selLegacy, NbtProbeLog.SelectRx, "одиночная строка НЕ разбирается новым SelectRx (нет action=)")
                    ;

                    RxOk (selLegacy, @"^NBTE-SELECT (\S+)$", "формат S8 не сломан");
                    RxNo (addLine, @"^NBTE-SELECT (\S+)$", "новая строка состояния НЕ разбирается прежним S8-шаблоном (появились поля)")
                    ;

                    string delOk = LoggedEmit (delegate { NbtProbeLog.Delete (difficulty, "ok"); });
                    EqS (delOk, "NBTE-DELETE " + difficulty.NodePath + " result=ok", "строка удаления S8 печатается БЕЗ изменений");
                    RxOk (delOk, @"^NBTE-DELETE (\S+) result=(ok|fail)$", "прежний S8-шаблон удаления принимает строку как раньше");

                    string delCancel = LoggedEmit (delegate { NbtProbeLog.Delete (difficulty, NbtProbeLog.DelResultCancel); });
                    EqS (delCancel, "NBTE-DELETE " + difficulty.NodePath + " result=cancel",
                         "отказ подтверждения фиксируется ПРЕЖНИМ форматом с новым значением `cancel`");
                    RxNo (delCancel, @"^NBTE-DELETE (\S+) result=(ok|fail)$",
                          "прежний шаблон S8 значения `cancel` НЕ знает (алфавит расширен фазой S11b — это зафиксировано в комментариях формата)");

                    string delByPath = LoggedEmit (delegate { NbtProbeLog.Delete (difficulty.NodePath, NbtProbeLog.DelResultCancel); });
                    EqS (delByPath, delCancel, "перегрузка Delete(<путь>, result) печатает ПОЛНОСТЬЮ ту же строку, что и Delete(<узел>, result)");

                    string delFail = LoggedEmit (delegate { NbtProbeLog.Delete (difficulty, "fail"); });
                    EqS (delFail, "NBTE-DELETE " + difficulty.NodePath + " result=fail", "значение `fail` не изменилось");

                    // прежние строки S6/S7/S9/S10a/S11a не сломаны (регресс по формату)
                    string saveLine = LoggedEmit (delegate { NbtProbeLog.Saved (Doc, "ok", null, false, true); });
                    Check ((saveLine ?? "").StartsWith ("NBTE-SAVE ", StringComparison.Ordinal), "NBTE-SAVE печатается по-прежнему");

                    string treeLine = LoggedEmit (delegate { NbtProbeLog.Tree (Doc, 115, 15, 2); });
                    EqS (treeLine, "NBTE-TREE " + Doc + " visible=115 expanded=15 maxDepth=2", "NBTE-TREE не изменился");

                    string confirmLine = LoggedEmit (delegate { NbtProbeLog.Confirm (Doc, NbtConfirmLogic.ActionOpenFile, true, true); });
                    RxOk (confirmLine, NbtProbeLog.ConfirmRx, "строка подтверждения S11a не задета");
                    RxNo (confirmLine, NbtProbeLog.DelConfirmRx, "строка S11a-подтверждения НЕ разбирается новым DelConfirmRx");
                    RxNo (confOk1, NbtProbeLog.ConfirmRx, "новая строка DELCONFIRM НЕ разбирается прежним ConfirmRx (разные форматы)")
                    ;
                }
            } else {
                Check (false, "фикстура level.dat не открылась для сверки прежних форматов");
            }

            Console.WriteLine ();
        }

        // ============================================================
        //  7. Строгость новых форматов: чужие токены, лишние и пропущенные поля
        // ============================================================

        private static void StrictFormatChecks ()
        {
            Console.WriteLine ("--- 7. строгость SelectPattern/DelConfirmPattern/BatchDelPattern: чужой action=/result=, лишние и пропущенные поля ---");

            string goodSel = "NBTE-SELECT " + Doc + " action=add node=/level.dat/Data/Difficulty count=1 primary=/level.dat/Data/Difficulty paths=/level.dat/Data/Difficulty";

            RxOk (goodSel, NbtProbeLog.SelectPattern, "эталонная строка выбора принимается");
            RxOk (goodSel + "\n", NbtProbeLog.SelectPattern,
                  "ловушка .NET: `$` пропускает завершающий перевод строки (строгость обеспечивает сам печататель, а не только якорь)")
            ;
            RxNo (goodSel + " extra=1", NbtProbeLog.SelectPattern, "лишнее поле отвергается");
            RxNo (goodSel + " ", NbtProbeLog.SelectPattern, "хвостовой пробел отвергается");
            RxNo (" " + goodSel, NbtProbeLog.SelectPattern, "leading пробел отвергается (якорь ^)");
            RxNo ("x" + goodSel, NbtProbeLog.SelectPattern, "что-то перед префиксом отвергается");
            RxNo ("NBTE-SELECTX " + Doc + " action=add node=- count=1 primary=- paths=-", NbtProbeLog.SelectPattern,
                  "похожий префикс `NBTE-SELECTX` отвергается");
            RxNo (goodSel.Replace ("action=add", "action=insert"), NbtProbeLog.SelectPattern, "чужой `action=insert` отвергается");
            RxNo (goodSel.Replace ("action=add", "action=ADD"), NbtProbeLog.SelectPattern, "регистр токена значим: `action=ADD` отвергается");
            RxNo (goodSel.Replace ("action=add", "action="), NbtProbeLog.SelectPattern, "пустой `action=` отвергается");
            RxNo (goodSel.Replace ("action=add", "action=add remove"), NbtProbeLog.SelectPattern, "пробел внутри токена отвергается");
            RxNo (goodSel.Replace ("action=add ", ""), NbtProbeLog.SelectPattern, "пропуск поля `action=` отвергается");
            RxNo (goodSel.Replace ("node=", "tag="), NbtProbeLog.SelectPattern, "чужое имя поля `tag=` отвергается");
            RxNo (goodSel.Replace ("count=1", "count=-1"), NbtProbeLog.SelectPattern, "отрицательный `count=` отвергается");
            RxNo (goodSel.Replace ("count=1", "count=1x"), NbtProbeLog.SelectPattern, "нецифровое значение `count=` отвергается");
            RxNo (goodSel.Replace ("count=1 ", ""), NbtProbeLog.SelectPattern, "пропуск поля `count=` отвергается");
            RxNo (goodSel.Replace ("primary=/level.dat/Data/Difficulty", "primary="), NbtProbeLog.SelectPattern,
                  "пустое `primary=` отвергается (пустой набор печатается как `-`)");
            RxNo (goodSel.Replace ("paths=/level.dat/Data/Difficulty", "paths="), NbtProbeLog.SelectPattern, "пустое `paths=` отвергается");
            RxNo (goodSel.Replace (" action=add node=", " node=/x action=add "), NbtProbeLog.SelectPattern,
                  "перестановка полей отвергается (порядок зафиксирован)")
            ;
            RxNo ("NBTE-SELECT /x action=clear node=- count=-1 primary=- paths=-", NbtProbeLog.SelectPattern,
                  "`count=-1` отвергается и в ветке clear");
            RxNo ("NBTE-SELECT  action=add node=- count=0 primary=- paths=-", NbtProbeLog.SelectPattern,
                  "пустой путь документа (без `-`) отвергается");
            RxNo ("NBTE-SELECT /x action=add node=/a b count=1 primary=/a b paths=/a b", NbtProbeLog.SelectPattern,
                  "пробел в пути (не санитизированный) отвергается: печататель обязан заменить его на `_`")
            ;

            foreach (string bad in ForeignSelOps) {
                RxNo ("NBTE-SELECT " + Doc + " action=" + (bad ?? "@") + " node=- count=1 primary=- paths=-",
                      NbtProbeLog.SelectPattern, "чужой токен `action=" + Show (bad) + "` отвергается");
            }

            foreach (string op in SelOps)
                RxOk ("NBTE-SELECT " + Doc + " action=" + op + " node=- count=0 primary=- paths=-",
                      NbtProbeLog.SelectPattern, "свой токен `action=" + op + "` принимается");

            // ---- DELCONFIRM ----
            string goodConf = "NBTE-DELCONFIRM " + Doc + " count=2 result=ok";

            RxOk (goodConf, NbtProbeLog.DelConfirmPattern, "эталонная строка подтверждения принимается");
            RxNo (goodConf.Replace ("result=ok", "result=yes"), NbtProbeLog.DelConfirmPattern, "чужой `result=yes` отвергается");
            RxNo (goodConf.Replace ("result=ok", "result=cancelled"), NbtProbeLog.DelConfirmPattern, "`result=cancelled` отвергается (не `cancel`)");
            RxNo (goodConf.Replace ("result=ok", "result="), NbtProbeLog.DelConfirmPattern, "пустой `result=` отвергается");
            RxNo (goodConf.Replace (" count=2", ""), NbtProbeLog.DelConfirmPattern, "пропуск `count=` отвергается");
            RxNo (goodConf.Replace ("count=2", "count=two"), NbtProbeLog.DelConfirmPattern, "нецифровой `count=` отвергается");
            RxNo (goodConf + " modified=true", NbtProbeLog.DelConfirmPattern, "лишнее поле `modified=` отвергается (это не NBTE-CONFIRM)")
            ;
            RxNo (goodConf, NbtProbeLog.ConfirmPattern, "строка DELCONFIRM не разбирается шаблоном CONFIRM (это другой домен)")
            ;
            RxNo ("NBTE-DELCONFIRMX " + Doc + " count=1 result=ok", NbtProbeLog.DelConfirmPattern, "похожий префикс отвергается");
            RxNo ("NBTE-CONFIRM " + Doc + " action=close modified=true result=cancel", NbtProbeLog.DelConfirmPattern,
                  "прежняя строка подтверждения S11a НЕ разбирается DelConfirmPattern");
            RxNo ("NBTE-DELCONFIRM " + Doc + " result=ok", NbtProbeLog.DelConfirmPattern, "подтверждение без count= не принимается");
            RxNo ("NBTE-DELCONFIRM " + Doc + " count=1 result=okx", NbtProbeLog.DelConfirmPattern, "хвостовой мусор после токена отвергается");

            foreach (string bad in ForeignResults) {
                RxNo ("NBTE-DELCONFIRM " + Doc + " count=1 result=" + (bad ?? "@"), NbtProbeLog.DelConfirmPattern,
                      "чужой `result=" + Show (bad) + "` в подтверждении удаления отвергается");
            }

            RxOk ("NBTE-DELCONFIRM " + Doc + " count=0 result=cancel", NbtProbeLog.DelConfirmPattern, "count=0 допустимо шаблоном");
            RxOk ("NBTE-DELCONFIRM - count=1 result=ok", NbtProbeLog.DelConfirmPattern, "путь-заглушка `-` допустим");

            // ---- BATCHDEL ----
            string goodBatch = "NBTE-BATCHDEL " + Doc + " confirm=ok requested=3 deleted=3 failed=0 elided=0 result=ok";

            RxOk (goodBatch, NbtProbeLog.BatchDelPattern, "эталонная сводка принимается");
            RxNo (goodBatch.Replace ("confirm=ok", "confirm=yes"), NbtProbeLog.BatchDelPattern, "чужой `confirm=yes` отвергается");
            RxNo (goodBatch.Replace ("confirm=ok ", ""), NbtProbeLog.BatchDelPattern, "пропуск `confirm=` отвергается");
            RxNo (goodBatch.Replace ("result=ok", "result=success"), NbtProbeLog.BatchDelPattern, "чужой `result=success` отвергается");
            RxNo (goodBatch.Replace ("result=ok", "result=OK"), NbtProbeLog.BatchDelPattern, "регистр токена значим: `result=OK` отвергается");
            RxNo (goodBatch.Replace (" elided=0", ""), NbtProbeLog.BatchDelPattern, "пропуск `elided=` отвергается");
            RxNo (goodBatch.Replace ("failed=0", "failed=-1"), NbtProbeLog.BatchDelPattern, "отрицательный `failed=` отвергается");
            RxNo (goodBatch.Replace ("requested=3", "requested=3, "), NbtProbeLog.BatchDelPattern, "значение со мусором отвергается");
            RxNo (goodBatch + " note=x", NbtProbeLog.BatchDelPattern, "лишнее поле `note=` отвергается");
            RxNo ("NBTE-BATCHDELS " + Doc + " confirm=ok requested=1 deleted=1 failed=0 elided=0 result=ok",
                  NbtProbeLog.BatchDelPattern, "похожий префикс `NBTE-BATCHDELS` отвергается");
            RxNo (goodBatch, NbtProbeLog.DelConfirmPattern, "сводка не разбирается шаблоном подтверждения");
            RxNo (goodBatch, NbtProbeLog.SelectPattern, "сводка не разбирается шаблоном выбора");
            RxNo ("NBTE-DELETE " + Doc + " result=cancel", NbtProbeLog.DelConfirmPattern, "строка удаления не похожа на подтверждение");
            RxNo (goodBatch.Replace (" requested=3", " requested=-3"), NbtProbeLog.BatchDelPattern, "отрицательный `requested=` отвергается");

            // печататель и шаблон согласованы: любое значение, напечатанное печатателем, разбирается
            foreach (string token in BatchResults) {
                string line = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 1, 1, 0, 0, token); });
                RxOk (line, NbtProbeLog.BatchDelRx, "напечатанный токен `" + token + "` разбирается BatchDelRx");
            }

            // защитная ветка: печататель печатает `-` для пустых токенов, и шаблон такую строку ОТВЕРгает
            string defensive = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 1, 1, 0, 0, "banana"); });
            EqS (defensive, "NBTE-BATCHDEL " + Doc + " confirm=ok requested=1 deleted=1 failed=0 elided=0 result=banana",
                 "неизвестный токен печатается КАК ЕСТЬ (печататель не чинит вызывающую сторону)")
            ;
            RxNo (defensive, NbtProbeLog.BatchDelRx, "…но эталонный регэксп её ОТВЕРГАЕТ: значит, в коде приложения такой ветки быть не должно");

            string defSel = LoggedEmit (delegate { NbtProbeLog.SelectionState (Doc, "frobnicate", null, 0, null, "-"); });
            RxNo (defSel, NbtProbeLog.SelectRx, "чужой action= в напечатанной строке тоже отвергается эталонным регэкспом");

            Console.WriteLine ();
        }

        // ============================================================
        //  8. Санитайз значений (тот же контракт, что у строк S8…S11a)
        // ============================================================

        private static void SanitizeChecks ()
        {
            Console.WriteLine ("--- 8. санитайз новых строк: пробел → `_`, перевод строки → `¶`, пусто/null → `-` ---");

            string spaced = LoggedEmit (delegate {
                NbtProbeLog.SelectionState ("/sdcard/Download/my dir/level.dat", NbtProbeLog.SelOpAdd,
                                            "/level.dat/Data/my tag", 1, "/level.dat/Data/my tag", "/level.dat/Data/my tag");
            });

            EqS (spaced,
                 "NBTE-SELECT /sdcard/Download/my_dir/level.dat action=add node=/level.dat/Data/my_tag count=1 primary=/level.dat/Data/my_tag paths=/level.dat/Data/my_tag",
                 "пробелы в пути файла и в имени тега заменены на `_` (тот же санитайз, что у NBTE-SAVE)")
            ;
            RxOk (spaced, NbtProbeLog.SelectRx, "санитизированная строка разбирается эталонным регэкспом");

            string nl = LoggedEmit (delegate {
                NbtProbeLog.SelectionState ("bad\npath", NbtProbeLog.SelOpToggle, "/x/y\nz", 2, "/x/y\nz", "/x/y\nz,/a");
            });
            EqS (nl, "NBTE-SELECT bad¶path action=toggle node=/x/y¶z count=2 primary=/x/y¶z paths=/x/y¶z,/a",
                 "перевод строки → `¶` во всех путевых полях")
            ;
            Check ((nl ?? "").IndexOf ('\n') < 0, "в строке лога НЕ ОСТАЛОСЬ переводов строк (одна физическая строка logcat)")
            ;

            string tabbed = LoggedEmit (delegate {
                NbtProbeLog.SelectionState ("/a\tb/level.dat", NbtProbeLog.SelOpRemove, "/x/y\tz", 1, "/x/y\tz", "/x/y\tz");
            });
            EqS (tabbed, "NBTE-SELECT /a_b/level.dat action=remove node=/x/y_z count=1 primary=/x/y_z paths=/x/y_z",
                 "табуляция → `_` (IsWhiteSpace целиком)")
            ;

            string empties = LoggedEmit (delegate { NbtProbeLog.SelectionState (null, null, "", 0, null, ""); });
            EqS (empties, "NBTE-SELECT - action=- node=- count=0 primary=- paths=-",
                 "пустые и null-значения становятся `-` (форма вызова для диагностики; приложение так не печатает)")
            ;

            string cyr = LoggedEmit (delegate {
                NbtProbeLog.SelectionState ("/sdcard/табличка/level.dat", NbtProbeLog.SelOpAdd, "/level.dat/таг/имя", 1, "/level.dat/таг/имя", "/level.dat/таг/имя");
            });
            Check ((cyr ?? "").Contains ("/табличка/") && (cyr ?? "").Contains ("/таг/имя"),
                   "кириллица в путях сохраняется (санитайз не троит байты)")
            ;

            // известное ограничение: имя тега с запятой делает `paths=` неоднозначным для разбора
            string comma = LoggedEmit (delegate {
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpAdd, "/level.dat/Data/a,b", 2, "/level.dat/Data/a,b", "/level.dat/Data/a,b,/level.dat/Data/c");
            });
            RxOk (comma, NbtProbeLog.SelectRx, "имя с запятой всё равно разбирается регэкспом (`\\S+` запятую не трогает)")
            ;
            EqI (CountChar (Group (comma, NbtProbeLog.SelectRx, "6"), ','), 2,
                 "ОГРАНИЧЕНИЕ: в `paths=` два пути с запятой в имени дают три разделённых запятой сегмента (каждый тег по-прежнему различим в node=/primary= и в NBTE-DELETE)")
            ;

            string confSpaced = LoggedEmit (delegate { NbtProbeLog.DeleteConfirm ("/sd/Download/my dir/level.dat", 2, false); });
            EqS (confSpaced, "NBTE-DELCONFIRM /sd/Download/my_dir/level.dat count=2 result=cancel",
                 "путь файла в подтверждении санитизируется так же");

            string confEmpty = LoggedEmit (delegate { NbtProbeLog.DeleteConfirm (null, 1, true); });
            EqS (confEmpty, "NBTE-DELCONFIRM - count=1 result=ok", "null-путь документа → `-`");

            string batchSpaced = LoggedEmit (delegate { NbtProbeLog.BatchDelete ("/d/my dir/level.dat", true, 2, 2, 0, 0, "ok"); });
            EqS (batchSpaced, "NBTE-BATCHDEL /d/my_dir/level.dat confirm=ok requested=2 deleted=2 failed=0 elided=0 result=ok",
                 "путь файла в сводке санитизируется");

            string batchEmptyDoc = LoggedEmit (delegate { NbtProbeLog.BatchDelete ("", true, 2, 1, 1, 0, "partial"); });
            EqS (batchEmptyDoc, "NBTE-BATCHDEL - confirm=ok requested=2 deleted=1 failed=1 elided=0 result=partial",
                 "пустой путь документа → `-`");

            string batchNullResult = LoggedEmit (delegate { NbtProbeLog.BatchDelete (Doc, true, 2, 2, 0, 0, null); });
            EqS (batchNullResult, "NBTE-BATCHDEL " + Doc + " confirm=ok requested=2 deleted=2 failed=0 elided=0 result=fail",
                 "null-токен результата меняется на `fail` (безопасное значение по умолчанию)")
            ;

            string deleteCancelSpaced = LoggedEmit (delegate { NbtProbeLog.Delete ("/level.dat/Data/my tag", NbtProbeLog.DelResultCancel); });
            EqS (deleteCancelSpaced, "NBTE-DELETE /level.dat/Data/my_tag result=cancel",
                 "строка отказа прежнего формата тоже санитизирует путь (значения в NBTE-DELETE не сырые)")
            ;

            Console.WriteLine ();
        }

        // ============================================================
        //  9. Сценарии: порядок и количество строк (как в DeleteSelectionCore / SelectCore)
        // ============================================================

        private static int FirstWith (List<string> lines, string prefix)
        {
            for (int i = 0; i < lines.Count; i++) {
                if ((lines[i] ?? "").StartsWith (prefix, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        private static int CountWith (List<string> lines, string prefix)
        {
            int n = 0;

            for (int i = 0; i < lines.Count; i++) {
                if ((lines[i] ?? "").StartsWith (prefix, StringComparison.Ordinal))
                    n++;
            }

            return n;
        }

        // Драйвер ПОЛИТИКИ ПЕЧАТИ скриптовых `select*` — те же самые решения, что в
        // `MainActivity.SelectCore`, но исполненные headless: набор — НАСТОЯЩИЙ чистый
        // `NbtBatchLogic.NbtSelection`, строки — НАСТОЯЩИЕ печататели `NbtProbeLog`.
        // Сама активность (Android-обвязка) headless недоступна, поэтому секция 12 отдельно
        // проверяет по исходнику, что `SelectCore` реализует РОВНО эту же политику: та же ветка
        // отказа ДО печати, та же единственная строка состояния, тот же текст диагноза.
        private static List<string> SelectPolicyLines (NbtBatchLogic.NbtSelection sel, string docPath, string kind, string path)
        {
            Log.Clear ();

            // `selectclear`: узла нет, строка состояния печатается ВСЕГДА (скриптовый ответ)
            if (kind == "selectclear") {
                sel.Clear ();
                NbtProbeLog.SelectionState (docPath, NbtProbeLog.SelOpClear, null,
                                            sel.Count, sel.Primary, sel.Describe ());

                return Log.Snapshot ();
            }

            if (string.IsNullOrEmpty (path)) {
                NbtProbeLog.Failure ("nbte-act " + kind, "node path is required: " + kind);

                return Log.Snapshot ();
            }

            NbtBatchLogic.NbtSelection.SelectionOp op;
            string token;

            if (kind == "selectadd") {
                op = sel.Add (path);
                token = NbtProbeLog.SelOpAdd;
            } else if (kind == "selectdel") {
                op = sel.Remove (path);
                token = NbtProbeLog.SelOpRemove;
            } else if (kind == "selecttoggle") {
                op = sel.Toggle (path);
                token = NbtProbeLog.SelOpToggle;
            } else {
                op = sel.TrySetPrimary (path);
                token = NbtProbeLog.SelOpPrimary;
            }

            // отказ: ОДНА NBTE-FAIL и НИКАКОЙ строки состояния (печатать «новое состояние» при
            // неизменном наборе — значит выдать отказ за успех)
            if (op == NbtBatchLogic.NbtSelection.SelectionOp.NotInSelection) {
                NbtProbeLog.Failure (docPath, "not in selection: " + path);

                return Log.Snapshot ();
            }

            if (op == NbtBatchLogic.NbtSelection.SelectionOp.InvalidArgument) {
                NbtProbeLog.Failure ("nbte-act " + kind, "node path is required: " + kind);

                return Log.Snapshot ();
            }

            // Applied и NoChange печатаются ОДИНАКОВО: во втором случае набор и первичный узел уже
            // такие, как запрошено, — это честное подтверждение текущего состояния, а не отказ
            NbtProbeLog.SelectionState (docPath, token, path, sel.Count, sel.Primary, sel.Describe ());

            return Log.Snapshot ();
        }

        // Ровно та последовательность вызовов, что делает `MainActivity.DeleteSelectionCore`
        // (шаги 1-4) — но ЭТАЛОННЫМИ печатателями. Порядок строк — контракт смоука.
        private static void ScenarioSequenceChecks ()
        {
            Console.WriteLine ("--- 9. сценарии: DELCONFIRM до строк удаления, сводка после, одиночный выбор без сводки, политика исходов SelectionOp ---");

            string p1 = "/level.dat/Data/allowCommands";
            string p2 = "/level.dat/Data/Difficulty";
            string p3 = "/level.dat/Data/DifficultyLocked";

            // ---- сценарий 1: пакет из трёх тегов, пользователь ОТКАЗАЛСЯ ----
            List<string> cancel = LoggedAll (delegate {
                NbtProbeLog.DeleteConfirm (Doc, 3, false);

                NbtProbeLog.Delete (p1, NbtProbeLog.DelResultCancel);
                NbtProbeLog.Delete (p2, NbtProbeLog.DelResultCancel);
                NbtProbeLog.Delete (p3, NbtProbeLog.DelResultCancel);

                NbtProbeLog.BatchDelete (Doc, false, 3, 0, 0, 0, "cancel");
            });

            EqI (cancel.Count, 5, "отказ пакета: 5 строк (подтверждение + 3 удаления + сводка)");
            EqI (CountWith (cancel, "NBTE-DELCONFIRM"), 1, "подтверждение — РОВНО ОДНА строка");
            EqI (CountWith (cancel, "NBTE-DELETE"), 3, "по одной строке удаления на каждый запрошенный тег");
            EqI (CountWith (cancel, "NBTE-BATCHDEL"), 1, "сводка — РОВНО ОДНА строка");
            Check (FirstWith (cancel, "NBTE-DELCONFIRM") < FirstWith (cancel, "NBTE-DELETE"),
                   "DELCONFIRM идёт ДО строк удаления (контракт порядка)");
            Check (FirstWith (cancel, "NBTE-BATCHDEL") > cancel.Count - 2, "сводка — ПОСЛЕДНЕЙ строкой пакета");
            EqI (CountWith (cancel, "NBTE-DELETE " + p1 + " result=cancel"), 1, "отказ зафиксирован точным значением `result=cancel`")
            ;
            EqI (CountWith (cancel, " result=ok"), 0, "ни одной строки с `result=ok`: узлы не удалены")
            ;
            Check (cancel[0].Contains ("count=3 result=cancel"), "подтверждение называет число запрошенных тегов  [факт=" + Show (cancel.Count > 0 ? cancel[0] : null) + "]");
            Check (cancel[cancel.Count - 1].Contains ("deleted=0 failed=0 elided=0 result=cancel"), "сводка отказа: нулевые счётчики")
            ;

            // ---- сценарий 2: пакет из трёх тегов, согласие, все удалены ----
            List<string> ok3 = LoggedAll (delegate {
                NbtProbeLog.DeleteConfirm (Doc, 3, true);

                NbtProbeLog.Delete (p1, "ok");
                NbtProbeLog.Delete (p2, "ok");
                NbtProbeLog.Delete (p3, "ok");

                NbtProbeLog.BatchDelete (Doc, true, 3, 3, 0, 0, "ok");
            });

            EqI (ok3.Count, 5, "успешный пакет: 5 строк");
            EqS (ok3[0], "NBTE-DELCONFIRM " + Doc + " count=3 result=ok", "первая строка — подтверждение согласия");
            EqS (ok3[ok3.Count - 1], "NBTE-BATCHDEL " + Doc + " confirm=ok requested=3 deleted=3 failed=0 elided=0 result=ok",
                 "последняя строка — сводка успеха");
            EqI (CountWith (ok3, "NBTE-DELETE"), 3, "три строки удаления прежнего формата");

            // ---- сценарий 3: ОДИНОЧНЫЙ выбор — подтверждения есть, сводки НЕТ ----
            List<string> single = LoggedAll (delegate {
                NbtProbeLog.DeleteConfirm (Doc, 1, true);
                NbtProbeLog.Delete (p2, "ok");
            });

            EqI (single.Count, 2, "одиночное удаление: 2 строки (подтверждение + удаление)")
            ;
            EqI (CountWith (single, "NBTE-BATCHDEL"), 0, "сводной строки при выборе из одного тега НЕТ (правило `count > 1`)");
            EqS (single[0], "NBTE-DELCONFIRM " + Doc + " count=1 result=ok", "подтверждение печатается и при count=1 (требование фазы)")
            ;

            List<string> singleCancel = LoggedAll (delegate {
                NbtProbeLog.DeleteConfirm (Doc, 1, false);
                NbtProbeLog.Delete (p2, NbtProbeLog.DelResultCancel);
            });

            EqI (singleCancel.Count, 2, "одиночный отказ: 2 строки");
            EqI (CountWith (singleCancel, "NBTE-BATCHDEL"), 0, "сводки нет и при одиночном отказе");
            EqI (CountWith (singleCancel, "NBTE-DELCONFIRM"), 1, "подтверждение одиночного удаления печатается всегда")
            ;

            // ---- сценарий 4: родитель + два потомка (схлопывание) ----
            List<string> elided = LoggedAll (delegate {
                NbtProbeLog.DeleteConfirm (Doc, 3, true);
                NbtProbeLog.Delete ("/level.dat/Data/GameRules", "ok");
                NbtProbeLog.BatchDelete (Doc, true, 3, 1, 0, 2, "ok");
            });

            EqI (elided.Count, 3, "родитель + 2 потомка: 3 строки (подтверждение, ОДНО удаление, сводка)")
            ;
            EqI (CountWith (elided, "NBTE-DELETE"), 1, "удаление ОДНО: десктопная семантика ElideChildren без «улучшений»")
            ;
            Check (elided[elided.Count - 1].Contains ("requested=3 deleted=1 failed=0 elided=2 result=ok"),
                   "сводка честная: запрошено 3, удалён 1, схлопнуто 2")
            ;

            // ---- сценарий 5: отказ группового гейта (согласие получено, удалять нельзя) ----
            List<string> gate = LoggedAll (delegate {
                NbtProbeLog.DeleteConfirm (Doc, 2, true);
                NbtProbeLog.Failure (Doc, "delete refused (not deletable): /level.dat");
                NbtProbeLog.BatchDelete (Doc, true, 2, 0, 0, 0, "fail");
            });

            EqI (CountWith (gate, "NBTE-DELETE"), 0, "при отказе гейта строк удаления НЕТ (ничего не удалено)")
            ;
            EqI (CountWith (gate, "NBTE-FAIL"), 1, "причина отказа — одна NBTE-FAIL (диагноз группы)")
            ;
            Check (gate[gate.Count - 1].Contains ("confirm=ok requested=2 deleted=0 failed=0 elided=0 result=fail"),
                   "сводка отражает и согласие пользователя, и отказ гейта")
            ;

            // ---- сценарий 6: последовательность выбора (строки состояния + прежняя строка S8) ----
            // Долгий тап по НЕвыбранному узлу печатает и прежнюю одиночную строку S8, и строку
            // состояния; тап по уже выбранному узлу — ТОЛЬКО строку состояния (прежняя строка
            // означала бы «узел выбран», что было бы неправдой).
            CapNode legacyNode = new CapNode ("allowCommands", GroupCapabilities.MultiMixedType, true);
            string legacyPath = legacyNode.NodePath;

            List<string> sel = LoggedAll (delegate {
                NbtProbeLog.Selected (legacyNode);
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpToggle, p1, 1, p1, p1);
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpToggle, p2, 2, p2, p1 + "," + p2);
                NbtProbeLog.SelectionState (Doc, NbtProbeLog.SelOpToggle, p1, 1, p2, p2);
                NbtProbeLog.DeleteConfirm (Doc, 1, true);
                NbtProbeLog.Delete (p2, "ok");
            });

            EqI (CountWith (sel, "NBTE-SELECT"), 4, "три строки состояния набора + одна прежняя одиночная строка выбора");
            EqI (CountWith (sel, "NBTE-SELECT " + Doc + " action="), 3, "строки СОСТОЯНИЯ различимы полем `action=`");
            EqS (sel.Count > 0 ? sel[0] : null, "NBTE-SELECT " + legacyPath,
                 "первой идёт прежняя строка выбора S8 (её формат не тронут: только путь узла)");
            RxNo (sel.Count > 0 ? sel[0] : null, NbtProbeLog.SelectRx,
                  "прежняя одиночная строка НЕ разбирается эталонным шаблоном состояния (полей нет)");
            Check (sel.Count > 3 && sel[3] == "NBTE-SELECT " + Doc + " action=toggle node=" + p1 + " count=1 primary=" + p2 + " paths=" + p2,
                   "снятие узла описывает УМЕНЬШЕНИЕ набора (count=1): при снятии прежняя строка не печатается, иначе она врала бы");
            EqI (CountWith (sel, "NBTE-DELCONFIRM"), 1, "подтверждение одиночного удаления — одна строка после выбора");
            EqI (CountWith (sel, "NBTE-BATCHDEL"), 0, "сводки нет: к моменту удаления в наборе один тег");

            // ---- сценарий 7: политика исходов `SelectionOp` при скриптовых `select*` ----
            //
            // Ровно те случаи, что проверялись смоуком на устройстве (дефект, который чинит фаза
            // S11b: булев API смешивал «менять нечего» и «узла нет в наборе», из-за чего
            // `selectprimary` по уже первичному пути давал ложный `NBTE-FAIL … not in selection`).
            // Набор — НАСТОЯЩИЙ `NbtBatchLogic.NbtSelection`, строки — НАСТОЯЩИЕ печататели; что
            // `MainActivity.SelectCore` принимает те же решения по тем же условиям — секция 12.
            NbtBatchLogic.NbtSelection psel = new NbtBatchLogic.NbtSelection ();
            string q1 = "/level.dat/Data/Difficulty";
            string q2 = "/level.dat/Data/LevelName";
            string q3 = "/level.dat/Data/GameType";
            string qX = "/level.dat/Data/__ne_v_nabore__";

            List<string> add1 = SelectPolicyLines (psel, Doc, "selectadd", q1);
            EqI (add1.Count, 1, "selectadd нового пути: РОВНО ОДНА строка состояния");
            EqS (add1.Count > 0 ? add1[0] : null,
                 "NBTE-SELECT " + Doc + " action=add node=" + q1 + " count=1 primary=" + q1 + " paths=" + q1,
                 "ЭТАЛОН строки состояния после selectadd");
            RxOk (add1.Count > 0 ? add1[0] : null, NbtProbeLog.SelectRx, "она же разбирается эталонным SelectRx");

            List<string> add2 = SelectPolicyLines (psel, Doc, "selectadd", q1);
            EqI (add2.Count, 1, "ПОВТОРНЫЙ selectadd того же пути: по-прежнему ровно одна строка состояния");
            EqS (add2.Count > 0 ? add2[0] : null, add1.Count > 0 ? add1[0] : null,
                 "строка повторного selectadd идентична первой: набор и первичный узел не изменились (NoChange)")
            ;
            EqI (CountWith (add2, "NBTE-FAIL"), 0, "повторный selectadd НЕ даёт NBTE-FAIL (это не отказ)")
            ;
            EqS (Group (add2.Count > 0 ? add2[0] : null, NbtProbeLog.SelectRx, "4"), "1", "count= не вырос: выбор — МНОЖЕСТВО")
            ;

            List<string> primarySame = SelectPolicyLines (psel, Doc, "selectprimary", q1);
            EqI (primarySame.Count, 1, "selectprimary по УЖЕ первичному пути: ровно одна строка состояния");
            Check ((primarySame.Count > 0 ? primarySame[0] : "").Contains ("action=primary"),
                   "…с полем `action=primary` (состав набора не менялся)")
            ;
            EqI (CountWith (primarySame, "NBTE-FAIL"), 0,
                 "НИКАКОЙ NBTE-FAIL при повторном selectprimary — именно этот ложный отказ и чинит фаза S11b")
            ;
            EqS (Group (primarySame.Count > 0 ? primarySame[0] : null, NbtProbeLog.SelectRx, "5"), q1,
                 "primary= остался тем же путём (менять было нечего)")
            ;

            SelectPolicyLines (psel, Doc, "selectadd", q2);
            SelectPolicyLines (psel, Doc, "selectadd", q3);

            List<string> primaryMoved = SelectPolicyLines (psel, Doc, "selectprimary", q2);
            EqS (Group (primaryMoved.Count > 0 ? primaryMoved[0] : null, NbtProbeLog.SelectRx, "5"), q2,
                 "selectprimary по выбранному, но НЕ первичному пути меняет `primary=`")
            ;
            EqS (Group (primaryMoved.Count > 0 ? primaryMoved[0] : null, NbtProbeLog.SelectRx, "4"), "3",
                 "…НЕ меняя состав набора (count= по-прежнему 3)")
            ;
            EqS (Group (primaryMoved.Count > 0 ? primaryMoved[0] : null, NbtProbeLog.SelectRx, "6"), q1 + "," + q2 + "," + q3,
                 "`paths=` — порядок ДОБАВЛЕНИЯ, первичность его не переставляет")
            ;

            List<string> delMissing = SelectPolicyLines (psel, Doc, "selectdel", qX);
            EqI (delMissing.Count, 1, "selectdel по пути ВНЕ набора: РОВНО ОДНА строка");
            EqS (delMissing.Count > 0 ? delMissing[0] : null,
                 "NBTE-FAIL " + Doc + " error=not in selection: " + qX,
                 "…это NBTE-FAIL с текстом `not in selection: <путь>` (единственный формат без санитайза: пробелы сохранены)")
            ;
            EqI (CountWith (delMissing, "NBTE-SELECT"), 0, "и НИКАКОЙ строки `action=remove`: набор не менялся")
            ;
            EqI (CountWith (delMissing, "action=remove"), 0, "отказ не печатает строку состояния ни в каком виде")
            ;
            EqI (psel.Count, 3, "состав набора после отказа не тронут")
            ;
            EqS (psel.Primary, q2, "отказ не тронул первичный узел")
            ;
            RxNo (delMissing.Count > 0 ? delMissing[0] : null, NbtProbeLog.SelectRx,
                  "строка отказа НЕ разбирается шаблоном состояния (это другой формат)");

            List<string> delPrimary = SelectPolicyLines (psel, Doc, "selectdel", q2);
            EqI (delPrimary.Count, 1, "selectdel по ПЕРВИЧНОМУ пути: одна строка состояния");
            EqS (Group (delPrimary.Count > 0 ? delPrimary[0] : null, NbtProbeLog.SelectRx, "5"), q3,
                 "первичность перешла к ПОСЛЕДНЕМУ оставшемуся в порядке добавления (видно в `primary=`)")
            ;
            EqS (Group (delPrimary.Count > 0 ? delPrimary[0] : null, NbtProbeLog.SelectRx, "4"), "2",
                 "count= — размер набора ПОСЛЕ снятия")
            ;
            EqS (Group (delPrimary.Count > 0 ? delPrimary[0] : null, NbtProbeLog.SelectRx, "6"), q1 + "," + q3,
                 "снятого пути нет в `paths=`, порядок остальных сохранён")
            ;
            EqI (CountWith (delPrimary, "NBTE-FAIL"), 0, "успешное снятие не даёт диагноза")
            ;

            List<string> clear1 = SelectPolicyLines (psel, Doc, "selectclear", null);
            EqI (clear1.Count, 1, "selectclear по непустому набору: одна строка `action=clear`");
            EqS (clear1.Count > 0 ? clear1[0] : null,
                 "NBTE-SELECT " + Doc + " action=clear node=- count=0 primary=- paths=-",
                 "ЭТАЛОН сброса: node/primary/paths = `-`");

            List<string> clear2 = SelectPolicyLines (psel, Doc, "selectclear", null);
            EqI (clear2.Count, 1, "СКРИПТОВЫЙ selectclear при УЖЕ пустом наборе отвечает ВСЕГДА: строка состояния есть")
            ;
            EqS (clear2.Count > 0 ? clear2[0] : null, clear1.Count > 0 ? clear1[0] : null,
                 "обе строки идентичны (NoChange): скриптовый прогон обязан видеть ответ на каждую команду")
            ;
            EqI (CountWith (clear2, "NBTE-FAIL"), 0, "и отказа нет: очистка пустого набора — не ошибка")
            ;
            // Интерактивный `ClearSelection` — НАОБОРОТ: при пустом наборе строки нет (это не событие
            // пользователя).Headless-исполнения у метода нет, поэтому контракт проверяется по
            // исходнику в секции 12 (условие `changed` перед печатью).

            List<string> badArg = SelectPolicyLines (psel, Doc, "selectadd", "");
            EqI (badArg.Count, 1, "selectadd без пути: ровно одна строка диагноза");
            EqS (badArg.Count > 0 ? badArg[0] : null,
                 "NBTE-FAIL nbte-act selectadd error=node path is required: selectadd",
                 "InvalidArgument — прежний диагноз `node path is required: <вид>`")
            ;
            EqI (CountWith (badArg, "NBTE-SELECT"), 0, "при InvalidArgument строки состояния нет")
            ;
            EqI (psel.Count, 0, "и набор не изменился")
            ;

            Console.WriteLine ();
        }
        // ============================================================
        //  10. РЕАЛЬНЫЕ удаления на копии level.dat
        // ============================================================

        private static void RealLevelDeleteChecks ()
        {
            Console.WriteLine ("--- 10. реальные удаления на копии level.dat: 36 → 33, родитель с поддеревом, отказ гейта, несуществующий путь ---");

            // ---- (А) три СОСЕДНИХ тега `Data` ----
            string pathA = TempCopy (LevelRel, "del-three");
            NbtFileDataNode docA = NbtFileDataNode.TryCreateFrom (pathA);
            Check (docA != null, "(А) копия level.dat открыта");

            if (docA != null) {
                DataNode dataA = TagsRoot (docA);
                List<string> namesA = ChildNames (dataA);
                EqI (namesA.Count, 36, "(А) ДО удаления: `Data` = 36 детей (бейзлайн report.md §4)");

                string n1 = namesA[0];
                string n2 = namesA[1];
                string n3 = namesA[2];

                EqS (n1, "allowCommands", "(А) первый соседний тег фикстуры");
                EqS (n2, "Difficulty", "(А) второй соседний тег фикстуры");
                EqS (n3, "DifficultyLocked", "(А) третий соседний тег фикстуры");

                NbtBatchLogic.NbtSelection selA = new NbtBatchLogic.NbtSelection ();
                selA.Add ("/level.dat/Data/" + n1);
                selA.Add ("/level.dat/Data/" + n2);
                selA.Add ("/level.dat/Data/" + n3);

                NbtBatchLogic.DeletePlan planA = NbtBatchLogic.BuildDeletePlan (docA, selA);

                EqI (planA.Requested, 3, "(А) план: запрошено 3");
                EqI (planA.Resolved, 3, "(А) план: все 3 разыменованы");
                EqB (planA.GatePassed, true, "(А) групповой гейт пройден (три соседа одного compoundа)");
                EqI (planA.TargetCount, 3, "(А) целей удаления три");
                EqI (planA.Elided, 0, "(А) схлопывания нет (узлы — соседи, не родитель и потомок)");
                EqB (planA.IsExecutable, true, "(А) план исполним");

                ExecutePlan (planA);

                EqI (planA.Deleted, 3, "(А) модель подтвердила: удалено 3");
                EqI (planA.Failed, 0, "(А) провалов нет");
                EqI (ChildNames (dataA).Count, 33, "(А) ПОСЛЕ: у `Data` 33 ребёнка (36 → 33)");
                Check (ChildByName (dataA, n1) == null && ChildByName (dataA, n2) == null && ChildByName (dataA, n3) == null,
                       "(А) все три имени исчезли из контейнера");
                Check (ChildByName (dataA, "hardcore") != null, "(А) соседний четвёртый тег (`hardcore`) НЕ задет");
                EqS (NbtBatchLogic.ResultToken (true, true, 3, planA.Deleted, planA.Failed, planA.Elided), "ok",
                     "(А) сводный токен по фактическим счётчикам = `ok`");

                docA.Save ();

                NbtFileDataNode againA = NbtFileDataNode.TryCreateFrom (pathA);
                Check (againA != null, "(А) сохранённая копия перечитана свежим экземпляром");

                if (againA != null) {
                    List<string> namesR = ChildNames (TagsRoot (againA));
                    EqI (namesR.Count, 33, "(А) перечитывание с ДИСКА: 33 ребёнка (удаление дошло до файла)")
                    ;
                    Check (!namesR.Contains (n1) && !namesR.Contains (n2) && !namesR.Contains (n3),
                           "(А) в перечитанном файле удалённых тегов нет")
                    ;
                    Check (namesR.Count == 33 && namesR.Contains ("hardcore"), "(А) остальные 33 тега на месте")
                    ;
                }

                Check (Sha256 (pathA) != LevelSha, "(А) байты копии ИЗМЕНИЛИСЬ (файл реально перезаписан)")
                ;
            }

            // ---- (Б) родитель + потомки: удаляется ОДИН узел с поддеревом ----
            string pathB = TempCopy (LevelRel, "del-elide");
            NbtFileDataNode docB = NbtFileDataNode.TryCreateFrom (pathB);
            Check (docB != null, "(Б) копия level.dat открыта (элизация)");

            if (docB != null) {
                DataNode dataB = TagsRoot (docB);
                DataNode rulesB = ChildByName (dataB, "GameRules");
                if (rulesB != null)
                    rulesB.Expand ();
                int rulesKids = (rulesB != null) ? rulesB.Nodes.Count : -1;
                EqI (rulesKids, 15, "(Б) фикстура: у `GameRules` 15 детей (эталон report.md §4)");

                NbtBatchLogic.NbtSelection selB = new NbtBatchLogic.NbtSelection ();
                selB.Add ("/level.dat/Data/GameRules");
                selB.Add ("/level.dat/Data/GameRules/commandBlockOutput");
                selB.Add ("/level.dat/Data/GameRules/doDaylightCycle");

                NbtBatchLogic.DeletePlan planB = NbtBatchLogic.BuildDeletePlan (docB, selB);

                EqI (planB.Requested, 3, "(Б) запрошено 3 пути");
                EqI (planB.Resolved, 3, "(Б) все три найдены");
                EqI (planB.Elided, 2, "(Б) двое схлопнуты как потомки выбранного родителя")
                ;
                EqI (planB.TargetCount, 1, "(Б) ОДНА цель удаления — ровно как на десктопе (`ElideChildren` перед циклом)");
                Check (planB.Targets.Count > 0 && planB.Targets[0].NodePathName == "GameRules", "(Б) цель — родитель");

                ExecutePlan (planB);

                EqI (planB.Deleted, 1, "(Б) удалён один узел");
                EqI (planB.Failed, 0, "(Б) провалов нет");
                EqI (ChildNames (dataB).Count, 35, "(Б) у `Data` стало 35 детей (36 − 1)")
                ;
                Check (ChildByName (dataB, "GameRules") == null, "(Б) `GameRules` исчез")
                ;
                EqS (NbtBatchLogic.ResultToken (true, true, 3, planB.Deleted, planB.Failed, planB.Elided), "ok",
                     "(Б) 1 удаление + 2 схлопнутых = запрошено 3 → токен `ok` (схлопнутые НЕ считаются провалом)");

                docB.Save ();
                NbtFileDataNode againB = NbtFileDataNode.TryCreateFrom (pathB);
                Check (againB != null, "(Б) сохранённая копия перечитана");

                if (againB != null) {
                    DataNode dataR = TagsRoot (againB);
                    EqI (ChildNames (dataR).Count, 35, "(Б) на диске: 35 детей у `Data`")
                    ;
                    Check (ChildByName (dataR, "GameRules") == null, "(Б) на диске `GameRules` нет (вместе с поддеревом из 15 тегов)")
                    ;
                    Check (ChildByName (dataR, "LevelName") != null && ChildByName (dataR, "GameType") != null,
                           "(Б) соседние теги выжили (удалено ровно запрошенное поддерево)")
                    ;
                }
            }

            // ---- (В) отказ группового гейта: НЕ удалено ничего ----
            string pathC = TempCopy (LevelRel, "del-gate");
            NbtFileDataNode docC = NbtFileDataNode.TryCreateFrom (pathC);
            Check (docC != null, "(В) копия level.dat открыта (отказ гейта)");

            if (docC != null) {
                DataNode dataC = TagsRoot (docC);

                NbtBatchLogic.NbtSelection selC = new NbtBatchLogic.NbtSelection ();
                selC.Add ("/level.dat");
                selC.Add ("/level.dat/Data/Difficulty");

                NbtBatchLogic.DeletePlan planC = NbtBatchLogic.BuildDeletePlan (docC, selC);

                EqB (planC.GatePassed, false, "(В) группа отвергнута предикатом: у узла документа нет `NodeCapabilities.Delete`")
                ;
                EqS (planC.Refusal, "notdeletable", "(В) токен отказа — `notdeletable`");
                EqI (planC.TargetCount, 0, "(В) целей нет → цикл удаления не запускается")
                ;
                EqB (planC.IsExecutable, false, "(В) план НЕ исполним");
                EqI (planC.Blocked.Count, 1, "(В) причина одна (десктопный `return false` на первом же отказе)");

                ExecutePlan (planC);

                EqI (planC.Deleted, 0, "(В) удалено ноль");
                EqI (planC.Failed, 0, "(В) и провалов ноль: попыток не было")
                ;
                EqI (ChildNames (dataC).Count, 36, "(В) у `Data` по-прежнему 36 детей")
                ;
                Check (ChildByName (dataC, "Difficulty") != null, "(В) Difficulty на месте (ничего не удалено)")
                ;
                EqS (Sha256 (pathC), LevelSha, "(В) байты копии НЕ менялись: отказ ничего не пишет")
                ;
                EqS (NbtBatchLogic.ResultToken (true, false, 2, 0, 0, 0), "fail", "(В) сводный токен при отказе гейта = `fail`");
            }

            // ---- (Г) несуществующий путь: отказ всей группы ----
            string pathD = TempCopy (LevelRel, "del-missing");
            NbtFileDataNode docD = NbtFileDataNode.TryCreateFrom (pathD);
            Check (docD != null, "(Г) копия level.dat открыта (несуществующий путь)");

            if (docD != null) {
                DataNode dataD = TagsRoot (docD);

                NbtBatchLogic.DeletePlan planD = NbtBatchLogic.BuildDeletePlan (docD, new string[] {
                    "/level.dat/Data/Difficulty",
                    "/level.dat/Data/GameRules/__нет__",
                });

                EqS (planD.Refusal, "notfound", "(Г) токен отказа — `notfound`");
                EqI (planD.Missing.Count, 1, "(Г) один путь в Missing");
                EqI (planD.TargetCount, 0, "(Г) целей нет: молча удалить «что-то одно» нельзя")
                ;
                ExecutePlan (planD);
                EqI (planD.Deleted, 0, "(Г) удалено ноль");
                EqI (ChildNames (dataD).Count, 36, "(Г) детей по-прежнему 36")
                ;
                Check (ChildByName (dataD, "Difficulty") != null, "(Г) найденный узел тоже НЕ удалён (отказ всей группы)")
                ;
                EqS (Sha256 (pathD), LevelSha, "(Г) байты копии не изменились")
                ;
            }

            // ---- (Д) одиночный выбор: групповая проверка НЕ вызывается, удаление проходит ----
            string pathE = TempCopy (LevelRel, "del-single");
            NbtFileDataNode docE = NbtFileDataNode.TryCreateFrom (pathE);
            Check (docE != null, "(Д) копия level.dat открыта (одиночный выбор)");

            if (docE != null) {
                DataNode dataE = TagsRoot (docE);
                NbtBatchLogic.DeletePlan planE = NbtBatchLogic.BuildDeletePlan (docE, new string[] { "/level.dat/Data/hardcore" });

                EqI (planE.Requested, 1, "(Д) запрошен один тег");
                EqB (planE.GatePassed, true, "(Д) гейт пройден без групповой проверки (`nodes.Count > 1` — десктопный guard)")
                ;
                EqB (planE.ElideChildrenApplied, true, "(Д) флаг схлопывания всё равно снят (у модели он есть)");
                ExecutePlan (planE);
                EqI (planE.Deleted, 1, "(Д) удалён один узел");
                EqI (ChildNames (dataE).Count, 35, "(Д) детей стало 35");
                docE.Save ();
                NbtFileDataNode againE = NbtFileDataNode.TryCreateFrom (pathE);
                EqI (againE != null ? ChildNames (TagsRoot (againE)).Count : -1, 35, "(Д) перечитывание подтверждает 35 детей");
            }

            // ---- (Е) легаси-особенность модели: ПУТЬ И ИМЯ теряются при мутации ----
            //
            // Это ЭТАЛОН того, почему `DeleteNodeCore`/`CutNodeCore` обязаны снимать снимок ДО вызова
            // (см. секцию 12). Модель НЕ правится:
            //   • `DataNodeCollection.Remove` обнуляет `Parent` узла (`NBTModel\Data\DataNodeCollection.cs:123`);
            //   • `DataNode.NodePath` без родителя строит путь как `/*`, потому что пустое имя модель
            //     заменяет на `*` (`NBTModel\Data\Nodes\DataNode.cs:182-191`);
            //   • `TagDataNode.NodeName` берётся из контейнера (`TagParent == base.Parent`), поэтому у
            //     откреплённого узла имя становится `null` (`NBTModel\Data\Nodes\TagDataNode.cs:153-156, 206-215`).
            string pathF = TempCopy (LevelRel, "legacy-detach");
            NbtFileDataNode docF = NbtFileDataNode.TryCreateFrom (pathF);
            Check (docF != null, "(Е) копия level.dat открыта (легаси-особенность открепления)");

            if (docF != null) {
                DataNode dataF = TagsRoot (docF);

                // --- удаление: путь теряется, имя тега живёт в контейнере до открепления ---
                DataNode delNode = ChildByName (dataF, "Difficulty");
                Check (delNode != null, "(Е) `Difficulty` найден (ветка удаления)");

                if (delNode != null) {
                    string preDelPath = delNode.NodePath;
                    EqS (preDelPath, "/level.dat/Data/Difficulty", "(Е) ДО удаления путь узла — канон фикстуры");
                    EqB (delNode.CanDeleteNode, true, "(Е) `CanDeleteNode` снят ДО удаления");

                    bool delOk = delNode.DeleteNode ();
                    EqB (delOk, true, "(Е) модель вернула true (тег удалён из compoundа)");
                    EqS (delNode.NodePath, "/*", "(Е) ЛЕГАСИ: ПОСЛЕ `DeleteNode ()` у откреплённого узла `NodePath == /*`")
                    ;
                    Check (delNode.Parent == null, "(Е) причина именно в откреплении: `Parent == null`")
                    ;
                    EqS (delNode.NodePath, "/*", "(Е) повторное чтение `NodePath` тоже `/*`: снимок нельзя взять «чуть позже»")
                    ;

                    string legacyDel = LoggedEmit (delegate { NbtProbeLog.Delete (delNode, "ok"); });
                    EqS (legacyDel, "NBTE-DELETE /* result=ok",
                         "(Е) ЕСЛИ печатать по узлу ПОСЛЕ мутации — строка теряет тег (дефект смока `NBTE-DELETE /*`)");
                    RxOk (legacyDel, @"^NBTE-DELETE (\S+) result=(ok|fail)$",
                          "(Е) сломанная строка ФОРМАЛЬНО проходит прежним шаблоном: поймать её может только эталон пути")
                    ;

                    string fixedDel = LoggedEmit (delegate { NbtProbeLog.Delete (preDelPath, "ok"); });
                    EqS (fixedDel, "NBTE-DELETE /level.dat/Data/Difficulty result=ok",
                         "(Е) ЭТАЛОН: путь снят ДО мутации → `NBTE-DELETE /level.dat/Data/Difficulty result=ok`");
                    Check (fixedDel != legacyDel, "(Е) пред-снимок и послеснимок РАЗНЫ: тихая потеря идентификатора обнаруживаем")
                    ;
                    RxOk (fixedDel, @"^NBTE-DELETE (\S+) result=(ok|fail)$", "(Е) эталонная строка разбирается прежним S8-шаблоном")
                    ;
                }

                // --- вырезание: теряются и путь, и имя (тип остаётся: тег живёт) ---
                NbtClipboardController.Initialize (new ProbeClipboard ());

                DataNode cutNode = ChildByName (dataF, "LevelName");
                Check (cutNode != null, "(Е) `LevelName` найден (ветка вырезания)");

                if (cutNode != null) {
                    string preCutPath = cutNode.NodePath;
                    string preCutName = cutNode.NodeName;
                    string preCutType = TagTypeOf (cutNode);

                    EqS (preCutPath, "/level.dat/Data/LevelName", "(Е) ДО `CutNode ()` путь узла — канон фикстуры");
                    EqS (preCutName, "LevelName", "(Е) ДО `CutNode ()` имя читается из контейнера");
                    EqS (preCutType, "TAG_STRING", "(Е) тип тега фикстуры — TAG_STRING");

                    bool cutOk = cutNode.CutNode ();
                    EqB (cutOk, true, "(Е) `TagDataNode.CutNode ()` вернул true (тег в буфере, узел откреплён)")
                    ;
                    EqS (cutNode.NodePath, "/*", "(Е) ЛЕГАСИ: ПОСЛЕ `CutNode ()` путь откреплённого узла тоже `/*`")
                    ;
                    Check (string.IsNullOrEmpty (cutNode.NodeName),
                           "(Е) ЛЕГАСИ: ПОСЛЕ `CutNode ()` имя из откреплённого узла НЕДОСТУПНО (null/пусто)")
                    ;
                    EqS (TagTypeOf (cutNode), "TAG_STRING", "(Е) тип при откреплении НЕ теряется (сам `TagNode` жив)");

                    NbtClipboardData clip = NbtClipboardController.CopyFromClipboard ();
                    Check (clip != null, "(Е) буфер зонда заполнен: `CutNode ()` кладёт тег в клипборд модели")
                    ;
                    EqS (clip != null ? clip.Name : null, "LevelName",
                         "(Е) имя в буфере есть — модель снимает его ДО открепления; значит пред-снимок в логу так же обязателен")
                    ;

                    string legacyClip = LoggedEmit (delegate {
                        NbtProbeLog.Clipboard ("cut", cutNode.NodePath, cutNode.NodeName, TagTypeOf (cutNode), "ok");
                    });
                    EqS (legacyClip, "NBTE-CLIP action=cut node=/* name=- type=TAG_STRING result=ok",
                         "(Е) ЕСЛИ печатать по узлу ПОСЛЕ мутации — дефект смока `NBTE-CLIP action=cut node=/* name=-`")
                    ;

                    string fixedClip = LoggedEmit (delegate {
                        NbtProbeLog.Clipboard ("cut", preCutPath, preCutName, preCutType, "ok");
                    });
                    EqS (fixedClip, "NBTE-CLIP action=cut node=/level.dat/Data/LevelName name=LevelName type=TAG_STRING result=ok",
                         "(Е) ЭТАЛОН: путь/имя/тип сняты ДО мутации")
                    ;
                    Check (fixedClip != legacyClip, "(Е) пред-снимок и послеснимок cut-строки РАЗНЫ")
                    ;
                }

                EqI (ChildNames (dataF).Count, 34, "(Е) у `Data` стало 34 ребёнка (36 − удаление − вырезание)")
                ;
                Check (ChildByName (dataF, "Difficulty") == null && ChildByName (dataF, "LevelName") == null,
                       "(Е) оба узла исчезли из контейнера (мутации реальны)")
                ;
                NbtClipboardController.Initialize (null);
            }

            Console.WriteLine ();
        }

        // ============================================================
        //  11. РЕАЛЬНЫЕ удаления на копии r.0.0.mca (region)
        // ============================================================

        private static void RealRegionDeleteChecks ()
        {
            Console.WriteLine ("--- 11. реальные удаления на копии r.0.0.mca: тег внутри чанка, два чанка целиком, элизация внутри чанка ---");

            // ---- (А) тег внутри чанка + ещё один тег того же чанка ----
            string regA = TempCopy (RegionRel, "reg-tag-del");
            string regABefore = Sha256 (regA);
            RegionFileDataNode regDocA = RegionFileDataNode.TryCreateFrom (regA);
            Check (regDocA != null, "(А) копия r.0.0.mca открыта (RegionFileDataNode.TryCreateFrom)");

            if (regDocA != null) {
                regDocA.Expand ();
                EqI (regDocA.Nodes.Count, 35, "(А) фикстура: 35 чанков (эталон report.md §4)");

                DataNode chunkA = null;
                foreach (DataNode c in regDocA.Nodes) {
                    chunkA = c;
                    break;
                }

                Check (chunkA != null, "(А) первый чанок найден: " + Show (chunkA != null ? chunkA.NodePath : null));

                DataNode levelA = ChildByName (chunkA, "Level");
                Check (levelA != null, "(А) внутри чанка найден compound `Level`");

                if (levelA != null) {
                    List<string> levelNames = ChildNames (levelA);
                    EqI (levelNames.Count, 12, "(А) фикстура: `Level` чанка = 12 тегов (эталон report.md §4)");
                    Check (levelNames.Contains ("V"), "(А) в `Level` есть тег `V` (TAG_Byte версии формата)")
                    ;

                    string chunkPathA = chunkA.NodePath;
                    string t1 = levelNames[0];
                    string t2 = levelNames[1];
                    Console.WriteLine ("  чанок " + Show (chunkPathA) + ": удаляем теги " + Show (t1) + " и " + Show (t2));

                    NbtBatchLogic.NbtSelection selA = new NbtBatchLogic.NbtSelection ();
                    selA.Add (chunkPathA + "/Level/" + t1);
                    selA.Add (chunkPathA + "/Level/" + t2);

                    NbtBatchLogic.DeletePlan planA = NbtBatchLogic.BuildDeletePlan (regDocA, selA);

                    EqI (planA.Requested, 2, "(А) запрошено два тега внутри одного чанка");
                    EqB (planA.GatePassed, true, "(А) гейт пройден: соседи одного compoundа с флагами `All`");
                    EqI (planA.TargetCount, 2, "(А) две цели");
                    EqI (planA.Elided, 0, "(А) элизации нет");

                    ExecutePlan (planA);

                    EqI (planA.Deleted, 2, "(А) модель удалила оба тега");
                    EqI (ChildNames (levelA).Count, 10, "(А) в `Level` чанка осталось 10 тегов (12 → 10)")
                    ;
                    Check (ChildByName (levelA, t1) == null && ChildByName (levelA, t2) == null,
                           "(А) оба выбранных тега исчезли из `Level` чанка");
                    EqB (chunkA.IsModified, true, "(А) чанок помечен изменённым (`IsParentModified` при удалении) → `Save()` его перезапишет")
                    ;
                    EqB (regDocA.IsModified, true, "(А) и узел region помечен изменённым");

                    regDocA.Save ();

                    RegionFileDataNode regAgainA = RegionFileDataNode.TryCreateFrom (regA);
                    Check (regAgainA != null, "(А) сохранённый region перечитан");

                    if (regAgainA != null) {
                        regAgainA.Expand ();
                        DataNode chunkR = null;
                        foreach (DataNode c in regAgainA.Nodes) {
                            if (c.NodePathName == chunkA.NodePathName) {
                                chunkR = c;
                                break;
                            }
                        }

                        DataNode levelR = ChildByName (chunkR, "Level");
                        EqI (levelR != null ? ChildNames (levelR).Count : -1, 10,
                             "(А) перечитывание region-файла: в чанке `Level` = 10 тегов (удаление дошло до диска)")
                        ;
                        Check (levelR != null && ChildByName (levelR, t1) == null && ChildByName (levelR, t2) == null,
                               "(А) в перечитанном чанке обоих удалённых тегов нет")
                        ;
                        int still = 0;

                        foreach (string n in levelNames) {
                            if (n != t1 && n != t2 && ChildByName (levelR, n) != null)
                                still++;
                        }

                        EqI (still, 10, "(А) в перечитанном чанке остались ровно те 10 тегов, которые не удалялись")
                        ;
                    }

                    string regAAfter = Sha256Shared (regA);

                    if (regAAfter == null) {
                        Console.WriteLine ("NOTE   хеш копии region снять нельзя (модель держит handle): сравнение идёт по числу тегов после перечитывания");
                    } else {
                        Check (regAAfter != regABefore, "(А) байты копии region ИЗМЕНИЛИСЬ (перезапись чанка дошла до файла)")
                        ;
                    }
                }
            }

            // ---- (Б) элизация ВНУТРИ чанка: `Level` + его тег ----
            string regB = TempCopy (RegionRel, "reg-elide");
            RegionFileDataNode regDocB = RegionFileDataNode.TryCreateFrom (regB);
            Check (regDocB != null, "(Б) копия r.0.0.mca открыта (элизация внутри чанка)");

            if (regDocB != null) {
                regDocB.Expand ();
                DataNode chunkB = null;
                foreach (DataNode c in regDocB.Nodes) {
                    chunkB = c;
                    break;
                }

                if (chunkB != null) {
                    DataNode levelB = ChildByName (chunkB, "Level");
                    List<string> levelNamesB = ChildNames (levelB);
                    EqI (levelNamesB.Count, 12, "(Б) фикстура: `Level` чанка = 12 тегов (эталон report.md §4)");

                    NbtBatchLogic.NbtSelection selB = new NbtBatchLogic.NbtSelection ();
                    selB.Add (chunkB.NodePath + "/Level");
                    selB.Add (chunkB.NodePath + "/Level/" + levelNamesB[0]);
                    selB.Add (chunkB.NodePath + "/Level/" + levelNamesB[1]);

                    NbtBatchLogic.DeletePlan planB = NbtBatchLogic.BuildDeletePlan (regDocB, selB);

                    EqI (planB.Requested, 3, "(Б) запрошено: compound `Level` и два его тега");
                    EqB (planB.GatePassed, true, "(Б) гейт пройден (все три удаляемы)")
                    ;
                    EqI (planB.Elided, 2, "(Б) двое схлопнуты")
                    ;
                    EqI (planB.TargetCount, 1, "(Б) одна цель: compound уйдёт с поддеревом из 12 тегов")
                    ;

                    ExecutePlan (planB);

                    EqI (planB.Deleted, 1, "(Б) удалён один узел (`Level` чанка)");
                    Check (ChildByName (chunkB, "Level") == null, "(Б) `Level` исчез из чанка")
                    ;
                    EqS (NbtBatchLogic.ResultToken (true, true, 3, planB.Deleted, planB.Failed, planB.Elided), "ok",
                         "(Б) сводный токен пакета = `ok`");
                }
            }

            // ---- (В) два чанка целиком ----
            string regC = TempCopy (RegionRel, "reg-chunks");
            RegionFileDataNode regDocC = RegionFileDataNode.TryCreateFrom (regC);
            Check (regDocC != null, "(В) копия r.0.0.mca открыта (два чанка)");

            if (regDocC != null) {
                regDocC.Expand ();
                EqI (regDocC.Nodes.Count, 35, "(В) ДО: 35 чанков");

                List<string> chunkPaths = new List<string> ();
                foreach (DataNode c in regDocC.Nodes) {
                    if (chunkPaths.Count < 2)
                        chunkPaths.Add (c.NodePath);
                }

                EqI (chunkPaths.Count, 2, "(В) взято два чанка: " + Show (Join (chunkPaths, ",")));

                NbtBatchLogic.NbtSelection selC = new NbtBatchLogic.NbtSelection ();
                selC.Add (chunkPaths[0]);
                selC.Add (chunkPaths[1]);

                NbtBatchLogic.DeletePlan planC = NbtBatchLogic.BuildDeletePlan (regDocC, selC);

                EqI (planC.Requested, 2, "(В) запрошено два чанка");
                EqB (planC.GatePassed, true, "(В) гейт пройден: `RegionChunkDataNode` имеет `NodeCapabilities.Delete`")
                ;
                EqB (NbtBatchLogic.CommonContainer (planC.SelectedNodes), true, "(В) чанки — дети одного узла region: общий контейнер есть")
                ;
                EqB (NbtBatchLogic.CommonType (planC.SelectedNodes), true, "(В) оба узла одного типа (RegionChunkDataNode)")
                ;
                EqI (planC.TargetCount, 2, "(В) две цели");
                EqI (planC.Elided, 0, "(В) элизации нет (чанки не вложены друг в друга)")
                ;

                ExecutePlan (planC);

                EqI (planC.Deleted, 2, "(В) оба чанка удалены");
                EqI (planC.Failed, 0, "(В) провалов нет (речь о 2D-region; NRE-дефект касается cubic-чанков)")
                ;
                EqI (regDocC.Nodes.Count, 33, "(В) в дереве region осталось 33 чанка")
                ;
                EqS (NbtBatchLogic.ResultToken (true, true, 2, planC.Deleted, planC.Failed, planC.Elided), "ok", "(В) токен `ok`");

                regDocC.Save ();

                RegionFileDataNode regAgainC = RegionFileDataNode.TryCreateFrom (regC);
                Check (regAgainC != null, "(В) сохранённый region перечитан");

                if (regAgainC != null) {
                    regAgainC.Expand ();
                    Console.WriteLine ("  после сохранения и перечитывания чанков: " + Num (regAgainC.Nodes.Count));
                    EqI (regAgainC.Nodes.Count, 33, "(В) перечитывание region-файла: 35 → 33 чанка на диске");
                }
            }

            // ---- (Г) чанк + его ребёнок: родитель с поддеревом ----
            string regD = TempCopy (RegionRel, "reg-chunk-child");
            RegionFileDataNode regDocD = RegionFileDataNode.TryCreateFrom (regD);
            Check (regDocD != null, "(Г) копия r.0.0.mca открыта (чанк + тег внутри)");

            if (regDocD != null) {
                regDocD.Expand ();
                DataNode chunkD = null;
                foreach (DataNode c in regDocD.Nodes) {
                    chunkD = c;
                    break;
                }

                if (chunkD != null) {
                    NbtBatchLogic.NbtSelection selD = new NbtBatchLogic.NbtSelection ();
                    selD.Add (chunkD.NodePath);
                    selD.Add (chunkD.NodePath + "/Level");
                    selD.Add (chunkD.NodePath + "/Level/V");

                    NbtBatchLogic.DeletePlan planD = NbtBatchLogic.BuildDeletePlan (regDocD, selD);

                    EqI (planD.Elided, 2, "(Г) потомки чанка схлопнуты (обход по цепочке предков модели)")
                    ;
                    EqI (planD.TargetCount, 1, "(Г) удаляется ОДИН чанок целиком")
                    ;
                    EqI (regDocD.Nodes.Count, 35, "(Г) ДО: 35 чанков");
                    ExecutePlan (planD);
                    EqI (planD.Deleted, 1, "(Г) чанок удалён одной операцией");
                    EqI (regDocD.Nodes.Count, 34, "(Г) чанков стало 34")
                    ;
                }
            }

            Console.WriteLine ();
        }

        // ============================================================
        //  12. Дисциплина исходников
        // ============================================================

        // Срез метода по балансу фигурных скобок (по КОДУ без комментариев).
        private static string MethodSlice (string code, string signature)
        {
            int start = code.IndexOf (signature, StringComparison.Ordinal);

            if (start < 0)
                return "";

            int open = code.IndexOf ('{', start);

            if (open < 0)
                return "";

            int depth = 0;

            for (int i = open; i < code.Length; i++) {
                if (code[i] == '{') {
                    depth++;
                } else if (code[i] == '}') {
                    depth--;

                    if (depth == 0)
                        return code.Substring (start, i - start + 1);
                }
            }

            return code.Substring (start);
        }

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 12. дисциплина исходников: чистота NbtBatchLogic, литералы только в NbtProbeLog, окно в хосте, точки сброса выбора ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string batchPath = Path.Combine (dir, "NbtBatchLogic.cs");
            string logPath = Path.Combine (dir, "NbtProbeLog.cs");
            string mainPath = Path.Combine (dir, "MainActivity.cs");
            string hostPath = Path.Combine (dir, "AndroidFormHost.cs");
            string scriptPath = Path.Combine (dir, "NbtEditScript.cs");
            string adapterPath = Path.Combine (dir, "NbtTreeAdapter.cs");
            string stringsPath = Path.Combine (dir, "Resources", "values", "strings.xml");
            string androidCsproj = Path.Combine (dir, "NBTExplorer.Android.csproj");
            string probeCsproj = RepoPath ("scripts", "verify", "s11bprobe", "s11bprobe.csproj");

            string[] need = new string[] { batchPath, logPath, mainPath, hostPath, scriptPath, adapterPath, stringsPath, androidCsproj, probeCsproj };

            foreach (string path in need)
                Check (File.Exists (path), "файл найден для текстового контроля: " + Path.GetFileName (path));

            string batchText = File.ReadAllText (batchPath);
            string logText = File.ReadAllText (logPath);
            string mainText = File.ReadAllText (mainPath);
            string hostText = File.ReadAllText (hostPath);
            string scriptText = File.ReadAllText (scriptPath);
            string adapterText = File.ReadAllText (adapterPath);
            string stringsText = File.ReadAllText (stringsPath);

            string batchCode = StripComments (batchText).Replace ("NBTExplorer.Android", "");
            string logCode = StripComments (logText);
            string mainCode = StripComments (mainText);
            string hostCode = StripComments (hostText);
            string scriptCode = StripComments (scriptText);
            string adapterCode = StripComments (adapterText);

            // ---- (1) новый слой лежит в каталоге проекта и попадает в APK тем же glob'ом ----
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            Check (projectCs.Length >= 13, "в каталоге проекта не меньше 13 исходников (добавлен NbtBatchLogic.cs), факт=" + Num (projectCs.Length));
            Check (File.Exists (batchPath), "NbtBatchLogic.cs лежит в NBTExplorer.Android (в APK входит glob'ом **/*.cs)")
            ;

            // ---- (2) литералы трёх новых форматов живут ТОЛЬКО в NbtProbeLog.cs ----
            int scanned = 0;
            bool batchFileSeen = false;

            foreach (string path in projectCs) {
                string name = Path.GetFileName (path);

                if (name == "NbtProbeLog.cs")
                    continue;

                if (name == "NbtBatchLogic.cs")
                    batchFileSeen = true;

                scanned++;
                string code = StripComments (File.ReadAllText (path));

                Check (!code.Contains ("NBTE-SELECT"), "печатательный литерал NBTE-SELECT НЕ встречается в коде " + name);
                Check (!code.Contains ("NBTE-DELCONFIRM"), "печатательный литерал NBTE-DELCONFIRM НЕ встречается в коде " + name);
                Check (!code.Contains ("NBTE-BATCHDEL"), "печатательный литерал NBTE-BATCHDEL НЕ встречается в коде " + name);
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            Check (batchFileSeen, "NbtBatchLogic.cs входит в тот же пересчёт файлов проекта")
            ;

            // сам печататель: константа шаблона + вызов `Info` = по ДВА вхождения на формат;
            // NBTE-SELECT — три (прежний печататель S8 + новый печататель состояния + шаблон)
            EqI (CountOccurrences (logCode, "NBTE-DELCONFIRM"), 2, "в КОДЕ NbtProbeLog.cs литерал DELCONFIRM дважды: печататель + константа DelConfirmPattern");
            EqI (CountOccurrences (logCode, "NBTE-DELCONFIRM \" +"), 1, "литерал формата в печатающем коде РОВНО ОДИН раз (иначе строка дублировалась бы)");
            EqI (CountOccurrences (logCode, "NBTE-BATCHDEL"), 2, "в КОДЕ литерал BATCHDEL дважды: печататель + BatchDelPattern");
            EqI (CountOccurrences (logCode, "NBTE-BATCHDEL \" +"), 1, "литерал сводной строки в печатающем коде РОВНО ОДИН раз");
            EqI (CountOccurrences (logCode, "NBTE-SELECT"), 3, "в КОДЕ литерал SELECT трижды: прежний печататель S8 + новый печататель состояния + SelectPattern");
            EqI (CountOccurrences (logCode, "NBTE-SELECT \" +"), 2, "два печатающих вызова SELECT: прежняя одиночная строка и новая строка состояния")
            ;
            EqI (CountOccurrences (logCode, "NBTE-DELETE \" +"), 1,
                 "литерал NBTE-DELETE в коде ОДИН: перегрузка Delete(<узел>) делегирует Delete(<путь>), поэтому формат не дублирован")
            ;
            EqI (CountOccurrences (logCode, "NBTE-DELETE"), 1, "в КОДЕ больше никаких новых вариантов NBTE-DELETE нет (алфавит расширен значением, а не форматом)");

            // прежние форматы сохранены
            Check (logText.Contains ("NBTE-CONFIRM") && logText.Contains ("NBTE-RULES") && logText.Contains ("NBTE-REPLSET")
                          && logText.Contains ("NBTE-HEX") && logText.Contains ("NBTE-SAVE") && logText.Contains ("NBTE-TREE"),
                   "прежние форматы S6…S11a в NbtProbeLog.cs присутствуют")
            ;
            EqI (CountOccurrences (logText, "NBTE-CONFIRM"), 6, "формат подтверждения S11a в файле упомянут 6 раз: пять — как до фазы S11b (строка не задета) + один комментарий фазы S14 (отсылка к тому же полю <docPath> в блоке NBTE-STATE)")
            ;

            // ---- (3) чистота нового слоя (проверки по КОДУ, а не по комментариям) ----
            Check (!batchCode.Contains ("Android."), "в КОДЕ NbtBatchLogic.cs нет обращений к привязке `Android.`");
            Check (!batchCode.Contains ("using Android"), "в NbtBatchLogic.cs нет using Android…");
            Check (!batchCode.Contains ("Java."), "в NbtBatchLogic.cs нет `Java.`");
            Check (!batchCode.Contains ("Mono.Android"), "в NbtBatchLogic.cs нет Mono.Android");
            Check (!batchCode.Contains ("System.Drawing"), "в NbtBatchLogic.cs нет System.Drawing");
            Check (!batchCode.Contains ("System.Windows"), "в NbtBatchLogic.cs нет System.Windows");
            Check (!batchCode.Contains ("System.IO"), "в NbtBatchLogic.cs нет System.IO (слой не трогает ФС)")
            ;
            Check (!batchCode.Contains ("NBTE-"), "в КОДЕ NbtBatchLogic.cs нет литералов logcat-форматов")
            ;
            Check (!batchCode.Contains ("NbtProbeLog"), "в NbtBatchLogic.cs нет обращений к печатателю (печать — вызывающая сторона)")
            ;
            Check (!batchCode.Contains ("Console.Write") && !batchCode.Contains ("Log.Info"), "слой ничего не печатает")
            ;
            Check (!batchCode.Contains ("Task.Run") && !batchCode.Contains ("Thread") && !batchCode.Contains ("RunOnUiThread"),
                   "слой не трогает потоки: план — чистая функция над переданным корнем документа");
            EqI (CountNamespaceDecls (batchText), 1, "у слоя ровно одно объявление namespace");
            Check (batchText.Contains ("internal static class NbtBatchLogic"), "NbtBatchLogic — internal static класс (согласовано с остальными слоями)");

            Type batchType = typeof (NbtBatchLogic);
            Check (batchType.Assembly == Assembly.GetExecutingAssembly (),
                   "тип NbtBatchLogic пришёл из сборки зонда (net8.0), а не из android-артефакта — компиляция доказывает чистоту слоя");

            string[] batchMembers = new string[] {
                "NbtSelection", "DeleteTitle", "DeleteSingleMessage", "DeletePluralFormat", "DeleteMessage",
                "DeleteNodePred", "CanOperateOnNodesEx", "ElideChildren", "CommonContainer", "CommonType",
                "SufficientCapabilities", "BuildDeletePlan", "DeletePlan", "ResultToken",
            };

            foreach (string name in batchMembers)
                Check (HasMember (batchType, name), "NbtBatchLogic." + name + " существует (состав ТЗ S11b покрыт полностью)");

            Type selType = batchType.GetNestedType ("NbtSelection");
            Check (selType != null, "NbtSelection объявлен внутри NbtBatchLogic");

            if (selType != null) {
                // API фазы S11b ПЕРЕИМЕНОВАН: `SetPrimary` → `TrySetPrimary`. Булев исход смешивал
                // «менять нечего» (узел уже первичный) и «узла нет в наборе» (отказ); на устройстве
                // это дало ложный `NBTE-FAIL … not in selection` при `selectprimary` по уже
                // первичному пути. Исходов теперь четыре, и они различимы типом `SelectionOp`.
                string[] selMembers = new string[] { "Add", "Remove", "Toggle", "TrySetPrimary", "Clear", "Contains", "Paths", "Describe", "Count", "Primary", "Version", "IsEmpty" };

                foreach (string name in selMembers)
                    Check (HasMember (selType, name), "NbtSelection." + name + " существует (ТЗ: набор + счётчик + Primary + Paths)");

                const BindingFlags selFlags = BindingFlags.Public | BindingFlags.Instance;
                Type opType = typeof (NbtBatchLogic.NbtSelection.SelectionOp);

                Check (selType.GetMethod ("SetPrimary", selFlags) == null,
                       "старого `NbtSelection.SetPrimary` в типе БОЛЬШЕ НЕТ (иначе смешение «отказ / нет изменения» вернётся)")
                ;
                EqI (CountRegexMatches (batchCode, "(?<!Try)\\bSetPrimary\\b"), 0,
                     "в КОДЕ NbtBatchLogic.cs имя `SetPrimary` не встречается ни разу (переименование завершено, булевого двойника нет)")
                ;

                MethodInfo tryPrimary = selType.GetMethod ("TrySetPrimary", selFlags);

                if (tryPrimary == null) {
                    Check (false, "TrySetPrimary не найден рефлексией — верни переименованный API фазы S11b");
                } else {
                    Check (tryPrimary.ReturnType == opType,
                           "TrySetPrimary возвращает NbtBatchLogic.SelectionOp, а НЕ bool (исхода различимы: Applied/NoChange/NotInSelection/InvalidArgument)")
                    ;
                    ParameterInfo[] tryParams = tryPrimary.GetParameters ();
                    EqI (tryParams.Length, 1, "TrySetPrimary — ровно один параметр");
                    Check (tryParams.Length == 1 && tryParams[0].ParameterType == typeof (string),
                           "TrySetPrimary(string path) — аргумент канонический ПУТЬ, а не ссылка на узел")
                    ;
                }

                // булевых двойников у мутаций набора быть не должно: проверяем ВСЕ перегрузки,
                // а не только «есть ли метод с таким именем»
                foreach (string name in new string[] { "Add", "Remove", "Toggle", "TrySetPrimary", "Clear" }) {
                    int overloads = 0;
                    int opReturns = 0;

                    foreach (MethodInfo m in selType.GetMethods (selFlags)) {
                        if (m.Name != name)
                            continue;

                        overloads++;

                        if (m.ReturnType == opType)
                            opReturns++;
                    }

                    EqI (overloads, 1, "у `NbtSelection." + name + "` РОВНО одна перегрузка (двойников-обёрток нет)");
                    EqI (opReturns, overloads, "перегрузка `NbtSelection." + name + "` возвращает SelectionOp (булевого исхода в слое нет)");
                }
            }

            // ---- (4) канонические тексты — ОДИН источник ----
            EqI (CountOccurrences (batchCode, "DeleteTitle = \"Confirm Delete\""), 1, "заголовок окна объявлен РОВНО ОДИН раз");
            EqI (CountOccurrences (batchCode, "DeleteSingleMessage = \"Delete the selected tag?\""), 1, "одиночный вопрос объявлен РОВНО ОДИН раз");
            EqI (CountOccurrences (batchCode, "DeletePluralFormat = \"Delete the {0} selected tags?\""), 1, "множественный вопрос объявлен РОВНО ОДИН раз");

            foreach (string lit in new string[] { "Confirm Delete", "Delete the selected tag?", "Delete the {0} selected tags?" }) {
                EqI (CountOccurrences (logCode, lit), 0, "текста подтверждения удаления НЕТ в коде NbtProbeLog.cs");
                EqI (CountOccurrences (mainCode, lit), 0, "текста подтверждения удаления НЕТ в коде MainActivity.cs");
                EqI (CountOccurrences (hostCode, lit), 0, "текста подтверждения удаления НЕТ в коде AndroidFormHost.cs (хост берёт константы слоя)");
                EqI (CountOccurrences (stringsText, lit), 0, "текста подтверждения удаления НЕТ в strings.xml");
            }

            // ---- (5) хост форм: окно есть, печати нет, подписи кнопок — как у S9b-2b ----
            Check (hostCode.Contains ("public bool ConfirmDelete (int count)"), "в AndroidFormHost.cs объявлено окно ConfirmDelete");
            Check (hostCode.Contains ("NbtBatchLogic.DeleteMessage (count)"), "текст вопроса хост берёт из чистого слоя");
            Check (hostCode.Contains ("g.Title = NbtBatchLogic.DeleteTitle"), "заголовок окна — константа слоя, а не литерал хоста");
            Check (hostCode.Contains ("Gate g = new Gate ()") && hostCode.Contains ("RunDialog (g, delegate"),
                   "окно построено на той же блокирующей машинерии (Gate + RunDialog + RunOnUiThread)");
            Check (hostCode.Contains ("builder.SetPositiveButton (ButtonYes, delegate { Accept (g, null, null); })"),
                   "кнопка согласия — `Yes` (та же подпись, что у подтверждения удаления тега замены)")
            ;
            Check (hostCode.Contains ("builder.SetNegativeButton (ButtonNo, delegate { Cancel (g); })"),
                   "кнопка отказа — `No`")
            ;
            Check (hostCode.Contains ("new CancelWatcher (g)") && hostCode.Contains ("new DismissWatcher (g)"),
                   "слушатели cancel/dismiss те же: «назад», тап вне окна и `Abandon ()` = отказ");
            EqI (CountOccurrences (hostCode, "private const string ButtonYes = \"Yes\";"), 1, "подпись ButtonYes объявлена в хосте ОДИН раз");
            EqI (CountOccurrences (hostCode, "private const string ButtonNo = \"No\";"), 1, "подпись ButtonNo объявлена в хосте ОДИН раз");
            Check (hostCode.Contains ("public void SetDeleteReply (bool allow)"), "авто-ответ на подтверждение удаления хранится в хосте");
            EqI (CountOccurrences (hostCode, "_deleteAllow = true;"), 2, "по умолчанию — «подтверждаём»: инициализация поля + сброс в Register ()");

            string delMethod = MethodSlice (hostCode, "public bool ConfirmDelete (int count)");
            Check (delMethod.Length > 0, "метод ConfirmDelete найден в коде хоста");
            Check (delMethod.Contains ("RunDialog (g, delegate") && delMethod.Contains ("return outcome == 1"),
                   "исход окна: принят только OK (-1 = окно не показалось → отказ)")
            ;
            EqI (CountOccurrences (delMethod, "NbtProbeLog."), 0,
                 "хост НЕ печатает строк лога в ConfirmDelete (NBTE-DELCONFIRM печатает активность в одной точке)");
            EqI (CountOccurrences (delMethod, "Task.Run"), 0, "метод не порождает поток: вызывающая сторона обязана быть в рабочем потоке");
            EqI (CountOccurrences (delMethod, "SetItems"), 0, "в окне НЕТ SetItems (§6: SetMessage + SetItems даёт пустой список)");
            EqI (CountOccurrences (delMethod, "SetView"), 0, "в окне НЕТ SetView (только заголовок, текст и две кнопки)");
            EqI (CountOccurrences (delMethod, "DeleteNode"), 0, "хост НЕ удаляет узлы: решение — да/нет, мутации делает активность");

            // тот же контракт подписей, что у подтверждения удаления тега замены (фаза S9b-2b)
            Check (mainCode.Contains ("private const string ButtonYes = \"Yes\";") && mainCode.Contains ("private const string ButtonNo = \"No\";"),
                   "в MainActivity те же константы подписей `Yes`/`No` (диалог ConfirmReplacementDelete фазы S9b-2b)")
            ;
            Check (mainCode.Contains ("builder.SetPositiveButton (ButtonYes,") && mainCode.Contains ("builder.SetNegativeButton (ButtonNo,"),
                   "подтверждение удаления тега замены использует те же кнопки → смоук видит одинаковый `text=` в обоих окнах");
            EqI (CountOccurrences (delMethod, "Resource."), 0,
                 "подтверждение удаления не берёт подписи из ресурсов: кнопки рядовые фреймворковые (`Yes`/`No` литералами)")
            ;
            EqI (CountOccurrences (hostCode, "Resource.String.act_"), 0,
                 "хост форм не использует подписи панели действий для диалогов (тот же контроль, что и в s11probe)")
            ;

            // ---- (6) MainActivity: одна точка печати на каждый новый формат + гейт кнопки ----
            EqI (CountOccurrences (mainCode, "NbtProbeLog.DeleteConfirm ("), 1,
                 "NBTE-DELCONFIRM печатается ОДНОЙ точкой (`DeleteSelectionCore`) — «ровно одна строка на подтверждение»")
            ;
            EqI (CountOccurrences (mainCode, "NbtProbeLog.SelectionState ("), 1,
                 "строка состояния выбора печатается ОДНОЙ точкой (`PrintSelectionState`)")
            ;
            EqI (CountOccurrences (mainCode, "PrintSelectionState ("), 7,
                 "PrintSelectionState: определение + шесть точек (выбор, долгий тап, сброс, смена документа, selectclear, select*)")
            ;
            EqI (CountOccurrences (mainCode, "NbtProbeLog.BatchDelete ("), 3,
                 "NBTE-BATCHDEL вызывается из трёх взаимоисключающих веток одной методики (отказ, отказ гейта, успех)")
            ;
            string deleteMethod = MethodSlice (mainCode, "private ActionOutcome DeleteSelectionCore (ScriptScope scope, IList<string> paths)");
            Check (deleteMethod.Length > 0, "метод DeleteSelectionCore найден в MainActivity.cs");
            EqI (CountOccurrences (deleteMethod, "NbtProbeLog.BatchDelete ("), 3, "все три сводки — внутри одного метода (сводка наружу не утекает)");
            EqI (CountOccurrences (deleteMethod, "requested > 1"), 3, "каждая сводка защищена условием `requested > 1` (одиночный выбор сводки не имеет)")
            ;
            Check (deleteMethod.Contains ("_formHost.ConfirmDelete (requested)") && deleteMethod.Contains ("NbtProbeLog.DeleteConfirm (docPath, requested, accepted)"),
                   "подтверждение идёт ДО печати DELCONFIRM и ДО разыменования путей (окно не показывается впустую)");
            Check (deleteMethod.IndexOf ("NbtProbeLog.DeleteConfirm") < deleteMethod.IndexOf ("NbtProbeLog.Delete ("),
                   "внутри методики DELCONFIRM печатается раньше строк удаления (контракт порядка)")
            ;
            Check (deleteMethod.Contains ("NbtProbeLog.DelResultCancel"), "отказ фиксируется прежним форматом удаления со значением `cancel`");
            Check (deleteMethod.Contains ("NbtBatchLogic.BuildDeletePlan (doc, paths)"), "групповой гейт и элизация — общие с гейтом кнопки");
            Check (deleteMethod.Contains ("DeleteNodeCore (plan.Targets[i])"), "цикл удаления идёт тем же ядром, что и одиночный `delete:` (формат NBTE-DELETE не меняется)")
            ;
            EqI (CountOccurrences (mainCode, "_formHost.ConfirmDelete ("), 1, "обращение к окну подтверждения удаления — ОДНО (иначе окно показалось бы дважды)")
            ;
            Check (mainCode.Contains ("private readonly NbtBatchLogic.NbtSelection _selection = new NbtBatchLogic.NbtSelection ();"),
                   "набор выбора объявлен полем чистого слоя (не самописным списком activity)");
            Check (mainCode.Contains ("state.CanDelete = GroupDeleteAllowed (doc, scope, state.CanDelete);"),
                   "кнопка Delete гейтится групповыми возможностями (десктопный `CanOperateOnSelection (Predicates.DeleteNodePred)`)");
            EqI (CountOccurrences (mainCode, "BuildDeletePlan ("), 2, "план строится в двух местах: гейт кнопки и само удаление (один и тот же код)");
            Check (mainCode.Contains ("public const string DeleteConfirmExtra = \"nbte-delconfirm\";"), "имя extra зафиксировано константой");
            EqI (CountOccurrences (mainCode, "Intent.GetStringExtra (DeleteConfirmExtra)"), 1, "extra читается в OnCreate ОДИН раз");
            EqI (CountOccurrences (mainCode, "SetDeleteReply ("), 1, "ответ авто-режима устанавливается ОДНОЙ строкой OnCreate");
            Check (mainCode.Contains ("ConfirmDeny, StringComparison.OrdinalIgnoreCase"), "токен отказа `deny` переиспользован константой (без дубля литерала)")
            ;

            // ---- (6b) ядра удаления и вырезания: снимок пути (и имени/типа) ДО мутации модели ----
            //
            // Легаси-особенность доказана секцией 10 (Е): после `DeleteNode ()`/`CutNode ()` у узла
            // `NodePath == "/*"`, а у вырезанного тега ещё и имя недоступно. Значит ядро ОБЯЗАНО
            // брать значения до вызова — иначе лог тихо теряет идентификатор тега.
            string delCore = MethodSlice (mainCode, "private ActionOutcome DeleteNodeCore (DataNode node)");
            Check (delCore.Length > 0, "метод DeleteNodeCore найден в MainActivity.cs");
            int delSnapshot = delCore.IndexOf ("string path = NodePathOf (node);", StringComparison.Ordinal);
            int delMutate = delCore.IndexOf ("node.DeleteNode ()", StringComparison.Ordinal);

            Check (delSnapshot > 0, "DeleteNodeCore снимает путь явной локальной переменной (`string path = NodePathOf (node);`)");
            Check (delMutate > 0, "DeleteNodeCore вызывает `node.DeleteNode ()` (мутация модели)")
            ;
            Check (delSnapshot > 0 && delMutate > 0 && delSnapshot < delMutate,
                   "DeleteNodeCore: снимок пути идёт ДО вызова `node.DeleteNode ()` (после — путь стал бы `/*`)")
            ;
            EqI (CountOccurrences (delCore, "node.NodePath"), 0,
                 "в DeleteNodeCore НЕТ ни одного чтения `node.NodePath` (только пред-снимок: после мутации там `/*`)")
            ;
            EqI (CountOccurrences (delCore, "NbtProbeLog.Delete (node,"), 0,
                 "в DeleteNodeCore НЕТ вызовов печатателя по узлу — только по снятому пути")
            ;
            EqI (CountOccurrences (delCore, "NbtProbeLog.Delete (path,"), 3,
                 "все три ветки (отказ `CanDeleteNode`, исключение, исход) печатают ОДИН И ТОТ ЖЕ пред-снимок")
            ;

            string cutCore = MethodSlice (mainCode, "private ActionOutcome CutNodeCore (DataNode node)");
            Check (cutCore.Length > 0, "метод CutNodeCore найден в MainActivity.cs");
            int cutPath = cutCore.IndexOf ("string path = NodePathOf (node);", StringComparison.Ordinal);
            int cutName = cutCore.IndexOf ("string name = NodeNameOf (node);", StringComparison.Ordinal);
            int cutType = cutCore.IndexOf ("string type = TagTypeNameOf (node);", StringComparison.Ordinal);
            int cutMutate = cutCore.IndexOf ("node.CutNode ()", StringComparison.Ordinal);

            Check (cutPath > 0 && cutName > 0 && cutType > 0,
                   "CutNodeCore: путь, имя и тип сняты локальными переменными (три значения — один момент времени)")
            ;
            Check (cutMutate > 0, "CutNodeCore вызывает `node.CutNode ()` (легаси открепляет узел: TagDataNode.cs:283-295)")
            ;
            Check (cutPath > 0 && cutPath < cutMutate && cutName > 0 && cutName < cutMutate
                   && cutType > 0 && cutType < cutMutate,
                   "CutNodeCore: ВСЕ три значения сняты ДО `node.CutNode ()` (после — путь `/*`, имя пусто)")
            ;
            EqI (CountOccurrences (cutCore, "Clipboard (\"cut\", node.NodePath"), 0,
                 "строка `NBTE-CLIP action=cut` НЕ собирается из откреплённого узла (дефект `node=/* name=-`)");
            Check (cutCore.Contains ("Clipboard (\"cut\", path, name, type,"),
                   "эталонный вызов cut-печатателя: пред-снимок path/name/type")
            ;
            EqI (CountOccurrences (cutCore, "node.NodePath"), 0, "в CutNodeCore НЕТ чтений `node.NodePath` после снимка")
            ;

            // прежние «пост-снимковые» эталоны смока больше нигде не встречаются в коде проекта
            EqI (CountOccurrences (mainCode, "\"NBTE-DELETE /*\""), 0, "в MainActivity.cs нет эталона `NBTE-DELETE /*` (устаревшее ожидание)")
            ;
            EqI (CountOccurrences (mainCode, "node=/*"), 0, "в MainActivity.cs нет литерала `node=/*` (устаревшее ожидание)")
            ;

            // ---- (6c) политика исходов SelectionOp в скриптовом входе select* ----
            string selectCore = MethodSlice (mainCode, "private ActionOutcome SelectCore (ScriptScope scope, string kind, string path)");
            Check (selectCore.Length > 0, "метод SelectCore найден в MainActivity.cs");

            foreach (string call in new string[] {
                "_selection.Add (path)", "_selection.Remove (path)", "_selection.Toggle (path)", "_selection.TrySetPrimary (path)",
            })
                Check (selectCore.Contains (call), "SelectCore мутирует набор через " + call + " (чистый слой, без самописного списка)")
            ;

            int notInBranch = selectCore.IndexOf ("if (op == SelectionOp.NotInSelection)", StringComparison.Ordinal);
            int statePrint = selectCore.LastIndexOf ("PrintSelectionState (docPath, token, path)", StringComparison.Ordinal);

            Check (notInBranch > 0, "SelectCore различает `NotInSelection` ОТДЕЛЬНОЙ веткой (отказ), а не смешивает с «менять нечего»")
            ;
            Check (selectCore.Contains ("NbtProbeLog.Failure (docPath, \"not in selection: \" + path)"),
                   "отказ selectdel/selectprimary печатается ОДНОЙ NBTE-FAIL с текстом `not in selection: <путь>`")
            ;
            Check (selectCore.IndexOf ("if (op == SelectionOp.InvalidArgument)", StringComparison.Ordinal) > 0,
                   "`InvalidArgument` — отдельная ветка с прежним диагнозом `node path is required:`")
            ;
            Check (notInBranch > 0 && statePrint > 0 && notInBranch < statePrint,
                   "ветка отказа стоит ДО печати состояния: при отказе строки `action=…` НЕТ")
            ;
            EqI (CountOccurrences (selectCore, "NbtProbeLog.Failure ("), 3,
                 "у SelectCore ровно три диагноза: пустой путь (2 ветки) и «не в наборе» (1 ветка)")
            ;
            EqI (CountOccurrences (selectCore, "PrintSelectionState ("), 2,
                 "в SelectCore ровно две точки печати: `selectclear` и `select*` по узлу")
            ;
            Check (selectCore.Contains ("PrintSelectionState (docPath, NbtProbeLog.SelOpClear, null);"),
                   "скриптовый `selectclear` печатает строку состояния БЕЗ условия — всегда, даже при пустом наборе")
            ;
            Check (notInBranch > 0 && statePrint > 0 && statePrint > notInBranch
                   && selectCore.Substring (notInBranch, statePrint - notInBranch).Contains ("return outcome;"),
                   "ветка отказа завершается `return outcome;` ДО печати состояния (структурно, а не «по тексту рядом»)")
            ;
            Check (selectCore.Contains ("if (op == SelectionOp.NoChange)"),
                   "`NoChange` описан заметкой (`already selected:` / `primary already set:`), а НЕ отказом")
            ;
            Check (selectCore.Contains ("outcome.Failed = true;") && selectCore.Contains ("outcome.Note = \"select refused: node not found: \" + path"),
                   "не разыменованный путь — прежний отказной путь (NBTE-FAIL печатает `FindNodeByPath`), без строки состояния")
            ;

            // интерактивные сбросы — НАОБОРОТ: строка состояния только при реальном изменении
            string clearSel = MethodSlice (mainCode, "private void ClearSelection ()");
            Check (clearSel.Contains ("_selection.Clear () == SelectionOp.Applied"),
                   "ClearSelection: решение о печати принимается по исходу Applied/NoChange")
            ;
            int clearGuard = clearSel.IndexOf ("if (changed)", StringComparison.Ordinal);

            Check (clearGuard > 0 && clearGuard < clearSel.IndexOf ("PrintSelectionState (", StringComparison.Ordinal),
                   "ClearSelection: печать ЗАЩИЩЕНА условием — при пустом наборе строки состояния нет")
            ;

            string resetSel = MethodSlice (mainCode, "private void ResetSelectionForDocumentChange ()");
            Check (resetSel.Contains ("if (_selection.Clear () != SelectionOp.Applied)"),
                   "сброс при смене документа так же защищён исходом операции")
            ;
            EqI (CountOccurrences (resetSel, "PrintSelectionState ("), 1,
                 "и печатает ровно одну строку — только при реально непустом наборе")
            ;

            // ---- (7) точки сброса выбора (для документов) ----
            string clearDoc = MethodSlice (mainCode, "private void ClearDocument ()");
            string showBrowser = MethodSlice (mainCode, "private void ShowBrowser ()");
            string doDone = MethodSlice (mainCode, "private void DoDone ()");
            string openDoc = MethodSlice (mainCode, "private void OpenDocument (string path, int autoExpandDepth, List<NbtEditScript.EditAction> actions)");
            string rebuild = MethodSlice (mainCode, "private void RebuildTree ()");

            Check (clearDoc.Contains ("ClearSelection ();"), "сброс выбора при выходе из дерева со сменой каталога (`ClearDocument`)");
            Check (showBrowser.Contains ("ClearSelection ();"), "сброс выбора при возврате в браузер (`ShowBrowser`)");
            Check (doDone.Contains ("ClearSelection ();"), "сброс выбора по кнопке `Done`");
            Check (openDoc.Contains ("ResetSelectionForDocumentChange ();"), "сброс выбора при ОТКРЫТИИ НОВОГО документа (в рабочем потоке, после подтверждения)")
            ;
            Check (openDoc.IndexOf ("ResetSelectionForDocumentChange", StringComparison.Ordinal)
                   > openDoc.IndexOf ("ResetSearchRuntime", StringComparison.Ordinal),
                   "сброс выбора идёт сразу за сбросом поиска (тот же момент: старый документ потерян)");
            Check (rebuild.Contains ("SyncSelectionChrome ();"), "после каждой пересборки списка выбор возвращается на строки (пересборка его не теряет)")
            ;
            EqI (CountOccurrences (mainCode, "ClearSelection ("), 7, "ClearSelection: определение + шесть точек сброса");
            EqI (CountOccurrences (mainCode, "SyncSelectionChrome ("), 2, "SyncSelectionChrome: определение + один вызов из RebuildTree");
            EqI (CountOccurrences (mainCode, "ResetSelectionForDocumentChange ("), 2, "ResetSelectionForDocumentChange: определение + один вызов из OpenDocument");
            EqI (CountOccurrences (mainCode, "ToggleNodeSelection ("), 2, "переключение набора — определение + единственный вход (долгий тап)");
            EqI (CountOccurrences (mainCode, "SetSelectedPaths ("), 4, "подсветка набора выставляется из четырёх мест activity (выбор/тап/сброс/пересборка)")
            ;
            Check (mainCode.Contains ("\"selected: \" + _selection.Count"), "в сводке есть сегмент `selected: <N>` (наблюдаемый по `uiautomator dump`)");
            Check (mainCode.Contains ("NbtProbeLog.Selected (node)"), "прежняя одиночная строка выбора S8 печатается по-прежнему");

            // ---- (8) скриптовый вход: новые виды идут через общий диспетчер ----
            Check (mainCode.Contains ("if (IsBatchKind (action.Kind)) {"), "диспетчер `nbte-act` различает виды фазы S11b ДО поиска узла");
            Check (mainCode.Contains ("_formHost.SetAutoReply (new AndroidFormHost.AutoReply ());"),
                   "в скриптовом режиме подтверждение отвечает авто-режим (окно из рабочего потока не показывается)");
            string batchCases = MethodSlice (mainCode, "private static bool IsBatchKind (string kind)");

            foreach (string kind in new string[] { "selectadd", "selectdel", "selecttoggle", "selectprimary", "selectclear", "deleteselected" })
                Check (batchCases.Contains ("case \"" + kind + "\":"), "диспетчер знает вид `" + kind + "`");

            EqI (CountOccurrences (deleteMethod, "NbtProbeLog.Failure ("), 3,
                 "диагнозы метода — NBTE-FAIL: пустой набор, неготовый хост форм и причины отказа группы (по одной строке на причину)");

            // ---- (9) адаптер: подсветка всего набора, прежняя подсветка первичного не тронута ----
            Check (adapterCode.Contains ("public void SetSelectedPaths (IEnumerable<string> paths)"), "у адаптера есть подсветка всего набора");
            EqI (CountOccurrences (adapterCode, "MultiSelectedRowColor = \"#EAF2FB\""), 1, "светлый оттенок множественного выбора объявлен ОДИН раз");
            EqI (CountOccurrences (adapterCode, "SelectedRowColor = \"#D6E7F7\""), 1, "прежний цвет выбранной строки S8 НЕ изменён");
            Check (adapterCode.Contains ("view.SetBackgroundColor (Color.ParseColor (SelectedRowColor))")
                          && adapterCode.Contains ("view.SetBackgroundColor (Color.ParseColor (MultiSelectedRowColor))"),
                   "GetView красит и первичную, и остальные строки набора");
            Check (adapterCode.Contains ("IsPathSelected (SelectionPathOf (row))"), "строки набора ищутся по канону пути (не по ссылке на ряд)")
            ;
            Check (adapterCode.Contains ("private DataNode _selected;"), "одиночная подсветка S8 сохранена (пересборки списка её переживает)")
            ;
            Check (adapterCode.Contains ("public static List<NbtTreeRow> Flatten (DataNode root)")
                          && adapterCode.Contains ("public static int CountExpanded (List<NbtTreeRow> rows)"),
                   "обход плоского списка (эталон s7probe) не тронут")
            ;

            // ---- (10) ресурсы: самой фазе S11b новых подписей НЕ потребовалось; 70 = 61 прежняя +
            //      2 кнопки перемещения S12a-2 + 1 кнопка `Clear list` S12b-2 + 1 кнопка `Menu` S13 +
            //      1 кнопка `Undo` S15 + 1 кнопка `JSON` S16 + 2 переключателя вида hex-диалога S18 +
            //      1 кнопка `Refresh` S20 ----
            EqI (CountOccurrences (stringsText, "<string"), 70,
                 "в strings.xml 70 записей: S11b новых подписей не добавляла (кнопки `Yes`/`No` рядовые фреймворковые), рост — законные кнопки S12a-2, S12b-2, S13, S15, S16 (`JSON`), переключатели вида hex-диалога S18 и кнопка `Refresh` S20")
            ;
            Check (!stringsText.Contains ("Confirm Delete") && !stringsText.Contains ("selected tag"),
                   "в strings.xml нет строк заголовка/вопроса подтверждения удаления (канон живёт в NbtBatchLogic, кнопки рядовые)")
            ;

            // ---- (11) скриптовый слой: новые виды объявлены в коде ----
            Check (scriptCode.Contains ("\"selectadd\", \"selectdel\", \"selecttoggle\", \"selectprimary\", \"selectclear\", \"deleteselected\""),
                   "шесть новых видов объявлены списком BatchKinds одной строкой");
            Check (scriptCode.Contains ("public static readonly string[] BatchKinds"), "BatchKinds объявлен");
            Check (scriptCode.Contains ("public static bool IsBatchKind (string kind)"), "IsBatchKind объявлен");
            Check (scriptCode.Contains ("foreach (string known in BatchKinds)"), "IsBatchKind перебирает именно BatchKinds");

            foreach (string kind in new string[] { "selectadd", "selectdel", "selecttoggle", "selectprimary", "selectclear", "deleteselected" })
                Check (scriptCode.Contains ("case \"" + kind + "\":"), "Parse знает вид `" + kind + "`");

            Check (scriptCode.Contains ("\"edit\", \"rename\", \"create\", \"delete\", \"copy\", \"cut\", \"paste\", \"save\","),
                   "эталонный KnownKinds (18) не тронут")
            ;
            EqI (CountOccurrences (scriptCode, "NbtProbeLog"), 0, "скриптовый слой ничего не печатает")
            ;

            Console.WriteLine ();
        }

        private static int CountNamespaceDecls (string text)
        {
            int n = 0;

            foreach (string line in LinesOf (text)) {
                if (line.TrimStart ().StartsWith ("namespace ", StringComparison.Ordinal))
                    n++;
            }

            return n;
        }

        // ============================================================
        //  13. csproj без пакетов, эталонные sha256 NBTModel.dll (модель не тронута)
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 13. csproj зонда и android-проекта без пакетов; эталонные sha256 NBTModel.dll (модель не менялась) ---");

            string androidCsproj = File.ReadAllText (RepoPath ("NBTExplorer.Android", "NBTExplorer.Android.csproj"));
            string probeCsproj = File.ReadAllText (RepoPath ("scripts", "verify", "s11bprobe", "s11bprobe.csproj"));

            string androidCode = StripComments (androidCsproj);

            Check (!androidCode.Contains ("<PackageReference"), "в NBTExplorer.Android.csproj нет PackageReference (только ProjectReference на NBTModel)");
            Check (androidCsproj.Contains ("<ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная ссылка android-проекта — ProjectReference на NBTModel");
            Check (!androidCsproj.Contains ("NbtBatchLogic"), "android-проект НЕ перечисляет файлы вручную: новый слой входит glob'ом **/*.cs")
            ;

            Check (!probeCsproj.Contains ("<PackageReference"), "в s11bprobe.csproj нет PackageReference (только фреймворковые сборки)");
            Check (probeCsproj.Contains ("<TargetFramework>net8.0</TargetFramework>"),
                   "s11bprobe — чистый net8.0 (сам факт компиляции production-файлов доказывает чистоту слоя S11b)");
            Check (probeCsproj.Contains ("NbtBatchLogic.cs"), "s11bprobe подключает NbtBatchLogic.cs")
            ;
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s11bprobe подключает NbtProbeLog.cs (настоящие печататели)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s11bprobe подключает NbtEditScript.cs (разбор `nbte-act`)");
            Check (probeCsproj.Contains ("NbtConfirmLogic.cs"), "s11bprobe подключает NbtConfirmLogic.cs (слой S11a: сверка, что он не затронут)");
            Check (probeCsproj.Contains ("NbtEditLogic.cs"), "s11bprobe подключает NbtEditLogic.cs");
            Check (probeCsproj.Contains ("s8probe\\LogStub.cs"), "s11bprobe линкует заглушку Android.Util.Log из s8probe (дубликат не создаётся)");
            EqI (CountOccurrences (probeCsproj, "<Compile Include="), 6, "у s11bprobe ровно шесть подключённых чужих исходников");
            EqI (CountOccurrences (probeCsproj, "<ProjectReference"), 1, "у s11bprobe ровно одна ProjectReference (NBTModel)");
            Check (probeCsproj.Contains ("<AssemblyName>s11bprobe</AssemblyName>"), "имя сборки зонда — s11bprobe");

            Assembly self = Assembly.GetExecutingAssembly ();
            bool refsPlatform = false;

            foreach (AssemblyName an in self.GetReferencedAssemblies ()) {
                if (an.Name == "Mono.Android" || an.Name == "Java.Interop" || an.Name == "System.Drawing")
                    refsPlatform = true;
            }

            Check (!refsPlatform, "сборка зонда НЕ ссылается на Mono.Android/Java.Interop/System.Drawing");

            foreach (string rel in new string[] { ModelReleaseRel, ModelDebugRel }) {
                string path = RepoPath (rel.Split (new char[] { Path.DirectorySeparatorChar, '\\' }));
                Check (File.Exists (path), "артефакт модели найден: " + rel);

                if (!File.Exists (path)) {
                    Check (false, "нет артефакта " + rel + " — пересобери solution (`dotnet build NBTExplorer.sln -c Release -m:1 -nr:false`)");
                    continue;
                }

                string sha = Sha256 (path);
                string want = (rel.IndexOf ("Release", StringComparison.Ordinal) >= 0) ? ModelReleaseSha : ModelDebugSha;
                EqS (sha, want, "sha256 " + rel + " совпал с эталоном report.md §5 → NBTModel/** не изменена");
            }

            Console.WriteLine ();
        }

        // ============================================================
        //  14. Фикстуры ПОСЛЕ прогона: исходные файлы не изменены
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                   long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 14. фикстуры после прогона: исходные файлы побайтово не изменились ---");

            string level = Fixture (LevelRel);
            string region = Fixture (RegionRel);

            EqS (Sha256 (level), levelShaBefore, "исходный level.dat: sha256 ДО == ПОСЛЕ (все мутации шли только в копиях .tmp\\s11bwork)");
            EqL (SizeOf (level), levelSizeBefore, "исходный level.dat: размер ДО == ПОСЛЕ");
            EqS (Sha256 (level), LevelSha, "исходный level.dat побайтово равен эталону манифеста ПОСЛЕ прогона");
            EqS (Sha256 (region), regionShaBefore, "исходный r.0.0.mca: sha256 ДО == ПОСЛЕ");
            EqL (SizeOf (region), regionSizeBefore, "исходный r.0.0.mca: размер ДО == ПОСЛЕ");
            EqS (Sha256 (region), RegionSha, "исходный r.0.0.mca побайтово равен эталону манифеста ПОСЛЕ прогона");

            Console.WriteLine ();
        }

        // ============================================================
        //  main
        // ============================================================

        // Модель при чтении NBT-файла не закрывает все потоки, поэтому временный каталог может быть
        // ещё занят процессом: чистка — best-effort с повторами, её провал НЕ является проверкой.
        private static void TryDeleteTree (string dir)
        {
            for (int attempt = 0; attempt < 4; attempt++) {
                try {
                    GC.Collect ();
                    GC.WaitForPendingFinalizers ();
                    Directory.Delete (dir, true);
                    return;
                } catch (Exception) {
                }
            }

            Console.WriteLine ("NOTE   временный каталог не удалён (модель держит handle на файл): " + dir);
        }

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s11bwork", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s11bprobe: множественный выбор и пакетное удаление (чистый слой NbtBatchLogic + печататели NbtProbeLog)");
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

            InstallFormDelegates ();

            try {
                DeleteTextCanonChecks ();
                SelectionChecks ();
                GroupGateChecks ();
                ElisionAndPlanChecks ();
                ScriptParseChecks ();
                FormatChecks ();
                StrictFormatChecks ();
                SanitizeChecks ();
                ScenarioSequenceChecks ();
                RealLevelDeleteChecks ();
                RealRegionDeleteChecks ();
                SourceDisciplineChecks ();
                BuildArtifactChecks ();
            } finally {
                ClearFormDelegates ();
            }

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
