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

namespace S10Probe
{
    // Headless-проверка чистого hex-слоя массивных тегов (NBTExplorer.Android\NbtHexModel.cs +
    // NbtProbeLog.cs — оба подключены через <Compile Include>, то есть проверяется ТОТ ЖЕ исходник,
    // что собирается в APK). Эталон семантики правки: NBTModel\Data\Nodes\TagDataNode.cs:343-459
    // (EditByteHexValue / EditShortHexValue / EditIntHexValue / EditLongHexValue); эталон порядка
    // байт в ФАЙЛЕ — Substrate\Source\Nbt\NbtTree.cs:635-677 (big-endian), тогда как hex--view
    // модели построен на BitConverter.GetBytes без реверса, то есть little-endian (легаси-особенность).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s10work\run-<ticks>\…, а sha256 исходной фикстуры сверяется ДО и ПОСЛЕ прогона.
    //
    // НЕ ПОКРЫВАЕТСЯ ЭТОЙ ФАЗОЙ (осознанно): собственный `View` hex-редактора (фаза S10b) и
    // поведение живого диалога `AndroidFormHost` (нужен Android; проверяется только смоуком).
    internal static class Program
    {
        private static int _checks;
        private static int _failed;

        private static string _repoRoot;
        private static string _workDir;

        // снятые значения делегатов формы (делегаты выполняются синхронно в EditNode)
        private static NbtHexModel.HexDocument _capturedDoc;
        private static string _seenHex;
        private static int _seenPer;

        // эталонные sha256 и размеры из манифеста Tests\Fixtures\FIXTURES.md
        private const string LevelRel = "1_8_3-survival/level.dat";
        private const string LevelSha = "4858C101B70065BE3BE67268F3EA43BA2CBBAC25961119D741AF59F0CB7D3B57";

        // ЭТАЛОННЫЕ тексты сообщений: их же показывает форма и их же ждёт смоук, поэтому они
        // проверяются и целиком, и посимвольно (секция 1).
        private const string ExpectHexSizeError = "The byte count must be a multiple of the element size.";
        private const string ExpectHexError = "Each value must be one byte in hexadecimal (00 to FF).";

        // ЭТАЛОН байтов после ВЬЮ-сценария правки (секция 12) — 9 байт.
        private static readonly int[] ScenarioResult = new int[] { 0x0F, 0x11, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02, 0x9A };

        // ------------------------------------------------------------------
        //  мини-раннер
        // ------------------------------------------------------------------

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

        private static string HexOf (byte[] data)
        {
            if (data == null)
                return "<null>";

            StringBuilder sb = new StringBuilder ();
            for (int i = 0; i < data.Length; i++) {
                if (i > 0)
                    sb.Append (' ');
                sb.Append (data[i].ToString ("X2", CultureInfo.InvariantCulture));
            }

            return sb.ToString ();
        }

        private static byte[] B (params int[] values)
        {
            byte[] data = new byte[values.Length];
            for (int i = 0; i < values.Length; i++)
                data[i] = (byte) values[i];

            return data;
        }

        // Детерминированный псевдопаттерн для больших длин (не ноль и не константа — иначе
        // перестановку/обрезку байтов round-trip не поймает).
        private static byte[] Build (int n)
        {
            byte[] data = new byte[n];
            for (int i = 0; i < n; i++)
                data[i] = (byte) ((i * 7 + (i >> 4) * 13 + 0x5B) & 0xFF);

            return data;
        }

        private static void BytesEq (byte[] actual, byte[] expected, string what)
        {
            bool same = (actual != null) && (expected != null) && actual.Length == expected.Length
                        && HexOf (actual) == HexOf (expected);
            Check (same, what + "  [ожидалось=" + HexOf (expected) + " факт=" + HexOf (actual) + "]");
        }

        private static void BytesEq (byte[] actual, int[] expected, string what)
        {
            BytesEq (actual, B (expected), what);
        }

        private static int CountChar (string s, char c)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++)
                if (s[i] == c)
                    n++;

            return n;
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

        // Эмит ОДНОго вызова печатателя: возвращает последнюю перехваченную LogStub строку, а `before`
        // — число строк ДО вызова (разница доказывает «ровно одна строка»).
        private static string Logged (Action emit, out int before)
        {
            before = Log.Count;
            emit ();

            return Log.Last ();
        }

        private static string Logged (Action emit)
        {
            int before;
            return Logged (emit, out before);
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

        // байт документа по индексу (-1 вне диапазона) — чтобы не терять null при сверке
        private static int BAt (NbtHexModel.HexDocument d, int i)
        {
            byte? v = d.GetByte (i);
            return v.HasValue ? v.Value : -1;
        }

        // ------------------------------------------------------------------
        //  инфраструктура: репозиторий, временный каталог, фикстуры, обход модели
        // ------------------------------------------------------------------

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

        private static string Fixture (string rel)
        {
            return Path.Combine (_repoRoot, "Tests", "Fixtures", "Substrate.Tests",
                                 rel.Replace ('/', Path.DirectorySeparatorChar));
        }

        // Копия фикстуры во временный каталог внутри workspace (наружу ничего не пишется).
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
            using (FileStream s = File.OpenRead (path))
            using (SHA256 sha = SHA256.Create ()) {
                byte[] h = sha.ComputeHash (s);
                StringBuilder sb = new StringBuilder (h.Length * 2);

                for (int i = 0; i < h.Length; i++)
                    sb.Append (h[i].ToString ("X2", CultureInfo.InvariantCulture));

                return sb.ToString ();
            }
        }

        // Тег-корень открытого документа: единственный compound-ребёнок файла (`Data` для level.dat)
        // — та же семантика, что у `NbtDocumentOpener.ResolveTagsRoot`.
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
            parent.Expand ();

