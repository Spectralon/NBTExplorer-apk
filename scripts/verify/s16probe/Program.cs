using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer.Android;
using NBTExplorer.Model;
using Substrate.Nbt;

namespace S16Probe
{
    // Headless-проверка фазы S16 (JSON-экспорт документа из UI + пункт меню «Select children»):
    // ЧИСТЫЙ слой `NBTExplorer.Android\NbtJsonLogic.cs` (зеркало канона `NBTUtil --json`),
    // формат `NBTE-JSON` (печататель `NbtProbeLog.Json` + `JsonRx`), расширение меню
    // `NbtTreeMenuLogic.MenuItem.SelectChildren` (алфавит `MenuRx` + `selectchildren`) и
    // ДИСЦИПЛИНА проводки в `MainActivity.cs` / `strings.xml`.
    //
    // КАНОН ИЗМЕРЕН в фазе S16 (журнал .tmp\s12b-status.txt, шаг 0): writer `NBTUtil --json` —
    // `NBTUtil\Ops\JsonOperation.cs` → `Substrate.Nbt.JSONSerializer.Serialize`; замер на копии
    // фикстуры level.dat и на синтетическом файле со ВСЕМИ типами тегов. Ключевые факты:
    //   • TAG_ByteArray/TAG_IntArray — ЧИСЛОВЫЕ массивы (НЕ base64: ветка Convert.ToBase64String
    //     в JSONSerializer.SerializeScaler — МЁРТВЫЙ код, недостижима из Serialize);
    //   • TAG_ShortArray/TAG_LongArray — у NBTUtil ПУСТО (в SerializeScaler нет кейсов) →
    //     НЕВАЛИДНЫЙ JSON; девиация S16: NbtJsonLogic печатает числовые массивы (валидность);
    //   • числа float/double — InvariantCulture .NET 8 (кратчайшая обратимая форма); замер:
    //     Utf8JsonWriter.WriteNumberValue == ToString(InvariantCulture) побайтово (20 значений,
    //     включая 0.1f, -3.5f, (double)0.1f = 0.10000000149011612, extremes, 0.0 → `0`);
    //   • форматирование текста — STJ (Indented, два пробела); канон — НА УРОВНЕ РАЗБОРА:
    //     зонд парсит System.Text.Json и сверяет значения (методология спеки S16), а вывод
    //     NBTUtil для level.dat встроен литералом и сверяется ГЛУБОКИМ сравнением (секция 2).
    //
    // Пункт меню «Select children» — Android-дополнение (десктопного аналога нет): включается
    // у узла С детьми (`HasUnexpandedChildren || Nodes.Count > 0`), идёт ПОСЛЕ move-пунктов;
    // исполнение — `MainActivity.SelectChildrenCore` (на каждого ребёнка тот же core, что у
    // скриптового `selectadd:`, затем одна пересборка `NBTE-TREE`); скриптового вида `nbte-act`
    // НЕ вводился (whitelist `NbtEditScript.AllKinds` = 30 — секция 5).
    //
    // УТОЧНЕНИЕ СПЕКИ (замер модели): пример спеки «свёрнутый Pos → [Expand, MoveUp, MoveDown,
    // SelectChildren]» С МОДЕЛЬЮ РАСХОДИТСЯ — Pos (TAG_List под Player-compound) НЕ reorderable
    // (замер s13probe: `!CanReoderNode`, `TagDataNode.cs:63` — reorderable только дети TAG_List);
    // его состав после S16 = [expand, selectchildren]. Правило включения спеки исполнено точно;
    // reorderable-контейнер с детьми (ребёнок Sections) = [expand, moveup, movedown,
    // selectchildren] — секция 3.
    //
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>` + заголовки секций `--- N. … ---`, итог
    // `Проверок: <N>, провалено: <M>` и `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s16work\run-*\…, sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона (секция 8).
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

        // ---- эталоны исходников ПОСЛЕ правок фазы S17 (значения ИЗМЕРЕНЫ на этой сборке;
        //      любое незаметное добавление в эти файлы сломает сверку). `MainActivity.cs`,
        //      `NbtProbeLog.cs`, `NbtTreeMenuLogic.cs` правились фазой S17 (пункт «Select all»
        //      + collector + алфавит `items=`); S20: `MainActivity.cs` (ряд браузера) +
        //      `strings.xml` +1 запись `act_refresh`; `NbtJsonLogic.cs` — чистый слой фазы S16 (не менялся) ----
        private const int MainActivityLines = 7238;
        private const long MainActivityBytes = 459346L;
        private const int ProbeLogLines = 1030;
        private const long ProbeLogBytes = 92559L;
        private const int MenuLines = 275;
        private const long MenuBytes = 18827L;
        private const int JsonLogicLines = 299;
        private const long JsonLogicBytes = 17106L;
        private const int StringsLines = 186;
        private const long StringsBytes = 14602L;
        private const int StringsRecords = 70;

        // NbtEditScript.cs — ЗАМОРОЖЕН (вид `selectchildren` НЕ вводился — меню только интерактив):
        // эталон s15probe.
        private const int ScriptLines = 756;
        private const long ScriptBytes = 47833L;

        // ---- эталоны ПРОВОДКИ в MainActivity.cs (вхождения В КОДЕ, комментарии сняты; числа
        //      ИЗМЕРЕНЫ после правок фазы S16) ----
        private const int MainActJson = 1;              // MakeAction (Resource.String.act_json, …)
        private const int MainDoJson = 2;               // определение + обработчик кнопки
        private const int MainJsonExportCore = 2;       // определение + вызов из DoJson
        private const int MainCanJson = 3;              // поле ActionState + гейт + ApplyActionState
        private const int MainJsonAction = 4;           // объявление + MakeAction + Apply + SetEnabled
        private const int MainJsonLogicRefs = 4;        // NoneError + IoError + ExportPathOf + SerializeDocument
        private const int MainSelectChildrenCore = 2;   // определение + вызов из диалога меню
        private const int MainSelectChildrenCase = 1;   // case MenuItem.SelectChildren
        private const int MainSelectAddKind = 4;        // было 3 (S16) + вызов в SelectAllCore
        private const int MainSelectCoreCalls = 4;      // было 3 (S16) + вызов в SelectAllCore
        private const int MainLayerRefs = 18;           // было 17 (S16) + case SelectAll
        private const int MainWriteAllBytes = 1;        // File.WriteAllBytes в JsonExportCore
        private const int MainExportPathOf = 1;         // NbtJsonLogic.ExportPathOf
        private const int MainSerializeDocument = 1;    // NbtJsonLogic.SerializeDocument
        private const int MainJsonLiteral = 0;          // литерал формата NBTE-JSON в MainActivity запрещён

        // число .cs в каталоге Android-проекта (добавлен NbtJsonLogic.cs фазы S16)
        private const int ProjectCsFiles = 20;

