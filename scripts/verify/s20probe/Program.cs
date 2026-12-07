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

namespace S20Probe
{
    // Headless-проверка фазы S20 (браузер файлов: поле ввода имени с подсказками + обновление
    // папки): ЧИСТЫЙ предикат `FileBrowser.FilterSuggestions` на КОПИЯХ фикстур (матрица спеки:
    // 'leve' → [level.dat]; 'L' — регистронезависимость; ''/null → []; 'zzz' → []; каталоги
    // включены; порядок = порядок entries), ДИСЦИПЛИНА проводки в `MainActivity.cs` ИЗ ЗАМЕРА
    // (AutoCompleteTextView/адаптер/порог/hint-литерал/Refresh/act_refresh/скрытие в tree-
    // режиме/общий OpenBrowserEntry/счётчик NBTE- НЕ изменился) + формат строки перечисления
    // ЭТАЛОННЫМ печатателем `NbtProbeLog.Listing` (NBTE-LIST прежнего канона, dirs=/files=) и
    // ЭТАЛОНЫ размеров правленых файлов ПО замеру (`FileBrowser.cs`, `MainActivity.cs`,
    // `strings.xml` — 70 записей, `act_refresh` ПОСЛЕ hex-подписей).
    //
    // Канон поведения dropdown ИЗМЕРЕН по исходникам AOSP 14 (AutoCompleteTextView.java):
    //   • дефолт порога = 2 (`mThreshold = a.getInt (…, completionThreshold, 2)`) — поэтому
    //     проводка выставляет `Threshold = 1` (подсказка уже на первой букве);
    //   • `updateDropDownForFilter`: при count=0 dropdown НЕ показывается и, если показан,
    //     скрывается — «нет совпадений → ничего не высвечивается» и «пустой префикс →
    //     подсказок нет» исполняются платформой при пустом адаптере (код MainActivity
    //     наполняет адаптер ТОЛЬКО предикатом `FilterSuggestions`);
    //   • выбор строки dropdown → `performCompletion` → `ItemClick` с позицией адаптера —
    //     поэтому проводка держит параллельный `_suggestionNames` и сопоставляет имя с
    //     записью каталога через `FindBrowserEntryByName`.
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`,
    // итог `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код
    // возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации — только копиями во временном каталоге
    // <repo>\.tmp\s20work\run-*; sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона.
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

        // ---- ЭТАЛОНЫ размеров ПРАВЛЕННЫХ фазой S20 файлов (значения ИЗМЕРЕНЫ на этой
        //      сборке; любое незаметное добавление в эти файлы сломает сверку). Правлены:
        //      `FileBrowser.cs` (+предикат FilterSuggestions), `MainActivity.cs` (ряд браузера:
        //      AutoCompleteTextView + адаптер подсказок + кнопка Refresh + OpenBrowserEntry +
        //      RefreshBrowser + ResetNameFilter + скрытие в tree-режиме), `strings.xml`
        //      (+`act_refresh`). `NbtProbeLog.cs` и `NbtEditScript.cs` НЕ менялись ----
        private const int BrowserLines = 233;
        private const long BrowserBytes = 9834L;
        private const int MainLines = 7238;
        private const long MainBytes = 459346L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // Замороженные эталоны (S20 их НЕ трогала):
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В ПОЛНОМ тексте ИЗ ЗАМЕРА;
        //      кодовые фрагменты сверяются отдельными точными литералами) ----
        private const int NbteRefs = 179;          // вхождений NBTE- в полном тексте — НЕ
                                                   // изменилось (HEAD-базалин S19 = 179)
        private const int AutoCompleteTypeRefs = 5;   // поле + создание + комментарии (ИЗМЕРЕНО)
        private const int ArrayAdapterRefs = 5;       // поле + создание + комментарии (ИЗМЕРЕНО)

        // число .cs в каталоге Android-проекта (фаза S20 новых файлов НЕ добавляла;
        // Android-заглушки зонда живут в scripts\verify\s20probe)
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

