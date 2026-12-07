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

namespace S14Probe
{
    // Headless-проверка фазы S14 (СОХРАНЕНИЕ СОСТОЯНИЯ ДЕРЕВА МЕЖДУ ЗАПУСКАМИ): ЧИСТЫЙ слой
    // `NBTExplorer.Android\NbtTreeStateLogic.cs` (канон сериализации), формат `NBTE-STATE` и
    // ДИСЦИПЛИНА проводки в `MainActivity.cs`. Android-extra: десктопного аналога нет; хранилище
    // — фреймворковые `SharedPreferences` (БЕЗ AndroidX), prefs-файл `nbte_tree_state`, ключ =
    // путь документа. Позиция прокрутки НЕ сохраняется (осознанная девиация спеки S14).
    //
    // Измеренные факты, которые проверяются ниже:
    //   • канон записи (S14b): три секции через `'\u001E'` (RECORD SEPARATOR — раскрытые пути /
    //     пути выбора / primary), пути внутри секции через `'\u001F'`; битая запись (2 или 4
    //     секции, пустые токены внутри секции, primary вне selection) → `TryDeserialize = false`.
    //     УРОК СМОУКА S14b: первоначальный разделитель `'\n'` ЛОМАЕТСЯ платформенным
    //     XML-writer'ом SharedPreferences (DIAG-замер: записано 12 символов, прочитано 16 —
    //     четыре хвостовых пробела перед `</string>`), поэтому канон не содержит `'\n'`;
    //   • инвариант разделителей: в `DataNode.NodePath` фикстур `level.dat` и `r.0.0.mca` нет
    //     ни `'\n'`, ни `'\r'`, ни `'\u001E'`, ни `'\u001F'` (замер полного обхода с
    //     раскрытием — секция 2);
    //   • формат `NBTE-STATE <docPath> action=<save|restore> expanded=<N> selected=<N>
    //     result=ok|fail[ error=<токен>]` печатается НАСТОЯЩИМ `NbtProbeLog.State` и
    //     разбирается НАСТОЯЩИМ `StateRx` (секции 3-4);
    //   • прежние форматы (S6…S13) не изменились и `StateRx` не ловят (секция 5).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s14work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 8).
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

        // ---- эталоны исходников ПОСЛЕ правок фазы S20 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку) ----
        private const int MainActivityLines = 7238;
        private const long MainActivityBytes = 459346L;

        // NbtTreeStateLogic.cs — эталон ПОСЛЕ правки S14b (SectionSep = '\u001E', урок
        // платформенного XML-writer'а SharedPreferences в комментариях канона). В S15/S16/S17 НЕ менялся.
        private const int StateLines = 175;
        private const long StateBytes = 12440L;
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;

        // strings.xml в фазе S14 НЕ менялся; S15 `act_undo` (66), S16 `act_json` (67), S18 — 2 переключателя hex-диалога (69), S20 `act_refresh` (70).
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // NbtEditScript.cs — ЗАМОРОЖЕН (вид `state:` не вводился): эталон s13probe.
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В КОДЕ, комментарии сняты; числа
        //      ИЗМЕРЕНЫ после правок фазы S14) ----
        private const int MainOnPause = 4;              // override + base.OnPause + два идентификатора SaveTreeStateOnPause
        private const int MainSaveCore = 3;             // определение + два вызова (OnPause и смена документа)
        private const int MainRestoreCore = 2;          // определение + вызов из OpenDocument
        private const int MainPrefsName = 1;            // строковая константа 'nbte_tree_state'
        private const int MainSaveOnPause = 2;          // определение + вызов из OnPause
        private const int MainSaveChange = 2;           // определение + вызов из рабочего потока OpenDocument
        private const int MainPersist = 3;              // определение + два вызова (UI-продолжение и рабочий поток)
        private const int MainCollect = 3;              // определение + два рекурсивных вызова
        private const int MainTreePrefs = 3;            // определение + две читки (Persist/Restore)
        private const int MainRestoredField = 4;        // объявление + запись в Restore + проверка и сброс в FinishOpen
        private const int MainPrefsNameConst = 2;       // объявление константы + читка в TreeStatePrefs
        private const int MainLayerRefs = 5;            // Serialize + TryDeserialize + CorruptError + два IoError
        private const int MainStateLiteral = 0;         // литерал формата в MainActivity запрещён

