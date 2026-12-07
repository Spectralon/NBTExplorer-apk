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

namespace S19Probe
{
    // Headless-проверка фазы S19 (ассоциации файлов «Открыть с помощью» + открытие документа
    // из Intent.Data): ЧИСТЫЙ предикат `NbtDocumentOpener.IsSupportedExtension` (канон расширений
    // ИЗМЕРЕН из `FileTypeRegistry.RegisteredTypes`), формат `NBTE-FAIL` существующим каноником
    // ЭТАЛОННЫМ печатателем и ДИСЦИПЛИНА проводки в `MainActivity.cs` (атрибуты `[IntentFilter]`,
    // ветка `Intent.Data` в OnCreate/OnNewIntent, приоритет extras, гейт расширения) +
    // НЕИЗМЕНЕННОСТЬ `Properties\AndroidManifest.xml` / `strings.xml` / `NbtProbeLog.cs`.
    //
    // Канон платформы ассоциаций ИЗМЕРЕН по исходникам AOSP 14 (копии в .tmp\s19aosp), по
    // ЗАМЕРУ НА УСТРОЙСТВЕ (координатор, adb) и портом `PatternMatcher` (секция 2):
    //   • `Intent.resolveType` резолвит MIME ТОЛЬКО для scheme content → для `file://…`-интентов
    //     без явного типа тип равен null, а `IntentFilter.findMimeType(null) = false` — фильтр
    //     С mimeType на такой интент НЕ матчится (поэтому S19 объявляет ДВА фильтра: с mimeType
    //     application/octet-stream — канон спеки — и БЕЗ mimeType — интенты с нулевым типом);
    //   • `android:host="*"` матчит любой host, в том числе пустой host URI `file:///…`
    //     (AuthorityEntry.match: wildcard mHost="" — измерено);
    //   • pathPattern = PATTERN_SIMPLE_GLOB БЕЗ backtracking: `.*\.ext` матчит только имена с
    //     ОДНОЙ точкой (`.*\.mca` — ПРОМАХ на r.0.0.mca — замер устройства), `*.ext` — промах
    //     на всех абсолютных путях, `.*ext` — промах при символах расширения в каталогах;
    //     КАНОН — pathSuffix (PATTERN_SUFFIX — literal `endsWith`): точный и детерминированный
    //     (секция 2: замеры A/B/C — промахи, D/E — канон).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (зонд S19
    // фикстуры не модифицирует вовсе).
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

        // ---- ЭТАЛОНЫ исходников ПОСЛЕ правок фазы S19 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку). Правлены фазой S19:
        //      `MainActivity.cs` (+2 атрибута [IntentFilter], ветка Intent.Data в OnCreate/
        //      OnNewIntent, резолвинг file/content, хелперы) и `NbtDocumentOpener.cs`
        //      (+предикат IsSupportedExtension). `NbtProbeLog.cs`, `NbtEditScript.cs`,
        //      `strings.xml`, `Properties\AndroidManifest.xml` НЕ менялись ----
        private const int MainLines = 7238;
        private const long MainBytes = 459346L;
        private const int OpenerLines = 217;
        private const long OpenerBytes = 12770L;
        private const int ManifestLines = 38;
        private const long ManifestBytes = 2731L;
        private const string ManifestSha = "58D12D138724CE313FD671DE78896EF645D715A9AD70F6E5F970460F98D00787";
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // Замороженные эталоны S17/S18 (S19 их НЕ трогала):
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В ПОЛНОМ тексте ИЗ ЗАМЕРА;
        //      кодовые фрагменты сверяются отдельными точными литералами) ----
        private const int IntentFilterAttrs = 3;      // launcher (НЕ тронут) + 2 S19
        private const int LauncherAttr = 1;
        private const int ActionViewRefs = 2;         // по одному в каждом S19-фильтре
        private const int ActionEditRefs = 2;
        private const int CategoryDefaultRefs = 2;
        private const int CategoryBrowsableRefs = 2;
        private const int DataSchemesLit = 2;         // { "content", "file" } в каждом S19-фильтре
        private const int DataHostLit = 2;            // host `*` в каждом S19-фильтре
        private const int DataMimeLit = 1;            // mimeType ONLY В первом S19-фильтре
        private const int DataSuffixLit = 2;          // DataPathSuffixes — в обоих S19-фильтрах
        private const int SuffixLine1Lit = 2;         // строка 1 из 9 суффиксов — в обоих фильтрах
        private const int SuffixLine2Lit = 2;         // строка 2 из 9 суффиксов — в обоих фильтрах
        private const int ResolveDataPathRefs = 3;    // объявление + вызовы OnCreate и OnNewIntent
        private const int MaterializeContentRefs = 3; // объявление + вызов + упоминание в комментарии
        private const int IsSupportedExtMainRefs = 4; // гейт file + гейт имя копии + упоминания
        private const int OnNewIntentOverride = 1;
        private const int OnCreateOverride = 1;
        private const int IntentDataRefs = 10;        // код + комментарии (ИЗМЕРЕНО)
        private const int ProbeLogFailureRefs = 60;   // прежние + 3 новых гейта S19 (ИЗМЕРЕНО)
        private const int OpenDataPathCalls = 2;      // OnCreate + OnNewIntent

