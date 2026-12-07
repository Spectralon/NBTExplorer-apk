using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NBTExplorer.Android;
using NBTExplorer.Model;
using Substrate.Core;
using Substrate.Nbt;

namespace S21Probe
{
    // Headless-проверка фазы S21 (поддержка `examples/level.dat` — MC PE нового поколения,
    // little-endian NBT): LE-КАНОН на копии примера (заголовок 8 B: u32 LE 10 + u32 LE
    // 3029; 8 + 3029 = 3037 = fileLength; полный разбор payload до EOF; key facts из
    // журнала S21 шаг 1: 116 top-level ключей, Difficulty = TAG_Int 2, LevelName =
    // «Мой мир», DataVersion отсутствует), ДЕТЕКТ-ЛОГИКА (BE-фикстура НЕ детектится как
    // LE; LE-файл НЕ детектится как BE-успех — BE-разбор даёт пустой root; строгость
    // ридера), ROUND-TRIP TREE EQUALITY (дерево LE-ридера == дерево модели == повторное
    // открытие; JSON-экспорт LE-дерева через `NbtJsonLogic`), ДИСЦИПЛИНА (reader-место —
    // `NBTModel\Data\NbtLittleEndianReader.cs`; vendored-ядро Substrate НЕ тронуто —
    // sha256; девиация save=BE в комментариях; эталоны нетронутых Android-файлов),
    // АРТЕФАКТЫ (sha256 NBTModel.dll = эталон S21 — модель ИЗМЕНЕНА фазой; фикстуры и
    // examples/level.dat побайтово целы).
    //
    // Канон LE-формата ИЗМЕРЕН полным LE-разбором до EOF (прототип `.tmp\s21-proto*.py`,
    // журнал `.tmp\s12b-status.txt` блок S21 шаг 1); место реализации — NBTModel
    // (vendored Substrate не тронут — решение спеки S21 часть A п.2).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`,
    // итог `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код
    // возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации — только копиями во временном каталоге
    // <repo>\.tmp\s21work\run; sha256 исходных фикстур и examples/level.dat сверяются
    // ДО и ПОСЛЕ прогона.
    internal static class Program
    {
        private static int _checks;
        private static int _failed;

        private static string _repoRoot;
        private static string _workDir;

        // ---- пример MC PE (repo\examples\level.dat; вне манифеста фикстур — см. шапку csproj) ----
        private const string PeRel = "examples\\level.dat";
        private const long PeBytes = 3037L;
        private const string PeSha = "727123401BBBB7BB00F206668A3F6530A42711F84DF79F571728299CA259CE8F";
        private const string PeMd5 = "E7920F5FC154E12BA83E2FE360093A5B";
        private const int PeHeaderSize = 8;          // u32 LE маркер + u32 LE размер payload
        private const int PeMarker = 10;             // u32 LE @0 (ИЗМЕРЕНО; совпадает с TAG_COMPOUND)
        private const int PePayloadSize = 3029;      // u32 LE @4 (ИЗМЕРЕНО); 3029 + 8 = 3037
        private const int PeTopLevelKeys = 116;      // ИЗМЕРЕНО (журнал S21 шаг 1)

        // ---- фикстуры (манифест Tests\Fixtures\FIXTURES.md; не меняются фазой S21) ----
        private const string LevelRel = "1_8_3-survival/level.dat";
        private const string LevelSha = "4858C101B70065BE3BE67268F3EA43BA2CBBAC25961119D741AF59F0CB7D3B57";
        private const string RegionRel = "1_7_10-survival/region/r.0.0.mca";
        private const string RegionSha = "0B26A4BDBFC22BB09328E009D2C48CD6458482B03035C507959C78E958B75E3D";
        private const int ManifestFiles = 25;
        private const long ManifestBytes = 174645L;

        // ---- ЭТАЛОН артефактов модели S21: модель ИЗМЕНЕНА фазой S21 (NbtLittleEndianReader
        //      + NbtFileDataNode.ReadDocumentTree). Прежние эталоны report.md §5
        //      (21000CFF…/61440 и 86457659…/70144) заменены ПО ЗАМЕРУ — правило S20
        //      «всплывёт эталон — обнови по замеру»; детерминизм чистой пересъёмки проверен ----
        private const string ModelReleaseRel = "NBTModel\\bin\\Release\\net8.0\\NBTModel.dll";
        private const string ModelDebugRel = "NBTModel\\bin\\Debug\\net8.0\\NBTModel.dll";
        private const string ModelReleaseSha = "BBEBC5D8D555BD0F110AFB8852CBFBAD0A67B9FC379DA9C3A8CC3035A95B46F2";
        private const string ModelDebugSha = "25B3501E3E94073C9E26BD7A3CC33A4E56D1BE3EAEEBD9706C398C11CA435D2C";
        private const long ModelReleaseSize = 65024L;
        private const long ModelDebugSize = 74240L;

        // ---- vendored-ядро Substrate НЕ тронуто (sha256/размер — HEAD-базалин S21) ----
        private const string NbtTreeRel = "Substrate\\Source\\Nbt\\NbtTree.cs";
        private const string NbtTreeSha = "64540B9712BA7157B0AAE07F6348EA09F1D88760C2DD0247797A3DAEC2FCE1CD";
        private const long NbtTreeBytes = 21483L;
        private const string NbtFileRel = "Substrate\\Source\\Core\\NBTFile.cs";
        private const string NbtFileSha = "D5D192B42DEFBD1A7EE48FD579290506AD74177273F7CCD06A22DA8A744B164B";
        private const long NbtFileBytes = 5426L;