        // число .cs в каталоге Android-проекта (NbtTreeStateLogic.cs S14 + NbtUndoLogic.cs S15
        // + NbtJsonLogic.cs S16)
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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s13probe).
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
        //  СЕКЦИЯ 1. канон сериализации: round-trip и битые записи
        // ============================================================

        private static List<string> ListOf (params string[] items)
        {
            return new List<string> (items);
        }

        private static void CanonChecks ()
        {
            Console.WriteLine ("--- 1. канон сериализации: round-trip Serialize/TryDeserialize + битые записи ---");

            // ---- (А) константы раздела ----
            // УРОК СМОУКА S14b: SectionSep — '\u001E' (RECORD SEPARATOR), а НЕ '\n': значение
            // с переводом строки ломается платформенным XML-writer'ом SharedPreferences.
            EqI ((int) NbtTreeStateLogic.SectionSep, 0x1E, "SectionSep = '\\u001E' (ASCII RECORD SEPARATOR; урок S14b)");
            EqI ((int) NbtTreeStateLogic.ItemSep, 0x1F, "ItemSep = '\\u001F' (ASCII unit separator)");
            EqS (NbtTreeStateLogic.CorruptError, "corrupt", "CorruptError = `corrupt`");
            EqS (NbtTreeStateLogic.IoError, "io", "IoError = `io`");

            // ---- (Б) канонический пример спеки (пункт 3 чек-листа отчёта) ----
            List<string> exp1 = ListOf ("/level.dat/Data");
            List<string> sel1 = ListOf ("/level.dat/Data/Player/Pos");
            string data1 = NbtTreeStateLogic.Serialize (exp1, sel1, "/level.dat/Data/Player/Pos");

            EqS (data1, "/level.dat/Data\u001E/level.dat/Data/Player/Pos\u001E/level.dat/Data/Player/Pos",
                 "Serialize (один раскрытый + один выбранный + primary): дословный канон S14b");

            List<string> expOut, selOut;
            string primaryOut;

            EqB (NbtTreeStateLogic.TryDeserialize (data1, out expOut, out selOut, out primaryOut), true,
                 "round-trip (Б): запись разбирается");
            EqI (expOut.Count, 1, "round-trip (Б): один раскрытый путь");
            EqS (expOut[0], "/level.dat/Data", "round-trip (Б): путь раскрытия");
            EqI (selOut.Count, 1, "round-trip (Б): один путь выбора");
            EqS (selOut[0], "/level.dat/Data/Player/Pos", "round-trip (Б): путь выбора");
            EqS (primaryOut, "/level.dat/Data/Player/Pos", "round-trip (Б): primary");

            // ---- (В) множественные пути: разделитель ItemSep внутри секций ----
            List<string> exp2 = ListOf ("/a", "/b", "/c");
            List<string> sel2 = ListOf ("/x", "/y");
            string data2 = NbtTreeStateLogic.Serialize (exp2, sel2, "/y");

            EqS (data2, "/a\u001F/b\u001F/c\u001E/x\u001F/y\u001E/y", "Serialize (множественные пути): канон с ItemSep");
            EqB (NbtTreeStateLogic.TryDeserialize (data2, out expOut, out selOut, out primaryOut), true,
                 "round-trip (В): запись разбирается");
            EqI (expOut.Count, 3, "round-trip (В): три пути раскрытия в порядке записи");
            EqS (expOut[2], "/c", "round-trip (В): порядок раскрытых сохранён");
            EqI (selOut.Count, 2, "round-trip (В): два пути выбора");
            EqS (selOut[1], "/y", "round-trip (В): порядок набора сохранён");
            EqS (primaryOut, "/y", "round-trip (В): primary");

            // ---- (Г) пути с пробелами и юникодом ----
            List<string> exp3 = ListOf ("/sdcard/My Docs/level.dat", "/путь/Данные", "/Тег 测试");
            string data3 = NbtTreeStateLogic.Serialize (exp3, ListOf ("/путь/Данные"), "/путь/Данные");

            EqB (NbtTreeStateLogic.TryDeserialize (data3, out expOut, out selOut, out primaryOut), true,
                 "round-trip (Г): пути с пробелами/юникодом разбираются");
            EqS (expOut[0], "/sdcard/My Docs/level.dat", "round-trip (Г): пробел пережил round-trip");
            EqS (expOut[1], "/путь/Данные", "round-trip (Г): кириллица пережила round-trip");
            EqS (expOut[2], "/Тег 测试", "round-trip (Г): CJK пережил round-trip");
            EqS (primaryOut, "/путь/Данные", "round-trip (Г): primary с юникодом");

            // ---- (Д) пустые списки → пустые секции ----
            string empty = NbtTreeStateLogic.Serialize (new List<string> (), new List<string> (), null);

            EqS (empty, "\u001E\u001E", "Serialize (все списки пустые): канон — две пустые секции");
            EqB (NbtTreeStateLogic.TryDeserialize (empty, out expOut, out selOut, out primaryOut), true,
                 "round-trip (Д): пустая запись разбирается");
            EqI (expOut.Count, 0, "round-trip (Д): раскрытых нет");
            EqI (selOut.Count, 0, "round-trip (Д): выбора нет");
            EqS (primaryOut, null, "round-trip (Д): primary = null");

            string halfEmpty = NbtTreeStateLogic.Serialize (new List<string> (), ListOf ("/only"), "/only");

            EqS (halfEmpty, "\u001E/only\u001E/only", "Serialize (раскрытых нет, выбор есть): первая секция пуста");
            EqB (NbtTreeStateLogic.TryDeserialize (halfEmpty, out expOut, out selOut, out primaryOut), true,
                 "round-trip (Д'): полупустая запись разбирается");
            EqI (expOut.Count, 0, "round-trip (Д'): раскрытых нет");
            EqI (selOut.Count, 1, "round-trip (Д'): путь выбора есть");

            // null-аргументы трактуются как пустые
            EqS (NbtTreeStateLogic.Serialize (null, null, null), "\u001E\u001E", "Serialize (null-списки): канон пустой записи");

            // ---- (Е) primary без выбора (набор пуст, primary не задан) ----
            string noPrimary = NbtTreeStateLogic.Serialize (ListOf ("/a"), ListOf ("/b"), null);

            EqS (noPrimary, "/a\u001E/b\u001E", "Serialize (primary пуст): третья секция пуста");
            EqB (NbtTreeStateLogic.TryDeserialize (noPrimary, out expOut, out selOut, out primaryOut), true,
                 "round-trip (Е): запись с пустым primary разбирается");
            EqS (primaryOut, null, "round-trip (Е): primary = null");

            // ---- (Е') УРОК СМОУКА S14a: round-trip ЕДИНООБРАЗЕН для любой комбинации пустых
            // секций. Region-случай (раскрытие есть, выбор и primary пусты) — законная запись,
            // запись с пустой selected-секцией ОБЯЗАНА проходить TryDeserialize (битыми остаются
            // лишь 2/4 секции, пустые токены ВНУТРИ секции и primary вне selection) ----
            string dataR = NbtTreeStateLogic.Serialize (ListOf ("/r.0.0.mca/0.3"), new List<string> (), null);

            EqS (dataR, "/r.0.0.mca/0.3\u001E\u001E",
                 "Serialize (region: expanded непустая, selected и primary пустые): канон с ДВУМЯ пустыми секциями");
            EqB (NbtTreeStateLogic.TryDeserialize (dataR, out expOut, out selOut, out primaryOut), true,
                 "round-trip (Е'): region-случай — запись с пустой selected-секцией ПРОХОДИТ (не битая)");
            EqI (expOut.Count, 1, "round-trip (Е'): путь раскрытия восстановлен");
            EqS (expOut[0], "/r.0.0.mca/0.3", "round-trip (Е'): путь раскрытия дословен");
            EqI (selOut.Count, 0, "round-trip (Е'): выбор пуст");
            EqS (primaryOut, null, "round-trip (Е'): primary = null");

            // матрица всех комбинаций пустых/непустых секций: round-trip обязан быть единообразным
            string[][] expVariants = new string[][] { new string[0], new string[] { "/a" } };
            string[][] selVariants = new string[][] { new string[0], new string[] { "/b" }, new string[] { "/b", "/c" } };
            int matrix = 0;
            int matrixBad = 0;

            for (int ei = 0; ei < expVariants.Length; ei++) {
                for (int si = 0; si < selVariants.Length; si++) {
                    for (int pi = 0; pi < 2; pi++) {
                        string prim = (pi == 1 && selVariants[si].Length > 0) ? selVariants[si][0] : null;
                        string s = NbtTreeStateLogic.Serialize (ListOf (expVariants[ei]), ListOf (selVariants[si]), prim);
                        List<string> eO;
                        List<string> sO;
                        string pO;

                        matrix++;
                        bool ok = NbtTreeStateLogic.TryDeserialize (s, out eO, out sO, out pO);
                        bool same = ok && eO.Count == expVariants[ei].Length
                                    && sO.Count == selVariants[si].Length && pO == prim;

                        if (!same) {
                            matrixBad++;
                            Console.WriteLine ("NOTE   матрица (Е'): комбинация #" + Num (matrix) + " не прошла round-trip: " + Show (s));
                        }
                    }
                }
            }

            EqI (matrix, 12, "матрица (Е'): перебраны все 12 комбинаций (2 expanded × 3 selected × 2 primary)");
            EqI (matrixBad, 0, "матрица (Е'): все комбинации пустых/непустых секций проходят round-trip дословно");

            // ---- (Ж) ПОВРЕЖДЁННЫЕ записи → отказ ----
            List<string> d1, d2;
            string p1;

            EqB (NbtTreeStateLogic.TryDeserialize (null, out d1, out d2, out p1), false, "null-запись → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("", out d1, out d2, out p1), false, "пустая строка → отказ (одна секция)");
            EqB (NbtTreeStateLogic.TryDeserialize ("a\u001Eb", out d1, out d2, out p1), false, "две секции → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("a\u001Eb\u001Ec\u001Ed", out d1, out d2, out p1), false, "четыре секции → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("/a\u001F\u001Fb\u001E\u001Ec", out d1, out d2, out p1), false,
                 "пустой токен между ItemSep → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("/a\u001F\u001E\u001Ec", out d1, out d2, out p1), false,
                 "хвостовой ItemSep (пустой токен) → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("\u001F/a\u001E\u001Ec", out d1, out d2, out p1), false,
                 "ведущий ItemSep (пустой токен) → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("/a\u001E/b\u001E/c", out d1, out d2, out p1), false,
                 "primary вне selection → отказ");
            EqB (NbtTreeStateLogic.TryDeserialize ("/a\u001E/b\u001E", out d1, out d2, out p1), true,
                 "primary пуст при непустом selection → успех");
            EqS (p1, null, "primary пуст → null в выходе");

            // УРОК СМОУКА S14b: запись СТАРОГО канона (секции через '\n') теперь тоже отказ —
            // по '\u001E' она одна секция; платформенный XML-writer и ломал такие значения
            EqB (NbtTreeStateLogic.TryDeserialize ("a\nb", out d1, out d2, out p1), false,
                 "запись старого канона ('\\n'-секции) → отказ (одна секция по '\\u001E')");

            // отказ не оставляет полу-состояния: выходы остаются null
            EqB (NbtTreeStateLogic.TryDeserialize ("a\u001Eb", out d1, out d2, out p1), false, "отказ повторный (детерминизм)");
            Check (d1 == null && d2 == null && p1 == null, "при отказе выходы TryDeserialize = null");

            // ---- (З) идемпотентность: Serialize(TryDeserialize(Serialize(x))) == x ----
            List<string> expZ = ListOf ("/level.dat/Data", "/level.dat/Data/Player", "/level.dat/Data/Player/Pos");
            List<string> selZ = ListOf ("/level.dat/Data/Player/Pos", "/level.dat/Data/Difficulty");
            string dataZ = NbtTreeStateLogic.Serialize (expZ, selZ, "/level.dat/Data/Player/Pos");

            EqB (NbtTreeStateLogic.TryDeserialize (dataZ, out expOut, out selOut, out primaryOut), true,
                 "round-trip (З): запись разбирается");
            EqS (NbtTreeStateLogic.Serialize (expOut, selOut, primaryOut), dataZ,
                 "round-trip (З): повторная сериализация побайтово равна исходной");

            // ---- (И) УРОК СМОУКА S14b — защита от регресса канона: НИ ОДНА законная запись
            // не содержит '\n'. Платформенный XML-writer SharedPreferences ломает значения,
            // СОДЕРЖАЩИЕ переводы строки (`&#10;` + отступы closing-тега внутри текстового узла
            // при чтении — DIAG-замер: записано 12 символов, прочитано 16, четыре хвостовых
            // пробела перед `</string>`), поэтому канон делит секции '\u001E' (RECORD
            // SEPARATOR), который writer не экранирует. Возврат к '\n' сломал бы round-trip
            // на устройстве при непустом выбранных данных, кончающихся переводом строки.
            string[] canonRecords = new string[] { data1, data2, data3, empty, halfEmpty, noPrimary, dataR, dataZ };
            int withNewline = 0;

            foreach (string record in canonRecords) {
                if (record.IndexOf ('\n') >= 0)
                    withNewline++;
            }

            EqI (withNewline, 0, "канон S14b: ни одна законная запись не содержит '\\n' (защита от регресса XML-writer quirk)");

            // и обратная защита: запись не должна содержать '\r' либо '\u001E' внутри путей —
            // инвариант NodePath замерен секцией 2 на фикстурах; здесь — дословный контроль
            // канонических записей на '\r'
            int withCarriage = 0;

            foreach (string record in canonRecords) {
                if (record.IndexOf ('\r') >= 0)
                    withCarriage++;
            }

            EqI (withCarriage, 0, "канон S14b: ни одна законная запись не содержит '\\r'");
        }

        // ============================================================
        //  СЕКЦИЯ 2. канон разделителей на НАСТОЯЩИХ путях фикстур
        // ============================================================

        // Полный обход с раскрытием: собирает `NodePath` всех узлов (ленивое чтение может упасть
        // на битом поддереве — такой узел пропускается, как и в продукции).
        private static void CollectAllPaths (DataNode node, List<string> into)
        {
            if (node == null)
                return;

            if (!string.IsNullOrEmpty (node.NodePath))
                into.Add (node.NodePath);

            try {
                node.Expand ();
            } catch (Exception) {
                return;
            }

            foreach (DataNode child in node.Nodes)
                CollectAllPaths (child, into);
        }

        private static void SeparatorCanonChecks ()
        {
            Console.WriteLine ("--- 2. канон разделителей: в NodePath фикстур нет '\\n', '\\r', '\\u001E' и '\\u001F' (полный обход) ---");

            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "state-level"));
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom)");

            if (doc != null) {
                List<string> paths = new List<string> ();
                CollectAllPaths (doc, paths);

                int withSep = 0;
                int emptyPath = 0;

                foreach (string path in paths) {
                    if (path.IndexOf ('\n') >= 0 || path.IndexOf ('\r') >= 0 ||
                        path.IndexOf ('\u001E') >= 0 || path.IndexOf ('\u001F') >= 0)
                        withSep++;

                    if (string.IsNullOrEmpty (path))
                        emptyPath++;
                }

                Check (paths.Count > 30, "level.dat: полный обход собрал > 30 путей (факт=" + Num (paths.Count) + ")");
                EqI (withSep, 0, "level.dat: в NodePath НЕТ '\\n'/'\\r'/'\\u001E'/'\\u001F' (канон SectionSep/ItemSep безопасен)");
                EqI (emptyPath, 0, "level.dat: пустых NodePath нет (модель пустые имена заменяет на `*`)");
            }

            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (TempCopy (RegionRel, "state-region"));
            Check (reg != null, "копия r.0.0.mca открыта (RegionFileDataNode.TryCreateFrom)");

            if (reg != null) {
                List<string> paths = new List<string> ();
                CollectAllPaths (reg, paths);

                int withSep = 0;

                foreach (string path in paths) {
                    if (path.IndexOf ('\n') >= 0 || path.IndexOf ('\r') >= 0 ||
                        path.IndexOf ('\u001E') >= 0 || path.IndexOf ('\u001F') >= 0)
                        withSep++;
                }

                Check (paths.Count > 300, "r.0.0.mca: полный обход (35 чанков) собрал > 300 путей (факт=" + Num (paths.Count) + ")");
                EqI (withSep, 0, "r.0.0.mca: в NodePath НЕТ '\\n'/'\\r'/'\\u001E'/'\\u001F' (имена чанков — через точку)");
            }
        }

        // ============================================================
        //  СЕКЦИЯ 3. строгость StateRx
        // ============================================================

        private static void StateRxStrictChecks ()
        {
            Console.WriteLine ("--- 3. строгость StateRx (чужой алфавит action=/result=, пустые пути, лишние поля, префиксы) ---");

            // ---- законные строки (в том числе те, что печатает собственный печататель) ----
            string ok1 = "NBTE-STATE /level.dat action=save expanded=3 selected=1 result=ok";
            RxOk (ok1, NbtProbeLog.StateRx, "save-строка: законна");
            EqS (Group (ok1, NbtProbeLog.StateRx, 1), "/level.dat", "группа 1 = путь документа");
            EqS (Group (ok1, NbtProbeLog.StateRx, 2), "save", "группа 2 = action");
            EqS (Group (ok1, NbtProbeLog.StateRx, 3), "3", "группа 3 = expanded");
            EqS (Group (ok1, NbtProbeLog.StateRx, 4), "1", "группа 4 = selected");
            EqS (Group (ok1, NbtProbeLog.StateRx, 5), "ok", "группа 5 = result");

            RxOk ("NBTE-STATE /sdcard/My_Docs/level.dat action=restore expanded=0 selected=0 result=ok",
                  NbtProbeLog.StateRx, "restore-строка с санитизированным путём: законна");
            RxOk ("NBTE-STATE /x action=save expanded=12 selected=7 result=fail error=io",
                  NbtProbeLog.StateRx, "отказ записи (error=io): законен");
            RxOk ("NBTE-STATE /x action=restore expanded=0 selected=0 result=fail error=corrupt",
                  NbtProbeLog.StateRx, "повреждённая запись (error=corrupt): законна");
            RxOk ("NBTE-STATE a¶b action=save expanded=0 selected=0 result=ok",
                  NbtProbeLog.StateRx, "санитизированный перевод строки (`¶` — не пробел): законен");
            RxOk ("NBTE-STATE - action=save expanded=0 selected=0 result=ok",
                  NbtProbeLog.StateRx, "fallback `-` для пути документа: законен");
            RxNo ("NBTE-STATE - action=- expanded=0 selected=0 result=ok", NbtProbeLog.StateRx,
                  "fallback `-` для action отвергнут строгим алфавитом (в продукции action всегда save/restore)");

            // ---- чужой алфавит action= ----
            RxNo ("NBTE-STATE /x action=load expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "чужой токен action=`load` отвергнут");
            RxNo ("NBTE-STATE /x action=SAVE expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "верхний регистр action отвергнут");
            RxNo ("NBTE-STATE /x action=save,restore expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "два токена action отвергнуты");
            RxNo ("NBTE-STATE /x action= expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "пустой action отвергнут");

            // ---- чужой алфавит result= ----
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=error", NbtProbeLog.StateRx,
                  "чужой токен result=`error` (алфавит S9) отвергнут");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=cancel", NbtProbeLog.StateRx,
                  "чужой токен result=`cancel` (алфавит S11a) отвергнут");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=OK", NbtProbeLog.StateRx,
                  "верхний регистр result отвергнут");

            // ---- токены error= ----
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=fail error=IO", NbtProbeLog.StateRx,
                  "верхний регистр error-токена отвергнут");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=fail error=corrupt2", NbtProbeLog.StateRx,
                  "ошибка в error-токене (`corrupt2`) отвергнута");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=fail error=", NbtProbeLog.StateRx,
                  "пустой error-токен отвергнут");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=fail error=not io", NbtProbeLog.StateRx,
                  "пробел внутри error-токена отвергнут");

            // ---- числа ----
            RxNo ("NBTE-STATE /x action=save expanded=-1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "отрицательный expanded отвергнут");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=ok extra=1", NbtProbeLog.StateRx,
                  "лишнее поле отвергнуто");
            RxNo ("NBTE-STATE /x action=save expanded=1 selected=1 result=ok tail", NbtProbeLog.StateRx,
                  "хвост без `=` отвергнут");

            // ---- похожие префиксы и пустой путь ----
            RxNo ("NBTE-STATES /x action=save expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "похожий префикс `NBTE-STATES` отвергнут");
            RxNo ("NBTE-STATE-X /x action=save expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "префикс `NBTE-STATE-X` отвергнут");
            RxNo ("XXNBTE-STATE /x action=save expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "префикс с мусором слева отвергнут");
            RxNo ("NBTE-STATE  action=save expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "пустой путь (два пробела) отвергнут");
            RxNo ("NBTE-STATE /x expanded=1 selected=1 result=ok", NbtProbeLog.StateRx,
                  "строка без поля `action=` отвергнута");
            RxNo ("NBTE-STATE /x action=save selected=1 result=ok", NbtProbeLog.StateRx,
                  "строка без поля `expanded=` отвергнута");
            RxNo ("NBTE-STATE /x action=save expanded=1 result=ok", NbtProbeLog.StateRx,
                  "строка без поля `selected=` отвергнута");

            // ---- чужие строки форматов StateRx не ловит ----
            RxNo ("NBTE-MENU /x items=expand", NbtProbeLog.StateRx, "NBTE-MENU не матчится StateRx");
            RxNo ("NBTE-CLEAR /x old=3 new=0 result=ok", NbtProbeLog.StateRx, "NBTE-CLEAR не матчится StateRx");
            RxNo ("NBTE-MOVE /x dir=up old=1 new=0 result=ok", NbtProbeLog.StateRx, "NBTE-MOVE не матчится StateRx");
            RxNo ("NBTE-CONFIRM /x action=openfile modified=false result=ok", NbtProbeLog.StateRx,
                  "NBTE-CONFIRM не матчится StateRx");
            RxNo ("NBTE-FAIL menu error=no menu items", NbtProbeLog.StateRx, "NBTE-FAIL не матчится StateRx");
        }

        // ============================================================
        //  СЕКЦИЯ 4. формат NBTE-STATE эталонным печатателем + санитайз
        // ============================================================

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 4. формат NBTE-STATE ЭТАЛОННЫМ печатателем (LogStub) + санитайз ---");

            // ---- ровно одна строка на действие, группы регэкспа, tag ----
            List<string> lines = LoggedAll (delegate {
                NbtProbeLog.State ("/level.dat", "save", 3, 1, true, null);
            });

            EqI (lines.Count, 1, "печататель даёт РОВНО ОДНУ строку на сохранение");
            string line = lines[0];
            RxOk (line, NbtProbeLog.StateRx, "строка сохранения матчится StateRx");
            EqS (Group (line, NbtProbeLog.StateRx, 1), "/level.dat", "группа 1 = путь документа");
            EqS (Group (line, NbtProbeLog.StateRx, 2), "save", "группа 2 = action=save");
            EqS (Group (line, NbtProbeLog.StateRx, 3), "3", "группа 3 = expanded");
            EqS (Group (line, NbtProbeLog.StateRx, 4), "1", "группа 4 = selected");
            EqS (Group (line, NbtProbeLog.StateRx, 5), "ok", "группа 5 = result=ok");
            EqS (Log.LastTag (), NbtProbeLog.Tag, "tag logcat = NBTExplorer");

            // restore-строка
            string restoreLine = LoggedEmit (delegate {
                NbtProbeLog.State ("/level.dat", "restore", 2, 1, true, null);
            });
            RxOk (restoreLine, NbtProbeLog.StateRx, "строка восстановления матчится StateRx");
            EqS (Group (restoreLine, NbtProbeLog.StateRx, 2), "restore", "группа 2 = action=restore");

            // ---- отказные строки (ровно одна, error-токен в каноне слоя) ----
            string failLine = LoggedEmit (delegate {
                NbtProbeLog.State ("/level.dat", "restore", 0, 0, false, NbtTreeStateLogic.CorruptError);
            });
            RxOk (failLine, NbtProbeLog.StateRx, "отказная строка матчится StateRx");
            EqS (Group (failLine, NbtProbeLog.StateRx, 5), "fail", "группа 5 = result=fail");
            EqS (Group (failLine, NbtProbeLog.StateRx, 6), "corrupt", "группа 6 = error=corrupt (канон слоя)");

            string ioLine = LoggedEmit (delegate {
                NbtProbeLog.State ("/level.dat", "save", 0, 0, false, NbtTreeStateLogic.IoError);
            });
            RxOk (ioLine, NbtProbeLog.StateRx, "io-отказ матчится StateRx");
            EqS (Group (ioLine, NbtProbeLog.StateRx, 6), "io", "группа 6 = error=io (канон слоя)");

            // ---- санитайз: пробел → `_`, перевод строки → `¶`, пусто/null → `-` ----
            string san1 = LoggedEmit (delegate { NbtProbeLog.State ("/sdcard/My Docs/level.dat", "save", 1, 0, true, null); });
            EqS (san1, "NBTE-STATE /sdcard/My_Docs/level.dat action=save expanded=1 selected=0 result=ok",
                 "путь: пробел → `_`");
            RxOk (san1, NbtProbeLog.StateRx, "санитизированный путь матчится StateRx");

            string san2 = LoggedEmit (delegate { NbtProbeLog.State ("a\nb", "restore", 0, 0, true, null); });
            EqS (san2, "NBTE-STATE a¶b action=restore expanded=0 selected=0 result=ok",
                 "путь: перевод строки → `¶`");

            string san3 = LoggedEmit (delegate { NbtProbeLog.State (null, null, 0, 0, true, null); });
            EqS (san3, "NBTE-STATE - action=- expanded=0 selected=0 result=ok", "null-путь и null-action → `-`");

            string san4 = LoggedEmit (delegate { NbtProbeLog.State ("", "", 0, 0, false, null); });
            EqS (san4, "NBTE-STATE - action=- expanded=0 selected=0 result=fail", "пустые путь и action → `-`, fail без error");
        }

        // ============================================================
        //  СЕКЦИЯ 5. неизменность прежних форматов и whitelist `nbte-act`
        // ============================================================

        private static void PriorFormatsChecks ()
        {
            Console.WriteLine ("--- 5. прежние форматы (NBTE-CLEAR/NBTE-MOVE/NBTE-MENU эталонными печатателями) + whitelist без вида `state:` ---");

            // ---- NBTE-CLEAR по-прежнему печатается и разбирается своим регэкспом ----
            string clearLine = LoggedEmit (delegate {
                NbtProbeLog.Clear ("/level.dat/Data/Player/Pos", 3, 0, true, null);
            });
            RxOk (clearLine, NbtProbeLog.ClearRx, "NBTE-CLEAR матчится ClearRx");
            RxNo (clearLine, NbtProbeLog.StateRx, "NBTE-CLEAR не матчится StateRx");

            // ---- NBTE-MOVE по-прежнему печатается и разбирается своим регэкспом ----
            string moveLine = LoggedEmit (delegate {
                NbtProbeLog.Move ("/level.dat/Data/Player/Pos/1", "up", 1, 0, true, null);
            });
            RxOk (moveLine, NbtProbeLog.MoveRx, "NBTE-MOVE матчится MoveRx");
            RxNo (moveLine, NbtProbeLog.StateRx, "NBTE-MOVE не матчится StateRx");

            // ---- NBTE-MENU по-прежнему печатается и разбирается своим регэкспом ----
            string menuLine = LoggedEmit (delegate {
                NbtProbeLog.Menu ("/level.dat/Data", "expand");
            });
            RxOk (menuLine, NbtProbeLog.MenuRx, "NBTE-MENU матчится MenuRx");
            RxNo (menuLine, NbtProbeLog.StateRx, "NBTE-MENU не матчится StateRx");

            // ---- NBTE-CONFIRM не изменён (формат S11a) ----
            string confirmLine = LoggedEmit (delegate {
                NbtProbeLog.Confirm ("/level.dat", "openfile", false, true);
            });
            RxOk (confirmLine, NbtProbeLog.ConfirmRx, "NBTE-CONFIRM матчится ConfirmRx");
            RxNo (confirmLine, NbtProbeLog.StateRx, "NBTE-CONFIRM не матчится StateRx");

            // ---- whitelist `nbte-act`: вида `state:` НЕТ (сохранение — не скриптовый вид) ----
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            EqI (CountOccurrences (scriptCode, "\"state\""), 0,
                 "в коде NbtEditScript.cs нет вида `state` (whitelist не расширялся)");
            EqI (NbtEditScript.KnownKinds.Length, 18, "KnownKinds = 18 (эталон s8probe, не менялся)");
            EqI (NbtEditScript.AllKinds.Length, 30, "AllKinds = 30 (вид `state:` НЕ добавлен)");
            Check (!NbtEditScript.IsKnownKind ("state"), "IsKnownKind (\"state\") = false");
            Check (NbtEditScript.IsKnownKind ("clearlist"), "прежний вид `clearlist` (S12b) на месте");
        }

        // ============================================================
        //  СЕКЦИЯ 6. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 6. дисциплина исходников: литерал NBTE-STATE только в NbtProbeLog.cs, чистота NbtTreeStateLogic.cs, проводка S14 в MainActivity.cs и strings.xml ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            EqI (projectCs.Length, ProjectCsFiles,
                 "в каталоге проекта ровно " + Num (ProjectCsFiles) + " исходников (добавлен NbtTreeStateLogic.cs)");

            string stateText = ReadSource (@"NBTExplorer.Android\NbtTreeStateLogic.cs");
            string stateCode = StripComments (stateText ?? "");
            string logText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs");
            string logCode = StripComments (logText ?? "");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");
            string moveCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtMoveLogic.cs") ?? "");
            string batchCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtBatchLogic.cs") ?? "");
            string confirmCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtConfirmLogic.cs") ?? "");
            string menuCode = StripComments (ReadSource (@"NBTExplorer.Android\NbtTreeMenuLogic.cs") ?? "");
            string hostCode = StripComments (ReadSource (@"NBTExplorer.Android\AndroidFormHost.cs") ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (stateText != null, "файл NBTExplorer.Android\\NbtTreeStateLogic.cs существует (новый слой фазы S14)");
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

                if (body.Contains ("NBTE-STATE")) {
                    filesWithLiteral++;
                    foundIn += name + " ";
                }
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            EqI (filesWithLiteral, 0, "литерала `NBTE-STATE` нет ни в одном другом исходнике проекта (чужие файлы: " + Show (foundIn) + ")");
            Check (logCode.Contains ("NBTE-STATE"), "печататель NBTE-STATE находится в NbtProbeLog.cs");
            EqI (CountOccurrences (logCode, "NBTE-STATE"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал `NBTE-STATE` ровно дважды: константа StatePattern + печататель");
            EqI (CountOccurrences (logCode, "NBTE-STATE \" +"), 1,
                 "печатющий литерал формата РОВНО ОДИН (строка не дублируется)");
            EqI (CountOccurrences (stateCode, "NBTE-STATE"), 0, "в коде NbtTreeStateLogic.cs литерала формата нет");
            EqI (CountOccurrences (scriptCode, "NBTE-STATE"), 0, "в коде NbtEditScript.cs литерала формата нет");
            EqI (CountOccurrences (mainCode, "NBTE-STATE"), MainStateLiteral, "в коде MainActivity.cs литерала формата нет");
            EqI (CountOccurrences (moveCode, "NBTE-STATE"), 0, "в коде NbtMoveLogic.cs литерала формата нет");
            EqI (CountOccurrences (batchCode, "NBTE-STATE"), 0, "в коде NbtBatchLogic.cs литерала формата нет");
            EqI (CountOccurrences (confirmCode ?? "", "NBTE-STATE"), 0, "в коде NbtConfirmLogic.cs литерала формата нет");
            EqI (CountOccurrences (menuCode, "NBTE-STATE"), 0, "в коде NbtTreeMenuLogic.cs литерала формата нет");
            EqI (CountOccurrences (hostCode, "NBTE-STATE"), 0, "в коде AndroidFormHost.cs литерала формата нет");

            // прежние литералы не размножены и не удалены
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
            Check (!stateCode.Contains ("Android."), "в КОДЕ NbtTreeStateLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)");
            Check (!stateCode.Contains ("Java."), "в КОДЕ NbtTreeStateLogic.cs нет `Java.`");
            Check (!stateCode.Contains ("System.Drawing"), "в КОДЕ NbtTreeStateLogic.cs нет `System.Drawing`");
            Check (!stateCode.Contains ("Log."), "в КОДЕ NbtTreeStateLogic.cs нет обращений к логгеру (печати нет вовсе)");
            Check (!stateCode.Contains ("Console."), "в КОДЕ NbtTreeStateLogic.cs нет прямой печати");
            Check (!stateCode.Contains ("System.IO"), "в КОДЕ NbtTreeStateLogic.cs нет файлового доступа (IO — только MainActivity)");
            Check (!stateCode.Contains ("NBTE-"), "в КОДЕ NbtTreeStateLogic.cs нет литералов logcat-форматов");
            Check (!stateCode.Contains ("AndroidX"), "в КОДЕ NbtTreeStateLogic.cs нет AndroidX");
            Check (!stateCode.Contains ("SharedPreferences"), "в КОДЕ NbtTreeStateLogic.cs нет SharedPreferences (prefs — дело MainActivity)");
            EqI (CountOccurrences (stateCode, "using "), 2, "у слоя ровно два using: System.Collections.Generic и System.Text");
            Check (stateCode.Contains ("using System.Collections.Generic;"), "слой использует только BCL");
            Check (!stateCode.Contains ("using NBTExplorer.Model;"), "слою модель НЕ нужна: канон — строки путей, а не узлы");

            Check (stateCode.Contains ("public const char SectionSep"), "константа `SectionSep` объявлена в слое");
            Check (stateCode.Contains ("public const char ItemSep"), "константа `ItemSep` объявлена в слое");
            Check (stateCode.Contains ("CorruptError = \"corrupt\""), "константа отказа `corrupt` объявлена в слое");
            Check (stateCode.Contains ("IoError = \"io\""), "константа отказа `io` объявлена в слое");
            Check (stateCode.Contains ("public static string Serialize (IList<string> expanded, IList<string> selected, string primary)"),
                   "подпись `Serialize (IList<string>, IList<string>, string)` — как в ТЗ спеки");
            Check (stateCode.Contains ("public static bool TryDeserialize (string data, out List<string> expanded, out List<string> selected, out string primary)"),
                   "подпись `TryDeserialize (string, out List<string>, out List<string>, out string)` — как в ТЗ спеки");

            // ---- (3) комментарии слоя: русские, с фиксацией девиаций ----
            Check (stateText != null && stateText.Contains ("S14"), "в комментариях слоя есть ссылка на фазу S14");
            Check (stateText != null && stateText.Contains ("прокрутки НЕ сохраняется"),
                   "в комментариях зафиксирована девиация: прокрутка не сохраняется");
            Check (stateText != null && stateText.Contains ("nbte_tree_state"),
                   "в комментариях зафиксировано имя prefs-файла `nbte_tree_state`");
            Check (stateText != null && Regex.IsMatch (stateText, @"[а-яА-Я]"), "комментарии слоя — на русском");

            int commentAll = 0;
            int commentCyrillic = 0;

            foreach (string line in LinesOf (stateText ?? "")) {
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

            // ---- (4) эталонные размеры изменённых файлов ПОСЛЕ правок S14 ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtTreeStateLogic.cs")), StateBytes,
                 "NbtTreeStateLogic.cs побайтовый размер " + Num (StateBytes) + " B (эталон после S14a)");
            EqI (LinesOf (stateText ?? "").Length, StateLines + 1, "NbtTreeStateLogic.cs: строк " + Num (StateLines) + " (эталон после S14a)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (эталон после добавления формата S14)");
            EqI (LinesOf (logText ?? "").Length, ProbeLogLines + 1,
                 "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (эталон после добавления формата S14)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (ЗАМОРОЖЕН: вид `state:` не вводился)");
            EqI (LinesOf (scriptText ?? "").Length, ScriptLines + 1,
                 "NbtEditScript.cs: строк " + Num (ScriptLines) + " (ЗАМОРОЖЕН)");
            Check ((stateText ?? "").Replace ("\r\n", "\n") == (stateText ?? ""), "NbtTreeStateLogic.cs — только LF");
            Check ((logText ?? "").Replace ("\r\n", "\n") == (logText ?? ""), "NbtProbeLog.cs — только LF");
            Check ((scriptText ?? "").Replace ("\r\n", "\n") == (scriptText ?? ""), "NbtEditScript.cs — только LF");

            // ---- (5) новый слой подключён к Android-проекту и пакетов нет ----
            Check (csproj.Contains ("ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная зависимость Android-проекта — ProjectReference на NBTModel");
            EqI (CountOccurrences (csproj, "PackageReference"), 0, "в Android-проекте нет PackageReference (офлайн-кэш, report.md §3)");
            Check (!csproj.Contains ("<Compile"), "Android-проект подключает .cs глобом SDK: новый файл входит в сборку без правки csproj");
            Check (File.Exists (RepoPath ("NBTExplorer.Android", "NbtTreeStateLogic.cs")),
                   "NbtTreeStateLogic.cs лежит в каталоге проекта (то есть входит в глоб SDK и в APK)");

            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s14probe\s14probe.csproj") ?? "");
            Check (probeCsproj.Contains ("NbtTreeStateLogic.cs"), "s14probe подключает NbtTreeStateLogic.cs (тот же исходник, что и APK)");
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s14probe подключает NbtProbeLog.cs (настоящий печататель)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s14probe подключает NbtEditScript.cs (FindByPath + whitelist)");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда нет PackageReference");

            // ---- (6) ПРОВОДКА S14 в MainActivity.cs ВЫПОЛНЕНА (активные проверки, числа ИЗ ЗАМЕРА) ----
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + Num (MainActivityLines) + " (эталон ПОСЛЕ проводки S20)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainActivityBytes) + " B (эталон ПОСЛЕ проводки S20)");
            Check ((mainText ?? "").Replace ("\r\n", "\n") == (mainText ?? ""), "MainActivity.cs — только LF");
            EqI (CountOccurrences (mainCode, "OnPause"), MainOnPause,
                 "OnPause: override + base.OnPause + два идентификатора SaveTreeStateOnPause");
            EqI (CountOccurrences (mainCode, "SaveTreeStateCore ("), MainSaveCore,
                 "SaveTreeStateCore: определение + два вызова (OnPause и смена документа)");
            EqI (CountOccurrences (mainCode, "RestoreTreeStateCore ("), MainRestoreCore,
                 "RestoreTreeStateCore: определение + вызов из рабочего потока OpenDocument");
            EqI (CountOccurrences (mainCode, "nbte_tree_state"), MainPrefsName,
                 "имя prefs-файла `nbte_tree_state` в коде MainActivity РОВНО один раз (константа)");
            EqI (CountOccurrences (mainCode, "SaveTreeStateOnPause ("), MainSaveOnPause,
                 "SaveTreeStateOnPause: определение + вызов из OnPause");
            EqI (CountOccurrences (mainCode, "SaveTreeStateForDocumentChange ("), MainSaveChange,
                 "SaveTreeStateForDocumentChange: определение + вызов из рабочего потока OpenDocument");
            EqI (CountOccurrences (mainCode, "PersistTreeState ("), MainPersist,
                 "PersistTreeState: определение + два вызова (UI-продолжение OnPause и рабочий поток)");
            EqI (CountOccurrences (mainCode, "CollectExpandedPaths ("), MainCollect,
                 "CollectExpandedPaths: определение + два рекурсивных вызова");
            EqI (CountOccurrences (mainCode, "TreeStatePrefs ("), MainTreePrefs,
                 "TreeStatePrefs: определение + две читки (PersistTreeState и RestoreTreeStateCore)");
            EqI (CountOccurrences (mainCode, "_treeStateRestored"), MainRestoredField,
                 "_treeStateRestored: объявление + запись в Restore + проверка и сброс в FinishOpen");
            EqI (CountOccurrences (mainCode, "TreeStatePrefsName"), MainPrefsNameConst,
                 "TreeStatePrefsName: объявление константы + читка в TreeStatePrefs");
            EqI (CountOccurrences (mainCode, "NbtTreeStateLogic"), MainLayerRefs,
                 "обращений к чистому слою NbtTreeStateLogic в коде активности (Serialize/TryDeserialize/CorruptError/два IoError)");
            Check (mainCode.Contains ("GetSharedPreferences (TreeStatePrefsName, FileCreationMode.Private)"),
                   "prefs открывается фреймворковым GetSharedPreferences (БЕЗ AndroidX)");
            Check (mainCode.Contains ("NbtTreeStateLogic.Serialize (expanded, selected, primary)"),
                   "снимок сериализуется каноном чистого слоя");
            Check (mainCode.Contains ("NbtTreeStateLogic.TryDeserialize (data, out expanded, out selected, out primary)"),
                   "запись разбирается каноном чистого слоя");
            Check (mainCode.Contains ("NbtEditScript.FindByPath (docNode, path, out findError)"),
                   "восстановление раскрытия — через общий FindByPath (он раскрывает предков)");
            Check (mainCode.Contains ("_selection.TrySetPrimary (primary)"),
                   "первичный узел восстанавливается явным TrySetPrimary");

            // ---- (7) strings.xml: НЕ менялся в фазе S14 (кнопок нет, подписи не нужны) ----
            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ проводки S20)");
            EqI (LinesOf (strings ?? "").Length, StringsLines + 1,
                 "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ проводки S20)");
            EqI (CountOccurrences (strings ?? "", "<string"), StringsRecords,
                 "в strings.xml ровно " + Num (StringsRecords) + " записей (S14 подписей не добавляла; рост — S15/S16/S18/S20)");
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

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s14work)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s14work")),
                   "временный каталог прогона лежит в .tmp\\s14work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s14work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s14probe: сохранение состояния дерева между запусками (чистый слой NbtTreeStateLogic + формат NBTE-STATE + проводка MainActivity)");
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

            CanonChecks ();
            SeparatorCanonChecks ();
            StateRxStrictChecks ();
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