        // ---- эталоны ЧИСТОТЫ NbtDocumentOpener.cs (ИЗМЕРЕНО) ----
        private const int OpenerIsSupportedExt = 1;   // только объявление (имя в комментарии не дублируется)
        private const int OpenerRegexField = 2;       // объявление + использование
        private const int OpenerNbteRefs = 5;         // прежние комментарии + 1 новый (ИЗМЕРЕНО)

        // число .cs в каталоге Android-проекта (фаза S19 новых файлов НЕ добавляла)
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

        private static int LineCount (string text)
        {
            // LF-only: число переводов строки = число строк минус хвост (файл заканчивается LF).
            int n = CountOccurrences (text ?? "", "\n");
            return n;
        }

        private static bool HasCrlf (string text)
        {
            return (text ?? "").IndexOf ("\r", StringComparison.Ordinal) >= 0;
        }

        private static bool HasBom (string path)
        {
            byte[] head = new byte[3];

            using (FileStream s = File.OpenRead (path)) {
                if (s.Read (head, 0, 3) != 3)
                    return false;
            }

            return head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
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

        // ============================================================
        //  СЕКЦИЯ 1. IsSupportedExtension: матрица + канон реестра
        // ============================================================

        private static void ExtensionMatrixChecks ()
        {
            Console.WriteLine ("--- 1. NbtDocumentOpener.IsSupportedExtension: матрица спеки, регистр, канон реестра ---");

            // матрица ИЗ СПЕКИ S19 (Часть A.4, секция 1): true
            string[] supported = new string[] {
                "level.dat", "level.dat_old", "x.mca", "x.mcr", "x.schematic", "idcounts.dat",
                // остальные расширения, ИЗМЕРЕННЫЕ из NamePattern реестра:
                "x.nbt", "x.dat_mcr", "x.bpt", "x.rc",
                // region-имена самого реестра (канон recognises их точно):
                "r.0.0.mca", "r.-1.-2.mcr", "r2.0.0.0.mca", "r2.1.-2.3.mcr",
                // служебные имена и полные пути (значимо только имя файла):
                ".dat", "/sdcard/Download/NBTExplorerTest/level.dat", "/sdcard/a.b/level.dat",
            };

            foreach (string name in supported)
                Check (NbtDocumentOpener.IsSupportedExtension (name), "поддерживается: " + Show (name));

            // матрица ИЗ СПЕКИ: false
            string[] unsupported = new string[] {
                "x.txt", "x.png", "README", "x.", "x.dat2", "x.mca.txt", "", null,
                "/sdcard/dir", "LEVEL.DAT", "Level.Dat", "x.MCA", "x.DAT",
            };

            foreach (string name in unsupported)
                Check (!NbtDocumentOpener.IsSupportedExtension (name), "НЕ поддерживается: " + Show (name));

            // хвостовой сепаратор пути (TrimEnd канона Summary()):
            Check (NbtDocumentOpener.IsSupportedExtension ("/sdcard/level.dat/"), "хвостовой '/' — имя из последнего сегмента: поддерживается");
            Check (!NbtDocumentOpener.IsSupportedExtension ("/sdcard/dir/"), "хвостовой '/' — каталог без расширения: НЕ поддерживается");

            // регистр — ИЗМЕРЕН и сверен с реестром: Regex реестра БЕЗ IgnoreCase →
            // case-sensitive и в предикате, и в самом реестре:
            Check (!NbtFileDataNode.SupportedNamePattern ("LEVEL.DAT"), "реестр (NbtFileDataNode): LEVEL.DAT = false (ИЗМЕРЕНО: Regex без IgnoreCase)");
            Check (!RegionFileDataNode.SupportedNamePattern ("R.0.0.MCA"), "реестр (RegionFileDataNode): R.0.0.MCA = false (ИЗМЕРЕНО)");
            Check (!NbtDocumentOpener.IsSupportedExtension ("LEVEL.DAT"), "предикат: LEVEL.DAT = false (регистр — как у реестра)");
            Check (!NbtDocumentOpener.IsSupportedExtension ("x.MCA"), "предикат: x.MCA = false (регистр — как у реестра)");

            // канон сверен НАПРЯМУЮ с FileTypeRegistry.RegisteredTypes: перебор записей реестра;
            // если паттерн реестра узнаёт имя — предикат обязан его узнавать (супермножество):
            string[] registrySamples = new string[] {
                "level.dat", "level.dat_old", "x.nbt", "x.schematic", "x.dat_mcr", "x.bpt",
                "x.rc", "x.dat", "r.0.0.mca", "r.-3.-7.mca", "r2.0.0.0.mcr", "idcounts.dat",
            };

            int records = 0;

            foreach (KeyValuePair<Type, FileTypeRecord> item in FileTypeRegistry.RegisteredTypes) {
                records++;
                FileTypeRecord record = item.Value;

                Check (record != null && record.NamePatternTest != null,
                    "реестр: запись " + item.Key.Name + " имеет NamePatternTest");

                foreach (string sample in registrySamples) {
                    bool recognized = false;

                    try {
                        recognized = record.NamePatternTest (sample);
                    } catch (Exception) {
                        recognized = false;
                    }

                    if (recognized)
                        Check (NbtDocumentOpener.IsSupportedExtension (sample),
                            "предикат ⊇ реестр: " + Show (sample) + " узнаёт " + item.Key.Name + " → предикат true");
                }
            }

            EqI (records, 3, "FileTypeRegistry.RegisteredTypes = 3 записи (NbtFileDataNode/RegionFileDataNode/CubicRegionDataNode)");

            // ФИКСАЦИЯ ИЗМЕРЕННОЙ ДЕВИАЦИИ: предикат РАСШИРЕНИЙ — супермножество реестра:
            // `x.mca` с любым именем поддержан предикатом, но сам реестр узнаёт только
            // region-имена `r.X.Y.*`/`r2.X.Y.Z.*` (pathSuffix intent-filter'ов S19 тоже
            // расширенионный — `.mca`; решение зафиксировано в комментариях слоя и отчёте):
            Check (NbtDocumentOpener.IsSupportedExtension ("x.mca"), "девиация (фикс): предикат x.mca = true (расширенионный)");
            Check (!NbtFileDataNode.SupportedNamePattern ("x.mca"), "реестр (NbtFileDataNode): x.mca = false (ИЗМЕРЕНО)");
            Check (!RegionFileDataNode.SupportedNamePattern ("x.mca"), "реестр (RegionFileDataNode): x.mca = false (ИЗМЕРЕНО: канон только r.X.Y.*)");
            Check (!CubicRegionDataNode.SupportedNamePattern ("x.mca"), "реестр (CubicRegionDataNode): x.mca = false (ИЗМЕРЕНО: канон только r2.X.Y.Z.*)");
            Check (NbtDocumentOpener.IsSupportedExtension ("x.mcr"), "девиация (фикс): предикат x.mcr = true (расширенионный)");
        }

        // ============================================================
        //  СЕКЦИЯ 2. ЗАМЕР ПЛАТФОРМЕННОГО МАТЧЕРА (порт AOSP PatternMatcher)
        //
        //  Дословный перенос android.os.PatternMatcher (AOSP 14, android14-release:
        //  matchGlobPattern — строки 215-293; matchPattern — строки 199-213). Замер объясняет,
        //  ПОЧЕМУ канон S19 — pathSuffix, а не pathPattern (совпадает с замером УСТРОЙСТВА
        //  координатора: `.*\.dat` матчит level.dat — match=0x508000, `.*\.mca` — ПРОМАХ на
        //  r.0.0.mca):
        //    A) regex-подобная `.*\.ext`: level.dat ДА (одна точка), r.0.0.mca НЕТ (привязка
        //       к ПЕРВОЙ '.' после "r", затем '0' ≠ 'm' — backtracking отсутствует);
        //    B) glob-форма `*.ext` (ведущая звезда): НЕТ ни на одном абсолютном пути — ведущая
        //       `*` потребляет только символы `*`, первый литерал упирается в ведущий '/';
        //    C) форма без точки `.*ext`: НЕТ для `.*dat`/`.*schematic` — символы расширения
        //       встречаются в именах каталогов (`/sdcard/`, `Download`);
        //    D) КАНОН pathSuffix (PATTERN_SUFFIX — literal endsWith): ДА для всех имён,
        //       включая r.0.0.mca; ТОЧНО отказывает mybackupdat (без точки) и x.src для `.rc`.
        // ============================================================

        // дословный перенос matchGlobPattern (AOSP PatternMatcher.java:215-293)
        private static bool MatchGlobPattern (string pattern, string match)
        {
            int NP = pattern.Length;
            if (NP <= 0)
                return match.Length <= 0;

            int NM = match.Length;
            int ip = 0, im = 0;
            char nextChar = pattern[0];

            while (ip < NP && im < NM) {
                char c = nextChar;
                ip++;
                nextChar = ip < NP ? pattern[ip] : (char) 0;
                bool escaped = c == '\\';

                if (escaped) {
                    c = nextChar;
                    ip++;
                    nextChar = ip < NP ? pattern[ip] : (char) 0;
                }

                if (nextChar == '*') {
                    if (!escaped && c == '.') {
                        if (ip >= NP - 1)
                            return true;

                        ip++;
                        nextChar = pattern[ip];

                        if (nextChar == '\\') {
                            ip++;
                            nextChar = ip < NP ? pattern[ip] : (char) 0;
                        }

                        do {
                            if (match[im] == nextChar)
                                break;
                            im++;
                        } while (im < NM);

                        if (im == NM)
                            return false;

                        ip++;
                        nextChar = ip < NP ? pattern[ip] : (char) 0;
                        im++;
                    } else {
                        do {
                            if (match[im] != c)
                                break;
                            im++;
                        } while (im < NM);

                        ip++;
                        nextChar = ip < NP ? pattern[ip] : (char) 0;
                    }
                } else {
                    if (c != '.' && match[im] != c)
                        return false;
                    im++;
                }
            }

            if (ip >= NP && im >= NM)
                return true;

            if (ip == NP - 2 && pattern[ip] == '.' && pattern[ip + 1] == '*')
                return true;

            return false;
        }

        // дословный перенос matchPattern (AOSP PatternMatcher.java:199-213):
        // 0 = PATTERN_LITERAL (equals), 1 = PATTERN_PREFIX (startsWith),
        // 2 = PATTERN_SIMPLE_GLOB (matchGlobPattern), 4 = PATTERN_SUFFIX (endsWith)
        private static bool MatchPattern (string match, string pattern, int type)
        {
            if (match == null)
                return false;

            if (type == 0)
                return pattern == match;

            if (type == 1)
                return match.StartsWith (pattern, StringComparison.Ordinal);

            if (type == 2)
                return MatchGlobPattern (pattern, match);

            if (type == 4)
                return match.EndsWith (pattern, StringComparison.Ordinal);

            return false;
        }

        private static void MatcherCanonChecks ()
        {
            Console.WriteLine ("--- 2. замер платформенного матчера (порт AOSP PatternMatcher): почему pathSuffix ---");

            const string dir = "/sdcard/Download/NBTExplorerTest";
            string levelDat = dir + "/level.dat";
            string levelDatOld = dir + "/level.dat_old";
            string region = dir + "/region/r.0.0.mca";
            string cubic = dir + "/region/r2.0.0.0.mcr";
            string schematic = dir + "/x.schematic";
            string idcounts = dir + "/idcounts.dat";
            string txt = dir + "/x.txt";
            string png = dir + "/x.png";
            string noExt = dir + "/mybackupdat";   // конец "dat" БЕЗ точки
            string srcFile = dir + "/x.src";       // конец, похожий на ".rc"

            // A) СТАРАЯ regex-подобная форма — промах на именах с точками внутри (замер устройства):
            Check (MatchPattern (levelDat, ".*\\.dat", 2), "A: `.*\\.dat` vs level.dat — ДА (устройство: match=0x508000)");
            Check (MatchPattern (levelDatOld, ".*\\.dat_old", 2), "A: `.*\\.dat_old` vs level.dat_old — ДА");
            Check (!MatchPattern (region, ".*\\.mca", 2), "A: `.*\\.mca` vs r.0.0.mca — ПРОМАХ (нет backtracking; устройство подтвердило)");
            Check (!MatchPattern (cubic, ".*\\.mcr", 2), "A: `.*\\.mcr` vs r2.0.0.0.mcr — ПРОМАХ");
            Check (!MatchPattern (txt, ".*\\.dat", 2), "A: `.*\\.dat` vs x.txt — отказ");

            // B) glob-форма `*.ext` (ведущая звезда) — промах на ВСЕХ абсолютных путях:
            Check (!MatchPattern (levelDat, "*.dat", 2), "B: `*.dat` vs /…/level.dat — ПРОМАХ (ведущий '/')");
            Check (!MatchPattern (region, "*.mca", 2), "B: `*.mca` vs /…/r.0.0.mca — ПРОМАХ");

            // C) форма без точки `.*ext` — промах, когда символы расширения в именах каталогов:
            Check (!MatchPattern (levelDat, ".*dat", 2), "C: `.*dat` vs /sdcard/…/level.dat — ПРОМАХ ('d' в `/sdcard/`/`Download`)");
            Check (MatchPattern (region, ".*mca", 2), "C: `.*mca` vs r.0.0.mca — ДА (символов 'mca' в каталогах нет)");
            Check (!MatchPattern (schematic, ".*schematic", 2), "C: `.*schematic` vs /sdcard/…/x.schematic — ПРОМАХ ('s' в `/sdcard/`)");

            // D) КАНОН pathSuffix (literal endsWith) — все имена, включая region:
            Check (MatchPattern (levelDat, ".dat", 4), "D: suffix `.dat` vs level.dat — ДА");
            Check (MatchPattern (levelDatOld, ".dat_old", 4), "D: suffix `.dat_old` vs level.dat_old — ДА");
            Check (MatchPattern (region, ".mca", 4), "D: suffix `.mca` vs r.0.0.mca — ДА (ключевой случай)");
            Check (MatchPattern (cubic, ".mcr", 4), "D: suffix `.mcr` vs r2.0.0.0.mcr — ДА");
            Check (MatchPattern (schematic, ".schematic", 4), "D: suffix `.schematic` vs x.schematic — ДА");
            Check (MatchPattern (idcounts, ".dat", 4), "D: suffix `.dat` vs idcounts.dat — ДА");

            // D') ТОЧНОСТЬ pathSuffix — отказ на чужих и «похожих» именах:
            Check (!MatchPattern (txt, ".dat", 4), "D': suffix `.dat` vs x.txt — отказ");
            Check (!MatchPattern (png, ".dat", 4), "D': suffix `.dat` vs x.png — отказ");
            Check (!MatchPattern (noExt, ".dat", 4), "D': suffix `.dat` vs mybackupdat (без точки) — ТОЧНЫЙ отказ");
            Check (!MatchPattern (srcFile, ".rc", 4), "D': suffix `.rc` vs x.src — ТОЧНЫЙ отказ ('src' ≠ '.rc')");

            // E) пересечений чужих расширений нет:
            Check (!MatchPattern (levelDat, ".mca", 4), "E: suffix `.mca` vs level.dat — отказ");
            Check (!MatchPattern (region, ".dat", 4), "E: suffix `.dat` vs r.0.0.mca — отказ");
        }

        // ============================================================
        //  СЕКЦИЯ 3. формат NBTE-FAIL ЭТАЛОННЫМ печатателем (гейт S19)
        // ============================================================

        private static void FailLineCanonChecks ()
        {
            Console.WriteLine ("--- 3. NBTE-FAIL существующим каноником (ЭТАЛОННЫЙ печататель NbtProbeLog.Failure) ---");

            // гейт неподдерживаемого расширения (ветка file и ветка имени копии) печатает
            // ТОТ ЖЕ существующий формат — новых форматов строк НЕТ (NbtProbeLog.cs не тронут):
            string line = LoggedEmit (delegate {
                NbtProbeLog.Failure ("x.txt", "unsupported extension");
            });

            EqS (line, "NBTE-FAIL x.txt error=unsupported extension",
                "NBTE-FAIL: путь + error=<текст> (канон гейта расширения S19)");
            EqS (Log.LastTag (), NbtProbeLog.Tag, "NBTE-FAIL: тег logcat = NBTExplorer");

            Regex failRx = new Regex ("^NBTE-FAIL (\\S*) error=(.+)$");
            Check (failRx.IsMatch (line ?? ""), "NBTE-FAIL матчит собственный формат");

            // канон пустого пути (два пробела после маркера — зафиксирован в комментариях
            // NbtDocumentOpener.Fail; формат не менялся):
            string empty = LoggedEmit (delegate {
                NbtProbeLog.Failure ("", "empty path");
            });

            EqS (empty, "NBTE-FAIL  error=empty path", "NBTE-FAIL пустого пути: два пробела (прежний канон)");
            Check (failRx.IsMatch (empty ?? ""), "NBTE-FAIL пустого пути матчит формат");

            // санитайз: NBTE-FAIL — единственная строка БЕЗ санитайза значений (правило проекта):
            string raw = LoggedEmit (delegate {
                NbtProbeLog.Failure ("/sdcard/a b/c.dat", "intent data: Java.IO.FileNotFoundException: boom");
            });

            Check ((raw ?? "").Contains ("a b"), "NBTE-FAIL: значения НЕ санитизируются (правило формата)");
        }

        // ============================================================
        //  СЕКЦИЯ 3. дисциплина MainActivity.cs + NbtDocumentOpener.cs
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 4. дисциплина: атрибуты [IntentFilter], ветка Intent.Data, чистота слоя, размеры ---");

            string main = ReadSource ("NBTExplorer.Android\\MainActivity.cs");
            string opener = ReadSource ("NBTExplorer.Android\\NbtDocumentOpener.cs");
            string manifest = ReadSource ("NBTExplorer.Android\\Properties\\AndroidManifest.xml");
            string strings = ReadSource ("NBTExplorer.Android\\Resources\\values\\strings.xml");
            string probeLog = ReadSource ("NBTExplorer.Android\\NbtProbeLog.cs");
            string script = ReadSource ("NBTExplorer.Android\\NbtEditScript.cs");

            Check (main != null && opener != null && manifest != null && strings != null
                   && probeLog != null && script != null, "все исходники прочитаны");

            // ---- атрибуты [IntentFilter] (launcher НЕ тронут; S19 — +2) ----
            EqI (CountOccurrences (main, "[IntentFilter"), IntentFilterAttrs,
                "MainActivity: атрибутов [IntentFilter] = 3 (launcher + 2 S19)");
            EqI (CountOccurrences (main, "[IntentFilter (new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryLauncher })]"),
                LauncherAttr, "MainActivity: launcher-атрибут дословно НЕ тронут");

            EqI (CountOccurrences (main, "Intent.ActionView"), ActionViewRefs, "S19: action VIEW в обоих фильтрах");
            EqI (CountOccurrences (main, "Intent.ActionEdit"), ActionEditRefs, "S19: action EDIT в обоих фильтрах");
            EqI (CountOccurrences (main, "Intent.CategoryDefault"), CategoryDefaultRefs, "S19: category DEFAULT в обоих фильтрах");
            EqI (CountOccurrences (main, "Intent.CategoryBrowsable"), CategoryBrowsableRefs, "S19: category BROWSABLE в обоих фильтрах");
            EqI (CountOccurrences (main, "DataSchemes = new[] { \"content\", \"file\" }"), DataSchemesLit,
                "S19: schemes content + file в обоих фильтрах");
            EqI (CountOccurrences (main, "DataHost = \"*\""), DataHostLit, "S19: host `*` в обоих фильтрах");
            EqI (CountOccurrences (main, "DataMimeTypes = new[] { \"application/octet-stream\" }"), DataMimeLit,
                "S19: mimeType application/octet-stream ТОЛЬКО в первом фильтре (девиация: findMimeType(null)=false)");

            // pathSuffix на ВСЕ измеренные расширения (9 штук) — канон S19 (см. секцию 2:
            // pathPattern SIMPLE_GLOB НЕ МАТЧИТ имена с точками внутри (r.0.0.mca) и ведущую
            // звезду `*.ext` — промах на всех абсолютных путях; pathSuffix = literal endsWith):
            EqI (CountOccurrences (main, "DataPathSuffixes = new[] {"), DataSuffixLit,
                "S19: DataPathSuffixes в обоих S19-фильтрах");
            EqI (CountOccurrences (main, "\".dat\", \".dat_old\", \".dat_mcr\", \".nbt\""), SuffixLine1Lit,
                "S19: суффиксы строки 1 (.dat/.dat_old/.dat_mcr/.nbt) в обоих фильтрах");
            EqI (CountOccurrences (main, "\".schematic\", \".bpt\", \".rc\", \".mca\", \".mcr\" }"), SuffixLine2Lit,
                "S19: суффиксы строки 2 (.schematic/.bpt/.rc/.mca/.mcr) в обоих фильтрах");

            // СТАРЫЕ/КОПИЛОТНЫЕ формы НЕДОПУСТИМЫ (анти-регресс замера устройства):
            EqI (CountOccurrences (main, "DataPathPatterns"), 0,
                "S19: DataPathPatterns НЕ используются (regex-подобная форма удалена — промах на r.0.0.mca)");
            EqI (CountOccurrences (main, "\"*.dat\""), 0,
                "S19: glob-форма `*.dat` НЕ используется (ведущий '/' ломает matchGlobPattern)");
            EqI (CountOccurrences (main, "\".*\\\\.dat\""), 0,
                "S19: regex-подобная форма `.*\\.dat` НЕ используется (нет backtracking — промах на r.0.0.mca)");

            // порядок: launcher-атрибут ПЕРЕД S19-фильтрами, S19-фильтры ПЕРЕД классом:
            int iLauncher = main.IndexOf ("[IntentFilter (new[] { Intent.ActionMain }", StringComparison.Ordinal);
            int iView = main.IndexOf ("Intent.ActionView", StringComparison.Ordinal);
            int iClass = main.IndexOf ("public class MainActivity : Activity", StringComparison.Ordinal);
            Check (iLauncher >= 0 && iView > iLauncher && iClass > iView,
                "порядок: launcher-атрибут < S19-фильтры < класс MainActivity");

            // ---- ветка Intent.Data в OnCreate и OnNewIntent (кодовые фрагменты) ----
            EqI (CountOccurrences (main, "protected override void OnCreate"), OnCreateOverride, "OnCreate переопределён РОВНО 1 раз");
            EqI (CountOccurrences (main, "protected override void OnNewIntent"), OnNewIntentOverride, "OnNewIntent переопределён РОВНО 1 раз (S19)");
            EqI (CountOccurrences (main, "string dataPath = ResolveIntentDataPath (Intent);"), 1, "OnCreate: резолвинг Intent.Data через ResolveIntentDataPath (Intent)");
            EqI (CountOccurrences (main, "string dataPath = ResolveIntentDataPath (intent);"), 1, "OnNewIntent: резолвинг Intent.Data через ResolveIntentDataPath (intent)");
            EqI (CountOccurrences (main, "OpenDocument (dataPath, 0, null);"), OpenDataPathCalls,
                "OnCreate и OnNewIntent: открытие через СУЩЕСТВУЮЩУЮ цепочку OpenDocument");
            EqI (CountOccurrences (main, "if (intent == null || intent.Data == null)"), 1, "ResolveIntentDataPath: guard Intent.Data");
            EqI (CountOccurrences (main, "AndroidUri data = intent.Data;"), 1, "ResolveIntentDataPath: чтение Intent.Data");
            EqI (CountOccurrences (main, "ResolveIntentDataPath"), ResolveDataPathRefs, "ResolveIntentDataPath: объявление + 2 вызова");
            EqI (CountOccurrences (main, "MaterializeContentCopy"), MaterializeContentRefs, "MaterializeContentCopy: объявление + вызов + упоминание");
            EqI (CountOccurrences (main, "Intent.Data"), IntentDataRefs, "Intent.Data: вхождений в полном тексте (ИЗМЕРЕНО)");
            EqI (CountOccurrences (main, "NbtProbeLog.Failure"), ProbeLogFailureRefs, "NbtProbeLog.Failure: вхождений в полном тексте (ИЗМЕРЕНО: +3 гейта S19)");

            // приоритет extras ЗАФИКСИРОВАН: в OnCreate ветка dataPath ПОСЛЕ openPath/treePath;
            // в OnNewIntent ранний выход при extras ДО резолвинга Intent.Data:
            int iOpen = main.IndexOf ("else if (!string.IsNullOrEmpty (openPath))", StringComparison.Ordinal);
            int iData = main.IndexOf ("else if (!string.IsNullOrEmpty (dataPath))", StringComparison.Ordinal);
            Check (iOpen >= 0 && iData > iOpen, "OnCreate: приоритет — openPath важнее dataPath");
            int iEarly = main.IndexOf ("if (!string.IsNullOrEmpty (openPath) || !string.IsNullOrEmpty (treePath))", StringComparison.Ordinal);
            int iResolve = main.IndexOf ("string dataPath = ResolveIntentDataPath (intent);", StringComparison.Ordinal);
            Check (iEarly >= 0 && iResolve > iEarly, "OnNewIntent: ранний выход при extras ДО резолвинга Intent.Data");

            // резолвинг file/content + гейт расширения + кэш-копия:
            EqI (CountOccurrences (main, "\"file\".Equals (scheme, StringComparison.OrdinalIgnoreCase)"), 1, "ветка scheme file (uri.Path как есть)");
            EqI (CountOccurrences (main, "\"content\".Equals (scheme, StringComparison.OrdinalIgnoreCase)"), 1, "ветка scheme content (копия в CacheDir — ДЕВИАЦИЯ)");
            EqI (CountOccurrences (main, "IsSupportedExtension (path)"), 1, "гейт расширения — ветка file");
            EqI (CountOccurrences (main, "IsSupportedExtension (name)"), 1, "гейт расширения — ветка имени копии");
            EqI (CountOccurrences (main, "IsSupportedExtension"), IsSupportedExtMainRefs, "IsSupportedExtension: вхождений в полном тексте MainActivity (ИЗМЕРЕНО)");
            EqI (CountOccurrences (main, "ContentResolver.Query (data"), 1, "MaterializeContentCopy: запрос DISPLAY_NAME у провайдера");
            EqI (CountOccurrences (main, "ContentResolver.OpenInputStream (data)"), 1, "MaterializeContentCopy: OpenInputStream");
            EqI (CountOccurrences (main, "\"open_\""), 1, "MaterializeContentCopy: префикс кэш-имени open_");
            EqI (CountOccurrences (main, "GetInvalidFileNameChars"), 2, "санитизация имени: код + комментарий (ИЗМЕРЕНО)");

            // ---- ЧИСТОТА NbtDocumentOpener.cs (без Android-зависимостей) ----
            EqI (CountOccurrences (opener, "IsSupportedExtension"), OpenerIsSupportedExt, "NbtDocumentOpener: IsSupportedExtension — РОВНО объявление");
            EqI (CountOccurrences (opener, "_supportedExtension"), OpenerRegexField, "NbtDocumentOpener: поле _supportedExtension объявление + использование");
            EqI (CountOccurrences (opener, "Android."), 0, "NbtDocumentOpener: нет вхождений Android.");
            EqI (CountOccurrences (opener, "Mono.Android"), 0, "NbtDocumentOpener: нет вхождений Mono.Android");
            EqI (CountOccurrences (opener, "Java."), 0, "NbtDocumentOpener: нет вхождений Java.");
            EqI (CountOccurrences (opener, "NBTE-"), OpenerNbteRefs, "NbtDocumentOpener: вхождений NBTE- в полном тексте (ИЗМЕРЕНО)");
            Check (opener.IndexOf ("@\"\\.(dat|dat_old|dat_mcr|nbt|schematic|bpt|rc|mca|mcr)$\"", StringComparison.Ordinal) >= 0,
                "NbtDocumentOpener: канонический regex расширений (9 extensions, анкор $)");
            Check (opener.IndexOf ("Path.GetFileName (fileName.TrimEnd ('/', '\\\\'))", StringComparison.Ordinal) >= 0,
                "NbtDocumentOpener: имя файла + TrimEnd сепаратора (канон Summary())");

            // ---- НЕИЗМЕНЁННЫЕ файлы (эталонный размер/хеш по замеру) ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Properties", "AndroidManifest.xml")), ManifestBytes,
                "AndroidManifest.xml: размер НЕ изменился (2731 B)");
            EqS (Sha256 (RepoPath ("NBTExplorer.Android", "Properties", "AndroidManifest.xml")), ManifestSha,
                "AndroidManifest.xml: sha256 НЕ изменился");
            EqI (LineCount (manifest), ManifestLines, "AndroidManifest.xml: 38 LF");
            Check (!HasCrlf (manifest), "AndroidManifest.xml: CRLF = 0");

            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                "strings.xml: размер ПОСЛЕ S20 (14602 B — S19 запись не добавлял)");
            EqI (LineCount (strings), StringsLines, "strings.xml: 186 LF (эталон ПОСЛЕ S20)");
            EqI (CountOccurrences (strings, "<string "), StringsRecords, "strings.xml: 70 записей <string (эталон ПОСЛЕ S20)");
            Check (!HasCrlf (strings), "strings.xml: CRLF = 0");

            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                "NbtProbeLog.cs: размер НЕ изменился (92559 B — новых форматов строк нет)");
            EqI (LineCount (probeLog), ProbeLogLines, "NbtProbeLog.cs: 1030 LF");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                "NbtEditScript.cs: размер НЕ изменился (47833 B — whitelist заморожен)");
            EqI (LineCount (script), ScriptLines, "NbtEditScript.cs: 756 LF");

            // ---- размеры ПРАВЛЕННЫХ файлов ПО замеру + LF-only + BOM ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainBytes, "MainActivity.cs: размер ПО замеру S20");
            EqI (LineCount (main), MainLines, "MainActivity.cs: строки ПО замеру S20");
            Check (!HasCrlf (main), "MainActivity.cs: CRLF = 0");
            Check (!HasBom (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), "MainActivity.cs: BOM нет");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtDocumentOpener.cs")), OpenerBytes, "NbtDocumentOpener.cs: размер ПО замеру S19");
            EqI (LineCount (opener), OpenerLines, "NbtDocumentOpener.cs: строки ПО замеру S19");
            Check (!HasCrlf (opener), "NbtDocumentOpener.cs: CRLF = 0");
            Check (!HasBom (RepoPath ("NBTExplorer.Android", "NbtDocumentOpener.cs")), "NbtDocumentOpener.cs: BOM нет");

            // ---- .cs в каталоге проекта = 20 (новый .cs НЕ добавлен) ----
            int csFiles = Directory.GetFiles (RepoPath ("NBTExplorer.Android"), "*.cs", SearchOption.TopDirectoryOnly).Length;
            EqI (csFiles, ProjectCsFiles, "NBTExplorer.Android: .cs в каталоге = 20 (новый файл НЕ добавлен)");

            // ---- csproj продукта и зонда БЕЗ PackageReference (element-level: слово в
            // комментариях-запретах легально — правило проекта «только фреймворковые ссылки») ----
            string productCsproj = ReadSource ("NBTExplorer.Android\\NBTExplorer.Android.csproj");
            string probeCsproj = ReadSource ("scripts\\verify\\s19probe\\s19probe.csproj");
            bool productHasPkg = false;
            bool probeHasPkg = false;

            foreach (string line in (productCsproj ?? "").Split ('\n')) {
                if (line.TrimStart ().StartsWith ("<PackageReference", StringComparison.Ordinal))
                    productHasPkg = true;
            }

            foreach (string line in (probeCsproj ?? "").Split ('\n')) {
                if (line.TrimStart ().StartsWith ("<PackageReference", StringComparison.Ordinal))
                    probeHasPkg = true;
            }

            Check (!productHasPkg, "csproj продукта: нет элемента <PackageReference>");
            Check (!probeHasPkg, "csproj зонда s19probe: нет элемента <PackageReference>");
        }

        // ============================================================
        //  СЕКЦИЯ 4. артефакты модели (модель НЕ менялась)
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 5. sha256 NBTModel.dll (модель не менялась; эталон report.md §5) ---");

            string releasePath = RepoPath (ModelReleaseRel);
            string debugPath = RepoPath (ModelDebugRel);

            EqL (SizeOf (releasePath), ModelReleaseSize, "NBTModel.dll (net8.0 Release): размер 61440 B");
            EqS (Sha256 (releasePath), ModelReleaseSha, "NBTModel.dll (net8.0 Release): sha256 = эталон report.md §5");
            EqL (SizeOf (debugPath), ModelDebugSize, "NBTModel.dll (net8.0 Debug): размер 70144 B");
            EqS (Sha256 (debugPath), ModelDebugSha, "NBTModel.dll (net8.0 Debug): sha256 = эталон report.md §5");

            // TFM модели не тронут:
            string modelCsproj = ReadSource ("NBTModel\\NBTModel.csproj");
            Check (modelCsproj != null && modelCsproj.IndexOf ("net8.0;net8.0-android", StringComparison.Ordinal) >= 0,
                "NBTModel.csproj: TargetFrameworks net8.0;net8.0-android не тронуты");
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s19work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s19probe: ассоциации файлов — IsSupportedExtension + [IntentFilter]-проводка + Intent.Data (file/content)");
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

            ExtensionMatrixChecks ();
            MatcherCanonChecks ();
            FailLineCanonChecks ();
            SourceDisciplineChecks ();
            BuildArtifactChecks ();

            // фикстуры должны остаться побайтово целыми (зонд их не модифицирует вовсе):
            EqS (Sha256 (levelPath), levelShaBefore, "фикстура level.dat: sha256 ПОСЛЕ прогона = ДО");
            EqS (Sha256 (regionPath), regionShaBefore, "фикстура r.0.0.mca: sha256 ПОСЛЕ прогона = ДО");
            EqL (SizeOf (levelPath), levelSizeBefore, "фикстура level.dat: размер ПОСЛЕ = ДО");
            EqL (SizeOf (regionPath), regionSizeBefore, "фикстура r.0.0.mca: размер ПОСЛЕ = ДО");

            try {
                Directory.Delete (_workDir, true);
            } catch (Exception) {
                Console.WriteLine ("NOTE   не удалён временный каталог " + _workDir);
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