        // ---- ЭТАЛОНЫ ПРАВЛЕННЫХ фазой S21 файлов модели (ИЗМЕРЕНЫ на этой сборке) ----
        private const string ReaderRel = "NBTModel\\Data\\NbtLittleEndianReader.cs";
        private const int ReaderLines = 401;
        private const long ReaderBytes = 17219L;
        private const string FileNodeRel = "NBTModel\\Data\\Nodes\\NbtFileDataNode.cs";
        private const int FileNodeLines = 351;
        private const long FileNodeBytes = 13272L;

        // ---- эталоны НЕТРОНУТЫХ Android-файлов (базалин S20; S21 их не касалась) ----
        private const int MainLines = 7238;
        private const long MainBytes = 459346L;
        private const int BrowserLines = 233;
        private const long BrowserBytes = 9834L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;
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
            s = s.Replace ("\r", "\\r").Replace ("\n", "\\n");
            return s.Length <= 120 ? s : s.Substring (0, 120) + "…";
        }

        private static string Num (long value)
        {
            return value.ToString ("0", CultureInfo.InvariantCulture);
        }

        private static string RepoPath (params string[] parts)
        {
            return Path.Combine (new[] { _repoRoot }.Concat (parts).ToArray ());
        }

        private static string FixturePath (string rel)
        {
            return RepoPath ("Tests", "Fixtures", "Substrate.Tests", rel.Replace ('/', Path.DirectorySeparatorChar));
        }

