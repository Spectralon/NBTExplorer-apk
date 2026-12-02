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
                   "обработчик позиционирует документ в конец — на всех ветках caret= == bytes=, sel= == 0");
            Check (hostText.Contains ("doc.ReplaceAll (parsed)"),
                   "принятые данные идут через HexDocument.ReplaceAll (тот же документ, что и для лога)");
            EqI (CountOccurrences (hostText, "LogHexForm ("), 7,
                 "обёртка HEX-печати: одно определение + шесть вызовов (DTO null, data.Data null, cancel, отказ разбора, отказ кратности, ok)");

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
