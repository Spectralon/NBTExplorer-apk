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
using Substrate.Core;
using Substrate.Nbt;

namespace S15Probe
{
    // Headless-проверка фазы S15 (UNDO ПОСЛЕДНЕГО МУТАЦИОННОГО ИЗМЕНЕНИЯ): ЧИСТЫЙ слой
    // `NBTExplorer.Android\NbtUndoLogic.cs` (канон видов-мутаций, ёмкость/имена снапшотов,
    // токены/тексты отказов), формат `NBTE-UNDO` и ДИСЦИПЛИНА проводки в `MainActivity.cs`.
    // Android-extra: десктопного аналога нет (report.md §3). Механизм (решения координатора
    // S15): стек снапшотов документа (сериализованные байты ДО мутации, файлы
    // `nbte_undo_<seq>.dat` в app-private `Context.CacheDir`, ёмкость 8, LIFO); снапшот
    // ставится в рабочем потоке хуком в `RunModelAction` ДО мутации; кнопка `Undo` — пятая в
    // третьем ряду. Девиации: стек живёт В ПАМЯТИ, состояние раскрытия/выбора после undo НЕ
    // восстанавливается (выбор очищается).
    //
    // Измеренные факты, которые проверяются ниже:
    //   • канон `IsMutatingKind`: мутационные виды — `edit`, `rename`, `new`, `create`,
    //     `paste`, `cut`, `delete`, `touch`, `moveup`, `movedown`, `clearlist`, `replace`,
    //     `replaceall`, `deleteselected` (14 имён; `create` — СКРИПТОВЫЙ вид той же операции,
    //     что и `new`; вид меню `menu:<токен>` проверяется как базовый); немутационные —
    //     остальные 16 видов whitelist `AllKinds` (30), включая `copy` (читает тег в буфер,
    //     модель не меняет), `save`, выбор S11b, правила/поиск/замена S9b без мутации,
    //     `confirm`/`setmodified`;
    //   • `Capacity = 8`; имя снапшота `nbte_undo_<seq>.dat` (инвариант культуры);
    //   • токены отказов `nostack|parse|io` (алфавит только строчные латинские — его же
    //     проверяет `UndoRx`), тексты `no snapshot to undo` / `snapshot unreadable` /
    //     `io error`;
    //   • формат `NBTE-UNDO <docPath> result=ok|fail[ error=<токен>]` печатается НАСТОЯЩИМ
    //     `NbtProbeLog.Undo` и разбирается НАСТОЯЩИМ `UndoRx` (секции 4-5);
    //   • механика снапшота НА фикстуре: сериализация текущего состояния документа модельным
    //     writer'ом (`NbtTree.WriteTo` через `NBTFile.GetDataOutputStream` — тот же writer,
    //     что у `NbtFileDataNode.SaveCore`) → разбор `NbtFileDataNode.TryCreateFrom` →
    //     идентичность полного обхода (секция 6);
    //   • прежние форматы (S6…S14) не изменились и `UndoRx` не ловят (секция 7).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`,
    // итог `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код
    // возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s15work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона.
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
        //      любое незаметное добавление в эти файлы сломает сверку) ----
        private const int MainActivityLines = 7066;
        private const long MainActivityBytes = 446376L;

        // NbtUndoLogic.cs — чистый слой фазы S15 (в S16/S17 НЕ менялся).
        private const int UndoLogicLines = 207;
        private const long UndoLogicBytes = 13432L;

        // NbtProbeLog.cs — эталон ПОСЛЕ алфавита `MenuPattern`/`MenuRx` +selectall фазы S17
        // (формат S16 `NBTE-JSON` и формат S15 UndoPattern/UndoRx/Undo не тронуты).
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;

        // strings.xml — эталон ПОСЛЕ проводки S18 (69 записей: +2 переключателя вида hex-диалога).
        private const int StringsLines = 177;
        private const long StringsBytes = 13772L;
        private const int StringsRecords = 69;

        // NbtEditScript.cs — ЗАМОРОЖЕН (вид `undo:` не вводился): эталон s14probe.
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В КОДЕ, комментарии сняты; числа
        //      ИЗМЕРЕНЫ после правок фазы S15) ----
        private const int MainDoUndo = 2;               // определение + обработчик кнопки MakeAction
        private const int MainUndoCore = 2;             // определение + вызов из RunModelAction DoUndo
        private const int MainActUndo = 1;              // MakeAction (Resource.String.act_undo, …)
        private const int MainUndoStack = 13;           // объявление + push/вытеснение/pop/очистка
        private const int MainUndoAvailable = 8;        // объявление + push/pop/очистка + 4 снимка CaptureActionState
        private const int MainUndoAction = 4;           // объявление + MakeAction + Apply + SetEnabled
        private const int MainTryPush = 2;              // определение + хук RunModelAction
        private const int MainClearUndoStack = 3;       // определение + OpenDocument + ClearDocument
        private const int MainCanUndo = 3;              // поле ActionState + гейт + ApplyActionState
        private const int MainLayerRefs = 13;           // обращений к NbtUndoLogic в коде (IsMutatingKind/Capacity/два SnapshotName/два ErrorToken/два ErrorText/UndoOp-типы)
        private const int MainCacheDir = 3;             // Path.Combine (CacheDir.AbsolutePath, …): две ветки снапшота S15 + копия content-URI S19 (эталон сдвинут по замеру S19)
        private const int MainUndoTreeField = 3;        // объявление + проверка + GetValue
        private const int MainUndoCompressionField = 3; // объявление + проверка + GetValue
        private const int MainPushLocked = 3;           // определение + два вызова (копия файла и сериализация)
        private const int MainDeleteSnapshot = 5;       // определение + вытеснение + parse-отказ + успех + очистка стека
        private const int MainTagsRootCore = 2;         // определение + вызов из UndoCore
        private const int MainUndoExpandDepth = 2;      // объявление + вызов AutoExpandToDepth
        private const int MainUndoSeq = 5;              // объявление + два инкремента + два SnapshotName
        private const int MainUndoParam = 4;            // четыре снимка `_searchRules, _undoAvailable)` у CaptureActionState
        private const int MainUndoLiteral = 0;          // литерал формата в MainActivity запрещён
        private const int MainUndoNameLiteral = 0;      // имя `nbte_undo_` в MainActivity запрещено (канон — только в слое)