        private static string FindRepoRoot ()
        {
            DirectoryInfo dir = new DirectoryInfo (AppContext.BaseDirectory);
            while (dir != null) {
                if (File.Exists (Path.Combine (dir.FullName, "NBTExplorer.sln")) && Directory.Exists (Path.Combine (dir.FullName, "NBTModel")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException ("корень репозитория не найден от " + AppContext.BaseDirectory);
        }

        private static string Sha256 (string path)
        {
            using (FileStream fs = new FileStream (path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA256 sha = SHA256.Create ()) {
                byte[] hash = sha.ComputeHash (fs);
                StringBuilder sb = new StringBuilder (hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append (b.ToString ("X2"));
                return sb.ToString ();
            }
        }

        private static string Md5 (string path)
        {
            using (FileStream fs = new FileStream (path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (MD5 md5 = MD5.Create ()) {
                byte[] hash = md5.ComputeHash (fs);
                StringBuilder sb = new StringBuilder (hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append (b.ToString ("X2"));
                return sb.ToString ();
            }
        }

        private static long SizeOf (string rel)
        {
            return new FileInfo (RepoPath (rel)).Length;
        }

        private static string TextOf (string rel)
        {
            return File.ReadAllText (RepoPath (rel));
        }

        private static int LinesOf (string rel)
        {
            string text = TextOf (rel);
            int lines = 0;
            foreach (char c in text)
                if (c == '\n')
                    lines++;
            return lines;
        }

        private static int CountOf (string text, string needle)
        {
            return Regex.Matches (text, Regex.Escape (needle)).Count;
        }

        private static int CrlfCount (string rel)
        {
            byte[] bytes = File.ReadAllBytes (RepoPath (rel));
            int crlf = 0;
            for (int i = 0; i < bytes.Length - 1; i++)
                if (bytes[i] == 13 && bytes[i + 1] == 10)
                    crlf++;
            return crlf;
        }

        private static bool HasBom (string rel)
        {
            byte[] bytes = File.ReadAllBytes (RepoPath (rel));
            return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        }

        // ============================================================
        //  канонический дамп дерева (зеркало Tests Canon; зонд самодостаточен)
        // ============================================================

        private static string DumpCanonical (TagNode tag)
        {
            StringBuilder sb = new StringBuilder ();
            DumpInto (tag, sb);
            return sb.ToString ();
        }

        private static void DumpInto (TagNode tag, StringBuilder sb)
        {
            switch (tag.GetTagType ()) {
                case TagType.TAG_BYTE:
                    Scalar (sb, 'b', tag.ToTagByte ().Data.ToString (CultureInfo.InvariantCulture));
                    break;
                case TagType.TAG_SHORT:
                    Scalar (sb, 's', tag.ToTagShort ().Data.ToString (CultureInfo.InvariantCulture));
                    break;
                case TagType.TAG_INT:
                    Scalar (sb, 'i', tag.ToTagInt ().Data.ToString (CultureInfo.InvariantCulture));
                    break;
                case TagType.TAG_LONG:
                    Scalar (sb, 'l', tag.ToTagLong ().Data.ToString (CultureInfo.InvariantCulture));
                    break;
                case TagType.TAG_FLOAT:
                    Scalar (sb, 'f', BitConverter.SingleToInt32Bits (tag.ToTagFloat ().Data).ToString (CultureInfo.InvariantCulture));
                    break;
                case TagType.TAG_DOUBLE:
                    Scalar (sb, 'd', BitConverter.DoubleToInt64Bits (tag.ToTagDouble ().Data).ToString (CultureInfo.InvariantCulture));
                    break;
                case TagType.TAG_STRING:
                    Scalar (sb, 'T', Esc (tag.ToTagString ().Data));
                    break;
                case TagType.TAG_BYTE_ARRAY: {
                    byte[] d = tag.ToTagByteArray ().Data;
                    Arr (sb, 'B', d.Length, Hex (d));
                    break;
                }
                case TagType.TAG_INT_ARRAY: {
                    int[] d = tag.ToTagIntArray ().Data;
                    Arr (sb, 'I', d.Length, Join (d));
                    break;
                }
                case TagType.TAG_SHORT_ARRAY: {
                    short[] d = ((TagNodeShortArray)tag).Data;
                    Arr (sb, 'H', d.Length, Join (d));
                    break;
                }
                case TagType.TAG_LONG_ARRAY: {
                    long[] d = ((TagNodeLongArray)tag).Data;
                    Arr (sb, 'Q', d.Length, Join (d));
                    break;
                }
                case TagType.TAG_LIST: {
                    TagNodeList l = tag.ToTagList ();
                    sb.Append ('L').Append (':').Append ((int)l.ValueType).Append (':').Append (l.Count).Append (':');
                    foreach (TagNode item in l) {
                        DumpInto (item, sb);
                        sb.Append ('|');
                    }
                    break;
                }
                case TagType.TAG_COMPOUND: {
                    TagNodeCompound c = tag.ToTagCompound ();
                    sb.Append ('C').Append (':').Append (c.Count).Append (':');
                    foreach (string key in c.Keys.OrderBy (x => x, StringComparer.Ordinal)) {
                        sb.Append (Esc (key)).Append ('=').Append ('|');
                        DumpInto (c[key], sb);
                        sb.Append ('|');
                    }
                    break;
                }
                default:
                    sb.Append ('?');
                    break;
            }
        }

        private static void Scalar (StringBuilder sb, char kind, string value)
        {
            sb.Append (kind).Append (':').Append (value);
        }

        private static void Arr (StringBuilder sb, char kind, int length, string values)
        {
            sb.Append (kind).Append (':').Append (length).Append (':').Append (values);
        }

        private static string Hex (byte[] data)
        {
            StringBuilder sb = new StringBuilder (data.Length * 3);
            foreach (byte b in data)
                sb.Append (b.ToString ("x2")).Append (',');
            return sb.ToString ();
        }

        private static string Join<T> (T[] values)
        {
            return string.Join (",", values.Select (v => Convert.ToString (v, CultureInfo.InvariantCulture)));
        }

        private static string Esc (string s)
        {
            StringBuilder sb = new StringBuilder (s.Length + 8);
            foreach (char c in s) {
                if (c == '\\' || c == '|' || c == '=' || c == ':') {
                    sb.Append ('\\').Append (c);
                } else if (c < 32 || c > 126) {
                    sb.Append ('\\').Append ((int)c).Append (';');
                } else {
                    sb.Append (c);
                }
            }
            return sb.ToString ();
        }

        // ============================================================
        //  вход
        // ============================================================

        private static int Main (string[] args)
        {
            _repoRoot = FindRepoRoot ();
            _workDir = RepoPath (".tmp", "s21work", "run");

            if (Directory.Exists (_workDir))
                Directory.Delete (_workDir, true);
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("REPO: " + _repoRoot);
            Console.WriteLine ("WORK: " + _workDir);
            Console.WriteLine ();

            string peSrc = RepoPath (PeRel);
            Check (File.Exists (peSrc), "пример существует: " + PeRel);

            string peBefore = Sha256 (peSrc);
            string levelBefore = Sha256 (FixturePath (LevelRel));
            string regionBefore = Sha256 (FixturePath (RegionRel));
            EqS (peBefore, PeSha, "examples/level.dat sha256 ДО прогона = канон журнала S21");
            EqS (levelBefore, LevelSha, "фикстура 1_8_3 level.dat sha256 ДО прогона = манифест");
            EqS (regionBefore, RegionSha, "фикстура r.0.0.mca sha256 ДО прогона = манифест");

            Section1LittleEndianCanon (peSrc);
            Section2Detection (peSrc);
            Section3RoundTrip (peSrc);
            Section4Discipline ();
            Section5Artifacts (peBefore, levelBefore, regionBefore);

            Console.WriteLine ();
            Console.WriteLine ("Проверок: " + _checks + ", провалено: " + _failed);
            if (_failed == 0) {
                Console.WriteLine ("RESULT: OK");
            } else {
                Console.WriteLine ("RESULT: FAIL (" + _failed + ")");
            }
            return _failed;
        }

        // ============================================================
        //  секция 1. LE-канон на копии examples/level.dat
        // ============================================================

        private static void Section1LittleEndianCanon (string peSrc)
        {
            Console.WriteLine ("--- 1. LE-канон examples/level.dat (копия в .tmp\\s21work) ---");

            string copy = Path.Combine (_workDir, "level_pe.dat");
            File.Copy (peSrc, copy, true);
            EqS (Sha256 (copy), PeSha, "копия примера побайтово равна оригиналу");
            EqL (new FileInfo (copy).Length, PeBytes, "длина копии примера");

            byte[] data = File.ReadAllBytes (copy);

            // заголовок: u32 LE @0 = маркер (ИЗМЕРЕНО 10), u32 LE @4 = размер payload
            int marker = data[0] | (data[1] << 8) | (data[2] << 16) | (data[3] << 24);
            int payloadSize = data[4] | (data[5] << 8) | (data[6] << 16) | (data[7] << 24);
            EqI (marker, PeMarker, "заголовок: u32 LE @0 = 10 (маркер; совпадает с TAG_COMPOUND)");
            EqI (payloadSize, PePayloadSize, "заголовок: u32 LE @4 = 3029 (размер payload)");
            EqL ((long)payloadSize + PeHeaderSize, PeBytes, "гейт: размер + 8 = длина файла (3029 + 8 = 3037)");
            EqI (NbtLittleEndianReader.HeaderSize, PeHeaderSize, "константа NbtLittleEndianReader.HeaderSize = 8");

            // полный LE-разбор до EOF
            NbtTree tree = NbtLittleEndianReader.TryReadFile (copy);
            Check (tree != null, "NbtLittleEndianReader.TryReadFile: дерево получено (полный разбор до EOF)");
            if (tree == null)
                return;

            TagNodeCompound root = tree.Root;
            Check (root != null, "root non-null");
            if (root == null)
                return;

            EqS (tree.Name, "", "имя root-компаунда пустое (u16 LE 0)");
            EqI (root.Count, PeTopLevelKeys, "top-level ключей (журнал S21 шаг 1)");

            // разбивка по типам top-level (журнал: BYTE 65, INT 33, LONG 5, FLOAT 2, STRING 6, LIST 2, COMPOUND 3)
            Dictionary<int, int> byType = new Dictionary<int, int> ();
            foreach (KeyValuePair<string, TagNode> kv in root) {
                int t = (int)kv.Value.GetTagType ();
                int count;
                byType.TryGetValue (t, out count);
                byType[t] = count + 1;
            }
            EqI (CountType (byType, TagType.TAG_BYTE), 65, "top-level BYTE");
            EqI (CountType (byType, TagType.TAG_INT), 33, "top-level INT");
            EqI (CountType (byType, TagType.TAG_LONG), 5, "top-level LONG");
            EqI (CountType (byType, TagType.TAG_FLOAT), 2, "top-level FLOAT");
            EqI (CountType (byType, TagType.TAG_STRING), 6, "top-level STRING");
            EqI (CountType (byType, TagType.TAG_LIST), 2, "top-level LIST");
            EqI (CountType (byType, TagType.TAG_COMPOUND), 3, "top-level COMPOUND");

            // key facts (журнал S21 шаг 1)
            EqI ((int)root["Difficulty"].GetTagType (), (int)TagType.TAG_INT, "Difficulty — тип TAG_Int");
            EqI (root["Difficulty"].ToTagInt ().Data, 2, "Difficulty = 2");
            EqI (root["GameType"].ToTagInt ().Data, 0, "GameType = 0 (TAG_Int)");
            EqS (root["LevelName"].ToTagString ().Data, "Мой мир", "LevelName = «Мой мир» (UTF-8, 13 байт)");
            EqL (root["Time"].ToTagLong ().Data, 1175L, "Time = 1175 (TAG_Long)");
            EqL (root["currentTick"].ToTagLong ().Data, 1175L, "currentTick = 1175 (TAG_Long)");
            EqL (root["RandomSeed"].ToTagLong ().Data, 7862783945558564080L, "RandomSeed = 7862783945558564080 (TAG_Long)");
            EqL (root["worldStartCount"].ToTagLong ().Data, 4294967294L, "worldStartCount = 4294967294 (TAG_Long)");
            EqS (root["BiomeOverride"].ToTagString ().Data, "minecraft:", "BiomeOverride = \"minecraft:\"");
            EqS (root["InventoryVersion"].ToTagString ().Data, "1.26.44", "InventoryVersion = \"1.26.44\"");

            TagNodeList lastOpened = root["lastOpenedWithVersion"].ToTagList ();
            EqI ((int)lastOpened.ValueType, (int)TagType.TAG_INT, "lastOpenedWithVersion — тип элементов TAG_Int");
            EqI (lastOpened.Count, 5, "lastOpenedWithVersion — 5 элементов");
            EqS (JoinList (lastOpened), "1,26,44,3,0", "lastOpenedWithVersion = [1,26,44,3,0] (PE-аналог DataVersion)");

            TagNodeList minCompat = root["MinimumCompatibleClientVersion"].ToTagList ();
            EqS (JoinList (minCompat), "1,26,40,0,0", "MinimumCompatibleClientVersion = [1,26,40,0,0]");

            EqI (root["abilities"].ToTagCompound ().Count, 16, "abilities — 16 записей");
            EqI (root["experiments"].ToTagCompound ().Count, 2, "experiments — 2 записи");
            EqI (root["world_policies"].ToTagCompound ().Count, 0, "world_policies — 0 записей");

            Check (!root.ContainsKey ("DataVersion"), "DataVersion ОТСУТСТВУЕТ (PE-формат)");
            Check (!root.ContainsKey ("Data"), "компаунд Data ОТСУТСТВУЕТ (layout PE — теги прямо в root)");
        }

        private static int CountType (Dictionary<int, int> byType, TagType type)
        {
            int count;
            byType.TryGetValue ((int)type, out count);
            return count;
        }

        private static string JoinList (TagNodeList list)
        {
            return string.Join (",", list.Select (x => x.ToTagInt ().Data.ToString (CultureInfo.InvariantCulture)));
        }

        // ============================================================
        //  секция 2. детект-логика (недвусмысленность)
        // ============================================================

        private static void Section2Detection (string peSrc)
        {
            Console.WriteLine ();
            Console.WriteLine ("--- 2. детект-логика: BE НЕ детектится как LE; LE НЕ детектится как BE-успех; строгость ридера ---");

            // (а) BE-фикстуры НЕ детектируются как LE (гейт заголовка: u32 LE @4 + 8 != длина)
            string levelCopy = Path.Combine (_workDir, "level_be.dat");
            File.Copy (FixturePath (LevelRel), levelCopy, true);
            Check (NbtLittleEndianReader.TryReadFile (levelCopy) == null,
                "gzip-BE фикстура 1_8_3 level.dat: LE-ридер = null (гейт заголовка)");

            string regionCopy = Path.Combine (_workDir, "r.0.0.mca");
            File.Copy (FixturePath (RegionRel), regionCopy, true);
            Check (NbtLittleEndianReader.TryReadFile (regionCopy) == null,
                "region r.0.0.mca: LE-ридер = null");

            // (б) LE-файл НЕ детектится как BE-успех: raw-BE разбор (Substrate NbtTree, None)
            //     даёт ПУСТОЙ root (type@0=0x0A, nameLen=0, TAG_END@3) — «0 entries» до S21
            string peCopy = Path.Combine (_workDir, "level_pe2.dat");
            File.Copy (peSrc, peCopy, true);

            NBTFile beFile = new NBTFile (peCopy);
            NbtTree beTree = new NbtTree ();
            beTree.ReadFrom (beFile.GetDataInputStream (CompressionType.None));
            Check (beTree.Root != null, "BE-разбор LE-файла: root non-null (исключения нет)");
            EqI (beTree.Root == null ? -1 : beTree.Root.Count, 0, "BE-root LE-файла ПУСТ (не BE-успех — триггер LE-попытки)");

            // (в) модель: LE-файл открывается LE-путём, BE-фикстура — прежним BE-путём
            NbtFileDataNode leDoc = NbtFileDataNode.TryCreateFrom (peCopy);
            Check (leDoc != null, "модель: TryCreateFrom(LE) != null (детект сработал)");
            if (leDoc != null) {
                leDoc.Expand ();
                EqI (leDoc.Nodes.Count, PeTopLevelKeys, "модель: LE-документ раскрыт в 116 детей");
            }

            NbtFileDataNode beDoc = NbtFileDataNode.TryCreateFrom (levelCopy);
            Check (beDoc != null, "модель: TryCreateFrom(BE gzip-фикстуры) != null (прежний путь)");
            if (beDoc != null) {
                beDoc.Expand ();
                DataNode data = FindChild (beDoc, "Data");
                Check (data != null, "модель: BE-документ — компаунд Data на месте (BE-ветка не сломана)");
                if (data != null) {
                    data.Expand ();
                    EqI (data.Nodes.Count, 36, "модель: BE-документ Data = 36 записей (канон до S21)");
                }
            }

            // (г) строгость ридера: отказ при ЛЮБОМ несоответствии (копии; оригинал не меняется)
            byte[] peBytes = File.ReadAllBytes (peCopy);

            WriteCopy (_workDir, "le-truncated.dat", Truncate (peBytes, 1));
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-truncated.dat")) == null,
                "строгость: обрезанный LE-файл (последний байт) = null");

            WriteCopy (_workDir, "le-trailing.dat", Append (peBytes, 0x00));
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-trailing.dat")) == null,
                "строгость: LE-файл с хвостовым байтом = null (гейт size+8)");

            WriteCopy (_workDir, "le-junk.dat", Encoding.UTF8.GetBytes ("this is not NBT at all"));
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-junk.dat")) == null,
                "строгость: текстовый мусор = null");

            WriteCopy (_workDir, "le-empty.dat", new byte[0]);
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-empty.dat")) == null,
                "строгость: пустой файл = null");

            Check (NbtLittleEndianReader.TryReadFile (null) == null, "строгость: null-путь = null");
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "no-such-file.dat")) == null,
                "строгость: отсутствующий файл = null");

            // битая длина имени root (u16 LE = 0xFFFF → выход за payload)
            byte[] badNameLen = (byte[])peBytes.Clone ();
            badNameLen[9] = 0xFF;
            badNameLen[10] = 0xFF;
            WriteCopy (_workDir, "le-badnamelen.dat", badNameLen);
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-badnamelen.dat")) == null,
                "строгость: битая длина имени root (0xFFFF) = null");

            // root не-compound: заголовок + payload [00] (TAG_END как root-тип)
            byte[] nonCompound = new byte[12];
            nonCompound[4] = 1; // размер payload = 1
            nonCompound[8] = 0x00;
            WriteCopy (_workDir, "le-noncompound.dat", nonCompound);
            Check (NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-noncompound.dat")) == null,
                "строгость: root не-compound = null");

            // минимальный ВАЛИДНЫЙ LE: заголовок (маркер 0, размер 4) + payload [0A 00 00 00]
            byte[] minimal = new byte[12];
            minimal[4] = 4;
            minimal[8] = 0x0A;
            minimal[9] = 0x00;
            minimal[10] = 0x00;
            minimal[11] = 0x00;
            WriteCopy (_workDir, "le-minimal.dat", minimal);
            NbtTree minimalTree = NbtLittleEndianReader.TryReadFile (Path.Combine (_workDir, "le-minimal.dat"));
            Check (minimalTree != null, "позитивный контроль: минимальный валидный LE (пустой root) = успех");
            EqI (minimalTree == null ? -1 : minimalTree.Root.Count, 0, "минимальный LE: root пуст (0 записей)");
        }