        // ---- КАНОН NBTUtil --json для копии level.dat (ИЗМЕРЕН в фазе S16:
        //      `NBTUtil.exe --path=<копия level.dat> --json=<выход>`; встроен дословно —
        //      эталон глубокого сравнения секции 2; табы и переводы строк — как в выводе) ----
        private const string LevelJsonCanon = @"
{
	""Data"": 
	{
		""RandomSeed"": 1098017291218814637,
		""generatorName"": ""default"",
		""BorderCenterZ"": 0,
		""Difficulty"": 2,
		""BorderSizeLerpTime"": 0,
		""raining"": 0,
		""Time"": 717,
		""GameType"": 0,
		""MapFeatures"": 1,
		""BorderCenterX"": 0,
		""BorderDamagePerBlock"": 0.2,
		""BorderWarningBlocks"": 5,
		""BorderSizeLerpTarget"": 60000000,
		""DayTime"": 717,
		""initialized"": 1,
		""allowCommands"": 0,
		""SizeOnDisk"": 0,
		""GameRules"": 
		{
			""doTileDrops"": ""true"",
			""doFireTick"": ""true"",
			""reducedDebugInfo"": ""false"",
			""naturalRegeneration"": ""true"",
			""doMobLoot"": ""true"",
			""keepInventory"": ""false"",
			""doEntityDrops"": ""true"",
			""mobGriefing"": ""true"",
			""randomTickSpeed"": ""3"",
			""commandBlockOutput"": ""true"",
			""doMobSpawning"": ""true"",
			""logAdminCommands"": ""true"",
			""sendCommandFeedback"": ""true"",
			""doDaylightCycle"": ""true"",
			""showDeathMessages"": ""true""
		},
		""Player"": 
		{
			""HurtByTimestamp"": 0,
			""SleepTimer"": 0,
			""Attributes"": 
			[

				{
					""Base"": 20,
					""Name"": ""generic.maxHealth""
				},
				{
					""Base"": 0,
					""Name"": ""generic.knockbackResistance""
				},
				{
					""Base"": 0.10000000149011612,
					""Name"": ""generic.movementSpeed""
				},
				{
					""Base"": 1,
					""Name"": ""generic.attackDamage""
				}
			],
			""Invulnerable"": 0,
			""PortalCooldown"": 0,
			""AbsorptionAmount"": 0,
			""abilities"": 
			{
				""invulnerable"": 0,
				""mayfly"": 0,
				""instabuild"": 0,
				""walkSpeed"": 0.1,
				""mayBuild"": 1,
				""flying"": 0,
				""flySpeed"": 0.05
			},
			""FallDistance"": 0,
			""DeathTime"": 0,
			""XpSeed"": 0,
			""HealF"": 20,
			""XpTotal"": 0,
			""playerGameType"": 0,
			""Motion"": 
			[
				0,
				-0.0784000015258789,
				0
			],
			""UUIDLeast"": -7371290505646919123,
			""Health"": 20,
			""foodSaturationLevel"": 5,
			""Air"": 300,
			""OnGround"": 1,
			""Dimension"": 0,
			""Rotation"": 
			[
				22.800001,
				-1.1999956
			],
			""XpLevel"": 0,
			""Score"": 0,
			""UUIDMost"": 2692874041083117928,
			""Sleeping"": 0,
			""Pos"": 
			[
				195.5,
				76,
				253.5
			],
			""Fire"": -20,
			""XpP"": 0,
			""EnderItems"": [ ],
			""foodLevel"": 20,
			""foodExhaustionLevel"": 0,
			""HurtTime"": 0,
			""SelectedItemSlot"": 0,
			""Inventory"": [ ],
			""foodTickTimer"": 0
		},
		""SpawnY"": 64,
		""rainTime"": 90733,
		""thunderTime"": 176078,
		""SpawnZ"": 256,
		""hardcore"": 0,
		""DifficultyLocked"": 0,
		""SpawnX"": 200,
		""clearWeatherTime"": 0,
		""thundering"": 0,
		""generatorVersion"": 1,
		""version"": 19133,
		""BorderSafeZone"": 5,
		""generatorOptions"": """",
		""LastPlayed"": 1428128499967,
		""BorderWarningTime"": 15,
		""LevelName"": ""1.8.3-survival"",
		""BorderSize"": 60000000
	}
}";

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
        // где запрещённое имя поименовано как запрет (тот же приём, что у s10probe…s15probe).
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
        // тот же приём, что у s11bprobe/s12probe/s12bprobe/s13probe.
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
        //  работа с моделью (только штатные операции модели)
        // ============================================================

        // Спуск по сегментам `NodePathName`: у compound-детей это имя, у детей TAG_List — индекс
        // (`TagDataNode.cs:217-229`). Каждый проходимый узел ОБЯЗАН быть раскрыт (ленивое чтение).
        private static DataNode Child (DataNode parent, string pathName)
        {
            if (parent == null)
                return null;

            parent.Expand ();

            foreach (DataNode c in parent.Nodes) {
                if (c.NodePathName == pathName)
                    return c;
            }

            return null;
        }

        private static DataNode Walk (DataNode root, params string[] segs)
        {
            DataNode node = root;

            for (int i = 0; i < segs.Length; i++) {
                node = Child (node, segs[i]);

                if (node == null)
                    return null;
            }

            return node;
        }

        private static DataNode FirstChild (DataNode node)
        {
            if (node == null)
                return null;

            foreach (DataNode c in node.Nodes)
                return c;

            return null;
        }

        // Числовое значение тега модели как double (для сверки с JSON): скаляры всех числовых
        // типов; для нечислового — null.
        private static double? ModelNumber (TagNode tag)
        {
            if (tag == null)
                return null;

            switch (tag.GetTagType ()) {
                case TagType.TAG_BYTE:
                    return tag.ToTagByte ().Data;
                case TagType.TAG_SHORT:
                    return tag.ToTagShort ().Data;
                case TagType.TAG_INT:
                    return tag.ToTagInt ().Data;
                case TagType.TAG_LONG:
                    return tag.ToTagLong ().Data;
                case TagType.TAG_FLOAT:
                    return tag.ToTagFloat ().Data;
                case TagType.TAG_DOUBLE:
                    return tag.ToTagDouble ().Data;
                default:
                    return null;
            }
        }

        // Композиция меню узла в каноне лога: токены через запятую (`items=`), отказ — отдельно.
        private static string MenuTokens (DataNode node, out string refusal)
        {
            List<NbtTreeMenuLogic.MenuItem> items = NbtTreeMenuLogic.BuildMenu (node, out refusal);

            return NbtTreeMenuLogic.MenuItemsText (items);
        }

        // Глубокое равенство двух разобран JSON-деревьев (канон НА УРОВНЕ РАЗБОРА):
        // объекты — совпадение наборов ключей и рекурсия; массивы — порядок и рекурсия;
        // числа — побайтовое сравнение CANON-ТЕКСТА (замер: формат STJ == ToString(InvariantCulture)
        // == формат NBTUtil, поэтому текст идентичен); строки — равность РАЗОБРАННОГО значения
        // (экранирование STJ и канона NBTUtil различается ТЕКСТ, но parse-эквивалентно);
        // true/false/null — равенство kind'ов.
        private static bool JsonDeepEqual (JsonElement a, JsonElement b)
        {
            if (a.ValueKind != b.ValueKind)
                return false;

            switch (a.ValueKind) {
                case JsonValueKind.Object: {
                    int count = 0;

                    foreach (JsonProperty p in a.EnumerateObject ()) {
                        JsonElement bv;

                        if (!b.TryGetProperty (p.Name, out bv) || !JsonDeepEqual (p.Value, bv))
                            return false;

                        count++;
                    }

                    int bCount = 0;

                    foreach (JsonProperty ignored in b.EnumerateObject ())
                        bCount++;

                    return count == bCount;
                }

                case JsonValueKind.Array: {
                    using (IEnumerator<JsonElement> ea = a.EnumerateArray ().GetEnumerator ()) {
                        using (IEnumerator<JsonElement> eb = b.EnumerateArray ().GetEnumerator ()) {
                            while (true) {
                                bool ha = ea.MoveNext ();
                                bool hb = eb.MoveNext ();

                                if (ha != hb)
                                    return false;

                                if (!ha)
                                    return true;

                                if (!JsonDeepEqual (ea.Current, eb.Current))
                                    return false;
                            }
                        }
                    }
                }

                case JsonValueKind.Number:
                    return a.GetRawText () == b.GetRawText ();

                case JsonValueKind.String:
                    return a.GetString () == b.GetString ();

                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                    return true;

                default:
                    return false;
            }
        }

        // Разбор текста ЭТАЛОННЫМ парсером System.Text.Json (методология спеки S16: канон
        // проверяется РАЗБОРОМ, а не текстом; невалидный JSON — исключение, которое ловит вызов).
        private static JsonDocument ParseJson (string text, out string error)
        {
            error = null;

            try {
                return JsonDocument.Parse (text);
            } catch (JsonException e) {
                error = e.Message;
                return null;
            }
        }

        // ============================================================
        //  СЕКЦИЯ 1. таблица канона скалярных типов (ИЗМЕРЕНО и ЗАКРЕПЛЕНО)
        // ============================================================

        private static void ScalarCanonChecks ()
        {
            Console.WriteLine ("--- 1. канон скалярных типов по типам (таблица ИЗМЕРЕНА на фикстуре/синтетике и ЗАКРЕПЛЕНА) ---");

            // ---- целочисленные скаляры: ТОЧНЫЙ текст (канон NBTUtil = InvariantCulture .NET 8) ----
            EqS (NbtJsonLogic.Serialize (new TagNodeByte (254)), "254",
                 "TAG_Byte(254) → `254` (БЕЗЗНАКОВЫЙ 0..255 — замер NBTUtil)");
            EqS (NbtJsonLogic.Serialize (new TagNodeByte (0)), "0", "TAG_Byte(0) → `0`");
            EqS (NbtJsonLogic.Serialize (new TagNodeShort (300)), "300", "TAG_Short(300) → `300`");
            EqS (NbtJsonLogic.Serialize (new TagNodeShort (-4)), "-4", "TAG_Short(-4) → `-4`");
            EqS (NbtJsonLogic.Serialize (new TagNodeInt (70000)), "70000", "TAG_Int(70000) → `70000`");
            EqS (NbtJsonLogic.Serialize (new TagNodeInt (-70000)), "-70000", "TAG_Int(-70000) → `-70000`");
            EqS (NbtJsonLogic.Serialize (new TagNodeLong (5000000000L)), "5000000000",
                 "TAG_Long(5000000000) → `5000000000`");
            EqS (NbtJsonLogic.Serialize (new TagNodeLong (long.MinValue)), "-9223372036854775808",
                 "TAG_Long(long.MinValue) → `-9223372036854775808`");

            // ---- float/double: InvariantCulture .NET 8 (кратчайшая обратимая форма; замер: STJ
            //      WriteNumberValue == ToString(InvariantCulture) побайтово) ----
            EqS (NbtJsonLogic.Serialize (new TagNodeFloat (0.1f)), "0.1", "TAG_Float(0.1f) → `0.1`");
            EqS (NbtJsonLogic.Serialize (new TagNodeFloat (-3.5f)), "-3.5", "TAG_Float(-3.5f) → `-3.5`");
            EqS (NbtJsonLogic.Serialize (new TagNodeFloat (float.MinValue)), "-3.4028235E+38",
                 "TAG_Float(float.MinValue) → `-3.4028235E+38`");
            EqS (NbtJsonLogic.Serialize (new TagNodeFloat (float.MaxValue)), "3.4028235E+38",
                 "TAG_Float(float.MaxValue) → `3.4028235E+38`");
            EqS (NbtJsonLogic.Serialize (new TagNodeDouble (0.1)), "0.1", "TAG_Double(0.1) → `0.1`");
            EqS (NbtJsonLogic.Serialize (new TagNodeDouble (0.0)), "0", "TAG_Double(0.0) → `0` (не `0.0`)");
            EqS (NbtJsonLogic.Serialize (new TagNodeDouble ((double) 0.1f)), "0.10000000149011612",
                 "TAG_Double((double)0.1f) → `0.10000000149011612` (замер level.dat: movementSpeed)");

            // ---- строка: канон экранирования — parse-эквивалентность (текст STJ и NBTUtil
            //      различается: NBTUtil — `\u000a` строчными и БЕЗ экранирования backslash
            //      (легаси-дефект), STJ — `\n` и экранирует backslash; РАЗБОР равен) ----
            EqS (NbtJsonLogic.Serialize (new TagNodeString ("plain")), "\"plain\"",
                 "TAG_String(\"plain\") → `\"plain\"` (без спецсимволов — текст совпадает)");

            string tricky = "he\"llo\nwor\u0001ld <&> tab\tx back\\slash 你好";
            string trickyJson = NbtJsonLogic.Serialize (new TagNodeString (tricky));
            string parseError;

            using (JsonDocument doc = ParseJson (trickyJson, out parseError)) {
                Check (doc != null, "TAG_String со спецсимволами: вывод РАЗБИРАЕТСЯ System.Text.Json");

                if (doc != null)
                    EqS (doc.RootElement.GetString (), tricky, "TAG_String: разобранное значение == исходному");
            }

            // ---- массивы: канон NBTUtil — ЧИСЛОВЫЕ (замер: НЕ base64); пустые → [];
            //      для контейнеров канон фиксируется РАЗБОРОМ (форматирование текста — STJ) ----
            CheckArrayCanon (new TagNodeByteArray (new byte[] { 1, 2, 200, 255 }),
                             new double[] { 1, 2, 200, 255 },
                             "TAG_ByteArray([1,2,200,255]) → числовой массив [1,2,200,255] (канон NBTUtil — ЗАМЕР)");
            CheckArrayCanon (new TagNodeByteArray (new byte[0]), new double[0],
                             "TAG_ByteArray(пустой) → пустой массив");
            CheckArrayCanon (new TagNodeIntArray (new int[] { 10, -20, 70000 }),
                             new double[] { 10, -20, 70000 },
                             "TAG_IntArray([10,-20,70000]) → числовой массив");
            CheckArrayCanon (new TagNodeIntArray (new int[0]), new double[0],
                             "TAG_IntArray(пустой) → пустой массив");

            // ДЕВИЦИЯ 1: TAG_ShortArray/TAG_LongArray — у NBTUtil ПУСТО (легаси-дефект:
            // невалидный JSON `"key": ,` — замер синтетики); здесь числовые массивы (валидность).
            CheckArrayCanon (new TagNodeShortArray (new short[] { 300, -4 }),
                             new double[] { 300, -4 },
                             "TAG_ShortArray([300,-4]) → числовой массив (ДЕВИЦИЯ 1: у NBTUtil пусто/невалидно)");
            CheckArrayCanon (new TagNodeShortArray (new short[0]), new double[0],
                             "TAG_ShortArray(пустой) → пустой массив (ДЕВИЦИЯ 1)");
            CheckArrayCanon (new TagNodeLongArray (new long[] { 5000000000L, -7L }),
                             new double[] { 5000000000, -7 },
                             "TAG_LongArray([5000000000,-7]) → числовой массив (ДЕВИЦИЯ 1: у NBTUtil пусто/невалидно)");
            CheckArrayCanon (new TagNodeLongArray (new long[0]), new double[0],
                             "TAG_LongArray(пустой) → пустой массив (ДЕВИЦИЯ 1)");

            // ---- контейнеры: compound → объект, list → массив (порядок), пустые → {} / [] ----
            TagNodeCompound comp = new TagNodeCompound ();
            comp.Add ("k1", new TagNodeInt (1));
            comp.Add ("k2", new TagNodeString ("two"));
            string compJson = NbtJsonLogic.Serialize (comp);

            using (JsonDocument doc = ParseJson (compJson, out parseError)) {
                Check (doc != null, "TAG_Compound: вывод РАЗБИРАЕТСЯ");

                if (doc != null) {
                    EqI (CountObjectProperties (doc.RootElement), 2, "compound: два свойства");
                    EqS (doc.RootElement.GetProperty ("k1").GetInt32 ().ToString (CultureInfo.InvariantCulture), "1",
                         "compound: k1 = 1");
                    EqS (doc.RootElement.GetProperty ("k2").GetString (), "two", "compound: k2 = \"two\"");
                }
            }

            TagNodeList list = new TagNodeList (TagType.TAG_INT);
            list.Add (new TagNodeInt (1));
            list.Add (new TagNodeInt (2));
            list.Add (new TagNodeInt (3));

            CheckArrayCanon (list, new double[] { 1, 2, 3 },
                             "TAG_List([1,2,3]) → массив [1,2,3] (порядок сохранён)");
            CheckArrayCanon (new TagNodeList (TagType.TAG_BYTE), new double[0],
                             "TAG_List(пустой) → пустой массив");

            TagNodeCompound emptyComp = new TagNodeCompound ();
            EqS (NbtJsonLogic.Serialize (emptyComp), "{}", "TAG_Compound(пустой) → `{}`");

            // ---- TAG_Null/неизвестный тип: зеркало SerializeScaler (ничего не печатается) ----
            EqS (NbtJsonLogic.Serialize (new TagNodeNull ()), "",
                 "TAG_Null → пустая строка (зеркало JSONSerializer.SerializeScaler: без кейса — ничего)");
            EqS (NbtJsonLogic.Serialize (null), "", "null-тег → пустая строка (зеркало JsonOperation.WriteNbtTag)");

            // ---- ExportPathOf: фиксированный суффикс `.json`, прилепляется к полному пути ----
            EqS (NbtJsonLogic.ExportPathOf ("/sdcard/Download/level.dat"), "/sdcard/Download/level.dat.json",
                 "ExportPathOf: путь + фиксированный суффикс `.json` (урезон: расширение НЕ заменяется)");
            EqS (NbtJsonLogic.ExportPathOf ("r.0.0.mca"), "r.0.0.mca.json", "ExportPathOf: относительный путь");
            EqS (NbtJsonLogic.ExportPathOf (null), ".json", "ExportPathOf(null) → `.json` (защитная ветка)");

            // ---- токены ошибок (канон соседних слоёв) ----
            EqS (NbtJsonLogic.IoError, "io", "IoError = `io`");
            EqS (NbtJsonLogic.NoneError, "none", "NoneError = `none`");
            EqS (NbtJsonLogic.JsonExtension, ".json", "JsonExtension = `.json`");
        }

        // Массив/список: сериализация → РАЗБОР System.Text.Json → сверка значений (канон
        // фиксируется РАЗБОРОМ: форматирование текста — STJ, см. комментарии слоя).
        private static void CheckArrayCanon (TagNode tag, double[] expected, string what)
        {
            string json = NbtJsonLogic.Serialize (tag);
            string parseError;

            using (JsonDocument doc = ParseJson (json, out parseError)) {
                Check (doc != null, what + "  [вывод РАЗБИРАЕТСЯ" + (parseError == null ? "" : ": " + parseError) + "]");

                if (doc == null)
                    return;

                Check (doc.RootElement.ValueKind == JsonValueKind.Array, what + "  [kind = массив]");

                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return;

                int i = 0;
                bool okCount = doc.RootElement.GetArrayLength () == expected.Length;
                bool okValues = okCount;

                if (okCount) {
                    foreach (JsonElement el in doc.RootElement.EnumerateArray ()) {
                        if (i >= expected.Length || el.TryGetDouble (out double v) != true || v != expected[i]) {
                            okValues = false;
                            break;
                        }

                        i++;
                    }
                }

                Check (okValues, what + "  [значения]");
            }
        }

        // ============================================================
        //  СЕКЦИЯ 2. round-trip канона НА ФИКСТУРЕ level.dat
        // ============================================================

        private static void LevelRoundTripChecks ()
        {
            Console.WriteLine ("--- 2. round-trip канона: file-экспорт level.dat + глубокое сравнение с замером NBTUtil ---");

            string levelCopy = TempCopy (LevelRel, "json-level");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (levelCopy);
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom)");

            if (doc == null)
                return;

            string json = NbtJsonLogic.SerializeDocument (doc);
            string exportPath = Path.Combine (_workDir, "level-export.json");
            File.WriteAllText (exportPath, json, new UTF8Encoding (false));

            string parseError;

            using (JsonDocument export = ParseJson (json, out parseError)) {
                Check (export != null, "экспорт level.dat РАЗБИРАЕТСЯ System.Text.Json"
                       + (parseError == null ? "" : ": " + parseError));

                if (export != null) {
                    JsonElement root = export.RootElement;

                    // file-канон: корень — объект с ОДНИМ ключом `Data` (замер NBTUtil:
                    // NbtFileDataNode → корневой компаунд tag-детей документа)
                    Check (root.ValueKind == JsonValueKind.Object, "корень экспорта — объект");

                    int rootCount = CountObjectProperties (root);
                    EqI (rootCount, 1, "корень экспорта: ровно одно свойство (канон NBTUtil: `Data`)");
                    Check (root.TryGetProperty ("Data", out JsonElement data), "корень экспорта: ключ `Data`");

                    if (root.TryGetProperty ("Data", out data)) {
                        int dataCount = CountObjectProperties (data);
                        EqI (dataCount, 36, "Data: 36 ключей (замер NBTUtil/модель)");

                        // Difficulty = 2 (замер NBTUtil + модель)
                        Check (data.TryGetProperty ("Difficulty", out JsonElement diff)
                               && diff.TryGetInt32 (out int diffV) && diffV == 2,
                               "Data.Difficulty = 2");

                        // RandomSeed (long beyond double — замер NBTUtil: 1098017291218814637)
                        Check (data.TryGetProperty ("RandomSeed", out JsonElement seed)
                               && seed.TryGetInt64 (out long seedV) && seedV == 1098017291218814637L,
                               "Data.RandomSeed = 1098017291218814637");

                        // LevelName / version / generatorOptions (замер NBTUtil)
                        Check (data.TryGetProperty ("LevelName", out JsonElement ln)
                               && ln.GetString () == "1.8.3-survival", "Data.LevelName = \"1.8.3-survival\"");
                        Check (data.TryGetProperty ("version", out JsonElement ver)
                               && ver.TryGetInt32 (out int verV) && verV == 19133, "Data.version = 19133");
                        Check (data.TryGetProperty ("generatorOptions", out JsonElement go)
                               && go.GetString () == "", "Data.generatorOptions = \"\"");

                        // Player.Pos — массив из ТРЕХ чисел (замер NBTUtil: 195.5, 76, 253.5)
                        Check (data.TryGetProperty ("Player", out JsonElement player), "Data.Player найден");

                        if (data.TryGetProperty ("Player", out player)) {
                            Check (player.TryGetProperty ("Pos", out JsonElement pos)
                                   && pos.ValueKind == JsonValueKind.Array
                                   && pos.GetArrayLength () == 3,
                                   "Player.Pos — массив из 3 чисел");

                            if (pos.ValueKind == JsonValueKind.Array && pos.GetArrayLength () == 3) {
                                double[] posValues = new double[3];
                                bool posOk = true;
                                int pi = 0;

                                foreach (JsonElement el in pos.EnumerateArray ()) {
                                    if (!el.TryGetDouble (out posValues[pi]))
                                        posOk = false;
                                    pi++;
                                }

                                Check (posOk && posValues[0] == 195.5 && posValues[1] == 76.0 && posValues[2] == 253.5,
                                       "Player.Pos = [195.5, 76, 253.5] (замер NBTUtil)");
                            }

                            // Player.Inventory — ПУСТОЙ массив (спека S16; замер NBTUtil: `[ ]`)
                            Check (player.TryGetProperty ("Inventory", out JsonElement inv)
                                   && inv.ValueKind == JsonValueKind.Array
                                   && inv.GetArrayLength () == 0,
                                   "Player.Inventory — пустой массив");

                            // Player.EnderItems — пустой массив (замер NBTUtil: `[ ]`)
                            Check (player.TryGetProperty ("EnderItems", out JsonElement endI)
                                   && endI.ValueKind == JsonValueKind.Array
                                   && endI.GetArrayLength () == 0,
                                   "Player.EnderItems — пустой массив");

                            // Attributes: compound-список; movementSpeed.Base — замер NBTUtil
                            // `0.10000000149011612` (TAG_Double = (double)0.1f)
                            Check (player.TryGetProperty ("Attributes", out JsonElement attrs)
                                   && attrs.ValueKind == JsonValueKind.Array,
                                   "Player.Attributes — массив");

                            if (attrs.ValueKind == JsonValueKind.Array) {
                                JsonElement moveEl = default;
                                bool moveFound = false;

                                foreach (JsonElement el in attrs.EnumerateArray ()) {
                                    if (el.TryGetProperty ("Name", out JsonElement nm)
                                        && nm.GetString () == "generic.movementSpeed") {
                                        moveEl = el;
                                        moveFound = true;
                                        break;
                                    }
                                }

                                Check (moveFound
                                       && moveEl.TryGetProperty ("Base", out JsonElement baseEl)
                                       && baseEl.GetRawText () == "0.10000000149011612",
                                       "Player.Attributes[generic.movementSpeed].Base = 0.10000000149011612 (замер)");
                            }
                        }
                    }

                    // ГЛУБОКОЕ СРАВНЕНИЕ с замеренным выводом NBTUtil (зеркало канона —
                    // доказательство на УРОВНЕ РАЗБОРА: текст STJ и NBTUtil различается
                    // форматированием, разобранное дерево — идентично)
                    using (JsonDocument canon = ParseJson (LevelJsonCanon, out parseError)) {
                        Check (canon != null, "встроенный замер NBTUtil (level.json) РАЗБИРАЕТСЯ");

                        if (canon != null)
                            Check (JsonDeepEqual (canon.RootElement, export.RootElement),
                                   "глубокое равенство: экспорт NbtJsonLogic == замер NBTUtil --json (level.dat)");
                    }
                }
            }

            // Сверка ЗНАЧЕНИЙ с моделью (независимый источник фактов): Data.TagCount = 36,
            // Difficulty = 2, Pos = 3 значения, Inventory пуст.
            DataNode dataNode = Walk (doc, "Data");
            Check (dataNode != null, "модель: узел Data найден");

            if (dataNode != null) {
                TagDataNode.Container dataContainer = dataNode as TagDataNode.Container;
                EqI (dataContainer != null ? dataContainer.TagCount : -1, 36, "модель: Data.TagCount = 36");

                TagDataNode diffTagNode = Walk (doc, "Data", "Difficulty") as TagDataNode;
                Check (diffTagNode != null && diffTagNode.Tag is TagNodeByte && ((TagNodeByte) diffTagNode.Tag).Data == 2,
                       "модель: Difficulty = TAG_Byte 2");

                DataNode posNode = Walk (doc, "Data", "Player", "Pos");
                Check (posNode != null, "модель: Pos найден");

                if (posNode != null) {
                    // `TagCount` читается из Tag-контейнера без раскрытия, а `Nodes` — ТОЛЬКО после
                    // `Expand ()` (ленивое чтение DataNode-детей): раскрываем перед обходом.
                    posNode.Expand ();

                    List<double> posValues = new List<double> ();

                    foreach (DataNode posChild in posNode.Nodes) {
                        TagDataNode childTag = posChild as TagDataNode;
                        posValues.Add (ModelNumber (childTag != null ? childTag.Tag : null) ?? double.NaN);
                    }

                    Check (posValues.Count == 3 && posValues[0] == 195.5 && posValues[1] == 76.0 && posValues[2] == 253.5,
                           "модель: Pos = [195.5, 76, 253.5] (3 значения)");
                }

                DataNode invNode = Walk (doc, "Data", "Player", "Inventory");
                TagDataNode.Container invContainer = invNode as TagDataNode.Container;
                EqI (invContainer != null ? invContainer.TagCount : -1, 0, "модель: Inventory пуст (TagCount = 0)");
            }

            // Ограничение (зафиксировать в отчёте): region-документ → ПУСТОЙ корень (`{}`):
            // чанки — `RegionChunkDataNode`, НЕ `TagDataNode` (канон JsonOperation берёт только
            // tag-детей); NBTUtil region-документы отвергает вовсе (`JsonOperation.CanProcess`).
            string regionCopy = TempCopy (RegionRel, "json-region");
            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (regionCopy);
            Check (reg != null, "копия r.0.0.mca открыта (RegionFileDataNode.TryCreateFrom)");

            if (reg != null) {
                string regionJson = NbtJsonLogic.SerializeDocument (reg);
                string regionError;

                using (JsonDocument rdoc = ParseJson (regionJson, out regionError)) {
                    Check (rdoc != null, "экспорт region РАЗБИРАЕТСЯ");

                    if (rdoc != null) {
                        Check (rdoc.RootElement.ValueKind == JsonValueKind.Object
                               && CountObjectProperties (rdoc.RootElement) == 0,
                               "экспорт region: пустой объект `{}` (ограничение: чанки — не TagDataNode; NBTUtil отвергает region)");
                    }
                }
            }
        }

        private static int CountObjectProperties (JsonElement obj)
        {
            int count = 0;

            foreach (JsonProperty ignored in obj.EnumerateObject ())
                count++;

            return count;
        }

        // ============================================================
        //  СЕКЦИЯ 3. композиция меню ПОСЛЕ расширения S16
        // ============================================================

        private static void MenuConfigChecks ()
        {
            Console.WriteLine ("--- 3. композиция меню после расширения S16 (+selectchildren; узлы копий level.dat и r.0.0.mca) ---");

            // ---- level.dat ----
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (TempCopy (LevelRel, "menu16-level"));
            Check (doc != null, "копия level.dat открыта");

            if (doc != null) {
                string refusal;

                // (А) корень файла, СВЁРНУТ: дети есть → expand-блок + SelectChildren ПОСЛЕ
                EqS (MenuTokens (doc, out refusal), "expand,selectchildren,selectall",
                     "корень level.dat (свёрнут): [expand, selectchildren, selectall]");
                EqS (refusal, null, "корень level.dat: отказа нет");

                // (Б) Data (compound, свёрнут) → [expand, selectchildren]
                DataNode data = Walk (doc, "Data");
                EqS (MenuTokens (data, out refusal), "expand,selectchildren,selectall",
                     "Data (compound, свёрнут): [expand, selectchildren, selectall]");

                // (В) Player (compound, свёрнут) → [expand, selectchildren]
                DataNode player = Walk (doc, "Data", "Player");
                EqS (MenuTokens (player, out refusal), "expand,selectchildren,selectall",
                     "Player (compound, свёрнут): [expand, selectchildren, selectall]");

                // (Г) Pos (TAG_List, свёрнут, дети есть; сам НЕ reorderable — родитель compound,
                //     замер s13probe `!CanReoderNode`): [expand, selectchildren]. УТОЧНЕНИЕ
                //     СПЕКИ: пример «[Expand, MoveUp, MoveDown, SelectChildren]» для Pos
                //     моделью НЕ подтверждается (move-блок у Pos отсутствует).
                DataNode pos = Walk (doc, "Data", "Player", "Pos");
                Check (!pos.CanReoderNode, "Pos сам не reorderable (родитель — compound; замер s13probe)");
                EqS (MenuTokens (pos, out refusal), "expand,selectchildren,selectall",
                     "Pos (TAG_List, свёрнут, НЕ reorderable): [expand, selectchildren, selectall]");

                // (Д) листовой скаляр Difficulty: детей нет → ПУСТОЕ меню = отказ (не меняется)
                DataNode diff = Walk (doc, "Data", "Difficulty");
                EqI (NbtTreeMenuLogic.BuildMenu (diff, out refusal).Count, 0,
                     "Difficulty (листовой скаляр): меню пусто (пункт Select children НЕ включается)");
                EqS (refusal, NbtTreeMenuLogic.NoMenuItemsError, "Difficulty: отказ `no menu items`");
                EqS (MenuTokens (diff, out refusal), "-", "Difficulty: канон `items=` пустого списка — `-`");

                // (Е) null-узел → отказ `node required` (не меняется)
                List<NbtTreeMenuLogic.MenuItem> nullMenu = NbtTreeMenuLogic.BuildMenu (null, out refusal);
                EqI (nullMenu.Count, 0, "null-узел: меню пусто");
                EqS (refusal, NbtTreeMenuLogic.NodeRequiredError, "null-узел: отказ `node required`");

                // (Ж) корень ПОСЛЕ Expand → expand-блок + SelectChildren
                doc.Expand ();
                EqS (MenuTokens (doc, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "корень level.dat (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (И) Data ПОСЛЕ Expand
                data.Expand ();
                EqS (MenuTokens (data, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "Data (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (К) Pos ПОСЛЕ Expand
                pos.Expand ();
                EqS (MenuTokens (pos, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                     "Pos (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                // (Л) ребёнок Pos (TAG_Double, лист, reorderable — родитель TAG_List): детей нет
                //     → SelectChildren НЕ включается: [moveup, movedown] (как до S16)
                DataNode posChild = FirstChild (pos);
                EqS (MenuTokens (posChild, out refusal), "moveup,movedown",
                     "ребёнок Pos (скаляр, лист, reorderable, БЕЗ детей): [moveup, movedown] — selectchildren НЕТ");
                EqS (refusal, null, "ребёнок Pos: отказа нет");
            }

            // ---- r.0.0.mca ----
            RegionFileDataNode reg = RegionFileDataNode.TryCreateFrom (TempCopy (RegionRel, "menu16-region"));
            Check (reg != null, "копия r.0.0.mca открыта");

            if (reg != null) {
                string refusal;

                // (М) корень region, свёрнут → [expand, selectchildren]
                EqS (MenuTokens (reg, out refusal), "expand,selectchildren,selectall",
                     "корень region (свёрнут): [expand, selectchildren, selectall]");

                // (Н) чанок 0.3 (свёрнут) → [expand, selectchildren]
                DataNode chunk = Walk (reg, "0.3");
                Check (chunk != null, "чанок 0.3 найден под корнем region");

                if (chunk != null) {
                    EqS (MenuTokens (chunk, out refusal), "expand,selectchildren,selectall",
                         "чанок 0.3 (свёрнут): [expand, selectchildren, selectall]");

                    // (О) чанок ПОСЛЕ Expand
                    chunk.Expand ();
                    EqS (MenuTokens (chunk, out refusal), "collapse,expandchildren,expandtree,selectchildren,selectall",
                         "чанок 0.3 (раскрыт): [collapse, expandchildren, expandtree, selectchildren, selectall]");

                    // (П) Level (compound под чанком, свёрнут) → [expand, selectchildren]
                    DataNode level = Walk (chunk, "Level");
                    EqS (MenuTokens (level, out refusal), "expand,selectchildren,selectall",
                         "Level (compound, свёрнут): [expand, selectchildren, selectall]");

                    // (Р) листовой скаляр V → отказ (не меняется)
                    DataNode v = Walk (chunk, "Level", "V");
                    EqS (MenuTokens (v, out refusal), "-", "V (листовой скаляр): меню пусто");
                    EqS (refusal, NbtTreeMenuLogic.NoMenuItemsError, "V: отказ `no menu items`");

                    // (С) СВЁРНУТЫЙ СПИСОК С ДЕТЬМИ И REORDERABLE: Sections → первый ребёнок
                    // (compound, свёрнут, дети есть; родитель TAG_List → reorderable):
                    // [expand, moveup, movedown, selectchildren] — ПОРЯДОК: expand, move, select
                    DataNode sections = Walk (chunk, "Level", "Sections");
                    Check (sections != null, "список Sections найден под Level");

                    if (sections != null) {
                        sections.Expand ();
                        DataNode section0 = FirstChild (sections);
                        Check (section0 != null, "первый ребёнок списка Sections найден");

                        if (section0 != null) {
                            EqS (MenuTokens (section0, out refusal), "expand,moveup,movedown,selectchildren,selectall",
                                 "ребёнок Sections (compound, свёрнут, reorderable, С детьми): [expand, moveup, movedown, selectchildren, selectall]");
                            EqS (refusal, null, "ребёнок Sections: отказа нет");
                        }
                    }
                }
            }

            // ---- канон enum/Token/ItemText/MenuItemsText (7 членов) ----
            string[] names = Enum.GetNames (typeof (NbtTreeMenuLogic.MenuItem));
            EqI (names.Length, 8, "enum MenuItem: ровно ВОСЕМЬ членов (S16: + SelectChildren, S17: + SelectAll)");
            string[] expectedOrder = new string[] { "Collapse", "ExpandChildren", "ExpandTree", "Expand", "MoveUp", "MoveDown", "SelectChildren", "SelectAll" };

            for (int i = 0; i < expectedOrder.Length; i++)
                EqS (names[i], expectedOrder[i], "порядок членов enum MenuItem #" + Num (i));

            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.SelectChildren), "selectchildren",
                 "Token (SelectChildren) = `selectchildren`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.SelectChildren), "Select children",
                 "ItemText (SelectChildren) = `Select children`");

            // прежние токены/тексты не тронуты
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.Collapse), "collapse", "Token (Collapse) = `collapse`");
            EqS (NbtTreeMenuLogic.Token (NbtTreeMenuLogic.MenuItem.MoveDown), "movedown", "Token (MoveDown) = `movedown`");
            EqS (NbtTreeMenuLogic.ItemText (NbtTreeMenuLogic.MenuItem.ExpandChildren), "Expand Children",
                 "ItemText (ExpandChildren) = `Expand Children`");

            List<NbtTreeMenuLogic.MenuItem> all = new List<NbtTreeMenuLogic.MenuItem> ();

            foreach (NbtTreeMenuLogic.MenuItem item in Enum.GetValues (typeof (NbtTreeMenuLogic.MenuItem)))
                all.Add (item);

            EqS (NbtTreeMenuLogic.MenuItemsText (all), "collapse,expandchildren,expandtree,expand,moveup,movedown,selectchildren,selectall",
                 "MenuItemsText (все ВОСЕМЬ): токены через запятую в порядке списка");
            EqS (NbtTreeMenuLogic.MenuItemsText (new List<NbtTreeMenuLogic.MenuItem> ()), "-",
                 "MenuItemsText (пустой список): `-`");

            // каждый токен принадлежит алфавиту MenuRx (один источник алфавита)
            foreach (NbtTreeMenuLogic.MenuItem item in all) {
                string token = NbtTreeMenuLogic.Token (item);
                RxOk ("NBTE-MENU /x items=" + token, NbtProbeLog.MenuRx,
                      "токен `" + token + "` принадлежит алфавиту MenuRx");
            }
        }

        // ============================================================
        //  СЕКЦИЯ 4. формат NBTE-JSON эталонным печатателем + строгость JsonRx
        // ============================================================

        private static void JsonFormatChecks ()
        {
            Console.WriteLine ("--- 4. формат NBTE-JSON ЭТАЛОННЫМ печатателем (LogStub) + строгость JsonRx ---");

            // ---- ровно одна строка на попытку; группы регэкспа ----
            List<string> lines = LoggedAll (delegate {
                NbtProbeLog.Json ("/sdcard/Download/level.dat", 2725, true, null);
            });

            EqI (lines.Count, 1, "печататель даёт РОВНО ОДНУ строку на попытку");
            string line = lines[0];
            RxOk (line, NbtProbeLog.JsonRx, "строка успеха матчится JsonRx");
            EqS (Group (line, NbtProbeLog.JsonRx, 1), "/sdcard/Download/level.dat", "группа 1 = путь документа");
            EqS (Group (line, NbtProbeLog.JsonRx, 2), "2725", "группа 2 = bytes");
            EqS (Group (line, NbtProbeLog.JsonRx, 3), "ok", "группа 3 = result");
            Check (Group (line, NbtProbeLog.JsonRx, 4) == "", "группа 4 (error) пуста при успехе");
            EqS (Log.LastTag (), NbtProbeLog.Tag, "tag logcat = NBTExplorer");
            EqS (line, "NBTE-JSON /sdcard/Download/level.dat bytes=2725 result=ok",
                 "дословный текст строки успеха");

            // ---- отказ io ----
            string failIo = LoggedEmit (delegate {
                NbtProbeLog.Json ("/sdcard/Download/level.dat", 0, false, NbtJsonLogic.IoError);
            });
            RxOk (failIo, NbtProbeLog.JsonRx, "отказная строка (error=io) матчится JsonRx");
            EqS (failIo, "NBTE-JSON /sdcard/Download/level.dat bytes=0 result=fail error=io",
                 "дословный текст строки отказа io");

            // ---- отказ none (нет документа: путь `-`) ----
            string failNone = LoggedEmit (delegate {
                NbtProbeLog.Json (null, 0, false, NbtJsonLogic.NoneError);
            });
            EqS (failNone, "NBTE-JSON - bytes=0 result=fail error=none",
                 "дословный текст строки отказа none (путь `-`)");

            // ---- bytes=0 при успехе (пустой экспорт — легально) ----
            RxOk (LoggedEmit (delegate { NbtProbeLog.Json ("/x", 0, true, null); }), NbtProbeLog.JsonRx,
                  "bytes=0 при ok: законна");

            // ---- санитайз: пробел → `_`, перевод строки → `¶`, пусто/null → `-` ----
            string san1 = LoggedEmit (delegate { NbtProbeLog.Json ("/sdcard/My Docs/level.dat", 10, true, null); });
            EqS (san1, "NBTE-JSON /sdcard/My_Docs/level.dat bytes=10 result=ok", "путь: пробел → `_`");
            RxOk (san1, NbtProbeLog.JsonRx, "санитизированный путь матчится JsonRx");

            string san2 = LoggedEmit (delegate { NbtProbeLog.Json ("a\nb", 10, true, null); });
            EqS (san2, "NBTE-JSON a¶b bytes=10 result=ok", "путь: перевод строки → `¶`");

            string san3 = LoggedEmit (delegate { NbtProbeLog.Json ("", 0, false, ""); });
            EqS (san3, "NBTE-JSON - bytes=0 result=fail", "пустой путь → `-`; пустой error при fail не печатается");

            // ---- строгость JsonRx ----
            RxOk ("NBTE-JSON /x bytes=0 result=ok", NbtProbeLog.JsonRx, "минимальная законная строка");
            RxOk ("NBTE-JSON /x bytes=123 result=fail error=io", NbtProbeLog.JsonRx, "fail + error=io");
            RxOk ("NBTE-JSON /x bytes=123 result=fail error=none", NbtProbeLog.JsonRx, "fail + error=none");
            RxOk ("NBTE-JSON /x bytes=1 result=fail error=zzz", NbtProbeLog.JsonRx,
                  "алфавит error= ОБЩИЙ [a-z]+ (состав io|none гарантирует канон — как у UndoRx/StateRx)");

            RxNo ("NBTE-JSON /x bytes=-1 result=ok", NbtProbeLog.JsonRx, "отрицательные bytes отвергнуты");
            RxNo ("NBTE-JSON /x bytes=abc result=ok", NbtProbeLog.JsonRx, "нечисловые bytes отвергнуты");
            RxNo ("NBTE-JSON /x bytes= result=ok", NbtProbeLog.JsonRx, "пустые bytes отвергнуты");
            RxNo ("NBTE-JSON /x result=ok", NbtProbeLog.JsonRx, "строка без bytes= отвергнута");
            RxNo ("NBTE-JSON /x bytes=1", NbtProbeLog.JsonRx, "строка без result= отвергнута");
            RxNo ("NBTE-JSON /x bytes=1 result=cancelled", NbtProbeLog.JsonRx, "result=cancelled отвергнут");
            RxNo ("NBTE-JSON /x bytes=1 result=OK", NbtProbeLog.JsonRx, "капитализация result отвергнута");
            RxNo ("NBTE-JSON /x bytes=1 result=fail error=IO", NbtProbeLog.JsonRx, "error=IO (верхний регистр) отвергнут");
            RxNo ("NBTE-JSON /x bytes=1 result=fail error=", NbtProbeLog.JsonRx, "пустой error= отвергнут");
            RxNo ("NBTE-JSON /x bytes=1 result=fail error=io extra=1", NbtProbeLog.JsonRx, "лишнее поле отвергнуто");
            RxNo ("NBTE-JSON  bytes=1 result=ok", NbtProbeLog.JsonRx, "пустой путь (два пробела) отвергнут");
            RxNo ("NBTE-JSON /x bytes=1 result=ok extra", NbtProbeLog.JsonRx, "хвост без `=` отвергнут");
            RxNo ("NBTE-JSON /x bytes=1 result=ok error=io error=none", NbtProbeLog.JsonRx, "дубль error= отвергнут");

            RxNo ("NBTE-JSONX /x bytes=1 result=ok", NbtProbeLog.JsonRx, "похожий префикс `NBTE-JSONX` отвергнут");
            RxNo ("NBTE-JSON-FOO /x bytes=1 result=ok", NbtProbeLog.JsonRx, "префикс `NBTE-JSON-FOO` отвергнут");
            RxNo ("XXNBTE-JSON /x bytes=1 result=ok", NbtProbeLog.JsonRx, "префикс с мусором слева отвергнут");
            RxNo ("NBTE-JSON /x bytes=1 result=ok\r", NbtProbeLog.JsonRx, "CR в хвосте отвергнут");

            // ---- чужие строки форматов JsonRx не ловит ----
            RxNo ("NBTE-UNDO /x result=ok", NbtProbeLog.JsonRx, "NBTE-UNDO не матчится JsonRx");
            RxNo ("NBTE-MENU /x items=expand,selectchildren", NbtProbeLog.JsonRx, "NBTE-MENU не матчится JsonRx");
            RxNo ("NBTE-SAVE /x result=ok modified=false wasmodified=false", NbtProbeLog.JsonRx,
                  "NBTE-SAVE не матчится JsonRx");
            RxNo ("NBTE-STATE /x action=save expanded=0 selected=0 result=ok", NbtProbeLog.JsonRx,
                  "NBTE-STATE не матчится JsonRx");
            RxNo ("NBTE-FAIL menu error=no menu items", NbtProbeLog.JsonRx, "NBTE-FAIL не матчится JsonRx");

            // ---- объект JsonRx построен ровно из константы ----
            Check (NbtProbeLog.JsonRx.ToString () == NbtProbeLog.JsonPattern,
                   "JsonRx построен ровно из константы JsonPattern (нет расхождения)");
        }

        // ============================================================
        //  СЕКЦИЯ 5. неизменность прежних форматов и whitelist `nbte-act`
        // ============================================================

        private static void PriorFormatsChecks ()
        {
            Console.WriteLine ("--- 5. прежние форматы (эталонные печататели) + MenuRx принимает прежние составы и selectchildren + whitelist без вида `selectchildren` ---");

            // ---- MenuRx: прежние составы по-прежнему законны (расширение алфавита их не сломало) ----
            RxOk ("NBTE-MENU /level.dat items=expand", NbtProbeLog.MenuRx, "прежний состав `expand` законен");
            RxOk ("NBTE-MENU /x items=collapse,expandchildren,expandtree", NbtProbeLog.MenuRx,
                  "прежний состав раскрытого compound законен");
            RxOk ("NBTE-MENU /x items=moveup,movedown", NbtProbeLog.MenuRx, "прежний состав reorderable-листа законен");
            RxOk ("NBTE-MENU /x items=expand,moveup,movedown", NbtProbeLog.MenuRx,
                  "прежний состав свёрнутого reorderable-контейнера законен");
            RxOk ("NBTE-MENU /x items=-", NbtProbeLog.MenuRx, "`-` законен");

            // ---- новые составы S16 законны; чужие токены по-прежнему отвергаются ----
            RxOk ("NBTE-MENU /x items=expand,selectchildren", NbtProbeLog.MenuRx,
                  "состав S16 `expand,selectchildren` законен");
            RxOk ("NBTE-MENU /x items=collapse,expandchildren,expandtree,selectchildren", NbtProbeLog.MenuRx,
                  "состав S16 раскрытого compound законен");
            RxOk ("NBTE-MENU /x items=expand,moveup,movedown,selectchildren", NbtProbeLog.MenuRx,
                  "порядок expand, move, selectchildren (S16) законен");
            RxNo ("NBTE-MENU /x items=selectkid", NbtProbeLog.MenuRx, "выдуманный токен отвергнут");
            RxNo ("NBTE-MENU /x items=selectchildren,", NbtProbeLog.MenuRx, "хвостовая запятая отвергнута");
            RxNo ("NBTE-MENU /x items=SELECTCHILDREN", NbtProbeLog.MenuRx, "верхний регистр отвергнут");

            // ---- прежние форматы печатаются и разбираются своими регэкспами ----
            string undoLine = LoggedEmit (delegate { NbtProbeLog.Undo ("/x", true, null); });
            RxOk (undoLine, NbtProbeLog.UndoRx, "NBTE-UNDO матчится UndoRx");
            RxNo (undoLine, NbtProbeLog.JsonRx, "NBTE-UNDO не матчится JsonRx");

            string clearLine = LoggedEmit (delegate { NbtProbeLog.Clear ("/x", 3, 0, true, null); });
            RxOk (clearLine, NbtProbeLog.ClearRx, "NBTE-CLEAR матчится ClearRx");
            RxNo (clearLine, NbtProbeLog.JsonRx, "NBTE-CLEAR не матчится JsonRx");

            string moveLine = LoggedEmit (delegate { NbtProbeLog.Move ("/x", "up", 1, 0, true, null); });
            RxOk (moveLine, NbtProbeLog.MoveRx, "NBTE-MOVE матчится MoveRx");
            RxNo (moveLine, NbtProbeLog.JsonRx, "NBTE-MOVE не матчится JsonRx");

            string stateLine = LoggedEmit (delegate { NbtProbeLog.State ("/x", "save", 1, 2, true, null); });
            RxOk (stateLine, NbtProbeLog.StateRx, "NBTE-STATE матчится StateRx");
            RxNo (stateLine, NbtProbeLog.JsonRx, "NBTE-STATE не матчится JsonRx");

            string menuLine = LoggedEmit (delegate { NbtProbeLog.Menu ("/x", "expand,selectchildren"); });
            RxOk (menuLine, NbtProbeLog.MenuRx, "NBTE-MENU (состав S16) матчится MenuRx");

            // ---- whitelist `nbte-act`: вида `selectchildren` НЕТ (меню — только интерактив) ----
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            EqI (NbtEditScript.KnownKinds.Length, 18, "KnownKinds = 18 (эталон s8probe, не менялся)");
            EqI (NbtEditScript.AllKinds.Length, 30, "AllKinds = 30 (вид `selectchildren` НЕ добавлен)");
            Check (!NbtEditScript.IsKnownKind ("selectchildren"), "IsKnownKind (\"selectchildren\") = false");
            Check (NbtEditScript.IsKnownKind ("selectadd"), "прежний вид `selectadd` (S11b) на месте");
            Check (NbtEditScript.IsKnownKind ("clearlist"), "прежний вид `clearlist` (S12b) на месте");
            EqI (CountOccurrences (scriptCode, "\"selectchildren\""), 0,
                 "в коде NbtEditScript.cs нет вида `selectchildren` (whitelist не расширялся)");
            EqI (CountOccurrences (scriptCode, "NBTE-JSON"), 0, "в коде NbtEditScript.cs нет литерала формата S16");
        }

        // ============================================================
        //  СЕКЦИЯ 6. дисциплина исходников
        // ============================================================

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- 6. дисциплина исходников: литерал NBTE-JSON только в NbtProbeLog.cs, чистота NbtJsonLogic.cs, проводка S16 в MainActivity.cs и strings.xml ---");

            string dir = RepoPath ("NBTExplorer.Android");
            string[] projectCs = Directory.GetFiles (dir, "*.cs", SearchOption.TopDirectoryOnly);
            EqI (projectCs.Length, ProjectCsFiles,
                 "в каталоге проекта ровно " + Num (ProjectCsFiles) + " исходников (добавлен NbtJsonLogic.cs)");

            string jsonText = ReadSource (@"NBTExplorer.Android\NbtJsonLogic.cs");
            string jsonCode = StripComments (jsonText ?? "");
            string menuText = ReadSource (@"NBTExplorer.Android\NbtTreeMenuLogic.cs");
            string menuCode = StripComments (menuText ?? "");
            string logText = ReadSource (@"NBTExplorer.Android\NbtProbeLog.cs");
            string logCode = StripComments (logText ?? "");
            string scriptText = ReadSource (@"NBTExplorer.Android\NbtEditScript.cs");
            string scriptCode = StripComments (scriptText ?? "");
            string mainText = ReadSource (@"NBTExplorer.Android\MainActivity.cs");
            string mainCode = StripComments (mainText ?? "");
            string hostCode = StripComments (ReadSource (@"NBTExplorer.Android\AndroidFormHost.cs") ?? "");
            string csproj = StripXmlComments (ReadSource (@"NBTExplorer.Android\NBTExplorer.Android.csproj") ?? "");

            Check (jsonText != null, "файл NBTExplorer.Android\\NbtJsonLogic.cs существует (новый слой фазы S16)");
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

                if (body.Contains ("NBTE-JSON")) {
                    filesWithLiteral++;
                    foundIn += name + " ";
                }
            }

            EqI (scanned, projectCs.Length - 1, "просмотрены все .cs проекта, кроме NbtProbeLog.cs");
            EqI (filesWithLiteral, 0, "литерала `NBTE-JSON` нет ни в одном другом исходнике проекта (чужие файлы: " + Show (foundIn) + ")");
            Check (logCode.Contains ("NBTE-JSON"), "печататель NBTE-JSON находится в NbtProbeLog.cs");
            EqI (CountOccurrences (logCode, "NBTE-JSON"), 2,
                 "в КОДЕ NbtProbeLog.cs литерал `NBTE-JSON` ровно дважды: константа JsonPattern + печататель");
            EqI (CountOccurrences (logCode, "NBTE-JSON \" +"), 1,
                 "печатющий литерал формата РОВНО ОДИН (строка не дублируется)");
            EqI (CountOccurrences (jsonCode, "NBTE-"), 0, "в коде NbtJsonLogic.cs литералов logcat-форматов нет");
            EqI (CountOccurrences (menuCode, "NBTE-JSON"), 0, "в коде NbtTreeMenuLogic.cs литерала формата S16 нет");
            EqI (CountOccurrences (scriptCode, "NBTE-JSON"), 0, "в коде NbtEditScript.cs литерала формата S16 нет");
            EqI (CountOccurrences (mainCode, "NBTE-JSON"), 0, "в коде MainActivity.cs литерала формата S16 нет");
            EqI (CountOccurrences (mainCode, "NBTE-"), 0, "в коде MainActivity.cs литералов logcat-форматов нет вовсе");
            EqI (CountOccurrences (hostCode, "NBTE-JSON"), 0, "в коде AndroidFormHost.cs литерала формата S16 нет");

            // прежние литералы не размножены и не удалены
            EqI (CountOccurrences (logCode, "NBTE-UNDO \" +"), 1, "печатающих NBTE-UNDO по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-MOVE \" +"), 1, "печатающих NBTE-MOVE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-CLEAR \" +"), 1, "печатающих NBTE-CLEAR по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-MENU \" +"), 1, "печатающих NBTE-MENU по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-STATE \" +"), 1, "печатающих NBTE-STATE по-прежнему один");
            EqI (CountOccurrences (logCode, "NBTE-SELECT \" +"), 2, "печатающих NBTE-SELECT по-прежнему два");
            EqI (CountOccurrences (logCode, "NBTE-FAIL \" +"), 1, "NBTE-FAIL по-прежнему один");

            // ---- (2) ЧИСТОТА нового слоя NbtJsonLogic.cs ----
            Check (!jsonCode.Contains ("Android."), "в КОДЕ NbtJsonLogic.cs нет `Android.` (ни Mono.Android, ни Android.Widget)");
            Check (!jsonCode.Contains ("Java."), "в КОДЕ NbtJsonLogic.cs нет `Java.`");
            Check (!jsonCode.Contains ("System.Drawing"), "в КОДЕ NbtJsonLogic.cs нет `System.Drawing`");
            Check (!jsonCode.Contains ("Log."), "в КОДЕ NbtJsonLogic.cs нет обращений к логгеру (печати нет вовсе)");
            Check (!jsonCode.Contains ("Console."), "в КОДЕ NbtJsonLogic.cs нет прямой печати");
            Check (!jsonCode.Contains ("File."), "в КОДЕ NbtJsonLogic.cs нет файлового доступа `File.` (запись — обязанность JsonExportCore)");
            Check (!jsonCode.Contains ("Directory."), "в КОДЕ NbtJsonLogic.cs нет доступа к каталогам");
            Check (!jsonCode.Contains ("FileMode"), "в КОДЕ NbtJsonLogic.cs нет FileMode (файлы не открываются)");
            Check (!jsonCode.Contains ("NBTE-"), "в КОДЕ NbtJsonLogic.cs нет литералов logcat-форматов");
            Check (!jsonCode.Contains ("AndroidX"), "в КОДЕ NbtJsonLogic.cs нет AndroidX");

            // using-ДИРЕКТИВЫ (строки, начинающиеся с `using ` с колонки 0): `using (…)`-блоки
            // внутри методов (MemoryStream/Utf8JsonWriter) — НЕ директивы и не считаются.
            int usingDirectives = 0;

            foreach (string line in LinesOf (jsonCode)) {
                if (line.StartsWith ("using ", StringComparison.Ordinal))
                    usingDirectives++;
            }

            EqI (usingDirectives, 7,
                 "у слоя ровно семь using-директив: Collections.Generic, IO, Text, Text.Encodings.Web, Text.Json, NBTExplorer.Model, Substrate.Nbt");
            Check (jsonCode.Contains ("using NBTExplorer.Model;"), "слой работает с платформо-независимой моделью");
            Check (jsonCode.Contains ("using Substrate.Nbt;"), "слой работает с TagNode-канонами Substrate");
            Check (jsonCode.Contains ("using System.Text.Json;"), "сериализация — System.Text.Json (BCL net8.0/net8.0-android)");

            Check (jsonCode.Contains ("class NbtJsonLogic"), "объявлен `NbtJsonLogic`");
            Check (jsonCode.Contains ("public static string Serialize (TagNode tag)"), "подпись `Serialize (TagNode)`");
            Check (jsonCode.Contains ("public static string SerializeDocument (DataNode documentNode)"),
                   "подпись `SerializeDocument (DataNode)`");
            Check (jsonCode.Contains ("public static string ExportPathOf (string docPath)"),
                   "подпись `ExportPathOf (string)`");
            Check (jsonCode.Contains ("JsonExtension = \".json\""), "константа суффикса `.json`");
            Check (jsonCode.Contains ("IoError = \"io\"") && jsonCode.Contains ("NoneError = \"none\""),
                   "токены ошибки `io`/`none` объявлены в слое");

            // канон типов: все ветки диспетчера на месте (включая девиацию 1 — short/long массивы)
            Check (jsonCode.Contains ("TagType.TAG_BYTE_ARRAY") && jsonCode.Contains ("TagType.TAG_INT_ARRAY")
                   && jsonCode.Contains ("TagType.TAG_SHORT_ARRAY") && jsonCode.Contains ("TagType.TAG_LONG_ARRAY"),
                   "диспетчер покрывает ВСЕ четыре массивных типа (девиация 1: short/long — числовые)");
            Check (jsonCode.Contains ("TagType.TAG_COMPOUND") && jsonCode.Contains ("TagType.TAG_LIST")
                   && jsonCode.Contains ("TagType.TAG_STRING") && jsonCode.Contains ("TagType.TAG_FLOAT")
                   && jsonCode.Contains ("TagType.TAG_DOUBLE"),
                   "диспетчер покрывает compound/list/string/float/double");

            // Comments: отсылки к замеру канона и девиациям (текстовая дисциплина)
            Check (menuText != null && jsonText != null && jsonText.Contains ("JSONSerializer"),
                   "в комментариях NbtJsonLogic.cs есть отсылка к канону `JSONSerializer` (NBTUtil)");
            Check (jsonText.Contains ("МЁРТВЫЙ код") || jsonText.Contains ("МЕРТВЫЙ код"),
                   "в комментариях зафиксировано: base64-ветка NBTUtil — мёртвый код (замер)");
            Check (Regex.IsMatch (jsonText ?? "", @"[а-яА-Я]"), "комментарии слоя — на русском");

            // ---- (3) комментарии слоя NbtTreeMenuLogic: русские и со ссылками на модель ----
            Check (menuText.Contains ("NodeTreeController.cs:804-851"),
                   "в комментариях NbtTreeMenuLogic.cs есть отсылка к десктопному эталону");
            Check (menuText.Contains ("SelectChildren"), "в слое есть пункт `SelectChildren` (S16)");
            Check (Regex.IsMatch (menuText, @"[а-яА-Я]"), "комментарии NbtTreeMenuLogic.cs — на русском");

            // ---- (4) ПРОВОДКА S16 в MainActivity.cs ВЫПОЛНЕНА (активные проверки, числа ИЗ ЗАМЕРА) ----
            EqI (LinesOf (mainText ?? "").Length, MainActivityLines + 1,
                 "MainActivity.cs: строк " + Num (MainActivityLines) + " (эталон ПОСЛЕ проводки S20)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "MainActivity.cs")), MainActivityBytes,
                 "MainActivity.cs побайтовый размер " + Num (MainActivityBytes) + " B (эталон ПОСЛЕ проводки S20)");
            EqI (CountOccurrences (mainCode, "act_json"), MainActJson,
                 "ресурсная подпись `act_json` в MainActivity.cs РОВНО один раз (кнопка `JSON`)");
            Check (mainCode.Contains ("MakeAction (actions2, Resource.String.act_json"),
                 "кнопка `JSON` создана ТЕМ ЖЕ MakeAction во ВТОРОМ ряду (actions2)");
            EqI (CountOccurrences (mainCode, "DoJson ("), MainDoJson, "DoJson: определение + обработчик кнопки");
            EqI (CountOccurrences (mainCode, "JsonExportCore ("), MainJsonExportCore,
                 "JsonExportCore: определение + вызов из DoJson");
            EqI (CountOccurrences (mainCode, "CanJson"), MainCanJson,
                 "CanJson: поле ActionState + гейт CaptureActionState + ApplyActionState");
            EqI (CountOccurrences (mainCode, "_jsonAction"), MainJsonAction,
                 "_jsonAction: объявление + MakeAction + ApplyActionState + SetActionsEnabled");
            EqI (CountOccurrences (mainCode, "NbtJsonLogic"), MainJsonLogicRefs,
                 "обращений к чистому слою NbtJsonLogic в коде активности (NoneError/IoError/ExportPathOf/SerializeDocument)");
            EqI (CountOccurrences (mainCode, "File.WriteAllBytes"), MainWriteAllBytes,
                 "запись файла экспорта — File.WriteAllBytes РОВНО один раз (JsonExportCore)");
            EqI (CountOccurrences (mainCode, "ExportPathOf"), MainExportPathOf, "ExportPathOf: один вызов");
            EqI (CountOccurrences (mainCode, "SerializeDocument"), MainSerializeDocument, "SerializeDocument: один вызов");
            EqI (CountOccurrences (mainCode, "SelectChildrenCore ("), MainSelectChildrenCore,
                 "SelectChildrenCore: определение + вызов из диалога меню");
            EqI (CountOccurrences (mainCode, "MenuItem.SelectChildren"), MainSelectChildrenCase,
                 "case `MenuItem.SelectChildren` в диалоге меню — один");
            EqI (CountOccurrences (mainCode, "\"selectadd\""), MainSelectAddKind,
                 "\"selectadd\": было 2 (IsBatchKind + SelectCore) + вызов в SelectChildrenCore");
            EqI (CountOccurrences (mainCode, "SelectCore ("), MainSelectCoreCalls,
                 "SelectCore: определение + диспетчер nbte-act + вызов из SelectChildrenCore");
            EqI (CountOccurrences (mainCode, "NbtTreeMenuLogic"), MainLayerRefs,
                 "обращений к чистому слою NbtTreeMenuLogic в коде активности (было 16 + case S16)");
            Check (mainCode.Contains ("SelectCore (scope, \"selectadd\", child.NodePath)"),
                 "SelectChildrenCore вызывает SelectCore по child.NodePath (тот же core, что у скриптового selectadd:)");
            Check (mainCode.Contains ("node.Expand ()"),
                 "SelectChildrenCore раскрывает узел перед перечислением детей (рабочий поток)");
            Check (mainCode.Contains ("outcome.Rebuild = true"),
                 "пересборка дерева после выбора детей присутствует (Rebuild = true)");
            Check (mainCode.Contains ("state.CanJson = (doc != null)"),
                 "гейт CanJson = «документ открыт» (тот же, что CanSave)");

            // ---- (5) эталонные размеры изменённых и новых файлов ПОСЛЕ правок S16 ----
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtJsonLogic.cs")), JsonLogicBytes,
                 "NbtJsonLogic.cs побайтовый размер " + Num (JsonLogicBytes) + " B (эталон после S16)");
            EqI (LinesOf (jsonText ?? "").Length, JsonLogicLines + 1,
                 "NbtJsonLogic.cs: строк " + Num (JsonLogicLines) + " (эталон после S16)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtTreeMenuLogic.cs")), MenuBytes,
                 "NbtTreeMenuLogic.cs побайтовый размер " + Num (MenuBytes) + " B (эталон после S16)");
            EqI (LinesOf (menuText ?? "").Length, MenuLines + 1,
                 "NbtTreeMenuLogic.cs: строк " + Num (MenuLines) + " (эталон после S16)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtProbeLog.cs")), ProbeLogBytes,
                 "NbtProbeLog.cs побайтовый размер " + Num (ProbeLogBytes) + " B (эталон после добавления формата S16)");
            EqI (LinesOf (logText ?? "").Length, ProbeLogLines + 1,
                 "NbtProbeLog.cs: строк " + Num (ProbeLogLines) + " (эталон после добавления формата S16)");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "NbtEditScript.cs")), ScriptBytes,
                 "NbtEditScript.cs побайтовый размер " + Num (ScriptBytes) + " B (ЗАМОРОЖЕН: вид `selectchildren` не вводился)");
            EqI (LinesOf (scriptText ?? "").Length, ScriptLines + 1,
                 "NbtEditScript.cs: строк " + Num (ScriptLines) + " (ЗАМОРОЖЕН)");
            Check ((jsonText ?? "").Replace ("\r\n", "\n") == (jsonText ?? ""), "NbtJsonLogic.cs — только LF");
            Check ((menuText ?? "").Replace ("\r\n", "\n") == (menuText ?? ""), "NbtTreeMenuLogic.cs — только LF");
            Check ((logText ?? "").Replace ("\r\n", "\n") == (logText ?? ""), "NbtProbeLog.cs — только LF");
            Check ((mainText ?? "").Replace ("\r\n", "\n") == (mainText ?? ""), "MainActivity.cs — только LF");
            Check ((scriptText ?? "").Replace ("\r\n", "\n") == (scriptText ?? ""), "NbtEditScript.cs — только LF");

            // BOM нет (UTF-8 без BOM — требование спеки)
            Check (!ByteEquals (new UTF8Encoding (true).GetPreamble (), FirstThree (RepoPath ("NBTExplorer.Android", "NbtJsonLogic.cs"))),
                   "NbtJsonLogic.cs — без BOM");
            Check (!ByteEquals (new UTF8Encoding (true).GetPreamble (), FirstThree (RepoPath ("NBTExplorer.Android", "NbtTreeMenuLogic.cs"))),
                   "NbtTreeMenuLogic.cs — без BOM");

            // ---- (6) новый слой подключён к Android-проекту глобом SDK и пакетов нет ----
            Check (csproj.Contains ("ProjectReference Include=\"..\\NBTModel\\NBTModel.csproj\""),
                   "единственная зависимость Android-проекта — ProjectReference на NBTModel");
            EqI (CountOccurrences (csproj, "PackageReference"), 0, "в Android-проекте нет PackageReference (System.Text.Json — BCL)");
            Check (!csproj.Contains ("<Compile"), "Android-проект подключает .cs глобом SDK: NbtJsonLogic.cs входит в сборку без правки csproj");
            Check (File.Exists (RepoPath ("NBTExplorer.Android", "NbtJsonLogic.cs")),
                   "NbtJsonLogic.cs лежит в каталоге проекта (то есть входит в глоб SDK и в APK)");

            string probeCsproj = StripXmlComments (ReadSource (@"scripts\verify\s16probe\s16probe.csproj") ?? "");
            Check (probeCsproj.Contains ("NbtJsonLogic.cs"), "s16probe подключает NbtJsonLogic.cs (тот же исходник, что и APK)");
            Check (probeCsproj.Contains ("NbtTreeMenuLogic.cs"), "s16probe подключает NbtTreeMenuLogic.cs");
            Check (probeCsproj.Contains ("NbtProbeLog.cs"), "s16probe подключает NbtProbeLog.cs (настоящий печататель)");
            Check (probeCsproj.Contains ("NbtEditScript.cs"), "s16probe подключает NbtEditScript.cs (whitelist `nbte-act`)");
            EqI (CountOccurrences (probeCsproj, "PackageReference"), 0, "у зонда нет PackageReference");

            // ---- (7) strings.xml: подпись `JSON` добавлена (67 записей), текст пункта диалога
            //      «Select children» в ресурсах ОТСУТСТВУЕТ (канон — чистый слой, как у S13) ----
            string strings = ReadSource (@"NBTExplorer.Android\Resources\values\strings.xml");
            EqL (SizeOf (RepoPath ("NBTExplorer.Android", "Resources", "values", "strings.xml")), StringsBytes,
                 "strings.xml побайтовый размер " + Num (StringsBytes) + " B (эталон ПОСЛЕ проводки S20)");
            EqI (LinesOf (strings ?? "").Length, StringsLines + 1,
                 "strings.xml: строк " + Num (StringsLines) + " (эталон ПОСЛЕ проводки S20)");
            EqI (CountOccurrences (strings ?? "", "<string"), StringsRecords,
                 "в strings.xml ровно " + Num (StringsRecords) + " записей (эталон ПОСЛЕ S20: 69 прежних + `act_refresh`)");
            EqI (CountOccurrences (strings ?? "", "name=\"act_json\""), 1, "ключ `act_json` объявлен РОВНО один раз");
            Match jsonRecord = Regex.Match (strings ?? "", "<string\\s+name=\"act_json\">([^<]*)</string>");
            Check (jsonRecord.Success, "запись `act_json` разобрана из ресурсов");

            if (jsonRecord.Success)
                EqS (jsonRecord.Groups[1].Value, "JSON", "`act_json` = ровно `JSON` (контракт смока `text=`)");

            EqI (CountOccurrences (strings ?? "", ">Select children<"), 0,
                 "значение диалога `Select children` в strings.xml ОТСУТСТВУЕТ (канон — NbtTreeMenuLogic.ItemText)");

            // прежние подписи не затронуты
            Check (strings != null && strings.Contains (">Menu<") && strings.Contains (">Undo<")
                   && strings.Contains (">Save<") && strings.Contains (">Done<"),
                   "прежние подписи (Menu/Undo/Save/Done) в ресурсах на месте");
            Check ((strings ?? "").Replace ("\r\n", "\n") == (strings ?? ""), "strings.xml — только LF");
        }

        private static byte[] FirstThree (string path)
        {
            if (!File.Exists (path))
                return new byte[3];

            byte[] all = File.ReadAllBytes (path);

            if (all.Length < 3)
                return all;

            return new byte[] { all[0], all[1], all[2] };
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

        // ============================================================
        //  СЕКЦИЯ 7. артефакты модели (модель не менялась)
        // ============================================================

        private static void BuildArtifactChecks ()
        {
            Console.WriteLine ("--- 7. эталонные sha256 NBTModel.dll (модель не менялась) + канон-источники NBTUtil ----");

            string relPath = RepoPath (ModelReleaseRel);
            string dbgPath = RepoPath (ModelDebugRel);

            EqS (Sha256Shared (relPath), ModelReleaseSha, "NBTModel.dll (net8.0, Release) совпал с эталоном report.md §5");
            EqL (SizeOf (relPath), ModelReleaseSize, "NBTModel.dll Release: размер 61 440 B");
            EqS (Sha256Shared (dbgPath), ModelDebugSha, "NBTModel.dll (net8.0, Debug) совпал с эталоном report.md §5");
            EqL (SizeOf (dbgPath), ModelDebugSize, "NBTModel.dll Debug: размер 70 144 B");

            string modelCsproj = ReadSource (@"NBTModel\NBTModel.csproj");
            Check (modelCsproj != null && modelCsproj.Contains ("net8.0;net8.0-android"),
                   "NBTModel.csproj не тронут: тот же двухflavor'ный TFM");

            // ---- канон-источники не тронуты (на них опирается замер) ----
            string jsonSerializer = ReadSource (@"Substrate\Source\Nbt\JSONSerializer.cs");
            Check (jsonSerializer != null && jsonSerializer.Contains ("Convert.ToBase64String"),
                   "Substrate JSONSerializer.cs не тронут: мёртвая base64-ветка SerializeScaler на месте (канон-источник)");
            Check (jsonSerializer != null && !jsonSerializer.Contains ("TAG_SHORT_ARRAY")
                   && !jsonSerializer.Contains ("TAG_LONG_ARRAY"),
                   "Substrate JSONSerializer.cs: кейсов TAG_Short_Array/TAG_Long_Array в SerializeScaler НЕТ (легаси-дефект канона — источник девиации 1)");

            string jsonOp = ReadSource (@"NBTUtil\Ops\JsonOperation.cs");
            Check (jsonOp != null && jsonOp.Contains ("JSONSerializer.Serialize"),
                   "NBTUtil JsonOperation.cs не тронут: вызывает JSONSerializer.Serialize (канон-источник)");

            string dataNode = ReadSource (@"NBTModel\Data\Nodes\DataNode.cs");
            string tagNode = ReadSource (@"NBTModel\Data\Nodes\TagDataNode.cs");
            string controller = ReadSource (@"NBTExplorer\Controllers\NodeTreeController.cs");

            EqI (LinesOf (dataNode ?? "").Length, 412 + 1, "DataNode.cs: строк 412 (модель не менялась)");
            EqI (LinesOf (tagNode ?? "").Length, 465 + 1, "TagDataNode.cs: строк 465 (модель не менялась)");
            Check (controller != null && controller.Contains ("BuildNodeContextMenu"),
                   "десктопный эталон `BuildNodeContextMenu` на месте (NodeTreeController.cs:804-851)");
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

            EqS (Sha256 (levelPath), levelShaBefore, "level.dat ПОСЛЕ прогона не изменился (все мутации — копии в .tmp\\s16work)");
            EqS (Sha256 (levelPath), LevelSha, "level.dat по-прежнему совпадает с манифестом Tests\\Fixtures\\FIXTURES.md");
            EqL (SizeOf (levelPath), 1140L, "level.dat: размер 1 140 B (эталон манифеста)");
            EqS (Sha256 (regionPath), regionShaBefore, "r.0.0.mca ПОСЛЕ прогона не изменился");
            EqS (Sha256 (regionPath), RegionSha, "r.0.0.mca по-прежнему совпадает с манифестом");
            EqL (SizeOf (regionPath), 151552L, "r.0.0.mca: размер 151 552 B (эталон манифеста)");
            Check ((_workDir ?? "").Contains (Path.Combine (".tmp", "s16work")),
                   "временный каталог прогона лежит в .tmp\\s16work: " + _workDir);
        }

        // ============================================================
        //  Main
        // ============================================================

        private static int Main ()
        {
            _repoRoot = FindRepoRoot ();
            _workDir = Path.Combine (_repoRoot, ".tmp", "s16work", "run-" + Num (DateTime.Now.Ticks));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s16probe: JSON-экспорт документа (NbtJsonLogic + NBTE-JSON) + пункт меню «Select children» (NbtTreeMenuLogic + проводка)");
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

            ScalarCanonChecks ();
            LevelRoundTripChecks ();
            MenuConfigChecks ();
            JsonFormatChecks ();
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