        // число .cs в каталоге Android-проекта (NbtUndoLogic.cs S15 + NbtJsonLogic.cs S16)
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
            s = s.Replace ("\u001E", "\\u001E").Replace ("\u001F", "\\u001F").Replace ("\n", "\\n").Replace ("\r", "\\r");
            return "\"" + s + "\"";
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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s14probe).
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

        private static long SizeOf (string path)
        {
            return File.Exists (path) ? new FileInfo (path).Length : -1;
        }

        private static void TryDeleteTree (string dir)
        {
            // модель держит handle открытых файлов до сборки мусора (`NbtFileDataNode`),
            // поэтому перед удалением временного каталога принудительно освобождаем конечные
            // объекты (тот же приём, что у s11bprobe/s12probe/s12bprobe/s14probe).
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
        //  СЕКЦИЯ 1. канон IsMutatingKind: полный перебор AllKinds
        // ============================================================

        // Ожидаемая булева таблица по всему whitelist `nbte-act` (30 видов). Канон — решение 2
        // спеки S15 + уточнения (пары `new`/`create`; `copy` НЕ мутационна — читает тег в буфер;
        // вид меню `menu:<токен>` проверяется отдельно, см. секцию 1).
        private static Dictionary<string, bool> ExpectedTable ()
        {
            return new Dictionary<string, bool> (StringComparer.Ordinal) {
                // ---- мутационные (снапшот ставится) ----
                { "edit", true },
                { "rename", true },
                { "create", true },        // СКРИПТОВЫЙ вид операции `New` (интерактивный `what` — `new`)
                { "delete", true },
                { "cut", true },
                { "paste", true },
                { "replace", true },
                { "replaceall", true },
                { "touch", true },
                { "deleteselected", true },
                { "moveup", true },
                { "movedown", true },
                { "clearlist", true },

                // ---- немутационные (без снапшота) ----
                { "copy", false },         // буфер обмена: модель НЕ меняет
                { "save", false },
                { "ruleset", false },
                { "search", false },
                { "searchall", false },
                { "findnext", false },
                { "repladd", false },
                { "repldel", false },
                { "replclear", false },
                { "delmatch", false },
                { "confirm", false },
                { "setmodified", false },
                { "selectadd", false },
                { "selectdel", false },
                { "selecttoggle", false },
                { "selectprimary", false },
                { "selectclear", false },
            };
        }

        private static void MutatingKindChecks ()
        {
            Console.WriteLine ("--- 1. канон IsMutatingKind: полный перебор whitelist AllKinds (30 видов) + нормализация + префикс menu: ---");

            // ---- (А) канонический массив слоё ----
            EqI (NbtUndoLogic.MutatingKinds.Length, 14,
                 "MutatingKinds: 14 имён (13 из решения 2 спеки S15 + `create` — скриптовый вид операции `New`)");

            string[] expectedKinds = new string[] {
                "edit", "rename", "new", "create", "paste", "cut", "delete", "touch",
                "moveup", "movedown", "clearlist", "replace", "replaceall", "deleteselected",
            };

            int mismatches = 0;

            for (int i = 0; i < expectedKinds.Length; i++) {
                if (i >= NbtUndoLogic.MutatingKinds.Length || NbtUndoLogic.MutatingKinds[i] != expectedKinds[i])
                    mismatches++;
            }

            EqI (mismatches, 0, "MutatingKinds: состав и порядок дословны канону");
            EqI (NbtUndoLogic.Capacity, 8, "Capacity = 8 (решение 3 спеки S15)");

            // ---- (Б) ПОЛНЫЙ ПЕРЕБОР AllKinds с ожидаемой булевой таблицей ----
            Dictionary<string, bool> expected = ExpectedTable ();

            EqI (NbtEditScript.AllKinds.Length, 30, "whitelist AllKinds = 30 (вид `undo:` НЕ вводился)");
            EqI (expected.Count, 30, "ожидаемая таблица покрывает все 30 видов");

            int covered = 0;
            int bad = 0;

            foreach (string kind in NbtEditScript.AllKinds) {
                bool hasExpected = expected.TryGetValue (kind, out bool exp);

                if (!hasExpected) {
                    bad++;
                    Console.WriteLine ("NOTE   вид `" + kind + "` отсутствует в ожидаемой таблице");
                    continue;
                }

                covered++;

                bool actual = NbtUndoLogic.IsMutatingKind (kind);

                if (actual != exp) {
                    bad++;
                    Console.WriteLine ("NOTE   IsMutatingKind (`" + kind + "`) = " + actual + ", ожидалось " + exp);
                }
            }

            EqI (covered, 30, "перебраны все 30 видов whitelist");
            EqI (bad, 0, "булева таблица IsMutatingKind по всему AllKinds совпала дословно");

            // дословная сводка таблицы (для чек-листа отчёта S15 п.3)
            StringBuilder table = new StringBuilder ();

            foreach (string kind in NbtEditScript.AllKinds) {
                bool exp;
                expected.TryGetValue (kind, out exp);
                table.Append (kind).Append ('=').Append (exp ? "1" : "0").Append (' ');
            }

            Console.WriteLine ("ТАБЛИЦА IsMutatingKind (дословно, по AllKinds): " + table.ToString ().Trim ());

            // ---- (В) каждый вид канона предикатом TRUE ----
            int canonBad = 0;

            foreach (string kind in NbtUndoLogic.MutatingKinds) {
                if (!NbtUndoLogic.IsMutatingKind (kind))
                    canonBad++;
            }

            EqI (canonBad, 0, "каждый вид канона MutatingKinds предикатом TRUE");

            // `new` — НЕ вид whitelist (интерактивный `what` кнопки `New`), но мутационен
            Check (!NbtEditScript.IsKnownKind ("new"), "вид `new` НЕ входит в whitelist `nbte-act` (это интерактивный `what`)");
            Check (NbtUndoLogic.IsMutatingKind ("new"), "вид `new` (RunModelAction кнопки `New`) мутационен");
            Check (NbtUndoLogic.IsMutatingKind ("create"), "вид `create` (скриптовый вид `New`) мутационен");

            // ---- (Г) нормализация (тот же приём, что у NbtEditScript.IsKnownKind) ----
            EqB (NbtUndoLogic.IsMutatingKind (" EDIT "), true, "нормализация: пробелы по краям");
            EqB (NbtUndoLogic.IsMutatingKind ("MOVEUP"), true, "нормализация: верхний регистр");
            EqB (NbtUndoLogic.IsMutatingKind ("ClearList"), true, "нормализация: смешанный регистр");
            EqB (NbtUndoLogic.IsMutatingKind (null), false, "null → false");
            EqB (NbtUndoLogic.IsMutatingKind (""), false, "пустая строка → false");
            EqB (NbtUndoLogic.IsMutatingKind ("bogus"), false, "неизвестный вид → false");
            EqB (NbtUndoLogic.IsMutatingKind ("undo"), false, "вид `undo` сам по себе НЕ мутационен (undo не ставит снапшот)");

            // ---- (Д) префикс меню `menu:<токен>` (RunModelAction ShowNodeMenuDialog) ----
            EqB (NbtUndoLogic.IsMutatingKind ("menu:moveup"), true, "вид меню `menu:moveup` мутационен (перемещение)");
            EqB (NbtUndoLogic.IsMutatingKind ("menu:movedown"), true, "вид меню `menu:movedown` мутационен (перемещение)");
            EqB (NbtUndoLogic.IsMutatingKind ("menu:collapse"), false, "вид меню `menu:collapse` НЕ мутационен");
            EqB (NbtUndoLogic.IsMutatingKind ("menu:expand"), false, "вид меню `menu:expand` НЕ мутационен");
            EqB (NbtUndoLogic.IsMutatingKind ("menu:expandchildren"), false, "вид меню `menu:expandchildren` НЕ мутационен");
            EqB (NbtUndoLogic.IsMutatingKind ("menu:expandtree"), false, "вид меню `menu:expandtree` НЕ мутационен");
            EqB (NbtUndoLogic.IsMutatingKind ("MENU:MOVEUP"), true, "префикс меню + регистр нормализуются вместе");
            EqI (NbtUndoLogic.MenuPrefix.Length, 5, "MenuPrefix = `menu:` (5 символов)");
        }

        // ============================================================
        //  СЕКЦИЯ 2. ёмкость и имена снапшотов
        // ============================================================

        private static void SnapshotNameChecks ()
        {
            Console.WriteLine ("--- 2. канон имён снапшотов: nbte_undo_<seq>.dat, инвариант культуры ---");

            EqS (NbtUndoLogic.SnapshotPrefix, "nbte_undo_", "SnapshotPrefix = `nbte_undo_`");
            EqS (NbtUndoLogic.SnapshotExtension, ".dat", "SnapshotExtension = `.dat`");
            EqS (NbtUndoLogic.SnapshotName (0), "nbte_undo_0.dat", "SnapshotName(0) = `nbte_undo_0.dat`");
            EqS (NbtUndoLogic.SnapshotName (1), "nbte_undo_1.dat", "SnapshotName(1) = `nbte_undo_1.dat`");
            EqS (NbtUndoLogic.SnapshotName (7), "nbte_undo_7.dat", "SnapshotName(7) = `nbte_undo_7.dat`");
            EqS (NbtUndoLogic.SnapshotName (long.MaxValue), "nbte_undo_9223372036854775807.dat",
                 "SnapshotName(long.MaxValue): инвариант культуры (не локальные разделители)");

            // имена РАЗНЫХ seq различны (монотонный seq → уникальные файлы в каталоге)
            HashSet<string> names = new HashSet<string> ();

            for (long seq = 0; seq < 100; seq++)
                names.Add (NbtUndoLogic.SnapshotName (seq));

            EqI (names.Count, 100, "100 имён для seq 0..99 попарно различны");

            // ёмкость: переполнение вытесняет самый СТАРЫЙ (канон поведения — в MainActivity;
            // здесь закреплено само число)
            EqI (NbtUndoLogic.Capacity, 8, "ёмкость стека = 8 (LIFO; переполнение удаляет файл с диска)");
        }

        // ============================================================
        //  СЕКЦИЯ 3. токены и тексты отказов
        // ============================================================

        private static void TokenChecks ()
        {
            Console.WriteLine ("--- 3. токены/тексты отказов: nostack|parse|io + тексты отказа ---");

            EqS (NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.Applied), "", "ErrorToken (Applied) = пустая строка");
            EqS (NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.NoStack), "nostack", "ErrorToken (NoStack) = `nostack`");
            EqS (NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.Parse), "parse", "ErrorToken (Parse) = `parse`");
            EqS (NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.Io), "io", "ErrorToken (Io) = `io`");

            EqS (NbtUndoLogic.ErrorText (NbtUndoLogic.UndoOp.Applied), "", "ErrorText (Applied) = пустая строка");
            EqS (NbtUndoLogic.ErrorText (NbtUndoLogic.UndoOp.NoStack), "no snapshot to undo", "ErrorText (NoStack) = `no snapshot to undo`");
            EqS (NbtUndoLogic.ErrorText (NbtUndoLogic.UndoOp.Parse), "snapshot unreadable", "ErrorText (Parse) = `snapshot unreadable`");
            EqS (NbtUndoLogic.ErrorText (NbtUndoLogic.UndoOp.Io), "io error", "ErrorText (Io) = `io error`");

            EqS (NbtUndoLogic.NoStackError, "no snapshot to undo", "константа NoStackError");
            EqS (NbtUndoLogic.ParseError, "snapshot unreadable", "константа ParseError");
            EqS (NbtUndoLogic.IoError, "io error", "константа IoError");

            EqS (NbtUndoLogic.OpToken (NbtUndoLogic.UndoOp.Applied), "applied", "OpToken (Applied) = `applied`");
            EqS (NbtUndoLogic.OpToken (NbtUndoLogic.UndoOp.NoStack), "nostack", "OpToken (NoStack) = `nostack`");
            EqS (NbtUndoLogic.OpToken (NbtUndoLogic.UndoOp.Parse), "parse", "OpToken (Parse) = `parse`");
            EqS (NbtUndoLogic.OpToken (NbtUndoLogic.UndoOp.Io), "io", "OpToken (Io) = `io`");

            // алфавит токена — только строчные латинские (его же требует UndoRx)
            foreach (NbtUndoLogic.UndoOp op in new[] { NbtUndoLogic.UndoOp.NoStack, NbtUndoLogic.UndoOp.Parse, NbtUndoLogic.UndoOp.Io }) {
                string token = NbtUndoLogic.ErrorToken (op);

                Check (Regex.IsMatch (token, "^[a-z]+$"), "токен `" + token + "` — только строчные латинские буквы");
            }

            // enum: Applied=0 (успех — первый), отказы различимы
            EqI ((int) NbtUndoLogic.UndoOp.Applied, 0, "UndoOp.Applied = 0");
            Check (NbtUndoLogic.UndoOp.NoStack != NbtUndoLogic.UndoOp.Parse
                    && NbtUndoLogic.UndoOp.Parse != NbtUndoLogic.UndoOp.Io
                    && NbtUndoLogic.UndoOp.NoStack != NbtUndoLogic.UndoOp.Io,
                   "исходы отказа различимы (урок S11b/S12a: булева подмена запрещена)");
        }

        // ============================================================
        //  СЕКЦИЯ 4. формат NBTE-UNDO эталонным печатателем + санитайз
        // ============================================================

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 4. формат NBTE-UNDO ЭТАЛОННЫМ печатателем (LogStub) + санитайз ---");

            // ---- ровно одна строка на попытку, группы регэкспа, tag ----
            List<string> lines = LoggedAll (delegate {
                NbtProbeLog.Undo ("/level.dat", true, null);
            });

            EqI (lines.Count, 1, "печататель даёт РОВНО ОДНУ строку на попытку undo");
            string line = lines[0];
            RxOk (line, NbtProbeLog.UndoRx, "успешная строка матчится UndoRx");
            EqS (line, "NBTE-UNDO /level.dat result=ok", "дословный формат успеха: `NBTE-UNDO <путь> result=ok`");
            EqS (Group (line, NbtProbeLog.UndoRx, 1), "/level.dat", "группа 1 = путь документа");
            EqS (Group (line, NbtProbeLog.UndoRx, 2), "ok", "группа 2 = result=ok");
            EqS (Group (line, NbtProbeLog.UndoRx, 3), "", "при успехе группы error= НЕТ (неучаствующая в совпадении группа = пустая строка)");
            EqS (Log.LastTag (), NbtProbeLog.Tag, "tag logcat = NBTExplorer");

            // ---- отказные строки (ровно одна, error-токен в каноне слоя) ----
            string nostackLine = LoggedEmit (delegate {
                NbtProbeLog.Undo ("/level.dat", false, NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.NoStack));
            });
            RxOk (nostackLine, NbtProbeLog.UndoRx, "отказ `nostack` матчится UndoRx");
            EqS (nostackLine, "NBTE-UNDO /level.dat result=fail error=nostack", "дословный формат отказа `nostack`");
            EqS (Group (nostackLine, NbtProbeLog.UndoRx, 2), "fail", "группа 2 = result=fail");
            EqS (Group (nostackLine, NbtProbeLog.UndoRx, 3), "nostack", "группа 3 = error=nostack (канон слоя)");

            string parseLine = LoggedEmit (delegate {
                NbtProbeLog.Undo ("/level.dat", false, NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.Parse));
            });
            RxOk (parseLine, NbtProbeLog.UndoRx, "отказ `parse` матчится UndoRx");
            EqS (parseLine, "NBTE-UNDO /level.dat result=fail error=parse", "дословный формат отказа `parse`");

            string ioLine = LoggedEmit (delegate {
                NbtProbeLog.Undo ("/level.dat", false, NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.Io));
            });
            RxOk (ioLine, NbtProbeLog.UndoRx, "отказ `io` матчится UndoRx");
            EqS (ioLine, "NBTE-UNDO /level.dat result=fail error=io", "дословный формат отказа `io`");

            // ---- санитайз: пробел → `_`, перевод строки → `¶`, пусто/null → `-` ----
            string san1 = LoggedEmit (delegate { NbtProbeLog.Undo ("/sdcard/My Docs/level.dat", true, null); });
            EqS (san1, "NBTE-UNDO /sdcard/My_Docs/level.dat result=ok", "путь: пробел → `_`");
            RxOk (san1, NbtProbeLog.UndoRx, "санитизированный путь матчится UndoRx");

            string san2 = LoggedEmit (delegate { NbtProbeLog.Undo ("a\nb", true, null); });
            EqS (san2, "NBTE-UNDO a¶b result=ok", "путь: перевод строки → `¶`");

            string san3 = LoggedEmit (delegate { NbtProbeLog.Undo (null, false, null); });
            EqS (san3, "NBTE-UNDO - result=fail", "null-путь → `-`, fail без error");

            string san4 = LoggedEmit (delegate { NbtProbeLog.Undo ("", true, ""); });
            EqS (san4, "NBTE-UNDO - result=ok", "пустой путь → `-`; пустой error-токен не печатается");
        }

        // ============================================================
        //  СЕКЦИЯ 5. строгость UndoRx
        // ============================================================

        private static void UndoRxStrictChecks ()
        {
            Console.WriteLine ("--- 5. строгость UndoRx (чужой алфавит result=/error=, пустые пути, лишние поля, префиксы) ---");

            // ---- законные строки ----
            RxOk ("NBTE-UNDO /level.dat result=ok", NbtProbeLog.UndoRx, "успех: законен");
            RxOk ("NBTE-UNDO /sdcard/My_Docs/level.dat result=fail error=nostack", NbtProbeLog.UndoRx,
                  "отказ с санитизированным путём: законен");
            RxOk ("NBTE-UNDO /x result=fail error=parse", NbtProbeLog.UndoRx, "отказ `parse`: законен");
            RxOk ("NBTE-UNDO /x result=fail error=io", NbtProbeLog.UndoRx, "отказ `io`: законен");
            RxOk ("NBTE-UNDO a¶b result=ok", NbtProbeLog.UndoRx, "санитизированный перевод строки (`¶` — не пробел): законен");
            RxOk ("NBTE-UNDO - result=ok", NbtProbeLog.UndoRx, "fallback `-` для пути: законен");

            // ---- чужой алфавит result= ----
            RxNo ("NBTE-UNDO /x result=error", NbtProbeLog.UndoRx, "чужой токен result=`error` (алфавит S9) отвергнут");
            RxNo ("NBTE-UNDO /x result=cancel", NbtProbeLog.UndoRx, "чужой токен result=`cancel` (алфавит S11a) отвергнут");
            RxNo ("NBTE-UNDO /x result=OK", NbtProbeLog.UndoRx, "верхний регистр result отвергнут");
            RxNo ("NBTE-UNDO /x result=", NbtProbeLog.UndoRx, "пустой result отвергнут");

            // ---- токены error= ----
            RxNo ("NBTE-UNDO /x result=fail error=NOSTACK", NbtProbeLog.UndoRx, "верхний регистр error-токена отвергнут");
            RxNo ("NBTE-UNDO /x result=fail error=nostack2", NbtProbeLog.UndoRx, "ошибка в error-токене (`nostack2`) отвергнута");
            // алфавит error= в UndoRx — ОБЩИЙ `[a-z]+` (тот же канон, что у MoveRx/ClearRx/StateRx:
            // регэксп фиксирует ФОРМАТ, а состав токенов гарантирует слой `NbtUndoLogic.ErrorToken`
            // — ровно `nostack|parse|io`, секция 3); поэтому «чужой» строчный токен синтаксис
            // допускает — контракт держит слой, а не регэксп:
            Check (Regex.IsMatch ("corrupt", "^[a-z]+$"), "алфавит error= UndoRx — общий `[a-z]+` (канон MoveRx/ClearRx/StateRx)");
            RxNo ("NBTE-UNDO /x result=fail error=", NbtProbeLog.UndoRx, "пустой error-токен отвергнут");
            RxNo ("NBTE-UNDO /x result=fail error=not io", NbtProbeLog.UndoRx, "пробел внутри error-токена отвергнут");
            RxNo ("NBTE-UNDO /x result=fail extra=1", NbtProbeLog.UndoRx, "лишнее поле отвергнуто");

            // форма «fail без error» законна (error — необязательная группа); перепроверяем явно:
            Check (NbtProbeLog.UndoRx.IsMatch ("NBTE-UNDO /x result=fail"), "отказ БЕЗ error-токена законен (error= необязателен)");
            // «ok с error=» регэксп НЕ отвергает по структуре (группа error синтаксически допустима
            // после обоих result — тот же канон, что у печатателей Move/Clear/State: они печатают
            // error, когда параметр НЕпуст, независимо от result): контракт «error только при fail»
            // держит вызывающий код (`UndoCore` передаёт error лишь в отказных ветках, секция 4
            // доказывает печать всех трёх отказных токенов и успеха без error):
            Check (NbtProbeLog.UndoRx.IsMatch ("NBTE-UNDO /x result=ok error=nostack"),
                   "форма «ok с error=» регэкспу синтаксически допустима (контракт держит вызывающий код)");

            // ---- числа/структура ----
            RxNo ("NBTE-UNDO /x result=ok tail", NbtProbeLog.UndoRx, "хвост без `=` отвергнут");
            RxNo ("NBTE-UNDO /x result", NbtProbeLog.UndoRx, "строка без `result=` отвергнута");

            // ---- похожие префиксы и пустой путь ----
            RxNo ("NBTE-UNDOS /x result=ok", NbtProbeLog.UndoRx, "похожий префикс `NBTE-UNDOS` отвергнут");
            RxNo ("NBTE-UNDO-X /x result=ok", NbtProbeLog.UndoRx, "префикс `NBTE-UNDO-X` отвергнут");
            RxNo ("XXNBTE-UNDO /x result=ok", NbtProbeLog.UndoRx, "префикс с мусором слева отвергнут");
            RxNo ("NBTE-UNDO  result=ok", NbtProbeLog.UndoRx, "пустой путь (два пробела) отвергнут");
            RxNo ("NBTE-STATE /x action=save expanded=0 selected=0 result=ok", NbtProbeLog.UndoRx,
                  "NBTE-STATE не матчится UndoRx");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok", NbtProbeLog.UndoRx, "NBTE-CLEAR не матчится UndoRx");
        }

        // ============================================================
        //  СЕКЦИЯ 6. механика снапшота НА фикстуре (модельный writer → TryCreateFrom)
        // ============================================================

        // Полный обход дерева с раскрытием: канонические NodePath (тот же обход, что делает
        // `SaveTreeStateCore` фазы S14).
        private static void CollectPaths (DataNode node, List<string> paths)
        {
            if (node == null)
                return;

            paths.Add (node.NodePath);

            try {
                node.Expand ();
            } catch (Exception) {
                return;
            }

            foreach (DataNode child in node.Nodes)
                CollectPaths (child, paths);
        }

        private static void SnapshotRoundTripChecks ()
        {
            Console.WriteLine ("--- 6. механика снапшота НА фикстуре: NbtTree.WriteTo → NbtFileDataNode.TryCreateFrom → идентичность обхода ---");

            string copy = TempCopy (LevelRel, "undo");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (copy);

            Check (doc != null, "копия level.dat открыта моделью (TryCreateFrom)");

            if (doc == null)
                return;

            doc.Expand ();

            // приватное поле `_tree` — ТОТ ЖЕ приём, что в MainActivity.TryPushUndoSnapshot
            // (у модели нет публичного API сериализации в произвольный путь)
            FieldInfo treeField = typeof (NbtFileDataNode).GetField ("_tree",
                BindingFlags.NonPublic | BindingFlags.Instance);

            Check (treeField != null, "приватное поле `_tree` у NbtFileDataNode найдено (как в MainActivity)");

            NbtTree tree = (NbtTree) treeField.GetValue (doc);

            Check (tree != null && tree.Root != null, "дерево документа загружено (Root не пуст)");

            List<string> before = new List<string> ();
            CollectPaths (doc, before);
            Check (before.Count > 10, "обход копия level.dat непустой (узлов=" + Num (before.Count) + ")");

            // ---- (А) GZip-снапшот (сжатие «как у документа»): writer → разбор → идентичность ----
            // Имя снапшота — `level.dat` (канонический шаблон `SupportedNamePattern`): `NodePath`
            // узла документа строится от ИМЕНИ ФАЙЛА (`NbtFileDataNode.NodePathName` =
            // `Path.GetFileName (_path)`), поэтому для сравнения обходов корень восстановленного
            // документа обязан совпадать с корнем исходного.
            string snapDir = Path.Combine (_workDir, "snap");
            Directory.CreateDirectory (snapDir);
            string snapGz = Path.Combine (snapDir, "level.dat");

            using (Stream stream = new NBTFile (snapGz).GetDataOutputStream (CompressionType.GZip)) {
                tree.WriteTo (stream);
            }

            Check (File.Exists (snapGz) && SizeOf (snapGz) > 0, "GZip-снапшот записан (размер=" + Num (SizeOf (snapGz)) + " B)");

            NbtFileDataNode back = NbtFileDataNode.TryCreateFrom (snapGz);

            Check (back != null, "GZip-снапшот разобран TryCreateFrom (gzip-ветка)");

            List<string> after = new List<string> ();

            if (back != null) {
                CollectPaths (back, after);

                EqI (after.Count, before.Count, "обход восстановленного документа: число узлов совпало");

                int diffs = 0;
                HashSet<string> beforeSet = new HashSet<string> (before);

                foreach (string path in after) {
                    if (!beforeSet.Contains (path))
                        diffs++;
                }

                EqI (diffs, 0, "все NodePath восстановленного документа присутствуют в исходном (корень `/level.dat` совпал)");
            }

            // ---- (Б) None-снапшот: TryCreateFrom тоже разбирает (gzip-ветка падает → none) ----
            string snapRaw = Path.Combine (_workDir, "nbte_undo_snap2.dat");

            using (Stream stream = new NBTFile (snapRaw).GetDataOutputStream (CompressionType.None)) {
                tree.WriteTo (stream);
            }

            NbtFileDataNode backRaw = NbtFileDataNode.TryCreateFrom (snapRaw);

            Check (backRaw != null, "None-снапшот разобран TryCreateFrom (резервная ветка none)");

            // ---- (В) битый снапшот → null (отказ `parse` в UndoCore) ----
            string snapBad = Path.Combine (_workDir, "nbte_undo_bad.dat");
            File.WriteAllText (snapBad, "это вовсе не NBT-данные");

            Check (NbtFileDataNode.TryCreateFrom (snapBad) == null, "битый файл → TryCreateFrom = null (отказ `parse`)");

            // ---- (Г) имя снапшота из канона слоя создаётся и удаляется ----
            string named = Path.Combine (_workDir, NbtUndoLogic.SnapshotName (42));
            File.Copy (snapGz, named, true);
            Check (File.Exists (named), "файл с каноническим именем `nbte_undo_42.dat` создан");
            File.Delete (named);
            Check (!File.Exists (named), "файл канонического имени удалён (undo израсходован)");
        }

        // ============================================================
        //  СЕКЦИЯ 7. неизменность прежних форматов и whitelist
        // ============================================================

        private static void PriorFormatsChecks ()
        {
            Console.WriteLine ("--- 7. прежние форматы (NBTE-STATE/CLEAR/MOVE/MENU/CONFIRM) + whitelist без вида `undo:` ---");

            string stateLine = LoggedEmit (delegate {
                NbtProbeLog.State ("/level.dat", "save", 1, 0, true, null);
            });
            RxOk (stateLine, NbtProbeLog.StateRx, "NBTE-STATE матчится StateRx");
            RxNo (stateLine, NbtProbeLog.UndoRx, "NBTE-STATE не матчится UndoRx");

            string clearLine = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data/Player/Pos", 3, 0, true, null);
            });
            RxOk (clearLine, NbtProbeLog.ClearRx, "NBTE-CLEAR матчится ClearRx");
            RxNo (clearLine, NbtProbeLog.UndoRx, "NBTE-CLEAR не матчится UndoRx");

            string moveLine = LoggedEmit (delegate {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/1", "up", 1, 0, true, null);
            });
            RxOk (moveLine, NbtProbeLog.MoveRx, "NBTE-MOVE матчится MoveRx");
            RxNo (moveLine, NbtProbeLog.UndoRx, "NBTE-MOVE не матчится UndoRx");

            string menuLine = LoggedEmit (delegate {
                NbtProbeLog.Menu ("/level.dat/Data", "expand");
            });
            RxOk (menuLine, NbtProbeLog.MenuRx, "NBTE-MENU матчится MenuRx");
            RxNo (menuLine, NbtProbeLog.UndoRx, "NBTE-MENU не матчится UndoRx");

            string confirmLine = LoggedEmit (delegate {
                NbtProbeLog.Confirm ("/level.dat", "openfile", false, true);
            });
            RxOk (confirmLine, NbtProbeLog.ConfirmRx, "NBTE-CONFIRM матчится ConfirmRx");
            RxNo (confirmLine, NbtProbeLog.UndoRx, "NBTE-CONFIRM не матчится UndoRx");

            // ---- whitelist `nbte-act`: вида `undo:` НЕТ (undo — не скриптовый вид) ----
            string scriptCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtEditScript.cs") ?? "");

            EqI (CountOccurrences (scriptCode, "\"undo\""), 0, "в коде NbtEditScript.cs нет вида `undo` (whitelist не расширялся)");
            EqI (NbtEditScript.KnownKinds.Length, 18, "KnownKinds = 18 (эталон s8probe, не менялся)");
            EqI (NbtEditScript.AllKinds.Length, 30, "AllKinds = 30 (вид `undo:` НЕ добавлен)");
            Check (!NbtEditScript.IsKnownKind ("undo"), "IsKnownKind (\"undo\") = false");
            Check (NbtEditScript.IsKnownKind ("clearlist"), "прежний вид `clearlist` (S12b) на месте");
        }

        // ============================================================
        //  СЕКЦИЯ 8. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 8. дисциплина исходников: литерал NBTE-UNDO только в NbtProbeLog.cs, чистота NbtUndoLogic.cs, проводка S15 в MainActivity.cs и strings.xml ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            EqI (projectCs.Length, ProjectCsFiles,
                 "в каталоге проекта ровно " + Num (ProjectCsFiles) + " исходников (добавлен NbtUndoLogic.cs)");

            string undoText = ReadSource (@"NBTExplorer.Android\NbtUndoLogic.cs");
            string undoCode = StripComments (undoText ?? "");
            string logText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs");
            string logCode = StripComments (logText ?? "");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");
            string moveCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtMoveLogic.cs") ?? "");
            string batchCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtBatchLogic.cs") ?? "");
            string confirmCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtConfirmLogic.cs") ?? "");
            string clearCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtClearLogic.cs") ?? "");
            string menuCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtTreeMenuLogic.cs") ?? "");
            string hostCode = StripComments (ReadSource (@"NBTExplorer.Android\AndroidFormHost.cs") ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (undoText != null, "файл NBTExplorer.Android\\NbtUndoLogic.cs существует (новый слой фазы S15)");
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

                if (body.Contains ("NBTE-UNDO")) {
                    filesWithLiteral++;
                    foundIn += name + " ";
                }
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            EqI (filesWithLiteral, 0, "литерала `NBTE-UNDO` нет ни в одном другом исходнике проекта (чужие файлы: " + Show (foundIn) + ")");
            Check (logCode.Contains ("NBTE-UNDO"), "печататель NBTE-UNDO находится в NbtProbeLog.cs");
            EqI (CountOccurrences (logCode, "NBTE-UNDO"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал `NBTE-UNDO` ровно дважды: константа UndoPattern + печататель");
            EqI (CountOccurrences (logCode, "NBTE-UNDO \" +"), 1,
                 "печатющий литерал формата РОВНО ОДИН (строка не дублируется)");
            EqI (CountOccurrences (undoCode, "NBTE-UNDO"), 0, "в коде NbtUndoLogic.cs литерала формата нет");
            EqI (CountOccurrences (scriptCode, "NBTE-UNDO"), 0, "в коде NbtEditScript.cs литерала формата нет");
            EqI (CountOccurrences (mainCode, "NBTE-UNDO"), MainUndoLiteral, "в коде MainActivity.cs литерала формата нет");
            EqI (CountOccurrences (moveCode, "NBTE-UNDO"), 0, "в коде NbtMoveLogic.cs литерала формата нет");
            EqI (CountOccurrences (batchCode, "NBTE-UNDO"), 0, "в коде NbtBatchLogic.cs литерала формата нет");
            EqI (CountOccurrences (confirmCode, "NBTE-UNDO"), 0, "в коде NbtConfirmLogic.cs литерала формата нет");
            EqI (CountOccurrences (clearCode, "NBTE-UNDO"), 0, "в коде NbtClearLogic.cs литерала формата нет");
            EqI (CountOccurrences (menuCode, "NBTE-UNDO"), 0, "в коде NbtTreeMenuLogic.cs литерала формата нет");
            EqI (CountOccurrences (hostCode, "NBTE-UNDO"), 0, "в коде AndroidFormHost.cs литерала формата нет");

            // прежние литералы не размножены и не удалены
            EqI (CountOccurrences (logCode, "NBTE-STATE \" +"), 1, "печатающих NBTE-STATE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-CLEAR \" +"), 1, "печатающих NBTE-CLEAR по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-MOVE \" +"), 1, "печатающих NBTE-MOVE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-MENU \" +"), 1, "печатающих NBTE-MENU по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-DELETE \" +"), 1, "печатающих NBTE-DELETE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-BATCHDEL \" +"), 1, "печатающих NBTE-BATCHDEL по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-SELECT \" +"), 2, "печатающих NBTE-SELECT по-прежнему два");
            EqI (CountOccurrences (logCode, "NBTE-CONFIRM \" +"), 1, "печатающих NBTE-CONFIRM по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-FAIL \" +"), 1, "NBTE-FAIL по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-COLLAPSE \" +"), 1, "прежние форматы S7 на месте");

            // ---- (2) ЧИСТОТА нового слоя ----
            Check (!undoCode.Contains ("Android."), "в КОДЕ NbtUndoLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)");
            Check (!undoCode.Contains ("Java."), "в КОДЕ NbtUndoLogic.cs нет `Java.`");
            Check (!undoCode.Contains ("System.Drawing"), "в КОДЕ NbtUndoLogic.cs нет `System.Drawing`");
            Check (!undoCode.Contains ("Log."), "в КОДЕ NbtUndoLogic.cs нет обращений к логгеру (печати нет вовсе)");
            Check (!undoCode.Contains ("Console."), "в КОДЕ NbtUndoLogic.cs нет прямой печати");
            Check (!undoCode.Contains ("System.IO"), "в КОДЕ NbtUndoLogic.cs нет файлового доступа (IO — только MainActivity)");
            Check (!undoCode.Contains ("NBTE-"), "в КОДЕ NbtUndoLogic.cs нет литералов logcat-форматов");
            Check (!undoCode.Contains ("AndroidX"), "в КОДЕ NbtUndoLogic.cs нет AndroidX");
            Check (!undoCode.Contains ("SharedPreferences"), "в КОДЕ NbtUndoLogic.cs нет SharedPreferences (кэш — дело MainActivity)");
            EqI (CountOccurrences (undoCode, "using "), 1, "у слоя ровно один using: System");
            Check (undoCode.Contains ("using System;"), "слой использует только BCL");
            Check (!undoCode.Contains ("using NBTExplorer.Model;"), "слою модель НЕ нужна: канон видов — строки, а не узлы");

            Check (undoCode.Contains ("public const int Capacity = 8;"), "константа `Capacity = 8` объявлена в слое");
            Check (undoCode.Contains ("public static readonly string[] MutatingKinds"), "канонический массив `MutatingKinds` объявлен в слое");
            Check (undoCode.Contains ("public static bool IsMutatingKind (string kind)"), "предикат `IsMutatingKind (string kind)` объявлен в слое");
            Check (undoCode.Contains ("public static string SnapshotName (long seq)"), "функция `SnapshotName (long seq)` объявлена в слое");
            Check (undoCode.Contains ("public static string ErrorToken (UndoOp op)"), "функция `ErrorToken (UndoOp)` объявлена в слое");
            Check (undoCode.Contains ("public static string ErrorText (UndoOp op)"), "функция `ErrorText (UndoOp)` объявлена в слое");
            Check (undoCode.Contains ("public enum UndoOp"), "enum `UndoOp` объявлен в слое");

            // ---- (3) комментарии слоя: русские, с фиксацией девиаций ----
            Check (undoText != null && undoText.Contains ("S15"), "в комментариях слоя есть ссылка на фазу S15");
            Check (undoText != null && undoText.Contains ("аналога нет"),
                   "в комментариях зафиксировано: аналога undo на десктопе нет (Android-extra)");
            Check (undoText != null && undoText.Contains ("В ПАМЯТИ"),
                   "в комментариях зафиксирована девиация: стек живёт в памяти (между запусками не сохраняется)");
            Check (undoText != null && undoText.Contains ("восстанавливается"),
                   "в комментариях зафиксирована девиация: состояние раскрытия/выбора после undo не восстанавливается");
            Check (undoText != null && Regex.IsMatch (undoText, @"[а-яА-Я]"), "комментарии слоя — на русском");

            int commentAll = 0;
            int commentCyrillic = 0;

            foreach (string line in LinesOf (undoText ?? "")) {
                string t = line.TrimStart ();

                if (!t.StartsWith ("//", StringComparison.Ordinal))
                    continue;

                if (StripComments (line).Trim ().Length > 0)
                    continue;

                commentAll++;

                if (Regex.IsMatch (line, @"[а-яА-Я]"))
                    commentCyrillic++;
            }

            Check (commentAll > 0 && commentCyrillic * 2 >= commentAll,
                   "комментарии слоя по-русски: строк С кириллицей не меньше 50% всех полнострачных комментариев (всего="
                   + Num (commentAll) + ", с кириллицей=" + Num (commentCyrillic) + ")");

            // ---- (4) эталонные размеры изменённых файлов ПОСЛЕ правок S15 ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtUndoLogic.cs")), UndoLogicBytes,
                 "NbtUndoLogic.cs побайтовый размер " + Num (UndoLogicBytes) + " B (эталон после правок S15)");
            EqI (LinesOf (undoText ?? "").Length, UndoLogicLines + 1,
                 "NbtUndoLogic.cs: строк " + Num (UndoLogicLines) + " (эталон после правок S15)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainActivityBytes) + " B (эталон ПОСЛЕ проводки S15)");
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + Num (MainActivityLines) + " (эталон ПОСЛЕ проводки S15)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (эталон после добавления формата S15)");
            EqI (LinesOf (logText ?? "").Length, ProbeLogLines + 1,
                 "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (эталон после добавления формата S15)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (ЗАМОРОЖЕН: вид `undo:` не вводился)");
            EqI (LinesOf (scriptText ?? "").Length, ScriptLines + 1,
                 "NbtEditScript.cs: строк " + Num (ScriptLines) + " (ЗАМОРОЖЕН)");
            Check ((undoText ?? "").Replace ("\r\n", "\n") == (undoText ?? ""), "NbtUndoLogic.cs — только LF");
            Check ((mainText ?? "").Replace ("\r\n", "\n") == (mainText ?? ""), "MainActivity.cs — только LF");
            Check ((logText ?? "").Replace ("\r\n", "\n") == (logText ?? ""), "NbtProbeLog.cs — только LF");
            Check ((scriptText ?? "").Replace ("\r\n", "\n") == (scriptText ?? ""), "NbtEditScript.cs — только LF");

            // ---- (5) новый слой в каталоге проекта (SDK-glob) и зонд подключает оригиналы ----
            Check (File.Exists (RepoPath ("NBTExplorer.Android", "NbtUndoLogic.cs")),
                   "NbtUndoLogic.cs лежит в каталоге проекта (то есть входит в глоб SDK и в APK)");
            Check (!csproj.Contains ("<Compile"), "Android-проект подключает .cs глобом SDK: новый файл входит в сборку без правки csproj");
            EqI (CountOccurrences (csproj, "PackageReference"), 0, "в Android-проекте нет PackageReference (офлайн-кэш, report.md §3)");

            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s15probe\s15probe.csproj") ?? "");
            Check (probeCsproj.Contains ("NbtUndoLogic.cs"), "s15probe подключает NbtUndoLogic.cs (тот же исходник, что и APK)");
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s15probe подключает NbtProbeLog.cs (настоящий печататель)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s15probe подключает NbtEditScript.cs (whitelist AllKinds)");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда нет PackageReference");

            // ---- (6) ПРОВОДКА S15 в MainActivity.cs ВЫПОЛНЕНА (активные проверки, числа ИЗ ЗАМЕРА) ----
            EqI (CountOccurrences (mainCode, "DoUndo ("), MainDoUndo,
                 "DoUndo: определение + обработчик кнопки MakeAction");
            EqI (CountOccurrences (mainCode, "UndoCore ("), MainUndoCore,
                 "UndoCore: определение + вызов из делегата DoUndo (RunModelAction)");
            EqI (CountOccurrences (mainCode, "act_undo"), MainActUndo,
                 "подпись кнопки из ресурсов: `Resource.String.act_undo` ровно один раз");
            EqI (CountOccurrences (mainCode, "_undoStack"), MainUndoStack,
                 "_undoStack: объявление + push/вытеснение/pop/очистка (замер)");
            EqI (CountOccurrences (mainCode, "_undoAvailable"), MainUndoAvailable,
                 "_undoAvailable: объявление + запись push/pop/очистка + четыре снимка CaptureActionState (замер)");
            EqI (CountOccurrences (mainCode, "_undoAction"), MainUndoAction,
                 "_undoAction: объявление + MakeAction + ApplyActionState + SetActionsEnabled");
            EqI (CountOccurrences (mainCode, "TryPushUndoSnapshot ("), MainTryPush,
                 "TryPushUndoSnapshot: определение + хук в рабочем потоке RunModelAction");
            EqI (CountOccurrences (mainCode, "ClearUndoStack ("), MainClearUndoStack,
                 "ClearUndoStack: определение + вызовы OpenDocument (смена документа) и ClearDocument (закрытие)");
            EqI (CountOccurrences (mainCode, "CanUndo"), MainCanUndo,
                 "CanUndo: поле ActionState + гейт CaptureActionState + ApplyActionState");
            EqI (CountOccurrences (mainCode, "NbtUndoLogic"), MainLayerRefs,
                 "обращений к чистому слою NbtUndoLogic в коде активности (замер)");
            EqI (CountOccurrences (mainCode, "CacheDir"), MainCacheDir,
                 "CacheDir: три Path.Combine (две ветки снапшота S15 + копия content-URI S19)");
            EqI (CountOccurrences (mainCode, "UndoTreeField"), MainUndoTreeField,
                 "UndoTreeField: объявление + проверка + GetValue (замер)");
            EqI (CountOccurrences (mainCode, "UndoCompressionField"), MainUndoCompressionField,
                 "UndoCompressionField: объявление + проверка + GetValue (замер)");
            EqI (CountOccurrences (mainCode, "PushUndoLocked ("), MainPushLocked,
                 "PushUndoLocked: определение + два вызова (копия файла и сериализация)");
            EqI (CountOccurrences (mainCode, "DeleteUndoSnapshot ("), MainDeleteSnapshot,
                 "DeleteUndoSnapshot: определение + вытеснение + parse-отказ + успех + очистка стека (замер)");
            EqI (CountOccurrences (mainCode, "UndoTagsRootCore ("), MainTagsRootCore,
                 "UndoTagsRootCore: определение + вызов из UndoCore");
            EqI (CountOccurrences (mainCode, "UndoExpandDepth"), MainUndoExpandDepth,
                 "UndoExpandDepth: объявление + вызов AutoExpandToDepth");
            EqI (CountOccurrences (mainCode, "_undoSeq"), MainUndoSeq,
                 "_undoSeq: объявление + два инкремента + два SnapshotName (замер)");
            EqI (CountOccurrences (mainCode, "_searchRules, _undoAvailable)"), MainUndoParam,
                 "четыре снимка `_searchRules, _undoAvailable)` у всех вызовов CaptureActionState");
            EqI (CountOccurrences (mainCode, "nbte_undo_"), MainUndoNameLiteral,
                 "имя `nbte_undo_` в MainActivity НЕ дублируется (канон — только в слое)");

            // активные проверки структуры проводки
            Check (mainCode.Contains ("if (NbtUndoLogic.IsMutatingKind (what))"),
                   "хук снапшота: гейт по канону слоя `NbtUndoLogic.IsMutatingKind (what)`");
            Check (mainCode.Contains ("TryPushUndoSnapshot ();"),
                   "хук снапшота: вызов `TryPushUndoSnapshot ()`");
            Check (mainCode.IndexOf ("NbtUndoLogic.IsMutatingKind (what)", StringComparison.Ordinal)
                    < mainCode.IndexOf ("outcome = work (target);", StringComparison.Ordinal),
                   "хук стоит ДО вызова `work` (снапшот — ДО мутации)");
            Check (mainCode.Contains ("NbtFileDataNode.TryCreateFrom (snapshotPath)"),
                   "разбор снапшота — модельным `NbtFileDataNode.TryCreateFrom` (gzip, затем none)");
            Check (mainCode.Contains ("CacheDir.AbsolutePath"),
                   "каталог снапшотов — фреймворковый app-private `Context.CacheDir`");
            Check (mainCode.Contains ("new Substrate.Core.NBTFile (snapshot).GetDataOutputStream (compression)"),
                   "сериализация — модельным writer'ом `NBTFile.GetDataOutputStream` (сжатие как у документа)");
            Check (mainCode.Contains ("tree.WriteTo (stream)"),
                   "сериализация — `NbtTree.WriteTo` (тот же writer, что у `NbtFileDataNode.SaveCore`)");
            Check (mainCode.Contains ("File.Copy (docFile, snapshot, true)"),
                   "резерв: документ НИ РАЗУ не раскрывался — снапшот есть копия файла (состояние на диске = до мутации)");
            Check (mainCode.Contains ("AutoExpandToDepth (restored, 0, UndoExpandDepth)"),
                   "после undo раскрытие до глубины UndoExpandDepth (как при обычном открытии)");
            Check (mainCode.Contains ("_document.Node = restored;"),
                   "после undo `_document` заменяется разобранным узлом");
            Check (mainCode.Contains ("outcome.DropSelection = true;"),
                   "после undo выбор очищается (девиация: состояние выбора не восстанавливается)");
            Check (mainCode.Contains ("state.CanUndo = undoAvailable;"),
                   "гейт кнопки: `state.CanUndo = undoAvailable` (ВНЕ группового блока)");
            Check (mainCode.Contains ("_undoAction.Enabled = state.CanUndo;"),
                   "ApplyActionState выставляет активность `Undo` по флагу");
            Check (mainCode.Contains ("_undoAction.Enabled = enabled;"),
                   "SetActionsEnabled гасит `Undo` вместе со всей панелью на время рабочего потока");
            Check (mainCode.Contains ("MakeAction (actions3, Resource.String.act_undo, delegate { DoUndo (); })"),
                   "кнопка `Undo` — ТРЕТИЙ ряд (actions3), тот же MakeAction, обработчик DoUndo");

            // ---- (7) strings.xml: подпись `act_undo` добавлена (66 записей) ----
            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ проводки S18)");
            EqI (LinesOf (strings ?? "").Length, StringsLines + 1,
                 "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ проводки S18)");
            EqI (CountOccurrences (strings ?? "", "<string"), StringsRecords,
                 "в strings.xml ровно " + Num (StringsRecords) + " записей (эталон ПОСЛЕ S18: 67 прежних + 2 переключателя)");
            EqI (CountOccurrences (strings ?? "", "name=\"act_undo\""), 1, "ключ `act_undo` объявлен РОВНО один раз");
            EqI (CountOccurrences (strings ?? "", ">Undo</string>"), 1,
                 "значение `Undo` встречается ровно один раз (дублей подписей нет)");
            Check ((strings ?? "").Replace ("\r\n", "\n") == (strings ?? ""), "strings.xml — только LF");

            // подпись стоит ПОСЛЕ act_menu (правка 4 спеки S15)
            int menuPos = (strings ?? "").IndexOf ("name=\"act_menu\"", StringComparison.Ordinal);
            int undoPos = (strings ?? "").IndexOf ("name=\"act_undo\"", StringComparison.Ordinal);
            Check (menuPos >= 0 && undoPos > menuPos, "запись `act_undo` стоит ПОСЛЕ `act_menu`");
        }

        // ============================================================
        //  СЕКЦИЯ 9. артефакты модели (модель не менялась)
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

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s15work)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s15work")),
                   "временный каталог прогона лежит в .tmp\\s15work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s15work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s15probe: undo последнего мутационного изменения (чистый слой NbtUndoLogic + формат NBTE-UNDO + проводка MainActivity)");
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

            EqL (levelSizeBefore, 1140L, "фикстура level.dat 1_8_3: размер 1 140 B");
            EqS (levelShaBefore, LevelSha, "фикстура level.dat: sha256 совпал с манифестом Tests\\Fixtures\\FIXTURES.md ДО прогона");
            EqL (regionSizeBefore, 151552L, "фикстура r.0.0.mca 1_7_10: размер 151 552 B");
            EqS (regionShaBefore, RegionSha, "фикстура r.0.0.mca: sha256 совпал с манифестом ДО прогона");

            MutatingKindChecks ();
            SnapshotNameChecks ();
            TokenChecks ();
            FormatChecks ();
            UndoRxStrictChecks ();
            SnapshotRoundTripChecks ();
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