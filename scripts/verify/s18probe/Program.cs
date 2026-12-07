using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer.Android;

namespace S18Probe
{
    // Headless-проверка фазы S18 (hex-диалог: переключение Text View / Hex View): канон
    // `NbtHexModel.RawToText`/`TextToRaw` (десктоп `EditHex.cs:389-482`), round-trip, паритет
    // десктопного канон-примера и ДИСЦИПЛИНА проводки в `AndroidFormHost.cs` / `strings.xml`.
    //
    // Канон десктопа (ИЗМЕРЕН на `NBTExplorer\Windows\EditHex.cs`): форма `HexEditor` =
    // TabControl с вкладками `Text View` (TabIndex 1) и `Hex View` (TabIndex 0). RawToText:
    // elementsPerLine = 16 (per=1) / 8 (per=2) / 4 (per=4) / 2 (per=8) / 1 (иначе); значение
    // элемента — ДЕСЯТИЧНОЕ по типу размера (sbyte/short/int/long, LE через BitConverter);
    // разделитель — ДВА пробела; перевод строки после каждого elementsPerLine-го элемента;
    // «хвост» неполного элемента пропускается (break). TextToRaw: split по пробельным символам
    // (RemoveEmptyEntries); TryParse по размеру; байты LE; НЕразобранный элемент → НУЛИ своего
    // размера (молча — паритет десктопа).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s18work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона.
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