        private static string Show (List<string> names)
        {
            if (names == null)
                return "<null>";

            StringBuilder sb = new StringBuilder ("[");
            for (int i = 0; i < names.Count; i++) {
                if (i > 0)
                    sb.Append (", ");

                sb.Append (Show (names[i]));
            }

            sb.Append ("]");
            return sb.ToString ();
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
            return CountOccurrences (text ?? "", "\n");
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

        private static bool Seq (List<string> actual, params string[] expected)
        {
            if (actual == null || actual.Count != expected.Length)
                return false;

            for (int i = 0; i < expected.Length; i++) {
                if (!string.Equals (actual[i], expected[i], StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        // ============================================================
        //  инфраструктура: репозиторий, временный каталог, фикстуры, копии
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

        // Рекурсивная копия каталога (фикстуры зонд НЕ модифицирует — только копирует).
        private static void DirectoryCopy (string sourceDir, string targetDir)
        {
            Directory.CreateDirectory (targetDir);

            foreach (string file in Directory.GetFiles (sourceDir))
                File.Copy (file, Path.Combine (targetDir, Path.GetFileName (file)), true);

            foreach (string dir in Directory.GetDirectories (sourceDir))
                DirectoryCopy (dir, Path.Combine (targetDir, Path.GetFileName (dir)));
        }

        private static FileBrowserEntry Entry (string name, bool isDirectory, bool isNbt)
        {
            return new FileBrowserEntry () {
                Path = "/fake/" + name,
                Name = name,
                IsDirectory = isDirectory,
                IsNbtFile = isNbt,
                Size = isDirectory ? -1 : 100,
            };
        }

        // ============================================================
        //  СЕКЦИЯ 1. FilterSuggestions: матрица спеки на копиях фикстур
        // ============================================================

        private static void SuggestionChecks ()
        {
            Console.WriteLine ("--- 1. FileBrowser.FilterSuggestions: матрица спеки на копиях фикстур ---");

            // ---- (a) полная копия 1_8_3-survival: порядок List + множественные совпадения ----
            string fx = Path.Combine (_workDir, "fx183");
            DirectoryCopy (Fixture ("1_8_3-survival"), fx);

            List<FileBrowserEntry> entries = FileBrowser.List (fx);

            EqI (entries.Count, 5, "FileBrowser.List (копия 1_8_3-survival): 5 записей (1 каталог + 4 файла)");
            Check (entries.Count == 5 && entries[0].IsDirectory && entries[0].Name == "data",
                "порядок List: каталог `data` ПЕРВЫЙ");
            Check (entries.Count == 5 && !entries[1].IsDirectory && entries[1].Name == "level.dat",
                "порядок List: файлы после каталога, natural-сортировка (level.dat второй)");
            Check (entries.Count == 5 && entries[2].Name == "level.dat_mcr" && entries[3].Name == "level.dat_old" && entries[4].Name == "session.lock",
                "порядок List: level.dat_mcr, level.dat_old, session.lock (натуральная сортировка)");
            Check (entries.Count == 5 && entries[1].IsNbtFile && !entries[4].IsNbtFile,
                "IsNbtFile: level.dat = true, session.lock = false (реестр FileTypeRegistry)");

            EqS (Show (FileBrowser.FilterSuggestions (entries, "leve")), Show (new List<string> () { "level.dat", "level.dat_mcr", "level.dat_old" }),
                "копия фикстур: 'leve' → [level.dat, level.dat_mcr, level.dat_old] (канон префиксного фильтра — ВСЕ совпадения, порядок List)");
            EqS (Show (FileBrowser.FilterSuggestions (entries, "level.dat_old")), Show (new List<string> () { "level.dat_old" }),
                "копия фикстур: 'level.dat_old' → [level.dat_old]");
            EqS (Show (FileBrowser.FilterSuggestions (entries, "DATA")), Show (new List<string> () { "data" }),
                "копия фикстур: 'DATA' → [data] (регистронезависимо; КАТАЛОГИ включены)");
            EqS (Show (FileBrowser.FilterSuggestions (entries, "session")), Show (new List<string> () { "session.lock" }),
                "копия фикстур: 'session' → [session.lock]");
            EqS (Show (FileBrowser.FilterSuggestions (entries, "zzz")), Show (new List<string> ()),
                "копия фикстур: 'zzz' → [] (нет совпадений)");
            EqS (Show (FileBrowser.FilterSuggestions (entries, "")), Show (new List<string> ()),
                "копия фикстур: '' → [] (пустой префикс — подсказок нет)");
            Check (FileBrowser.FilterSuggestions (entries, null).Count == 0,
                "копия фикстур: null-префикс → [] (защита)");
            Check (FileBrowser.FilterSuggestions (null, "leve").Count == 0,
                "null-список entries → [] (защита)");

            // ---- (b) контролируемый каталог: ЛИТЕРАЛЫ МАТРИЦЫ СПЕКИ ----
            string ctl = Path.Combine (_workDir, "ctl");
            Directory.CreateDirectory (ctl);
            File.Copy (Fixture ("1_8_3-survival/level.dat"), Path.Combine (ctl, "level.dat"), true);
            File.Copy (Fixture ("1_8_3-survival/session.lock"), Path.Combine (ctl, "session.lock"), true);
            File.Copy (Fixture ("1_8_3-survival/data/Mineshaft.dat"), Path.Combine (ctl, "Mineshaft.dat"), true);
            Directory.CreateDirectory (Path.Combine (ctl, "regions"));   // пустой каталог

            List<FileBrowserEntry> ctlEntries = FileBrowser.List (ctl);

            EqI (ctlEntries.Count, 4, "контроль-каталог: 4 записи (regions + level.dat + Mineshaft.dat + session.lock)");
            Check (ctlEntries.Count == 4 && ctlEntries[0].IsDirectory && ctlEntries[0].Name == "regions",
                "контроль-каталог: каталог `regions` ПЕРВЫЙ (порядок List)");

            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "leve")), Show (new List<string> () { "level.dat" }),
                "ЛИТЕРАЛ спеки: 'leve' → [level.dat] (каталог с единственным level*-файлом)");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "L")), Show (new List<string> () { "level.dat" }),
                "ЛИТЕРАЛ спеки: 'L' → [level.dat] (регистронезависимо)");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "l")), Show (new List<string> () { "level.dat" }),
                "ЛИТЕРАЛ спеки: 'l' → [level.dat] (строчная 'l' матчит 'level.dat')");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "LEVE")), Show (new List<string> () { "level.dat" }),
                "регистронезависимость: 'LEVE' → [level.dat]");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "M")), Show (new List<string> () { "Mineshaft.dat" }),
                "регистронезависимость: 'M' → [Mineshaft.dat]");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "reg")), Show (new List<string> () { "regions" }),
                "каталоги включены: 'reg' → [regions]");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "")), Show (new List<string> ()),
                "ЛИТЕРАЛ спеки: '' → [] (пустой префикс — подсказок нет)");
            EqS (Show (FileBrowser.FilterSuggestions (ctlEntries, "zzz")), Show (new List<string> ()),
                "ЛИТЕРАЛ спеки: 'zzz' → [] (имени нет в папке — ничего не высвечивается)");
            Check (FileBrowser.FilterSuggestions (ctlEntries, null).Count == 0,
                "ЛИТЕРАЛ спеки: null → []");

            // ---- (c) синтетика: порядок = порядок entries ----
            List<FileBrowserEntry> synth = new List<FileBrowserEntry> () {
                Entry ("zeta", false, false),
                Entry ("Zulu", false, false),
                Entry ("azul", true, false),
                Entry ("Beta", false, true),
            };

            EqS (Show (FileBrowser.FilterSuggestions (synth, "z")), Show (new List<string> () { "zeta", "Zulu" }),
                "порядок = порядок entries: 'z' → [zeta, Zulu] (в обоих регистрах, исходный порядок)");
            EqS (Show (FileBrowser.FilterSuggestions (synth, "b")), Show (new List<string> () { "Beta" }),
                "регистронезависимость: 'b' → [Beta]");
            EqS (Show (FileBrowser.FilterSuggestions (synth, "a")), Show (new List<string> () { "azul" }),
                "каталог в подсказках: 'a' → [azul]");

            // ---- (d) защита и чистота ----
            List<FileBrowserEntry> withNulls = new List<FileBrowserEntry> () {
                null,
                Entry ("alpha", false, false),
                new FileBrowserEntry () { Path = "/fake/x", Name = null, IsDirectory = false, IsNbtFile = false, Size = 1 },
            };

            EqS (Show (FileBrowser.FilterSuggestions (withNulls, "a")), Show (new List<string> () { "alpha" }),
                "защита: null-запись и запись с null-именем ПРОПУЩЕНЫ");

            List<string> result = FileBrowser.FilterSuggestions (synth, "");
            Check (result.Count == 0, "пустой префикс — пустой список (новый список, не shared)");

            List<FileBrowserEntry> snapshotBefore = new List<FileBrowserEntry> ();
            foreach (FileBrowserEntry e in synth)
                snapshotBefore.Add (new FileBrowserEntry () { Path = e.Path, Name = e.Name, IsDirectory = e.IsDirectory, IsNbtFile = e.IsNbtFile, Size = e.Size });

            List<string> r2 = FileBrowser.FilterSuggestions (synth, "Zu");
            r2.Add ("MUTATED");   // мутация результата НЕ должна влиять на entries

            bool unchanged = synth.Count == snapshotBefore.Count;
            for (int i = 0; unchanged && i < synth.Count; i++)
                unchanged = synth[i].Name == snapshotBefore[i].Name && synth[i].IsDirectory == snapshotBefore[i].IsDirectory;

            Check (unchanged, "чистота предиката: entries не мутируются (мутация результата изолирована)");
            EqS (Show (r2), Show (new List<string> () { "Zulu", "MUTATED" }),
                "результат — имена (Name), БЕЗ суффиксов строки списка ('/' и '  (N B)'; мутация — только в списке результата)");
        }

        // ============================================================
        //  СЕКЦИЯ 2. Дисциплина MainActivity.cs + формат перечисления
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 2. Дисциплина MainActivity.cs (ИЗ ЗАМЕРА) + формат строки перечисления ---");

            string main = ReadSource ("NBTExplorer.Android\\MainActivity.cs");
            string browser = ReadSource ("NBTExplorer.Android\\FileBrowser.cs");

            Check (main != null && browser != null, "исходники прочитаны");

            // ---- кодовые фрагменты проводки (точные литералы, ИЗМЕРЕНО) ----
            EqI (CountOccurrences (main, "new AutoCompleteTextView (this);"), 1, "BuildUi: создание AutoCompleteTextView (фреймворковый виджет)");
            EqI (CountOccurrences (main, "private AutoCompleteTextView _nameFilter;"), 1, "поле _nameFilter объявлено");
            EqI (CountOccurrences (main, "_nameFilter.Threshold = 1;"), 1, "порог подсказок = 1 символ (дефолт AOSP = 2 — замер)");
            EqI (CountOccurrences (main, "global::Android.Resource.Layout.SimpleDropDownItem1Line"), 1, "layout dropdown — системный simple_dropdown_item_1line (global:: — CS0234-урок)");
            EqI (CountOccurrences (main, "new ArrayAdapter<string>"), 1, "адаптер подсказок — фреймворковый ArrayAdapter<string>");
            EqI (CountOccurrences (main, "_nameFilter.Adapter = _nameSuggestions;"), 1, "адаптер привязан к полю (свойство Adapter — привязка Mono.Android)");
            EqI (CountOccurrences (main, "FileBrowser.FilterSuggestions (_browserEntries, _nameFilter.Text)"), 1, "TextChanged → ЧИСТЫЙ предикат по записям ТЕКУЩЕГО каталога");
            EqI (CountOccurrences (main, "_nameFilter.TextChanged"), 1, "обработчик TextChanged подключён");
            EqI (CountOccurrences (main, "_nameFilter.ItemClick"), 1, "обработчик ItemClick (выбор подсказки) подключён");
            EqI (CountOccurrences (main, "OpenBrowserEntry (FindBrowserEntryByName (_suggestionNames[e.Position]));"), 1, "выбор подсказки → имя → запись каталога → общий исход");
            EqI (CountOccurrences (main, "_nameFilter.Hint = \"Name filter...\";"), 1, "hint — ЛИТЕРАЛ (решение спеки S20 зафиксировано в комментарии BuildUi)");
            EqI (CountOccurrences (main, "_refreshButton = new Button (this);"), 1, "кнопка Refresh создана");
            EqI (CountOccurrences (main, "Resource.String.act_refresh"), 1, "подпись кнопки Refresh — ИЗ strings.xml (контракт смока text=)");
            EqI (CountOccurrences (main, "_refreshButton.Click += delegate { RefreshBrowser (); };"), 1, "клик Refresh → RefreshBrowser");
            EqI (CountOccurrences (main, "RefreshBrowser ()"), 2, "RefreshBrowser: объявление + вызов");
            EqI (CountOccurrences (main, "Navigate (_currentDir)"), 3, "RefreshBrowser: повторное перечисление через Navigate (_currentDir)");
            EqI (CountOccurrences (main, "OpenBrowserEntry ("), 3, "OpenBrowserEntry: объявление + вызов из OnItemClick + вызов из выбора подсказки");
            EqI (CountOccurrences (main, "OpenDocument (entry.Path, 0, null);"), 1, "исход файла — существующая цепочка OpenDocument (без изменений)");
            EqI (CountOccurrences (main, "\"confirm folder\""), 1, "исход каталога — канон S11a-подтверждения (без изменений)");
            EqI (CountOccurrences (main, "FindBrowserEntryByName ("), 2, "FindBrowserEntryByName: объявление + вызов");
            EqI (CountOccurrences (main, "ResetNameFilter ()"), 2, "ResetNameFilter: объявление + вызов из Navigate");
            EqI (CountOccurrences (main, "_browserEntries = entries;"), 1, "Navigate: записи каталога — источник подсказок");
            EqI (CountOccurrences (main, "_browserRow.Visibility = ViewStates.Gone;"), 1, "tree-режим: ряд СКРЫТ (ShowDocumentTree)");
            EqI (CountOccurrences (main, "_browserRow.Visibility = ViewStates.Visible;"), 1, "browser-режим: ряд ВИДИМ (Navigate)");
            EqI (CountOccurrences (main, "root.AddView (_browserRow);"), 1, "ряд браузера добавлен в корневой layout");
            EqI (CountOccurrences (main, "_suggestionNames.Clear ();"), 2, "параллельный список подсказок очищается (TextChanged + ResetNameFilter)");
            EqI (CountOccurrences (main, "_nameSuggestions.NotifyDataSetChanged ();"), 2, "адаптер оповещается (TextChanged + ResetNameFilter)");
            EqI (CountOccurrences (main, "AutoCompleteTextView"), AutoCompleteTypeRefs, "AutoCompleteTextView: вхождений в полном тексте (ИЗМЕРЕНО)");
            EqI (CountOccurrences (main, "ArrayAdapter"), ArrayAdapterRefs, "ArrayAdapter: вхождений в полном тексте (ИЗМЕРЕНО)");
            EqI (CountOccurrences (main, "NBTE-"), NbteRefs, "NBTE-: вхождений в полном тексте НЕ изменилось (HEAD-базалин S19 = 179; новых литералов форматов НЕТ)");

            // ---- FileBrowser.cs: предикат объявлен РОВНО один раз ----
            EqI (CountOccurrences (browser, "FilterSuggestions"), 1, "FileBrowser.cs: FilterSuggestions — РОВНО объявление (вызов — в MainActivity)");

            // ---- порядок проводки ----
            int iActionPanel = main.IndexOf ("root.AddView (_actionPanel);", StringComparison.Ordinal);
            int iBrowserRow = main.IndexOf ("root.AddView (_browserRow);", StringComparison.Ordinal);
            int iList = main.IndexOf ("_list = new ListView (this);", StringComparison.Ordinal);
            Check (iActionPanel >= 0 && iBrowserRow > iActionPanel && iList > iBrowserRow,
                "порядок BuildUi: панель действий < ряд браузера < ListView (ряд НАД списком)");

            int iShowDocTree = main.IndexOf ("private void ShowDocumentTree", StringComparison.Ordinal);
            int iGone = main.IndexOf ("_browserRow.Visibility = ViewStates.Gone;", StringComparison.Ordinal);
            int iShowBrowser = main.IndexOf ("private void ShowBrowser", StringComparison.Ordinal);
            Check (iShowDocTree >= 0 && iGone > iShowDocTree && iShowBrowser > iGone,
                "скрытие ряда — ВНУТРИ ShowDocumentTree (между ним и ShowBrowser)");

            int iNavigate = main.IndexOf ("private void Navigate (string dir)", StringComparison.Ordinal);
            int iEntries = main.IndexOf ("_browserEntries = entries;", StringComparison.Ordinal);
            int iReset = main.IndexOf ("ResetNameFilter ();", StringComparison.Ordinal);
            int iVisible = main.IndexOf ("_browserRow.Visibility = ViewStates.Visible;", StringComparison.Ordinal);
            Check (iNavigate >= 0 && iEntries > iNavigate && iReset > iEntries && iVisible > iReset,
                "Navigate: записи каталога → сброс фильтра → видимость ряда");

            int iOnItemClick = main.IndexOf ("private void OnItemClick", StringComparison.Ordinal);
            int iCall = main.IndexOf ("OpenBrowserEntry (entry);", StringComparison.Ordinal);
            int iOpenDecl = main.IndexOf ("private void OpenBrowserEntry", StringComparison.Ordinal);
            Check (iOnItemClick >= 0 && iCall > iOnItemClick && iOpenDecl > iCall,
                "OnItemClick (browser-ветка) → OpenBrowserEntry (общий исход тапа и подсказки)");

            // ---- формат строки перечисления ЭТАЛОННЫМ печатателем (NBTE-LIST прежнего канона) ----
            Log.Clear ();
            NbtProbeLog.Listing (Path.Combine (_workDir, "ctl"), 1, 3);
            EqS (Log.LastTag (), NbtProbeLog.Tag, "печататель перечисления: тег NBTExplorer");
            EqS (Log.Last (), "NBTE-LIST " + Path.Combine (_workDir, "ctl") + " dirs=1 files=3",
                "NBTE-LIST прежнего канона: `NBTE-LIST <каталог> dirs=<N> files=<N>` (Refresh печатает ЭТУ ЖЕ строку через Navigate)");
            Log.Clear ();
            NbtProbeLog.Listing ("/sdcard/Download/NBTExplorerTest", 2, 5);
            Check (Regex.IsMatch (Log.Last () ?? "", @"^NBTE-LIST \S+ dirs=\d+ files=\d+$"),
                "NBTE-LIST матчит канонический регэксп (dirs=/files=)");
        }

        // ============================================================
        //  СЕКЦИЯ 3. strings.xml: act_refresh ПОСЛЕ hex-подписей, 70 записей
        // ============================================================

        private static void StringsChecks ()
        {
            Console.WriteLine ("--- 3. strings.xml: +1 запись (act_refresh = Refresh), 70 записей ---");

            string strings = ReadSource ("NBTExplorer.Android\\Resources\\values\\strings.xml");

            Check (strings != null, "strings.xml прочитан");
            EqI (CountOccurrences (strings ?? "", "<string"), StringsRecords, "strings.xml: РОВНО 70 записей <string");
            EqI (CountOccurrences (strings ?? "", "<string name=\"act_refresh\">Refresh</string>"), 1, "запись `act_refresh` = `Refresh` объявлена РОВНО один раз");
            EqI (CountOccurrences (strings ?? "", "name=\"act_refresh\""), 1, "ключ `act_refresh` уникален");

            int iHex = (strings ?? "").IndexOf ("hex_hexview", StringComparison.Ordinal);
            int iRefresh = (strings ?? "").IndexOf ("act_refresh", StringComparison.Ordinal);
            Check (iHex >= 0 && iRefresh > iHex, "act_refresh РАЗМЕЩЁН ПОСЛЕ hex-подписей (hex_textview/hex_hexview)");

            // значение `Refresh` уникально среди всех значений (коллизий text= в смоке нет):
            List<string> values = new List<string> ();

            foreach (Match m in Regex.Matches (strings ?? "", "<string\\s+name=\"([^\"]+)\">([^<]*)</string>"))
                values.Add (m.Groups[2].Value);

            EqI (CountOccurrences (string.Join ("\n", values), "Refresh"), 1, "значение `Refresh` уникально среди значений всех записей");
            Check (!HasCrlf (strings), "strings.xml: CRLF = 0");
            Check (!HasBom (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), "strings.xml: BOM нет");
        }

        // ============================================================
        //  СЕКЦИЯ 4. эталоны размеров правленых файлов + csproj без пакетов
        // ============================================================

        private static void SizeChecks ()
        {
            Console.WriteLine ("--- 4. Эталонные размеры правленых файлов (ПО замеру) + LF-only + csproj ---");

            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "FileBrowser.cs")), BrowserBytes, "FileBrowser.cs побайтовый размер ПО замеру S20");
            EqI (LineCount (ReadSource ("NBTExplorer.Android\\FileBrowser.cs")), BrowserLines, "FileBrowser.cs: 233 LF");
            Check (!HasCrlf (ReadSource ("NBTExplorer.Android\\FileBrowser.cs")), "FileBrowser.cs: CRLF = 0");
            Check (!HasBom (RepoPath ("NBTExplorer.Android", "FileBrowser.cs")), "FileBrowser.cs: BOM нет");

            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainBytes, "MainActivity.cs побайтовый размер ПО замеру S20");
            EqI (LineCount (ReadSource ("NBTExplorer.Android\\MainActivity.cs")), MainLines, "MainActivity.cs: 7238 LF");
            Check (!HasCrlf (ReadSource ("NBTExplorer.Android\\MainActivity.cs")), "MainActivity.cs: CRLF = 0");
            Check (!HasBom (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), "MainActivity.cs: BOM нет");

            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes, "strings.xml побайтовый размер ПО замеру S20");
            EqI (LineCount (ReadSource ("NBTExplorer.Android\\Resources\\values\\strings.xml")), StringsLines, "strings.xml: 186 LF");

            // замороженные файлы (S20 НЕ трогала):
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes, "NbtProbeLog.cs: размер НЕ изменился (92559 B — новых форматов строк нет)");
            EqI (LineCount (ReadSource ("NBTExplorer.Android\\NbtProbeLog.cs")), ProbeLogLines, "NbtProbeLog.cs: 1030 LF");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes, "NbtEditScript.cs: размер НЕ изменился (47833 B — whitelist заморожен)");
            EqI (LineCount (ReadSource ("NBTExplorer.Android\\NbtEditScript.cs")), ScriptLines, "NbtEditScript.cs: 756 LF");

            // .cs в каталоге проекта = 20 (новый .cs НЕ добавлен; заглушки — в scripts\verify):
            int csFiles = Directory.GetFiles (RepoPath ("NBTExplorer.Android"), "*.cs", SearchOption.TopDirectoryOnly).Length;
            EqI (csFiles, ProjectCsFiles, "NBTExplorer.Android: .cs в каталоге = 20 (новый файл НЕ добавлен)");

            // csproj продукта и зонда БЕЗ PackageReference (element-level; слово в
            // комментариях-запретах легально — правило проекта):
            string productCsproj = ReadSource ("NBTExplorer.Android\\NBTExplorer.Android.csproj");
            string probeCsproj = ReadSource ("scripts\\verify\\s20probe\\s20probe.csproj");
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
            Check (!probeHasPkg, "csproj зонда s20probe: нет элемента <PackageReference>");
        }

        // ============================================================
        //  СЕКЦИЯ 5. артефакты модели (модель НЕ менялась) + фикстуры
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

            string modelCsproj = ReadSource ("NBTModel\\NBTModel.csproj");
            Check (modelCsproj != null && modelCsproj.IndexOf ("net8.0;net8.0-android", StringComparison.Ordinal) >= 0,
                "NBTModel.csproj: TargetFrameworks net8.0;net8.0-android не тронуты");
        }

        private static void FixtureIntegrityChecks (string levelPath, string regionPath,
            string levelShaBefore, string regionShaBefore, long levelSizeBefore, long regionSizeBefore)
        {
            EqS (Sha256 (levelPath), levelShaBefore, "фикстура level.dat: sha256 ПОСЛЕ прогона = ДО");
            EqS (Sha256 (regionPath), regionShaBefore, "фикстура r.0.0.mca: sha256 ПОСЛЕ прогона = ДО");
            EqL (SizeOf (levelPath), levelSizeBefore, "фикстура level.dat: размер ПОСЛЕ = ДО");
            EqL (SizeOf (regionPath), regionSizeBefore, "фикстура r.0.0.mca: размер ПОСЛЕ = ДО");

            // состав фикстур цел (манифест Tests\Fixtures\FIXTURES.md): 25 файлов, 174 645 B
            string fxRoot = RepoPath ("Tests", "Fixtures", "Substrate.Tests");
            string[] all = Directory.GetFiles (fxRoot, "*", SearchOption.AllDirectories);
            long total = 0;
            foreach (string f in all)
                total += new FileInfo (f).Length;

            EqI (all.Length, 25, "фикстуры: 25 файлов в Tests\\Fixtures\\Substrate.Tests");
            EqL (total, 174645L, "фикстуры: суммарный размер 174 645 B");
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s20work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s20probe: браузер файлов — FilterSuggestions + проводка AutoCompleteTextView/Refresh в MainActivity + strings.xml");
            Console.WriteLine ("контекст: культура процесса = " + CultureInfo.CurrentCulture.Name
                               + ", CodePage=" + Encoding.Default.WebName);
            Console.WriteLine ("временный каталог (все копии только здесь): " + _workDir);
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

            SuggestionChecks ();
            SourceDisciplineChecks ();
            StringsChecks ();
            SizeChecks ();
            BuildArtifactChecks ();
            FixtureIntegrityChecks (levelPath, regionPath, levelShaBefore, regionShaBefore, levelSizeBefore, regionSizeBefore);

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