            foreach (DataNode child in parent.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag != null && tag.NodeName == name)
                    return child;
            }

            return null;
        }

        private static int ChildCount (DataNode container)
        {
            container.Expand ();
            return container.Nodes.Count;
        }

        // ------------------------------------------------------------------
        //  1. Константы сообщений и нормализация BytesPerElement
        // ------------------------------------------------------------------

        private static void ConstChecks ()
        {
            Console.WriteLine ("--- 1. константы сообщений hex-слоя и нормализация BytesPerElement ---");

            EqS (NbtHexModel.HexSizeError, ExpectHexSizeError, "NbtHexModel.HexSizeError равен тексту из ТЗ фазы S10a");
            EqI (NbtHexModel.HexSizeError.Length, 54, "HexSizeError: ровно 54 символа (длина зафиксирована как якорь)");

            // ПОБАЙТОВАЯ (посимвольная) сверка: «очень похожий» текст (другая кавычка/точка) не пройдёт.
            for (int i = 0; i < ExpectHexSizeError.Length; i++) {
                char actual = (i < NbtHexModel.HexSizeError.Length) ? NbtHexModel.HexSizeError[i] : '\0';
                Check (actual == ExpectHexSizeError[i], "HexSizeError[" + Num (i) + "] совпадает с эталоном");
            }

            EqS (NbtHexModel.HexError, ExpectHexError, "NbtHexModel.HexError равен прежнему тексту отказа разбора (перенесён без изменений)");
            EqI (NbtHexModel.HexError.Length, 54, "HexError: ровно 54 символа (длина зафиксирована как якорь)");
            Check (NbtHexModel.HexError != NbtHexModel.HexSizeError, "HexError и HexSizeError — разные сообщения");
            Check (NbtHexModel.HexError.Contains ("00 to FF"), "HexError описывает диапазон 00..FF");
            Check (NbtHexModel.HexSizeError.Contains ("multiple of the element size"),
                   "HexSizeError говорит о кратности размеру элемента");
            Check (!NbtHexModel.HexError.Contains ("\n"), "HexError — одна строка (без переводов)");
            Check (!NbtHexModel.HexSizeError.Contains ("\n"), "HexSizeError — одна строка (без переводов)");

            EqI (NbtHexModel.NormalizeElementSize (1), 1, "NormalizeElementSize(1) = 1");
            EqI (NbtHexModel.NormalizeElementSize (2), 2, "NormalizeElementSize(2) = 2");
            EqI (NbtHexModel.NormalizeElementSize (4), 4, "NormalizeElementSize(4) = 4");
            EqI (NbtHexModel.NormalizeElementSize (8), 8, "NormalizeElementSize(8) = 8");
            EqI (NbtHexModel.NormalizeElementSize (0), 1, "NormalizeElementSize(0) = 1 (правило обработчика S8)");
            EqI (NbtHexModel.NormalizeElementSize (-1), 1, "NormalizeElementSize(-1) = 1");
            EqI (NbtHexModel.NormalizeElementSize (-7), 1, "NormalizeElementSize(-7) = 1");
            EqI (NbtHexModel.NormalizeElementSize (3), 3, "NormalizeElementSize(3) = 3 (нестандартный per сохраняется)");
            EqI (NbtHexModel.BytesPerRow, 16, "NbtHexModel.BytesPerRow = 16");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  2. FormatHex: канон представления
        // ------------------------------------------------------------------

        private static void FormatChecks ()
        {
            Console.WriteLine ("--- 2. FormatHex: канон «2 hex-цифры, верхний регистр, 16 байт в строке» ---");

            EqS (NbtHexModel.FormatHex (null), "", "FormatHex(null) = пустая строка");
            EqS (NbtHexModel.FormatHex (new byte[0]), "", "FormatHex(0 байт) = пустая строка");
            EqS (NbtHexModel.FormatHex (B (0x0A)), "0A", "FormatHex(0x0A) = \"0A\" (дополнение до двух цифр)");
            EqS (NbtHexModel.FormatHex (B (0x00, 0xFF, 0x80, 0x10)), "00 FF 80 10", "FormatHex: верхний регистр и дополнение");
            EqS (NbtHexModel.FormatHex (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF)), "AA BB CC DD EE FF",
                 "FormatHex: буквы A..F в ВЕРХНЕМ регистре");

            EqS (NbtHexModel.FormatHex (B (0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F)),
                 "00 01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F",
                 "FormatHex: ЭТАЛОННАЯ строка из 16 байт 00..0F");

            string t15 = NbtHexModel.FormatHex (Build (15));
            EqI (CountChar (t15, '\n'), 0, "FormatHex(15 байт): переводов строк нет");
            EqI (CountChar (t15, ' '), 14, "FormatHex(15 байт): ровно 14 разделителей-пробелов");
            EqI (t15.Length, 44, "FormatHex(15 байт): длина текста 44 символа");

            string t16 = NbtHexModel.FormatHex (Build (16));
            EqI (CountChar (t16, '\n'), 0, "FormatHex(16 байт): ОДНА строка, переводов нет (граница 16/17)");
            EqI (CountChar (t16, ' '), 15, "FormatHex(16 байт): 15 пробелов");
            EqI (t16.Length, 47, "FormatHex(16 байт): длина текста 47 символов");

            string t17 = NbtHexModel.FormatHex (Build (17));
            EqI (CountChar (t17, '\n'), 1, "FormatHex(17 байт): ровно один перевод строки");
            EqI (t17.Split ('\n').Length, 2, "FormatHex(17 байт): две строки");
            EqI (t17.Split ('\n')[0].Length, 47, "FormatHex(17 байт): первая строка — 16 байт (47 символов)");
            EqI (t17.Split ('\n')[1].Length, 2, "FormatHex(17 байт): вторая строка — 1 байт (2 символа)");

            string t256 = NbtHexModel.FormatHex (Build (256));
            EqI (CountChar (t256, '\n'), 15, "FormatHex(256 байт): 15 переводов = 16 строк");
            EqI (t256.Split ('\n').Length, 16, "FormatHex(256 байт): 16 строк");
            bool allFull = true;
            foreach (string line in t256.Split ('\n'))
                if (line.Length != 47)
                    allFull = false;
            Check (allFull, "FormatHex(256 байт): ВСЕ строки полные (по 16 байт, 47 символов)");

            string t4096 = NbtHexModel.FormatHex (Build (4096));
            EqI (CountChar (t4096, '\n'), 255, "FormatHex(4096 байт): 255 переводов = 256 строк");
            EqI (t4096.Split ('\n').Length, 256, "FormatHex(4096 байт): 256 строк");
            EqI (t4096.Length, 256 * 47 + 255, "FormatHex(4096 байт): общая длина текста");

            // пустой массив не даёт и ведущего, и замыкающего перевода
            EqI (CountChar (NbtHexModel.FormatHex (B (0x01)), '\n'), 0, "FormatHex(1 байт): перевода нет");
            Check (!NbtHexModel.FormatHex (Build (17)).EndsWith ("\n", StringComparison.Ordinal),
                   "FormatHex не добавляет замыкающий перевод строки");
            Check (!NbtHexModel.FormatHex (Build (17)).StartsWith ("\n", StringComparison.Ordinal),
                   "FormatHex не добавляет ведущий перевод строки");

            // культура процесса на вывод не влияет (X2 + InvariantCulture)
            string saveCulture = CultureInfo.CurrentCulture.Name;
            try {
                CultureInfo.CurrentCulture = new CultureInfo ("ru-RU");
                EqS (NbtHexModel.FormatHex (B (0x0A, 0xFF)), "0A FF", "FormatHex инвариантен к культуре ru-RU");
                CultureInfo.CurrentCulture = new CultureInfo ("de-DE");
                EqS (NbtHexModel.FormatHex (B (0x0A, 0xFF)), "0A FF", "FormatHex инвариантен к культуре de-DE");
                EqS (NbtHexModel.FormatHex (B (0x0A, 0xFF)), NbtHexModel.FormatHex (B (0x0A, 0xFF)),
                     "FormatHex даёт идентичный текст при разной культуре");
            } catch (Exception e) {
                Check (false, "смена культуры в проверке FormatHex: " + e.GetType ().Name);
            } finally {
                try {
                    CultureInfo.CurrentCulture = new CultureInfo (saveCulture);
                } catch (Exception) {
                }
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  3. Round-trip FormatHex -> TryParseHexPairs
        // ------------------------------------------------------------------

        private static void RoundTripChecks ()
        {
            Console.WriteLine ("--- 3. round-trip FormatHex -> TryParseHexPairs (0/1/15/16/17/256/4096) ---");

            int[] sizes = new int[] { 0, 1, 15, 16, 17, 256, 4096 };
            foreach (int n in sizes) {
                byte[] src = Build (n);
                string text = NbtHexModel.FormatHex (src);

                byte[] parsed;
                string error;
                bool ok = NbtHexModel.TryParseHexPairs (text, out parsed, out error);

                EqB (ok, true, "round-trip " + Num (n) + " байт: разбор успешен");
                Check (error == null, "round-trip " + Num (n) + " байт: ошибки нет");
                Check (parsed != null, "round-trip " + Num (n) + " байт: массив не null");
                EqI (parsed == null ? -1 : parsed.Length, n, "round-trip " + Num (n) + " байт: длина сохранена");
                BytesEq (parsed, src, "round-trip " + Num (n) + " байт: байты совпадают побайтово");
            }

            byte[] all = new byte[256];
            for (int i = 0; i < 256; i++)
                all[i] = (byte) i;

            byte[] back;
            string err;
            Check (NbtHexModel.TryParseHexPairs (NbtHexModel.FormatHex (all), out back, out err),
                   "round-trip полного набора 0..255: разбор успешен");
            BytesEq (back, all, "round-trip полного набора: все значения 0x00..0xFF восстановлены");

            Check (NbtHexModel.TryParseHexPairs ("aa bb cc", out back, out err), "строчные буквы на входе приняты");
            BytesEq (back, new int[] { 0xAA, 0xBB, 0xCC }, "строчные буквы = те же байты");
            Check (NbtHexModel.TryParseHexPairs ("AA BB CC", out back, out err), "заглавные буквы приняты");
            BytesEq (back, new int[] { 0xAA, 0xBB, 0xCC }, "заглавные = идентичный результат строчным");
            Check (NbtHexModel.TryParseHexPairs ("aA bC Cd", out back, out err), "смешанный регистр принят");
            BytesEq (back, new int[] { 0xAA, 0xBC, 0xCD }, "смешанный регистр = те же байты");
            EqI (HexOf (B (0xAA, 0xBB, 0xCC)).Length, 8, "HexOf: пары через пробел (8 символов на 3 байта)");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  4. TryParseHexPairs: позитивы (зафиксировано ФАКТИЧЕСКОЕ перенесённое поведение)
        // ------------------------------------------------------------------

        private static void ParsePositiveChecks ()
        {
            Console.WriteLine ("--- 4. TryParseHexPairs: позитивы разбора (ФАКТИЧЕСКОЕ поведение кодека) ---");

            byte[] parsed;
            string error;

            Check (NbtHexModel.TryParseHexPairs ("", out parsed, out error), "пустой вход: успех");
            EqI (parsed == null ? -1 : parsed.Length, 0, "пустой вход: 0 байт");
            Check (parsed != null && parsed.Length == 0, "пустой вход: массив из 0 байт, а не null");

            Check (NbtHexModel.TryParseHexPairs (null, out parsed, out error), "null-вход: успех (трактуется как пустая строка)");
            EqI (parsed == null ? -1 : parsed.Length, 0, "null-вход: 0 байт");

            Check (NbtHexModel.TryParseHexPairs ("   ", out parsed, out error), "только пробелы: успех");
            EqI (parsed == null ? -1 : parsed.Length, 0, "только пробелы: 0 байт");

            Check (NbtHexModel.TryParseHexPairs ("\n\n\r\n \t", out parsed, out error), "только переводы строк и табы: успех");
            EqI (parsed == null ? -1 : parsed.Length, 0, "только переводы строк и табы: 0 байт");

            // одиночный разряд легален — читается как 0x0..0xF (перенесённое поведение, а не «нечётность»)
            Check (NbtHexModel.TryParseHexPairs ("A", out parsed, out error), "одиночный разряд 'A': принят");
            BytesEq (parsed, new int[] { 0x0A }, "одиночный 'A' = 0x0A (младший разряд)");
            Check (NbtHexModel.TryParseHexPairs ("0", out parsed, out error), "одиночный '0': принят");
            BytesEq (parsed, new int[] { 0x00 }, "одиночный '0' = 0x00");
            Check (NbtHexModel.TryParseHexPairs ("f", out parsed, out error), "одиночный 'f': принят");
            BytesEq (parsed, new int[] { 0x0F }, "одиночный 'f' = 0x0F");
            Check (NbtHexModel.TryParseHexPairs ("1 2 3", out parsed, out error), "три одиночных разряда: приняты");
            BytesEq (parsed, new int[] { 0x01, 0x02, 0x03 }, "три одиночных разряда = 01 02 03 (НЕ 0x12 и 0x03->0x30)");

            Check (NbtHexModel.TryParseHexPairs ("  AA   BB\tCC\r\nDD  ", out parsed, out error),
                   "лишние пробелы, таб и CRLF: приняты");
            BytesEq (parsed, new int[] { 0xAA, 0xBB, 0xCC, 0xDD }, "лишние пробелы, таб и CRLF = AA BB CC DD");

            Check (NbtHexModel.TryParseHexPairs ("AA\nBB\nCC", out parsed, out error), "перевод строки как разделитель: принят");
            BytesEq (parsed, new int[] { 0xAA, 0xBB, 0xCC }, "перевод строки даёт те же байты, что пробел");

            Check (NbtHexModel.TryParseHexPairs ("AA,BB,CC", out parsed, out error), "запятая как разделитель: принята");
            BytesEq (parsed, new int[] { 0xAA, 0xBB, 0xCC }, "запятая = AA BB CC (нужно скриптовому входу nbte-act)");
            Check (NbtHexModel.TryParseHexPairs ("AA, BB , CC", out parsed, out error), "смешанные запятая и пробел: приняты");
            BytesEq (parsed, new int[] { 0xAA, 0xBB, 0xCC }, "смешанные запятая и пробел = те же байты");
            Check (NbtHexModel.TryParseHexPairs ("AA,,BB", out parsed, out error), "пустые токены между запятыми игнорируются");
            BytesEq (parsed, new int[] { 0xAA, 0xBB }, "пустые токены не дают лишних байт");

            Check (NbtHexModel.TryParseHexPairs ("AA\fBB\vCC", out parsed, out error), "разделители \\f и \\v приняты (перенесённый набор замкнут)");
            BytesEq (parsed, new int[] { 0xAA, 0xBB, 0xCC }, "\\f и \\v = AA BB CC");

            byte[] src = Build (33);
            Check (NbtHexModel.TryParseHexPairs (NbtHexModel.FormatHex (src), out parsed, out error),
                   "текст формы (16+16+1 байт) разбирается");
            BytesEq (parsed, src, "текст формы даёт побайтово те же данные");

            Check (NbtHexModel.TryParseHexPairs ("01 02 03 04 05 06 07 08", out parsed, out error), "8 пар приняты");
            EqI (parsed.Length, 8, "8 пар = 8 байт");
            Check (NbtHexModel.ValidateElementSize (parsed.Length, 4), "8 байт годны для per=4");

            // ЭТАЛОН: канонический текст из 8 байт тега S8-сцены
            Check (NbtHexModel.TryParseHexPairs ("AA BB CC DD EE FF 01 02", out parsed, out error),
                   "ЭТАЛОННЫЙ текст формы (8 байт) разобран");
            BytesEq (parsed, new int[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02 }, "ЭТАЛОННЫЙ текст даёт ЭТАЛОННЫЕ байты");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  5. TryParseHexPairs: негативы — ЗАФИКСИРОВАНО ФАКТИЧЕСКОЕ поведение
        // ------------------------------------------------------------------

        private static void ParseNegativeChecks ()
        {
            Console.WriteLine ("--- 5. TryParseHexPairs: негативы (ЗАФИКСИРОВАНО фактическое поведение, а не «как должно быть») ---");

            byte[] parsed;
            string error;

            // Отказ по длине токена: токен длиннее 2 символов → HexError БЕЗ суффикса. Префикс `0x`
            // НЕ понимается, десятичное число НЕ раскладывается на пары: это ПОВЕДЕНИЕ НЕ МЕНЯЕМ
            // (на него опираются `nbte-act edit:…` и смоук на устройстве).
            EqB (NbtHexModel.TryParseHexPairs ("0x12", out parsed, out error), false, "негатив `0x12`: отказ (токен из 4 символов)");
            EqS (error, NbtHexModel.HexError, "негатив `0x12`: ошибка = HexError без суффикса (сработала проверка длины токена)");
            Check (parsed == null, "негатив `0x12`: out-массив НЕ присвоен (null)");

            EqB (NbtHexModel.TryParseHexPairs ("1234", out parsed, out error), false,
                 "негатив `1234`: отказ — это ОДИН токен из 4 символов, а не пары 12 и 34");
            EqS (error, NbtHexModel.HexError, "негатив `1234`: ошибка = HexError");
            Check (parsed == null, "негатив `1234`: out-массив = null");

            EqB (NbtHexModel.TryParseHexPairs ("12 34", out parsed, out error), true,
                 "контроль рядом: `12 34` — ДВЕ пары, то есть отказ `1234` именно про отсутствие разделителя");
            BytesEq (parsed, new int[] { 0x12, 0x34 }, "`12 34` = 0x12 0x34");

            EqB (NbtHexModel.TryParseHexPairs ("ABC", out parsed, out error), false, "негатив `ABC`: отказ (токен из 3 символов)");
            EqS (error, NbtHexModel.HexError, "негатив `ABC`: ошибка = HexError");

            EqB (NbtHexModel.TryParseHexPairs ("g0", out parsed, out error), false, "негатив `g0`: отказ (не-16-ричный символ)");
            EqS (error, NbtHexModel.HexError + " (bad token: g0)", "негатив `g0`: текст ошибки перечисляет плохой токен");
            Check (parsed == null, "негатив `g0`: out-массив = null");

            EqB (NbtHexModel.TryParseHexPairs ("-1", out parsed, out error), false, "негатив `-1`: отрицательное значение отвергнуто");
            EqS (error, NbtHexModel.HexError + " (bad token: -1)", "негатив `-1`: плохой токен `-1`");

            EqB (NbtHexModel.TryParseHexPairs ("1,2,-3", out parsed, out error), false, "негатив `1,2,-3`: отказ на токене `-3`");
            EqS (error, NbtHexModel.HexError + " (bad token: -3)", "негатив `1,2,-3`: плохой токен `-3`");

            EqB (NbtHexModel.TryParseHexPairs ("12 3 g", out parsed, out error), false, "негатив `12 3 g`: отказ");
            EqS (error, NbtHexModel.HexError + " (bad token: g)", "негатив `12 3 g`: плохой токен `g`");

            EqB (NbtHexModel.TryParseHexPairs ("0x", out parsed, out error), false, "негатив `0x`: отказ (символ `x` не 16-ричный)");
            EqS (error, NbtHexModel.HexError + " (bad token: 0x)", "негатив `0x`: плохой токен `0x`");

            EqB (NbtHexModel.TryParseHexPairs ("GG", out parsed, out error), false, "негатив `GG`: отказ");
            Check (error != null && error.StartsWith (NbtHexModel.HexError, StringComparison.Ordinal),
                   "любая ошибка разбора начинается с HexError (единый понятный префикс)");

            EqB (NbtHexModel.TryParseHexPairs ("AA BB!", out parsed, out error), false, "негатив `AA BB!`: отказ");
            EqS (error, NbtHexModel.HexError, "негатив `AA BB!`: отказ по длине токена (3 символа), суффикса нет");

            EqB (NbtHexModel.TryParseHexPairs ("AA;BB", out parsed, out error), false,
                 "негатив `AA;BB`: точка с запятой НЕ является разделителем (перенесённый набор замкнут)");
            EqS (error, NbtHexModel.HexError, "негатив `AA;BB`: один токен из 5 символов → HexError");

            EqB (NbtHexModel.TryParseHexPairs ("AA.BB", out parsed, out error), false, "негатив `AA.BB`: точка НЕ разделитель");

            EqB (NbtHexModel.TryParseHexPairs ("+5", out parsed, out error), false, "негатив `+5`: отказ (знак не 16-ричный)");
            EqS (error, NbtHexModel.HexError + " (bad token: +5)", "негатив `+5`: плохой токен `+5`");

            EqB (NbtHexModel.TryParseHexPairs ("\u0663", out parsed, out error), false,
                 "негатив `\\u0663` (арабская цифра): отказ — разбор строго ASCII, без культуры");
            EqS (error, NbtHexModel.HexError + " (bad token: \u0663)", "негатив `\\u0663`: плохой токен = сам символ");

            EqB (NbtHexModel.TryParseHexPairs ("1\u0663", out parsed, out error), false, "негатив `1\\u0663`: смешанный токен отвергнут");

            // «нечётное число nibble-символов» отдельным классом отказа НЕ является:
            // одиночные разряды легальны, поэтому факт фиксируется явно.
            EqB (NbtHexModel.TryParseHexPairs ("A", out parsed, out error), true,
                 "фиксация: нечётное число 16-ричных символов — НЕ отказ кодека (одиночные разряды легальны)");
            EqI (parsed.Length, 1, "фиксация: `A` даёт РОВНО 1 байт");
            EqB (NbtHexModel.TryParseHexPairs ("12 3", out parsed, out error), true, "фиксация: `12 3` — 2 байта, не отказ");
            BytesEq (parsed, new int[] { 0x12, 0x03 }, "фиксация: `12 3` = 12 03");
            EqB (NbtHexModel.TryParseHexPairs ("1", out parsed, out error), true, "фиксация: `1` (нечётное число символов) принято");
            BytesEq (parsed, new int[] { 0x01 }, "фиксация: `1` = 0x01");

            // при отказе данные не мутируются: partial-вход не отдаётся частично
            EqB (NbtHexModel.TryParseHexPairs ("AA BB zz", out parsed, out error), false, "негатив `AA BB zz`: отказ");
            Check (parsed == null, "отказ НЕ возвращает уже разобранный префикс (данные либо полные, либо null)");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  6. ValidateElementSize
        // ------------------------------------------------------------------

        private static void ValidateChecks ()
        {
            Console.WriteLine ("--- 6. ValidateElementSize: кратность размеру элемента (per=1/2/4/8) ---");

            int[] counts = new int[] { 0, 1, 2, 3, 8, 12, 13, 16, 24, 25 };
            int[] pers = new int[] { 1, 2, 4, 8 };

            // ожидание = условие обработчика S8 (`per > 1 && count % per != 0` → отказ)
            for (int c = 0; c < counts.Length; c++) {
                for (int p = 0; p < pers.Length; p++) {
                    bool expected = (counts[c] % pers[p]) == 0;
                    EqB (NbtHexModel.ValidateElementSize (counts[c], pers[p]), expected,
                         "ValidateElementSize(" + Num (counts[c]) + ", per=" + Num (pers[p]) + ")");
                }
            }

            EqB (NbtHexModel.ValidateElementSize (0, 1), true, "0 байт годны для per=1 (пустой тег легален)");
            EqB (NbtHexModel.ValidateElementSize (0, 4), true, "0 байт годны для per=4 (пустой массив легален)");
            EqB (NbtHexModel.ValidateElementSize (0, 8), true, "0 байт годны для per=8");
            EqB (NbtHexModel.ValidateElementSize (-1, 4), false, "отрицательная длина → отказ");
            EqB (NbtHexModel.ValidateElementSize (-1, 1), false, "отрицательная длина → отказ и при per=1");
            EqB (NbtHexModel.ValidateElementSize (6, 3), true, "per=3 (нестандартный) тоже подчиняется кратности");
            EqB (NbtHexModel.ValidateElementSize (5, 3), false, "per=3: 5 байт не годны");
            EqB (NbtHexModel.ValidateElementSize (13, 4), false, "легаси-«хвост»: 13 байт для per=4 не годны");
            EqB (NbtHexModel.ValidateElementSize (25, 8), false, "25 байт для per=8 не годны (тот же отказ, что в обработчике)");
            EqB (NbtHexModel.ValidateElementSize (24, 8), true, "24 байта для per=8 годны");
            EqB (NbtHexModel.ValidateElementSize (3, 0), true, "per=0 нормализуется в 1 → кратность всегда выполняется");
            EqB (NbtHexModel.ValidateElementSize (3, -4), true, "per=-4 нормализуется в 1 → кратность всегда выполняется");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  7. HexDocument: каретка, якорь, выделение, клампы
        // ------------------------------------------------------------------

        private static void CaretChecks ()
        {
            Console.WriteLine ("--- 7. HexDocument: каретка, якорь, выделение, клампы ---");

            NbtHexModel.HexDocument d = new NbtHexModel.HexDocument ();
            EqI (d.Length, 0, "пустой документ: Length = 0");
            EqI (d.Caret, 0, "пустой документ: Caret = 0");
            EqI (d.Anchor, 0, "пустой документ: Anchor = 0");
            EqI (d.SelectionLength, 0, "пустой документ: выделение пусто");
            EqB (d.HasSelection, false, "пустой документ: HasSelection = false");
            EqI (d.BytesPerElement, 1, "пустой документ: BytesPerElement = 1 по умолчанию");
            EqB (d.Overwrite, false, "по умолчанию режим insert, а не overwrite");
            EqB (d.HasPendingNibble, false, "недождданного разряда нет");
            EqI (d.PendingNibble, 0, "PendingNibble без ожидания = 0");
            Check (d.ToArray () != null && d.ToArray ().Length == 0, "ToArray() пустого документа — массив из 0 байт, а не null");

            byte[] src = B (0xAA, 0xBB, 0xCC, 0xDD);
            NbtHexModel.HexDocument c = new NbtHexModel.HexDocument (src);
            EqI (c.Length, 4, "документ из 4 байт: Length = 4");
            EqI (c.Caret, 0, "документ из 4 байт: Caret = 0 после загрузки");
            BytesEq (c.ToArray (), src, "документ загружен побайтово");

            src[0] = 0x00;
            EqI (BAt (c, 0), 0xAA, "конструктор КОПИРУЕТ вход: правка исходного массива не меняет документ");

            byte[] orig = B (0x10, 0x20);
            NbtHexModel.HexDocument c2 = new NbtHexModel.HexDocument (orig);
            c2.SetByte (0, 0x99);
            EqI (orig[0], 0x10, "правка документа не трогает исходный массив");

            EqI (new NbtHexModel.HexDocument (null, 4).BytesPerElement, 4, "HexDocument(null, per=4): per сохранён, данные пустые");
            EqI (new NbtHexModel.HexDocument (null, 4).Length, 0, "HexDocument(null, …): Length = 0");
            EqI (new NbtHexModel.HexDocument (B (0x01)).BytesPerElement, 1, "конструктор без per: BytesPerElement = 1");
            EqI (new NbtHexModel.HexDocument (B (0x01), 0).BytesPerElement, 1, "per=0 → 1 в документе");
            EqI (new NbtHexModel.HexDocument (B (0x01), -5).BytesPerElement, 1, "per=-5 → 1 в документе");
            EqI (new NbtHexModel.HexDocument (B (0x01), 2).BytesPerElement, 2, "per=2 сохранён");
            EqI (new NbtHexModel.HexDocument (B (0x01), 8).BytesPerElement, 8, "per=8 сохранён");

            NbtHexModel.HexDocument e = new NbtHexModel.HexDocument (B (0x01, 0x02, 0x03, 0x04, 0x05));
            e.SetCaret (3);
            EqI (e.Caret, 3, "SetCaret(3): каретка 3");
            EqI (e.Anchor, 3, "SetCaret(3): выделение сброшено (Anchor = Caret)");

            e.SetCaret (999);
            EqI (e.Caret, 5, "SetCaret(999): кламп в Length");
            EqI (e.Anchor, 5, "SetCaret(999): якорь тоже клампован");

            e.SetCaret (-4);
            EqI (e.Caret, 0, "SetCaret(-4): кламп в 0");
            EqI (e.Anchor, 0, "SetCaret(-4): якорь = 0");

            e.SetCaret (5);
            e.MoveCaret (-3);
            EqI (e.Caret, 2, "MoveCaret(-3) от 5 даёт 2");
            e.MoveCaret (-10);
            EqI (e.Caret, 0, "MoveCaret(-10): кламп в 0");
            e.MoveCaret (100);
            EqI (e.Caret, 5, "MoveCaret(+100): кламп в Length");
            EqI (e.Anchor, e.Caret, "после MoveCaret выделение сброшено");

            e.SelectAll ();
            EqI (e.Anchor, 0, "SelectAll: Anchor = 0");
            EqI (e.Caret, 5, "SelectAll: Caret = Length");
            EqI (e.SelectionLength, 5, "SelectAll: SelectionLength = 5");
            EqB (e.HasSelection, true, "SelectAll: HasSelection = true");

            int start, end;
            e.SelectedRange (out start, out end);
            EqI (start, 0, "SelectAll: SelectedRange.start = 0");
            EqI (end, 5, "SelectAll: SelectedRange.end = 5");

            e.ClearSelection ();
            EqI (e.Anchor, e.Caret, "ClearSelection: Anchor = Caret");
            EqI (e.Caret, 5, "ClearSelection: каретка НЕ двигается (осталась в Length)");
            EqI (e.SelectionLength, 0, "ClearSelection: выделение пусто");

            e.SetSelection (4, 1);
            EqI (e.Anchor, 4, "SetSelection(4,1): Anchor = 4");
            EqI (e.Caret, 1, "SetSelection(4,1): Caret = 1");
            EqI (e.SelectionLength, 3, "обратное выделение: длина 3");
            e.SelectedRange (out start, out end);
            EqI (start, 1, "обратное выделение: start = min = 1");
            EqI (end, 4, "обратное выделение: end = max = 4");

            e.SetSelection (-5, 99);
            EqI (e.Anchor, 0, "SetSelection(-5,99): Anchor клампован в 0");
            EqI (e.Caret, 5, "SetSelection(-5,99): Caret клампован в Length");

            NbtHexModel.HexDocument empty = new NbtHexModel.HexDocument ();
            empty.SelectAll ();
            EqI (empty.SelectionLength, 0, "SelectAll на пустом документе: выделение пусто");
            EqI (empty.Caret, 0, "SelectAll на пустом документе: Caret = 0");
            empty.SetCaret (7);
            EqI (empty.Caret, 0, "SetCaret(7) на пустом документе: кламп в 0");
            empty.SelectedRange (out start, out end);
            EqI (start, 0, "пустой документ: SelectedRange.start = 0");
            EqI (end, 0, "пустой документ: SelectedRange.end = 0");
            empty.MoveCaret (-1);
            EqI (empty.Caret, 0, "пустой документ: MoveCaret(-1) остаётся 0");

            NbtHexModel.HexDocument p = new NbtHexModel.HexDocument (B (0xAA, 0xBB));
            p.TypingNibble ('4');
            EqB (p.HasPendingNibble, true, "до смены позиции разряд в ожидании");
            p.SetCaret (0);
            EqB (p.HasPendingNibble, false, "SetCaret снимает недождданный разряд");
            p.TypingNibble ('4');
            p.MoveCaret (1);
            EqB (p.HasPendingNibble, false, "MoveCaret снимает недождданный разряд");
            p.TypingNibble ('4');
            p.SelectAll ();
            EqB (p.HasPendingNibble, false, "SelectAll снимает недождданный разряд");
            p.SetSelection (0, 2);
            EqB (p.HasPendingNibble, false, "SetSelection снимает недождданный разряд");
            BytesEq (p.ToArray (), new int[] { 0xAA, 0xBB }, "смена позиции и выделение НЕ меняли буфер");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  8. HexDocument: ввод шестнадцатеричного разряда
        // ------------------------------------------------------------------

        private static void TypingChecks ()
        {
            Console.WriteLine ("--- 8. HexDocument: TypingNibble (insert и overwrite, ожидание разряда) ---");

            NbtHexModel.HexDocument d = new NbtHexModel.HexDocument ();

            EqB (d.TypingNibble ('g'), false, "не-16-ричный символ `g` отвергнут");
            EqB (d.TypingNibble (' '), false, "пробел отвергнут");
            EqB (d.TypingNibble (','), false, "запятая отвергнута");
            EqB (d.TypingNibble ('-'), false, "`-` отвергнут");
            EqB (d.TypingNibble ('\u0410'), false, "кириллическая `А` отвергнута");
            EqI (d.Length, 0, "отвергнутые символы не изменили буфер");
            EqB (d.HasPendingNibble, false, "отвергнутый символ не ставит разряд в ожидание");

            EqB (d.TypingNibble ('0'), true, "первый разряд `0` принят");
            EqB (d.HasPendingNibble, true, "после первого разряда есть ожидание");
            EqI (d.PendingNibble, 0x00, "PendingNibble = 0 для `0`");
            EqI (d.Length, 0, "первый разряд НЕ меняет буфер (байт ещё не собран)");
            EqI (d.Caret, 0, "первый разряд НЕ двигает каретку");

            EqB (d.TypingNibble ('F'), true, "второй разряд `F` принят");
            EqB (d.HasPendingNibble, false, "второй разряд завершил байт: ожидания нет");
            EqI (d.Length, 1, "первый байт появился: Length = 1");
            EqI (BAt (d, 0), 0x0F, "`0`+`F` = 0x0F");
            EqI (d.Caret, 1, "insert-режим: каретка сдвинута за вставленный байт");
            EqI (d.Anchor, d.Caret, "insert-режим: выделение сброшено");

            EqB (d.TypingNibble ('F'), true, "третий разряд `F` начал новый байт");
            EqI (d.PendingNibble, 0x0F, "PendingNibble = 0x0F для `F`");
            EqB (d.TypingNibble ('0'), true, "четвёртый разряд `0` завершил второй байт");
            EqI (d.Length, 2, "второй байт вставлен: Length = 2");
            EqI (BAt (d, 1), 0xF0, "`F`+`0` = 0xF0");
            EqI (d.Caret, 2, "каретка в конце");
            BytesEq (d.ToArray (), new int[] { 0x0F, 0xF0 }, "последовательность `0 F F 0` = байты 0F F0");

            NbtHexModel.HexDocument m = new NbtHexModel.HexDocument (B (0xAA, 0xBB));
            m.SetCaret (1);
            m.TypingNibble ('1');
            m.TypingNibble ('2');
            BytesEq (m.ToArray (), new int[] { 0xAA, 0x12, 0xBB }, "вставка в середину: AA [12] BB");
            EqI (m.Caret, 2, "после вставки в середину каретка за вставленным байтом");
            EqI (m.Length, 3, "длина выросла на 1");

            NbtHexModel.HexDocument s = new NbtHexModel.HexDocument ();
            s.TypingNibble ('1');
            s.TypingNibble ('2');
            s.TypingNibble ('3');
            EqI (s.Length, 1, "после `1`,`2`,`3` — ОДИН готовый байт плюс ожидание");
            EqB (s.HasPendingNibble, true, "третий разряд снова в ожидании");
            BytesEq (s.ToArray (), new int[] { 0x12 }, "готовый байт = 0x12");
            s.TypingNibble ('4');
            BytesEq (s.ToArray (), new int[] { 0x12, 0x34 }, "`3`,`4` добили второй байт 0x34");

            NbtHexModel.HexDocument o = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC));
            o.Overwrite = true;
            EqB (o.Overwrite, true, "режим overwrite включён");
            o.SetCaret (0);
            o.TypingNibble ('0');
            o.TypingNibble ('F');
            BytesEq (o.ToArray (), new int[] { 0x0F, 0xBB, 0xCC }, "overwrite: байт ПОД кареткой заменён целиком (длина не выросла)");
            EqI (o.Length, 3, "overwrite: длина не изменилась");
            EqI (o.Caret, 1, "overwrite: каретка сдвинута на 1");

            o.SetCaret (1);
            o.TypingNibble ('D');
            o.TypingNibble ('D');
            BytesEq (o.ToArray (), new int[] { 0x0F, 0xDD, 0xCC }, "overwrite: 0xDD заменило второй байт");

            o.SetCaret (3);
            o.TypingNibble ('7');
            o.TypingNibble ('7');
            BytesEq (o.ToArray (), new int[] { 0x0F, 0xDD, 0xCC, 0x77 }, "overwrite на конце документа: байт дописан в конец");
            EqI (o.Caret, 4, "overwrite на конце: каретка за новым байтом");
            EqI (o.Length, 4, "overwrite на конце: длина выросла");

            EqB (o.HasPendingNibble, false, "после завершённого байта ожидания нет");
            o.TypingNibble ('9');
            EqB (o.HasPendingNibble, true, "разряд в ожидании");
            o.Overwrite = false;
            EqB (o.HasPendingNibble, false, "смена режима снимает недождданный разряд");
            EqI (o.Length, 4, "смена режима не изменила буфер");

            NbtHexModel.HexDocument sel = new NbtHexModel.HexDocument (B (0x11, 0x22, 0x33, 0x44));
            sel.SetSelection (0, 4);
            EqI (sel.SelectionLength, 4, "выделен весь документ");
            EqB (sel.TypingNibble ('A'), true, "первый разряд по выделению принят");
            EqI (sel.Length, 4, "пока только ожидание: выделение НЕ снято, буфер цел");
            EqB (sel.TypingNibble ('A'), true, "второй разряд завершил байт");
            BytesEq (sel.ToArray (), new int[] { 0xAA }, "ввод по выделению: 4 байта заменены одним 0xAA");
            EqI (sel.Caret, 1, "после ввода по выделению каретка за новым байтом");
            EqI (sel.SelectionLength, 0, "выделение сброшено");

            NbtHexModel.HexDocument part = new NbtHexModel.HexDocument (B (0x11, 0x22, 0x33, 0x44));
            part.SetSelection (3, 1);
            part.TypingNibble ('0');
            part.TypingNibble ('0');
            BytesEq (part.ToArray (), new int[] { 0x11, 0x00, 0x44 }, "ввод по обратному частичному выделению: 22 33 → 00");

            // ввод с нуля в пустой документ даёт ровно один байт на пару разрядов
            NbtHexModel.HexDocument f = new NbtHexModel.HexDocument ();
            f.TypingNibble ('a');
            f.TypingNibble ('f');
            EqI (f.Length, 1, "пустой документ + пара разрядов = 1 байт");
            EqI (BAt (f, 0), 0xAF, "`a`+`f` = 0xAF (регистр не важен)");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  9. HexDocument: Backspace и Delete
        // ------------------------------------------------------------------

        private static void EditingChecks ()
        {
            Console.WriteLine ("--- 9. HexDocument: Backspace и Delete (концы, выделение, недождданный разряд) ---");

            NbtHexModel.HexDocument e = new NbtHexModel.HexDocument ();
            e.Backspace ();
            EqI (e.Length, 0, "Backspace в пустом документе: ничего не произошло");
            EqI (e.Caret, 0, "Backspace в пустом документе: каретка 0");
            e.Delete ();
            EqI (e.Length, 0, "Delete в пустом документе: ничего не произошло");
            EqI (e.Caret, 0, "Delete в пустом документе: каретка 0");

            NbtHexModel.HexDocument d = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC));
            d.SetCaret (0);
            d.Backspace ();
            BytesEq (d.ToArray (), new int[] { 0xAA, 0xBB, 0xCC }, "Backspace на каретке 0: ничего не удалено");
            EqI (d.Caret, 0, "Backspace на каретке 0: каретка осталась 0");

            d.SetCaret (3);
            d.Backspace ();
            BytesEq (d.ToArray (), new int[] { 0xAA, 0xBB }, "Backspace в конце: удалён ПОСЛЕДНИЙ байт");
            EqI (d.Caret, 2, "Backspace: каретка сдвинута назад");
            EqI (d.Anchor, d.Caret, "Backspace: выделение сброшено");

            d.SetCaret (1);
            d.Backspace ();
            BytesEq (d.ToArray (), new int[] { 0xBB }, "Backspace удаляет байт ПЕРЕД кареткой, а не под ней");
            EqI (d.Caret, 0, "каретка на 0 после удаления");

            NbtHexModel.HexDocument f = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC));
            f.SetCaret (3);
            f.Delete ();
            BytesEq (f.ToArray (), new int[] { 0xAA, 0xBB, 0xCC }, "Delete на конце документа: ничего не удалено");
            EqI (f.Caret, 3, "Delete на конце: каретка не изменилась");

            f.SetCaret (0);
            f.Delete ();
            BytesEq (f.ToArray (), new int[] { 0xBB, 0xCC }, "Delete удаляет байт ПОД кареткой");
            EqI (f.Caret, 0, "Delete: каретка не двигается");

            f.SetCaret (1);
            f.Delete ();
            BytesEq (f.ToArray (), new int[] { 0xBB }, "Delete в середине: убран 0xCC");
            EqI (f.Length, 1, "итоговая длина после Delete в середине");

            NbtHexModel.HexDocument s = new NbtHexModel.HexDocument (B (0x11, 0x22, 0x33, 0x44, 0x55));
            s.SetSelection (1, 4);
            s.Backspace ();
            BytesEq (s.ToArray (), new int[] { 0x11, 0x55 }, "Backspace по выделению: выделенные байты сняты");
            EqI (s.Caret, 1, "Backspace по выделению: каретка на начале снятого диапазона");
            EqI (s.SelectionLength, 0, "Backspace по выделению: выделение сброшено");

            s.SetSelection (0, 2);
            s.Delete ();
            BytesEq (s.ToArray (), new int[0], "Delete по выделению [0,2) снял ОБА байта (диапазон end exclusive)");
            EqI (s.Length, 0, "после Delete по выделению [0,2) документ пуст");
            EqI (s.Caret, 0, "Delete по выделению: каретка = 0");

            NbtHexModel.HexDocument rev = new NbtHexModel.HexDocument (B (0x11, 0x22, 0x33));
            rev.SetSelection (3, 1);
            rev.Backspace ();
            BytesEq (rev.ToArray (), new int[] { 0x11 }, "обратное выделение [1,3) удаляется так же (снят хвост 22 33)");

            NbtHexModel.HexDocument all = new NbtHexModel.HexDocument (B (0x11, 0x22, 0x33));
            all.SelectAll ();
            all.Delete ();
            EqI (all.Length, 0, "Delete по всего выделенному документу: буфер пуст");
            EqI (all.Caret, 0, "после такого удаления каретка в 0");

            NbtHexModel.HexDocument p = new NbtHexModel.HexDocument (B (0xAA, 0xBB));
            p.SetCaret (0);
            p.TypingNibble ('4');
            p.Backspace ();
            EqB (p.HasPendingNibble, false, "Backspace снял недождданный разряд");
            BytesEq (p.ToArray (), new int[] { 0xAA, 0xBB }, "Backspace при ожидании НЕ удалил байт");
            EqI (p.Caret, 0, "Backspace при ожидании не двигает каретку");

            p.TypingNibble ('9');
            p.Delete ();
            EqB (p.HasPendingNibble, false, "Delete снял недождданный разряд");
            BytesEq (p.ToArray (), new int[] { 0xAA, 0xBB }, "Delete при ожидании НЕ удалил байт");

            p.Backspace ();
            BytesEq (p.ToArray (), new int[] { 0xAA, 0xBB }, "каретка 0: байта перед ней нет, удаление не сработало");
            p.SetCaret (1);
            p.Backspace ();
            BytesEq (p.ToArray (), new int[] { 0xBB }, "Backspace после снятия разряда удалил байт перед кареткой");
            EqI (p.Length, 1, "итоговая длина после удалений");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  10. HexDocument: GetByte/SetByte и пакетные операции
        // ------------------------------------------------------------------

        private static void BulkChecks ()
        {
            Console.WriteLine ("--- 10. HexDocument: GetByte/SetByte, InsertBytes, ReplaceSelection, ReplaceAll, ToArray ---");

            NbtHexModel.HexDocument d = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC));

            Check (d.GetByte (0).HasValue, "GetByte(0) внутри диапазона");
            EqI (d.GetByte (0).Value, 0xAA, "GetByte(0) = 0xAA");
            EqI (BAt (d, 2), 0xCC, "GetByte(2) = 0xCC");
            Check (d.GetByte (3) == null, "GetByte(3) вне диапазона → null");
            Check (d.GetByte (-1) == null, "GetByte(-1) → null");

            EqB (d.SetByte (0, 0x00), true, "SetByte в границах — true");
            EqI (BAt (d, 0), 0x00, "SetByte записал значение");
            EqB (d.SetByte (3, 0x01), false, "SetByte за концом — false");
            EqB (d.SetByte (-1, 0x01), false, "SetByte с отрицательным индексом — false");
            EqI (d.Length, 3, "SetByte не меняет длину");
            EqI (d.Caret, 0, "SetByte не двигает каретку");
            EqI (d.SelectionLength, 0, "SetByte не трогает выделение");
            d.SetCaret (2);
            d.SetByte (1, 0x77);
            BytesEq (d.ToArray (), new int[] { 0x00, 0x77, 0xCC }, "SetByte меняет ровно указанный байт");
            EqI (d.Caret, 2, "SetByte не двигает каретку и после SetCaret");

            NbtHexModel.HexDocument i = new NbtHexModel.HexDocument (B (0x01, 0x06));
            i.SetCaret (1);
            i.InsertBytes (B (0x02, 0x03, 0x04, 0x05));
            BytesEq (i.ToArray (), new int[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 }, "InsertBytes вставил 4 байта в середину");
            EqI (i.Caret, 5, "InsertBytes: каретка за вставленными байтами");
            EqI (i.SelectionLength, 0, "InsertBytes: выделение сброшено");
            EqI (i.Length, 6, "InsertBytes: длина выросла на 4");

            i.InsertBytes (null);
            EqI (i.Length, 6, "InsertBytes(null) — no-op");
            i.InsertBytes (new byte[0]);
            EqI (i.Length, 6, "InsertBytes(пустого массива) — no-op");

            i.SetSelection (0, 3);
            i.InsertBytes (B (0xEE));
            EqI (i.Length, 7, "InsertBytes при выделении НЕ удаляет выделенные байты");
            BytesEq (i.ToArray (), new int[] { 0x01, 0x02, 0x03, 0xEE, 0x04, 0x05, 0x06 },
                     "InsertBytes вставляет в позицию КАРЕТКИ (SetSelection(0,3) ставит каретку в 3), а не в начало выделения");

            NbtHexModel.HexDocument r = new NbtHexModel.HexDocument (B (0x01, 0x02, 0x03, 0x04));
            r.SetSelection (1, 3);
            r.ReplaceSelection (B (0xAA, 0xBB, 0xCC));
            BytesEq (r.ToArray (), new int[] { 0x01, 0xAA, 0xBB, 0xCC, 0x04 }, "ReplaceSelection заменил 2 байта тремя");
            EqI (r.Caret, 4, "ReplaceSelection: каретка за новыми байтами");
            EqI (r.SelectionLength, 0, "ReplaceSelection: выделение сброшено");
            EqI (r.Length, 5, "ReplaceSelection: длина = 5");

            r.SetSelection (1, 4);
            r.ReplaceSelection (new byte[0]);
            BytesEq (r.ToArray (), new int[] { 0x01, 0x04 }, "ReplaceSelection(пусто) снимает весь диапазон [1,4) (AA BB CC)");

            r.SetCaret (1);
            r.ReplaceSelection (B (0x99));
            BytesEq (r.ToArray (), new int[] { 0x01, 0x99, 0x04 }, "ReplaceSelection без выделения = вставка в каретку");

            NbtHexModel.HexDocument a = new NbtHexModel.HexDocument (B (0x01, 0x02, 0x03));
            a.SetCaret (1);
            a.TypingNibble ('F');
            a.ReplaceAll (B (0xAA, 0xBB));
            BytesEq (a.ToArray (), new int[] { 0xAA, 0xBB }, "ReplaceAll полностью заменил буфер");
            EqI (a.Length, 2, "ReplaceAll: длина = длина новых данных");
            EqI (a.Caret, 2, "ReplaceAll: каретка в КОНЦЕ (это значение и печатается в caret= у текстового пути)");
            EqI (a.Anchor, 2, "ReplaceAll: якорь совпал с кареткой");
            EqB (a.HasPendingNibble, false, "ReplaceAll снимает недождданный разряд");
            EqI (a.SelectionLength, 0, "ReplaceAll: выделения нет");

            a.ReplaceAll (null);
            EqI (a.Length, 0, "ReplaceAll(null) очистил документ");
            EqI (a.Caret, 0, "ReplaceAll(null): каретка 0");
            EqI (a.SelectionLength, 0, "ReplaceAll(null): выделения нет");
            EqI (a.RowCount, 0, "ReplaceAll(null): строк 0");

            NbtHexModel.HexDocument t = new NbtHexModel.HexDocument (B (0x11, 0x22));
            byte[] snap = t.ToArray ();
            snap[0] = 0xFF;
            EqI (BAt (t, 0), 0x11, "ToArray() возвращает КОПИЮ (правка снимка не трогает документ)");

            NbtHexModel.HexDocument h = new NbtHexModel.HexDocument (B (0x0A, 0xFF, 0x00));
            EqS (h.ToHexText (), "0A FF 00", "ToHexText() = канон кодека");
            h.SetCaret (0);
            h.TypingNibble ('7');
            h.TypingNibble ('7');
            EqS (h.ToHexText (), "77 0A FF 00", "ToHexText() отражает вставку в начало");

            byte[] parsed;
            string error;
            Check (NbtHexModel.TryParseHexPairs (h.ToHexText (), out parsed, out error), "документ → текст → разбор: успех");
            BytesEq (parsed, h.ToArray (), "документ проходит round-trip через кодек");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  11. Арифметика представления (16 байт в строке)
        // ------------------------------------------------------------------

        private static void RowMathChecks ()
        {
            Console.WriteLine ("--- 11. арифметика строк представления (RowCount/RowIndexOf/PositionOf/ClampViewport) ---");

            EqI (NbtHexModel.RowCount (0), 0, "RowCount(0 байт) = 0");
            EqI (NbtHexModel.RowCount (-5), 0, "RowCount(отрицательная длина) = 0");
            EqI (NbtHexModel.RowCount (1), 1, "RowCount(1) = 1");
            EqI (NbtHexModel.RowCount (15), 1, "RowCount(15) = 1");
            EqI (NbtHexModel.RowCount (16), 1, "RowCount(16) = 1 (ровно полная строка)");
            EqI (NbtHexModel.RowCount (17), 2, "RowCount(17) = 2");
            EqI (NbtHexModel.RowCount (31), 2, "RowCount(31) = 2");
            EqI (NbtHexModel.RowCount (32), 2, "RowCount(32) = 2");
            EqI (NbtHexModel.RowCount (300), 19, "RowCount(300) = 19");
            EqI (NbtHexModel.RowCount (4096), 256, "RowCount(4096) = 256");

            EqI (NbtHexModel.RowIndexOf (0), 0, "RowIndexOf(0) = 0");
            EqI (NbtHexModel.RowIndexOf (-4), 0, "RowIndexOf(отрицательная позиция) = 0");
            EqI (NbtHexModel.RowIndexOf (15), 0, "RowIndexOf(15) = 0");
            EqI (NbtHexModel.RowIndexOf (16), 1, "RowIndexOf(16) = 1");
            EqI (NbtHexModel.RowIndexOf (17), 1, "RowIndexOf(17) = 1");
            EqI (NbtHexModel.RowIndexOf (299), 18, "RowIndexOf(299) = 18");
            EqI (NbtHexModel.PositionOf (0, 0), 0, "PositionOf(0,0) = 0");
            EqI (NbtHexModel.PositionOf (0, 15), 15, "PositionOf(0,15) = 15");
            EqI (NbtHexModel.PositionOf (1, 0), 16, "PositionOf(1,0) = 16");
            EqI (NbtHexModel.PositionOf (18, 3), 291, "PositionOf(18,3) = 291");

            for (int n = 0; n <= 40; n++) {
                int rows = NbtHexModel.RowCount (n);
                bool ok = (long) rows * NbtHexModel.BytesPerRow >= n
                          && (rows == 0 || (rows - 1) * NbtHexModel.BytesPerRow < n);
                Check (ok, "RowCount(" + Num (n) + ") = " + Num (rows) + ": границы строк корректны");
            }

            NbtHexModel.HexDocument d300 = new NbtHexModel.HexDocument (Build (300));
            EqI (d300.RowCount, 19, "документ 300 байт: RowCount = 19");

            bool inRow = true;
            for (int pos = 0; pos < 300; pos++) {
                int row = d300.RowIndexOf (pos);
                int col = pos - row * NbtHexModel.BytesPerRow;
                if (row < 0 || row >= d300.RowCount || col < 0 || col >= NbtHexModel.BytesPerRow
                    || d300.PositionOf (row, col) != pos)
                    inRow = false;
            }
            Check (inRow, "все позиции 0..299: RowIndexOf/PositionOf согласованы (row*16+col = pos)");

            EqI (d300.PositionOf (18, 3), 291, "документ 300: PositionOf(18,3) = 291");
            EqI (d300.PositionOf (0, 0), 0, "документ 300: PositionOf(0,0) = 0");
            EqI (d300.PositionOf (18, 8), 296, "документ 300: PositionOf(18,8) = 296 (последняя неполная строка)");
            EqI (d300.PositionOf (18, 11), 299, "документ 300: PositionOf(18,11) = 299 — последний байт");
            EqI (d300.PositionOf (18, 15), 300, "документ 300: PositionOf(18,15) клампован в Length (ячеек 12..15 в последней строке нет)");
            EqI (d300.PositionOf (40, 0), 300, "документ 300: PositionOf(40,0) клампован в Length");
            EqI (d300.PositionOf (-2, 5), 0, "документ 300: PositionOf(-2,5) клампован в 0");

            EqI (d300.RowIndexOf (299), 18, "документ 300: RowIndexOf(299) = 18 (последняя строка)");
            EqI (d300.RowIndexOf (9999), 18, "документ 300: RowIndexOf(9999) клампован в последнюю строку");
            EqI (d300.RowIndexOf (-7), 0, "документ 300: RowIndexOf(-7) = 0");

            NbtHexModel.HexDocument d17 = new NbtHexModel.HexDocument (Build (17));
            EqI (d17.RowCount, 2, "документ 17 байт: RowCount = 2");
            EqI (d17.RowIndexOf (17), 1, "документ 17: RowIndexOf(17) = 1 (каретка в конце второй строки)");
            EqI (d17.RowIndexOf (16), 1, "документ 17: RowIndexOf(16) = 1");
            EqI (d17.RowIndexOf (0), 0, "документ 17: RowIndexOf(0) = 0");
            EqI (d17.PositionOf (1, 0), 16, "документ 17: PositionOf(1,0) = 16");
            EqI (d17.PositionOf (1, 1), 17, "документ 17: PositionOf(1,1) = 17 = Length (после единственной ячейки 2-й строки)");

            NbtHexModel.HexDocument d16 = new NbtHexModel.HexDocument (Build (16));
            EqI (d16.RowCount, 1, "документ 16 байт: RowCount = 1");
            EqI (d16.RowIndexOf (16), 0, "документ 16: RowIndexOf(16) клампован в 0 (строки после данных нет)");
            EqI (d16.CaretRow, 0, "документ 16: CaretRow при каретке 0 = 0");
            d16.SetCaret (16);
            EqI (d16.CaretRow, 0, "документ 16: каретка в конце → CaretRow = 0");
            EqI (d16.CaretColumn, 0, "документ 16: CaretColumn при каретке 16 = 0 (колонок 16 нет)");
            d16.SetCaret (3);
            EqI (d16.CaretColumn, 3, "каретка 3 → CaretColumn = 3");
            d17.SetCaret (17);
            EqI (d17.CaretRow, 1, "документ 17: каретка в конце → CaretRow = 1");
            EqI (d17.CaretColumn, 1, "документ 17: CaretColumn = 1");

            NbtHexModel.HexDocument d0 = new NbtHexModel.HexDocument ();
            EqI (d0.RowCount, 0, "пустой документ: RowCount = 0");
            EqI (d0.RowIndexOf (0), 0, "пустой документ: RowIndexOf(0) = 0");
            EqI (d0.PositionOf (0, 0), 0, "пустой документ: PositionOf(0,0) = 0");
            EqI (d0.CaretRow, 0, "пустой документ: CaretRow = 0");

            NbtHexModel.HexDocument d15 = new NbtHexModel.HexDocument (Build (15));
            EqI (d15.RowCount, 1, "документ 15 байт: RowCount = 1");
            EqI (d15.RowIndexOf (14), 0, "документ 15: RowIndexOf(14) = 0");
            NbtHexModel.HexDocument d1 = new NbtHexModel.HexDocument (Build (1));
            EqI (d1.RowCount, 1, "документ 1 байт: RowCount = 1");
            EqI (d1.PositionOf (0, 5), 1, "документ 1: PositionOf(0,5) клампован в Length");

            EqI (d300.ClampViewport (0, 5), 0, "viewport 300 байт, окно 5 строк: верх 0");
            EqI (d300.ClampViewport (14, 5), 14, "viewport: верх 14 допустим (19-5)");
            EqI (d300.ClampViewport (15, 5), 14, "viewport: верх 15 клампован в 14");
            EqI (d300.ClampViewport (999, 5), 14, "viewport: заведомо большой верх клампован в 14");
            EqI (d300.ClampViewport (-3, 5), 0, "viewport: отрицательный верх → 0");
            EqI (d300.ClampViewport (7, 0), 7, "viewport: visibleRows=0 трактуется как 1, верх 7 остаётся в допустимом диапазоне");
            EqI (d300.ClampViewport (7, -4), 7, "viewport: отрицательный visibleRows трактуется как 1");
            EqI (d300.ClampViewport (18, 1), 18, "viewport с одной строкой: нижняя строка 18 доступна");
            EqI (d300.ClampViewport (19, 1), 18, "viewport с одной строкой: 19 кламповано в 18");
            EqI (d300.ClampViewport (3, 19), 0, "viewport: окно равно числу строк → верх только 0");
            EqI (d300.ClampViewport (3, 25), 0, "viewport: окно больше документа → верх только 0");
            EqI (d16.ClampViewport (5, 5), 0, "документ 16 байт (1 строка): любой верх → 0");
            EqI (d0.ClampViewport (5, 5), 0, "пустой документ: ClampViewport = 0");
            EqI (d0.ClampViewport (-1, 1), 0, "пустой документ: отрицательный верх → 0");
            EqI (d17.ClampViewport (1, 1), 1, "документ 17 (2 строки), окно 1: верх 1 допустим");
            EqI (d17.ClampViewport (2, 1), 1, "документ 17: верх 2 клампован в 1");
            EqI (d17.ClampViewport (0, 2), 0, "документ 17: окно в 2 строки → верх 0");

            for (int n = 0; n <= 33; n++) {
                NbtHexModel.HexDocument x = new NbtHexModel.HexDocument (Build (n));
                Check (x.RowCount == NbtHexModel.RowCount (n), "RowCount документа " + Num (n) + " совпадает со статическим RowCount");
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  12. Интеграция с моделью: TAG_Byte_Array в level.dat
        // ------------------------------------------------------------------

        // ВЬЮ-сценарий правки (так его вызовет собственный View в S10b): Delete, набор разрядов с
        // проверкой поведения Backspace при ожидании, замена в overwrite, пакетная вставка, Backspace.
        private static void ApplyScenario (ByteArrayFormData data)
        {
            NbtHexModel.HexDocument doc = new NbtHexModel.HexDocument (data.Data,
                                                                       NbtHexModel.NormalizeElementSize (data.BytesPerElement));

            doc.SetCaret (0);
            doc.Delete ();                      // снят 0xAA
            doc.SetCaret (doc.Length);
            doc.TypingNibble ('9');             // только ожидание
            doc.Backspace ();                   // ожидание снято, байт НЕ удалён
            doc.TypingNibble ('9');
            doc.TypingNibble ('A');             // 0x9A в конец
            doc.Overwrite = true;
            doc.SetCaret (0);
            doc.TypingNibble ('0');
            doc.TypingNibble ('F');             // 0xBB → 0x0F
            doc.Overwrite = false;
            doc.InsertBytes (B (0x11, 0x22));   // вставка после 0x0F
            doc.Backspace ();                   // снят 0x22

            data.Data = doc.ToArray ();
            _capturedDoc = doc;
        }

        private static void ModelByteArrayChecks ()
        {
            Console.WriteLine ("--- 12. модель: TAG_Byte_Array в level.dat, правка через HexDocument, сохранение и перечитывание ---");

            string level = TempCopy (LevelRel, "");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom)");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            DataNode tagsRoot = TagsRoot (doc);
            Check (tagsRoot is TagCompoundDataNode, "тег-корень — compound (для level.dat это `Data`)");
            EqI (ChildCount (tagsRoot), 36, "исходный уровень: `Data` из 36 тегов (тот же эталон, что s7probe и смоук на AVD)");

            FormRegistry.CreateNode = delegate (CreateTagFormData f) {
                f.TagName = "probeHex";
                f.TagNode = new TagNodeByteArray (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02));
                return true;
            };

            tagsRoot.Expand ();
            EqB (tagsRoot.CanCreateTag (TagType.TAG_BYTE_ARRAY), true, "CanCreateTag(TAG_BYTE_ARRAY) = true для compound");
            EqB (tagsRoot.CreateNode (TagType.TAG_BYTE_ARRAY), true, "CreateNode(TAG_BYTE_ARRAY) выполнен");
            EqI (ChildCount (tagsRoot), 37, "после создания тега в `Data` стало 37 тегов");

            DataNode node = ChildByName (tagsRoot, "probeHex");
            Check (node is TagByteArrayDataNode, "созданный узел — TagByteArrayDataNode");
            if (node == null) {
                Console.WriteLine ();
                return;
            }

            EqS (node.NodePath, "/level.dat/Data/probeHex", "NodePath созданного тега");
            EqS (((TagDataNode) node).NodeName, "probeHex", "NodeName = probeHex");
            EqS (node.NodeDisplay, "probeHex: 8 bytes", "NodeDisplay до правки (префикс имени + длина массива)");

            // ЗОНД ссылается на net8.0-flavor модели (в нём определён `WINDOWS`, см. NBTModel.csproj),
            // поэтому `CanEditNode` у массивных тегов здесь TRUE — как и в net8.0-android-flavor'е, где
            // `ANDROID` определяет workload (`#if WINDOWS || ANDROID`, TagByteArrayDataNode.cs:17-24).
            // `MainActivity.EditNodeCore` (строки 1452-1475) всё равно вызывает `node.EditNode()`
            // напрямую, а сама правка невозможна без назначенного делегата FormRegistry.
            EqB (node.CanEditNode, true, "net8.0-flavor модели (WINDOWS определён): CanEditNode = true");
            EqB (node.EditNode (), false, "без назначенного делегата формы EditByteArray правка возвращает false (гейт FormRegistry)");
            EqS (node.NodeDisplay, "probeHex: 8 bytes", "неудачная правка БЕЗ делегата не изменила тег");

            _capturedDoc = null;
            FormRegistry.EditByteArray = delegate (ByteArrayFormData data) {
                Check (data != null && data.Data != null, "делегат модели получил DTO с данными");
                EqS (data.NodeName, "probeHex", "DTO NodeName = ИМЯ узла (не путь) — его печатает NBTE-HEX");
                EqI (data.BytesPerElement, 1, "DTO BytesPerElement = 1 для TAG_Byte_Array");
                BytesEq (data.Data, new int[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02 },
                        "делегат получил ровно байты тега (пересчёт как в TagDataNode.EditByteHexValue)");

                ApplyScenario (data);
                return true;
            };

            EqB (node.EditNode (), true, "EditNode() вернул true (правка принята)");
            Check (_capturedDoc != null, "документ правки доступен после EditNode");
            if (_capturedDoc != null) {
                EqI (_capturedDoc.BytesPerElement, 1, "документ: per = 1");
                EqB (_capturedDoc.HasPendingNibble, false, "документ на момент закрытия: недождданного разряда нет");
                EqI (_capturedDoc.Caret, 2, "документ: каретка там, где её оставил ВЬЮ-сценарий");
                EqI (_capturedDoc.SelectionLength, 0, "документ: выделения нет (sel=0 в логе)");
                EqI (_capturedDoc.Length, 9, "итоговая длина после сценария = 9 байт");
                BytesEq (_capturedDoc.ToArray (), ScenarioResult, "ЭТАЛОН байтов после сценария правки");
                EqB (_capturedDoc.Overwrite, false, "сценарий вернул документ в insert-режим");
            }

            byte[] expected = B (ScenarioResult);
            BytesEq (((TagDataNode) node).Tag.ToTagByteArray ().Data, expected, "тег в модели получил новые байты");
            EqS (node.NodeDisplay, "probeHex: 9 bytes", "NodeDisplay после правки (9 bytes)");
            EqB (node.IsModified, true, "узел помечен изменённым (EditByteHexValue ставит IsDataModified)");

            string shaBeforeCopy = Sha256 (level);
            doc.Save ();
            Check (File.Exists (level), "файл копии сохранён");
            string shaAfterSave = Sha256 (level);
            Check (shaBeforeCopy != shaAfterSave, "сохранение изменилo файл копии (sha ДО != sha ПОСЛЕ)");
            Check (shaAfterSave != LevelSha, "файл копии отличается от исходной фикстуры (запись доказана хешем)");
            long copySize = new FileInfo (level).Length;
            Console.WriteLine ("  размер сохранённой копии: " + Num (copySize) + " B (исходная фикстура 1140 B)");
            Check (copySize > 1000L && copySize < 100000L, "размер сохранённой копии правдоподобен (1140 B → " + Num (copySize) + " B)");

            NbtFileDataNode reread = NbtFileDataNode.TryCreateFrom (level);
            Check (reread != null, "сохранённая копия перечитана независимо");
            if (reread == null) {
                Console.WriteLine ();
                return;
            }

            DataNode root2 = TagsRoot (reread);
            EqI (ChildCount (root2), 37, "перечитанный `Data`: 37 тегов (новый тег записан в файл)");
            DataNode node2 = ChildByName (root2, "probeHex");
            Check (node2 is TagByteArrayDataNode, "перечитанный тег — TAG_Byte_Array");
            if (node2 == null) {
                Console.WriteLine ();
                return;
            }

            BytesEq (((TagDataNode) node2).Tag.ToTagByteArray ().Data, expected,
                     "содержимое массива в перечитанном ФАЙЛЕ = ЭТАЛОН (запись доказана перечитыванием)");
            EqI (((TagDataNode) node2).Tag.ToTagByteArray ().Length, 9, "длина массива в файле = 9");
            EqS (node2.NodeDisplay, "probeHex: 9 bytes", "NodeDisplay перечитанного тега");
            EqB (node2.IsModified, false, "перечитанный узел не помечен изменённым");

            // тот же результат даёт текстовый путь (то, что реально происходит в S8-обработчике)
            byte[] viaText;
            string textErr;
            Check (NbtHexModel.TryParseHexPairs (NbtHexModel.FormatHex (expected), out viaText, out textErr),
                   "эталонные байты проходят через текстовый кодекс формы");
            BytesEq (viaText, expected, "текстовый путь даёт те же байты, что HexDocument");

            NbtHexModel.HexDocument textDoc = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02), 1);
            textDoc.SetCaret (textDoc.Length);
            byte[] parsedText;
            string errText;
            Check (NbtHexModel.TryParseHexPairs ("0F 11 CC DD EE FF 01 02 9A", out parsedText, out errText),
                   "текст, введённый пользователем в форму, разобран");
            textDoc.ReplaceAll (parsedText);
            BytesEq (textDoc.ToArray (), expected, "текстовый путь через ReplaceAll даёт ЭТАЛОННЫЕ байты");
            EqI (textDoc.Caret, 9, "после принятия текста каретка = Length (это печатается в caret=)");
            EqI (textDoc.Length, 9, "длина после принятия текста = 9");

            FormRegistry.CreateNode = null;
            FormRegistry.EditByteArray = null;

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  13. Интеграция с моделью: per=2/4/8 и побайтовый порядок легаси BitConverter
        // ------------------------------------------------------------------

        private static void ModelArrayEndianChecks ()
        {
            Console.WriteLine ("--- 13. модель: TAG_Int_Array / TAG_Short_Array / TAG_Long_Array и порядок байт легаси BitConverter ---");

            EqB (BitConverter.IsLittleEndian, true, "среда прогона little-endian (x64): именно это фиксируют эталоны ниже");

            // ---- TAG_Int_Array (per = 4) ----
            string level = TempCopy (LevelRel, "intarr");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта (секция intarr)");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            DataNode tagsRoot = TagsRoot (doc);
            FormRegistry.CreateNode = delegate (CreateTagFormData f) {
                f.TagName = "probeInt";
                f.TagNode = new TagNodeIntArray (new int[] { 0x01020304, 0x0A0B0C0D });
                return true;
            };
            tagsRoot.Expand ();
            EqB (tagsRoot.CreateNode (TagType.TAG_INT_ARRAY), true, "CreateNode(TAG_INT_ARRAY) выполнен");

            DataNode node = ChildByName (tagsRoot, "probeInt");
            Check (node is TagIntArrayDataNode, "созданный узел — TagIntArrayDataNode");
            EqS (node == null ? null : node.NodeDisplay, "probeInt: 2 integers", "NodeDisplay = \"probeInt: 2 integers\"");

            _seenHex = null;
            _seenPer = 0;
            FormRegistry.EditByteArray = delegate (ByteArrayFormData data) {
                _seenPer = data.BytesPerElement;
                _seenHex = NbtHexModel.FormatHex (data.Data);
                EqI (data.Data.Length, 8, "TAG_Int_Array из 2 значений = 8 байт в DTO");

                byte[] parsed;
                string err;
                Check (NbtHexModel.TryParseHexPairs ("10 00 00 00 20 00 00 00", out parsed, out err),
                       "новый hex-текст разобран");
                Check (NbtHexModel.ValidateElementSize (parsed.Length, NbtHexModel.NormalizeElementSize (data.BytesPerElement)),
                       "кратность per=4 соблюдена");
                data.Data = parsed;
                return true;
            };

            EqB (node.EditNode (), true, "EditNode() для TAG_Int_Array выполнен");
            EqI (_seenPer, 4, "DTO BytesPerElement = 4 для TAG_Int_Array (TagDataNode.EditIntHexValue)");
            EqS (_seenHex, "04 03 02 01 0D 0C 0B 0A",
                 "ЛЕГАСИ-ПОРЯДОК: hex-представление = little-endian в памяти (BitConverter.GetBytes), а НЕ канонический big-endian файла");

            byte[] le = BitConverter.GetBytes (0x01020304);
            BytesEq (le, new int[] { 0x04, 0x03, 0x02, 0x01 }, "эталон BitConverter.GetBytes(0x01020304) = 04 03 02 01");
            EqS (NbtHexModel.FormatHex (le), "04 03 02 01", "тот же эталон в канонической форме кодека");
            EqI (BitConverter.ToInt32 (B (0x10, 0x00, 0x00, 0x00), 0), 16,
                 "текст `10 00 00 00` читается моделью как 16 (little-endian), а не как big-endian 0x10000000");
            Check (BitConverter.ToInt32 (B (0x10, 0x00, 0x00, 0x00), 0) != 0x10000000,
                   "особенность зафиксирована и НЕ «исправлена»: big-endian-трактовка дала бы другое число");

            EqI (((TagDataNode) node).Tag.ToTagIntArray ().Data.Length, 2, "модель пересобрала 2 значения из 8 байт");
            EqI (((TagDataNode) node).Tag.ToTagIntArray ().Data[0], 16, "первое значение = 16");
            EqI (((TagDataNode) node).Tag.ToTagIntArray ().Data[1], 32, "второе значение = 32");
            EqS (node.NodeDisplay, "probeInt: 2 integers", "NodeDisplay после правки не изменился по количеству");

            doc.Save ();
            NbtFileDataNode reread = NbtFileDataNode.TryCreateFrom (level);
            Check (reread != null, "сохранённая копия (intarr) перечитана");
            TagDataNode node2 = (reread == null) ? null : ChildByName (TagsRoot (reread), "probeInt") as TagDataNode;
            Check (node2 is TagIntArrayDataNode, "TAG_Int_Array перечитан из сохранённой копии");
            if (node2 != null) {
                EqI (node2.Tag.ToTagIntArray ().Data[0], 16, "в ФАЙЛЕ первое значение = 16 (writer Substrate big-endian, читатель согласован)");
                EqI (node2.Tag.ToTagIntArray ().Data[1], 32, "в ФАЙЛЕ второе значение = 32");
                EqI (node2.Tag.ToTagIntArray ().Data.Length, 2, "в ФАЙЛЕ ровно 2 значения");
            }

            FormRegistry.CreateNode = null;
            FormRegistry.EditByteArray = null;

            // ---- «хвост» неполного элемента: легаси-семантика модели (молча отбрасывается) ----
            string level2 = TempCopy (LevelRel, "tail");
            NbtFileDataNode docT = NbtFileDataNode.TryCreateFrom (level2);
            Check (docT != null, "копия level.dat открыта (секция tail)");
            if (docT != null) {
                DataNode rootT = TagsRoot (docT);
                FormRegistry.CreateNode = delegate (CreateTagFormData f) {
                    f.TagName = "probeTail";
                    f.TagNode = new TagNodeIntArray (new int[] { 7, 8 });
                    return true;
                };
                rootT.Expand ();
                Check (rootT.CreateNode (TagType.TAG_INT_ARRAY), "создан TAG_Int_Array для проверки хвоста");
                TagDataNode tail = ChildByName (rootT, "probeTail") as TagDataNode;
                Check (tail != null, "узел probeTail найден");

                FormRegistry.EditByteArray = delegate (ByteArrayFormData data) {
                    data.Data = B (0x01, 0x02, 0x03, 0x04, 0x05, 0x06);   // 6 байт при per=4
                    return true;
                };
                Check (tail.EditNode (), "EditNode() для «некратного» хвоста выполнен (модель не отказывает)");
                EqI (tail.Tag.ToTagIntArray ().Data.Length, 1,
                     "ЛЕГАСИ: 6 байт при per=4 → ОДНО значение, хвост 05 06 отброшен молча (TagDataNode.cs:413)");
                EqI (tail.Tag.ToTagIntArray ().Data[0], BitConverter.ToInt32 (B (0x01, 0x02, 0x03, 0x04), 0),
                     "оставленное значение = первый int в little-endian");
                EqB (NbtHexModel.ValidateElementSize (6, 4), false, "наш слой такой ввод НЕ пропустил бы (2 байта не потерялись бы тихо)");

                FormRegistry.CreateNode = null;
                FormRegistry.EditByteArray = null;
            }

            // ---- TAG_Short_Array (per = 2) ----
            string level3 = TempCopy (LevelRel, "shortarr");
            NbtFileDataNode docS = NbtFileDataNode.TryCreateFrom (level3);
            Check (docS != null, "копия level.dat открыта (секция shortarr)");
            if (docS != null) {
                DataNode rootS = TagsRoot (docS);
                FormRegistry.CreateNode = delegate (CreateTagFormData f) {
                    f.TagName = "probeShort";
                    f.TagNode = new TagNodeShortArray (new short[] { 0x0102, 0x0304 });
                    return true;
                };
                rootS.Expand ();
                Check (rootS.CreateNode (TagType.TAG_SHORT_ARRAY), "создан TAG_Short_Array");
                TagDataNode sh = ChildByName (rootS, "probeShort") as TagDataNode;
                Check (sh is TagShortArrayDataNode, "узел — TagShortArrayDataNode");

                _seenHex = null;
                _seenPer = 0;
                FormRegistry.EditByteArray = delegate (ByteArrayFormData data) {
                    _seenPer = data.BytesPerElement;
                    _seenHex = NbtHexModel.FormatHex (data.Data);
                    data.Data = B (0x0A, 0x00, 0x14, 0x00);
                    return true;
                };
                Check (sh.EditNode (), "EditNode() для TAG_Short_Array выполнен");
                EqI (_seenPer, 2, "DTO BytesPerElement = 2 для TAG_Short_Array");
                EqS (_seenHex, "02 01 04 03", "ЛЕГАСИ-ПОРЯДОК для short: little-endian в hex-представлении");
                EqI (sh.Tag.ToTagShortArray ().Data[0], 10, "новое короткое значение = 10 (0A 00 little-endian)");
                EqI (sh.Tag.ToTagShortArray ().Data[1], 20, "второе короткое значение = 20");
                EqS (sh.NodeDisplay, "probeShort: 2 shorts", "NodeDisplay = \"probeShort: 2 shorts\"");

                docS.Save ();
                TagDataNode sh2 = ChildByName (TagsRoot (NbtFileDataNode.TryCreateFrom (level3)), "probeShort") as TagDataNode;
                Check (sh2 != null, "TAG_Short_Array перечитан из файла (тип 13 — расширение NBTExplorer, Substrate его читает)");
                if (sh2 != null) {
                    EqI (sh2.Tag.ToTagShortArray ().Data[0], 10, "в ФАЙЛЕ первое короткое значение = 10");
                    EqI (sh2.Tag.ToTagShortArray ().Data[1], 20, "в ФАЙЛЕ второе короткое значение = 20");
                }

                FormRegistry.CreateNode = null;
                FormRegistry.EditByteArray = null;
            }

            // ---- TAG_Long_Array (per = 8) ----
            string level4 = TempCopy (LevelRel, "longarr");
            NbtFileDataNode docL = NbtFileDataNode.TryCreateFrom (level4);
            Check (docL != null, "копия level.dat открыта (секция longarr)");
            if (docL != null) {
                DataNode rootL = TagsRoot (docL);
                FormRegistry.CreateNode = delegate (CreateTagFormData f) {
                    f.TagName = "probeLong";
                    f.TagNode = new TagNodeLongArray (new long[] { 0x0102030405060708L });
                    return true;
                };
                rootL.Expand ();
                Check (rootL.CreateNode (TagType.TAG_LONG_ARRAY), "создан TAG_Long_Array");
                TagDataNode ln = ChildByName (rootL, "probeLong") as TagDataNode;
                Check (ln is TagLongArrayDataNode, "узел — TagLongArrayDataNode");

                _seenHex = null;
                _seenPer = 0;
                FormRegistry.EditByteArray = delegate (ByteArrayFormData data) {
                    _seenPer = data.BytesPerElement;
                    _seenHex = NbtHexModel.FormatHex (data.Data);
                    data.Data = B (0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00);
                    return true;
                };
                Check (ln.EditNode (), "EditNode() для TAG_Long_Array выполнен");
                EqI (_seenPer, 8, "DTO BytesPerElement = 8 для TAG_Long_Array");
                EqS (_seenHex, "08 07 06 05 04 03 02 01", "ЛЕГАСИ-ПОРЯДОК для long: little-endian в hex-представлении");
                EqI (ln.Tag.ToTagLongArray ().Data.Length, 1, "пересобрано одно значение из 8 байт");
                EqL (ln.Tag.ToTagLongArray ().Data[0], 1L, "новое длинное значение = 1");
                EqS (ln.NodeDisplay, "probeLong: 1 long integers", "NodeDisplay = \"probeLong: 1 long integers\" (легаси-форма множественного числа)");
                EqB (NbtHexModel.ValidateElementSize (7, 8), false, "7 байт для per=8 были бы отвергнуты нашим слоем");
                EqB (NbtHexModel.ValidateElementSize (8, 8), true, "8 байт для per=8 годны");

                FormRegistry.CreateNode = null;
                FormRegistry.EditByteArray = null;
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  14. Формат logcat-строки HEX (печататель + регэксп)
        // ------------------------------------------------------------------

        private static void LogLineChecks ()
        {
            Console.WriteLine ("--- 14. формат logcat-строки HEX: печататель NbtProbeLog.Hex и регэксп HexRx ---");

            Log.Clear ();

            int before;
            string ok = Logged (delegate { NbtProbeLog.Hex ("probeHex", 9, 1, 9, 0, "ok"); }, out before);
            EqI (Log.Count - before, 1, "один вызов печатателя = РОВНО ОДНА строка лога");
            EqS (ok, "NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=ok", "ЭТАЛОН строки (result=ok)");
            EqS (Log.LastTag (), NbtProbeLog.Tag, "строка уходит в logcat с тегом NBTExplorer");
            RxOk (ok, NbtProbeLog.HexRx, "ЭТАЛОНная строка разбирается NbtProbeLog.HexRx");
            RxOk (ok, NbtProbeLog.HexPattern, "тот же шаблон доступен как строковая константа HexPattern");

            string cancel = Logged (delegate { NbtProbeLog.Hex ("probeHex", 8, 1, 8, 0, "cancel"); });
            EqS (cancel, "NBTE-HEX probeHex bytes=8 per=1 caret=8 sel=0 result=cancel", "ЭТАЛОН строки (result=cancel)");
            RxOk (cancel, NbtProbeLog.HexRx, "строка (cancel) разбирается HexRx");

            string fail = Logged (delegate { NbtProbeLog.Hex ("probeInt", 12, 4, 12, 0, "fail"); });
            EqS (fail, "NBTE-HEX probeInt bytes=12 per=4 caret=12 sel=0 result=fail", "ЭТАЛОН строки (result=fail, per=4)");
            RxOk (fail, NbtProbeLog.HexRx, "строка (fail) разбирается HexRx");

            // санитайз имени узла — как у строк S8/S9
            string spaced = Logged (delegate { NbtProbeLog.Hex ("my tag", 4, 1, 4, 0, "ok"); });
            EqS (spaced, "NBTE-HEX my_tag bytes=4 per=1 caret=4 sel=0 result=ok", "имя `my tag` → `my_tag` (пробел → `_`)");
            RxOk (spaced, NbtProbeLog.HexRx, "санитизированное имя по-прежнему разбирается HexRx");

            string empty = Logged (delegate { NbtProbeLog.Hex ("", 0, 1, 0, 0, "cancel"); });
            EqS (empty, "NBTE-HEX - bytes=0 per=1 caret=0 sel=0 result=cancel", "пустое имя → `-`");
            RxOk (empty, NbtProbeLog.HexRx, "строка с `-` разбирается HexRx");

            string nul = Logged (delegate { NbtProbeLog.Hex (null, 3, 2, 3, 0, "ok"); });
            EqS (nul, "NBTE-HEX - bytes=3 per=2 caret=3 sel=0 result=ok", "null-имя → `-`");

            string nl = Logged (delegate { NbtProbeLog.Hex ("line1\nline2", 1, 1, 1, 0, "ok"); });
            EqS (nl, "NBTE-HEX line1¶line2 bytes=1 per=1 caret=1 sel=0 result=ok", "перевод строки в имени → `¶`");
            RxOk (nl, NbtProbeLog.HexRx, "имя с `¶` разбирается HexRx (`\\S+`)");

            string tab = Logged (delegate { NbtProbeLog.Hex ("a\tb", 1, 1, 1, 0, "ok"); });
            EqS (tab, "NBTE-HEX a_b bytes=1 per=1 caret=1 sel=0 result=ok", "табуляция в имени → `_`");

            string cr = Logged (delegate { NbtProbeLog.Hex ("a\r\nb", 1, 1, 1, 0, "ok"); });
            EqS (cr, "NBTE-HEX a¶¶b bytes=1 per=1 caret=1 sel=0 result=ok", "CRLF в имени → два `¶` (перенесённое поведение Safe)");

            // каретка и выделение: формат готов к РЕАЛЬНЫМ значениям из S10b
            string withSel = Logged (delegate { NbtHexProbeSel (); });
            EqS (withSel, "NBTE-HEX probeHex bytes=16 per=2 caret=12 sel=6 result=ok",
                 "поля caret=/sel= допускают реальные значения будущего View без смены формата");
            RxOk (withSel, NbtProbeLog.HexRx, "строка с ненулевым sel разбирается HexRx");

            string big = Logged (delegate { NbtProbeLog.Hex ("probeBig", 4096, 8, 4096, 0, "ok"); });
            EqS (big, "NBTE-HEX probeBig bytes=4096 per=8 caret=4096 sel=0 result=ok",
                 "числа печатаются без разделителей разрядов (инвариантная культура)");
            RxOk (big, NbtProbeLog.HexRx, "строка с bytes=4096 разбирается HexRx");

            // ровно так печатает обработчик: документ + SetCaret(Length) → caret == bytes, sel == 0
            NbtHexModel.HexDocument docLog = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02), 1);
            docLog.SetCaret (docLog.Length);
            string handlerOk = Logged (delegate {
                NbtHexModel.HexDocument d = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02), 1);
                d.SetCaret (d.Length);
                byte[] parsed;
                string err;
                NbtHexModel.TryParseHexPairs ("0F 11 CC DD EE FF 01 02 9A", out parsed, out err);
                d.ReplaceAll (parsed);

                NbtProbeLog.Hex ("probeHex", d.Length, d.BytesPerElement, d.Caret, d.SelectionLength, "ok");
            });
            EqS (handlerOk, "NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=ok",
                 "ЭТАЛОН строки, которую напечатает обработчик при принятых 9 байтах");
            RxOk (handlerOk, NbtProbeLog.HexRx, "строка обработчика разбирается HexRx");

            string handlerCancel = Logged (delegate {
                NbtHexModel.HexDocument d = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02), 1);
                d.SetCaret (d.Length);

                NbtProbeLog.Hex ("probeHex", d.Length, d.BytesPerElement, d.Caret, d.SelectionLength, "cancel");
            });
            EqS (handlerCancel, "NBTE-HEX probeHex bytes=8 per=1 caret=8 sel=0 result=cancel",
                 "при отмене печатаются ИСХОДНЫЕ байты и каретка в конце исходного документа");
            RxOk (handlerCancel, NbtProbeLog.HexRx, "строка отмены разбирается HexRx");

            // пустой DTO (отказ «DTO отсутствует»): значения по умолчанию
            string nullDto = Logged (delegate {
                NbtHexModel.HexDocument d = new NbtHexModel.HexDocument (null, 1);

                NbtProbeLog.Hex (null, d.Length, d.BytesPerElement, d.Caret, d.SelectionLength, "fail");
            });
            EqS (nullDto, "NBTE-HEX - bytes=0 per=1 caret=0 sel=0 result=fail", "отказ «DTO null»: честные значения пустого документа");
            RxOk (nullDto, NbtProbeLog.HexRx, "строка отказа DTO разбирается HexRx");

            // строгость регэкспа
            RxNo ("NBTE-EDIT probeHex tagtype=TAG_BYTE_ARRAY result=ok", NbtProbeLog.HexPattern, "NBTE-EDIT не матчится HexRx");
            RxNo ("NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=banana", NbtProbeLog.HexPattern,
                  "неизвестный токен result= отвергается");
            RxNo ("NBTE-HEX probeHex bytes=9 per=1 sel=0 result=ok", NbtProbeLog.HexPattern, "пропуск поля caret= отвергается");
            RxNo ("NBTE-HEX probeHex bytes=9 per=1 caret=9 result=ok", NbtProbeLog.HexPattern, "пропуск поля sel= отвергается");
            RxNo ("NBTE-HEX  bytes=9 per=1 caret=9 sel=0 result=ok", NbtProbeLog.HexPattern, "пустое имя узла без `-` отвергается");
            RxNo ("NBTE-HEX probe hex bytes=9 per=1 caret=9 sel=0 result=ok", NbtProbeLog.HexPattern,
                  "несанитизированное имя с пробелом отвергается");
            RxNo ("NBTE-HEX probeHex bytes=-9 per=1 caret=9 sel=0 result=ok", NbtProbeLog.HexPattern,
                  "отрицательное bytes= отвергается (печататель таких значений не выдаёт)");
            RxNo ("NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=ok ", NbtProbeLog.HexPattern,
                  "замыкающий пробел отвергается (якорь $)");
            RxNo ("xNBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=ok", NbtProbeLog.HexPattern,
                  "что-то перед NBTE-HEX отвергается (якорь ^)");
            RxNo ("NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=ok extra=1", NbtProbeLog.HexPattern,
                  "лишнее поле после result= отвергается");
            RxNo ("NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=okx", NbtProbeLog.HexPattern,
                  "токен `okx` отвергается (регэксп матчит РОВНО печатаемое)");
            RxNo ("NBTE-HEX probeHex bytes=9, per=1 caret=9 sel=0 result=ok", NbtProbeLog.HexPattern,
                  "лишняя запятая в числе отвергается");
            RxNo ("NBTE-HEPTA probeHex bytes=9 per=1 caret=9 sel=0 result=ok", NbtProbeLog.HexPattern,
                  "похожий префикс NBTE-HEPTA отвергается (после NBTE-HEX обязателен пробел)");

            // новый формат не путается с прежними: чужие регэкспы HEX-строку не матчат
            RxNo (ok, NbtProbeLog.SearchRx, "HEX-строка не матчится SearchRx");
            RxNo (ok, NbtProbeLog.RulesRx, "HEX-строка не матчится RulesRx");
            RxNo (ok, NbtProbeLog.ReplaceRx, "HEX-строка не матчится ReplaceRx");
            RxNo (ok, NbtProbeLog.ReplaceAllRx, "HEX-строка не матчится ReplaceAllRx");
            RxNo (ok, NbtProbeLog.ReplSetRx, "HEX-строка не матчится ReplSetRx");
            RxNo (ok, @"^NBTE-HEX (\S+) bytes=(\d+) per=(\d+) caret=(\d+) result=(ok|cancel|fail)$",
                  "усечённый шаблон (без sel=) НЕ эквивалентен боевому — все поля обязательны");

            // ЛОВУШКА РЕГЭКСПА: в .NET `$` совпадает и перед ЗАМЫКАЮЩИМ переводом строки, поэтому
            // «clean»-проверка на отсутствие хвоста обязана сравнивать саму строку, а не только регэксп.
            RxOk ("NBTE-HEX probeHex bytes=9 per=1 caret=9 sel=0 result=ok\n", NbtProbeLog.HexPattern,
                  "$ совпадает и перед замыкающим \\n (известная семантика .NET — печатаемая строка перевода не содержит)");
            EqI (CountChar (ok, '\n'), 0, "печататель НЕ выдаёт переводов строки внутри HEX-строки");
            EqI (CountChar (ok, ' '), 6, "в HEX-строке ровно 6 разделительных пробелов (семь полей, структура фиксирована)");

            // прежние печататели не сломаны
            Log.Clear ();
            NbtProbeLog.Edit (null, "TAG_BYTE_ARRAY", "ok", null, "9 bytes");
            RxOk (Log.Last (), @"^NBTE-EDIT (\S+) tagtype=(\S+) result=(ok|cancel|fail)(?: error=(\S+))?(?: display=(\S+))?$",
                  "NBTE-EDIT (прежний формат S8) печатается без изменений");
            NbtProbeLog.Tree ("/level.dat", 71, 36, 2);
            RxOk (Log.Last (), @"^NBTE-TREE (.+) visible=(\d+) expanded=(\d+) maxDepth=(-?\d+)$", "NBTE-TREE не задет");
            EqI (Log.Count, 2, "два вызова прежних печатателей = две строки");

            Console.WriteLine ();
        }

        private static void NbtHexProbeSel ()
        {
            NbtProbeLog.Hex ("probeHex", 16, 2, 12, 6, "ok");
        }

        // ------------------------------------------------------------------
        //  15. Дисциплина исходников
        // ------------------------------------------------------------------

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 15. дисциплина исходников: чистота hex-слоя, переезд кодека, csproj без пакетов ---");

            string dir = Path.Combine (_repoRoot, "NBTExplorer.Android");
            string hex = Path.Combine (dir, "NbtHexModel.cs");
            string host = Path.Combine (dir, "AndroidFormHost.cs");
            string log = Path.Combine (dir, "NbtProbeLog.cs");
            string csproj = Path.Combine (dir, "NBTExplorer.Android.csproj");
            string probeCsproj = Path.Combine (_repoRoot, "scripts", "verify", "s10probe", "s10probe.csproj");

            foreach (string path in new string[] { hex, host, log, csproj, probeCsproj })
                Check (File.Exists (path), "файл найден для текстового контроля: " + Path.GetFileName (path));

            if (!File.Exists (hex) || !File.Exists (host) || !File.Exists (log)) {
                Console.WriteLine ();
                return;
            }

            string hexText = File.ReadAllText (hex);

            // (1) чистота слоя. НЕЙТРАЛИЗУЕМ только сам `namespace NBTExplorer.Android` — так названо
            // пространство имён проекта, и оно обязано совпадать с остальными файлами.
            string stripped = hexText.Replace ("NBTExplorer.Android", "");
            Check (!stripped.Contains ("Android."), "в NbtHexModel.cs нет обращений к привязке `Android.` (после снятия namespace проекта)");
            Check (!stripped.Contains ("using Android"), "в NbtHexModel.cs нет using Android…");
            Check (!hexText.Contains ("Mono.Android"), "в NbtHexModel.cs нет Mono.Android");
            Check (!stripped.Contains ("Java."), "в NbtHexModel.cs нет `Java.`");
            Check (!hexText.Contains ("System.Drawing"), "в NbtHexModel.cs нет System.Drawing");
            Check (!hexText.Contains ("System.Windows"), "в NbtHexModel.cs нет System.Windows");
            Check (!hexText.Contains ("NBTE-"), "в NbtHexModel.cs нет печатаемых NBTE-строк (лог — только в NbtProbeLog.cs)");
            EqI (CountNamespaceDecls (hexText), 1, "у hex-слоя ровно ОДНО объявление namespace (как у других файлов проекта)");
            Check (hexText.Contains ("internal static class NbtHexModel"), "NbtHexModel — internal static класс (согласовано с NbtProbeLog)");
            Check (hexText.Contains ("internal sealed class HexDocument"), "HexDocument — internal sealed класс");
            Check (hexText.Contains ("CultureInfo.InvariantCulture"), "форматирование идёт через CultureInfo.InvariantCulture");
            Check (!hexText.Contains ("Span<"), "нет Span-экзотиков (переносимость net8.0 и net8.0-android)");
            Check (!hexText.Contains ("stackalloc"), "нет stackalloc");
            Check (!hexText.Contains ("unsafe"), "нет unsafe-кода");
            Check (!hexText.Contains ("Console.Write"), "hex-слой ничего не печатает в консоль");
            Check (!hexText.Contains ("NbtProbeLog"), "hex-слой не обращается к печатателю (лог — обязанность вызывающей стороны)");
            EqI (CountOccurrences (hexText, "NBTE-HEX"), 0, "литерала формата лога в hex-слое нет");
            EqI (CountOccurrences (hexText, "BytesPerRow = 16"), 1, "константа BytesPerRow = 16 объявлена ровно один раз");
            Check (hexText.Contains ("using System;") && hexText.Contains ("using System.Collections.Generic;") && hexText.Contains ("using System.Text;"),
                   "в hex-слое подключены только BCL-пространства имён");

            // (2) печататель и регэксп живут в NbtProbeLog.cs
            string logText = File.ReadAllText (log);
            Check (logText.Contains ("NBTE-HEX"), "печататель HEX-строки находится в NbtProbeLog.cs");
            EqI (CountOccurrences (logText, "NBTE-HEX \" +"), 1, "литерал формата в печатающем коде встречается РОВНО ОДНАЖДЫ");
            Check (logText.Contains ("public static void Hex ("), "NbtProbeLog.Hex — публичный метод-печататель");
            Check (logText.Contains ("public static readonly Regex HexRx"), "HexRx — публичный readonly Regex (его же использует смоук)");
            Check (logText.Contains ("public const string HexPattern"), "HexPattern — строковая константа рядом с остальными регэкспами");
            Check (logText.Contains ("RegexOptions.CultureInvariant"), "регэксп компилируется без культуры");
            Check (logText.Contains ("NBTE-RULES") && logText.Contains ("NBTE-REPLSET") && logText.Contains ("NBTE-SAVE")
                   && logText.Contains ("NBTE-TREE"), "прежние форматы S6/S7/S8/S9 в NbtProbeLog.cs сохранены");
            Check (logText.Contains ("using System.Text.RegularExpressions;"), "NbtProbeLog подключает RegularExpressions");
            Check (NbtProbeLog.HexRx.ToString () == NbtProbeLog.HexPattern, "объект HexRx построен ровно из константы HexPattern (нет расхождения)");

            // (3) во всех остальных .cs проекта литерала формата НЕТ (единственный источник истины)
            string[] others = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            Check (others.Length >= 10, "в каталоге проекта найдено достаточно исходников (не меньше 10 .cs)");

            int scanned = 0;
            foreach (string path in others) {
                if (Path.GetFileName (path) == "NbtProbeLog.cs")
                    continue;

                scanned++;
                string text = File.ReadAllText (path);
                Check (!text.Contains ("NBTE-HEX"), "литерал формата не встречается в " + Path.GetFileName (path));
            }
            EqI (scanned, others.Length - 1, "все .cs проекта, кроме NbtProbeLog.cs, просканированы");
            Check (Array.IndexOf (others, hex) >= 0, "NbtHexModel.cs лежит в каталоге проекта (попадает в APK тем же glob'ом, что и остальные файлы)");

            // (4) кодек ПЕРЕЕХАЛ: локальных определений в AndroidFormHost.cs больше нет,
            //     остались только вызовы чистого слоя
            string hostText = File.ReadAllText (host);
            Check (!hostText.Contains ("static string FormatHex ("), "в AndroidFormHost.cs больше НЕТ определения FormatHex");
            Check (!hostText.Contains ("static bool TryParseHexPairs ("), "в AndroidFormHost.cs больше НЕТ определения TryParseHexPairs");
            Check (!hostText.Contains ("static int HexDigit ("), "в AndroidFormHost.cs больше НЕТ определения HexDigit");
            Check (!hostText.Contains ("const string HexSizeError"), "в AndroidFormHost.cs больше НЕТ локальной константы HexSizeError");
            Check (!hostText.Contains ("const string HexError"), "в AndroidFormHost.cs больше НЕТ локальной константы HexError");
            Check (!hostText.Contains ("CultureInfo"), "16-ричное форматирование уехало из AndroidFormHost.cs (нет и using System.Globalization)");
            Check (hostText.Contains ("NbtHexModel.FormatHex ("), "делегат формы вызывает NbtHexModel.FormatHex");
            Check (hostText.Contains ("NbtHexModel.TryParseHexPairs ("), "делегат формы вызывает NbtHexModel.TryParseHexPairs");
            Check (hostText.Contains ("NbtHexModel.HexSizeError"), "делегат формы использует NbtHexModel.HexSizeError");
            Check (hostText.Contains ("NbtHexModel.ValidateElementSize ("), "делегат формы использует NbtHexModel.ValidateElementSize");
            Check (hostText.Contains ("NbtHexModel.NormalizeElementSize ("), "делегат формы нормализует per тем же методом");
            Check (hostText.Contains ("NbtHexModel.HexDocument"), "форма работает с документом NbtHexModel.HexDocument");
            Check (hostText.Contains ("NbtProbeLog.Hex ("), "из AndroidFormHost.cs печатается HEX-строка");
            EqI (CountOccurrences (hostText, "NbtProbeLog.Hex ("), 1, "обращение к печатателю в AndroidFormHost.cs ОДНО (ровно одна строка на завершение формы)");
            Check (hostText.Contains ("LastOutcome = \"ok\"") && hostText.Contains ("LastOutcome = \"fail\""),
                   "ветки LastOutcome в обработчике сохранены");
            Check (hostText.Contains ("AllowFormRetry ()"), "повторный показ формы через AllowFormRetry сохранён");
            Check (hostText.Contains ("data.Data = parsed"), "присваивание data.Data сохранено (модель мутирует DTO на месте)");
            Check (hostText.Contains ("doc.SetCaret (doc.Length)"),
                   "ТЕКСТОВЫЙ путь (авто-режим `nbte-act`) позиционирует документ в конец: на его ветках caret= == bytes=, sel= == 0");
            Check (hostText.Contains ("doc.ReplaceAll (parsed)"),
                   "принятые данные ТЕКСТОВОГО пути идут через HexDocument.ReplaceAll (тот же документ, что и для лога)");
            EqI (CountOccurrences (hostText, "LogHexForm ("), 10,
                 "обёртка HEX-печати: одно определение + девять вызовов (DTO null, data.Data null; интерактив: "
                 + "отказ показа / отмена / ok; текстовый путь: cancel / отказ разбора / отказ кратности / ok)");

            // (5) csproj: никаких пакетов
            string androidCsproj = File.ReadAllText (csproj);
            Check (!androidCsproj.Contains ("<PackageReference"), "в NBTExplorer.Android.csproj нет ни одного PackageReference");
            Check (androidCsproj.Contains ("<ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная ссылка android-проекта — ProjectReference на NBTModel");
            Check (!androidCsproj.Contains ("NbtHexModel"), "новый файл подключается glob'ом SDK — в csproj правки не потребовались");
            Check (!androidCsproj.Contains ("<Compile Remove"), "в csproj нет исключений компиляции, которые могли бы выбить hex-слой из APK");

            string probeText = File.ReadAllText (probeCsproj);
            Check (!probeText.Contains ("<PackageReference"), "в s10probe.csproj нет PackageReference");
            Check (probeText.Contains ("<TargetFramework>net8.0</TargetFramework>"),
                   "s10probe — чистый net8.0 (сам факт компиляции production-файлов доказывает чистоту hex-слоя)");
            Check (probeText.Contains ("NbtHexModel.cs"), "s10probe подключает NbtHexModel.cs");
            Check (probeText.Contains ("NbtProbeLog.cs"), "s10probe подключает NbtProbeLog.cs");
            Check (probeText.Contains ("s8probe\\LogStub.cs"), "s10probe линкует заглушку Log.Info из s8probe");
            EqI (CountOccurrences (probeText, "<Compile Include="), 3, "у s10probe ровно три подключённых чужих исходника (ничего лишнего)");
            EqI (CountOccurrences (probeText, "<ProjectReference"), 1, "у s10probe ровно одна ProjectReference (NBTModel)");

            // (6) рефлексионное доказательство: hex-слой собран в самом зонде, привязки нет
            Assembly self = Assembly.GetExecutingAssembly ();
            Check (typeof (NbtHexModel).Assembly == self, "тип NbtHexModel пришёл из сборки зонда (net8.0), а не из android-артефакта");
            bool refsPlatform = false;
            foreach (AssemblyName an in self.GetReferencedAssemblies()) {
                if (an.Name == "Mono.Android" || an.Name == "Java.Interop" || an.Name == "System.Drawing")
                    refsPlatform = true;
            }
            Check (!refsPlatform, "сборка зонда НЕ ссылается на Mono.Android/Java.Interop/System.Drawing");
            Check (!self.FullName.Contains ("NBTExplorer.Android"), "сам зонд не является android-сборкой");

            string[] needDoc = new string[] {
                "Length", "Caret", "Anchor", "Overwrite", "BytesPerElement", "SelectionLength", "HasSelection",
                "HasPendingNibble", "PendingNibble", "MoveCaret", "SetCaret", "SelectAll", "ClearSelection",
                "SelectedRange", "SetByte", "GetByte", "TypingNibble", "Backspace", "Delete", "InsertBytes",
                "ReplaceSelection", "ReplaceAll", "ToArray", "RowCount", "RowIndexOf", "PositionOf", "ClampViewport",
                "CaretRow", "CaretColumn", "ToHexText",
            };
            foreach (string name in needDoc)
                Check (HasMember (typeof (NbtHexModel.HexDocument), name), "HexDocument." + name + " существует (состав ТЗ S10a покрыт полностью)");

            string[] needModel = new string[] { "FormatHex", "TryParseHexPairs", "ValidateElementSize", "NormalizeElementSize",
                                                "RowCount", "RowIndexOf", "PositionOf", "HexDigit", "HexError", "HexSizeError", "BytesPerRow" };
            foreach (string name in needModel)
                Check (HasMember (typeof (NbtHexModel), name), "NbtHexModel." + name + " существует");

            Console.WriteLine ();
        }

        // Число объявлений namespace в файле (строка начинается с `namespace`), в отличие от
        // вхождений самого имени пространства имён в комментариях.
        private static int CountNamespaceDecls (string text)
        {
            int n = 0;
            foreach (string line in text.Split ('\n')) {
                if (line.TrimStart ().StartsWith ("namespace ", StringComparison.Ordinal))
                    n++;
            }

            return n;
        }

        private static bool HasMember (Type t, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            if (t.GetProperty (name, flags) != null)
                return true;

            if (t.GetMethod (name, flags) != null)
                return true;

            return t.GetField (name, flags) != null;
        }

        // ------------------------------------------------------------------
        //  16. Интерактивный путь (фаза S10b): статус диалога и РЕАЛЬНЫЕ caret=/sel= в HEX-строке
        // ------------------------------------------------------------------

        private static void StatusAndRealCaretChecks ()
        {
            Console.WriteLine ("--- 16. контракт статуса hex-диалога и реальные caret=/sel= в HEX-строке (S10b) ---");

            Log.Clear ();

            // ---- формат статусной строки (его же сверяет координатор в uiautomator dump) ----
            NbtHexModel.HexDocument d0 = new NbtHexModel.HexDocument ();
            EqS (NbtHexModel.FormatStatus (d0), "len=0 per=1 caret=0 row=0 col=0 sel=0 mode=ins",
                 "пустой документ: ЭТАЛОН статусной строки");

            NbtHexModel.HexDocument nullDoc = null;
            EqS (NbtHexModel.FormatStatus (nullDoc), "len=0 per=1 caret=0 row=0 col=0 sel=0 mode=ins",
                 "null-документ печатается как пустой (статус не имеет права быть пустым)");

            NbtHexModel.HexDocument d8 = new NbtHexModel.HexDocument (B (0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01, 0x02), 1);
            EqS (NbtHexModel.FormatStatus (d8), "len=8 per=1 caret=0 row=0 col=0 sel=0 mode=ins",
                 "8 байт, каретка 0: каретка в начале НЕ сдвигается сама по себе");

            d8.SetCaret (3);
            EqS (NbtHexModel.FormatStatus (d8), "len=8 per=1 caret=3 row=0 col=3 sel=0 mode=ins", "каретка 3 → row=0 col=3");

            d8.SelectAll ();
            EqS (NbtHexModel.FormatStatus (d8), "len=8 per=1 caret=8 row=0 col=8 sel=8 mode=ins",
                 "SelectAll: каретка в конце, sel = длина, строка та же (8 байт - одна строка)");

            d8.Overwrite = true;
            EqS (NbtHexModel.FormatStatus (d8), "len=8 per=1 caret=8 row=0 col=8 sel=8 mode=ovr", "режим overwrite → mode=ovr");

            d8.Overwrite = false;
            EqS (NbtHexModel.FormatStatus (d8), "len=8 per=1 caret=8 row=0 col=8 sel=8 mode=ins", "обратное переключение → mode=ins");

            EqS (NbtHexModel.StatusModeInsert, "ins", "токен режима insert (смоук-контракт)");
            EqS (NbtHexModel.StatusModeOverwrite, "ovr", "токен режима overwrite (смоук-контракт)");

            NbtHexModel.HexDocument d300 = new NbtHexModel.HexDocument (Build (300), 4);
            d300.SetCaret (299);
            EqS (NbtHexModel.FormatStatus (d300), "len=300 per=4 caret=299 row=18 col=11 sel=0 mode=ins",
                 "300 байт per=4: каретка 299 → строка 18, колонка 11 (арифметика 16-байтовых строк)");

            d300.SetSelection (290, 300);
            EqS (NbtHexModel.FormatStatus (d300), "len=300 per=4 caret=300 row=18 col=12 sel=10 mode=ins",
                 "выделение 290..300: каретка на конце выделения, sel=10");

            d300.SetSelection (300, 290);
            EqS (NbtHexModel.FormatStatus (d300), "len=300 per=4 caret=290 row=18 col=2 sel=10 mode=ins",
                 "выделение обратно (anchor > caret): sel тот же, каретка на левом конце");

            string status = NbtHexModel.FormatStatus (d300);
            EqI (CountChar (status, ' '), 6, "в статусной строке ровно 6 разделительных пробелов (семь полей)");
            EqI (CountChar (status, '\n'), 0, "статусная строка без переводов строки (одноline TextView)");
            Check (!status.Contains ("  "), "между полями статусной строки ровно ОДИН пробел");
            Check (!status.Contains (","), "числа статусной строки без разделителей разрядов");
            Check (status.StartsWith ("len=", StringComparison.Ordinal), "статус начинается с поля len=");
            Check (status.Contains (" per=") && status.Contains (" caret=") && status.Contains (" row=")
                   && status.Contains (" col=") && status.Contains (" sel=") && status.Contains (" mode="),
                   "состав полей статуса: len/per/caret/row/col/sel/mode");

            // статус и геометрия согласованы: row/col == строка/колонка сетки для той же каретки
            bool statusMatchesGrid = true;
            int[] probeLens = new int[] { 0, 1, 15, 16, 17, 31, 32, 100, 300 };
            foreach (int len in probeLens) {
                NbtHexModel.HexDocument x = new NbtHexModel.HexDocument (Build (len), 1);

                for (int caret = 0; caret <= len; caret += 7) {
                    x.SetCaret (caret);
                    string s = NbtHexModel.FormatStatus (x);
                    string want = "len=" + Num (len) + " per=1 caret=" + Num (caret)
                                  + " row=" + Num (x.CaretRow) + " col=" + Num (x.CaretColumn) + " sel=0 mode=ins";

                    if (s != want)
                        statusMatchesGrid = false;
                }
            }
            Check (statusMatchesGrid, "row=/col= статуса совпадают с CaretRow/CaretColumn на длинах 0..300 (каретка по шагу 7)");

            // ---- интерактивный путь: HEX-строка несёт РЕАЛЬНЫЕ каретку и выделение ----
            // ровно так, как делает LogHexForm в AndroidFormHost: тот же документ, те же поля
            NbtHexModel.HexDocument inter = new NbtHexModel.HexDocument (B (0x10, 0x20, 0x30, 0x40, 0x50, 0x60), 1);
            inter.SetCaret (2);
            inter.TypingNibble ('A');
            inter.TypingNibble ('B');
            EqI (inter.Length, 7, "интерактивная вставка непарного байта: длина 6 -> 7");
            EqI (inter.Caret, 3, "интерактивная вставка сдвигает каретку за вставленным байтом (вставка в позицию 2)");
            BytesEq (inter.ToArray (), new int[] { 0x10, 0x20, 0xAB, 0x30, 0x40, 0x50, 0x60 }, "байты после вставки каретки");

            string okLine = Logged (delegate {
                NbtProbeLog.Hex ("probeHex", inter.Length, inter.BytesPerElement, inter.Caret, inter.SelectionLength, "ok");
            });
            EqS (okLine, "NBTE-HEX probeHex bytes=7 per=1 caret=3 sel=0 result=ok",
                 "при ok печатаются РЕАЛЬНЫЕ caret=/sel= из документа (каретка в середине, а не в конце)");
            RxOk (okLine, NbtProbeLog.HexRx, "строка интерактивного ok разбирается HexRx");
            Check (okLine.Contains ("caret=3") && !okLine.Contains ("caret=7"),
                   "интерактивный ok БОЛЬШЕ не обязан печатать caret == bytes");

            inter.SetSelection (1, 6);
            string cancelLine = Logged (delegate {
                NbtProbeLog.Hex ("probeHex", inter.Length, inter.BytesPerElement, inter.Caret, inter.SelectionLength, "cancel");
            });
            EqS (cancelLine, "NBTE-HEX probeHex bytes=7 per=1 caret=6 sel=5 result=cancel",
                 "при cancel печатается выделение таким, каким его оставил пользователь");
            RxOk (cancelLine, NbtProbeLog.HexRx, "строка отмены с ненулевым sel разбирается HexRx");
            EqI (inter.Length, 7, "отмена НЕ меняет буфер (правки до OK не применяются к модели)");

            inter.SetByte (0, 0xFF);
            string failLine = Logged (delegate {
                NbtProbeLog.Hex ("probeHex", inter.Length, inter.BytesPerElement, inter.Caret, inter.SelectionLength, "fail");
            });
            EqI (CountChar (failLine, ' '), 6, "HEX-строка по-прежнему из семи полей (формат не менялся)");
            RxOk (failLine, NbtProbeLog.HexRx, "строка отказа разбирается HexRx");

            // ТЕКСТОВЫЙ путь (авто-режим) остаётся «длина и ноль»: SetCaret(Length) + ReplaceAll
            NbtHexModel.HexDocument text = new NbtHexModel.HexDocument (B (0x10, 0x20, 0x30), 1);
            text.SetCaret (text.Length);
            byte[] parsed;
            string perr;
            Check (NbtHexModel.TryParseHexPairs ("AA BB CC DD", out parsed, out perr), "текстовый путь: разбор 4 байт");
            text.ReplaceAll (parsed);

            string textLine = Logged (delegate {
                NbtProbeLog.Hex ("probeHex", text.Length, text.BytesPerElement, text.Caret, text.SelectionLength, "ok");
            });
            EqS (textLine, "NBTE-HEX probeHex bytes=4 per=1 caret=4 sel=0 result=ok",
                 "ТЕКСТОВЫЙ путь авто-режима: caret= == bytes=, sel= == 0 (прежний контракт S10a сохранён)");
            RxOk (textLine, NbtProbeLog.HexRx, "строка текстового пути разбирается HexRx");

            // ровно одна строка на завершение: эмит из LogHexForm даёт один прирост счётчика
            int beforeLines = Log.Count;
            NbtProbeLog.Hex ("probeHex", text.Length, text.BytesPerElement, text.Caret, text.SelectionLength, "ok");
            EqI (Log.Count - beforeLines, 1, "LogHexForm-эмит = РОВНО ОДНА строка HEX-лога");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  17. Метрики представления HexLayout (фаза S10b): прямоугольники, хит-тест, прокрутка
        // ------------------------------------------------------------------

        // Эталонная конфигурация сетки (все явные ожидания секции посчитаны по ней):
        //   CellW=10, CellH=20, OffsetW=64, AsciiW=160, Padding=4, ViewW=400, ViewH=204
        //   HexLeft = 4+64 = 68;  HexRight = 68 + 16*10 = 228;  AsciiLeft = 228+4 = 232
        //   AsciiRight = 232+160 = 392;  VisibleRows = (204 - 2*4) / 20 = 9
        private const int LCw = 10;
        private const int LCh = 20;
        private const int LOff = 64;
        private const int LAscii = 160;
        private const int LPad = 4;
        private const int LViewW = 400;
        private const int LViewH = 204;

        private static NbtHexModel.HexLayout Lay (int byteLength)
        {
            return new NbtHexModel.HexLayout (LCw, LCh, LOff, LAscii, LPad, LViewW, LViewH, byteLength);
        }

        private static NbtHexModel.HexLayout Lay (int byteLength, int viewH)
        {
            return new NbtHexModel.HexLayout (LCw, LCh, LOff, LAscii, LPad, LViewW, viewH, byteLength);
        }

        private static NbtHexModel.HexLayout Lay (int byteLength, int viewH, int topRow)
        {
            return new NbtHexModel.HexLayout (LCw, LCh, LOff, LAscii, LPad, LViewW, viewH, byteLength, topRow);
        }

        private static void LayoutChecks ()
        {
            Console.WriteLine ("--- 17. метрики сетки HexLayout: прямоугольники ячеек, хит-тест касания, прокрутка окна ---");

            NbtHexModel.HexLayout a = Lay (300);

            // ---- константы, параметры и нормализация ----
            EqI (NbtHexModel.HexLayout.BytesPerRow, 16, "HexLayout.BytesPerRow = 16 (та же константа, что у кодека)");
            EqI (NbtHexModel.HexLayout.BytesPerRow, NbtHexModel.BytesPerRow, "BytesPerRow кодека и слоя представления совпадают");
            EqI (a.CellW, LCw, "CellW после нормализации");
            EqI (a.CellH, LCh, "CellH после нормализации");
            EqI (a.OffsetW, LOff, "OffsetW (колонка смещений)");
            EqI (a.AsciiW, LAscii, "AsciiW (ширина ASCII-колонки)");
            EqI (a.Padding, LPad, "Padding");
            EqI (a.ViewW, LViewW, "ViewW");
            EqI (a.ViewH, LViewH, "ViewH");
            EqI (a.ByteLength, 300, "ByteLength передан как длина документа");
            EqI (a.TopRow, 0, "TopRow по умолчанию = 0");
            EqI (a.VisibleRows, 9, "VisibleRows = (204 - 2*4) / 20 = 9");
            EqI (a.TotalRows, 19, "TotalRows(300 байт) = 19");
            EqI (a.ContentHeight, 380, "ContentHeight = 19 * 20 = 380 (без отступов)");
            EqI (a.MaxTopRow, 10, "MaxTopRow = 19 - 9 = 10");
            EqI (a.ContentTop, 4, "ContentTop = Padding");
            EqI (a.HexLeft, 68, "HexLeft = Padding + OffsetW");
            EqI (a.HexRight, 228, "HexRight = HexLeft + 16*CellW");
            EqI (a.AsciiLeft, 232, "AsciiLeft = HexRight + Padding (зазор = Padding)");
            EqI (a.AsciiRight, 392, "AsciiRight = AsciiLeft + AsciiW");
            EqI (a.AsciiCellW, 10, "AsciiCellW = AsciiW / 16 = 10");

            NbtHexModel.HexLayout bad = new NbtHexModel.HexLayout (0, 0, -5, -7, -3, -1, -1, -9);
            EqI (bad.CellW, 1, "нормализация: CellW 0 -> 1 (деления на ноль нигде нет)");
            EqI (bad.CellH, 1, "нормализация: CellH 0 -> 1");
            EqI (bad.OffsetW, 0, "нормализация: отрицательный OffsetW -> 0");
            EqI (bad.AsciiW, 0, "нормализация: отрицательный AsciiW -> 0");
            EqI (bad.Padding, 0, "нормализация: отрицательный Padding -> 0");
            EqI (bad.ViewW, 0, "нормализация: отрицательный ViewW -> 0");
            EqI (bad.ViewH, 0, "нормализация: отрицательный ViewH -> 0");
            EqI (bad.ByteLength, 0, "нормализация: отрицательная длина -> 0");
            EqI (bad.VisibleRows, 0, "ViewH = 0 => VisibleRows = 0");
            EqI (bad.TotalRows, 0, "пустая сетка: TotalRows = 0");
            EqI (bad.ContentHeight, 0, "пустая сетка: ContentHeight = 0");
            EqI (bad.MaxTopRow, 0, "пустая сетка: MaxTopRow = 0");
            EqI (bad.TopRow, 0, "пустая сетка: TopRow = 0");

            // ---- строки и колонки ----
            EqI (a.RowTop (0), 4, "RowTop(0) = Padding");
            EqI (a.RowTop (1), 24, "RowTop(1) = 24 (строки идут без зазоров)");
            EqI (a.RowTop (2), 44, "RowTop(2) = 44");
            EqI (a.RowTop (8), 164, "RowTop(8) = 164 (последняя видимая строка окна)");
            EqI (a.RowTop (9), 184, "RowTop(9) = 184 (первая невидимая строка)");
            EqI (a.RowTop (18), 364, "RowTop(18) = 364 (последняя строка 300 байт)");
            EqI (a.RowBottom (0), 24, "RowBottom(0) = RowTop(0) + CellH");
            EqI (a.RowBottom (18), 384, "RowBottom(18) = 384 = ContentHeight + Padding");
            EqI (a.CellLeft (0), 68, "CellLeft(0) = HexLeft");
            EqI (a.CellLeft (1), 78, "CellLeft(1) = HexLeft + CellW");
            EqI (a.CellLeft (15), 218, "CellLeft(15)");
            EqI (a.CellLeft (16), 228, "CellLeft(16) = HexRight (16-й колонки нет, но граница ровно там)");
            EqI (a.AsciiCellLeft (0), 232, "AsciiCellLeft(0) = AsciiLeft");
            EqI (a.AsciiCellLeft (15), 382, "AsciiCellLeft(15)");
            EqI (a.AsciiCellLeft (16), 392, "AsciiCellLeft(16) = AsciiRight");

            // прокрутка: строки выше TopRow уходят в отрицательную область (и не рисуются)
            NbtHexModel.HexLayout m = Lay (300, LViewH, 10);
            EqI (m.TopRow, 10, "TopRow через конструктор");
            EqI (m.RowTop (10), 4, "после прокрутки строка 10 прижимается к ContentTop");
            EqI (m.RowTop (9), -16, "строка выше окна: RowTop(9) = -16 (не рисуется)");
            EqI (m.RowTop (18), 164, "строка 18 после прокрутки — на дне окна");
            EqI (m.CellRect (160).Top, 4, "CellRect(160) после прокрутки — в начале окна");
            EqI (m.CellRect (299).Top, 164, "CellRect(299) после прокрутки — внизу окна");

            // ---- прямоугольники ячеек ----
            NbtHexModel.RectI r0 = a.CellRect (0);
            EqI (r0.Left, 68, "CellRect(0).Left");
            EqI (r0.Top, 4, "CellRect(0).Top");
            EqI (r0.Right, 78, "CellRect(0).Right = Left + CellW");
            EqI (r0.Bottom, 24, "CellRect(0).Bottom = Top + CellH");
            EqI (r0.Width, LCw, "CellRect(0).Width = CellW");
            EqI (r0.Height, LCh, "CellRect(0).Height = CellH");

            NbtHexModel.RectI r1 = a.CellRect (1);
            EqI (r1.Left, 78, "CellRect(1).Left");
            EqI (r1.Top, 4, "CellRect(1).Top (та же строка)");

            NbtHexModel.RectI r15 = a.CellRect (15);
            EqI (r15.Left, 218, "CellRect(15).Left (конец hex-области строки 0)");
            EqI (r15.Right, 228, "CellRect(15).Right = HexRight");

            NbtHexModel.RectI r16 = a.CellRect (16);
            EqI (r16.Left, 68, "CellRect(16).Left = начало новой строки");
            EqI (r16.Top, 24, "CellRect(16).Top = RowTop(1)");

            NbtHexModel.RectI r17 = a.CellRect (17);
            EqI (r17.Left, 78, "CellRect(17).Left");
            EqI (r17.Top, 24, "CellRect(17).Top");

            NbtHexModel.RectI r255 = a.CellRect (255);
            EqI (r255.Left, 218, "CellRect(255).Left (строка 15, колонка 15)");
            EqI (r255.Top, 304, "CellRect(255).Top = RowTop(15) = 304");
            EqI (r255.Right, 228, "CellRect(255).Right");
            EqI (r255.Bottom, 324, "CellRect(255).Bottom");

            NbtHexModel.RectI r299 = a.CellRect (299);
            EqI (r299.Left, 178, "CellRect(299).Left (последний байт: колонка 11)");
            EqI (r299.Top, 364, "CellRect(299).Top = RowTop(18)");

            NbtHexModel.RectI rneg = a.CellRect (-1);
            EqI (rneg.Left, 0, "CellRect(-1) — пустой прямоугольник: Left");
            EqI (rneg.Top, 0, "CellRect(-1) — пустой прямоугольник: Top");
            EqI (rneg.Right, 0, "CellRect(-1) — пустой прямоугольник: Right");
            EqI (rneg.Bottom, 0, "CellRect(-1) — пустой прямоугольник: Bottom");
            EqI (rneg.Width, 0, "CellRect(-1) шириной 0 (отрисовка обязана пропустить)");
            EqI (rneg.Height, 0, "CellRect(-1) высотой 0");

            NbtHexModel.RectI o0 = a.OffsetRect (0);
            EqI (o0.Left, 4, "OffsetRect(0).Left = Padding");
            EqI (o0.Top, 4, "OffsetRect(0).Top = RowTop(0)");
            EqI (o0.Right, 68, "OffsetRect(0).Right = Padding + OffsetW");
            EqI (o0.Bottom, 24, "OffsetRect(0).Bottom");
            EqI (o0.Width, LOff, "OffsetRect(0).Width = OffsetW");

            NbtHexModel.RectI o2 = a.OffsetRect (2);
            EqI (o2.Top, 44, "OffsetRect(2).Top = RowTop(2)");
            EqI (o2.Bottom, 64, "OffsetRect(2).Bottom");

            NbtHexModel.RectI x0 = a.AsciiRect (0);
            EqI (x0.Left, 232, "AsciiRect(0).Left = AsciiLeft");
            EqI (x0.Top, 4, "AsciiRect(0).Top = RowTop(0)");
            EqI (x0.Right, 392, "AsciiRect(0).Right = AsciiRight");
            EqI (x0.Bottom, 24, "AsciiRect(0).Bottom");
            EqI (x0.Width, LAscii, "AsciiRect(0).Width = AsciiW");

            NbtHexModel.RectI x1 = a.AsciiRect (1);
            EqI (x1.Top, 24, "AsciiRect(1).Top = RowTop(1)");

            // Contains — те же полуоткрытые границы, что у хит-теста
            EqB (r0.Contains (68, 4), true, "RectI.Contains: левый верхний угол ячейки внутри");
            EqB (r0.Contains (77, 23), true, "RectI.Contains: (Right-1, Bottom-1) внутри");
            EqB (r0.Contains (78, 24), false, "RectI.Contains: (Right, Bottom) СНАРУЖИ (полуоткрытый интервал)");
            EqB (r0.Contains (67, 4), false, "RectI.Contains: точка слева от ячейки снаружи");
            EqB (rneg.Contains (0, 0), false, "RectI.Contains: пустой прямоугольник не содержит ничего");

            // ---- хит-тест ByteIndexAt: позитивы ----
            EqI (a.ByteIndexAt (68, 4), 0, "ByteIndexAt: левый верхний угол первой ячейки -> 0");
            EqI (a.ByteIndexAt (77, 23), 0, "ByteIndexAt: правый нижний угол первой ячейки -> 0");
            EqI (a.ByteIndexAt (78, 4), 1, "ByteIndexAt: граница колонки относится к ПРАВОЙ ячейке -> 1");
            EqI (a.ByteIndexAt (68, 24), 16, "ByteIndexAt: граница строки относится к НИЖНЕЙ строке -> 16");
            EqI (a.ByteIndexAt (218, 4), 15, "ByteIndexAt: последняя ячейка строки 0 -> 15");
            EqI (a.ByteIndexAt (227, 23), 15, "ByteIndexAt: (227,23) -> 15");
            EqI (a.ByteIndexAt (138, 84), 71, "ByteIndexAt: (138,84) -> строка 4, колонка 7 = 71");
            EqI (a.ByteIndexAt (68, 164), 128, "ByteIndexAt: (68,164) -> 128 (строка 8)");
            EqI (a.ByteIndexAt (227, 164), 143, "ByteIndexAt: низ последней видимой строки -> 143 = 8*16+15");

            // ---- хит-тест ByteIndexAt: НЕГАТИВЫ (значения фиксированы ЯВНО) ----
            EqI (a.ByteIndexAt (4, 4), -1, "мимо: левый край колонки смещений -> -1");
            EqI (a.ByteIndexAt (67, 4), -1, "мимо: правый край колонки смещений (HexLeft-1) -> -1");
            EqI (a.ByteIndexAt (63, 44), -1, "мимо: середина колонки смещений строки 2 -> -1");
            EqI (a.ByteIndexAt (3, 4), -1, "мимо: левый внешний отступ -> -1");
            EqI (a.ByteIndexAt (228, 4), -1, "мимо: зазор между hex и ASCII (HexRight) -> -1");
            EqI (a.ByteIndexAt (231, 4), -1, "мимо: зазор перед ASCII (AsciiLeft-1) -> -1");
            EqI (a.ByteIndexAt (232, 4), -1, "мимо: ASCII-колонка (её левый край) -> -1");
            EqI (a.ByteIndexAt (300, 44), -1, "мимо: середина ASCII-колонки -> -1");
            EqI (a.ByteIndexAt (391, 23), -1, "мимо: правый нижний угол ASCII-колонки -> -1");
            EqI (a.ByteIndexAt (392, 4), -1, "мимо: AsciiRight -> -1");
            EqI (a.ByteIndexAt (500, 4), -1, "мимо: правее ASCII -> -1");
            EqI (a.ByteIndexAt (68, 3), -1, "мимо: точка ВЫШЕ контента (над Padding) -> -1");
            EqI (a.ByteIndexAt (68, 0), -1, "мимо: верхняя граница вью -> -1");
            EqI (a.ByteIndexAt (68, 184), -1, "мимо: НИЖЕ окна просмотра (TopRow+VisibleRows) -> -1");
            EqI (a.ByteIndexAt (68, 203), -1, "мимо: последний пиксель окна просмотра -> -1");
            EqI (a.ByteIndexAt (68, 204), -1, "мимо: за нижней границей вью -> -1");
            EqI (a.ByteIndexAt (-1, -1), -1, "мимо: отрицательные координаты -> -1");
            EqI (a.ByteIndexAt (0, 0), -1, "мимо: левый верхний угол вью -> -1");

            // «ниже последней строки контента»: окно больше контента
            NbtHexModel.HexLayout d3 = Lay (3);
            EqI (d3.TotalRows, 1, "сетка 3 байт: TotalRows = 1");
            EqI (d3.MaxTopRow, 0, "сетка 3 байт: MaxTopRow = 0 (окно в 9 строк больше контента)");
            EqI (d3.ByteIndexAt (68, 4), 0, "сетка 3 байт: (68,4) -> 0");
            EqI (d3.ByteIndexAt (88, 4), 2, "сетка 3 байт: (88,4) -> 2 (последний байт)");
            EqI (d3.ByteIndexAt (98, 4), -1, "сетка 3 байт: хвост неполной строки (колонка 3) -> -1");
            EqI (d3.ByteIndexAt (218, 4), -1, "сетка 3 байт: хвост неполной строки (колонка 15) -> -1");
            EqI (d3.ByteIndexAt (68, 24), -1, "сетка 3 байт: ниже последней строки контента -> -1");
            EqI (d3.ByteIndexAt (68, 164), -1, "сетка 3 байт: глубоко под контентом, но внутри окна -> -1");
            d3.TopRow = 7;
            EqI (d3.TopRow, 0, "сетка 3 байт: TopRow кламбуется в MaxTopRow = 0");

            NbtHexModel.HexLayout d0 = Lay (0);
            EqI (d0.TotalRows, 0, "пустой документ: TotalRows = 0");
            EqI (d0.ContentHeight, 0, "пустой документ: ContentHeight = 0");
            EqI (d0.MaxTopRow, 0, "пустой документ: MaxTopRow = 0");
            EqI (d0.ByteIndexAt (68, 4), -1, "пустой документ: тап в начало сетки -> -1 (байта нет)");
            EqI (d0.ByteIndexAt (200, 100), -1, "пустой документ: тап в середину вью -> -1");

            // хвост неполной последней строки (2 строки)
            NbtHexModel.HexLayout d18 = Lay (18);
            EqI (d18.TotalRows, 2, "сетка 18 байт: TotalRows = 2");
            EqI (d18.ByteIndexAt (68, 24), 16, "сетка 18 байт: строка 1, колонка 0 -> 16");
            EqI (d18.ByteIndexAt (78, 24), 17, "сетка 18 байт: строка 1, колонка 1 -> 17 (последний байт)");
            EqI (d18.ByteIndexAt (88, 24), -1, "сетка 18 байт: строка 1, колонка 2 (пустая) -> -1");
            EqI (d18.ByteIndexAt (68, 44), -1, "сетка 18 байт: строка 2 (её нет) -> -1");

            // прокрученная сетка: в окне строки 10..18, байты 160..299
            EqI (m.ByteIndexAt (68, 4), 160, "прокрутка TopRow=10: верх окна -> байт 160");
            EqI (m.ByteIndexAt (178, 164), 299, "прокрутка TopRow=10: (178,164) -> последний байт 299");
            EqI (m.ByteIndexAt (188, 164), -1, "прокрутка TopRow=10: ячейка после последнего байта -> -1");
            EqI (m.ByteIndexAt (218, 164), -1, "прокрутка TopRow=10: хвост неполной строки -> -1");
            EqI (m.ByteIndexAt (68, 184), -1, "прокрутка TopRow=10: ниже окна -> -1");

            // RowAt
            EqI (a.RowAt (4), 0, "RowAt(4) = 0 (верх первой строки)");
            EqI (a.RowAt (23), 0, "RowAt(23) = 0 (низ первой строки)");
            EqI (a.RowAt (24), 1, "RowAt(24) = 1 (граница относится к нижней строке)");
            EqI (a.RowAt (164), 8, "RowAt(164) = 8 (последняя видимая строка)");
            EqI (a.RowAt (183), 8, "RowAt(183) = 8");
            EqI (a.RowAt (184), -1, "RowAt(184) = -1 (за пределами окна)");
            EqI (a.RowAt (3), -1, "RowAt(3) = -1 (над контентом)");
            EqI (m.RowAt (4), 10, "RowAt после прокрутки: (4) -> строка 10");
            EqI (m.RowAt (164), 18, "RowAt после прокрутки: (164) -> строка 18");
            EqI (m.RowAt (184), -1, "RowAt после прокрутки: (184) -> -1");

            // ---- длины и высота окна: TotalRows / ContentHeight ----
            int[] lens = new int[] { 0, 1, 15, 16, 17, 31, 32, 300, 4096 };
            int[] expRows = new int[] { 0, 1, 1, 1, 2, 2, 2, 19, 256 };

            for (int i = 0; i < lens.Length; i++) {
                NbtHexModel.HexLayout lx = Lay (lens[i]);

                EqI (lx.TotalRows, expRows[i], "TotalRows(" + Num (lens[i]) + " байт) = " + Num (expRows[i]));
                EqI (lx.ContentHeight, expRows[i] * LCh, "ContentHeight(" + Num (lens[i]) + ") = строк * CellH");
                EqI (lx.ByteLength, lens[i], "ByteLength(" + Num (lens[i]) + ") сохраняется");
            }

            int[] viewHs = new int[] { 0, 8, 12, 23, 24, 27, 44, 104, 204, 1000, -50 };

            // целочисленное ДЕЛЕНИЕ ВНИЗ: полной считается только строка, целиком помещающаяся между
            // отступами, поэтому ViewH=24 -> (24-8)/20 = 0 строк, ViewH=44 -> 1, ViewH=104 -> 4
            int[] expVisible = new int[] { 0, 0, 0, 0, 0, 0, 1, 4, 9, 49, 0 };

            for (int i = 0; i < viewHs.Length; i++) {
                NbtHexModel.HexLayout lx = Lay (300, viewHs[i]);
                int vh = (viewHs[i] < 0) ? 0 : viewHs[i];

                EqI (lx.ViewH, vh, "ViewH(" + Num (viewHs[i]) + ") после нормализации");
                EqI (lx.VisibleRows, expVisible[i], "VisibleRows при ViewH=" + Num (viewHs[i]) + " = (ViewH - 2*Padding)/CellH");
            }

            // окно больше контента: MaxTopRow = 0; окно в 1 строку: MaxTopRow = TotalRows - 1
            EqI (Lay (300, 1000).MaxTopRow, 0, "окно (49 строк) больше контента (19) => MaxTopRow = 0");
            EqI (Lay (300, 44).MaxTopRow, 18, "окно в ОДНУ полную строку (ViewH=44) => MaxTopRow = 19-1 = 18");
            EqI (Lay (300, 24).MaxTopRow, 18, "окно без полной строки (VisibleRows=0) трактуется как однострочное => MaxTopRow = 18");
            EqI (Lay (300, 12).MaxTopRow, 18, "нулевое окно => MaxTopRow = 18 (прокрутка к последней строке доступна)");
            EqI (Lay (16, 24).MaxTopRow, 0, "16 байт (1 строка), окно 1 строка => MaxTopRow = 0");
            EqI (Lay (17, 24).MaxTopRow, 1, "17 байт (2 строки), окно 1 строка => MaxTopRow = 1");
            EqI (Lay (1, 12).MaxTopRow, 0, "1 байт и нулевое окно => MaxTopRow = 0");

            // TopRow через сеттер и через SetViewport
            NbtHexModel.HexLayout v = Lay (300, LViewH);
            v.TopRow = 4;
            EqI (v.TopRow, 4, "TopRow сеттер: допустимое значение проходит");
            v.TopRow = 999;
            EqI (v.TopRow, 10, "TopRow сеттер: выше MaxTopRow -> 10");
            v.TopRow = -7;
            EqI (v.TopRow, 0, "TopRow сеттер: отрицательный -> 0");

            NbtHexModel.HexLayout wp = Lay (300, LViewH, 10);
            wp.SetViewport (400, 12);
            EqI (wp.VisibleRows, 0, "SetViewport: маленькое окно -> VisibleRows = 0");
            EqI (wp.MaxTopRow, 18, "SetViewport: при нулевом окне прокрутка доступна до последней строки");
            EqI (wp.TopRow, 10, "SetViewport: TopRow остаётся допустимым (10 <= 18)");
            wp.SetViewport (400, 1000);
            EqI (wp.VisibleRows, 49, "SetViewport: большое окно -> 49 строк");
            EqI (wp.MaxTopRow, 0, "SetViewport: MaxTopRow пересчитан в 0");
            EqI (wp.TopRow, 0, "SetViewport: TopRow кламбуется при сужении диапазона прокрутки");
            wp.SetViewport (-100, -100);
            EqI (wp.ViewW, 0, "SetViewport: отрицательная ширина -> 0");
            EqI (wp.ViewH, 0, "SetViewport: отрицательная высота -> 0");
            EqI (wp.VisibleRows, 0, "SetViewport: нулевой высоте -> 0 видимых строк");

            // укорочение контента обязано вернуть верх окна в допустимый диапазон
            NbtHexModel.HexLayout shrink = Lay (300, LViewH, 10);
            EqI (shrink.TopRow, 10, "до укорочения: TopRow = 10");
            shrink.ByteLength = 17;
            EqI (shrink.TotalRows, 2, "укорочение до 17 байт: TotalRows = 2");
            EqI (shrink.MaxTopRow, 0, "укорочение: MaxTopRow = 2-9 -> 0");
            EqI (shrink.TopRow, 0, "укорочение: TopRow автоматически клампован в 0");
            shrink.ByteLength = -5;
            EqI (shrink.ByteLength, 0, "ByteLength: отрицательное значение -> 0");
            EqI (shrink.TotalRows, 0, "ByteLength = 0: TotalRows = 0");

            // ---- ClampTopRow (прокрутка с удержанием строки каретки в окне) ----
            NbtHexModel.HexLayout c = Lay (300);
            EqI (c.ClampTopRow (0, 0), 0, "ClampTopRow(0, 0) = 0");
            EqI (c.ClampTopRow (5, 5), 5, "ClampTopRow(5, 5) = 5 (каретка в окне)");
            EqI (c.ClampTopRow (5, 13), 5, "ClampTopRow(5, 13) = 5 (каретка на нижней границе окна 5..13)");
            EqI (c.ClampTopRow (5, 14), 6, "ClampTopRow(5, 14) = 6 (каретка ниже окна -> сдвиг на 6)");
            EqI (c.ClampTopRow (5, 4), 4, "ClampTopRow(5, 4) = 4 (каретка выше окна -> сдвиг на 4)");
            EqI (c.ClampTopRow (5, 0), 0, "ClampTopRow(5, 0) = 0 (каретка в самом верху)");
            EqI (c.ClampTopRow (100, 18), 10, "ClampTopRow(100, 18) = 10 (верх клампован, каретка как раз видна)");
            EqI (c.ClampTopRow (100, 0), 0, "ClampTopRow(100, 0) = 0 (каретка тянет окно наверх)");
            EqI (c.ClampTopRow (-3, 0), 0, "ClampTopRow(-3, 0) = 0");
            EqI (c.ClampTopRow (-3, 2), 0, "ClampTopRow(-3, 2) = 0 (окно и так накрывает каретку)");
            EqI (c.ClampTopRow (5, -1), 0, "ClampTopRow(5, -1) = 0 (отрицательная строка каретки -> верх 0)");
            EqI (c.ClampTopRow (7, 0), 0, "ClampTopRow(7, 0) = 0");
            EqI (c.ClampTopRow (0, 18), 10, "ClampTopRow(0, 18) = 10 (последняя строка доступна только при верхнем окне 10)");
            EqI (Lay (3, LViewH).ClampTopRow (5, 0), 0, "окно больше контента: любой ClampTopRow -> 0");
            EqI (Lay (300, 24).ClampTopRow (0, 5), 5, "однострочное окно: каретка 5 -> верх 5");
            EqI (Lay (300, 24).ClampTopRow (18, 5), 5, "однострочное окно: каретка важнее желаемого верха");
            EqI (Lay (300, 24).ClampTopRow (99, 18), 18, "однострочное окно: верх клампован в 18");

            NbtHexModel.HexLayout big = Lay (4096);
            EqI (big.TotalRows, 256, "4096 байт: TotalRows = 256");
            EqI (big.MaxTopRow, 247, "4096 байт, окно 9 строк: MaxTopRow = 247");
            EqI (big.ClampTopRow (1000, 255), 247, "ClampTopRow(1000, 255) = 247 (каретка видна при верхнем окне 247)");
            EqI (big.ClampTopRow (300, 10), 10, "ClampTopRow(300, 10) = 10 (каретка тянет окно наверх)");
            EqI (big.ByteIndexAt (68, 4), 0, "большая сетка при TopRow=0: верх окна -> байт 0");
            big.TopRow = 247;
            EqI (big.ByteIndexAt (68, 4), 3952, "большая сетка при TopRow=247: верх окна -> байт 3952");
            EqI (big.ByteIndexAt (68, 164), 4080, "большая сетка при TopRow=247: последняя строка -> 4080");
            EqI (big.ByteIndexAt (218, 164), 4095, "большая сетка: последний байт 4095 доступен");
            EqI (big.ByteIndexAt (228, 164), -1, "большая сетка: за hex-областью -> -1");

            // ---- инварианты: хит-тест против прямоугольника, окно рисования против каретки ----
            bool hitMatchesRect = true;
            bool drawWindowCoversCaret = true;
            int configs = 0;

            foreach (int len in lens) {
                foreach (int viewH in viewHs) {
                    NbtHexModel.HexLayout lx = Lay (len, viewH);
                    int visible = lx.VisibleRows < 1 ? 1 : lx.VisibleRows;

                    foreach (int caretRow in new int[] { 0, lx.TotalRows / 2, lx.TotalRows - 1 }) {
                        if (caretRow < 0)
                            continue;

                        configs++;
                        lx.TopRow = lx.ClampTopRow (lx.ViewH / 3, caretRow);

                        int top = lx.TopRow;
                        int bottom = top + visible;
                        if (bottom > lx.TotalRows)
                            bottom = lx.TotalRows;

                        // строка каретки обязана попасть в окно [top, bottom)
                        if (lx.TotalRows > 0 && (caretRow < top || caretRow >= bottom))
                            drawWindowCoversCaret = false;

                        // каждая ячейка в окне должна попадать сама в себя и в свой прямоугольник
                        for (int row = top; row < bottom; row++) {
                            for (int col = 0; col < NbtHexModel.BytesPerRow; col++) {
                                int index = NbtHexModel.PositionOf (row, col);
                                if (index >= len)
                                    continue;

                                NbtHexModel.RectI cell = lx.CellRect (index);

                                if (lx.ByteIndexAt (cell.Left, cell.Top) != index
                                    || lx.ByteIndexAt (cell.Right - 1, cell.Bottom - 1) != index
                                    || !cell.Contains (cell.Left, cell.Top)
                                    || cell.Contains (cell.Right, cell.Bottom)
                                    || cell.Left < lx.HexLeft || cell.Right > lx.HexRight
                                    || cell.Width != lx.CellW || cell.Height != lx.CellH)
                                    hitMatchesRect = false;
                            }
                        }
                    }
                }
            }

            Check (configs >= 200, "перебор конфигураций сетки (длина x высота окна x строка каретки) не меньше 200, факт=" + Num (configs));
            Check (hitMatchesRect, "инвариант: ByteIndexAt совпадает с CellRect на ВСЕХ ячейках окна (все длины и высоты)");
            Check (drawWindowCoversCaret, "инвариант: ClampTopRow держит строку каретки в окне рисования [TopRow, TopRow+VisibleRows)");

            // ScrollRows-подобная логика: прокрутка на строку не выбрасывает каретку из окна
            bool scrollKeepsCaret = true;
            NbtHexModel.HexLayout sc = Lay (300);

            for (int step = 0; step < 12; step++) {
                sc.TopRow = sc.ClampTopRow (sc.TopRow + 1, 3);

                if (3 < sc.TopRow || 3 > sc.TopRow + sc.VisibleRows - 1)
                    scrollKeepsCaret = false;
            }

            Check (scrollKeepsCaret, "ScrollRows(+1) x12 с кареткой в строке 3: каретка всегда в окне");
            EqI (sc.TopRow, 3, "окно скользит за кареткой, пока она не прижмётся к верху окна (TopRow = 3)");

            sc = Lay (300);

            for (int step = 0; step < 12; step++)
                sc.TopRow = sc.ClampTopRow (sc.TopRow + 1, 17);

            EqI (sc.TopRow, 10, "ScrollRows(+1) x12 к строке 17: окно дошло до MaxTopRow=10 и дальше не идёт");
            EqI (sc.TopRow + sc.VisibleRows - 1, 18, "последняя видимая строка при этом окне = 18");
            EqI (sc.ByteIndexAt (68, 4), 160, "после прокрутки к концу вверху окна байт 160");
            EqI (sc.ByteIndexAt (68, 164), 288, "после прокрутки к концу внизу окна строка 18 (байт 288)");

            // рефлексионный состав: имена и константы ТЗ присутствуют
            string[] needLayout = new string[] {
                "CellW", "CellH", "OffsetW", "AsciiW", "Padding", "ViewW", "ViewH", "TopRow", "VisibleRows",
                "BytesPerRow", "RowTop", "CellLeft", "CellRect", "OffsetRect", "AsciiRect", "ByteIndexAt",
                "ClampTopRow", "TotalRows", "ContentHeight",
            };
            foreach (string name in needLayout)
                Check (HasMember (typeof (NbtHexModel.HexLayout), name), "HexLayout." + name + " существует (состав ТЗ S10b)");

            Console.WriteLine ();
        }

        // Снять комментарии с исходника: проверки «в файле нет AndroidX/RecyclerView/…» обязаны
        // смотреть на КОД, а не на текст комментариев, где эти имена поименованы как запрет.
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

        // ------------------------------------------------------------------
        //  18. Дисциплина исходников фазы S10b: собственный View, интерактивный путь, ресурсы
        // ------------------------------------------------------------------

        // Новые подписи hex-клавиатуры: РОВНО эти имена и РОВНО эти значения (ASCII) — контракт
        // `uiautomator dump`, по которым координатор находит кнопки на устройстве.
        private static readonly string[] HexButtonNames = new string[] {
            "hex_left", "hex_right", "hex_up", "hex_down", "hex_bksp", "hex_del", "hex_ins", "hex_selall",
            "hex_0", "hex_1", "hex_2", "hex_3", "hex_4", "hex_5", "hex_6", "hex_7", "hex_8", "hex_9",
            "hex_a", "hex_b", "hex_c", "hex_d", "hex_e", "hex_f",
        };

        private static readonly string[] HexButtonValues = new string[] {
            "left", "right", "up", "down", "bksp", "del", "ins", "selall",
            "0", "1", "2", "3", "4", "5", "6", "7", "8", "9",
            "A", "B", "C", "D", "E", "F",
        };

        private static void HexViewDisciplineChecks ()
        {
            Console.WriteLine ("--- 18. дисциплина S10b: HexView без AndroidX, интерактивный путь в форме, ресурсы подписей ---");

            string dir = Path.Combine (_repoRoot, "NBTExplorer.Android");
            string viewPath = Path.Combine (dir, "HexView.cs");
            string hexPath = Path.Combine (dir, "NbtHexModel.cs");
            string hostPath = Path.Combine (dir, "AndroidFormHost.cs");
            string stringsPath = Path.Combine (dir, "Resources", "values", "strings.xml");
            string csprojPath = Path.Combine (dir, "NBTExplorer.Android.csproj");

            foreach (string path in new string[] { viewPath, hexPath, hostPath, stringsPath, csprojPath })
                Check (File.Exists (path), "файл S10b найден: " + Path.GetFileName (path));

            if (!File.Exists (viewPath) || !File.Exists (hexPath) || !File.Exists (hostPath)
                || !File.Exists (stringsPath) || !File.Exists (csprojPath)) {
                Console.WriteLine ();
                return;
            }

            // ---- (1) HexView: только Mono.Android, никакой AndroidX и никаких текстовых редакторов ----
            string viewText = File.ReadAllText (viewPath);
            string viewCode = StripComments (viewText);   // запретительные проверки смотрят на КОД, не на комментарии
            Check (viewText.Contains ("public sealed class HexView : View"), "HexView — public sealed класс на базе `Android.Views.View`");
            Check (!viewCode.Contains ("AndroidX") && !viewCode.Contains ("androidx"), "в HexView.cs нет AndroidX");
            Check (!viewCode.Contains ("Android.Support") && !viewCode.Contains ("android.support"), "в HexView.cs нет Android.Support");
            Check (!viewCode.Contains ("RecyclerView"), "в HexView.cs нет RecyclerView");
            Check (!viewCode.Contains ("EditText"), "в HexView.cs нет EditText (редактор байтов — собственный View)");
            Check (!viewCode.Contains ("Fragment"), "в HexView.cs нет фрагментов");
            Check (!viewCode.Contains ("ListView"), "в HexView.cs нет ListView/адаптеров");
            Check (!viewCode.Contains ("AlertDialog") && !viewCode.Contains ("SetView ("), "HexView не строит диалогов (диалог — ответственность AndroidFormHost)");
            Check (viewText.Contains ("using Android.Views;") && viewText.Contains ("using Android.Graphics;"),
                   "HexView подключает только фреймворковые пространства имён");
            Check (!viewCode.Contains ("Android.Text") && !viewCode.Contains ("InputType"),
                   "HexView не работает с IME/типами ввода (клавиатура — аппаратная, ввод идёт кнопками диалога)");
            Check (viewText.Contains ("Typeface.Monospace"), "отрисовка моноширинным шрифтом (Typeface.Monospace)");
            Check (viewText.Contains ("protected override void OnDraw (Canvas canvas)"), "OnDraw переопределён");
            Check (viewText.Contains ("public override bool OnTouchEvent (MotionEvent e)"), "OnTouchEvent переопределён");
            Check (viewText.Contains ("public override bool OnKeyDown (Keycode keyCode, KeyEvent e)"), "OnKeyDown переопределён");
            Check (viewText.Contains ("Focusable = true") && viewText.Contains ("FocusableInTouchMode = true"),
                   "фокус и приём клавиш в touch-режиме включены");
            Check (viewText.Contains ("MotionEventActions.Down") && viewText.Contains ("MotionEventActions.Move")
                   && viewText.Contains ("MotionEventActions.Up"), "жест DOWN/MOVE/UP разобраны");
            Check (viewText.Contains ("_layout.ByteIndexAt"), "касание переводится в HexLayout.ByteIndexAt (геометрия — в слое)");
            Check (viewText.Contains ("SetSelection (_touchAnchor"), "ACTION_MOVE использует anchor из ACTION_DOWN");
            Check (viewText.Contains ("Keycode.DpadLeft") && viewText.Contains ("Keycode.DpadRight")
                   && viewText.Contains ("Keycode.DpadUp") && viewText.Contains ("Keycode.DpadDown"),
                   "стрелки клавиатуки ведут себя как в ТЗ (Dpad-клавиши Mono.Android)");
            Check (viewText.Contains ("Keycode.Del") && viewText.Contains ("Keycode.ForwardDel"),
                   "Del/ForwardDel: в Android Keycode.Del = backspace, ForwardDel = удаление после каретки");
            Check (viewText.Contains ("Keycode.Insert"), "Insert переключает Overwrite");
            Check (viewText.Contains ("Keycode.Num0") && viewText.Contains ("Keycode.Numpad0")
                   && viewText.Contains ("Keycode.A") && viewText.Contains ("Keycode.F"),
                   "разряды берутся из клавиш цифр и букв (в Mono.Android 34 цифры — Num0..Num9, НЕ Keycode0..)");
            Check (viewText.Contains ("TypingNibble"), "ввод разрядов идёт в HexDocument.TypingNibble");
            Check (viewText.Contains ("ClampTopRow") && viewText.Contains ("public void ScrollRows (int delta)"),
                   "прокрутка: ScrollRows + ClampTopRow (окно считает слой)");
            Check (viewText.Contains ("Invalidate ()"), "Invalidate после мутаций");
            Check (viewText.Contains ("internal event Action StateChanged"), "StateChanged — делегат без Android-типов");
            Check (viewText.Contains ("\"X2\"") && viewText.Contains ("\"X8\""), "байты печатаются X2, смещение строки — X8");
            Check (viewText.Contains ("0x20") && viewText.Contains ("0x7E") && viewText.Contains ("\".\""),
                   "ASCII-колонка: печатаемые 0x20..0x7E, иначе `.`");
            Check (viewText.Contains ("PendingNibble"), "недождданный разряд участвует в отрисовке");
            Check (viewText.Contains ("HeightForRows"), "HexView сам считает ЯВНУЮ высоту для LayoutParams диалога");
            Check (!viewCode.Contains ("NBTE-"), "в HexView.cs нет печатаемых NBTE-строк");
            Check (!viewCode.Contains ("System.Drawing") && !viewCode.Contains ("System.Windows"), "никаких десктопных пространств имён");
            EqI (CountNamespaceDecls (viewText), 1, "у HexView ровно ОДНО объявление namespace");
            Check (viewText.Contains ("NbtHexModel.HexLayout") || viewText.Contains ("HexLayout "),
                   "HexView обращается к метрикам чистого слоя");

            // ---- (1б) ловушка привязки Mono.Android 34: Paint.SetColor (Color) = setColor (long) ----
            //
            // Подтверждение на устройстве (фаза S10b, повторено сdiag-укладкой координатора):
            // вызов `Paint.SetColor (Color)` в конструкторе вью ронял сборку всего диалога
            // IllegalArgumentException «Invalid ID: <n>» (ColorSpace.get трактует ARGB-целое как
            // ColorSpace-qualified long). Безопасная форма — свойство `Paint.Color` (= setColor (int)).
            // Проверки сняты по КОДУ (StripComments): в комментариях это имя поименовано как запрет.
            EqI (CountOccurrences (viewCode, "SetColor"), 0,
                 "в HexView.cs нет НИ ОДНОГО SetColor (в привязке 34 это setColor(long) → падение вью на устройстве)");
            EqI (CountOccurrences (viewCode, "GetColor"), 0, "в HexView.cs нет GetColor (та же ColorSpace-qualified перегрузка)");
            EqI (CountOccurrences (viewCode, "SetARGB") + CountOccurrences (viewCode, "SetArgb"), 0,
                 "в HexView.cs нет SetARGB/SetArgb (привязка 34 не имеет такой перегрузки вовсе)");
            EqI (CountOccurrences (viewCode, "ColorSpace"), 0, "в HexView.cs нет обращений к ColorSpace");
            EqI (CountOccurrences (viewCode, "SetPaintColor ("), 7,
                 "цвет палитры задаётся только хелпером: шесть вызовов + одно его определение");
            EqI (CountOccurrences (viewCode, "paint.Color = Color.ParseColor ("), 1,
                 "в хелпере ровно ОДНО присваивание свойства Color (никаких дублирующих тел)");

            foreach (string paint in new string[] { "_hexPaint", "_asciiPaint", "_offsetPaint",
                                                    "_selectionPaint", "_pendingPaint", "_caretPaint" })
                EqI (CountOccurrences (viewCode, "SetPaintColor (" + paint + ", "), 1,
                     "цвет " + paint + " присваивается ровно одним вызовом SetPaintColor");

            int helper = viewCode.IndexOf ("private static void SetPaintColor", StringComparison.Ordinal);
            int helperBody = (helper >= 0) ? viewCode.IndexOf ("{", helper, StringComparison.Ordinal) : -1;
            int helperEnd = (helperBody >= 0) ? viewCode.IndexOf ("}", helperBody, StringComparison.Ordinal) : -1;
            string body = (helperBody >= 0 && helperEnd > helperBody) ? viewCode.Substring (helperBody, helperEnd - helperBody + 1) : "";

            Check (body.Length > 0, "тело SetPaintColor найдено (для контроля формы присваивания цвета)");
            EqI (CountOccurrences (body, "SetColor"), 0, "внутри SetPaintColor нет НИ ОДНОГО метода Paint с SetColor");
            EqI (CountOccurrences (body, "ParseColor"), 1, "внутри SetPaintColor ровно один ParseColor");
            Check (body.Contains ("paint.Color = Color.ParseColor ("), "SetPaintColor использует форму свойства Color = setColor (int)");
            EqI (body.Split ('\n').Length, 3, "тело SetPaintColor — ровно одна строка присваивания (без разрастания)");
            EqI (CountOccurrences (viewCode, "SetBackgroundColor ("), 1,
                 "фон вью — ровно один View.SetBackgroundColor (это Java setBackgroundColor(int), не Paint.setColor(long); на устройстве работает)");

            // ---- (1в) остальные длинные/объектные перегрузки привязки, опасные на устройстве ----
            EqI (CountOccurrences (viewCode, "SetStyle"), 0,
                 "в HexView.cs нет Paint.SetStyle (рамка каретки намеренно собрана четырьмя filled-прямоугольниками)");
            EqI (CountOccurrences (viewCode, "SetShader") + CountOccurrences (viewCode, "SetMaskFilter")
                 + CountOccurrences (viewCode, "SetXfermode") + CountOccurrences (viewCode, "SetFilterBitmap"), 0,
                 "в HexView.cs нет Shader/MaskFilter/Xfermode/FilterBitmap");
            EqI (CountOccurrences (viewCode, "SetTypeface"), 1, "Typeface задаётся ровно один раз (моноширинный)");
            EqI (CountOccurrences (viewCode, "new Paint ("), 6, "палитра статична: ровно шесть объектов Paint (один из — копия)");

            // ---- (2) чистота слоя сохранена, метрики добавлены в него, а не в View ----
            string hexText = File.ReadAllText (hexPath);
            string strippedHex = hexText.Replace ("NBTExplorer.Android", "");
            Check (!strippedHex.Contains ("Android."), "в NbtHexModel.cs по-прежнему нет обращений к привязке платформы");
            Check (!strippedHex.Contains ("using Android"), "в NbtHexModel.cs нет using Android…");
            Check (!hexText.Contains ("Android.Graphics"), "в NbtHexModel.cs нет Android.Graphics (прямоугольник — свой, int-овый)");
            Check (!hexText.Contains ("System.Drawing"), "в NbtHexModel.cs нет System.Drawing");
            Check (!hexText.Contains ("Paint") && !hexText.Contains ("Canvas"), "в чистом слое нет ни Paint, ни Canvas (отрисовка — в View)");
            Check (hexText.Contains ("internal sealed class HexLayout"), "HexLayout — internal sealed вложенный класс чистого слоя");
            Check (hexText.Contains ("internal struct RectI"), "RectI — собственный int-прямоугольник (без платформенного Rect)");
            Check (hexText.Contains ("public const int BytesPerRow = NbtHexModel.BytesPerRow;"),
                   "BytesPerRow слоя представления НЕ переопределяется, а берётся у кодека");
            EqI (CountOccurrences (hexText, "BytesPerRow = 16"), 1, "литерал «BytesPerRow = 16» в слое по-прежнему один");
            Check (hexText.Contains ("public static string FormatStatus (HexDocument doc)"),
                   "формат статусной строки живёт в чистом слое (проверяется зондом, а не смоуком)");
            Check (hexText.Contains ("StatusModeInsert = \"ins\"") && hexText.Contains ("StatusModeOverwrite = \"ovr\""),
                   "токены режима ins/ovr заданы в слое");
            Check (hexText.Contains ("ByteIndexAt") && hexText.Contains ("ClampTopRow") && hexText.Contains ("CellRect"),
                   "метрики хит-теста и прокрутки — в слое");

            // ---- (3) AndroidFormHost: интерактивный путь на View + ТЕКСТОВЫЙ путь только в авто-режиме ----
            string hostText = File.ReadAllText (hostPath);
            string hostCode = StripComments (hostText);
            Check (hostText.Contains ("PromptHexEditor ("), "интерактивный путь вызывает PromptHexEditor");
            Check (hostText.Contains ("new HexView (_owner, doc)"), "диалог создаёт собственный HexView поверх того же HexDocument");
            Check (hostText.Contains ("AddHexNavigationRow") && hostText.Contains ("AddHexDigitRows")
                   && hostText.Contains ("AddHexDigitRow"), "ряды кнопок hex-клавиатуры собираются отдельными методами");
            Check (hostText.Contains ("MakeHexButton"), "кнопки ряда — общий compact-хелпер (подписи из ресурсов)");
            Check (hostText.Contains ("HexViewHeightPx"), "высота View в диалоге задаётся ЯВНО (ловушка wrap_content)");
            EqI (CountOccurrences (hostText, "HexViewHeightPx"), 2, "HexViewHeightPx: одно определение и один вызов (высота именно для HexView)");
            Check (hostText.Contains ("column.AddView (view,"), "HexView добавляется в панель диалога с layout-параметрами");
            EqI (CountOccurrences (hostText, "SetView (column)"), 1, "панель hex-диалога публикуется через SetView ровно один раз");
            Check (hostText.Contains ("AcceptHexEdit"), "OK в hex-диалоге проходит через собственную точку принятия");
            Check (hostText.Contains ("ValidateElementSize (doc.Length, doc.BytesPerElement)"),
                   "OK проверяет кратность РАЗМЕРУ ЭЛЕМЕНТА до принятия (тот же метод, что и текстовый путь)");
            Check (hostText.Contains ("status.Text = NbtHexModel.HexSizeError"),
                   "при отказе валидации в статус уходит РОВНО текст HexSizeError");
            Check (hostText.Contains ("ToastNote (NbtHexModel.HexSizeError)"), "заметка об отказе — non-blocking Toast (не ShowNotice с UI-потока)");
            Check (hostText.Contains ("g.AfterShown"), "гейт умеет хук после Show (перезапись обработчика кнопки OK)");
            Check (hostText.Contains ("GetButton (ButtonPositiveId)") && hostText.Contains ("private const int ButtonPositiveId = -1"),
                   "кнопка OK перезаписывается по Java-id BUTTON_POSITIVE = -1 (константа привязки устарела — CS0619)");
            Check (hostText.Contains ("builder.SetTitle (g.Title)"),
                   "заголовок hex-диалога ставится через SetTitle (литеральная строка), а не через SetMessage");
            Check (hostText.Contains ("string title = \"Edit bytes: \" + nodeName"),
                   "заголовок начинается с базовой части `Edit bytes` и содержит имя узла");
            Check (hostText.Contains ("string nodeName = string.IsNullOrEmpty (data.NodeName) ? \"tag\" : data.NodeName;"),
                   "имя узла для заголовка берётся из DTO с резервом `tag`");
            Check (hostText.Contains ("data.Data = doc.ToArray ()"), "принятые данные интерактивного пути идут из снимка документа");
            Check (hostText.Contains ("if (_auto != null)") && hostText.Contains ("return EditBytesTextPath (data, doc, per);"),
                   "ТЕКСТОВЫЙ путь вызывается ТОЛЬКО из ветки авто-режима (интерактив на нём не работает)");
            Check (hostText.Contains ("PromptText (\"Edit bytes\", message, text, InputMultiline, AutoChannel.Text, out input)"),
                   "текстовый путь авто-режима сохранён дословно (PromptText + InputMultiline + AutoChannel.Text)");
            Check (hostText.Contains ("NbtHexModel.FormatStatus (doc)"), "статус диалога печатает слой, а не сам хост");
            Check (hostText.Contains ("view.StateChanged += delegate { status.Text = NbtHexModel.FormatStatus (doc); }"),
                   "изменение документа обновляет статусную строку через колбэк View");
            Check (!hostCode.Contains ("AndroidX") && !hostCode.Contains ("androidx"), "в AndroidFormHost.cs нет AndroidX");
            Check (!hostText.Contains ("NBTE-HEX"), "литерал формата HEX-строки по-прежнему только в NbtProbeLog.cs");

            foreach (string name in HexButtonNames)
                Check (hostText.Contains ("Resource.String." + name), "хост использует подпись из ресурса " + name);

            // интерактивный путь НЕ должен блокировать формы с UI-потока: в секции хост-редактора
            // обязана быть только non-blocking заметка (ToastNote), но не ShowNotice со своим гейтом
            int hexStart = hostText.IndexOf ("private bool PromptHexEditor", StringComparison.Ordinal);
            int hexEnd = hostText.IndexOf ("private void ShowNotice", StringComparison.Ordinal);
            Check (hexStart >= 0 && hexEnd > hexStart, "секция hex-редактора в AndroidFormHost.cs найдена (для контроля потока вызова)");

            string hexSection = (hexStart >= 0 && hexEnd > hexStart) ? hostText.Substring (hexStart, hexEnd - hexStart) : "";
            string hexCode = StripComments (hexSection);
            Check (hexSection.Length > 0 && !hexCode.Contains ("ShowNotice"),
                   "в интерактивном hex-пути НЕТ блокирующего ShowNotice (взаимная блокировка UI-потока с уже ждущим диалогом)");
            Check (hexSection.Contains ("ToastNote (NbtHexModel.HexSizeError)"), "отказ валидации hex-диалога показывается Toast'ом");
            Check (hexSection.Contains ("Gate g = new Gate ()") && hexSection.Contains ("RunDialog (g, delegate"),
                   "hex-редактор построен на той же блокирующей машинерии (Gate + RunDialog + RunOnUiThread)");
            Check (hexSection.Contains ("new CancelWatcher (g)") && hexSection.Contains ("new DismissWatcher (g)"),
                   "hex-диалог подключает тех же слушателей cancel/dismiss («назад» и Abandon = отмена)");
            Check (!hexCode.Contains ("DataNode"), "интерактивный hex-путь не трогает модель данных (только HexDocument)");
            Check (hexSection.Contains ("Accepted"), "исход hex-диалога читается из гейта (Accepted)");

            // ---- (4) ресурсы подписей: имена, значения и зафиксированные ловушки ----
            string stringsText = File.ReadAllText (stringsPath);
            MatchCollection found = Regex.Matches (stringsText, "<string name=\"([A-Za-z0-9_]+)\">([^<]*)</string>");

            Dictionary<string, string> values = new Dictionary<string, string> ();
            int dupes = 0;
            foreach (Match mm in found) {
                if (values.ContainsKey (mm.Groups[1].Value))
                    dupes++;

                values[mm.Groups[1].Value] = mm.Groups[2].Value;
            }

            EqI (dupes, 0, "в strings.xml нет дублирующихся имён подписей");
            Check (found.Count >= 61, "подписей в strings.xml не меньше 61 (36 прежних + 25 новых S10b), факт=" + Num (found.Count));

            foreach (string name in HexButtonNames) {
                string value;
                bool has = values.TryGetValue (name, out value);
                Check (has, "подпись " + name + " объявлена в strings.xml");

                if (has) {
                    int want = Array.IndexOf (HexButtonNames, name);
                    EqS (value, HexButtonValues[want], "значение " + name + " = " + HexButtonValues[want] + " (ASCII, контракт uiautomator)");
                }
            }

            Check (values.ContainsKey ("ttl_hex"), "заголовок ttl_hex объявлен");
            EqS (values.ContainsKey ("ttl_hex") ? values["ttl_hex"] : null, "Edit bytes", "значение ttl_hex = `Edit bytes`");
            Check (stringsText.Contains ("ЗАГОЛОВОК ДИАЛОГА — ЛИТЕРАЛЬНАЯ СТРОКА"),
                   "в strings.xml зафиксирована ловушка: заголовок диалога — литерал, не SetMessage");
            Check (stringsText.Contains ("ВЫСОТА СОБСТВЕННОГО `View` В ДИАЛОГЕ — ЯВНАЯ"),
                   "в strings.xml зафиксирована ловушка: высота View в диалоге задаётся явно");

            // ---- (5) csproj: по-прежнему без пакетов и без ручных Compile-правок ----
            string androidCsproj = File.ReadAllText (csprojPath);
            Check (!androidCsproj.Contains ("<PackageReference"), "в NBTExplorer.Android.csproj по-прежнему нет PackageReference");
            Check (!androidCsproj.Contains ("HexView"), "HexView.cs попадает в APK glob'ом SDK — правка csproj не потребовалась");
            Check (!androidCsproj.Contains ("<Compile Include"), "в csproj нет ручных Compile Include (иначе новый файл можно было бы забыть)");

            // ---- (6) HexView реально лежит в каталоге проекта (то есть попадает в APK) ----
            string[] others = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            bool viewInProject = false;
            foreach (string path in others) {
                if (Path.GetFileName (path) == "HexView.cs")
                    viewInProject = true;
            }
            Check (viewInProject, "HexView.cs лежит в каталоге проекта (собирается тем же glob'ом, что и остальные файлы)");
            Check (others.Length >= 11, "в каталоге проекта не меньше 11 исходников (добавлен HexView.cs), факт=" + Num (others.Length));

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  main
        // ------------------------------------------------------------------

        // Модель при чтении NBT-файла не закрывает все потоки (`NBTFile.GetDataInputStream` в
        // NbtFileDataNode.ExpandCore), поэтому временный каталог может быть ещё занят процессом:
        // чистка — best-effort с повторами, её провал НЕ является проверкой (только NOTE).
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
            _workDir = Path.Combine (_repoRoot, ".tmp", "s10work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s10probe: чистый hex-слой массивных тегов (файлы Android-проекта, подключённые в net8.0-зонд)");
            Console.WriteLine ("контекст: культура процесса = " + CultureInfo.CurrentCulture.Name
                               + ", CodePage=" + Encoding.Default.WebName
                               + ", BitConverter.IsLittleEndian=" + (BitConverter.IsLittleEndian ? "true" : "false"));
            Console.WriteLine ("временный каталог (все мутации только здесь): " + _workDir);
            Console.WriteLine ();

            string levelPath = Fixture (LevelRel);

            string levelShaBefore = File.Exists (levelPath) ? Sha256 (levelPath) : null;
            long levelSizeBefore = File.Exists (levelPath) ? new FileInfo (levelPath).Length : -1;

            EqL (levelSizeBefore, 1140L, "фикстура level.dat 1_8_3: размер 1140 B");
            EqS (levelShaBefore, LevelSha, "фикстура level.dat: sha256 совпал с манифестом Tests\\Fixtures\\FIXTURES.md ДО прогона");

            try {
                ConstChecks ();
                FormatChecks ();
                RoundTripChecks ();
                ParsePositiveChecks ();
                ParseNegativeChecks ();
                ValidateChecks ();
                CaretChecks ();
                TypingChecks ();
                EditingChecks ();
                BulkChecks ();
                RowMathChecks ();
                ModelByteArrayChecks ();
                ModelArrayEndianChecks ();
                LogLineChecks ();
                SourceDisciplineChecks ();
                StatusAndRealCaretChecks ();
                LayoutChecks ();
                HexViewDisciplineChecks ();
            } finally {
                TryDeleteTree (_workDir);
            }

            string levelShaAfter = File.Exists (levelPath) ? Sha256 (levelPath) : null;
            long levelSizeAfter = File.Exists (levelPath) ? new FileInfo (levelPath).Length : -1;

            EqS (levelShaAfter, levelShaBefore, "исходный level.dat НЕ изменён (sha256 ДО == ПОСЛЕ)");
            EqL (levelSizeAfter, levelSizeBefore, "исходный level.dat НЕ изменён (размер ДО == ПОСЛЕ)");
            EqS (levelShaAfter, LevelSha, "исходный level.dat побайтово равен эталону манифеста ПОСЛЕ прогона");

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