        // ---- эталоны исходников ПОСЛЕ правок фазы S18 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку). Правлены фазой S18:
        //      `NbtHexModel.cs` (+ RawToText/TextToRaw), `AndroidFormHost.cs` (+ переключатель
        //      видов в PromptHexEditor), `strings.xml` (+2 записи). `MainActivity.cs`,
        //      `NbtProbeLog.cs`, `NbtEditScript.cs` НЕ менялись (заморожены эталоны S17) ----
        private const int HexLines = 1088;
        private const long HexBytes = 52684L;
        private const int HostLines = 1597;
        private const long HostBytes = 91322L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // Замороженные эталоны S17 (S18 их НЕ трогала); MainActivity.cs с фазы S20 — новый
        // эталон (ряд браузера: поле ввода имени + кнопка Refresh):
        private const int MainLines = 7238;
        private const long MainBytes = 459346L;
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в AndroidFormHost.cs (вхождения В КОДЕ, комментарии сняты;
        //      числа ИЗМЕРЕНЫ после правок фазы S18) ----
        private const int HostTextViewRes = 2;     // Resource.String.hex_textview: начальный label + возврат при переключении
        private const int HostHexViewRes = 1;      // Resource.String.hex_hexview: label в текстовом режиме
        private const int HostRawToTextCalls = 1;  // вызов RawToText в переключателе (hex→text)
        private const int HostTextToRawCalls = 2;  // TextToRaw: переключатель (text→hex) + AcceptHexEdit (text-режим)
        private const int HostAcceptSig = 1;       // объявление AcceptHexEdit с textView/textMode
        private const int HostAcceptCalls = 2;     // вызовы AcceptHexEdit (Builder + перезапись OK-обработчика)
        private const int HostLiteralText = 0;     // литералов `Text view`/`Hex view` в коде НЕТ (только ресурсы)
        private const int HostNbteLiterals = 0;    // новых литералов форматов NBTE-* нет

        // число .cs в каталоге Android-проекта (фаза S18 новых файлов НЕ добавляла)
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

        private static void BytesEq (byte[] actual, byte[] expected, string what)
        {
            Check (ByteEquals (actual, expected), what);
        }

        private static void BytesEq (byte[] actual, int[] expected, string what)
        {
            BytesEq (actual, B (expected), what);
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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s17probe).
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

        private static long SizeOf (string path)
        {
            return File.Exists (path) ? new FileInfo (path).Length : -1;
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

        private static byte[] B (params int[] values)
        {
            byte[] data = new byte[values.Length];

            for (int i = 0; i < values.Length; i++)
                data[i] = (byte) values[i];

            return data;
        }

        private static byte[] Build (int n)
        {
            byte[] data = new byte[n];

            for (int i = 0; i < n; i++)
                data[i] = (byte) (i % 251);

            return data;
        }

        private static void TryDeleteTree (string dir)
        {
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
        //  СЕКЦИЯ 1. канон RawToText (таблица per, разделители, переносы, десятичные)
        // ============================================================

        private static void RawToTextCanonChecks ()
        {
            Console.WriteLine ("--- 1. канон RawToText: таблица per=1/2/4/8/иначе, разделители, переносы, хвост ---");

            // per=1 (sbyte, 16 элементов в строке): отрицательные и граничные значения;
            // неполная строка заканчивается ДВУМЯ пробелами (последний элемент — не 16-й)
            EqS (NbtHexModel.RawToText (B (0x00, 0x01, 0xFF, 0x80, 0x7F), 1),
                 "0  1  -1  -128  127  ",
                 "RawToText per=1: 5 элементов = \"0  1  -1  -128  127  \" (два пробела, хвостовые два пробела)");

            // per=1, ровно 16 элементов: полная строка заканчивается переводом строки
            EqS (NbtHexModel.RawToText (Build (16), 1),
                 "0  1  2  3  4  5  6  7  8  9  10  11  12  13  14  15\n",
                 "RawToText per=1: 16 элементов = полная строка с \\n на конце");

            // per=1, 17 элементов: вторая строка неполная → хвостовые два пробела
            EqS (NbtHexModel.RawToText (Build (17), 1),
                 "0  1  2  3  4  5  6  7  8  9  10  11  12  13  14  15\n16  ",
                 "RawToText per=1: 17 элементов = строка \\n + \"16  \"");

            // per=2 (short, 8 элементов в строке): LE, отрицательные, граница short
            EqS (NbtHexModel.RawToText (B (0x01, 0x00, 0xFF, 0xFF, 0x00, 0x80, 0x34, 0x12), 2),
                 "1  -1  -32768  4660  ",
                 "RawToText per=2: LE 0x0100/0xFFFF/0x8000/0x1234 = \"1  -1  -32768  4660  \"");

            // per=2, ровно 8 элементов: полная строка
            byte[] eightShorts = B (1, 0, 2, 0, 3, 0, 4, 0, 5, 0, 6, 0, 7, 0, 8, 0);
            EqS (NbtHexModel.RawToText (eightShorts, 2),
                 "1  2  3  4  5  6  7  8\n",
                 "RawToText per=2: 8 элементов = полная строка с \\n на конце");

            // per=4 (int, 4 элемента в строке): 4-й элемент — граница строки → \\n
            byte[] fourInts = B (0xFF, 0xFF, 0xFF, 0xFF,
                                 0x01, 0x00, 0x00, 0x00,
                                 0x00, 0x00, 0x00, 0x00,
                                 0xFF, 0xFF, 0xFF, 0x7F);
            EqS (NbtHexModel.RawToText (fourInts, 4),
                 "-1  1  0  2147483647\n",
                 "RawToText per=4: -1/1/0/int.MaxValue = \"-1  1  0  2147483647\\n\" (4-й элемент — граница)");

            // per=8 (long, 2 элемента в строке): 2-й элемент — граница строки → \\n
            byte[] twoLongs = B (0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                                 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);
            EqS (NbtHexModel.RawToText (twoLongs, 8),
                 "-1  1\n",
                 "RawToText per=8: -1/1 = \"-1  1\\n\" (2-й элемент — граница)");

            // «иначе» (per=3): elementsPerLine = 1; десктопный switch значений НЕ имеет →
            // каждый полный элемент даёт ОДИН перевод строки БЕЗ значения (паритет)
            EqS (NbtHexModel.RawToText (B (1, 2, 3, 4, 5, 6), 3),
                 "\n\n",
                 "RawToText per=3 (иначе): elementsPerLine=1, значения не печатаются → \"\\n\\n\" на 2 полных элемента");

            // «хвост» неполного элемента ПРОПУСКАЕТСЯ: per=4, 10 байт = 2 полных элемента + 2 байта хвоста
            EqS (NbtHexModel.RawToText (B (0x01, 0x00, 0x00, 0x00,
                                           0x02, 0x00, 0x00, 0x00,
                                           0xFF, 0xFF), 4),
                 "1  2  ",
                 "RawToText per=4: хвост из 2 байт (< per) ПРОПУЩЕН — ни значения, ни разделителя");

            // хвост при per=8: 17 байт = 2 полных long + 1 байт хвоста
            byte[] longTail = B (0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                                 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                                 0x2A);
            EqS (NbtHexModel.RawToText (longTail, 8),
                 "-1  1\n",
                 "RawToText per=8: 17-й байт (хвост) ПРОПУЩЕН");

            // пустые входы
            EqS (NbtHexModel.RawToText (new byte[0], 4), "", "RawToText: пустой массив = пустая строка");
            EqS (NbtHexModel.RawToText (null, 1), "", "RawToText: null = пустая строка");

            // нормализация per <= 0 в 1 (правило S8 `NormalizeElementSize`; десктоп не нормализует,
            // но обработчик Android всегда передаёт нормализованный размер)
            EqS (NbtHexModel.RawToText (B (0xFF, 0x01), 0),
                 "-1  1  ",
                 "RawToText per=0: нормализация в 1 → sbyte-представление \"-1  1  \"");
            EqS (NbtHexModel.RawToText (B (0xFF, 0x01), -3),
                 "-1  1  ",
                 "RawToText per=-3: нормализация в 1");

            // детерминированность от культуры процесса (правило файла)
            CultureInfo saved = CultureInfo.CurrentCulture;

            try {
                CultureInfo.CurrentCulture = new CultureInfo ("ru-RU");
                EqS (NbtHexModel.RawToText (B (0xFF, 0x01), 1),
                     "-1  1  ",
                     "RawToText инвариантен к культуре ru-RU (минус — ASCII дефис)");
            } finally {
                CultureInfo.CurrentCulture = saved;
            }
        }

        // ============================================================
        //  СЕКЦИЯ 2. канон TextToRaw: разбор, мусор → нули, пробелы, пустота
        // ============================================================

        private static void TextToRawCanonChecks ()
        {
            Console.WriteLine ("--- 2. канон TextToRaw: разбор по размерам, мусор → нули, пробелы/переносы/табы, пустота ---");

            BytesEq (NbtHexModel.TextToRaw ("0 -1 127 -128", 1),
                     new int[] { 0x00, 0xFF, 0x7F, 0x80 },
                     "TextToRaw per=1: десятичные с минусом → байты (LE-трактовка sbyte)");

            BytesEq (NbtHexModel.TextToRaw ("1 -1 32767 -32768", 2),
                     new int[] { 0x01, 0x00, 0xFF, 0xFF, 0xFF, 0x7F, 0x00, 0x80 },
                     "TextToRaw per=2: границы short → LE-байты");

            BytesEq (NbtHexModel.TextToRaw ("-1 1", 8),
                     new int[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                                 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
                     "TextToRaw per=8: long → LE-байты");

            // мусор → НУЛИ своего размера (молча — паритет десктопа)
            BytesEq (NbtHexModel.TextToRaw ("abc 5 200 -300", 1),
                     new int[] { 0x00, 0x05, 0x00, 0x00 },
                     "TextToRaw per=1: мусор `abc` → 0; 200 вне sbyte → 0; -300 вне sbyte → 0; `5` → 5");

            BytesEq (NbtHexModel.TextToRaw ("x 1", 4),
                     new int[] { 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00 },
                     "TextToRaw per=4: неразобранное → НУЛИ своего размера (4 байта), `1` → LE");

            BytesEq (NbtHexModel.TextToRaw ("40000 1", 2),
                     new int[] { 0x00, 0x00, 0x01, 0x00 },
                     "TextToRaw per=2: 40000 вне short → НУЛИ (2 байта)");

            BytesEq (NbtHexModel.TextToRaw ("2147483648", 1),
                     new int[] { 0x00 },
                     "TextToRaw per=1: значение вне int-диапазона TryParse → отказ → НУЛЬ");

            // не-стандартный per: десктопный switch значений не имеет → все элементы НУЛИ
            BytesEq (NbtHexModel.TextToRaw ("1 2 3", 3),
                     new int[9],
                     "TextToRaw per=3 (иначе): значения НЕ разбираются → 9 НУЛЕВЫХ байт (паритет десктопного switch)");

            // пробельные символы всех видов — разделители
            BytesEq (NbtHexModel.TextToRaw ("  1\t2\n3\r\n4 ", 1),
                     new int[] { 0x01, 0x02, 0x03, 0x04 },
                     "TextToRaw per=1: пробелы/табы/LF/CRLF — разделители (4 элемента)");

            // канонический текст RawToText (с \\n и двойными пробелами) разбирается обратно
            string canon = NbtHexModel.RawToText (Build (16), 1);
            BytesEq (NbtHexModel.TextToRaw (canon, 1), Build (16),
                     "TextToRaw: канонический текст RawToText (\\n + два пробела) разбирается побайтово");

            // пустые входы → пустой массив (длина 0), НЕ отказ
            BytesEq (NbtHexModel.TextToRaw ("", 4), new byte[0], "TextToRaw: пустая строка = пустые байты");
            BytesEq (NbtHexModel.TextToRaw (null, 1), new byte[0], "TextToRaw: null = пустые байты");
            BytesEq (NbtHexModel.TextToRaw ("   \n\t\r\n ", 2), new byte[0],
                     "TextToRaw: только пробельные символы = пустые байты");

            // длина результата ВСЕГДА кратна per (почему у текстового пути нет отказа кратности)
            byte[] parsed;
            parsed = NbtHexModel.TextToRaw ("1 2 3 4 5", 4);
            EqI (parsed.Length, 20, "TextToRaw per=4: 5 элементов = 20 байт (кратно per)");
            parsed = NbtHexModel.TextToRaw ("", 8);
            EqI (parsed.Length, 0, "TextToRaw per=8: пустой вход = 0 байт");

            // детерминированность от культуры процесса (правило файла)
            CultureInfo saved = CultureInfo.CurrentCulture;

            try {
                CultureInfo.CurrentCulture = new CultureInfo ("de-DE");
                BytesEq (NbtHexModel.TextToRaw ("-1 127", 1),
                         new int[] { 0xFF, 0x7F },
                         "TextToRaw инвариантен к культуре de-DE");
            } finally {
                CultureInfo.CurrentCulture = saved;
            }
        }

        // ============================================================
        //  СЕКЦИЯ 3. паритет десктопного канон-примера + round-trip на фикстуре
        // ============================================================

        private static void ParityAndRoundTripChecks ()
        {
            Console.WriteLine ("--- 3. паритет десктопного канон-примера (Pos: 3 integers) + round-trip на фикстуре level.dat ---");

            // Канон-пример СМОУК-сценария S18: тег `Pos` (3 integers, LE).
            // Литералы — из СЕМАНТИКИ `EditHex.cs` (десятичные по типу размера, LE, два пробела),
            // НЕ из копии кода: -50 в доп. коде int = 0xFFFFFFCE → LE `CE FF FF FF`.
            byte[] pos = B (0x64, 0x00, 0x00, 0x00,    // 100
                            0xC8, 0x00, 0x00, 0x00,    // 200
                            0xCE, 0xFF, 0xFF, 0xFF);   // -50
            string posText = NbtHexModel.RawToText (pos, 4);
            EqS (posText, "100  200  -50  ",
                 "канон-пример Pos (3 integers): RawToText per=4 = \"100  200  -50  \" (неполная строка → два пробела)");
            BytesEq (NbtHexModel.TextToRaw (posText, 4), pos,
                     "канон-пример Pos: round-trip TextToRaw(RawToText(pos)) = исходные байты");

            // обратное направление: текст, набранный пользователем, даёт те же байты
            BytesEq (NbtHexModel.TextToRaw ("100 200 -50", 4), pos,
                     "канон-пример Pos: пользовательский текст \"100 200 -50\" = те же байты");

            // round-trip на фикстуре level.dat (КОПИЯ во временном каталоге): 1140 байт
            string levelCopy = TempCopy (LevelRel, "roundtrip");
            byte[] level = File.ReadAllBytes (levelCopy);
            EqL (level.Length, 1140L, "фикстура level.dat (копия): 1140 байт");

            foreach (int per in new int[] { 1, 2, 4 }) {
                string text = NbtHexModel.RawToText (level, per);
                byte[] back = NbtHexModel.TextToRaw (text, per);
                EqI (back.Length, level.Length,
                     "round-trip level.dat per=" + Num (per) + ": длина сохранена (1140 кратно " + Num (per) + ")");
                Check (ByteEquals (back, level),
                       "round-trip level.dat per=" + Num (per) + ": байты совпали побайтово");
            }

            // per=8: 1140 % 8 = 4 → хвост из 4 байт ПРОПУЩЕН, round-trip = префикс 1136 байт
            string text8 = NbtHexModel.RawToText (level, 8);
            byte[] back8 = NbtHexModel.TextToRaw (text8, 8);
            EqL (back8.Length, 1136L, "round-trip level.dat per=8: хвост 4 байта пропущен → 1136 байт");
            Check (PrefixEquals (back8, level),
                   "round-trip level.dat per=8: результат = префикс исходных 1136 байт");

            // round-trip на синтетических массивах разной длины (кратных и нет)
            foreach (int per in new int[] { 1, 2, 4, 8 }) {
                foreach (int n in new int[] { 0, 1, per, per * 2, per * 3 + per / 2 + 1 }) {
                    byte[] src = Build (n);
                    byte[] back = NbtHexModel.TextToRaw (NbtHexModel.RawToText (src, per), per);
                    int expected = (n / per) * per;   // хвост неполного элемента теряется (канон)

                    EqL (back.Length, expected,
                         "round-trip синтетика per=" + Num (per) + " len=" + Num (n) + ": длина = " + Num (expected));

                    if (expected == n)
                        Check (ByteEquals (back, src),
                               "round-trip синтетика per=" + Num (per) + " len=" + Num (n) + ": байты совпали");
                }
            }

            // формат NBTE-HEX НЕ меняется (S18 новых форматов не вводило): настоящий печататель
            // + прежний регэксп
            string hexLine = LoggedEmit (delegate { NbtProbeLog.Hex ("Pos", 12, 4, 12, 0, "ok"); });
            RxOk (hexLine, NbtProbeLog.HexRx, "NBTE-HEX: строка печатателя S10b матчит прежний HexRx");
            Check (hexLine != null && hexLine.StartsWith ("NBTE-HEX ", StringComparison.Ordinal),
                   "NBTE-HEX: формат прежний (префикс `NBTE-HEX `)");
            RxNo ("NBTE-HEX Pos bytes=12 per=4", NbtProbeLog.HexRx,
                  "NBTE-HEX: битая строка (без полей) отвергается прежним HexRx");

            // whitelist `nbte-act` заморожен: S18 новых видов НЕ вводил
            EqI (NbtEditScript.AllKinds.Length, 30, "NbtEditScript.AllKinds = 30 (S18 видов не добавлял)");
            Check (!NbtEditScript.IsKnownKind ("textview") && !NbtEditScript.IsKnownKind ("hexview"),
                   "видов `textview`/`hexview` в whitelist НЕТ (переключение — только интерактив)");
        }

        private static bool PrefixEquals (byte[] prefix, byte[] full)
        {
            if (prefix == null || full == null || prefix.Length > full.Length)
                return false;

            for (int i = 0; i < prefix.Length; i++) {
                if (prefix[i] != full[i])
                    return false;
            }

            return true;
        }

        // ============================================================
        //  СЕКЦИЯ 4. дисциплина исходников (проводка S18 ИЗ ЗАМЕРА)
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 4. дисциплина: переключатель в AndroidFormHost ИЗ ЗАМЕРА, strings.xml 69 записей после hex-подписей, чистота hex-слоя ---");

            string hostText = ReadSource (@"NBTExplorer.Android\AndroidFormHost.cs") ?? "";
            string hostCode = StripComments (hostText);
            string hexText = ReadSource (@"NBTExplorer.Android\NbtHexModel.cs") ?? "";
            string hexCode = StripComments (hexText);

            // ---- (1) переключатель видов в PromptHexEditor: подписи ТОЛЬКО из ресурсов ----
            EqI (CountOccurrences (hostCode, "Resource.String.hex_textview"), HostTextViewRes,
                 "AndroidFormHost: Resource.String.hex_textview — " + Num (HostTextViewRes) + " раза (начальный label + возврат при переключении)");
            EqI (CountOccurrences (hostCode, "Resource.String.hex_hexview"), HostHexViewRes,
                 "AndroidFormHost: Resource.String.hex_hexview — ровно " + Num (HostHexViewRes) + " раз (label в текстовом режиме)");
            EqI (CountOccurrences (hostCode, "\"Text view\"") + CountOccurrences (hostCode, "\"Hex view\""),
                 HostLiteralText,
                 "AndroidFormHost: ЛИТЕРАЛОВ \"Text view\"/\"Hex view\" в коде НЕТ (подписи — только ресурсы strings.xml)");

            // ---- (2) синхронизация видов: RawToText (hex→text), TextToRaw (text→hex) ----
            EqI (CountOccurrences (hostCode, "NbtHexModel.RawToText (doc.ToArray (), doc.BytesPerElement)"),
                 HostRawToTextCalls,
                 "AndroidFormHost: переключение hex→text вызывает NbtHexModel.RawToText (байты текущего doc) — ровно 1 раз");
            EqI (CountOccurrences (hostCode, "NbtHexModel.TextToRaw (textView"), HostTextToRawCalls,
                 "AndroidFormHost: TextToRaw текста EditText — " + Num (HostTextToRawCalls) + " раза (переключение text→hex + AcceptHexEdit text-режим)");
            Check (hostCode.Contains ("doc.ReplaceAll (NbtHexModel.TextToRaw"),
                   "AndroidFormHost: text→hex заменяет документ разобранными байтами (ReplaceAll — каретка в конец)");

            // ---- (3) AcceptHexEdit: данные = raw АКТИВНОГО вида; сигнатура и вызовы ----
            EqI (CountOccurrences (hostCode,
                                   "private void AcceptHexEdit (Gate g, NbtHexModel.HexDocument doc, TextView status, EditText textView, bool textMode)"),
                 HostAcceptSig,
                 "AndroidFormHost: AcceptHexEdit объявлен с textView/textMode (S18)");
            EqI (CountOccurrences (hostCode, "AcceptHexEdit (g, doc, status, textView, textMode)"), HostAcceptCalls,
                 "AndroidFormHost: AcceptHexEdit вызывается " + Num (HostAcceptCalls) + " раза (Builder + перезапись OK-обработчика)");
            Check (hostCode.Contains ("if (textMode)"),
                   "AndroidFormHost: ветка text-режима в AcceptHexEdit (данные — TextToRaw текста, без доп. валидации)");

            // ---- (4) скрытие клавиатуры/вида: ViewStates ----
            Check (hostCode.Contains ("ViewStates.Gone") && hostCode.Contains ("ViewStates.Visible"),
                   "AndroidFormHost: скрытие видов через ViewStates.Gone/Visible (S18)");
            Check (hostCode.Contains ("textView.InputType = InputMultiline")
                          && hostCode.Contains ("textView.Typeface = Typeface.Monospace"),
                   "AndroidFormHost: Text view — многострочный EditText Monospace");
            Check (hostCode.Contains ("keyboard.Visibility"),
                   "AndroidFormHost: hex-клавиатура скрывается ЦЕЛИКОМ в текстовом режиме");
            EqI (CountOccurrences (hostCode, "textView.Visibility = textMode ? ViewStates.Visible : ViewStates.Gone"), 1,
                 "AndroidFormHost: ВИДИМОСТЬ САМОГО textView переключается в обработчике (смоук-баг S18: GONE-ребёнок внутри видимого textScroll не рисуется и не попадает в uiautomator dump)");

            // ---- (5) новых литералов форматов NBTE-* в правленых файлах НЕТ (NbtProbeLog не трогался) ----
            EqI (CountOccurrences (hostCode, "NBTE-"), HostNbteLiterals,
                 "AndroidFormHost: литералов `NBTE-*` в коде НЕТ (форматы печатает NbtProbeLog)");
            Check (!hexCode.Contains ("NBTE-"),
                   "NbtHexModel: литералов `NBTE-*` нет (чистый слой печатать не умеет и не должен)");

            // ---- (6) чистота hex-слоя (новые методы НЕ принесли зависимостей) ----
            Check (!hexCode.Contains ("Android.") && !hexCode.Contains ("using Android"),
                   "NbtHexModel: нет обращений к привязке платформы (включая RawToText/TextToRaw)");
            Check (!hexCode.Contains ("Java.") && !hexCode.Contains ("Mono.Android"),
                   "NbtHexModel: нет Java./Mono.Android");
            Check (!hexCode.Contains ("System.Drawing") && !hexCode.Contains ("System.Windows"),
                   "NbtHexModel: нет System.Drawing/System.Windows");
            Check (!hexCode.Contains ("Console.") && !hexCode.Contains ("Log.Info"),
                   "NbtHexModel: ничего не печатает (Console./Log.Info отсутствуют)");
            EqI (CountOccurrences (hexCode, "public static string RawToText (byte[] data, int bytesPerElem)"), 1,
                 "NbtHexModel: RawToText объявлен РОВНО один раз (публичный статический)");
            EqI (CountOccurrences (hexCode, "public static byte[] TextToRaw (string text, int bytesPerElem)"), 1,
                 "NbtHexModel: TextToRaw объявлен РОВНО один раз (публичный статический)");
            Check (hexText.Contains ("EditHex.cs:389-482"),
                   "NbtHexModel: комментарий фиксирует канон десктопа `EditHex.cs:389-482`");

            // ---- (7) strings.xml: 69 записей, обе подписи ПОСЛЕ hex-подписей ----
            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml") ?? "";
            EqI (CountOccurrences (strings, "<string"), StringsRecords,
                 "strings.xml: ровно " + Num (StringsRecords) + " записей (67 прежних + hex_textview + hex_hexview фазы S18 + act_refresh фазы S20)");
            Check (strings.Contains ("<string name=\"hex_textview\">Text view</string>"),
                   "strings.xml: hex_textview = \"Text view\" (буквально, ASCII)");
            Check (strings.Contains ("<string name=\"hex_hexview\">Hex view</string>"),
                   "strings.xml: hex_hexview = \"Hex view\" (буквально, ASCII)");
            int ttlIdx = strings.IndexOf ("ttl_hex", StringComparison.Ordinal);
            int tvIdx = strings.IndexOf ("hex_textview", StringComparison.Ordinal);
            int hvIdx = strings.IndexOf ("hex_hexview", StringComparison.Ordinal);
            Check (ttlIdx >= 0 && tvIdx > ttlIdx && hvIdx > tvIdx,
                   "strings.xml: обе подписи S18 стоят ПОСЛЕ hex-подписи ttl_hex (порядок ttl_hex < hex_textview < hex_hexview)");
            EqI (CountOccurrences (strings, ">Text view<"), 1, "strings.xml: значение \"Text view\" встречается ровно один раз");
            EqI (CountOccurrences (strings, ">Hex view<"), 1, "strings.xml: значение \"Hex view\" встречается ровно один раз");
            Check (!strings.Contains ("\r"), "strings.xml — только LF (CRLF нет)");
            byte[] stringsBytes = File.ReadAllBytes (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml"));
            Check (!(stringsBytes.Length >= 3 && stringsBytes[0] == 0xEF && stringsBytes[1] == 0xBB && stringsBytes[2] == 0xBF),
                   "strings.xml — без BOM");

            // ---- (8) эталоны размеров всех затронутых файлов ПОСЛЕ правок (ИЗМЕРЕНО) ----
            EqI (LinesOf (hostText).Length, HostLines + 1, "AndroidFormHost.cs: строк " + Num (HostLines) + " (эталон ПОСЛЕ проводки S18)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "AndroidFormHost.cs")), HostBytes,
                 "AndroidFormHost.cs побайтовый размер " + Num (HostBytes) + " B (эталон ПОСЛЕ S18)");
            EqI (LinesOf (hexText).Length, HexLines + 1, "NbtHexModel.cs: строк " + Num (HexLines) + " (эталон ПОСЛЕ S18)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtHexModel.cs")), HexBytes,
                 "NbtHexModel.cs побайтовый размер " + Num (HexBytes) + " B (эталон ПОСЛЕ S18)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ S20)");
            EqI (LinesOf (strings).Length, StringsLines + 1, "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ S20)");

            // ---- (9) замороженные эталоны S17 (MainActivity.cs — эталон ПОСЛЕ S20) ----
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs") ?? "";
            EqI (LinesOf (mainText).Length, MainLines + 1, "MainActivity.cs: строк " + Num (MainLines) + " (эталон ПОСЛЕ S20)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainBytes) + " B (эталон ПОСЛЕ S20)");
            string probeLogText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs") ?? "";
            EqI (LinesOf (probeLogText).Length, ProbeLogLines + 1, "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (S18 НЕ трогал — новых форматов нет)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (S18 НЕ трогал)");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs") ?? "";
            EqI (LinesOf (scriptText).Length, ScriptLines + 1, "NbtEditScript.cs: строк " + Num (ScriptLines) + " (ЗАМОРОЖЕН — видов S18 нет)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (ЗАМОРОЖЕН)");

            // ---- (10) новый .cs НЕ добавлен: .cs в каталоге проекта = 20 ----
            int csCount = 0;

            foreach (string f in Directory.GetFiles (RepoPath ("NBTExplorer.Android"), "*.cs", SearchOption.AllDirectories)) {
                if (f.Contains (Path.Combine ("bin", "")) || f.Contains (Path.Combine ("obj", "")))
                    continue;

                csCount++;
            }

            EqI (csCount, ProjectCsFiles, ".cs в каталоге Android-проекта = " + Num (ProjectCsFiles) + " (новый файл НЕ добавлен)");

            // ---- (11) csproj продукта и зонда без пакетов; зонд подключает НЫНЕШНИЕ исходники ----
            string appCsproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");
            EqI (CountOccurrences (appCsproj, "PackageReference"), 0, "в Android-проекте нет PackageReference");
            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s18probe\s18probe.csproj") ?? "");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда s18probe нет PackageReference");
            Check (probeCsproj.Contains ("NbtHexModel.cs"), "s18probe подключает NbtHexModel.cs (RawToText/TextToRaw — тот же исходник, что и APK)");
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s18probe подключает NbtProbeLog.cs (настоящий печататель NBTE-HEX)");
        }

        // ============================================================
        //  СЕКЦИЯ 5. артефакты модели (модель не менялась)
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 5. эталонные sha256 NBTModel.dll (модель не менялась) ---");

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
        //  СЕКЦИЯ 6. неизменность исходных фикстур
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                    long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 6. побайтовая неизменность исходных фикстур после прогона ---");

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (round-trip — только копия в .tmp\\s18work)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), levelSizeBefore, "level.dat: размер не изменился");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), regionSizeBefore, "r.0.0.mca: размер не изменился");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s18work")),
                   "временный каталог прогона лежит в .tmp\\s18work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s18work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s18probe: hex-диалог — переключение Text View / Hex View (NbtHexModel.RawToText/TextToRaw + проводка PromptHexEditor)");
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

            RawToTextCanonChecks ();
            TextToRawCanonChecks ();
            ParityAndRoundTripChecks ();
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