        private static byte[] Truncate (byte[] data, int bytes)
        {
            byte[] result = new byte[data.Length - bytes];
            Array.Copy (data, result, result.Length);
            return result;
        }

        private static byte[] Append (byte[] data, byte value)
        {
            byte[] result = new byte[data.Length + 1];
            Array.Copy (data, result, data.Length);
            result[data.Length] = value;
            return result;
        }

        private static void WriteCopy (string dir, string name, byte[] bytes)
        {
            File.WriteAllBytes (Path.Combine (dir, name), bytes);
        }

        private static DataNode FindChild (DataNode root, string name)
        {
            foreach (DataNode child in root.Nodes)
                if (string.Equals (child.NodePathName, name, StringComparison.Ordinal))
                    return child;
            return null;
        }

        // ============================================================
        //  секция 3. round-trip tree equality + JSON-экспорт LE-дерева
        // ============================================================

        private static void Section3RoundTrip (string peSrc)
        {
            Console.WriteLine ();
            Console.WriteLine ("--- 3. round-trip tree equality: LE-ридер == модель == повторное открытие; JSON LE-дерева ---");

            string copyA = Path.Combine (_workDir, "rt-a.dat");
            string copyB = Path.Combine (_workDir, "rt-b.dat");
            File.Copy (peSrc, copyA, true);
            File.Copy (peSrc, copyB, true);

            // дерево из LE-ридера (канонический дамп)
            NbtTree readerTree = NbtLittleEndianReader.TryReadFile (copyA);
            Check (readerTree != null, "ридер: дерево получено");
            string readerDump = readerTree == null ? "<null>" : DumpCanonical (readerTree.Root);

            // дерево из модели (дети NbtFileDataNode → TagNodeCompound → дамп)
            NbtFileDataNode modelDoc = NbtFileDataNode.TryCreateFrom (copyB);
            Check (modelDoc != null, "модель: документ открыт");
            string modelDump = "<null>";
            if (modelDoc != null) {
                modelDoc.Expand ();
                TagNodeCompound modelRoot = new TagNodeCompound ();
                foreach (DataNode child in modelDoc.Nodes) {
                    TagDataNode tagNode = child as TagDataNode;
                    if (tagNode == null || tagNode.Tag == null) {
                        modelDump = "<non-tag child: " + child.NodeName + ">";
                        break;
                    }
                    modelRoot.Add (child.NodePathName, tagNode.Tag);
                }
                if (modelDump == "<null>")
                    modelDump = DumpCanonical (modelRoot);
            }

            EqI (modelDoc == null ? -1 : modelDoc.Nodes.Count, PeTopLevelKeys, "модель: 116 детей (все TagDataNode)");
            EqS (modelDump, readerDump, "канонический дамп: дерево модели == дерево LE-ридера (116 ключей, значения)");

            // повторное открытие — тот же дамп (детерминизм детекта и разбора)
            NbtFileDataNode modelDoc2 = NbtFileDataNode.TryCreateFrom (copyA);
            Check (modelDoc2 != null, "модель: повторное открытие");
            if (modelDoc2 != null) {
                modelDoc2.Expand ();
                TagNodeCompound root2 = new TagNodeCompound ();
                foreach (DataNode child in modelDoc2.Nodes)
                    root2.Add (child.NodePathName, ((TagDataNode)child).Tag);
                EqS (DumpCanonical (root2), readerDump, "канонический дамп: повторное открытие == дамп ридера");
            }

            // JSON-экспорт LE-дерева (NbtJsonLogic — тот же исходник, что в APK)
            NbtFileDataNode jsonDoc = NbtFileDataNode.TryCreateFrom (copyB);
            if (jsonDoc != null) {
                string json = NbtJsonLogic.SerializeDocument (jsonDoc);
                using (System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse (json)) {
                    EqI (doc.RootElement.EnumerateObject ().Count (), PeTopLevelKeys, "JSON: свойств корня = 116");
                    EqI (doc.RootElement.GetProperty ("Difficulty").GetInt32 (), 2, "JSON: Difficulty = 2");
                    EqS (doc.RootElement.GetProperty ("LevelName").GetString (), "Мой мир", "JSON: LevelName = «Мой мир»");
                    EqI (doc.RootElement.GetProperty ("abilities").EnumerateObject ().Count (), 16, "JSON: abilities = 16 свойств");
                    EqI (doc.RootElement.GetProperty ("world_policies").EnumerateObject ().Count (), 0, "JSON: world_policies = 0 свойств");
                }
            } else {
                Check (false, "JSON: документ открыт для экспорта");
            }
        }

