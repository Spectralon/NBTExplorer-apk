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

namespace S11Probe
{
    // Headless-проверка фазы S11a: подтверждение действий при НЕСОХРАНЁННЫХ ИЗМЕНЕНИЯХ.
    //
    // Проверяются ПРОИЗВОДЯЩИЕ файлы Android-проекта, подключённые через <Compile Include>
    // (NbtConfirmLogic.cs, NbtProbeLog.cs, NbtEditScript.cs, NbtEditLogic.cs), то есть тот же код,
    // что собирается в APK. ЭТАЛОН переноса — десктоп:
    //   `NBTExplorer\Windows\MainForm.cs:317-325`  ConfirmExit ()      — `Close anyway?`
    //   `NBTExplorer\Windows\MainForm.cs:327-335`  ConfirmAction ()    — `… changes.  ` + сообщение
    //   `NBTExplorer\Windows\MainForm.cs:337-343`  обработчик ConfirmAction модели
    //   `NBTExplorer\Windows\MainForm.cs:162/181/256/621` — точки вызова
    //   `NBTExplorer\Controllers\NodeTreeController.cs:176-190` — событие и `return !e.Cancel;`
    //   `NBTExplorer\Controllers\NodeTreeController.cs:407` — `Refresh data anyway?`
    //   `NBTExplorer\Controllers\NodeTreeController.cs:779` — `CheckModifications ()`
    //
    // «Несохраниённые изменения» берутся из МОДЕЛИ (DataNode.IsModified) — модель не правится ни
    // строкой, что отдельно доказывают эталонные sha256 NBTModel.dll (Release/Debug, секция 12).
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s11work\run-*\…, а sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 13).
    //
    // НЕ ПОКРЫВАЕТСЯ ЭТОЙ ФАЗОЙ (осознанно): живой диалог `AndroidFormHost.ConfirmUnsavedChanges`
    // (требует Android: окно, кнопки ряда, «назад», `Abandon ()`) и обвязка MainActivity — они
    // проверяются текстовой дисциплиной (секция 11) и смоуком на устройстве.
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

        // ---- ЭТАЛОН артефактов модели (см. report.md §5): model НЕ правилась ----
        private const string ModelReleaseRel = "NBTModel\\bin\\Release\\net8.0\\NBTModel.dll";
        private const string ModelDebugRel = "NBTModel\\bin\\Debug\\net8.0\\NBTModel.dll";
        private const string ModelReleaseSha = "21000CFF9CC47FFF5EBFE815BB2BD78D96041A5B953036C97A3F5D3CF06E6DB7";
        private const string ModelDebugSha = "864576593969BC123A5E017F82FB3654E21941798FBA01C189CD35BCDE0F1A59";

        // ---- ЭТАЛОН десктопных текстов (списан здесь НЕ с Android-кода, а с десктопа) ----
        private const string DeskTitle = "Unsaved Changes";
        private const string DeskPrefix = "You currently have unsaved changes.  ";   // ДВА пробела
        private const string DeskOpenFile = "Open new file anyway?";
        private const string DeskOpenDir = "Open new folder anyway?";
        private const string DeskSaveFolder = "Open Minecraft save folder anyway?";
        private const string DeskRefresh = "Refresh data anyway?";
        private const string DeskClose = "Close anyway?";

        // ---- алфавит поля `action=` (строго по ТЗ фазы S11a) ----
        private static readonly string[] Tokens = new string[] {
            "openfile", "opendir", "savefolder", "refresh", "close",
        };

        private static readonly string[] UnknownTokens = new string[] {
            "", " ", "frob", "open", "newfile", "OPEN", "close anyway", "delete", "save", "Save",
            "opendirr", "refreshdata", null,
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

        private static int CountChar (string text, char c)
        {
            int n = 0;
            for (int i = 0; i < text.Length; i++)
                if (text[i] == c)
                    n++;

            return n;
        }

        // Снять комментарии: запретительные текстовые проверки обязаны смотреть на КОД, а не на
        // комментарии, где запрещённое имя поименовано как запрет (тот же приём, что s10probe).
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

        // Эмит ОДНОго вызова печатателя: возвращает последнюю перехваченную LogStub строку.
        private static string Logged (Action emit)
        {
            Log.Clear ();
            emit ();

            return Log.Last ();
        }

        // Эмит последовательности: возвращает ВСЕ строки, напечатанные вызовом (печататель обязан
        // давать ровно одну строку на вызов — проверяется длиной снимка).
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

        // Разбор строки подтверждения ЭТАЛОННЫМ регэкспом печатателя: имя группы -> значение.
        private static string Group (string line, string name)
        {
            Match m = NbtProbeLog.ConfirmRx.Match (line ?? "");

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

        // Копия фикстуры во временный каталог внутри workspace.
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

        // ---- «форма» зонда: тот же путь, что у авто-режима AndroidFormHost ----
        //
        // `AndroidFormHost.EditTagScalarHandler` делает ровно одно: `NbtEditLogic.TryParseScalar
        // (data.Tag, text, out error)`. Здесь — тот же вызов, поэтому «правка в себя» проверяется
        // настоящим парсером приложения, а не его копией.
        private static string _formText = "";
        private static int _formCalls;

        private static void InstallFormDelegates ()
        {
            _formText = "";
            _formCalls = 0;

            FormRegistry.EditTagScalar = delegate (TagScalarFormData data) {
                _formCalls++;

                if (data == null || data.Tag == null)
                    return false;

                string error;
                return NbtEditLogic.TryParseScalar (data.Tag, _formText, out error);
            };

            FormRegistry.EditString = delegate (StringFormData data) {
                _formCalls++;

                if (data == null)
                    return false;

                // перенос `EditString.cs:38-42`: значение пишется через Trim ()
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

            if (t.GetProperty (name, flags) != null)
                return true;

            if (t.GetMethod (name, flags) != null)
                return true;

            return t.GetField (name, flags) != null;
        }

        // ============================================================
        //  1. Канон десктопа: тексты, заголовок и сверка с исходниками десктопа
        // ============================================================

        private static void DesktopCanonChecks ()
        {
            Console.WriteLine ("--- 1. канон десктопа: заголовок, префикс с ДВУМЯ пробелами, пять сообщений действия ---");

            EqS (NbtConfirmLogic.UnsavedTitle, DeskTitle, "NbtConfirmLogic.UnsavedTitle равен десктопному заголовку");
            EqS (NbtConfirmLogic.UnsavedPrefix, DeskPrefix, "префикс совпал с десктопным (с пробелами на конце)");
            EqI (NbtConfirmLogic.UnsavedPrefix.Length, 37, "длина префикса = 37: 35 символов фразы + ДВА пробела");
            EqI (DeskPrefix.Length, 37, "эталонная копия префикса (снятая здесь с десктопа) тоже 37 символов");
            EqS (DeskPrefix, NbtConfirmLogic.UnsavedPrefix, "эталонная копия совпала с константой слоя дословно");
            EqI (CountOccurrences (NbtConfirmLogic.UnsavedPrefix, "changes.  "), 1, "после `changes.` ровно ДВА пробела (подстрока `changes.  ` найдена)");
            EqI (CountOccurrences (NbtConfirmLogic.UnsavedPrefix, "changes.   "), 0, "трёх пробелов после `changes.` НЕТ");
            Check (NbtConfirmLogic.UnsavedPrefix.EndsWith (".  ", StringComparison.Ordinal),
                   "префикс заканчивается точкой и ДВУМЯ пробелами — канон десктопа сохранён");
            EqI (CountChar (NbtConfirmLogic.UnsavedPrefix, ' '), 6, "в префиксе ровно шесть пробелов (5 разделителей + 1 лишний после точки)");

            EqS (NbtConfirmLogic.ActionOpenFile, "openfile", "токен ActionOpenFile");
            EqS (NbtConfirmLogic.ActionOpenDir, "opendir", "токен ActionOpenDir");
            EqS (NbtConfirmLogic.ActionSaveFolder, "savefolder", "токен ActionSaveFolder");
            EqS (NbtConfirmLogic.ActionRefresh, "refresh", "токен ActionRefresh");
            EqS (NbtConfirmLogic.ActionClose, "close", "токен ActionClose");

            EqS (NbtConfirmLogic.MessageOpenFile, DeskOpenFile, "сообщение openfile = MainForm.cs:162");
            EqS (NbtConfirmLogic.MessageOpenDir, DeskOpenDir, "сообщение opendir = MainForm.cs:181");
            EqS (NbtConfirmLogic.MessageSaveFolder, DeskSaveFolder, "сообщение savefolder = MainForm.cs:256");
            EqS (NbtConfirmLogic.MessageRefresh, DeskRefresh, "сообщение refresh = NodeTreeController.cs:407");
            EqS (NbtConfirmLogic.MessageClose, DeskClose, "сообщение close = MainForm.cs:320 (ConfirmExit)");

            EqS (NbtConfirmLogic.ConfirmOpenFileMessage, DeskPrefix + DeskOpenFile, "полное сообщение openfile");
            EqS (NbtConfirmLogic.ConfirmOpenDirMessage, DeskPrefix + DeskOpenDir, "полное сообщение opendir");
            EqS (NbtConfirmLogic.ConfirmSaveFolderMessage, DeskPrefix + DeskSaveFolder, "полное сообщение savefolder");
            EqS (NbtConfirmLogic.ConfirmRefreshMessage, DeskPrefix + DeskRefresh, "полное сообщение refresh");
            EqS (NbtConfirmLogic.ConfirmCloseMessage, DeskPrefix + DeskClose, "полное сообщение close");
            EqS (NbtConfirmLogic.ConfirmOpenFileMessage,
                 "You currently have unsaved changes.  Open new file anyway?",
                 "полное сообщение openfile сверено литералом целиком (с двумя пробелами)");
            EqS (NbtConfirmLogic.ConfirmCloseMessage,
                 "You currently have unsaved changes.  Close anyway?",
                 "полное сообщение close сверено литералом целиком (с двумя пробелами)");

            EqI (NbtConfirmLogic.ConfirmActions.Length, 5, "таблица действий: ровно пять токенов");
            foreach (string token in Tokens) {
                Check (Array.IndexOf (NbtConfirmLogic.ConfirmActions, token) >= 0,
                       "в таблицу входит токен '" + token + "'");
            }
            EqI (CountOccurrences (string.Join (",", NbtConfirmLogic.ConfirmActions), "openfile"), 1, "в таблице нет дублей (openfile один раз)");

            // ---- сверка с НАСТОЯЩИМИ исходниками десктопа ----
            string mainForm = ReadRepoFile ("NBTExplorer", "Windows", "MainForm.cs");
            string controller = ReadRepoFile ("NBTExplorer", "Controllers", "NodeTreeController.cs");

            Check (mainForm != null, "исходник десктопа прочитан: NBTExplorer\\Windows\\MainForm.cs");
            Check (controller != null, "исходник десктопа прочитан: NBTExplorer\\Controllers\\NodeTreeController.cs");

            if (mainForm != null) {
                Check (mainForm.Contains ("MessageBox.Show(\"" + DeskPrefix + DeskClose + "\", \"" + DeskTitle + "\", MessageBoxButtons.OKCancel)"),
                       "десктоп печатает ровно нашу строку close: ConfirmExit (MainForm.cs:320)");
                Check (mainForm.Contains ("MessageBox.Show(\"" + DeskPrefix + "\" + actionMessage, \"" + DeskTitle + "\", MessageBoxButtons.OKCancel)"),
                       "десктоп склеивает префикс + сообщение действия ровно как наш ConfirmMessage (MainForm.cs:330)");
                Check (mainForm.Contains ("MessageBox.Show(\"" + DeskPrefix + "\" + e.Message, \"" + DeskTitle + "\", MessageBoxButtons.OKCancel)"),
                       "обработчик события ConfirmAction модели использует тот же текст (MainForm.cs:340)");
                Check (mainForm.Contains ("if (!ConfirmAction(\"" + DeskOpenFile + "\"))"), "точка вызова openfile: MainForm.cs:162");
                Check (mainForm.Contains ("if (!ConfirmAction(\"" + DeskOpenDir + "\"))"), "точка вызова opendir: MainForm.cs:181");
                Check (mainForm.Contains ("if (!ConfirmAction(\"" + DeskSaveFolder + "\"))"), "точка вызова savefolder: MainForm.cs:256");
                Check (mainForm.Contains ("if (!ConfirmExit())"), "точка выхода: MainForm.cs:621");
                EqI (CountOccurrences (mainForm, "\"" + DeskTitle + "\""), 3, "заголовок `Unsaved Changes` встречается в десктопе трижды (три гейтинга)");
                EqI (CountOccurrences (mainForm, "_controller.CheckModifications()"), 6,
                     "десктопный гейтинг CheckModifications () встречается шесть раз: три гейтинга подтверждения + три активации кнопки Save");
                EqI (CountOccurrences (mainForm, "_buttonSave.Enabled = _controller.CheckModifications()"), 3,
                     "три из шести — активность кнопки Save: тот же признак IsModified, что наш индикатор `* unsaved changes` и поле modified=");
                EqI (CountOccurrences (mainForm, "if (_controller.CheckModifications()) {"), 3,
                     "три гейтинга подтверждения: ConfirmExit (319), ConfirmAction (329), обработчик ConfirmAction модели (339)");
                Check (Regex.IsMatch (mainForm, "unsaved changes\\. {2}\""), "в десктопном литерале ровно ДВА пробела после `changes.` (регэксп подтвердил)");
                Check (!Regex.IsMatch (mainForm, "unsaved changes\\. {3}"), "трёх (и более) пробелов после `changes.` в десктопе нет");
                Check (mainForm.Contains ("private bool ConfirmExit ()"), "метод ConfirmExit () найден в десктопном оригинале");
                Check (mainForm.Contains ("private bool ConfirmAction (string actionMessage)"), "метод ConfirmAction (string) найден в десктопном оригинале");
            }

            if (controller != null) {
                Check (controller.Contains ("if (!OnConfirmAction(\"" + DeskRefresh + "\"))"),
                       "десктоп спрашивает `Refresh data anyway?` перед RefreshNode (NodeTreeController.cs:407)");
                Check (controller.Contains ("public event EventHandler<MessageBoxEventArgs> ConfirmAction;"),
                       "событие ConfirmAction объявлено (NodeTreeController.cs:176)");
                Check (controller.Contains ("private bool OnConfirmAction (string message)"),
                       "обёртка OnConfirmAction (string) найдена (NodeTreeController.cs:184)");
                Check (controller.Contains ("return !e.Cancel;"), "отказ диалога = !e.Cancel (NodeTreeController.cs:188)");
                Check (controller.Contains ("public bool CheckModifications ()"), "CheckModifications () найдена (NodeTreeController.cs:779)");
                Check (controller.Contains ("dataNode.IsModified"), "десктоп определяет грязность по DataNode.IsModified");
            }

            Console.WriteLine ();
        }

        private static string ReadRepoFile (params string[] parts)
        {
            string path = RepoPath (parts);

            try {
                return File.Exists (path) ? File.ReadAllText (path) : null;
            } catch (Exception) {
                return null;
            }
        }

        // ============================================================
        //  2. Таблица действий: RequiresConfirm / ActionMessage / ConfirmMessage / нормализация
        // ============================================================

        private static void ActionTableChecks ()
        {
            Console.WriteLine ("--- 2. таблица действий: RequiresConfirm, ConfirmMessage, нормализация токена ---");

            foreach (string token in Tokens) {
                Check (NbtConfirmLogic.RequiresConfirm (token), "RequiresConfirm('" + token + "') == true (требует подтверждения)");
                EqS (NbtConfirmLogic.ConfirmMessage (token), DeskPrefix + ExpectedMessage (token),
                     "ConfirmMessage('" + token + "') = канон десктопа");
                EqS (NbtConfirmLogic.ActionMessage (token), ExpectedMessage (token),
                     "ActionMessage('" + token + "') = сообщение действия без префикса");
            }

            // неизвестный токен — НЕ требует подтверждения (безопасное поведение зафиксировано)
            foreach (string bad in UnknownTokens) {
                Check (!NbtConfirmLogic.RequiresConfirm (bad),
                       "RequiresConfirm(" + Show (bad) + ") == false: неизвестное действие подтверждения не получает");
                Check (NbtConfirmLogic.ConfirmMessage (bad) == null,
                       "ConfirmMessage(" + Show (bad) + ") == null: текст придуман быть не может");
                Check (NbtConfirmLogic.ActionMessage (bad) == null,
                       "ActionMessage(" + Show (bad) + ") == null");
            }

            // нормализация: регистр и пробелы
            foreach (string token in Tokens) {
                Check (NbtConfirmLogic.RequiresConfirm ("  " + token + "  "), "токен '" + token + "' проходит с обрамляющими пробелами");
                Check (NbtConfirmLogic.RequiresConfirm (token.ToUpperInvariant ()), "токен '" + token + "' проходит в верхнем регистре");
                EqS (NbtConfirmLogic.ConfirmMessage (token.ToUpperInvariant ()), DeskPrefix + ExpectedMessage (token),
                     "регистр токена не меняет канон сообщения (" + token + ")");
            }

            EqS (NbtConfirmLogic.NormalizeAction ("  OpenFile "), "openfile", "NormalizeAction тримит и приводит к нижнему регистру");
            EqS (NbtConfirmLogic.NormalizeAction (null), "", "NormalizeAction(null) = пустая строка");
            EqS (NbtConfirmLogic.NormalizeAction (""), "", "NormalizeAction(\"\") = пустая строка");
            EqS (NbtConfirmLogic.NormalizeAction ("Frobnicate"), "frobnicate", "NormalizeAction не изобретает токенов");
            EqB (NbtConfirmLogic.IsConfirmAction ("refresh"), true, "IsConfirmAction('refresh')");
            EqB (NbtConfirmLogic.IsConfirmAction ("frobnicate"), false, "IsConfirmAction('frobnicate') == false");

            EqS (NbtConfirmLogic.UnknownActionError ("frobnicate"), "unknown confirm action: frobnicate",
                 "UnknownActionError: формулировка отказа зафиксирована");
            EqS (NbtConfirmLogic.UnknownActionError ("  Close  Anyway "), "unknown confirm action: Close  Anyway",
                 "UnknownActionError тримит вход, но не переписывает его");
            EqS (NbtConfirmLogic.UnknownActionError (null), "unknown confirm action: -",
                 "UnknownActionError(null) = `unknown confirm action: -`");

            EqS (NbtConfirmLogic.CancelledNote ("openfile"), "cancelled: openfile — документ не потерян",
                 "статусная заметка отказа зафиксирована (UI-строка, не logcat)");
            EqS (NbtConfirmLogic.ConfirmedNote ("close"), "confirmed: close", "статусная заметка подтверждения зафиксирована");

            Console.WriteLine ();
        }

        private static string ExpectedMessage (string token)
        {
            if (token == "openfile")
                return DeskOpenFile;

            if (token == "opendir")
                return DeskOpenDir;

            if (token == "savefolder")
                return DeskSaveFolder;

            if (token == "refresh")
                return DeskRefresh;

            if (token == "close")
                return DeskClose;

            return null;
        }

        // ============================================================
        //  3. Предикат ShouldConfirm: чистый документ — подтверждения нет вовсе
        // ============================================================

        private static void ShouldConfirmChecks ()
        {
            Console.WriteLine ("--- 3. ShouldConfirm: гейтинг по несохранённым изменениям (десктопный CheckModifications) ---");

            foreach (string token in Tokens) {
                EqB (NbtConfirmLogic.ShouldConfirm (false, token), false,
                     "ShouldConfirm(modified=false, '" + token + "') == false: подтверждения нет ВОВСЕ");
                EqB (NbtConfirmLogic.ShouldConfirm (true, token), true,
                     "ShouldConfirm(modified=true, '" + token + "') == true: подтверждение требуется");
            }

            foreach (string bad in UnknownTokens) {
                EqB (NbtConfirmLogic.ShouldConfirm (true, bad), false,
                     "ShouldConfirm(modified=true, " + Show (bad) + ") == false: неизвестное действие не подтверждается (дальше — отказ вызывающей стороны)");
                EqB (NbtConfirmLogic.ShouldConfirm (false, bad), false,
                     "ShouldConfirm(modified=false, " + Show (bad) + ") == false");
            }

            // десктопная логика: грязный флаг решает всё, токен из таблицы — только наличие текста
            EqB (NbtConfirmLogic.ShouldConfirm (false, "openfile")
                 || NbtConfirmLogic.ShouldConfirm (false, "close"), false,
                 "ни одно действие не подтверждается для чистого документа");

            Console.WriteLine ();
        }

        // ============================================================
        //  4. Формат logcat-строки: печататель NbtProbeLog.Confirm + эталонный регэксп
        // ============================================================

        private static void LogFormatChecks ()
        {
            Console.WriteLine ("--- 4. формат строки подтверждения: печататель NbtProbeLog.Confirm и регэксп ConfirmRx ---");

            Check (NbtProbeLog.ConfirmRx != null, "NbtProbeLog.ConfirmRx опубликован");
            Check (NbtProbeLog.ConfirmRx.ToString () == NbtProbeLog.ConfirmPattern,
                   "ConfirmRx построен ровно из константы ConfirmPattern (расхождения нет)");
            EqS (NbtProbeLog.ConfirmPattern,
                 "^NBTE-CONFIRM (\\S+) action=(openfile|opendir|savefolder|refresh|close) modified=(true|false) result=(ok|cancel)$",
                 "эталонный шаблон совпал с ТЗ фазы S11a");

            string path = "/sdcard/Download/NBTExplorerTest/level.dat";

            // 4 эталонных комбинации modified × result
            string okTrue = Logged (delegate { NbtProbeLog.Confirm (path, "openfile", true, true); });
            EqS (okTrue, "NBTE-CONFIRM " + path + " action=openfile modified=true result=ok",
                 "печататель: ok + modified=true (позитивная ветка смоука)");
            RxOk (okTrue, NbtProbeLog.ConfirmRx, "эталонная ok/true-строка разбирается ConfirmRx");

            string okFalse = Logged (delegate { NbtProbeLog.Confirm (path, "opendir", false, true); });
            EqS (okFalse, "NBTE-CONFIRM " + path + " action=opendir modified=false result=ok",
                 "печататель: ok + modified=false (значение формата поддержано печатателем)");
            RxOk (okFalse, NbtProbeLog.ConfirmRx, "эталонная ok/false-строка разбирается ConfirmRx");

            string cancelTrue = Logged (delegate { NbtProbeLog.Confirm (path, "close", true, false); });
            EqS (cancelTrue, "NBTE-CONFIRM " + path + " action=close modified=true result=cancel",
                 "печататель: cancel + modified=true (отказ пользователя)");
            RxOk (cancelTrue, NbtProbeLog.ConfirmRx, "эталонная cancel/true-строка разбирается ConfirmRx");

            string cancelFalse = Logged (delegate { NbtProbeLog.Confirm (path, "refresh", false, false); });
            EqS (cancelFalse, "NBTE-CONFIRM " + path + " action=refresh modified=false result=cancel",
                 "печататель: cancel + modified=false");
            RxOk (cancelFalse, NbtProbeLog.ConfirmRx, "эталонная cancel/false-строка разбирается ConfirmRx");

            // все пять токенов проходят через печататель и регэксп
            foreach (string token in Tokens) {
                string line = Logged (delegate { NbtProbeLog.Confirm (path, token, true, true); });
                EqS (line, "NBTE-CONFIRM " + path + " action=" + token + " modified=true result=ok",
                     "строка для токена '" + token + "' собрана канонически");
                EqS (Group (line, "1"), path, "группа пути для '" + token + "'");
                EqS (Group (line, "2"), token, "группа action= для '" + token + "'");
                EqS (Group (line, "3"), "true", "группа modified= для '" + token + "'");
                EqS (Group (line, "4"), "ok", "группа result= для '" + token + "'");
            }

            // «ровно одна строка на подтверждение»
            int before = Log.Count;
            NbtProbeLog.Confirm (path, "savefolder", true, false);
            EqI (Log.Count - before, 1, "один вызов печатателя = РОВНО ОДНА строка лога");

            // строка без переводов строк и с ровно четырьмя пробелами
            Check (!okTrue.Contains ("\n") && !okTrue.Contains ("\r"), "в напечатанной строке нет переводов строк");
            EqI (CountChar (okTrue, ' '), 4, "в строке ровно четыре разделителя-пробела (пять полей)");

            Console.WriteLine ();
        }

        // ============================================================
        //  5. Строгость формата: регэксп обязан ОТВЕРГАТЬ мусор
        // ============================================================

        private static void StrictFormatChecks ()
        {
            Console.WriteLine ("--- 5. строгость ConfirmRx: лишнее поле, неизвестный action=, неизвестный result=, чужой префикс ---");

            string good = "NBTE-CONFIRM /sdcard/level.dat action=openfile modified=true result=ok";

            RxOk (good, NbtProbeLog.ConfirmRx, "эталонная строка проходит");

            // лишнее поле / неверный порядок / пропущенное поле
            RxNo (good + " extra=1", NbtProbeLog.ConfirmRx, "лишнее поле в конце — отказ");
            RxNo ("extra=1 " + good, NbtProbeLog.ConfirmRx, "лишнее поле в начале — отказ");
            RxNo ("NBTE-CONFIRM /sdcard/level.dat modified=true action=openfile result=ok", NbtProbeLog.ConfirmRx,
                  "перестановка полей — отказ");
            RxNo ("NBTE-CONFIRM /sdcard/level.dat action=openfile result=ok", NbtProbeLog.ConfirmRx,
                  "нет поля modified= — отказ");
            RxNo ("NBTE-CONFIRM /sdcard/level.dat modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "нет поля action= — отказ");
            RxNo ("NBTE-CONFIRM action=openfile modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "пустое первое поле (путь) — отказ");
            RxNo (good + " ", NbtProbeLog.ConfirmRx, "замыкающий пробел — отказ (строка обязана быть ровно одной)");
            RxOk (good + "\n", NbtProbeLog.ConfirmRx,
                  "ФИКСАЦИЯ PITFALL (§6 фазы S10a): `$` в .NET совпадает и перед завершающим переводом строки, "
                  + "поэтому строгость формата обеспечивает печататель (он не вставляет переводов), а не регэксп");
            RxNo (good + "\nNBTE-CONFIRM /x action=close modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "склейка ДВУХ строк — отказ ($ не даёт запаса в середине строки)");

            // неизвестный action=
            string[] badActions = new string[] { "delete", "save", "newfile", "open", "CLOSE", "Refresh", "open_dir", "opendirr", "-" };
            foreach (string bad in badActions)
                RxNo ("NBTE-CONFIRM /sdcard/level.dat action=" + bad + " modified=true result=ok", NbtProbeLog.ConfirmRx,
                      "неизвестный action=" + bad + " — отказ");

            // неизвестный result=
            string[] badResults = new string[] { "failed", "OK", "Ok", "accepted", "yes", "cancel-", "-" };
            foreach (string bad in badResults)
                RxNo ("NBTE-CONFIRM /sdcard/level.dat action=openfile modified=true result=" + bad, NbtProbeLog.ConfirmRx,
                      "неизвестный result=" + bad + " — отказ");

            // modified= принимает только true/false
            string[] badModified = new string[] { "TRUE", "1", "yes", "null", "-" };
            foreach (string bad in badModified)
                RxNo ("NBTE-CONFIRM /sdcard/level.dat action=openfile modified=" + bad + " result=ok", NbtProbeLog.ConfirmRx,
                      "неизвестный modified=" + bad + " — отказ");

            // чужие префиксы и чужие форматы
            RxNo ("NBTE-CONFIRMX /sdcard/level.dat action=openfile modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "префикс с хвостом — отказ");
            RxNo ("NBTE-CONFIRMX /sdcard/level.dat action=openfile modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "усечённый префикс — отказ");
            RxNo ("  NBTE-CONFIRM /sdcard/level.dat action=openfile modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "ведущие пробелы — отказ");
            RxNo ("xNBTE-CONFIRM /sdcard/level.dat action=openfile modified=true result=ok", NbtProbeLog.ConfirmRx,
                  "префикс не с начала строки — отказ");
            RxNo ("NBTE-SAVE /sdcard/level.dat result=ok modified=false wasmodified=true", NbtProbeLog.ConfirmRx,
                  "строка сохранения не разбирается регэкспом подтверждения");
            RxNo ("NBTE-HEX probeHex bytes=3 per=1 caret=3 sel=0 result=ok", NbtProbeLog.ConfirmRx,
                  "строка hex-формы не разбирается регэкспом подтверждения");

            // наша строка не должна разбираться ЧУЖИМИ опубликованными регэкспами
            foreach (string other in new string[] {
                NbtProbeLog.RulesRx, NbtProbeLog.SearchRx, NbtProbeLog.ReplaceRx,
                NbtProbeLog.ReplaceAllRx, NbtProbeLog.ReplSetRx,
            }) {
                RxNo (good, other, "строка подтверждения не матчится чужим эталонным регэкспом (" + other.Substring (0, Math.Min (24, other.Length)) + "…)");
            }
            RxNo (good, NbtProbeLog.HexRx, "строка подтверждения не матчится HexRx");

            // печататель не рисует валидную строку для неизвестного токена (оборонительный резерв)
            string defensive = Logged (delegate { NbtProbeLog.Confirm ("/x", "frobnicate", true, true); });
            EqS (defensive, "NBTE-CONFIRM /x action=frobnicate modified=true result=ok",
                 "резерв печатателя для неизвестного токена фиксируется как есть");
            RxNo (defensive, NbtProbeLog.ConfirmRx,
                  "такая строка НЕ разбирается эталонным регэкспом: значит вызывающая сторона обязана отказать ДО печати (так и сделано)");

            Console.WriteLine ();
        }

        // ============================================================
        //  6. Санитайз значений (путь с пробелом/переводом строки, пустое)
        // ============================================================

        private static void SanitizeChecks ()
        {
            Console.WriteLine ("--- 6. санитайз первого поля: пробел → `_`, перевод строки → `¶`, пусто → `-` (как S8/S9/S10) ---");

            string spaced = Logged (delegate { NbtProbeLog.Confirm ("/sdcard/Download/NBT Explorer/level.dat", "close", true, false); });
            EqS (spaced, "NBTE-CONFIRM /sdcard/Download/NBT_Explorer/level.dat action=close modified=true result=cancel",
                 "пробел в пути файла заменён на `_` (тот же санитайз, что у NBTE-SAVE)");
            RxOk (spaced, NbtProbeLog.ConfirmRx, "путь с подчёркиванием разбирается ConfirmRx");
            EqS (Group (spaced, "1"), "/sdcard/Download/NBT_Explorer/level.dat", "первое поле — весь путь целиком (с подчёркиванием)");

            string nl = Logged (delegate { NbtProbeLog.Confirm ("bad\npath", "openfile", true, true); });
            EqS (nl, "NBTE-CONFIRM bad¶path action=openfile modified=true result=ok",
                 "перевод строки в пути заменён на `¶` (строка остаётся ОДНОЙ logcat-записью)");
            EqS (Logged (delegate { NbtProbeLog.Confirm ("bad\rpath", "openfile", true, true); }),
                 "NBTE-CONFIRM bad¶path action=openfile modified=true result=ok",
                 "возврат каретки тоже становится `¶`");

            EqS (Logged (delegate { NbtProbeLog.Confirm ("", "opendir", true, true); }),
                 "NBTE-CONFIRM - action=opendir modified=true result=ok",
                 "пустой путь → `-`");
            EqS (Logged (delegate { NbtProbeLog.Confirm (null, "opendir", true, true); }),
                 "NBTE-CONFIRM - action=opendir modified=true result=ok",
                 "null-путь → `-`");
            EqS (Logged (delegate { NbtProbeLog.Confirm ("/x", null, true, true); }),
                 "NBTE-CONFIRM /x action=- modified=true result=ok",
                 "null-токен действия → `-` (и регэксп такую строку отвергает — см. секцию 5)");
            EqS (Logged (delegate { NbtProbeLog.Confirm ("/sdcard/Download/табличка/level.dat", "refresh", true, true); }),
                 "NBTE-CONFIRM /sdcard/Download/табличка/level.dat action=refresh modified=true result=ok",
                 "не-Latin-символы пути сохраняются как есть (только табуляция/пробелы режутся)");

            string tabbed = Logged (delegate { NbtProbeLog.Confirm ("/a\tb/level.dat", "refresh", true, true); });
            EqS (tabbed, "NBTE-CONFIRM /a_b/level.dat action=refresh modified=true result=ok",
                 "табуляция (Horiz. whitespace) тоже становится `_`");

            Console.WriteLine ();
        }

        // ============================================================
        //  7. Модель: «несохранённые изменения» = DataNode.IsModified (реальная фикстура)
        // ============================================================

        private static void ModelDirtyChecks ()
        {
            Console.WriteLine ("--- 7. модель: признак несохранённых изменений — настоящий DataNode.IsModified на level.dat ---");

            string copy = TempCopy (LevelRel, "dirty");
            EqS (Sha256 (copy), LevelSha, "копия level.dat развёрнута во временный каталог (sha256 совпал с фикстурой)");

            InstallFormDelegates ();

            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (copy);
            Check (doc != null, "копия открыта (`NbtFileDataNode.TryCreateFrom`)");

            if (doc == null) {
                ClearFormDelegates ();
                Console.WriteLine ();
                return;
            }

            doc.Expand ();
            EqB (doc.IsModified, false, "свежеоткрытый документ НЕ грязный (ShouldConfirm даст false)");
            EqB (NbtConfirmLogic.ShouldConfirm (doc.IsModified, NbtConfirmLogic.ActionOpenFile), false,
                 "чистый документ: подтверждение открытия нового файла НЕ требуется — диалога и строки нет");
            EqB (NbtConfirmLogic.ShouldConfirm (doc.IsModified, NbtConfirmLogic.ActionClose), false,
                 "чистый документ: подтверждение выхода НЕ требуется");

            DataNode tags = TagsRoot (doc);
            Check (!ReferenceEquals (tags, doc), "тег-корень — отдельный узел (`Data`), как в `NbtDocumentOpener.ResolveTagsRoot`");

            DataNode gameType = ChildByName (tags, "GameType");
            Check (gameType != null, "узел `Data/GameType` найден (TAG_Int = 0)");

            if (gameType != null) {
                _formText = "7";
                bool edited = gameType.EditNode ();
                EqB (edited, true, "штатная правка модели принята (`EditNode` → форма → `IsDataModified`)");
                EqB (doc.IsModified, true, "документ СТАЛ грязным: индикатор `* unsaved changes` и подтверждение включаются");
                EqB (NbtConfirmLogic.ShouldConfirm (doc.IsModified, NbtConfirmLogic.ActionOpenFile), true,
                     "грязный документ: подтверждение требуется — ровно та логика, что у десктопного `ConfirmAction`");

                foreach (string token in Tokens) {
                    Check (NbtConfirmLogic.ShouldConfirm (doc.IsModified, token),
                           "грязный документ подтверждает действие '" + token + "'");
                }

                // строка подтверждения описывает документ ПОД УГРОЗОЙ
                string line = Logged (delegate { NbtProbeLog.Confirm (copy, NbtConfirmLogic.ActionRefresh, doc.IsModified, false); });
                RxOk (line, NbtProbeLog.ConfirmRx, "строка подтверждения грязного документа разбирается эталонным регэкспом");
                EqS (Group (line, "2"), "refresh", "перезагрузка этого же файла идёт токеном refresh (десктопный Refresh data anyway?)");
                EqS (Group (line, "3"), "true", "modified=true снято ДО действия (после перезагрузки флаг уже другой)");
                EqS (Group (line, "4"), "cancel", "отказ пользователя = result=cancel");
            }

            ClearFormDelegates ();

            Console.WriteLine ();
        }

        // ============================================================
        //  8. Механизм `touch:`/`setmodified:` — грязный документ без записи на диск
        // ============================================================

        private static void TouchMechanismChecks ()
        {
            Console.WriteLine ("--- 8. touch: / setmodified:on|off — предзаполнение, правка «в себя» и сброс флага без записи на диск ---");

            string copy = TempCopy (LevelRel, "touch");
            EqS (Sha256 (copy), LevelSha, "копия level.dat для механизма «грязности» совпала с эталоном ДО правки");

            InstallFormDelegates ();

            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (copy);
            Check (doc != null, "копия открыта для механизма touch");

            if (doc == null) {
                ClearFormDelegates ();
                Console.WriteLine ();
                return;
            }

            doc.Expand ();
            DataNode tags = TagsRoot (doc);

            // ---- предзаполнение EditValueText по типам ----
            DataNode difficulty = ChildByName (tags, "Difficulty");
            Check (difficulty != null, "узел `Data/Difficulty` найден (TAG_Byte = 2)");
            EqS (difficulty == null ? null : NbtEditScript.EditValueText (difficulty), "2",
                 "EditValueText(TAG_Byte 2) = `2` — то же предзаполнение, что показывает форма");

            DataNode levelName = ChildByName (tags, "LevelName");
            Check (levelName != null, "узел `Data/LevelName` найден (TAG_String)");
            EqS (levelName == null ? null : NbtEditScript.EditValueText (levelName), "1.8.3-survival",
                 "EditValueText(TAG_String) = само значение строки");

            DataNode options = ChildByName (tags, "generatorOptions");
            Check (options != null, "узел `Data/generatorOptions` найден (TAG_String пустой)");
            EqS (options == null ? null : NbtEditScript.EditValueText (options), "",
                 "EditValueText пустой TAG_String = пустая строка (не null: пустое значение легально)");

            DataNode dayTime = ChildByName (tags, "DayTime");
            Check (dayTime != null, "узел `Data/DayTime` найден (TAG_Long)");
            EqS (dayTime == null ? null : NbtEditScript.EditValueText (dayTime), "717",
                 "EditValueText(TAG_Long 717) = `717`");

            DataNode border = ChildByName (tags, "BorderDamagePerBlock");
            Check (border != null, "узел `Data/BorderDamagePerBlock` найден (TAG_Double 0.2)");

            if (border != null) {
                string text = NbtEditScript.EditValueText (border);
                EqS (text, "0.2", "EditValueText(TAG_Double) форматируется ИНВАРИАНТНОЙ культурой (культура процесса = "
                                   + CultureInfo.CurrentCulture.Name + ")");
                Check (!text.Contains (","), "в тексте нет запятой — десятичный разделитель точки не зависит от локали");

                string parseError;
                bool parsed = NbtEditLogic.TryParseScalar (((TagDataNode)border).Tag, text, out parseError);
                EqB (parsed, true, "настоящий парсер приложения принимает предзаполнение вещественного тега (round-trip)");
                EqS (((TagDataNode)border).Tag.ToTagDouble ().Data.ToString ("R", CultureInfo.InvariantCulture), "0.2",
                     "после разбора значение тега осталось 0.2");
            }

            DataNode gameRules = ChildByName (tags, "GameRules");
            Check (gameRules != null, "узел `Data/GameRules` найден (TAG_Compound)");
            Check (gameRules == null || NbtEditScript.EditValueText (gameRules) == null,
                   "EditValueText(TAG_Compound) == null: контейнеры правкой «в себя» не пачкаются — исполнитель обязан отказать");
            Check (tags == null || NbtEditScript.EditValueText (tags) == null,
                   "EditValueText корневого TAG_Compound == null");

            // синтетический TAG_Byte 200: documented-ограничение (десктопный парсер sbyte)
            TagDataNode big = TagDataNode.CreateFromTag (new TagNodeByte (200));
            Check (big != null, "синтетический TAG_Byte (200) создан (`TagDataNode.CreateFromTag`)");
            EqS (big == null ? null : NbtEditScript.EditValueText (big), "200",
                 "EditValueText(TAG_Byte 200) = `200` — предзаполнение как у формы");

            if (big != null) {
                string bigError;
                bool bigParsed = NbtEditLogic.TryParseScalar (big.Tag, NbtEditScript.EditValueText (big), out bigError);
                EqB (bigParsed, false,
                     "ФИКСАЦИЯ ОГРАНИЧЕНИЯ: правка «в себя» по байту ≥ 128 НЕВОЗМОЖНА — десктопный `sbyte.Parse` ("
                     + "NbtEditLogic.cs:78) такой текст не читает; на устройстве touch: по такому тегу даст обычный отказ");
                Check (!string.IsNullOrEmpty (bigError), "отказ разбора сопровождается текстом ошибки (как в интерактивной форме)");
            }

            // ---- «правка в себя»: IsModified поднимается, байты файла НЕ меняются ----
            DataNode spawnX = ChildByName (tags, "SpawnX");
            Check (spawnX != null, "узел `Data/SpawnX` найден (TAG_Int = 200)");

            if (spawnX != null) {
                string prefill = NbtEditScript.EditValueText (spawnX);
                EqS (prefill, "200", "EditValueText(TAG_Int SpawnX=200) = `200`");

                EqB (doc.IsModified, false, "до правки «в себя» документ чистый");

                _formText = prefill;
                bool touched = spawnX.EditNode ();
                EqB (touched, true, "модель приняла правку «в себя» (тот же путь, что `edit:` и кнопка `Edit`)");
                EqB (doc.IsModified, true, "touch: поднял IsModified — документ грязный, подтверждения включаются");
                EqI (((TagDataNode)spawnX).Tag.ToTagInt ().Data, 200, "значение тега НЕ изменилось (правка «в себя»)");
                EqS (Sha256 (copy), LevelSha, "файл копии ПОБайТОВО НЕ изменился: записи на диск не было (`save:` в скрипте нет)");
                EqL (SizeOf (copy), 1140L, "размер копии остался 1140 B");

                string line = Logged (delegate { NbtProbeLog.Confirm (copy, NbtConfirmLogic.ActionOpenFile, doc.IsModified, true); });
                RxOk (line, NbtProbeLog.ConfirmRx, "после touch: строка подтверждения печатается настоящим печатателем");
                EqS (Group (line, "3"), "true", "modified=true после touch:");
                EqS (Group (line, "4"), "ok", "авто-ответ `allow` даёт result=ok");
            }

            // ---- setmodified:off → RefreshNode(): флаг сброшен, файл не тронут ----
            EqB (((TagDataNode)spawnX).Tag.ToTagInt ().Data == 200, true, "перед сбросом тег всё ещё 200");
            Check (doc.CanRefreshNode, "узел документа умеет `CanRefreshNode` (NodeCapabilities.Refresh у NbtFileDataNode)");

            bool refreshed = doc.RefreshNode ();
            EqB (refreshed, true, "RefreshNode () выполнен — это и есть легальный `setmodified:off`");
            EqB (doc.IsModified, false, "после RefreshNode () документ СНОВА чистый");
            EqB (NbtConfirmLogic.ShouldConfirm (doc.IsModified, NbtConfirmLogic.ActionClose), false,
                 "чистый документ после сброса: подтверждения выхода нет (ни окна, ни строки)");
            EqS (Sha256 (copy), LevelSha, "после RefreshNode () копия файла по-прежнему побайтово равна эталону (никакой записи)");

            ClearFormDelegates ();

            Console.WriteLine ();
        }

        // ============================================================
        //  9. Скриптовый вход `nbte-act`: whitelist и разбор новых видов
        // ============================================================

        private static void ScriptParseChecks ()
        {
            Console.WriteLine ("--- 9. nbte-act фазы S11a: whitelist (18 + 3 = 21; после S11b — 27; после S12a — 29; после S12b — 30) и разбор confirm:/setmodified:/touch: ---");

            EqI (NbtEditScript.KnownKinds.Length, 18, "KnownKinds остался равным 18 (эталон s8probe не сломан)");
            EqI (NbtEditScript.ConfirmKinds.Length, 3, "ConfirmKinds: ровно три новых вида фазы S11a");

            // Эталон числа видов ПЕРЕПИСАН фазой S11b (был 21 = 18 + 3): фаза S11b законно добавила
            // ещё шесть видов (`selectadd`/`selectdel`/`selecttoggle`/`selectprimary`/`selectclear`/
            // `deleteselected`) отдельным списком `BatchKinds`, поэтому полный whitelist — 27.
            // `KnownKinds` = 18 и `ConfirmKinds` = 3 при этом не тронуты — на них смотрят s8probe и
            // эта секция; пересчёт полного whitelist'а проверяет `scripts\verify\s11bprobe`.
            //
            // ЭТАЛОН 27 ПЕРЕПИСАН ФАЗОЙ S12a (задача S12a-1, разрешено постановкой): фаза S12a законно
            // добавила ещё два вида (`moveup`/`movedown`) отдельным списком `MoveKinds`, поэтому полный
            // whitelist — 29. Состав и порядок прежних 27 видов не менялся; `KnownKinds` = 18 и
            // `ConfirmKinds` = 3 не тронуты. Единственная изменённая эталонная константа этого зонда —
            // число ниже (проверок стало 581 + 2, потому что цикл ниже проходит по всему whitelist'у).
            // ЭТАЛОН 29 ПЕРЕПИСАН ФАЗОЙ S12b (задача S12b-1, разрешено постановкой): фаза S12b законно
            // добавила ещё ОДИН вид (`clearlist`) отдельным списком `ClearKinds`, поэтому полный
            // whitelist — 30. Состав и порядок прежних 29 видов не менялся; `KnownKinds` = 18 и
            // `ConfirmKinds` = 3 не тронуты. Единственная изменённая эталонная константа этого зонда —
            // число ниже (проверок стало на 1 больше, потому что цикл ниже проходит по всему whitelist'у).
            EqI (NbtEditScript.AllKinds.Length, 30, "полный whitelist nbte-act: 18 + 3 (S11a) + 6 (S11b) + 2 (S12a) + 1 (S12b) = 30 вид");

            foreach (string kind in NbtEditScript.AllKinds)
                Check (NbtEditScript.IsKnownKind (kind), "whitelist принимает '" + kind + "'");

            foreach (string kind in NbtEditScript.ConfirmKinds) {
                Check (NbtEditScript.IsConfirmKind (kind), "IsConfirmKind('" + kind + "') == true");
                Check (Array.IndexOf (NbtEditScript.KnownKinds, kind) < 0,
                       "новый вид '" + kind + "' НЕ добавлен в эталонный KnownKinds (решение зафиксировано в комментарии слоя)");
            }

            EqB (NbtEditScript.IsConfirmKind ("edit"), false, "IsConfirmKind('edit') == false");
            EqB (NbtEditScript.IsConfirmKind ("save"), false, "IsConfirmKind('save') == false");
            EqB (NbtEditScript.IsConfirmKind ("frobnicate"), false, "IsConfirmKind('frobnicate') == false");
            EqB (NbtEditScript.IsConfirmKind (null), false, "IsConfirmKind(null) == false");
            EqB (NbtEditScript.IsConfirmKind (""), false, "IsConfirmKind(\"\") == false");

            Check (!NbtEditScript.IsKnownKind ("frobnicate"), "whitelist по-прежнему отвергает 'frobnicate'");
            Check (!NbtEditScript.IsKnownKind ("confirms"), "отказ на опечатке 'confirms' (приrostka нет в whitelist)");
            Check (NbtEditScript.IsKnownKind ("CONFIRM") && NbtEditScript.IsKnownKind (" Touch "),
                   "регистр и пробелы вида не влияют (нормализация whitelist)");

            EqS (NbtEditScript.UnknownOperationError ("frobnicate"), "unknown operation: frobnicate",
                 "диагноз неизвестного вида не изменился (эталон S8)");

            // ---- разборconfirm: ----
            List<NbtEditScript.EditAction> one = NbtEditScript.Parse ("confirm:refresh");
            EqI (one.Count, 1, "confirm: разбирается в одну операцию");
            EqS (one[0].Kind, "confirm", "Kind = confirm");
            EqS (one[0].Path, "refresh", "Path = токен действия");
            Check (one[0].Value == null, "у confirm: нет поля значения");
            Check (NbtEditScript.IsConfirmKind (one[0].Kind), "разобранный вид проходит проверку домена");

            foreach (string token in Tokens) {
                List<NbtEditScript.EditAction> acts = NbtEditScript.Parse ("confirm:" + token);
                Check (acts.Count == 1 && acts[0].Kind == "confirm" && acts[0].Path == token,
                       "confirm:" + token + " разобран канонически");
            }

            List<NbtEditScript.EditAction> spaced = NbtEditScript.Parse (" confirm : OpenFile ");
            EqI (spaced.Count, 1, "confirm с пробелами вокруг вида и токена разбирается");
            EqS (spaced[0].Kind, "confirm", "вид нормализован (trim + lower)");
            EqS (spaced[0].Path, "OpenFile", "токен тримится, но НЕ приводится к нижнему регистру разборщиком (нормализует слой)");
            Check (NbtConfirmLogic.RequiresConfirm (spaced[0].Path),
                   "нормализация слоя принимает 'OpenFile' из `nbte-act` (регистронезависимость токена)");

            List<NbtEditScript.EditAction> empty = NbtEditScript.Parse ("confirm:");
            EqI (empty.Count, 1, "confirm: без токена всё равно одна операция");
            Check (string.IsNullOrEmpty (empty[0].Path), "пустой токен доходит до исполнителя (тот печатает диагноз)");
            Check (!NbtConfirmLogic.RequiresConfirm (empty[0].Path), "пустой токен не считается действием, требующим подтверждения");

            // ---- разбор setmodified: ----
            List<NbtEditScript.EditAction> on = NbtEditScript.Parse ("setmodified:on:/level.dat/Data/GameType");
            EqI (on.Count, 1, "setmodified:on:<путь> разбирается в одну операцию");
            EqS (on[0].Kind, "setmodified", "Kind = setmodified");
            EqS (on[0].Path, "on", "Path = флаг");
            EqS (on[0].Value, "/level.dat/Data/GameType", "Value = путь узла");

            List<NbtEditScript.EditAction> off = NbtEditScript.Parse ("setmodified:off");
            EqI (off.Count, 1, "setmodified:off — одна операция");
            EqS (off[0].Path, "off", "Path = флаг off");
            Check (off[0].Value == null, "у setmodified:off нет пути узла (сброс идёт по документу)");

            List<NbtEditScript.EditAction> badFlag = NbtEditScript.Parse ("setmodified:maybe");
            Check (badFlag.Count == 1 && badFlag[0].Path == "maybe",
                   "разбор НЕ валидирует флаг: исполнитель печатает свой диагноз (тот же порядок, что у `delmatch:`)");

            // ---- разбор touch: ----
            List<NbtEditScript.EditAction> touch = NbtEditScript.Parse ("touch:/level.dat/Data/Difficulty");
            EqI (touch.Count, 1, "touch:<путь> разбирается в одну операцию");
            EqS (touch[0].Kind, "touch", "Kind = touch");
            EqS (touch[0].Path, "/level.dat/Data/Difficulty", "Path = узловой путь (ищется общим FindByPath)");

            // ---- цепочка целиком (порядок и число операций) ----
            string spec = "setmodified:on:/level.dat/Data/Difficulty;confirm:openfile;setmodified:off;confirm:openfile;touch:/level.dat/Data/GameType";
            List<NbtEditScript.EditAction> chain = NbtEditScript.Parse (spec);
            EqI (chain.Count, 5, "цепочка из пяти операций разобрана");

            string[] kinds = new string[chain.Count];
            for (int i = 0; i < chain.Count; i++)
                kinds[i] = chain[i].Kind;

            EqS (string.Join (",", kinds), "setmodified,confirm,setmodified,confirm,touch",
                 "порядок видов в цепочке сохранён (разбор спеки не переставляет операции)");
            EqS (chain[0].Value, "/level.dat/Data/Difficulty", "первая операция несёт путь узла");
            EqS (chain[1].Path, "openfile", "второе подтверждение — openfile");
            Check (NbtEditScript.IsKnownKind (chain[4].Kind), "последний вид проходит whitelist");

            Console.WriteLine ();
        }

        // ============================================================
        //  10. Смоук-последовательности (позитив allow и негатив nbte-confirm=deny)
        // ============================================================

        private static void ScenarioSequenceChecks ()
        {
            Console.WriteLine ("--- 10. сценарии смоука: разбор — настоящий, печать — настоящим печатателем (allow и deny) ---");

            string doc = "/sdcard/Download/NBTExplorerTest/level.dat";

            // ---- позитив: грязный документ → `confirm:<action>` с авто-ответом allow ----
            string specPos = "edit:/level.dat/Data/Difficulty:7;confirm:openfile;touch:/level.dat/Data/GameType;confirm:refresh";
            List<NbtEditScript.EditAction> pos = NbtEditScript.Parse (specPos);
            EqI (pos.Count, 4, "позитивный сценарий: четыре операции");

            Log.Clear ();

            // ровно та последовательность строк, что выдаст приложение (см. таблицу вставок в отчёте)
            NbtProbeLog.Edit (SynthTag ("/level.dat/Data/Difficulty", TagType.TAG_BYTE), "TAG_BYTE", "ok", null, "Difficulty:_7");
            NbtProbeLog.Confirm (doc, NbtConfirmLogic.ActionOpenFile, true, true);
            NbtProbeLog.Edit (SynthTag ("/level.dat/Data/GameType", TagType.TAG_INT), "TAG_INT", "ok", null, "GameType:_0");
            NbtProbeLog.Confirm (doc, NbtConfirmLogic.ActionRefresh, true, true);

            List<string> posLines = Log.Snapshot ();
            EqI (posLines.Count, 4, "позитивный сценарий: РОВНО четыре строки лога (по одной на операцию)");

            int confirmLines = 0;
            foreach (string line in posLines)
                if (NbtProbeLog.ConfirmRx.IsMatch (line))
                    confirmLines++;

            EqI (confirmLines, 2, "из них ровно ДВЕ строки подтверждения (по одной на confirm:)");
            EqS (posLines[1], "NBTE-CONFIRM " + doc + " action=openfile modified=true result=ok",
                 "позитив, строка 2: openfile + allow → result=ok");
            EqS (posLines[3], "NBTE-CONFIRM " + doc + " action=refresh modified=true result=ok",
                 "позитив, строка 4: refresh + allow → result=ok");

            // ---- негатив: тот же скрипт, но extra `nbte-confirm=deny` ----
            Log.Clear ();

            NbtProbeLog.Edit (SynthTag ("/level.dat/Data/Difficulty", TagType.TAG_BYTE), "TAG_BYTE", "ok", null, "Difficulty:_7");
            NbtProbeLog.Confirm (doc, NbtConfirmLogic.ActionOpenFile, true, false);
            NbtProbeLog.Edit (SynthTag ("/level.dat/Data/GameType", TagType.TAG_INT), "TAG_INT", "ok", null, "GameType:_0");
            NbtProbeLog.Confirm (doc, NbtConfirmLogic.ActionRefresh, true, false);

            List<string> negLines = Log.Snapshot ();
            EqI (negLines.Count, 4, "негативный сценарий (deny): то же число строк");
            EqS (negLines[1], "NBTE-CONFIRM " + doc + " action=openfile modified=true result=cancel",
                 "негатив, строка 2: nbte-confirm=deny → result=cancel (состояние приложения при этом НЕ меняется)");
            EqS (negLines[3], "NBTE-CONFIRM " + doc + " action=refresh modified=true result=cancel",
                 "негатив, строка 4: отказ подтверждён и для refresh");
            EqS (Group (negLines[3], "4"), "cancel", "regэксп читает отказ из поля result=");

            // ---- чистый документ: подтверждений нет вовсе → строк подтверждения нет ----
            Log.Clear ();
            NbtProbeLog.Saved (doc, "ok", null, false, true);
            EqI (Log.Count, 1, "прогон сохранил ровно одну строку сохранения");
            EqB (NbtConfirmLogic.ShouldConfirm (false, NbtConfirmLogic.ActionClose), false,
                 "после save: документ чистый → ShouldConfirm false");
            EqI (Log.Count, 1, "чистый документ не добавил НИ ОДНОЙ строки лога (подтверждения не было)");

            // ---- отказ на неизвестном токене: NBTE-FAIL, а НЕ строка подтверждения ----
            Log.Clear ();
            NbtProbeLog.Failure ("nbte-act confirm", NbtConfirmLogic.UnknownActionError ("frobnicate"));
            List<string> failLines = Log.Snapshot ();
            EqI (failLines.Count, 1, "неизвестный токен печатает РОВНО одну служебную строку");
            EqS (failLines[0], "NBTE-FAIL nbte-act confirm error=unknown confirm action: frobnicate",
                 "диагноз неизвестного токена зафиксирован дословно");
            EqI (CountOccurrences (failLines[0], "NBTE-CONFIRM"), 0,
                 "в отказе нет строки подтверждения: регэксп формата не может её и требовать");
            Check (failLines[0].Contains (" "), "NBTE-FAIL НЕ санитизирует значения (тот же контракт, что §6: пробелы остаются)");

            Console.WriteLine ();
        }

        // Синтетический узел только для того, чтобы строки соседних форматов (NBTE-EDIT) печатались
        // настоящим печатателем: сам формат EDIT проверяет s8probe, здесь важен ПОРЯДОК и ЧИСЛО строк.
        private static DataNode SynthTag (string nodePath, TagType type)
        {
            TagNode tag = (type == TagType.TAG_BYTE)
                ? new TagNodeByte (7)
                : (TagNode) new TagNodeInt (0);

            TagDataNode node = TagDataNode.CreateFromTag (tag);

            return node;
        }

        // ============================================================
        //  11. Дисциплина исходников: литерал формата, чистота слоя, точки вставки
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 11. дисциплина исходников: литерал формата, чистота NbtConfirmLogic, точки вставки в MainActivity ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string confirmPath = Path.Combine (dir, "NbtConfirmLogic.cs");
            string logPath = Path.Combine (dir, "NbtProbeLog.cs");
            string mainPath = Path.Combine (dir, "MainActivity.cs");
            string hostPath = Path.Combine (dir, "AndroidFormHost.cs");
            string scriptPath = Path.Combine (dir, "NbtEditScript.cs");
            string stringsPath = Path.Combine (dir, "Resources", "values", "strings.xml");
            string csprojPath = Path.Combine (dir, "NBTExplorer.Android.csproj");
            string probeCsproj = RepoPath ("scripts", "verify", "s11probe", "s11probe.csproj");

            string[] need = new string[] { confirmPath, logPath, mainPath, hostPath, scriptPath, stringsPath, csprojPath, probeCsproj };
            foreach (string path in need)
                Check (File.Exists (path), "файл найден для текстового контроля: " + Path.GetFileName (path));

            bool missing = false;
            foreach (string path in need)
                if (!File.Exists (path))
                    missing = true;

            if (missing) {
                Console.WriteLine ();
                return;
            }

            string confirmText = File.ReadAllText (confirmPath);
            string logText = File.ReadAllText (logPath);
            string mainText = File.ReadAllText (mainPath);
            string hostText = File.ReadAllText (hostPath);
            string scriptText = File.ReadAllText (scriptPath);
            string stringsText = File.ReadAllText (stringsPath);

            // ---- (1) литерал новой строки формата живёт ТОЛЬКО в NbtProbeLog.cs ----
            EqI (CountOccurrences (logText, "NBTE-CONFIRM"), 6,
                 "в NbtProbeLog.cs литерал формата встречается шесть раз: шапка форматов (1) + блок S11a: строка "
                 + "формата и пример разбора (2) + печатающий код (1) + константа ConfirmPattern (1) + комментарий S14 (1: "
                 + "отсылка к тому же полю <docPath> в блоке формата NBTE-STATE — строка S11a не задета)");
            string logCode = StripComments (logText);
            EqI (CountOccurrences (logCode, "NBTE-CONFIRM"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал встречается дважды: строка печатателя и константа ConfirmPattern (и больше нигде)");
            EqI (CountOccurrences (logCode, "NBTE-CONFIRM \" +"), 1,
                 "литерал формата в печатающем коде — РОВНО ОДИН раз (иначе строка дублировалась бы)");

            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            Check (projectCs.Length >= 12, "в каталоге проекта не меньше 12 исходников (добавлен NbtConfirmLogic.cs), факт=" + Num (projectCs.Length));

            int scanned = 0;
            bool confirmFileSeen = false;
            foreach (string path in projectCs) {
                string name = Path.GetFileName (path);

                if (name == "NbtProbeLog.cs")
                    continue;

                if (name == "NbtConfirmLogic.cs")
                    confirmFileSeen = true;

                scanned++;
                string text = File.ReadAllText (path);
                Check (!text.Contains ("NBTE-CONFIRM"),
                       "литерал новой logcat-строки НЕ встречается в " + name + " (ни в коде, ни в комментариях)");
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            Check (confirmFileSeen, "NbtConfirmLogic.cs лежит в каталоге проекта (попадает в APK тем же glob'ом SDK)");

            // ---- (2) чистота нового слоя (проверки идут по КОДУ: в комментариях эти имена
            //      поименованы как запрет — тот же приём, что секция 18 s10probe) ----
            string confirmCode = StripComments (confirmText).Replace ("NBTExplorer.Android", "");
            Check (!confirmCode.Contains ("Android."), "в КОДЕ NbtConfirmLogic.cs нет обращений к привязке `Android.` (после снятия namespace проекта)");
            Check (!confirmCode.Contains ("using Android"), "в NbtConfirmLogic.cs нет using Android…");
            Check (!confirmCode.Contains ("Java."), "в NbtConfirmLogic.cs нет `Java.`");
            Check (!confirmCode.Contains ("Mono.Android"), "в NbtConfirmLogic.cs нет Mono.Android");
            Check (!confirmCode.Contains ("System.Drawing"), "в NbtConfirmLogic.cs нет System.Drawing");
            Check (!confirmCode.Contains ("System.Windows"), "в NbtConfirmLogic.cs нет System.Windows");
            Check (!confirmCode.Contains ("System.IO"), "в NbtConfirmLogic.cs нет System.IO (слой не трогает ФС)");
            Check (!confirmCode.Contains ("NBTE-"), "в КОДЕ NbtConfirmLogic.cs нет литералов logcat-форматов (печать — обязанность вызывающей стороны)");
            Check (!confirmCode.Contains ("NbtProbeLog"), "в NbtConfirmLogic.cs нет обращений к печатателю");
            Check (!confirmCode.Contains ("Console.Write"), "NbtConfirmLogic ничего не печатает в консоль");
            Check (!confirmCode.Contains ("Task.Run"), "слой не трогает потоки: решение — чистая функция");
            Check (!confirmCode.Contains ("NBTExplorer.Model") && !confirmCode.Contains ("DataNode"),
                   "слой НЕ читает модель: признак грязности приходит ПАРАМЕТРОМ bool (снимает вызывающая сторона)");
            EqI (CountNamespaceDecls (confirmText), 1, "у слоя ровно одно объявление namespace (как у других файлов проекта)");
            Check (confirmText.Contains ("internal static class NbtConfirmLogic"), "NbtConfirmLogic — internal static класс (согласовано с остальными слоями)");

            EqI (CountOccurrences (confirmCode, "You currently have unsaved changes.  "), 1,
                 "канонический префикс объявлен в коде РОВНО ОДИН раз (полные сообщения собираются конкатенацией констант)");
            EqI (CountOccurrences (confirmCode, "UnsavedTitle = \"Unsaved Changes\""), 1, "заголовок объявлен один раз");
            EqI (CountOccurrences (confirmCode, "Open new file anyway?"), 1, "сообщение openfile объявлено один раз");
            EqI (CountOccurrences (confirmCode, "Open new folder anyway?"), 1, "сообщение opendir объявлено один раз");
            EqI (CountOccurrences (confirmCode, "Open Minecraft save folder anyway?"), 1, "сообщение savefolder объявлено один раз");
            EqI (CountOccurrences (confirmCode, "Refresh data anyway?"), 1, "сообщение refresh объявлено один раз");
            EqI (CountOccurrences (confirmCode, "Close anyway?"), 1, "сообщение close объявлено один раз");

            // чистота слоя доказана и компиляцией: сам факт, что net8.0-зонд собрал ЭТОТ исходник,
            // означает отсутствие Mono.Android; добавим рефлексионное подтверждение
            Type confirmType = typeof (NbtConfirmLogic);
            Check (confirmType.Assembly == Assembly.GetExecutingAssembly (),
                   "тип NbtConfirmLogic пришёл из сборки зонда (net8.0), а не из android-артефакта");

            string[] confirmMembers = new string[] {
                "ActionOpenFile", "ActionOpenDir", "ActionSaveFolder", "ActionRefresh", "ActionClose",
                "ConfirmActions", "UnsavedTitle", "UnsavedPrefix", "MessageOpenFile", "MessageOpenDir",
                "MessageSaveFolder", "MessageRefresh", "MessageClose", "ConfirmOpenFileMessage",
                "ConfirmOpenDirMessage", "ConfirmSaveFolderMessage", "ConfirmRefreshMessage",
                "ConfirmCloseMessage", "RequiresConfirm", "ConfirmMessage", "ActionMessage",
                "ShouldConfirm", "NormalizeAction", "IsConfirmAction", "UnknownActionError",
                "CancelledNote", "ConfirmedNote",
            };
            foreach (string name in confirmMembers)
                Check (HasMember (confirmType, name), "NbtConfirmLogic." + name + " существует (состав ТЗ S11a покрыт полностью)");

            // ---- (3) MainActivity: точки вставки и ЕДИНАЯ точка печати ----
            string mainCode = StripComments (mainText);

            int printer = CountOccurrences (mainCode, "NbtProbeLog.Confirm (");
            EqI (printer, 1,
                 "в MainActivity.cs литеральный вызов печатателя ОДИН: `ConfirmLoseCore` — единственная точка печати, "
                 + "поэтому «ровно одна строка на подтверждение» обеспечивается структурой кода (иначе одна точка "
                 + "вставки печатала бы по две строки)");

            int thenProceed = CountOccurrences (mainCode, "ConfirmThenProceed (");
            EqI (thenProceed, 7,
                 "ConfirmThenProceed: одно определение + шесть точек вставки (кнопка Files, Up, тап по каталогу, "
                 + "три ветки OnBackPressed: дерево→браузер, браузер→каталог, выход)");

            int loseCore = CountOccurrences (mainCode, "ConfirmLoseCore (");
            EqI (loseCore, 4,
                 "ConfirmLoseCore: одно определение + три источника (Call из ConfirmThenProceed, из OpenDocument, из ConfirmAskCore)");

            int sites = (thenProceed - 1) + (loseCore - 1 - 1);
            EqI (sites, 8, "точек вставки подтверждения — восемь: шесть ConfirmThenProceed + OpenDocument + ConfirmAskCore");
            Check (sites >= 8, "точек вставки (8) не меньше требуемых восьмью: Files, Up, тап по каталогу, "
                               + "три ветки OnBackPressed, перезагрузка открытого файла (OpenDocument), скриптовый confirm:");

            // каждая точка вставки вызывает ОБЩИЙ вход подсистемы → «вызовов подтверждения ≥ точек вставки»
            int entries = CountOccurrences (mainCode, "NbtConfirmLogic.ShouldConfirm (");
            EqI (entries, 3,
                 "гейтингов ShouldConfirm в MainActivity три: ConfirmThenProceed, OpenDocument, ConfirmAskCore — "
                 + "каждый из них ведёт к одному и тому же печатателю, то есть каждая из восьми точек вставки "
                 + "обязательно пройдёт через него");
            Check (entries + (thenProceed - 1) >= sites,
                   "итог: вызовов подсистемы подтверждения (" + Num (entries + (thenProceed - 1))
                   + ") не меньше числа точек вставки (" + Num (sites) + "); литеральных вызовов печатателя при этом РОВНО "
                   + Num (printer) + " — это и есть гарантия «ровно одной строки на подтверждение»");

            // ядра скриптового входа фазы S11a
            EqI (CountOccurrences (mainCode, "ConfirmAskCore ("), 2, "ConfirmAskCore: определение + один вызов из диспетчера `nbte-act`");
            EqI (CountOccurrences (mainCode, "SetModifiedCore ("), 2, "SetModifiedCore: определение + один вызов из диспетчера `nbte-act`");
            EqI (CountOccurrences (mainCode, "TouchNodeCore ("), 3, "TouchNodeCore: определение + два вызова (case `touch:` и `setmodified:on:`)");
            EqI (CountOccurrences (mainCode, "IsConfirmKind ("), 2, "IsConfirmKind: определение + один вызов в диспетчере (до узлового поиска)");

            // конкретные точки: токены в коде MainActivity
            EqI (CountOccurrences (mainCode, "NbtConfirmLogic.ActionOpenFile"), 3,
                 "токен openfile — в трёх местах: кнопка Files, ветка OnBackPressed дерево→браузер и резерв OpenDocument (открытие ДРУГОГО файла)");
            EqI (CountOccurrences (mainCode, "NbtConfirmLogic.ActionOpenDir"), 3,
                 "токен opendir — в трёх точках: Up, тап по каталогу, ветка OnBackPressed браузер→родительский каталог");
            EqI (CountOccurrences (mainCode, "NbtConfirmLogic.ActionClose"), 1,
                 "токен close — одна точка: выход из приложения (ветка OnBackPressed без родительского каталога)");
            EqI (CountOccurrences (mainCode, "NbtConfirmLogic.ActionRefresh"), 1,
                 "токен refresh — одна точка: повторное открытие ТОГО ЖЕ файла (OpenDocument)");
            EqI (CountOccurrences (mainCode, "FinishExit ("), 2, "выход activity: одно определение FinishExit и один вызов из ветки close");
            EqI (CountOccurrences (mainCode, "ApplyActionState (declined)"), 1,
                 "при отказе активность кнопок возвращается снимком ActionState (панели остаются как были)");
            EqI (CountOccurrences (mainCode, "SetConfirmReply ("), 1, "extra `nbte-confirm` читается в OnCreate ОДИН раз");
            Check (mainCode.Contains ("public const string ConfirmExtra = \"nbte-confirm\";"), "имя extra зафиксировано константой");
            Check (mainCode.Contains ("ConfirmDeny"), "токен отказа — константа, а не литерал в условии");
            Check (mainCode.Contains ("ConfirmThenProceed (\"confirm exit\", NbtConfirmLogic.ActionClose, delegate { FinishExit (); });"),
                   "ветка выхода подтверждается токеном close и закрывает activity только после OK");
            Check (mainCode.Contains ("_treeButton.Click += delegate { ShowDocumentTree (); };"),
                   "кнопка Tree подтверждения НЕ имеет: она не роняет и не перезагружает документ");
            Check (mainCode.Contains ("SaveDocumentCore"), "путь сохранения не тронут (Save не подтверждается)");

            // снятие _busy на обеих ветках — залипания нет
            int endBusy = CountOccurrences (mainCode, "EndBusy ()");
            Check (endBusy >= 5, "EndBusy () вызывается во всех рабочих продолжениях (факт=" + Num (endBusy) + "), `_busy` не залипает");
            Check (mainCode.Contains ("catch (Exception e)") && mainCode.Contains ("\"confirm: \""),
                   "тело подтверждения обёрнуто в try/catch: исключение рабочего потока не оставит _busy взведённым");

            // ---- (4) AndroidFormHost: окно + авто-ответ, но БЕЗ печати ----
            string hostCode = StripComments (hostText);
            Check (hostCode.Contains ("public bool ConfirmUnsavedChanges (string action)"), "хост форм получил метод подтверждения");
            Check (hostCode.Contains ("NbtConfirmLogic.ConfirmMessage (action)"), "текст сообщения берётся из чистого слоя");
            Check (hostCode.Contains ("g.Title = NbtConfirmLogic.UnsavedTitle"), "заголовок окна — канонический `Unsaved Changes`");
            Check (hostCode.Contains ("Gate g = new Gate ()"), "окно построено на том же гейте");
            Check (hostCode.Contains ("RunDialog (g, delegate"), "показ идёт через общий блокирующий каркас RunDialog");
            Check (hostCode.Contains ("builder.SetPositiveButton (ButtonOk, delegate { Accept (g, null, null); })"),
                   "кнопка OK — та же константа `ButtonOk` (OK/Cancel фреймворковые)");
            Check (hostCode.Contains ("builder.SetNegativeButton (ButtonCancel, delegate { Cancel (g); })"),
                   "кнопка Cancel — та же константа `ButtonCancel`");
            Check (hostCode.Contains ("new CancelWatcher (g)") && hostCode.Contains ("new DismissWatcher (g)"),
                   "слушатели cancel/dismiss те же: «назад», тап вне окна и `Abandon ()` = отказ");
            Check (hostCode.Contains ("if (_auto != null)"), "авто-режим (`nbte-act`) имеет отдельную ветку ответа");
            Check (hostCode.Contains ("_confirmAllow ? \"ok\" : \"cancel\""), "авто-ответ: allow→ok, deny→cancel (LastOutcome)");
            Check (hostCode.Contains ("public void SetConfirmReply (bool allow)"), "ответ авто-режима хранится в хосте форм");
            Check (hostCode.Contains ("_confirmAllow = true;"), "по умолчанию авто-ответ — «подтверждаем» (прежние сценарии не ломаются)");
            EqI (CountOccurrences (hostCode, "NbtProbeLog.Confirm ("), 0,
                 "хост форм НЕ печатает строку подтверждения (печать — одна точка в MainActivity)");

            int askStart = hostCode.IndexOf ("public bool ConfirmUnsavedChanges", StringComparison.Ordinal);
            int askEnd = hostCode.IndexOf ("private EditText NewEdit", StringComparison.Ordinal);
            Check (askStart >= 0 && askEnd > askStart, "секция подтверждения в AndroidFormHost.cs найдена (для контроля содержимого окна)");
            string askSection = (askStart >= 0 && askEnd > askStart) ? hostCode.Substring (askStart, askEnd - askStart) : "";
            Check (!askSection.Contains ("SetItems"), "в окне подтверждения НЕТ SetItems (§6: SetMessage + SetItems даёт пустой список)");
            Check (!askSection.Contains ("SetView"), "в окне подтверждения НЕТ SetView (только заголовок, текст и две кнопки)");
            Check (askSection.Contains ("builder.SetTitle (g.Title)") && askSection.Contains ("builder.SetMessage (g.Message)"),
                   "заголовок и текст окна задаются SetTitle/SetMessage (как в десктопном MessageBox.Show)");
            Check (!askSection.Contains ("ShowNotice"), "подтверждение не вызывает ShowNotice (у него собственный гейт)");
            Check (!askSection.Contains ("Task.Run"), "метод не порождает поток: вызывающая сторона обязана быть в рабочем потоке");
            Check (askSection.Contains ("return outcome == 1"), "исход окна: принят только OK (-1 = окно не показалось → отказ)");

            // ---- (5) скриптовый слой: новые виды и предзаполнение ----
            string scriptCode = StripComments (scriptText);
            Check (scriptCode.Contains ("\"confirm\", \"setmodified\", \"touch\""), "три новых вида объявлены в ConfirmKinds");
            Check (scriptCode.Contains ("public static readonly string[] AllKinds"), "есть полный whitelist AllKinds");
            Check (scriptCode.Contains ("foreach (string known in AllKinds)"), "IsKnownKind проверяет ПОЛНЫЙ список");
            Check (scriptCode.Contains ("case \"confirm\":") && scriptCode.Contains ("case \"setmodified\":") && scriptCode.Contains ("case \"touch\":"),
                   "Parse знает все три новых вида");
            Check (scriptCode.Contains ("public static string EditValueText (DataNode node)"), "предзаполнение `EditValueText` объявлено в чистом слое");
            Check (!scriptCode.Contains ("NumberStyles"), "скриптовый слой не дублирует разбор скалярных значений (он в NbtEditLogic)");
            Check (scriptCode.Contains ("CultureInfo.InvariantCulture"), "вещественные значения форматируются инвариантной культурой");
            EqI (CountOccurrences (scriptCode, "NbtProbeLog"), 0, "скриптовый слой ничего не печатает (печать — MainActivity)");

            // ---- (6) ресурсы: самой фазе S11a новых подписей НЕ потребовалось (кнопки фреймворковые);
            //      70 = 61 прежняя + 2 кнопки перемещения S12a-2 + 1 кнопка `Clear list` S12b-2 +
            //      1 кнопка `Menu` S13 + 1 кнопка `Undo` S15 + 1 кнопка `JSON` S16 + 2 переключателя
            //      вида hex-диалога S18 (`hex_textview`/`hex_hexview`) + 1 кнопка `Refresh` S20 ----
            EqI (CountOccurrences (stringsText, "<string"), 70,
                 "в strings.xml 70 записей: S11a новых подписей не добавляла, рост — законные кнопки S12a-2, S12b-2, S13, S15, S16 (`JSON`), переключатели вида hex-диалога S18 и кнопка `Refresh` S20")
            ;
            Check (!stringsText.Contains ("Unsaved"), "в strings.xml нет строк заголовка/сообщения подтверждения (канон живёт в NbtConfirmLogic)");
            EqI (CountOccurrences (hostCode, "Resource.String.act_"), 0,
                 "хост форм не использует подписи панели действий для диалога подтверждения — кнопки рядовые фреймворковые");

            Console.WriteLine ();
        }

        private static int CountNamespaceDecls (string text)
        {
            int n = 0;
            foreach (string line in text.Split ('\n')) {
                if (line.TrimStart ().StartsWith ("namespace ", StringComparison.Ordinal))
                    n++;
            }

            return n;
        }

        // ============================================================
        //  12. csproj, артефакты модели (NBTModel не тронута) и ссылки зонда
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 12. csproj без пакетов, зонд без PackageReference, эталонные sha256 NBTModel.dll (модель не тронута) ---");

            string androidCsproj = ReadRepoFile ("NBTExplorer.Android", "NBTExplorer.Android.csproj");
            string probeCsproj = ReadRepoFile ("scripts", "verify", "s11probe", "s11probe.csproj");

            Check (androidCsproj != null, "NBTExplorer.Android.csproj прочитан");
            Check (probeCsproj != null, "s11probe.csproj прочитан");

            if (androidCsproj != null) {
                Check (!androidCsproj.Contains ("<PackageReference"), "в NBTExplorer.Android.csproj нет PackageReference");
                Check (!androidCsproj.Contains ("<Compile Include"), "в android-csproj нет ручных Compile Include (новый файл подхватывается glob'ом)");
                Check (!androidCsproj.Contains ("NbtConfirmLogic"), "новый слой подключается glob'ом — правка csproj не потребовалась");
                Check (androidCsproj.Contains ("<ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                       "единственная ссылка android-проекта — ProjectReference на NBTModel");
            }

            if (probeCsproj != null) {
                Check (!probeCsproj.Contains ("<PackageReference"), "в s11probe.csproj нет PackageReference (только фреймворковые сборки)");
                Check (probeCsproj.Contains ("<TargetFramework>net8.0</TargetFramework>"),
                       "s11probe — чистый net8.0 (сам факт компиляции production-файлов доказывает чистоту слоя S11a)");
                Check (probeCsproj.Contains ("NbtConfirmLogic.cs"), "s11probe подключает NbtConfirmLogic.cs");
                Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s11probe подключает NbtProbeLog.cs");
                Check (probeCsproj.Contains ("NbtEditScript.cs"), "s11probe подключает NbtEditScript.cs (разбор `nbte-act`)");
                Check (probeCsproj.Contains ("NbtEditLogic.cs"), "s11probe подключает NbtEditLogic.cs (настоящий разбор скалярных значений)");
                Check (probeCsproj.Contains ("s8probe\\LogStub.cs"), "s11probe линкует заглушку Android.Util.Log из s8probe");
                EqI (CountOccurrences (probeCsproj, "<Compile Include="), 5, "у s11probe ровно пять подключённых чужих исходников");
                EqI (CountOccurrences (probeCsproj, "<ProjectReference"), 1, "у s11probe ровно одна ProjectReference (NBTModel)");
            }

            Assembly self = Assembly.GetExecutingAssembly ();
            bool refsPlatform = false;
            foreach (AssemblyName an in self.GetReferencedAssemblies ()) {
                if (an.Name == "Mono.Android" || an.Name == "Java.Interop" || an.Name == "System.Drawing")
                    refsPlatform = true;
            }
            Check (!refsPlatform, "сборка зонда НЕ ссылается на Mono.Android/Java.Interop/System.Drawing");

            // NBTModel: эталонные хеши = модель не правилась (главное условие фазы)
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
        //  13. Фикстуры ПОСЛЕ прогона: исходные файлы не изменены
        // ============================================================

        private static void FixtureIntegrityChecks (string levelShaBefore, string regionShaBefore,
                                                   long levelSizeBefore, long regionSizeBefore)
        {
            Console.WriteLine ("--- 13. фикстуры после прогона: исходные файлы побайтово не изменились ---");

            string level = Fixture (LevelRel);
            string region = Fixture (RegionRel);

            EqS (Sha256 (level), levelShaBefore, "исходный level.dat: sha256 ДО == ПОСЛЕ (все мутации шли только в копиях .tmp\\s11work)");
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
            _workDir = Path.Combine (_repoRoot, ".tmp", "s11work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s11probe: подтверждение действий при несохранённых изменениях (чистый слой NbtConfirmLogic + печататель NbtProbeLog)");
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

            try {
                DesktopCanonChecks ();
                ActionTableChecks ();
                ShouldConfirmChecks ();
                LogFormatChecks ();
                StrictFormatChecks ();
                SanitizeChecks ();
                ModelDirtyChecks ();
                TouchMechanismChecks ();
                ScriptParseChecks ();
                ScenarioSequenceChecks ();
                SourceDisciplineChecks ();
                BuildArtifactChecks ();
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