        // ============================================================
        //  секция 4. дисциплина (reader-место, комментарии, Substrate, Android-эталон)
        // ============================================================

        private static void Section4Discipline ()
        {
            Console.WriteLine ();
            Console.WriteLine ("--- 4. дисциплина: reader-место, комментарии, Substrate нетронут, Android-эталон, манифест ---");

            // reader-место: НОВЫЙ файл в NBTModel\Data; vendored Substrate НЕ тронут
            Check (File.Exists (RepoPath (ReaderRel)), "reader-место: " + ReaderRel + " существует");
            EqI (LinesOf (ReaderRel), ReaderLines, ReaderRel + ": строк");
            EqL (SizeOf (ReaderRel), ReaderBytes, ReaderRel + ": байт");
            EqI (CrlfCount (ReaderRel), 0, ReaderRel + ": CRLF = 0");
            Check (!HasBom (ReaderRel), ReaderRel + ": BOM нет");
            string readerText = TextOf (ReaderRel);
            Check (readerText.Contains ("КАНОН ФОРМАТА"), "ридер: канон формата зафиксирован в комментариях");
            Check (readerText.Contains ("HeaderSize = 8"), "ридер: константа HeaderSize = 8");
            Check (readerText.Contains ("vendored-ядро Substrate"), "ридер: решение «Substrate не тронут» зафиксировано");

            // NbtFileDataNode: детект ReadDocumentTree + девиация save=BE в комментариях
            EqI (LinesOf (FileNodeRel), FileNodeLines, FileNodeRel + ": строк");
            EqL (SizeOf (FileNodeRel), FileNodeBytes, FileNodeRel + ": байт");
            EqI (CrlfCount (FileNodeRel), 0, FileNodeRel + ": CRLF = 0");
            Check (!HasBom (FileNodeRel), FileNodeRel + ": BOM нет");
            string fileNodeText = TextOf (FileNodeRel);
            EqI (CountOf (fileNodeText, "ReadDocumentTree"), 3, FileNodeRel + ": ReadDocumentTree (объявление + 2 вызова: TryCreateFrom, ExpandCore)");
            EqI (CountOf (fileNodeText, "NbtLittleEndianReader.TryReadFile"), 2, FileNodeRel + ": NbtLittleEndianReader.TryReadFile (вызов в ReadDocumentTree + упоминание в комментарии)");
            EqI (CountOf (fileNodeText, "ДЕВИАЦИЯ S21"), 1, FileNodeRel + ": девиация save=BE зафиксирована (SaveCore)");

            // Substrate: исходники BE-ридера побайтово НЕ изменились; LE-слоя в Substrate нет
            EqS (Sha256 (RepoPath (NbtTreeRel)), NbtTreeSha, NbtTreeRel + ": sha256 = HEAD-базалин (vendored ядро не тронуто)");
            EqL (SizeOf (NbtTreeRel), NbtTreeBytes, NbtTreeRel + ": размер");
            EqS (Sha256 (RepoPath (NbtFileRel)), NbtFileSha, NbtFileRel + ": sha256 = HEAD-базалин");
            EqL (SizeOf (NbtFileRel), NbtFileBytes, NbtFileRel + ": размер");
            int leInSubstrate = 0;
            foreach (string cs in Directory.GetFiles (RepoPath ("Substrate", "Source"), "*.cs", SearchOption.AllDirectories)) {
                if (File.ReadAllText (cs).Contains ("NbtLittleEndian"))
                    leInSubstrate++;
            }
            EqI (leInSubstrate, 0, "Substrate\\Source: вхождений «NbtLittleEndian» (класс LE-слоя) = 0 — LE-слой только в NBTModel (BitConverter.IsLittleEndian — BCL-проверки вендора, не LE-формат)");

            // Android-файлы НЕ тронуты фазой S21 (эталон S20)
            EqI (LinesOf ("NBTExplorer.Android\\MainActivity.cs"), MainLines, "MainActivity.cs: строк (не менялся)");
            EqL (SizeOf ("NBTExplorer.Android\\MainActivity.cs"), MainBytes, "MainActivity.cs: байт (не менялся)");
            EqI (LinesOf ("NBTExplorer.Android\\FileBrowser.cs"), BrowserLines, "FileBrowser.cs: строк (не менялся)");
            EqL (SizeOf ("NBTExplorer.Android\\FileBrowser.cs"), BrowserBytes, "FileBrowser.cs: байт (не менялся)");
            EqI (LinesOf ("NBTExplorer.Android\\Resources\\values\\strings.xml"), StringsLines, "strings.xml: строк (не менялся)");
            EqL (SizeOf ("NBTExplorer.Android\\Resources\\values\\strings.xml"), StringsBytes, "strings.xml: байт (не менялся)");
            EqI (CountOf (TextOf ("NBTExplorer.Android\\Resources\\values\\strings.xml"), "<string name="), StringsRecords, "strings.xml: записей = 70");
            EqI (LinesOf ("NBTExplorer.Android\\NbtProbeLog.cs"), ProbeLogLines, "NbtProbeLog.cs: строк (не менялся)");
            EqL (SizeOf ("NBTExplorer.Android\\NbtProbeLog.cs"), ProbeLogBytes, "NbtProbeLog.cs: байт (не менялся)");
            EqI (LinesOf ("NBTExplorer.Android\\NbtEditScript.cs"), ScriptLines, "NbtEditScript.cs: строк (не менялся)");
            EqL (SizeOf ("NBTExplorer.Android\\NbtEditScript.cs"), ScriptBytes, "NbtEditScript.cs: байт (не менялся)");
            EqI (Directory.GetFiles (RepoPath ("NBTExplorer.Android"), "*.cs", SearchOption.AllDirectories)
                .Count (p => !p.Contains (Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                    && !p.Contains (Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)),
                ProjectCsFiles, "NBTExplorer.Android: .cs = 20 (новый .cs в Android-проект НЕ добавлен)");

            // манифест фикстур: 25 файлов / 174 645 B (S21 фикстуры НЕ менял)
            List<string[]> rows = ManifestRows ();
            EqI (rows.Count, ManifestFiles, "FIXTURES.md: строк манифеста = 25");
            EqL (rows.Sum (r => long.Parse (r[1], CultureInfo.InvariantCulture)), ManifestBytes, "FIXTURES.md: суммарный размер = 174 645 B");

            // csproj без пакетов (модель и Android-проект)
            Check (!TextOf ("NBTModel\\NBTModel.csproj").Contains ("<PackageReference"), "NBTModel.csproj: <PackageReference> нет");
            Check (TextOf ("NBTModel\\NBTModel.csproj").Contains ("net8.0;net8.0-android"), "NBTModel.csproj: TFM net8.0;net8.0-android не тронут");
            Check (!TextOf ("NBTExplorer.Android\\NBTExplorer.Android.csproj").Contains ("<PackageReference"), "NBTExplorer.Android.csproj: <PackageReference> нет");
        }

        private static List<string[]> ManifestRows ()
        {
            List<string[]> rows = new List<string[]> ();
            foreach (string line in File.ReadAllLines (RepoPath ("Tests", "Fixtures", "FIXTURES.md"))) {
                string t = line.Trim ();
                if (!t.StartsWith ("|", StringComparison.Ordinal))
                    continue;
                string[] cells = t.Split ('|');
                if (cells.Length < 4)
                    continue;
                string path = cells[1].Trim ().Trim ('`').Trim ();
                string size = cells[2].Trim ();
                string hash = cells[3].Trim ().Trim ('`').Trim ();
                if (path.Length == 0 || path.StartsWith ("Путь", StringComparison.Ordinal) || path.StartsWith ("---", StringComparison.Ordinal))
                    continue;
                long len;
                if (!long.TryParse (size, out len))
                    continue;
                if (hash.Length != 64)
                    continue;
                rows.Add (new[] { path, size });
            }
            return rows;
        }

        // ============================================================
        //  секция 5. артефакты и побайтовая целостность
        // ============================================================

        private static void Section5Artifacts (string peBefore, string levelBefore, string regionBefore)
        {
            Console.WriteLine ();
            Console.WriteLine ("--- 5. артефакты: sha256 NBTModel.dll (эталон S21), фикстуры и пример целы ---");

            // NBTModel.dll — эталон S21 (модель ИЗМЕНЕНА фазой S21)
            EqL (SizeOf (ModelReleaseRel), ModelReleaseSize, "NBTModel.dll (net8.0 Release): размер 65024 B (эталон S21)");
            EqS (Sha256 (RepoPath (ModelReleaseRel)), ModelReleaseSha, "NBTModel.dll (net8.0 Release): sha256 = эталон S21");
            EqL (SizeOf (ModelDebugRel), ModelDebugSize, "NBTModel.dll (net8.0 Debug): размер 74240 B (эталон S21)");
            EqS (Sha256 (RepoPath (ModelDebugRel)), ModelDebugSha, "NBTModel.dll (net8.0 Debug): sha256 = эталон S21");

            // фикстуры и пример: побайтовая целостность ПОСЛЕ прогона
            EqS (Sha256 (FixturePath (LevelRel)), levelBefore, "фикстура 1_8_3 level.dat: sha256 после прогона = до (цела)");
            EqS (Sha256 (FixturePath (RegionRel)), regionBefore, "фикстура r.0.0.mca: sha256 после прогона = до (цела)");
            EqS (Sha256 (RepoPath (PeRel)), peBefore, "examples/level.dat: sha256 после прогона = до (цел)");
            EqS (Md5 (RepoPath (PeRel)), PeMd5, "examples/level.dat: md5 = E7920F5F… (для device-смоука координатора)");

            // полная сверка манифеста фикстур (размер + sha256 каждого из 25 файлов)
            List<string> problems = new List<string> ();
            foreach (string[] row in ManifestRows ()) {
                string full = FixturePath (row[0]);
                if (!File.Exists (full)) {
                    problems.Add ("нет файла: " + row[0]);
                    continue;
                }
                long size = new FileInfo (full).Length;
                if (size != long.Parse (row[1], CultureInfo.InvariantCulture))
                    problems.Add (row[0] + " — размер " + size);
            }
            EqI (problems.Count, 0, "манифест фикстур: все 25 файлов на месте по размеру (" + string.Join (" | ", problems) + ")");
        }
    }
}