using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer;
using NBTExplorer.Android;
using NBTExplorer.Model;
using NBTExplorer.Model.Search;
using Substrate.Nbt;

namespace S9Probe
{
    // Headless-проверка чистого слоя поиска/замены Android-приложения
    // (NBTExplorer.Android\NbtSearchLogic.cs + NbtEditLogic.cs + NbtProbeLog.cs — все подключены через
    // <Compile Include>, то есть проверяется ТОТ ЖЕ исходник, что собирается в APK).
    // Эталон семантики: NBTModel\Search\SearchRule.cs, NBTModel\Search\SearchWorker.cs,
    // NBTExplorer\Windows\FindReplace.cs:328-355, NBTExplorer\Controllers\RuleTreeController.cs.
    // Формат вывода: `OK   <проверка>` / `FAIL <проверка>`, итог `Проверок: <N>, провалено: <M>` и
    // `RESULT: OK` либо `RESULT: FAIL (n)`; код возврата = n.
    //
    // ФИКСТУРЫ НЕ ПОРТЯТСЯ: все мутации выполняются только копиями во временном каталоге
    // <repo>\.tmp\s9work\…, а sha256 исходных фикстур сверяется ДО и ПОСЛЕ прогона.
    internal static class Program
    {
        private static int _checks;
        private static int _failed;

        private static string _repoRoot;
        private static string _workDir;

        // эталонные sha256 и размеры из манифеста Tests\Fixtures\FIXTURES.md
        private const string LevelSha = "4858C101B70065BE3BE67268F3EA43BA2CBBAC25961119D741AF59F0CB7D3B57";
        private const string RegionSha = "0B26A4BDBFC22BB09328E009D2C48CD6458482B03035C507959C78E958B75E3D";

        private const string LevelRel = "1_8_3-survival/level.dat";
        private const string RegionRel = "1_7_10-survival/region/r.0.0.mca";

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

        private static void Eq (object actual, object expected, string what)
        {
            bool same = (actual == null) ? expected == null : actual.Equals (expected);
            Check (same, what + "  [ожидалось=" + Show (expected) + " факт=" + Show (actual) + "]");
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

        private static string Num (double v)
        {
            return v.ToString ("R", CultureInfo.InvariantCulture);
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

        private static void ExpandAll (DataNode node)
        {
            node.Expand ();
            foreach (DataNode child in node.Nodes)
                ExpandAll (child);
        }

        // Индексатор у `DataNodeCollection` — явная реализация IList<DataNode> (DataNodeCollection.cs:62),
        // поэтому обращаться к детям по индексу можно только через интерфейс.
        private static DataNode ChildAt (DataNode parent, int index)
        {
            if (parent == null)
                return null;

            IList<DataNode> list = parent.Nodes;
            return (index >= 0 && index < list.Count) ? list[index] : null;
        }

        // Семантика `NbtDocumentOpener.ResolveTagsRoot`: единственный compound-ребёнок файла — `Data`,
        // и именно его дети считаются корнем тегов.
        private static DataNode TagsRoot (DataNode doc)
        {
            doc.Expand ();
            if (doc.Nodes.Count == 1) {
                TagCompoundDataNode only = ChildAt (doc, 0) as TagCompoundDataNode;
                if (only != null)
                    return only;
            }

            return doc;
        }

        private static TagCompoundDataNode ChildCompound (DataNode parent, string name)
        {
            parent.Expand ();
            foreach (DataNode child in parent.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null || tag.NodeName != name)
                    continue;

                return child as TagCompoundDataNode;
            }

            return null;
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

        // Динамический обзор children-тегов контейнера (имена и значения берутся из дампа, не вслепую).
        private static Dictionary<string, TagType> ChildTypes (TagCompoundDataNode c)
        {
            c.Expand ();

            Dictionary<string, TagType> map = new Dictionary<string, TagType> ();
            foreach (DataNode child in c.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null || tag.Tag == null)
                    continue;

                map[tag.NodeName] = tag.Tag.GetTagType ();
            }

            return map;
        }

        private static string Histogram (Dictionary<string, TagType> types)
        {
            Dictionary<string, int> h = new Dictionary<string, int> ();
            foreach (KeyValuePair<string, TagType> kvp in types) {
                string k = kvp.Value.ToString ();
                h[k] = h.ContainsKey (k) ? h[k] + 1 : 1;
            }

            List<string> parts = new List<string> ();
            foreach (KeyValuePair<string, int> kvp in h)
                parts.Add (kvp.Key + "=" + Num (kvp.Value));

            parts.Sort (StringComparer.Ordinal);
            return string.Join (" ", parts.ToArray ());
        }

        private static long LongOf (TagCompoundDataNode c, string name)
        {
            TagNode t = c.NamedTagContainer.GetTagNode (name);
            return (t == null) ? long.MinValue : t.ToTagLong ();
        }

        private static double DoubleOf (TagCompoundDataNode c, string name)
        {
            TagNode t = c.NamedTagContainer.GetTagNode (name);
            return (t == null) ? double.NaN : t.ToTagDouble ();
        }

        private static string StringOf (TagCompoundDataNode c, string name)
        {
            TagNode t = c.NamedTagContainer.GetTagNode (name);
            return (t == null) ? null : t.ToTagString ().Data;
        }

        // Канонический дамп поддерева: `путь|TAG_X|NodeDisplay`. Им и сверяют «файл не изменился /
        // изменился» и наличие тега в перечитанном файле.
        private static void DumpInto (DataNode node, List<string> lines)
        {
            node.Expand ();

            foreach (DataNode child in node.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null)
                    continue;

                string type = (tag.Tag != null) ? tag.Tag.GetTagType ().ToString () : "-";
                lines.Add (NbtSearchLogic.SafeNodePath (child) + "|" + type + "|" + NbtEditLogic.SafeDisplay (child));
                DumpInto (child, lines);
            }
        }

        private static List<string> DumpTags (DataNode node)
        {
            List<string> lines = new List<string> ();
            DumpInto (node, lines);
            return lines;
        }

        private static bool DumpHas (List<string> dump, string needle)
        {
            foreach (string line in dump)
                if (line.Contains (needle))
                    return true;

            return false;
        }

        private static int CountDumpLines (List<string> dump, string needle)
        {
            int n = 0;
            foreach (string line in dump)
                if (line.Contains (needle))
                    n++;

            return n;
        }

        private static int CountTagNodes (DataNode node)
        {
            int n = 0;
            node.Expand ();
            foreach (DataNode child in node.Nodes) {
                if (child is TagDataNode)
                    n++;
                n += CountTagNodes (child);
            }

            return n;
        }

        private static int CountNamed (DataNode node, string name)
        {
            int n = 0;
            node.Expand ();
            foreach (DataNode child in node.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag != null && tag.NodeName == name)
                    n++;
                n += CountNamed (child, name);
            }

            return n;
        }

        // Сколько узловSearchWorker вообще может открыть: только TagDataNode с ненулевым
        // NodeName/NodeDisplay (TestNode в SearchWorker.cs:54-75 при null-значении поля не матчится).
        private static int CountNonNull (DataNode node, bool byName)
        {
            int n = 0;
            node.Expand ();
            foreach (DataNode child in node.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag != null) {
                    string v;
                    if (byName) {
                        v = tag.NodeName;
                    } else {
                        try {
                            v = tag.NodeDisplay;
                        } catch (Exception) {
                            v = null;
                        }
                    }

                    if (v != null)
                        n++;
                }

                n += CountNonNull (child, byName);
            }

            return n;
        }

        private static int CountNameContains (DataNode node, string token)
        {
            int n = 0;
            node.Expand ();
            foreach (DataNode child in node.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag != null && tag.NodeName != null
                    && CultureInfo.InvariantCulture.CompareInfo.IndexOf (tag.NodeName, token, CompareOptions.IgnoreCase) >= 0)
                    n++;
                n += CountNameContains (child, token);
            }

            return n;
        }

        // ------------------------------------------------------------------
        //  1. Грамматика выражений правил: позитивы
        // ------------------------------------------------------------------

        private static bool IndicesContinuous (List<NbtRuleRow> rows)
        {
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Index != i)
                    return false;

            return true;
        }

        private static void ParseGood (string expr, string canonical, int leaves, int groups, int maxDepth)
        {
            string tag = "правила '" + expr + "'";

            RootRule root;
            string error;
            bool ok = NbtSearchLogic.TryParseRules (expr, out root, out error);

            Check (ok, tag + " → разбор успешен" + (ok ? "" : "  [error=" + Show (error) + "]"));
            if (!ok) {
                Check (false, tag + " → канонический текст");
                Check (false, tag + " → leaves/groups/maxdepth");
                Check (false, tag + " → форма дерева и round-trip");
                return;
            }

            Eq (NbtSearchLogic.FormatRules (root), canonical, tag + " → канонический текст");
            Eq (NbtSearchLogic.CountLeaves (root) + "/" + NbtSearchLogic.CountGroups (root) + "/" + NbtSearchLogic.MaxDepth (root),
                Num (leaves) + "/" + Num (groups) + "/" + Num (maxDepth), tag + " → leaves/groups/maxdepth");

            List<NbtRuleRow> rows = NbtSearchLogic.FlattenRules (root);
            Check (rows.Count == leaves + groups && IndicesContinuous (rows),
                   tag + " → строк " + Num (leaves + groups) + ", индексы 0.." + Num (rows.Count - 1)
                   + " непрерывны (факт строк=" + Num (rows.Count) + ")");

            RootRule again;
            string err2;
            bool ok2 = NbtSearchLogic.TryParseRules (NbtSearchLogic.FormatRules (root), out again, out err2);
            Check (ok2, tag + " → повторный разбор канонического текста" + (ok2 ? "" : "  [error=" + Show (err2) + "]"));
            Eq (ok2 ? NbtSearchLogic.FormatRules (again) : null, canonical, tag + " → round-trip канонического текста стабилен");
        }

        private static void GrammarPositiveChecks ()
        {
            Console.WriteLine ("--- грамматика выражений правил: позитивы (грамматика в шапке NbtSearchLogic.cs) ---");

            // базовые leaf-правила всех видов и операторов
            ParseGood ("all(int:Difficulty=7)", "all(int:Difficulty=7)", 1, 1, 1);
            ParseGood ("any(byte:allowCommands=0,string:GameType!contains\"hard\")",
                       "all(any(byte:allowCommands=0,string:GameType!contains\"hard\"))", 2, 2, 2);
            ParseGood ("all(*:Id=2)", "all(wildcard:Id=2)", 1, 1, 1);
            ParseGood ("all(any(int:Difficulty=7,byte:allowCommands=0),string:Name=\"1.8.3\")",
                       "all(any(int:Difficulty=7,byte:allowCommands=0),string:Name=\"1.8.3\")", 3, 2, 2);
            ParseGood ("all(byte:b=1,short:s=2,long:l=3,float:f=1.5,double:d=2.5)",
                       "all(byte:b=1,short:s=2,long:l=3,float:f=1.5,double:d=2.5)", 5, 1, 1);
            // словесные операторы пишутся с разделителем-пробелом, а `!contains` — слитно (после `!`
            // пробел не нужен и в канонической форме он исчезает)
            ParseGood ("all(string:a starts\"x\",string:b ends\"z\",string:c contains\"q\",string:d !contains\"w\",string:e!=\"v\",string:g any)",
                       "all(string:a starts\"x\",string:b ends\"z\",string:c contains\"q\",string:d!contains\"w\",string:e!=\"v\",string:g any)", 6, 1, 1);

            // регистр литералов, пробелы, верхнеуровневый ruleset
            ParseGood ("ALL(INT:Difficulty=7)", "all(int:Difficulty=7)", 1, 1, 1);
            ParseGood ("Any(Int:Difficulty=7)", "all(any(int:Difficulty=7))", 1, 2, 2);
            ParseGood ("all( int:a=1 , byte:b=2 )", "all(int:a=1,byte:b=2)", 2, 1, 1);
            ParseGood ("int:a=1,byte:b=2", "all(int:a=1,byte:b=2)", 2, 1, 1);
            ParseGood ("  all(int:a=1)  ", "all(int:a=1)", 1, 1, 1);

            // пустые группы (легаси-семантика: all() истинно, any() ложно) и вложенность
            ParseGood ("all()", "all()", 0, 1, 0);
            ParseGood ("any()", "all(any())", 0, 2, 1);
            ParseGood ("all(all(),any())", "all(all(),any())", 0, 3, 1);
            ParseGood ("all(all(any(int:a=1),int:b=2),int:c=3)", "all(all(any(int:a=1),int:b=2),int:c=3)", 3, 3, 3);

            // оператор ANY без значения, квотирование, экспонента и границы long
            ParseGood ("int:Difficulty any", "all(int:Difficulty any)", 1, 1, 1);
            ParseGood ("wildcard:q any", "all(wildcard:q any)", 1, 1, 1);
            ParseGood ("int:\"Na me\"=1", "all(int:\"Na me\"=1)", 1, 1, 1);
            ParseGood ("float:f=-2.5e-3", "all(float:f=-0.0025)", 1, 1, 1);
            ParseGood ("long:l=-9223372036854775808", "all(long:l=-9223372036854775808)", 1, 1, 1);
            ParseGood ("all(*:Name=\"1,5\")", "all(wildcard:Name=\"1,5\")", 1, 1, 1);
            ParseGood ("string:LevelName=\"1.8.3-survival\"", "all(string:LevelName=\"1.8.3-survival\")", 1, 1, 1);

            // ДИАПАЗОН НЕ ПРОВЕРЯЕТСЯ парсером: leaf-значение хранится long-ом (десктопный
            // ValueRuleForm тоже не проверяет диапазон байта — факт перенесён и проверен матчингом).
            ParseGood ("all(byte:b=256)", "all(byte:b=256)", 1, 1, 1);

            // WildcardRule.Value хранится строкой: нечисловое значение для wildcard — НЕ ошибка
            // разбора (легаси разбирает его внутри Matches и глотает исключение).
            ParseGood ("all(wildcard:x=abc)", "all(wildcard:x=abc)", 1, 1, 1);

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  2. Грамматика: негативы с точными текстами ошибок
        // ------------------------------------------------------------------

        private static void ParseBad (string expr, string expectedError, string what)
        {
            RootRule root;
            string error;
            bool ok = NbtSearchLogic.TryParseRules (expr, out root, out error);

            Check (!ok, what + " → отвергнуто" + (ok ? "  [факт: разбор успешен]" : ""));
            Eq (error, expectedError, what + " → точный текст ошибки");
            Check (root == null, what + " → root == null при отказе");
        }

        private static void GrammarNegativeChecks ()
        {
            Console.WriteLine ("--- грамматика выражений правил: негативы (тексты ошибок — константы и тексты парсера) ---");

            ParseBad (null, NbtSearchLogic.ErrorEmptyExpression, "null вместо выражения");
            ParseBad ("", NbtSearchLogic.ErrorEmptyExpression, "пустое выражение");
            ParseBad ("   ", NbtSearchLogic.ErrorEmptyExpression, "выражение из одних пробелов");
            ParseBad ("all(int:a=1", "missing ')' in rule expression", "незакрытая скобка группы");
            ParseBad ("all(int:a=1))", "unexpected ')' in rule expression", "лишняя ')' после группы");
            ParseBad (")", "missing rule in rule expression", "одна ')' как всё выражение");
            ParseBad ("int:a=1 extra", "unexpected text in rule expression: extra", "мусор после правила");
            ParseBad ("double:a=1 5", "unexpected text in rule expression: 5", "значение разорвано пробелом");
            ParseBad ("string:a>1", "unsupported operator for string: >", "оператор '>' у string-правила");
            ParseBad ("string:a equals\"x\"", "unsupported operator for string: equals", "несуществующий оператор у string-правила");
            ParseBad ("int:a contains\"x\"", "unsupported operator for numeric: contains", "'contains' у int-правила");
            ParseBad ("byte:a starts\"x\"", "unsupported operator for numeric: starts", "'starts' у byte-правила");
            ParseBad ("*:a>1", "unsupported operator for wildcard: >", "'>' у wildcard-правила");
            ParseBad ("all(wildcard:LevelName=\"не-то\" any)", "expected ',' or ')' in rule expression", "значение раньше оператора синтаксически невозможно");
            ParseBad ("banana:x=1", "unknown rule kind: banana", "неизвестный вид тега 'banana'");
            // РАЗНЫЕ тексты: парсер говорит «missing rule name»/«missing rule value», а фабрика
            // правил — «rule missing name»/«rule missing value» (константы). Оба случая реальны.
            ParseBad ("int:=1", "missing rule name", "пустое имя тега (отказ токенизации имени)");
            ParseBad ("int:", "missing rule name", "вид без имени и значения");
            ParseBad ("int:\"\"=1", NbtSearchLogic.ErrorMissingName, "квотированное пустое имя '' → отказ фабрики правил");
            ParseBad ("int:a~1", "missing operator in rule", "нет оператора");
            ParseBad ("int:a=(x)", "missing rule value", "значение начинается с '(' (отказ токенизации значения)");
            ParseBad ("int:a=", NbtSearchLogic.ErrorMissingValue, "пустое значение при операторе '='");
            ParseBad ("int:a!=", NbtSearchLogic.ErrorMissingValue, "пустое значение при операторе '!='");
            ParseBad ("string:a contains", NbtSearchLogic.ErrorMissingValue, "пустое значение при 'contains'");
            ParseBad ("all(int:a=,byte:b=1)", NbtSearchLogic.ErrorMissingValue, "пустое значение внутри группы");
            ParseBad ("int:a=1;save", NbtSearchLogic.ErrorSemicolon, "символ ';' внутри выражения");
            ParseBad ("all(int:a=1;byte:b=2)", NbtSearchLogic.ErrorSemicolon, "символ ';' внутри группы");
            ParseBad ("string:a=\"x:y", "unterminated quoted text in rule expression", "двоеточие в незакрытой кавычке (значение)");
            ParseBad ("int:\"a:b=1", "unterminated quoted text in rule expression", "двоеточие в незакрытой кавычке (имя)");
            ParseBad ("all(int:a=1,)", "missing rule in rule expression", "пустой элемент ',)' в конце группы");
            ParseBad ("all(,int:a=1)", "missing rule in rule expression", "пустой элемент в начале группы");
            ParseBad ("int:a=1,int:b=2,)", "missing rule in rule expression", "пустой элемент верхнеуровневого ruleset");
            ParseBad ("int:a=1.5", NbtSearchLogic.ErrorBadNumber, "дробное значение int-правила");
            ParseBad ("float:a=abc", NbtSearchLogic.ErrorBadNumber, "буквенное значение float-правила");
            ParseBad ("float:a=\"1,5\"", NbtSearchLogic.ErrorBadNumber, "значение '1,5' в float-правиле (инвариантная культура, без AllowThousands)");
            ParseBad ("int:a=\"1,5\"", NbtSearchLogic.ErrorBadNumber, "значение '1,5' в int-правиле (инвариантная культура)");
            ParseBad ("double:a=\"1 000\"", NbtSearchLogic.ErrorBadNumber, "значение с пробелом-группой в double-правиле");
            ParseBad ("frobnicate(int:a=1)", "unknown rule group: frobnicate", "неизвестная группа правил");
            ParseBad ("list:x=1", NbtSearchLogic.ErrorUnsupportedRuleType (TagType.TAG_LIST), "правило по TAG_List");
            ParseBad ("compound:x=1", NbtSearchLogic.ErrorUnsupportedRuleType (TagType.TAG_COMPOUND), "правило по TAG_Compound");
            ParseBad ("bytearray:x any", NbtSearchLogic.ErrorUnsupportedRuleType (TagType.TAG_BYTE_ARRAY), "правило по TAG_Byte_Array");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  3. Форматирование/разбор: round-trip, токены, RuleDisplay против NodeDisplay модели
        // ------------------------------------------------------------------

        private static void FormatRoundTripChecks ()
        {
            Console.WriteLine ("--- round-trip и токены форматирования ---");

            RootRule root;
            string error;

            Check (NbtSearchLogic.RuleKindTokens.Length == 8, "RuleKindTokens: ровно 8 видов");
            Check (NbtSearchLogic.NumericOpTokens.Length == 5 && NbtSearchLogic.StringOpTokens.Length == 7
                   && NbtSearchLogic.WildcardOpTokens.Length == 3, "таблицы токенов операторов: 5/7/3");

            TagType kind;
            Check (NbtSearchLogic.TryKindToken ("Int", out kind) && kind == TagType.TAG_INT, "TryKindToken('Int') → TAG_INT (регистронезависимо)");
            Check (NbtSearchLogic.TryKindToken ("byte_array", out kind) && kind == TagType.TAG_BYTE_ARRAY, "TryKindToken('byte_array') → TAG_BYTE_ARRAY");
            Check (!NbtSearchLogic.TryKindToken ("banana", out kind), "TryKindToken('banana') → false");
            Check (!NbtSearchLogic.TryKindToken (null, out kind), "TryKindToken(null) → false");

            NumericOperator nop;
            Check (NbtSearchLogic.TryParseNumericOp ("ANY", out nop) && nop == NumericOperator.Any, "TryParseNumericOp('ANY') → Any");
            Check (NbtSearchLogic.TryParseNumericOp (">", out nop) && nop == NumericOperator.GreaterThan, "TryParseNumericOp('>') → GreaterThan");
            Check (!NbtSearchLogic.TryParseNumericOp ("contains", out nop), "TryParseNumericOp('contains') → false");

            StringOperator sop;
            Check (NbtSearchLogic.TryParseStringOp ("!CONTAINS", out sop) && sop == StringOperator.NotContains, "TryParseStringOp('!CONTAINS') → NotContains");
            Check (!NbtSearchLogic.TryParseStringOp (">", out sop), "TryParseStringOp('>') → false");

            WildcardOperator wop;
            Check (NbtSearchLogic.TryParseWildcardOp ("Any", out wop) && wop == WildcardOperator.Any, "TryParseWildcardOp('Any') → Any");
            Check (!NbtSearchLogic.TryParseWildcardOp ("starts", out wop), "TryParseWildcardOp('starts') → false");

            // Наши токены — строчные, модельные (NodeDisplay) — свои; переносится как факт.
            Eq (NbtSearchLogic.NumericOpToken (NumericOperator.Any), "any",
                "наш токен ANY — 'any' (модельный — " + Show (SearchRule.NumericOpStrings[NumericOperator.Any]) + ")");
            Eq (NbtSearchLogic.StringOpToken (StringOperator.NotContains), "!contains",
                "наш токен NotContains — '!contains' (модельный — " + Show (SearchRule.StringOpStrings[StringOperator.NotContains]) + ")");
            Eq (SearchRule.StringOpStrings[StringOperator.StartsWith], "Begins With", "эталон StartsWith из SearchRule.cs — 'Begins With'");
            Eq (SearchRule.WildcardOpStrings[WildcardOperator.NotEquals], "!=", "эталон Wildcard NotEquals из SearchRule.cs — '!='");

            Eq (NbtSearchLogic.FormatToken (""), "\"\"", "FormatToken('') → кавычки (пустой токен квотируется)");
            Eq (NbtSearchLogic.FormatToken ("Difficulty"), "Difficulty", "FormatToken обычного имени — без кавычек");
            Eq (NbtSearchLogic.FormatToken ("a b"), "\"a b\"", "FormatToken имени с пробелом — в кавычках");
            Eq (NbtSearchLogic.FormatToken ("1,5"), "\"1,5\"", "FormatToken значения с ',' — в кавычках");
            Eq (NbtSearchLogic.FormatToken ("a\"b"), "\"a\"\"b\"", "FormatToken: кавычка внутри удваивается");

            Check (NbtSearchLogic.TryParseRules ("string:a=\"x\"\"y\"", out root, out error) && root != null,
                   "разбор значения с удвоенной кавычкой 'string:a=\"x\"\"y\"'");
            if (root != null) {
                List<NbtRuleRow> rows = NbtSearchLogic.FlattenRules (root);
                StringTagRule leaf = (rows.Count == 2) ? rows[1].Rule as StringTagRule : null;
                Check (leaf != null && leaf.Value == "x\"y", "удвоенная кавычка разобрана как одна (значение = x\"y)");
                Eq (NbtSearchLogic.FormatRules (root), "all(string:a=\"x\"\"y\")", "обратное квотирование значения с кавычкой");
            }

            // Канонический текст — фиксированная точка парсера: повторный разбор даёт тот же текст.
            string[] exprs = new string[] {
                "all(int:Difficulty=7)",
                "all(any(byte:allowCommands=0,string:GameType!contains\"hard\"))",
                "all(wildcard:Id=2)",
                "all(string:a starts\"x\",string:g any)",
                "all()",
                "all(any())",
                "all(all(any(int:a=1),int:b=2),int:c=3)",
                "all(int:a=1,byte:b=2)",
                "all(int:\"Na me\"=1)",
                "all(float:f=-0.0025)",
                "all(wildcard:Name=\"1,5\")",
                "all(long:l=-9223372036854775808)",
            };

            foreach (string expr in exprs) {
                bool first = NbtSearchLogic.TryParseRules (expr, out root, out error);
                string c1 = first ? NbtSearchLogic.FormatRules (root) : null;

                RootRule r2;
                bool second = NbtSearchLogic.TryParseRules (c1, out r2, out error);
                string c2 = second ? NbtSearchLogic.FormatRules (r2) : null;

                Check (first && second && c1 == expr, "канонический текст '" + expr + "' — фиксированная точка разбора");
                Eq (c2, c1, "round-trip стабилен на второй итерации '" + expr + "'");
            }

            Console.WriteLine ();
        }

        private static void RuleDisplayChecks ()
        {
            Console.WriteLine ("--- RuleDisplay == SearchRule.NodeDisplay модели (эталон NBTModel\\Search\\SearchRule.cs) ---");

            CultureInfo saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;   // NodeDisplay float/double зависит от культуры (легаси)
            try {
                ByteTagRule b = new ByteTagRule (); b.Name = "Difficulty"; b.Value = 2; b.Operator = NumericOperator.Equals;
                Eq (NbtSearchLogic.RuleDisplay (b), "Difficulty = 2", "ByteTagRule = → 'Difficulty = 2' (SearchRule.cs:165)");
                Eq (NbtSearchLogic.RuleDisplay (b), b.NodeDisplay, "RuleDisplay == NodeDisplay (byte)");

                ShortTagRule sh = new ShortTagRule (); sh.Name = "Health"; sh.Value = 20; sh.Operator = NumericOperator.NotEquals;
                Eq (NbtSearchLogic.RuleDisplay (sh), "Health != 20", "ShortTagRule != → 'Health != 20'");
                Eq (NbtSearchLogic.RuleDisplay (sh), sh.NodeDisplay, "RuleDisplay == NodeDisplay (short)");

                IntTagRule i = new IntTagRule (); i.Name = "version"; i.Value = 19133; i.Operator = NumericOperator.GreaterThan;
                Eq (NbtSearchLogic.RuleDisplay (i), "version > 19133", "IntTagRule > → 'version > 19133'");

                LongTagRule l = new LongTagRule (); l.Name = "DayTime"; l.Value = 717; l.Operator = NumericOperator.LessThan;
                Eq (NbtSearchLogic.RuleDisplay (l), "DayTime < 717", "LongTagRule < → 'DayTime < 717'");

                LongTagRule la = new LongTagRule (); la.Name = "LastPlayed"; la.Operator = NumericOperator.Any;
                Eq (NbtSearchLogic.RuleDisplay (la), "LastPlayed ANY ", "Numeric ANY → 'LastPlayed ANY ' (легаси-хвостовой пробел, SearchRule.cs:165)");

                FloatTagRule f = new FloatTagRule (); f.Name = "FallDistance"; f.Value = 1.5; f.Operator = NumericOperator.Equals;
                Eq (NbtSearchLogic.RuleDisplay (f), "FallDistance = 1.5", "FloatTagRule = → 'FallDistance = 1.5' при invariant");

                DoubleTagRule d = new DoubleTagRule (); d.Name = "BorderSize"; d.Value = 60000000; d.Operator = NumericOperator.Equals;
                Eq (NbtSearchLogic.RuleDisplay (d), "BorderSize = 60000000", "DoubleTagRule = → 'BorderSize = 60000000'");

                StringTagRule s = new StringTagRule (); s.Name = "LevelName"; s.Value = "hard"; s.Operator = StringOperator.Contains;
                Eq (NbtSearchLogic.RuleDisplay (s), "LevelName Contains \"hard\"", "StringTagRule Contains → 'LevelName Contains \"hard\"' (SearchRule.cs:280)");
                Eq (NbtSearchLogic.RuleDisplay (s), s.NodeDisplay, "RuleDisplay == NodeDisplay (string)");

                StringTagRule sn = new StringTagRule (); sn.Name = "LevelName"; sn.Value = "hard"; sn.Operator = StringOperator.NotContains;
                Eq (NbtSearchLogic.RuleDisplay (sn), "LevelName Does not Contain \"hard\"", "StringTagRule NotContains → 'Does not Contain'");

                StringTagRule sb = new StringTagRule (); sb.Name = "LevelName"; sb.Value = "1.8"; sb.Operator = StringOperator.StartsWith;
                Eq (NbtSearchLogic.RuleDisplay (sb), "LevelName Begins With \"1.8\"", "StringTagRule StartsWith → 'Begins With'");

                StringTagRule se = new StringTagRule (); se.Name = "LevelName"; se.Value = "val"; se.Operator = StringOperator.EndsWith;
                Eq (NbtSearchLogic.RuleDisplay (se), "LevelName Ends With \"val\"", "StringTagRule EndsWith → 'Ends With'");

                StringTagRule sa = new StringTagRule (); sa.Name = "LevelName"; sa.Operator = StringOperator.Any;
                Eq (NbtSearchLogic.RuleDisplay (sa), "LevelName ANY ", "String ANY → 'LevelName ANY ' (хвостовой пробел легаси-формата)");

                WildcardRule w = new WildcardRule (); w.Name = "Id"; w.Value = "2"; w.Operator = WildcardOperator.Equals;
                Eq (NbtSearchLogic.RuleDisplay (w), "Id = 2", "WildcardRule = → 'Id = 2' (SearchRule.cs:337)");
                Eq (NbtSearchLogic.RuleDisplay (w), w.NodeDisplay, "RuleDisplay == NodeDisplay (wildcard)");

                WildcardRule w2 = new WildcardRule (); w2.Name = "Id"; w2.Value = "2"; w2.Operator = WildcardOperator.NotEquals;
                Eq (NbtSearchLogic.RuleDisplay (w2), "Id != 2", "WildcardRule != → 'Id != 2'");

                WildcardRule w3 = new WildcardRule (); w3.Name = "Id"; w3.Operator = WildcardOperator.Any;
                Eq (NbtSearchLogic.RuleDisplay (w3), "Id ANY ", "Wildcard ANY → 'Id ANY '");

                Eq (NbtSearchLogic.RuleDisplay (new RootRule ()), "Search Rules", "RootRule → 'Search Rules' (SearchRule.cs:140)");
                Eq (NbtSearchLogic.RuleDisplay (new IntersectRule ()), "Match All", "IntersectRule → 'Match All' (SearchRule.cs:122)");
                Eq (NbtSearchLogic.RuleDisplay (new UnionRule ()), "Match Any", "UnionRule → 'Match Any' (SearchRule.cs:104)");
                Eq (NbtSearchLogic.RuleDisplay (null), "", "RuleDisplay(null) → пустая строка");

                // Правила, разобранные из текста, тоже дают RuleDisplay == NodeDisplay
                RootRule parsed;
                string err;
                if (NbtSearchLogic.TryParseRules ("all(byte:Difficulty=2,string:LevelName contains\"survival\",*:Id=2)", out parsed, out err)) {
                    List<NbtRuleRow> rows = NbtSearchLogic.FlattenRules (parsed);
                    bool allSame = rows.Count == 4;
                    foreach (NbtRuleRow row in rows)
                        if (NbtSearchLogic.RuleDisplay (row.Rule) != row.Rule.NodeDisplay)
                            allSame = false;

                    Check (allSame, "RuleDisplay совпадает с NodeDisplay для разобранных правил (leaf + wildcard + группы)");
                    Eq (NbtSearchLogic.RuleDisplay (parsed), "Search Rules", "корень разобранного дерева — RootRule ('Search Rules')");
                    Check (NbtSearchLogic.CountGroups (parsed) == 1 && NbtSearchLogic.KindTokenOf (parsed) == "int",
                           "KindTokenOf для группового корня даёт резервное 'int' (хелдер вызывается только для leaf и на FormatRules не влияет)");
                } else {
                    Check (false, "разбор смешанного выражения для сверки RuleDisplay  [error=" + Show (err) + "]");
                }

                // Легаси-зависимость NodeDisplay float-правила от культуры процесса (Value.ToString())
                RootRule fr;
                if (NbtSearchLogic.TryParseRules ("all(float:f=1.5)", out fr, out err)) {
                    List<NbtRuleRow> frows = NbtSearchLogic.FlattenRules (fr);
                    SearchRule fleaf = (frows.Count == 2) ? frows[1].Rule : null;

                    CultureInfo.CurrentCulture = new CultureInfo ("ru-RU");
                    Eq (NbtSearchLogic.RuleDisplay (fleaf), "f = 1,5", "NodeDisplay float-правила при ru-RU — 'f = 1,5' (легаси ToString без культуры)");
                    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                    Eq (NbtSearchLogic.RuleDisplay (fleaf), "f = 1.5", "NodeDisplay float-правила при invariant — 'f = 1.5'");
                }
            } finally {
                CultureInfo.CurrentCulture = saved;
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  4. Плоское дерево правил и его мутации (RuleTreeController)
        // ------------------------------------------------------------------

        private static void TreeChecks ()
        {
            Console.WriteLine ("--- плоское дерево правил и мутации (эталон NBTExplorer\\Controllers\\RuleTreeController.cs:63-92) ---");

            RootRule root;
            string error;
            Check (NbtSearchLogic.TryParseRules ("all(any(int:a=1,byte:b=2),string:c=\"x\")", out root, out error),
                   "разбор дерева 'корень + группа any + 3 листа'");
            if (root == null) {
                Console.WriteLine ();
                return;
            }

            List<NbtRuleRow> rows = NbtSearchLogic.FlattenRules (root);
            Eq (rows.Count, 5, "FlattenRules: 5 строк (pre-order)");
            Check (IndicesContinuous (rows), "индексы строк непрерывны 0..4");
            Check (rows[0].Depth == 0 && rows[0].Parent == null && rows[0].Rule is RootRule, "строка 0 — корень (depth 0, parent null)");
            Check (rows[1].Depth == 1 && rows[1].Rule is UnionRule && ReferenceEquals (rows[1].Parent, root), "строка 1 — группа any (depth 1, parent = корень)");
            Check (rows[2].Depth == 2 && rows[2].Rule is IntTagRule && ReferenceEquals (rows[2].Parent, rows[1].Rule), "строка 2 — int:a (depth 2, parent = any)");
            Check (rows[3].Depth == 2 && rows[3].Rule is ByteTagRule, "строка 3 — byte:b (depth 2)");
            Check (rows[4].Depth == 1 && rows[4].Rule is StringTagRule && ReferenceEquals (rows[4].Parent, root), "строка 4 — string:c (depth 1, parent = корень)");
            Eq (NbtSearchLogic.CountLeaves (root) + "/" + NbtSearchLogic.CountGroups (root) + "/" + NbtSearchLogic.MaxDepth (root),
                "3/2/2", "leaves/groups/maxdepth = 3/2/2");
            Check (root.Rules.Count == 2 && ((GroupRule) root.Rules[0]).Rules.Count == 2,
                   "корень хранит 2 правила, первая группа — 2 правила (модельные списки Rules, а не своя копия)");

            Check (NbtSearchLogic.RowAt (root, -1) == null, "RowAt(-1) → null");
            Check (NbtSearchLogic.RowAt (root, 99) == null, "RowAt(за границей) → null");
            Check (NbtSearchLogic.FlattenRules (null).Count == 0, "FlattenRules(null) → пусто");
            Eq (NbtSearchLogic.CountLeaves (null) + "/" + NbtSearchLogic.CountGroups (null) + "/" + NbtSearchLogic.MaxDepth (null),
                "0/0/-1", "счётчики пустого дерева (null) → 0/0/-1");

            // мутация в несуществующий индекс
            GroupRule added = NbtSearchLogic.AddGroup (root, 99, false, out error);
            Check (added == null, "AddGroup в несуществующий parentIndex → null");
            Eq (error, NbtSearchLogic.ErrorRuleNotFound (99), "AddGroup: текст 'rule not found: 99'");

            SearchRule tagRule = NbtSearchLogic.AddTagRule (root, 99, TagType.TAG_INT, "z", "=", "9", out error);
            Check (tagRule == null, "AddTagRule в несуществующий parentIndex → null");
            Eq (error, NbtSearchLogic.ErrorRuleNotFound (99), "AddTagRule: текст 'rule not found: 99'");

            WildcardRule wild = NbtSearchLogic.AddWildcardRule (root, 99, "q", "any", "", out error);
            Check (wild == null, "AddWildcardRule в несуществующий parentIndex → null");
            Eq (error, NbtSearchLogic.ErrorRuleNotFound (99), "AddWildcardRule: текст 'rule not found: 99'");

            // мутация в лист (не группа)
            added = NbtSearchLogic.AddGroup (root, 2, true, out error);
            Check (added == null, "AddGroup в leaf-узел → null");
            Eq (error, NbtSearchLogic.ErrorNoGroupParent, "AddGroup в leaf: текст 'rule has no group parent'");

            tagRule = NbtSearchLogic.AddTagRule (root, 2, TagType.TAG_INT, "z", "=", "9", out error);
            Check (tagRule == null, "AddTagRule в leaf-узел → null");
            Eq (error, NbtSearchLogic.ErrorNoGroupParent, "AddTagRule в leaf: текст 'rule has no group parent'");

            SearchRule badOp = NbtSearchLogic.AddTagRule (root, 0, TagType.TAG_INT, "bad", "contains", "x", out error);
            Check (badOp == null, "AddTagRule с неподдерживаемым оператором → null");
            Eq (error, NbtSearchLogic.ErrorUnsupportedOperator (NbtSearchLogic.KindNumeric, "contains"),
                "AddTagRule с оператором 'contains' у int: точный текст");
            Eq (NbtSearchLogic.CountLeaves (root), 3, "AddTagRule с ошибкой не изменил число листьев");

            // удаление корня запрещено
            bool deleted = NbtSearchLogic.DeleteRule (root, 0, out error);
            Check (!deleted, "DeleteRule(0) → false");
            Eq (error, NbtSearchLogic.ErrorDeleteRoot, "DeleteRule(0): текст 'cannot delete the root rule'");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(int:a=1,byte:b=2),string:c=\"x\")", "после отказа DeleteRule(0) дерево не изменилось");

            deleted = NbtSearchLogic.DeleteRule (root, 77, out error);
            Check (!deleted, "DeleteRule(несуществующий индекс) → false");
            Eq (error, NbtSearchLogic.ErrorRuleNotFound (77), "DeleteRule(77): текст 'rule not found: 77'");

            // добавление листа в корень
            tagRule = NbtSearchLogic.AddTagRule (root, 0, TagType.TAG_INT, "z", "=", "9", out error);
            Check (tagRule != null && error == null, "AddTagRule в корень → правило создано");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(int:a=1,byte:b=2),string:c=\"x\",int:z=9)",
                "AddTagRule: канонический текст вырос на ',int:z=9'");
            Eq (NbtSearchLogic.CountLeaves (root), 4, "AddTagRule: CountLeaves стало 4");

            wild = NbtSearchLogic.AddWildcardRule (root, 0, "q", "any", "", out error);
            Check (wild != null, "AddWildcardRule в корень → правило создано");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(int:a=1,byte:b=2),string:c=\"x\",int:z=9,wildcard:q any)",
                "AddWildcardRule: канонический текст с 'wildcard:q any'");
            Eq (NbtSearchLogic.CountLeaves (root), 5, "AddWildcardRule: CountLeaves стало 5");

            // группа внутрь any (union=true)
            added = NbtSearchLogic.AddGroup (root, 1, true, out error);
            Check (added is UnionRule, "AddGroup(union=true) в строку 1 → UnionRule");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(int:a=1,byte:b=2,any()),string:c=\"x\",int:z=9,wildcard:q any)",
                "AddGroup: внутри any появилась пустая вложенная группа any()");
            Eq (NbtSearchLogic.CountGroups (root), 3, "AddGroup: CountGroups стало 3");
            Eq (NbtSearchLogic.MaxDepth (root), 2, "AddGroup: MaxDepth остался 2 (пустая группа легла на уровень листьев, детей у неё нет)");

            // индексы после мутаций остаются непрерывными, RowAt согласован с FlattenRules
            List<NbtRuleRow> rowsNow = NbtSearchLogic.FlattenRules (root);
            bool rowAtAgrees = true;
            for (int ri = 0; ri < rowsNow.Count; ri++)
                if (!ReferenceEquals (NbtSearchLogic.RowAt (root, ri).Rule, rowsNow[ri].Rule))
                    rowAtAgrees = false;
            Check (rowAtAgrees && IndicesContinuous (rowsNow), "после мутаций RowAt(i) == FlattenRules[i] для всех i, индексы непрерывны");

            // правка leaf-правила по индексу: тип меняется заменой объекта, позиция сохраняется
            int idx = -1;
            List<NbtRuleRow> rows2 = NbtSearchLogic.FlattenRules (root);
            for (int i = 0; i < rows2.Count; i++)
                if (rows2[i].Rule is IntTagRule && ((IntTagRule) rows2[i].Rule).Name == "a")
                    idx = i;

            Check (idx > 0, "найден pre-order индекс листа int:a  [idx=" + Num (idx) + "]");
            SearchRule edited = NbtSearchLogic.EditTagRule (root, idx, TagType.TAG_BYTE, "a", "=", "1", out error);
            Check (edited is ByteTagRule, "EditTagRule: объект правила заменён на ByteTagRule (тип — отдельный класс)");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(byte:a=1,byte:b=2,any()),string:c=\"x\",int:z=9,wildcard:q any)",
                "EditTagRule: позиция сохранена, вид changed на byte");
            Eq (NbtSearchLogic.CountLeaves (root), 5, "EditTagRule: число листьев не изменилось");

            SearchRule badEdit = NbtSearchLogic.EditTagRule (root, 1, TagType.TAG_INT, "g", "=", "1", out error);
            Check (badEdit == null, "EditTagRule по индексу группы → null");
            Eq (error, NbtSearchLogic.ErrorDeleteRoot,
                "EditTagRule по группе: текст '" + NbtSearchLogic.ErrorDeleteRoot + "' (та же константа, что и у защиты корня)");

            WildcardRule wbad = NbtSearchLogic.EditWildcardRule (root, idx, "q", "=", "1", out error);
            Check (wbad == null, "EditWildcardRule по не-wildcard индексу → null");
            Eq (error, NbtSearchLogic.ErrorUnsupportedRuleType (TagType.TAG_END),
                "EditWildcardRule по не-wildcard индексу: текст '" + NbtSearchLogic.ErrorUnsupportedRuleType (TagType.TAG_END) + "'");

            // правка wildcard-правила по индексу
            int widx = -1;
            List<NbtRuleRow> rows3 = NbtSearchLogic.FlattenRules (root);
            for (int i = 0; i < rows3.Count; i++)
                if (rows3[i].Rule is WildcardRule)
                    widx = i;

            Check (widx > 0, "найден pre-order индекс wildcard-листа  [idx=" + Num (widx) + "]");
            WildcardRule wedited = NbtSearchLogic.EditWildcardRule (root, widx, "q", "=", "42", out error);
            Check (wedited != null && wedited.Value == "42", "EditWildcardRule: значение обновлено (42)");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(byte:a=1,byte:b=2,any()),string:c=\"x\",int:z=9,wildcard:q=42)",
                "EditWildcardRule: канонический текст обновлён целиком");

            // удаление листа уменьшает CountLeaves и меняет нумерацию индексов; pre-order перед
            // удалением: 0 root, 1 any, 2 byte:a, 3 byte:b, 4 any(), 5 string:c, 6 int:z, 7 wildcard:q
            List<NbtRuleRow> rows4 = NbtSearchLogic.FlattenRules (root);
            Eq (rows4.Count, 8, "перед удалением — 8 строк дерева правил (pre-order)");
            Check (rows4[2].Rule is ByteTagRule && rows4[4].Rule is UnionRule,
                   "строка 2 — лист byte:a, строка 4 — пустая вложенная группа any()");

            deleted = NbtSearchLogic.DeleteRule (root, 2, out error);
            Check (deleted && error == null, "DeleteRule(2) — удаление листа byte:a → true");
            Eq (NbtSearchLogic.CountLeaves (root), 4, "DeleteRule листа: CountLeaves уменьшилось до 4");
            Eq (NbtSearchLogic.FormatRules (root), "all(any(byte:b=2,any()),string:c=\"x\",int:z=9,wildcard:q=42)",
                "DeleteRule листа: правило исчезло из канонической формы");

            List<NbtRuleRow> rows5 = NbtSearchLogic.FlattenRules (root);
            Eq (rows5.Count, 7, "после удаления строк стало 7");
            bool renumbered = true;
            for (int i = 0; i < rows5.Count; i++)
                if (rows5[i].Index != i)
                    renumbered = false;
            Check (renumbered, "FlattenRules перенумеровывает индексы заново (0..N-1)");

            // удаление группы целиком (её parent — группа) — легаси снимает поддерево одним Remove
            // (pre-order теперь: 0 root, 1 any, 2 byte:b, 3 any(), 4 string:c, 5 int:z, 6 wildcard:q)
            Check (rows5[1].Rule is UnionRule && rows5[3].Rule is UnionRule,
                   "в дереве две группы any: внешняя (индекс 1) и пустая вложенная (индекс 3)");

            deleted = NbtSearchLogic.DeleteRule (root, 1, out error);
            Check (deleted, "DeleteRule(1) внешней группы any → true (родитель — группа, RuleTreeController.cs:68-82)");
            Eq (NbtSearchLogic.FormatRules (root), "all(string:c=\"x\",int:z=9,wildcard:q=42)",
                "DeleteRule группы: снято всё её поддерево (вместе с вложенной any() и листом byte:b)");
            Eq (NbtSearchLogic.CountGroups (root) + "/" + NbtSearchLogic.CountLeaves (root), "1/3",
                "после удаления группы осталась только группа-корень, листьев 3");

            // прямые фабрики правил (ими пользуется UI S9b)
            SearchRule direct = NbtSearchLogic.BuildLeafRule (TagType.TAG_STRING, "n", "ends", "x", out error);
            Check (direct is StringTagRule && ((StringTagRule) direct).Operator == StringOperator.EndsWith,
                   "BuildLeafRule(string,'ends') → StringTagRule{EndsWith}");
            Check (NbtSearchLogic.BuildLeafRule (TagType.TAG_END, "n", "=", "1", out error) == null, "BuildLeafRule(TAG_END) → null");
            Eq (error, NbtSearchLogic.ErrorUnsupportedRuleType (TagType.TAG_END), "BuildLeafRule(TAG_END): текст ошибки");
            Check (NbtSearchLogic.BuildWildcardRule ("", "=", "1", out error) == null, "BuildWildcardRule с пустым именем → null");
            Eq (error, NbtSearchLogic.ErrorMissingName, "BuildWildcardRule с пустым именем: текст '" + NbtSearchLogic.ErrorMissingName + "'");
            Check (NbtSearchLogic.BuildWildcardRule ("q", "=", "", out error) == null, "BuildWildcardRule с пустым значением при '=' → null");
            Eq (error, NbtSearchLogic.ErrorMissingValue, "BuildWildcardRule с пустым значением: текст '" + NbtSearchLogic.ErrorMissingValue + "'");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  5. Семантика правил на реальной фикстуре
        // ------------------------------------------------------------------

        private static void MatchCase (string expr, TagCompoundDataNode target, bool expect, int expectMatched, string what)
        {
            RootRule root;
            string error;
            if (!NbtSearchLogic.TryParseRules (expr, out root, out error)) {
                Check (false, what + ": разбор '" + expr + "' должен был завершиться успешно  [error=" + Show (error) + "]");
                return;
            }

            List<TagDataNode> matched;
            bool m = NbtSearchLogic.MatchCompound (root, target, out matched);
            Eq (m, expect, what + "  [" + expr + "]");

            if (expectMatched >= 0)
                Eq (matched.Count, expectMatched, what + " — matchedNodes.Count");

            bool hasNull = false;
            foreach (TagDataNode t in matched)
                if (t == null)
                    hasNull = true;

            if (matched.Count > 0)
                Check (!hasNull, what + " — в matchedNodes нет null (слой раскрыл контейнер)");
        }

        private static bool MatchCompoundNullTarget (string expr)
        {
            RootRule root;
            string error;
            if (!NbtSearchLogic.TryParseRules (expr, out root, out error))
                return false;

            List<TagDataNode> matched;
            return NbtSearchLogic.MatchCompound (root, null, out matched);
        }

        private static void SemanticsChecks ()
        {
            Console.WriteLine ("--- семантика правил на реальной фикстуре level.dat 1_8_3 (копия во временном каталоге) ---");

            string level = TempCopy (LevelRel, "sem");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта (NbtFileDataNode.TryCreateFrom)");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            DataNode data = TagsRoot (doc);
            Check (data is TagCompoundDataNode, "тег-корень `Data` — TagCompoundDataNode (тот же спуск, что ResolveTagsRoot)");

            Dictionary<string, TagType> types = ChildTypes ((TagCompoundDataNode) data);
            Console.WriteLine ("  обзор Data: детей=" + Num (types.Count) + "; типы: " + Histogram (types));

            Check (types.ContainsKey ("Difficulty") && types["Difficulty"] == TagType.TAG_BYTE, "фикстура: Difficulty — TAG_Byte (дамп NBTUtil: 2)");
            Check (types.ContainsKey ("GameType") && types["GameType"] == TagType.TAG_INT, "фикстура: GameType — TAG_Int (дамп NBTUtil: 0)");
            Check (types.ContainsKey ("LevelName") && types["LevelName"] == TagType.TAG_STRING, "фикстура: LevelName — TAG_String");
            Check (types.ContainsKey ("LastPlayed") && types["LastPlayed"] == TagType.TAG_LONG, "фикстура: LastPlayed — TAG_Long");
            Check (types.ContainsKey ("BorderSize") && types["BorderSize"] == TagType.TAG_DOUBLE, "фикстура: BorderSize — TAG_Double");
            Check (types.ContainsKey ("GameRules") && types["GameRules"] == TagType.TAG_COMPOUND, "фикстура: GameRules — TAG_Compound");

            long difficulty = LongOf ((TagCompoundDataNode) data, "Difficulty");
            long gameType = LongOf ((TagCompoundDataNode) data, "GameType");
            long version = LongOf ((TagCompoundDataNode) data, "version");
            long lastPlayed = LongOf ((TagCompoundDataNode) data, "LastPlayed");
            double borderSize = DoubleOf ((TagCompoundDataNode) data, "BorderSize");
            string levelName = StringOf ((TagCompoundDataNode) data, "LevelName");

            Console.WriteLine ("  значения из дампа: Difficulty=" + Num (difficulty) + " GameType=" + Num (gameType)
                               + " version=" + Num (version) + " LastPlayed=" + Num (lastPlayed)
                               + " BorderSize=" + Num (borderSize) + " LevelName=" + Show (levelName));

            // пустые группы: легаси-семантика IntersectRule/UnionRule (SearchRule.cs:107-133)
            MatchCase ("all()", (TagCompoundDataNode) data, true, 0, "all() без детей — истинно вакуумно");
            MatchCase ("all(any())", (TagCompoundDataNode) data, false, -1, "any() без детей — ложно");

            // целочисленные leaf-правила по реальным тегам
            MatchCase ("all(byte:Difficulty=" + Num (difficulty) + ")", (TagCompoundDataNode) data, true, 1, "byte:= фактическое значение");
            MatchCase ("all(byte:Difficulty=256)", (TagCompoundDataNode) data, false, 0,
                       "значение вне диапазона TAG_Byte (256) не матчится: значение правила хранится long-ом, сравнение по ToTagLong() (SearchRule.cs:159/177)");
            MatchCase ("all(byte:Difficulty=" + Num (difficulty + 1) + ")", (TagCompoundDataNode) data, false, 0, "byte:= значение +1");
            MatchCase ("all(byte:Difficulty!=" + Num (difficulty) + ")", (TagCompoundDataNode) data, false, 0, "byte:!= фактическое значение");
            MatchCase ("all(byte:Difficulty!=" + Num (difficulty + 1) + ")", (TagCompoundDataNode) data, true, 1, "byte:!= другое значение");
            MatchCase ("all(int:version>" + Num (version - 1) + ")", (TagCompoundDataNode) data, true, 1, "int:> ниже фактического");
            MatchCase ("all(int:version>" + Num (version) + ")", (TagCompoundDataNode) data, false, 0, "int:> равно фактическому (строгое сравнение)");
            MatchCase ("all(int:GameType<" + Num (gameType + 1) + ")", (TagCompoundDataNode) data, true, 1, "int:< выше фактического");
            MatchCase ("all(long:LastPlayed=" + Num (lastPlayed) + ")", (TagCompoundDataNode) data, true, 1, "long:= фактическое значение");
            MatchCase ("all(long:LastPlayed=" + Num (lastPlayed + 1) + ")", (TagCompoundDataNode) data, false, 0, "long:= другое значение");
            MatchCase ("all(long:LastPlayed any)", (TagCompoundDataNode) data, true, 1, "long any — без проверки значения");
            MatchCase ("all(int:NoSuchTag=1)", (TagCompoundDataNode) data, false, 0, "правило по несуществующему имени");
            MatchCase ("all(int:Difficulty=" + Num (difficulty) + ")", (TagCompoundDataNode) data, false, 0,
                       "вид правила обязан совпадать с типом тега: int: по TAG_Byte не матчится (LookupTag<T> → null, SearchRule.cs:149-153)");
            MatchCase ("all(byte:GameType=" + Num (gameType) + ")", (TagCompoundDataNode) data, false, 0,
                       "вид правила обязан совпадать с типом тега: byte: по TAG_Int не матчится");
            MatchCase ("all(byte:Difficulty=" + Num (difficulty) + ",int:version=" + Num (version) + ")",
                       (TagCompoundDataNode) data, true, 2, "all из двух leaf-правил — 2 совпавших узла");
            MatchCase ("all(byte:Difficulty=999,int:version=" + Num (version) + ")", (TagCompoundDataNode) data, false, 0,
                       "all: одно из правил ложно");
            MatchCase ("all(any(byte:Difficulty=999,int:version=" + Num (version) + "))", (TagCompoundDataNode) data, true, 1,
                       "any: одно из правил истинно");
            MatchCase ("all(int:GameType=" + Num (gameType) + ",int:GameType=" + Num (gameType) + ")",
                       (TagCompoundDataNode) data, true, 1, "одинаковые правила дают ОДИН узел в matchedNodes (легаси-защита Contains, SearchRule.cs:198-199)");
            MatchCase ("all(int:GameType=" + Num (gameType) + ",int:version=" + Num (version) + ")", (TagCompoundDataNode) data, true, -1,
                       "КОНТРОЛЬ ЭТАЛОНА: легаси UnionRule/IntersectRule НЕ объединяют matchedNodes разных правил в одну группу (первое правило матчится, второе добавляет второй узел)");

            // double и string — по реальным тегам Data
            MatchCase ("all(double:BorderSize=" + Num (borderSize) + ")", (TagCompoundDataNode) data, true, 1, "double:= фактическое значение");
            MatchCase ("all(double:BorderSize>" + Num (borderSize - 1) + ")", (TagCompoundDataNode) data, true, 1, "double: >");
            MatchCase ("all(string:LevelName=\"" + levelName + "\")", (TagCompoundDataNode) data, true, 1, "string:= точное значение");
            MatchCase ("all(string:LevelName contains\"survival\")", (TagCompoundDataNode) data, true, 1, "string: contains");
            MatchCase ("all(string:LevelName starts\"1.8\")", (TagCompoundDataNode) data, true, 1, "string: starts");
            MatchCase ("all(string:LevelName ends\"vival\")", (TagCompoundDataNode) data, true, 1, "string: ends");
            MatchCase ("all(string:LevelName !contains\"creative\")", (TagCompoundDataNode) data, true, 1, "string: !contains");
            MatchCase ("all(string:LevelName=\"" + levelName + "x\")", (TagCompoundDataNode) data, false, 0, "string:= другое значение");
            MatchCase ("all(string:LevelName any)", (TagCompoundDataNode) data, true, 1, "string any");

            // short/float живут в дочернем compound Player — правила матчат детей КОНКРЕТНОГО контейнера
            TagCompoundDataNode player = ChildCompound (data, "Player");
            Check (player != null, "в Data найден compound `Player` (дочерний контейнер)");
            if (player != null) {
                Dictionary<string, TagType> ptypes = ChildTypes (player);
                Console.WriteLine ("  обзор Player: детей=" + Num (ptypes.Count) + "; типы: " + Histogram (ptypes));

                Check (ptypes.ContainsKey ("Health") && ptypes["Health"] == TagType.TAG_SHORT, "фикстура: Player/Health — TAG_Short (дамп NBTUtil: 20)");

                long health = LongOf (player, "Health");
                MatchCase ("all(short:Health=" + Num (health) + ")", player, true, 1, "short:= внутри Player");
                MatchCase ("all(short:Health=" + Num (health) + ")", (TagCompoundDataNode) data, false, 0,
                           "то же правило к родителю НЕ применяется (правило матчит детей контейнера, не рекурсивно)");

                string floatName = null;
                double floatValue = 0;
                foreach (KeyValuePair<string, TagType> kvp in ptypes) {
                    if (kvp.Value != TagType.TAG_FLOAT)
                        continue;

                    floatName = kvp.Key;
                    floatValue = DoubleOf (player, kvp.Key);
                    break;
                }

                Check (floatName != null, "в Player найден float-тег (динамически, по дампу): " + Show (floatName));
                if (floatName != null) {
                    MatchCase ("all(float:" + floatName + "=" + Num (floatValue) + ")", player, true, 1, "float:= фактическое значение");
                    MatchCase ("all(float:" + floatName + " any)", player, true, 1, "float any");
                    MatchCase ("all(float:" + floatName + "=" + Num (floatValue + 0.25) + ")", player, false, 0,
                               "float:= другое значение (сравнение double, точное)");
                }
            }

            // wildcard по строковому, целочисленному и float/double-тегу
            MatchCase ("all(*:LevelName=\"" + levelName + "\")", (TagCompoundDataNode) data, true, 1, "wildcard = строковый тег (форма '*' в выражении)");
            MatchCase ("all(*:Difficulty=" + Num (difficulty) + ")", (TagCompoundDataNode) data, true, 1, "wildcard = TAG_Byte");
            MatchCase ("all(*:GameType=" + Num (gameType) + ")", (TagCompoundDataNode) data, true, 1, "wildcard = TAG_Int");
            MatchCase ("all(*:BorderSize=" + Num (borderSize) + ")", (TagCompoundDataNode) data, true, 1, "wildcard = TAG_Double");
            MatchCase ("all(*:Difficulty any)", (TagCompoundDataNode) data, true, 1, "wildcard any по скаляру");
            MatchCase ("all(wildcard:LevelName any)", (TagCompoundDataNode) data, true, 1, "wildcard any (форма 'wildcard:')");
            MatchCase ("all(*:NoSuchTag=1)", (TagCompoundDataNode) data, false, 0, "wildcard по несуществующему имени");
            MatchCase ("all(*:LevelName!=\"не-то\")", (TagCompoundDataNode) data, true, 1,
                       "wildcard != по строковому тегу (легаси НЕ требует, чтобы значение было числом)");

            // НЕ-скалярные теги: wildcard не матчится ни на compound, ни на list, ни на массив
            MatchCase ("all(*:GameRules=1)", (TagCompoundDataNode) data, false, 0, "wildcard по TAG_Compound → нет совпадения (switch без case, SearchRule.cs:347-398)");
            MatchCase ("all(*:GameRules any)", (TagCompoundDataNode) data, false, 0, "wildcard any по TAG_Compound тоже не матчится");

            TagNodeCompound syn = new TagNodeCompound ();
            syn.Add ("probeInt", new TagNodeInt (7));
            syn.Add ("probeList", new TagNodeList (TagType.TAG_INT, new List<TagNode> { new TagNodeInt (1) }));
            syn.Add ("probeBytes", new TagNodeByteArray (new byte[] { 1, 2 }));
            syn.Add ("probeInner", new TagNodeCompound ());
            TagCompoundDataNode synNode = new TagCompoundDataNode (syn);

            MatchCase ("all(*:probeInt=7)", synNode, true, 1, "синтетика: wildcard по TAG_Int");
            MatchCase ("all(*:probeList=1)", synNode, false, 0, "синтетика: wildcard по TAG_List → нет совпадения");
            MatchCase ("all(*:probeList any)", synNode, false, 0, "синтетика: wildcard any по TAG_List → нет совпадения");
            MatchCase ("all(*:probeBytes=1)", synNode, false, 0, "синтетика: wildcard по TAG_Byte_Array → нет совпадения");
            MatchCase ("all(*:probeInner=1)", synNode, false, 0, "синтетика: wildcard по вложенному TAG_Compound → нет совпадения");

            // НЕчисловое значение в wildcard: легаси `catch` (SearchRule.cs:399-400)
            MatchCase ("all(*:GameType=\"abc\")", (TagCompoundDataNode) data, false, -1,
                       "легаси long.Parse('abc') бросает и молча глотается catch (SearchRule.cs:347-400) → нет совпадения");
            MatchCase ("all(wildcard:GameType=\"abc\")", (TagCompoundDataNode) data, false, -1, "то же в форме 'wildcard:'");

            // null-аргументы MatchCompound
            List<TagDataNode> nm;
            Check (!NbtSearchLogic.MatchCompound (null, (TagCompoundDataNode) data, out nm), "MatchCompound(null rules) → false");
            Check (nm.Count == 0, "MatchCompound(null rules) → matched пуст");
            Check (!MatchCompoundNullTarget ("all(int:a=1)"), "MatchCompound(…, null target) → false (null-цель не матчится)");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  6. Гейт Expand(): слой обязан раскрывать контейнер сам
        // ------------------------------------------------------------------

        private static void ExpandGateChecks ()
        {
            Console.WriteLine ("--- гейт Expand(): слой раскрывает НЕраскрытый контейнер сам (отступление №1 в шапке слоя) ---");

            string level = TempCopy (LevelRel, "expand");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта (свежий экземпляр)");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            Check (!doc.IsExpanded, "TryCreateFrom НЕ раскрывает дерево (ленивое чтение модели)");
            doc.Expand ();

            DataNode data = ChildAt (doc, 0);
            TagCompoundDataNode dataNode = data as TagCompoundDataNode;
            Check (dataNode != null, "получен `Data` без ручного Expand()");
            if (dataNode == null) {
                Console.WriteLine ();
                return;
            }

            Check (!dataNode.IsExpanded, "состояние до матчинга: IsExpanded == false");

            // ЛОВУШКА легаси: прямой вызов модели по НЕраскрытому контейнеру даёт true и null в
            // matchedNodes (автотест SearchRulesAndFilterTests.UnexpandedContainerProducesNullMatchEntry).
            RootRule raw;
            string err;
            Check (NbtSearchLogic.TryParseRules ("all(byte:Difficulty=2)", out raw, out err), "разбор правила для контроля ловушки");

            List<TagDataNode> rawMatched = new List<TagDataNode> ();
            bool rawResult = (raw != null) && raw.Matches (dataNode, rawMatched);
            Check (rawResult && rawMatched.Count == 1 && rawMatched[0] == null,
                   "КОНТРОЛЬ ЛОВУШКИ: модель БЕЗ раскрытия даёт true и matchedNodes[0] == null (GetChild по пустым Nodes, SearchRule.cs:73-82)");

            // тот же контейнер через слой — без ручного Expand()
            List<TagDataNode> matched;
            bool ours = NbtSearchLogic.MatchCompound (raw, dataNode, out matched);
            Check (ours, "MatchCompound без предварительного Expand() тоже матчит (слой раскрыл сам)");
            Check (dataNode.IsExpanded, "после MatchCompound контейнер раскрыт (IsExpanded == true)");
            Check (matched.Count == 1 && matched[0] != null, "matchedNodes заполнен НАСТОЯЩИМ узлом, null нет");
            Check (matched.Count == 1 && matched[0].NodeName == "Difficulty", "совпавший узел — Difficulty");

            // запасное правило по НЕчисловому значению тоже работает без раскрытия
            List<TagDataNode> matched2;
            RootRule strRules;
            NbtSearchLogic.TryParseRules ("all(string:LevelName contains\"survival\")", out strRules, out err);
            Check (NbtSearchLogic.MatchCompound (strRules, dataNode, out matched2), "MatchCompound строкового правила на уже раскрытом контейнере");
            Check (matched2.Count == 1 && matched2[0] != null, "строковое правило дало реальный узел (не null)");

            // замена по НЕраскрытому контейнеру
            string level2 = TempCopy (LevelRel, "expand2");
            NbtFileDataNode doc2 = NbtFileDataNode.TryCreateFrom (level2);
            Check (doc2 != null, "вторая копия level.dat открыта");
            if (doc2 != null) {
                doc2.Expand ();
                TagCompoundDataNode d2 = ChildAt (doc2, 0) as TagCompoundDataNode;
                Check (d2 != null && !d2.IsExpanded, "вторая копия: `Data` НЕ раскрыт до замены");

                RootRule rules;
                NbtSearchLogic.TryParseRules ("all(byte:Difficulty=2)", out rules, out err);
                NbtReplaceOutcome o = NbtSearchLogic.ReplaceOne (rules, d2, NbtSearchLogic.CreateReplacementRoot (), true);
                Check (o.Applied && o.Deleted >= 1, "ReplaceOne по НЕраскрытому контейнеру: удаление выполнено (Expand внутри — отступление №1)");
                Eq (o.Error, null, "ReplaceOne по НЕраскрытому контейнеру: ошибки нет");
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  7. Культура: легаси-WildcardRule парсится текущей культурой, наш парсер — инвариантно
        // ------------------------------------------------------------------

        private static void CultureChecks ()
        {
            Console.WriteLine ("--- культура: легаси-парсинг WildcardRule vs инвариантный парсер слоя ---");

            // синтетический контейнер: 1.5 и 15 — чтобы показать и матч, и тихую десятикратную порчу
            TagNodeCompound c = new TagNodeCompound ();
            c.Add ("probeOneFive", new TagNodeDouble (1.5));
            c.Add ("probeFifteen", new TagNodeDouble (15.0));
            c.Add ("probeIntFifteen", new TagNodeInt (15));
            TagCompoundDataNode target = new TagCompoundDataNode (c);

            RootRule wildcard15;
            RootRule wildcardFifteen;
            RootRule wildcardInt;
            string err;

            Check (NbtSearchLogic.TryParseRules ("all(*:probeOneFive=\"1,5\")", out wildcard15, out err),
                   "наш парсер принимает КВОТИРОВАННОЕ значение '1,5' для wildcard (Value хранится строкой, как в легаси)");
            NbtSearchLogic.TryParseRules ("all(*:probeFifteen=\"1,5\")", out wildcardFifteen, out err);
            NbtSearchLogic.TryParseRules ("all(*:probeIntFifteen=\"1,5\")", out wildcardInt, out err);

            CultureInfo saved = CultureInfo.CurrentCulture;
            try {
                CultureInfo.CurrentCulture = new CultureInfo ("ru-RU");
                List<TagDataNode> m;

                bool ruMatch15 = NbtSearchLogic.MatchCompound (wildcard15, target, out m);
                Check (ruMatch15 && m.Count == 1,
                       "ru-RU: wildcard '= \"1,5\"' матчит TAG_Double 1.5 — это поведение МОДЕЛИ (double.Parse текущей культуры, SearchRule.cs:371), не нашего парсера");

                bool ruFifteen = NbtSearchLogic.MatchCompound (wildcardFifteen, target, out m);
                Check (!ruFifteen, "ru-RU: тот же wildcard НЕ матчит TAG_Double 15 (1,5 == 1.5)");

                bool ruInt = NbtSearchLogic.MatchCompound (wildcardInt, target, out m);
                Check (!ruInt, "ru-RU: wildcard '= \"1,5\"' НЕ матчит TAG_Int 15 — long.Parse с запятой бросает и глотается легаси-catch");

                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

                bool invMatch15 = NbtSearchLogic.MatchCompound (wildcard15, target, out m);
                Check (!invMatch15, "invariant: wildcard '= \"1,5\"' НЕ матчит TAG_Double 1.5 (результат модели зависит от культуры)");

                bool invFifteen = NbtSearchLogic.MatchCompound (wildcardFifteen, target, out m);
                Check (invFifteen,
                       "invariant: wildcard '= \"1,5\"' матчит TAG_Double 15 — ЛОВУШКА легаси: double.Parse по умолчанию включает AllowThousands, разделитель съедается (тихая порча в 10 раз)");
            } finally {
                CultureInfo.CurrentCulture = saved;
            }

            // а парсер leaf-правил всегда инвариантен: '1,5' — ошибка валидации
            RootRule r;
            string error;
            Check (!NbtSearchLogic.TryParseRules ("float:x=\"1,5\"", out r, out error), "наш парсер: float-правило со значением \"1,5\" отвергнуто");
            Eq (error, NbtSearchLogic.ErrorBadNumber,
                "наш парсер: текст ошибки '" + NbtSearchLogic.ErrorBadNumber + "' (InvariantCulture, NumberStyles.Float без AllowThousands)");
            Check (!NbtSearchLogic.TryParseRules ("double:x=\"1 000\"", out r, out error), "наш парсер: double-правило со значением \"1 000\" отвергнуто");
            Eq (error, NbtSearchLogic.ErrorBadNumber, "наш парсер: тот же текст для разделителя-пробела");
            Check (NbtSearchLogic.TryParseRules ("double:x=\"1.5\"", out r, out error), "наш парсер: double-правило со значением \"1.5\" принято");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  8. Простой поиск имя/значение и гейты
        // ------------------------------------------------------------------

        private static void NameValueChecks ()
        {
            Console.WriteLine ("--- BeginNameValueSearch / BeginRuleSearch / гейты (эталон MainForm.cs:345-421, SearchStateWin) ---");

            string level = TempCopy (LevelRel, "nvs");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            ExpandAll (doc);
            int totalTags = CountTagNodes (doc);
            int namedTags = CountNonNull (doc, true);
            int displayedTags = CountNonNull (doc, false);
            Console.WriteLine ("  TagDataNode в дереве: " + Num (totalTags) + " (с именем: " + Num (namedTags) + ", с NodeDisplay: " + Num (displayedTags) + ")");

            // null в обоих токенах снимает оба условия (десктоп передаёт оба токена всегда)
            NbtNameValueSearchState both = NbtSearchLogic.BeginNameValueSearch (doc, null, null, true);
            NbtSearchResult res = new NbtSearchResult ();
            Check (NbtSearchLogic.SearchAll (both, res), "SearchAll (null,null) вернул true");
            Check (res.Matches == totalTags, "null+null: совпадений ровно " + Num (totalTags) + " (факт " + Num (res.Matches) + ")");
            Check (res.Ended && both.Ended, "null+null: обход доведён до Ended");
            Check (both.LastProgress == null, "null+null: ProgressCallback не сработал (ProgressRate=0.5 c, обход быстрее) — LastProgress не заполнен");

            // пустая строка матчит ВСЁ (IndexOf("") >= 0)
            NbtNameValueSearchState empty = NbtSearchLogic.BeginNameValueSearch (doc, "", null, true);
            NbtSearchResult resEmpty = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (empty, resEmpty);
            Check (resEmpty.Matches == namedTags, "пустая строка в имени: матчится всё дерево (" + Num (resEmpty.Matches) + " узлов с именем из " + Num (namedTags) + ")");

            NbtNameValueSearchState emptyValue = NbtSearchLogic.BeginNameValueSearch (doc, null, "", true);
            NbtSearchResult resEmptyValue = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (emptyValue, resEmptyValue);
            Check (resEmptyValue.Matches == displayedTags, "пустая строка в значении: тоже матчится всё (" + Num (resEmptyValue.Matches) + ")");

            // регистронезависимость: `gametype` находит `GameType`
            NbtNameValueSearchState ci = NbtSearchLogic.BeginNameValueSearch (doc, "gametype", null, true);
            NbtSearchResult resCi = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (ci, resCi);
            Eq (resCi.Matches, CountNameContains (doc, "gametype"), "регистронезависимый поиск имени 'gametype': число совпадений == числу тегов с таким подстрокой");
            Check (ci.Discovered.Contains ("/level.dat/Data/GameType"),
                   "найден путь /level.dat/Data/GameType (регистр игнорируется, SearchWorker.cs:62)");
            Eq (NbtSearchLogic.SearchQueryOf (ci), "gametype", "SearchQueryOf — токен имени как есть");
            Eq (NbtSearchLogic.SearchModeOf (ci), NbtSearchLogic.ModeName, "SearchModeOf — 'name'");

            // поиск по значению
            string levelName = StringOf ((TagCompoundDataNode) TagsRoot (doc), "LevelName");
            Check (!string.IsNullOrEmpty (levelName), "значение LevelName получено из дампа: " + Show (levelName));

            NbtNameValueSearchState byValue = NbtSearchLogic.BeginNameValueSearch (doc, null, levelName, true);
            NbtSearchResult resValue = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (byValue, resValue);
            Check (resValue.Matches >= 1, "поиск по значению LevelName нашёл совпадения (" + Num (resValue.Matches) + ")");
            Check (byValue.Discovered.Contains ("/level.dat/Data/LevelName"), "значение найдено по NodeDisplay строкового тега");
            Eq (NbtSearchLogic.SearchModeOf (byValue), NbtSearchLogic.ModeValue, "SearchModeOf — 'value' при одном токене значения");

            // оба токена → режим 'name' (легаси-особенность MainForm), запрос склеивается '&'
            NbtNameValueSearchState bothTokens = NbtSearchLogic.BeginNameValueSearch (doc, "Difficulty", Num (LongOf ((TagCompoundDataNode) TagsRoot (doc), "Difficulty")), true);
            Eq (NbtSearchLogic.SearchModeOf (bothTokens), NbtSearchLogic.ModeName, "SearchModeOf при обоих токенах — 'name' (легаси: MainForm передаёт оба)");
            Eq (NbtSearchLogic.SearchQueryOf (bothTokens), "Difficulty&" + Num (LongOf ((TagCompoundDataNode) TagsRoot (doc), "Difficulty")),
                "SearchQueryOf при обоих токенах — 'name&value'");
            NbtSearchResult resBoth = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (bothTokens, resBoth);
            Check (bothTokens.Discovered.Contains ("/level.dat/Data/Difficulty"), "оба токена: Difficulty найдено (имя И значение)");

            NbtNameValueSearchState wrongValue = NbtSearchLogic.BeginNameValueSearch (doc, "LevelName", "no-such-value-at-all", true);
            NbtSearchResult resWrong = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (wrongValue, resWrong);
            Eq (resWrong.Matches, 0, "имя+заведомо отсутствующее значение: совпадений нет");

            NbtNameValueSearchState onlyName = NbtSearchLogic.BeginNameValueSearch (doc, "Border", null, true);
            NbtSearchResult resOnlyName = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (onlyName, resOnlyName);
            Eq (resOnlyName.Matches, CountNameContains (doc, "Border"), "имя без значения: совпадений == числу тегов с 'Border' в имени");

            // гейт searchable
            DataNode scalar = ChildByName (TagsRoot (doc), "Difficulty");
            Check (scalar != null && !NbtSearchLogic.IsSearchable (scalar), "скалярный тег НЕ searchable (у TagDataNode нет NodeCapabilities.Search)");
            Check (NbtSearchLogic.IsSearchable (doc), "NbtFileDataNode searchable");
            Check (NbtSearchLogic.IsSearchable (TagsRoot (doc)), "TagCompoundDataNode searchable");
            Check (!NbtSearchLogic.IsSearchable (null), "IsSearchable(null) → false");

            NbtNameValueSearchState bad = NbtSearchLogic.BeginNameValueSearch (scalar, "x", null, true);
            Eq (NbtSearchLogic.SearchGate (bad), NbtSearchLogic.ErrorNotSearchable, "SearchGate на нес-searchable узле → '" + NbtSearchLogic.ErrorNotSearchable + "'");
            NbtSearchResult resBad;
            Check (!NbtSearchLogic.SearchStep (bad, out resBad), "SearchStep на нес-searchable узле → false");
            Eq (resBad.Error, NbtSearchLogic.ErrorNotSearchable, "SearchStep: текст ошибки гейта");
            Eq (NbtSearchLogic.SearchResultToken (resBad), "error", "SearchResultToken → 'error'");
            Eq (resBad.LastPath, "-", "SearchResult: при отказе LastPath == '-'");
            Check (bad.Discovered.Count == 0, "обход не начался: совпадений нет");
            Eq (resBad.Steps, 0, "SearchStep при отказе гейта: Steps == 0");

            NbtSearchResult resNull;
            Check (!NbtSearchLogic.SearchStep (null, out resNull), "SearchStep(null) → false");
            Eq (resNull.Error, NbtSearchLogic.ErrorNoState, "SearchStep(null): '" + NbtSearchLogic.ErrorNoState + "'");
            Eq (NbtSearchLogic.SearchGate (null), NbtSearchLogic.ErrorNoState, "SearchGate(null): '" + NbtSearchLogic.ErrorNoState + "'");

            NbtNameValueSearchState noRoot = new NbtNameValueSearchState ();
            Eq (NbtSearchLogic.SearchGate (noRoot), NbtSearchLogic.ErrorNotSearchable, "SearchGate без RootNode → '" + NbtSearchLogic.ErrorNotSearchable + "'");

            // приоритет токенов результата: error > cancel > end
            NbtSearchResult mixed = new NbtSearchResult ();
            mixed.Ended = true;
            mixed.Cancelled = true;
            Eq (NbtSearchLogic.SearchResultToken (mixed), "cancel", "SearchResultToken: cancel важнее end");
            mixed.Error = "boom";
            Eq (NbtSearchLogic.SearchResultToken (mixed), "error", "SearchResultToken: error важнее cancel");
            Eq (NbtSearchLogic.SearchResultToken (null), "error", "SearchResultToken(null) → 'error'");
            Eq (NbtSearchLogic.SearchResultToken (new NbtSearchResult ()), "ok", "SearchResultToken пустого результата → 'ok'");

            // поиск по правилам + токены
            RootRule rules;
            string err;
            NbtSearchLogic.TryParseRules ("all(byte:Difficulty=2)", out rules, out err);
            NbtRuleSearchState rs = NbtSearchLogic.BeginRuleSearch (doc, rules, true);
            Eq (NbtSearchLogic.SearchModeOf (rs), NbtSearchLogic.ModeRule, "SearchModeOf правила → 'rule'");
            Eq (NbtSearchLogic.SearchQueryOf (rs), "all(byte:Difficulty=2)", "SearchQueryOf правила → канонический текст");
            Check (rs.TerminateOnDiscover, "BeginRuleSearch: TerminateOnDiscover передан в state (как в FindReplace.cs:196-210)");

            NbtSearchResult rsRes = new NbtSearchResult ();
            Check (NbtSearchLogic.SearchAll (rs, rsRes), "поиск по правилам выполнен");
            Eq (rsRes.Matches, 1, "поиск по правилам: найден ровно 1 компаунд (Data)");
            Eq (rsRes.LastPath, "/level.dat/Data", "курсор — путь совпавшего компаунда /level.dat/Data");
            Eq (NbtSearchLogic.SearchResultToken (rsRes), "end", "SearchResultToken завершённого обхода — 'end'");

            // TestNode правила: матчатся ТОЛЬКО TagCompoundDataNode (FindReplace.cs:373-409)
            Check (!rs.TestNode (scalar), "TestNode: скалярный тег не матчится (нужен TagCompoundDataNode)");
            NbtRuleSearchState noRules = NbtSearchLogic.BeginRuleSearch (doc, null, true);
            Check (!noRules.TestNode (TagsRoot (doc)), "TestNode без правил → false");
            Eq (NbtSearchLogic.SearchQueryOf (noRules), "", "SearchQueryOf без правил → пустая строка");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  9. Пошаговость SearchWorker: шаги, collapse, cancel
        // ------------------------------------------------------------------

        private static void StepwiseChecks ()
        {
            Console.WriteLine ("--- пошаговость обхода (TerminateOnDiscover, collapse, cancel; эталон SearchWorker.cs) ---");

            string level = TempCopy (LevelRel, "step");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            ExpandAll (doc);
            int borderTotal = CountNameContains (doc, "Border");
            Check (borderTotal > 1, "эталон: тегов с 'Border' в имени больше одного (" + Num (borderTotal) + ") — есть что продолжать");

            NbtNameValueSearchState st = NbtSearchLogic.BeginNameValueSearch (doc, "Border", null, true);

            NbtSearchResult step1;
            Check (NbtSearchLogic.SearchStep (st, out step1), "шаг 1 выполнен");
            Eq (step1.Matches, 1, "шаг 1: РОВНО одно новое совпадение (TerminateOnDiscover=true)");
            Eq (step1.Steps, 1, "шаг 1: Steps == 1 (счётчик не теряется при заполнении результата)");
            Eq (step1.Ended, false, "шаг 1: обход ещё не завершён (Ended=false)");
            Eq (step1.LastMatchIndex, 0, "шаг 1: LastMatchIndex == 0");
            Check (step1.LastPath.StartsWith ("/level.dat/Data/"), "шаг 1: курсор — реальный путь узла  [" + step1.LastPath + "]");
            Eq (NbtSearchLogic.SearchResultToken (step1), "ok", "шаг 1: токен 'ok'");

            NbtSearchResult step2;
            Check (NbtSearchLogic.SearchStep (st, out step2), "шаг 2 выполнен");
            Eq (step2.Matches, 2, "шаг 2: накоплено 2 совпадения (state переиспользуется, как в FindReplace.cs:198-209)");
            Check (step2.LastPath != step1.LastPath, "шаг 2: курсор ПРОДВИНУЛСЯ, а не начался заново  [" + step1.LastPath + " → " + step2.LastPath + "]");
            Eq (step2.LastMatchIndex, 1, "шаг 2: LastMatchIndex == 1");
            Check (st.Discovered[0] == step1.LastPath, "state.Discovered[0] сохранён из шага 1 (итератор не сброшен)");

            NbtSearchResult all = new NbtSearchResult ();
            Check (NbtSearchLogic.SearchAll (st, all), "SearchAll поверх того же state вернул true");
            Eq (all.Matches, borderTotal, "SearchAll довёл число совпадений до эталонного " + Num (borderTotal));
            Check (all.Ended, "SearchAll: Ended == true");
            Check (st.Ended, "state.Ended == true после полного обхода");
            Eq (NbtSearchLogic.SearchResultToken (all), "end", "SearchAll: токен 'end'");
            Check (all.LastPath == st.Discovered[st.Discovered.Count - 1], "SearchAll: курсор — последнее совпадение");

            // лимит шагов ведёт себя как остановка серии
            NbtNameValueSearchState limited = NbtSearchLogic.BeginNameValueSearch (doc, "Border", null, true);
            NbtSearchResult lim = new NbtSearchResult ();
            Check (NbtSearchLogic.SearchAll (limited, lim, 1), "SearchAll(maxSteps=1) вернул true");
            Eq (lim.Matches, 1, "SearchAll(maxSteps=1): только одно совпадение");
            Check (lim.Cancelled && !lim.Ended, "SearchAll(maxSteps=1): помечено Cancelled (серия остановлена, а не доведена до конца)");

            limited.ResetCounters ();
            Eq (limited.Discovered.Count, 0, "ResetCounters: Discovered очищен");
            Eq (limited.LastProgress, null, "ResetCounters: LastProgress обнулён");
            Eq (limited.Ended, false, "ResetCounters: Ended == false");
            Eq (limited.CollapseCount, 0, "ResetCounters: CollapseCount обнулён");

            // collapse: воркер сворачивает то, что раскрыл сам
            string level2 = TempCopy (LevelRel, "collapse");
            NbtFileDataNode doc2 = NbtFileDataNode.TryCreateFrom (level2);
            Check (doc2 != null, "вторая копия level.dat открыта (для collapse/cancel)");
            if (doc2 != null) {
                NbtNameValueSearchState cs = NbtSearchLogic.BeginNameValueSearch (doc2, "Border", null, true);
                NbtSearchResult cres = new NbtSearchResult ();
                NbtSearchLogic.SearchAll (cs, cres);

                Check (cs.CollapseCount > 0, "CollapseCount > 0: воркер свернул раскрытые им узлы (SearchWorker.cs:188-193)  [факт " + Num (cs.CollapseCount) + "]");
                Check (cs.CollapsePaths.Contains ("/level.dat/Data/GameRules"),
                       "свёрнут дочерний compound /level.dat/Data/GameRules  [всего путей " + Num (cs.CollapsePaths.Count) + "]");
                Check (!doc2.IsExpanded, "после обхода сам файл-узел свёрнут (его раскрыл воркер, а не пользователь)");
                Eq (cres.Matches, borderTotal, "тот же эталон числа совпадений на неполностью раскрытом дереве (обход сам всё раскрыл)");
            }

            // изменённый узел НЕ сворачивается (легаси-ветка)
            string level3 = TempCopy (LevelRel, "collapse2");
            NbtFileDataNode doc3 = NbtFileDataNode.TryCreateFrom (level3);
            Check (doc3 != null, "третья копия level.dat открыта (для IsModified-ветки)");
            if (doc3 != null) {
                RootRule rules;
                string err;
                Check (NbtSearchLogic.TryParseRules ("all(byte:Difficulty=2)", out rules, out err), "разбор правила для проверки IsModified-ветки");

                doc3.Expand ();                       // раскрываем только файл: `Data` остаётся НЕраскрытым
                NbtRuleSearchState rs = NbtSearchLogic.BeginRuleSearch (doc3, rules, false);
                NbtReplaceOutcome o = NbtSearchLogic.ReplaceAll (rules, doc3, NbtSearchLogic.CreateReplacementRoot (), true, rs);

                Check (o.Deleted >= 1, "ReplaceAll с deleteMatching=true удалил тег (факт deleted=" + Num (o.Deleted) + ")");
                DataNode dataAfter = ChildAt (doc3, 0);
                Check (dataAfter != null && dataAfter.IsModified, "после удаления compound `Data` помечен IsModified");
                Check (dataAfter != null && dataAfter.IsExpanded,
                       "изменённый `Data` НЕ свёрнут обходом — легаси-ветка SearchWorker.cs:188-193");
                Check (rs.CollapseCount > 0 && rs.CollapsePaths.Contains ("/level.dat/Data/GameRules"),
                       "при этом неизменённые контейнеры (GameRules) всё равно свёрнуты");
                Check (!rs.CollapsePaths.Contains ("/level.dat/Data"), "путь изменённого `Data` в списке свёрнутых ОТСУТСТВУЕТ");
            }

            // отмена прерывает обход
            string level4 = TempCopy (LevelRel, "cancel");
            NbtFileDataNode doc4 = NbtFileDataNode.TryCreateFrom (level4);
            if (doc4 != null) {
                ExpandAll (doc4);
                NbtNameValueSearchState st4 = NbtSearchLogic.BeginNameValueSearch (doc4, "Border", null, true);
                st4.DiscoverHandler = delegate (DataNode node) { NbtSearchLogic.Cancel (st4); };

                NbtSearchResult c1;
                Check (NbtSearchLogic.SearchStep (st4, out c1), "Cancel-сценарий: шаг 1 выполнен");
                Eq (c1.Matches, 1, "Cancel-сценарий: первое совпадение получено");
                Check (c1.Cancelled, "Cancel внутри discovery-колбэка пометил шаг Cancelled");
                Eq (NbtSearchLogic.SearchResultToken (c1), "cancel", "SearchResultToken → 'cancel'");

                NbtSearchResult c2 = new NbtSearchResult ();
                NbtSearchLogic.SearchAll (st4, c2);
                Eq (c2.Matches, 1, "после Cancel новых совпадений нет: обход долистывается без открытий (факт " + Num (c2.Matches) + " из " + Num (borderTotal) + ")");
                Check (st4.Cancelled, "state.Cancelled == true");

                Check (!NbtSearchLogic.Cancel (null), "Cancel(null) → false");
                NbtNameValueSearchState noWorker = NbtSearchLogic.BeginNameValueSearch (doc4, "Border", null, true);
                Check (NbtSearchLogic.Cancel (noWorker), "Cancel(state без воркера) → true (флаг всё равно ставится)");
                Check (noWorker.Cancelled, "state.Cancelled выставлен и без LastWorker");
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  10. Замена: ровно десктопная семантика FindReplace.cs:328-355
        // ------------------------------------------------------------------

        private static void ReplacementChecks ()
        {
            Console.WriteLine ("--- замена (эталон NBTExplorer\\Windows\\FindReplace.cs:328-355 + CompoundTagContainer.cs:43-50) ---");

            // ---- корень замен ----
            TagCompoundDataNode replRoot = NbtSearchLogic.CreateReplacementRoot ();
            Check (replRoot != null && NbtSearchLogic.CountReplacementTags (replRoot) == 0,
                   "CreateReplacementRoot → пустой compound (десктопный узел «Replacement Tags»)");
            Check (NbtSearchLogic.CountReplacementTags (null) == 0, "CountReplacementTags(null) → 0");

            string err;
            Check (NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_BYTE, "Difficulty", "7", 0, out err),
                   "AddReplacementTag(TAG_Byte 'Difficulty' = 7)");
            Eq (err, null, "AddReplacementTag: error == null при успехе");
            Eq (NbtSearchLogic.CountReplacementTags (replRoot), 1, "CountReplacementTags стало 1");
            TagNode replTag = replRoot.NamedTagContainer.GetTagNode ("Difficulty");
            Check (replTag is TagNodeByte && ((TagNodeByte) replTag).Data == 7, "значение тега замены разобрано слоем S8 (7)");
            Check (replRoot.Nodes.Count == 1 && ((TagDataNode) ChildAt (replRoot, 0)).NodeName == "Difficulty",
                   "SyncTag создал ребёнка как TagDataNode (ReplaceOne читает именно Nodes)");

            Check (!NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_INT, "Difficulty", "1", 0, out err),
                   "AddReplacementTag с занятым именем → false");
            Eq (err, NbtSearchLogic.ErrorReplacementNameTaken ("Difficulty"),
                "AddReplacementTag: текст '" + NbtSearchLogic.ErrorReplacementNameTaken ("Difficulty") + "'");
            Check (!NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_INT, "  ", "1", 0, out err),
                   "AddReplacementTag с пустым именем → false");
            Eq (err, NbtEditLogic.ErrorEmptyName, "AddReplacementTag: текст '" + NbtEditLogic.ErrorEmptyName + "' (перенос валидации CreateNode.cs:127-145)");
            Check (!NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_BYTE, "probeRange", "200", 0, out err),
                   "AddReplacementTag вне диапазона байта → false");
            Eq (err, NbtEditLogic.ErrorRange, "AddReplacementTag: текст '" + NbtEditLogic.ErrorRange + "'");
            Check (!NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_INT, "probeBad", "abc", 0, out err),
                   "AddReplacementTag с нечисловым значением → false");
            Eq (err, NbtEditLogic.ErrorFormat, "AddReplacementTag: текст '" + NbtEditLogic.ErrorFormat + "'");
            Eq (NbtSearchLogic.CountReplacementTags (replRoot), 1, "неудачные AddReplacementTag не добавили тегов");

            Check (NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_STRING, "probeStr", "текст", null, out err),
                   "AddReplacementTag (перегрузка с текстом размера) для TAG_String");
            Check (NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_BYTE_ARRAY, "probeArr", null, "3", out err),
                   "AddReplacementTag TAG_Byte_Array с размером 3");
            TagNode arrTag = replRoot.NamedTagContainer.GetTagNode ("probeArr");
            Check (arrTag is TagNodeByteArray && ((TagNodeByteArray) arrTag).Length == 3, "размер массивной замены применён (3)");
            Check (!NbtSearchLogic.AddReplacementTag (replRoot, TagType.TAG_BYTE_ARRAY, "probeArr2", null, "abc", out err),
                   "AddReplacementTag: нечисловой размер → false");
            Eq (err, NbtEditLogic.ErrorSize, "AddReplacementTag: текст '" + NbtEditLogic.ErrorSize + "'");
            Eq (NbtSearchLogic.CountReplacementTags (replRoot), 3, "CountReplacementTags стало 3");

            Check (NbtSearchLogic.DeleteReplacementTag (replRoot, "probeStr", out err), "DeleteReplacementTag по имени → true");
            Eq (NbtSearchLogic.CountReplacementTags (replRoot), 2, "CountReplacementTags после удаления — 2");
            Check (!NbtSearchLogic.DeleteReplacementTag (replRoot, "probeStr", out err), "DeleteReplacementTag отсутствующего имени → false");
            Eq (err, "replacement tag not found: probeStr", "DeleteReplacementTag: текст ошибки");
            Check (!NbtSearchLogic.AddReplacementTag (null, TagType.TAG_INT, "x", "1", 0, out err), "AddReplacementTag(null root) → false");
            Eq (err, NbtSearchLogic.ErrorNoContainer, "AddReplacementTag(null): текст '" + NbtSearchLogic.ErrorNoContainer + "'");

            // ---- (а) цель не compound ----
            string level = TempCopy (LevelRel, "rep");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            Check (doc != null, "копия level.dat открыта (раздел замены)");
            if (doc == null) {
                Console.WriteLine ();
                return;
            }

            ExpandAll (doc);
            DataNode data = TagsRoot (doc);
            DataNode scalarTarget = ChildByName (data, "Difficulty");
            long difficulty = LongOf ((TagCompoundDataNode) data, "Difficulty");

            RootRule rules;
            Check (NbtSearchLogic.TryParseRules ("all(byte:Difficulty=" + Num (difficulty) + ")", out rules, out err),
                   "разбор правила для замены (по фактическому значению из дампа)");

            NbtReplaceOutcome notCompound = NbtSearchLogic.ReplaceOne (rules, scalarTarget as TagDataNode, replRoot, true);
            Eq (notCompound.Error, NbtSearchLogic.ErrorNotCompound, "(а) цель не TagCompoundDataNode → '" + NbtSearchLogic.ErrorNotCompound + "'");
            Eq (notCompound.Applied, false, "(а) Applied == false");
            Eq (notCompound.Compounds, 0, "(а) Compounds == 0");
            Eq (notCompound.TargetPath, "/level.dat/Data/Difficulty", "(а) TargetPath — путь отказавшей цели");

            NbtReplaceOutcome nullTarget = NbtSearchLogic.ReplaceOne (rules, null, replRoot, true);
            Eq (nullTarget.Error, NbtSearchLogic.ErrorNotCompound, "(а) null цель → тот же текст");
            Eq (nullTarget.TargetPath, "-", "(а) null цель: TargetPath == '-'");

            // ---- (б) замещение существующего тега требует удаления (флаг ИЛИ имя в списке замен) ----
            TagCompoundDataNode replA = NbtSearchLogic.CreateReplacementRoot ();
            Check (NbtSearchLogic.AddReplacementTag (replA, TagType.TAG_BYTE, "Difficulty", Num (difficulty + 5), 0, out err),
                   "(б) корень замен: тег Difficulty со значением " + Num (difficulty + 5));

            NbtReplaceOutcome delFlag = NbtSearchLogic.ReplaceOne (rules, data as TagDataNode, replA, true);
            Eq (delFlag.Error, null, "(б) deleteMatching=true: ошибки нет");
            Check (delFlag.Deleted >= 1 && delFlag.Added >= 1,
                   "(б) deleteMatching=true: Deleted>=1 и Added>=1  [" + Num (delFlag.Deleted) + "/" + Num (delFlag.Added) + "]");
            Eq (delFlag.Matched, 1, "(б) Matched == 1 (один совпавший узел)");
            Eq (delFlag.Rejected, 0, "(б) Rejected == 0 (имя освобождено удалением)");
            Check (delFlag.Applied && delFlag.Compounds == 1, "(б) Applied/Compounds == true/1");
            Eq (delFlag.TargetPath, "/level.dat/Data", "(б) TargetPath — совпавший компаунд");
            Check (LongOf ((TagCompoundDataNode) data, "Difficulty") == difficulty + 5,
                   "(б) фактическое значение тега в дереве стало " + Num (difficulty + 5));

            // (б)-2 — тот же сценарий на свежей копии (правило матчает исходное значение тега)
            string levelRepName = TempCopy (LevelRel, "rep-name");
            NbtFileDataNode docRepName = NbtFileDataNode.TryCreateFrom (levelRepName);
            ExpandAll (docRepName);
            DataNode dataRepName = TagsRoot (docRepName);

            NbtReplaceOutcome nameFlag = NbtSearchLogic.ReplaceOne (rules, dataRepName as TagDataNode, replA, false);
            Check (nameFlag.Deleted >= 1 && nameFlag.Added >= 1,
                   "(б) deleteMatching=false, но ИМЯ совпавшего тега есть среди замен → удаление тоже сработало (FindReplace.cs:342)  ["
                   + Num (nameFlag.Deleted) + "/" + Num (nameFlag.Added) + "]");
            Eq (nameFlag.Rejected, 0, "(б)-2 Rejected == 0 (имя освобождено удалением)");
            Check (LongOf ((TagCompoundDataNode) dataRepName, "Difficulty") == difficulty + 5,
                   "(б)-2 замещение по имени без флага тоже довело значение до " + Num (difficulty + 5));

            // ---- (в) выключенный флаг удаления + НОВЫЕ имена замен ----
            string level2 = TempCopy (LevelRel, "rep-new");
            NbtFileDataNode doc2 = NbtFileDataNode.TryCreateFrom (level2);
            ExpandAll (doc2);
            DataNode data2 = TagsRoot (doc2);

            TagCompoundDataNode replNew = NbtSearchLogic.CreateReplacementRoot ();
            NbtSearchLogic.AddReplacementTag (replNew, TagType.TAG_INT, "probeAdded", "11", 0, out err);

            NbtReplaceOutcome added = NbtSearchLogic.ReplaceOne (rules, data2 as TagDataNode, replNew, false);
            Eq (added.Deleted, 0, "(в) deleteMatching=false и имя не из списка замен: удалений нет");
            Eq (added.Added, 1, "(в) Added == 1 (новый тег добавлен, конфликта нет)");
            Eq (added.Rejected, 0, "(в) Rejected == 0");
            Eq (added.Matched, 1, "(в) Matched == 1 (правило сработало, но удалять не стали)");
            List<string> after2 = DumpTags (doc2);
            Check (DumpHas (after2, "/level.dat/Data/Difficulty|"), "(в) исходный тег Difficulty ОСТАЛСЯ на месте");
            Check (DumpHas (after2, "probeAdded"), "(в) новый тег probeAdded появился в дереве");

            NbtSearchLogic.AddReplacementTag (replNew, TagType.TAG_STRING, "probeAddedStr", "x", null, out err);
            NbtReplaceOutcome added2 = NbtSearchLogic.ReplaceOne (rules, data2 as TagDataNode, replNew, false);
            Eq (added2.Added, 1, "(в) повторный вызов: добавлен только новый probeAddedStr");
            Eq (added2.Rejected, 1,
                "(в) повторный вызов: probeAdded уже занят ПЕРВОЙ заменой → Rejected == 1 (легаси AddTag не перезаписывает)");
            List<string> after2b = DumpTags (doc2);
            Eq (CountDumpLines (after2b, "/level.dat/Data/probeAdded|TAG_INT"), 1,
                "(в) дубликата probeAdded в дереве НЕТ (корень замен раскрывается ровно один раз — точечная правка слоя)");
            Check (LongOf ((TagCompoundDataNode) data2, "Difficulty") == difficulty, "(в) значение исходного тега не изменилось");

            // ---- (г) коллизия имени при выключенном флаге: Rejected>=1, файл не меняется ----
            string level3 = TempCopy (LevelRel, "rep-collide");
            NbtFileDataNode doc3 = NbtFileDataNode.TryCreateFrom (level3);
            ExpandAll (doc3);
            DataNode data3 = TagsRoot (doc3);

            TagCompoundDataNode replCollide = NbtSearchLogic.CreateReplacementRoot ();
            NbtSearchLogic.AddReplacementTag (replCollide, TagType.TAG_INT, "GameType", "1234", 0, out err);

            List<string> beforeCollide = DumpTags (doc3);
            NbtReplaceOutcome collide = NbtSearchLogic.ReplaceOne (rules, data3 as TagDataNode, replCollide, false);
            Eq (collide.Rejected, 1, "(г) имя занято и не удалялось → Rejected == 1");
            Eq (collide.Added, 0, "(г) Added == 0");
            Eq (collide.Deleted, 0, "(г) Deleted == 0");
            List<string> afterCollide = DumpTags (doc3);
            Eq (string.Join ("\n", afterCollide.ToArray ()), string.Join ("\n", beforeCollide.ToArray ()),
                "(г) ДАМП ДО == ДАМП ПОСЛЕ: легаси AddTag возвращает false и НЕ перезаписывает значение (CompoundTagContainer.cs:43-50)");

            // ---- (д) deleteMatching=true без замен: тег удалён ----
            string level4 = TempCopy (LevelRel, "rep-del");
            NbtFileDataNode doc4 = NbtFileDataNode.TryCreateFrom (level4);
            ExpandAll (doc4);
            DataNode data4 = TagsRoot (doc4);

            NbtReplaceOutcome delOnly = NbtSearchLogic.ReplaceOne (rules, data4 as TagDataNode, NbtSearchLogic.CreateReplacementRoot (), true);
            Check (delOnly.Deleted >= 1, "(д) deleteMatching=true без замен: Deleted >= 1  [факт " + Num (delOnly.Deleted) + "]");
            Eq (delOnly.Added, 0, "(д) Added == 0");
            List<string> afterDel = DumpTags (doc4);
            Check (!DumpHas (afterDel, "/level.dat/Data/Difficulty|"), "(д) в дампе тега Difficulty больше нет");
            Eq (delOnly.Rejected, 0, "(д) Rejected == 0");

            // ---- (ж) сохранение и ПЕРЕЧИТЫВАНИЕ: замена дошла до диска ----
            string level5 = TempCopy (LevelRel, "rep-save");
            NbtFileDataNode doc5 = NbtFileDataNode.TryCreateFrom (level5);
            ExpandAll (doc5);
            DataNode data5 = TagsRoot (doc5);

            TagCompoundDataNode replSave = NbtSearchLogic.CreateReplacementRoot ();
            NbtSearchLogic.AddReplacementTag (replSave, TagType.TAG_BYTE, "Difficulty", "7", 0, out err);

            NbtReplaceOutcome saved = NbtSearchLogic.ReplaceOne (rules, data5 as TagDataNode, replSave, true);
            Check (saved.Deleted >= 1 && saved.Added >= 1, "(ж) замена перед сохранением выполнена");

            doc5.Save ();

            Console.WriteLine ("NOTE   (ж) saved: matched=" + Num (saved.Matched) + " deleted=" + Num (saved.Deleted)
                               + " added=" + Num (saved.Added) + " rejected=" + Num (saved.Rejected)
                               + " modified=" + doc5.IsModified + " размер файла=" + Num (new FileInfo (level5).Length)
                               + " (исходная фикстура 1140 B)");

            NbtFileDataNode reread = NbtFileDataNode.TryCreateFrom (level5);
            Check (reread != null, "(ж) файл перечитан свежим экземпляром NbtFileDataNode");
            if (reread != null) {
                List<string> disk = DumpTags (reread);
                Check (disk.Contains ("/level.dat/Data/Difficulty|TAG_BYTE|Difficulty: 7"),
                       "(ж) на диске Difficulty == 7 — дамп перечитанного файла доказывает, что замена дошла до диска");
                Check (!disk.Contains ("/level.dat/Data/Difficulty|TAG_BYTE|Difficulty: " + Num (difficulty)),
                       "(ж) старого значения " + Num (difficulty) + " на диске нет");
                Eq (CountDumpLines (disk, "/level.dat/Data/Difficulty|TAG_BYTE|"), 1,
                    "(ж) в перечитанном файле ровно один Difficulty — замена не оставила дублей");
            }

            // ---- непрерывный режим ReplaceAll (FindReplace.cs:212-225 и 288-296) ----
            string level6 = TempCopy (LevelRel, "repall");
            NbtFileDataNode doc6 = NbtFileDataNode.TryCreateFrom (level6);
            ExpandAll (doc6);

            string lvlName = StringOf ((TagCompoundDataNode) TagsRoot (doc6), "LevelName");
            RootRule allRules;
            Check (NbtSearchLogic.TryParseRules ("all(string:LevelName=\"" + lvlName + "\")", out allRules, out err),
                   "разбор правила для ReplaceAll (по фактическому LevelName из дампа)");

            TagCompoundDataNode replAll = NbtSearchLogic.CreateReplacementRoot ();
            NbtSearchLogic.AddReplacementTag (replAll, TagType.TAG_STRING, "LevelName", "s9probed", null, out err);

            NbtRuleSearchState state = NbtSearchLogic.BeginRuleSearch (doc6, allRules, false);
            NbtReplaceOutcome agg = NbtSearchLogic.ReplaceAll (allRules, doc6, replAll, true, state);

            Eq (agg.Compounds, 1, "ReplaceAll: обработан 1 компаунд");
            Check (agg.Deleted >= 1 && agg.Added >= 1, "ReplaceAll: Deleted>=1 и Added>=1  [" + Num (agg.Deleted) + "/" + Num (agg.Added) + "]");
            Check (agg.Ended, "ReplaceAll: обход доведён до конца (Ended)");
            Eq (agg.Error, null, "ReplaceAll: ошибок нет");
            Check (agg.Applied, "ReplaceAll: Applied == true");
            Eq (state.TerminateOnDiscover, false, "ReplaceAll выставил TerminateOnDiscover=false (непрерывный режим десктопа)");
            Check (!state.Discovered.Contains ("/level.dat/Data/GameRules"), "ReplaceAll: совпал только Data, не GameRules");

            doc6.Save ();
            NbtFileDataNode reread6 = NbtFileDataNode.TryCreateFrom (level6);
            if (reread6 != null) {
                List<string> disk6 = DumpTags (reread6);
                Check (disk6.Contains ("/level.dat/Data/LevelName|TAG_STRING|LevelName: s9probed"),
                       "ReplaceAll: новое значение LevelName видно в перечитанном файле (запись на диске)");
            }

            // ReplaceAll сам создаёт состояние, если ему передали null
            string level7 = TempCopy (LevelRel, "repall2");
            NbtFileDataNode doc7 = NbtFileDataNode.TryCreateFrom (level7);
            ExpandAll (doc7);
            NbtReplaceOutcome autostate = NbtSearchLogic.ReplaceAll (rules, doc7, null, true, null);
            Check (autostate.Deleted >= 1 && autostate.Added == 0, "ReplaceAll(null state, null замены): удаление выполнено");
            Eq (autostate.Rejected, 0, "ReplaceAll: Rejected == 0");

            // Чужой DiscoverHandler во время ReplaceAll вызывается (обёртка дёргает `previous` перед
            // своей заменой) и ОБЯЗАН быть восстановлен после обхода — иначе UI S9b потерял бы свой
            // хендлер (десктоп в SearchDiscoveryReplaceAllCallback делает те же SelectNode+ReplaceCurrent).
            string level8 = TempCopy (LevelRel, "rep-handler");
            NbtFileDataNode doc8 = NbtFileDataNode.TryCreateFrom (level8);
            ExpandAll (doc8);

            NbtRuleSearchState handlerState = NbtSearchLogic.BeginRuleSearch (doc8, allRules, true);
            int[] hits = new int[1];
            handlerState.DiscoverHandler = delegate (DataNode node) { hits[0]++; };

            NbtReplaceOutcome hagg = NbtSearchLogic.ReplaceAll (allRules, doc8, null, false, handlerState);
            Eq (hits[0], hagg.Compounds,
                "ReplaceAll вызывает ЧУЖОЙ DiscoverHandler на каждом совпадении  [hits=" + Num (hits[0])
                + " compounds=" + Num (hagg.Compounds) + "]");
            Check (handlerState.DiscoverHandler != null, "ReplaceAll восстанавливает DiscoverHandler после обхода");
            Eq (handlerState.TerminateOnDiscover, false, "ReplaceAll: TerminateOnDiscover=false (непрерывный режим)");

            // гейт ReplaceAll на нес-searchable узле
            NbtReplaceOutcome gated = NbtSearchLogic.ReplaceAll (rules, scalarTarget, null, true, null);
            Eq (gated.Error, NbtSearchLogic.ErrorNotSearchable, "ReplaceAll по нес-searchable узлу → текст гейта '" + NbtSearchLogic.ErrorNotSearchable + "'");
            Eq (gated.Compounds, 0, "ReplaceAll по нес-searchable узлу: ни одного компаунда");

            // ---- легаси-факт №2: в каждый компаунд вставляется ОДИН И ТОТ ЖЕ экземпляр TagNode ----
            TagNodeCompound innerA = new TagNodeCompound ();
            TagNodeCompound innerB = new TagNodeCompound ();
            innerA.Add ("probeMark", new TagNodeByte (1));
            innerB.Add ("probeMark", new TagNodeByte (1));

            RootDataNode synthetic = new RootDataNode ();
            synthetic.NamedTagContainer.AddTag (innerA, "probeA");
            synthetic.NamedTagContainer.AddTag (innerB, "probeB");
            ExpandAll (synthetic);

            TagCompoundDataNode nodeA = ChildCompound (synthetic, "probeA");
            TagCompoundDataNode nodeB = ChildCompound (synthetic, "probeB");
            Check (nodeA != null && nodeB != null, "синтетика: два sibling-компаунда с probeMark построены");

            RootRule markRules;
            NbtSearchLogic.TryParseRules ("all(byte:probeMark=1)", out markRules, out err);

            TagCompoundDataNode sharedRepl = NbtSearchLogic.CreateReplacementRoot ();
            NbtSearchLogic.AddReplacementTag (sharedRepl, TagType.TAG_INT, "probeNew", "5", 0, out err);
            TagNode sourceTag = ((TagDataNode) ChildAt (sharedRepl, 0)).Tag;

            NbtRuleSearchState sharedState = NbtSearchLogic.BeginRuleSearch (synthetic, markRules, false);
            NbtReplaceOutcome aggregate = NbtSearchLogic.ReplaceAll (markRules, synthetic, sharedRepl, false, sharedState);

            Eq (aggregate.Compounds, 2, "синтетика ReplaceAll: матчились ОБА компаунда (Compounds == 2)");
            Eq (aggregate.Matched, 2, "синтетика ReplaceAll: Matched == 2");
            Eq (aggregate.Added, 2, "синтетика ReplaceAll: Added == 2");
            Eq (aggregate.Rejected, 0, "синтетика ReplaceAll: Rejected == 0");

            TagNode inA = nodeA.NamedTagContainer.GetTagNode ("probeNew");
            TagNode inB = nodeB.NamedTagContainer.GetTagNode ("probeNew");
            Check (inA != null && inB != null, "синтетика: probeNew появился в обоих компаундах");
            Check (ReferenceEquals (inA, inB),
                   "ЛЕГАСИ-ФАКТ №2 (перенесён сознательно): в оба замещённых компаунда вставлен ОДИН И ТОТ ЖЕ экземпляр TagNode (FindReplace.cs:346-352)");
            Check (ReferenceEquals (inA, sourceTag), "тот же экземпляр — тег из корня замен (его правка отразится во всех вставках)");

            // агрегат NbtReplaceOutcome.Add
            NbtReplaceOutcome a1 = new NbtReplaceOutcome ();
            a1.Compounds = 1; a1.Matched = 2; a1.Deleted = 1; a1.Added = 1; a1.Rejected = 1;
            NbtReplaceOutcome a2 = new NbtReplaceOutcome ();
            a2.Compounds = 3; a2.Matched = 4; a2.Deleted = 2; a2.Added = 3; a2.Rejected = 0;
            a2.Error = "second";
            a1.Add (a2);
            Eq (a1.Compounds + "/" + a1.Matched + "/" + a1.Deleted + "/" + a1.Added + "/" + a1.Rejected, "4/6/3/4/1",
                "NbtReplaceOutcome.Add: счётчики агрегируются");
            Eq (a1.Error, "second", "NbtReplaceOutcome.Add: первый непустой Error сохраняется");
            a1.Add (null);
            Eq (a1.Compounds, 4, "NbtReplaceOutcome.Add(null) — no-op");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  11. Форматы и регэкспы новых строк NBTE-* (настоящие печататели + LogStub)
        // ------------------------------------------------------------------

        private static string Logged (Action emit, out string tag)
        {
            Log.Clear ();
            emit ();
            tag = Log.LastTag ();
            return Log.Last ();
        }

        private static string Logged (Action emit)
        {
            string tag;
            return Logged (emit, out tag);
        }

        private static void Rx (string line, string pattern, string what)
        {
            bool matched = (line != null) && Regex.IsMatch (line, pattern);
            Check (matched, what + (matched ? "" : "  [строка=" + Show (line) + "]"));
        }

        private static Match RxMatch (string line, string pattern)
        {
            return (line == null) ? Match.Empty : Regex.Match (line, pattern);
        }

        private static void LogLineChecks ()
        {
            Console.WriteLine ("--- печать и разбор новых NBTE-* строк (печататели NbtProbeLog + заглушка LogStub) ---");

            string tag;

            // ---------- NBTE-RULES ----------
            string rulesOk = Logged (delegate {
                NbtProbeLog.Rules ("/sdcard/Download/NBTExplorerTest/level.dat", "all(byte:Difficulty=7)", 1, 1, 1, "ok", null);
            }, out tag);
            Eq (tag, "NBTExplorer", "NBTE-RULES: тег NBTExplorer");
            Eq (rulesOk, "NBTE-RULES /sdcard/Download/NBTExplorerTest/level.dat expr=all(byte:Difficulty=7) leaves=1 groups=1 maxdepth=1 result=ok",
                "NBTE-RULES успешная строка — дословно");
            Rx (rulesOk, NbtProbeLog.RulesRx, "NBTE-RULES (ok) разбирается регэкспом RulesRx");

            string rulesErr = Logged (delegate {
                NbtProbeLog.Rules ("/sdcard/x/level.dat", "", 0, 0, -1, "error", NbtSearchLogic.ErrorSemicolon);
            }, out tag);
            Eq (rulesErr, "NBTE-RULES /sdcard/x/level.dat expr=- leaves=0 groups=0 maxdepth=-1 result=error error=';'_is_not_allowed_in_a_rule_expression",
                "NBTE-RULES отказ: expr=-, maxdepth=-1, error санитизирован (пробел → _)");
            Rx (rulesErr, NbtProbeLog.RulesRx, "NBTE-RULES (error) разбирается регэкспом RulesRx");

            string rulesDirty = Logged (delegate {
                NbtProbeLog.Rules ("doc path with spaces", "all( int:a=1 )", 1, 1, 1, "ok", "first line\nsecond line");
            });
            Eq (rulesDirty, "NBTE-RULES doc_path_with_spaces expr=all(_int:a=1_) leaves=1 groups=1 maxdepth=1 result=ok error=first_line¶second_line",
                "NBTE-RULES: путь, expr и error санитизируются (пробел → _, перевод строки → ¶)");
            Rx (rulesDirty, NbtProbeLog.RulesRx, "NBTE-RULES (санитизированный) разбирается регэкспом");

            // ---------- NBTE-SEARCH ----------
            string searchOk = Logged (delegate {
                NbtProbeLog.Search ("/sdcard/Download/NBTExplorerTest/level.dat", NbtSearchLogic.ModeName, "gametype", 3,
                                    "/level.dat/Data/GameType", "end", null);
            }, out tag);
            Eq (tag, "NBTExplorer", "NBTE-SEARCH: тег NBTExplorer");
            Eq (searchOk, "NBTE-SEARCH /sdcard/Download/NBTExplorerTest/level.dat mode=name query=gametype matches=3 cursor=/level.dat/Data/GameType result=end",
                "NBTE-SEARCH успешная строка — дословно");
            Rx (searchOk, NbtProbeLog.SearchRx, "NBTE-SEARCH (end) разбирается регэкспом SearchRx");

            string searchSpaces = Logged (delegate {
                NbtProbeLog.Search ("/x/level.dat", NbtSearchLogic.ModeRule, "all( int:a=1 )", 0, "-", "ok", null);
            });
            Eq (searchSpaces, "NBTE-SEARCH /x/level.dat mode=rule query=all(_int:a=1_) matches=0 cursor=- result=ok",
                "NBTE-SEARCH: пробелы внутри query санитизируются, cursor=- при отсутствии совпадений");
            Rx (searchSpaces, NbtProbeLog.SearchRx, "NBTE-SEARCH (cursor=-) разбирается регэкспом");

            foreach (string mode in new string[] { NbtSearchLogic.ModeName, NbtSearchLogic.ModeValue, NbtSearchLogic.ModeRule }) {
                string lineForMode = Logged (delegate {
                    NbtProbeLog.Search ("/x/level.dat", mode, "q", 1, "/x/y", "ok", null);
                });
                Rx (lineForMode, NbtProbeLog.SearchRx, "NBTE-SEARCH mode=" + mode + " разбирается");
                Match gm = RxMatch (lineForMode, NbtProbeLog.SearchRx);
                Check (gm.Success && gm.Groups[2].Value == mode, "NBTE-SEARCH mode=" + mode + " — группа mode совпала");
            }

            foreach (string result in new string[] { "ok", "end", "cancel", "error" }) {
                string lineForResult = Logged (delegate {
                    NbtProbeLog.Search ("/x/level.dat", NbtSearchLogic.ModeName, "q", 0, "-", result,
                                        (result == "error") ? NbtSearchLogic.ErrorNotSearchable : null);
                });
                Rx (lineForResult, NbtProbeLog.SearchRx, "NBTE-SEARCH result=" + result + " разбирается");
                Match gr = RxMatch (lineForResult, NbtProbeLog.SearchRx);
                Check (gr.Success && gr.Groups[6].Value == result, "NBTE-SEARCH result=" + result + " — группа result совпала");
            }

            string searchErr = Logged (delegate {
                NbtProbeLog.Search ("/x/level.dat", NbtSearchLogic.ModeName, "q", 0, "-", "error", NbtSearchLogic.ErrorNotSearchable);
            });
            Eq (searchErr, "NBTE-SEARCH /x/level.dat mode=name query=q matches=0 cursor=- result=error error=node_is_not_searchable",
                "NBTE-SEARCH отказ: error=node_is_not_searchable");

            // ---------- NBTE-REPLACE ----------
            string replaceOk = Logged (delegate {
                NbtProbeLog.Replaced ("/level.dat/Data", 1, 1, 1, 0, "ok", null);
            }, out tag);
            Eq (tag, "NBTExplorer", "NBTE-REPLACE: тег NBTExplorer");
            Eq (replaceOk, "NBTE-REPLACE /level.dat/Data matched=1 deleted=1 added=1 rejected=0 result=ok", "NBTE-REPLACE успешная строка — дословно");
            Rx (replaceOk, NbtProbeLog.ReplaceRx, "NBTE-REPLACE (ok) разбирается регэкспом ReplaceRx");

            string replaceErr = Logged (delegate {
                NbtProbeLog.Replaced ("/level.dat/Data/Difficulty", 0, 0, 0, 0, "error", NbtSearchLogic.ErrorNotCompound);
            }, out tag);
            Eq (tag, "NBTExplorer", "NBTE-REPLACE (отказ): тег NBTExplorer");
            Eq (replaceErr, "NBTE-REPLACE /level.dat/Data/Difficulty matched=0 deleted=0 added=0 rejected=0 result=error error=replacement_target_is_not_a_compound_tag",
                "NBTE-REPLACE отказ: цель не compound");
            Rx (replaceErr, NbtProbeLog.ReplaceRx, "NBTE-REPLACE (error) разбирается регэкспом ReplaceRx");

            string replaceRejected = Logged (delegate {
                NbtProbeLog.Replaced ("/x/Data", 1, 0, 0, 2, "ok", null);
            });
            Rx (replaceRejected, NbtProbeLog.ReplaceRx, "NBTE-REPLACE rejected=2 разбирается");
            Match grr = RxMatch (replaceRejected, NbtProbeLog.ReplaceRx);
            Check (grr.Success && grr.Groups[5].Value == "2", "NBTE-REPLACE: группа rejected == 2 (счётчик коллизий имён)");

            // ---------- NBTE-REPLACEALL ----------
            string replaceAllOk = Logged (delegate {
                NbtProbeLog.ReplacedAll ("/sdcard/Download/NBTExplorerTest/level.dat", 3, 4, 4, 3, 1, "ok", null);
            }, out tag);
            Eq (tag, "NBTExplorer", "NBTE-REPLACEALL: тег NBTExplorer");
            Eq (replaceAllOk, "NBTE-REPLACEALL /sdcard/Download/NBTExplorerTest/level.dat compounds=3 matched=4 deleted=4 added=3 rejected=1 result=ok",
                "NBTE-REPLACEALL успешная строка — дословно");
            Rx (replaceAllOk, NbtProbeLog.ReplaceAllRx, "NBTE-REPLACEALL (ok) разбирается регэкспом ReplaceAllRx");

            string replaceAllErr = Logged (delegate {
                NbtProbeLog.ReplacedAll ("/x/level.dat", 0, 0, 0, 0, 0, "error", NbtSearchLogic.ErrorNotSearchable);
            });
            Eq (replaceAllErr, "NBTE-REPLACEALL /x/level.dat compounds=0 matched=0 deleted=0 added=0 rejected=0 result=error error=node_is_not_searchable",
                "NBTE-REPLACEALL отказ — дословно");
            Rx (replaceAllErr, NbtProbeLog.ReplaceAllRx, "NBTE-REPLACEALL (error) разбирается регэкспом");

            // NBTE-REPLACE и NBTE-REPLACEALL различаются строго: после `NBTE-REPLACE` обязателен пробел.
            Check (!Regex.IsMatch (replaceAllOk, NbtProbeLog.ReplaceRx), "строка NBTE-REPLACEALL НЕ матчится регэкспом NBTE-REPLACE");
            Check (!Regex.IsMatch (replaceOk, NbtProbeLog.ReplaceAllRx), "строка NBTE-REPLACE НЕ матчится регэкспом NBTE-REPLACEALL");

            // Строки из РЕАЛЬНЫХ итогов работы слоя (тот же путь и те же счётчики, что у MainActivity S9b)
            string level = TempCopy (LevelRel, "logs");
            NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
            if (doc != null) {
                ExpandAll (doc);

                NbtNameValueSearchState st = NbtSearchLogic.BeginNameValueSearch (doc, "gametype", null, true);
                NbtSearchResult r = new NbtSearchResult ();
                NbtSearchLogic.SearchAll (st, r);

                string real = Logged (delegate {
                    NbtProbeLog.Search (doc.NodePath, NbtSearchLogic.SearchModeOf (st), NbtSearchLogic.SearchQueryOf (st),
                                        r.Matches, r.LastPath, NbtSearchLogic.SearchResultToken (r), r.Error);
                });
                Eq (real, "NBTE-SEARCH /level.dat mode=name query=gametype matches=2 cursor=/level.dat/Data/Player/playerGameType result=end",
                    "NBTE-SEARCH из РЕАЛЬНОГО итога обхода копии level.dat ('gametype' находит и Data/GameType, и Data/Player/playerGameType)");
                Eq (r.Matches, 2, "тот же итог в NbtSearchResult: 2 совпадения");
                Eq (r.LastPath, "/level.dat/Data/Player/playerGameType", "курсор — последний discovery-узел (вложенность Player)");
                Rx (real, NbtProbeLog.SearchRx, "реальная NBTE-SEARCH разбирается регэкспом");

                RootRule rules;
                string err;
                NbtSearchLogic.TryParseRules ("all(byte:Difficulty=2)", out rules, out err);
                NbtReplaceOutcome o = NbtSearchLogic.ReplaceOne (rules, TagsRoot (doc) as TagDataNode, NbtSearchLogic.CreateReplacementRoot (), true);

                string realReplace = Logged (delegate {
                    NbtProbeLog.Replaced (o.TargetPath, o.Matched, o.Deleted, o.Added, o.Rejected,
                                          string.IsNullOrEmpty (o.Error) ? "ok" : "error", o.Error);
                });
                Rx (realReplace, NbtProbeLog.ReplaceRx, "реальная NBTE-REPLACE разбирается регэкспом");
                Check (realReplace.Contains ("deleted=" + Num (o.Deleted)) && realReplace.Contains ("matched=" + Num (o.Matched)),
                       "реальная NBTE-REPLACE несёт счётчики итога замены  [" + Show (realReplace) + "]");

                RootRule parsed;
                NbtSearchLogic.TryParseRules ("all( int:GameType=0 )", out parsed, out err);
                string realRules = Logged (delegate {
                    NbtProbeLog.Rules (doc.NodePath, NbtSearchLogic.FormatRules (parsed), NbtSearchLogic.CountLeaves (parsed),
                                       NbtSearchLogic.CountGroups (parsed), NbtSearchLogic.MaxDepth (parsed), "ok", null);
                });
                Eq (realRules, "NBTE-RULES /level.dat expr=all(int:GameType=0) leaves=1 groups=1 maxdepth=1 result=ok",
                    "NBTE-RULES из реального разбора: expr печатается КАНОНИЧЕСКИМ текстом (пробелы входа убраны)");
            }

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  12. Регион-фикстура: поиск по дереву region-узлов
        // ------------------------------------------------------------------

        private static void RegionChecks ()
        {
            Console.WriteLine ("--- поиск по region-дереву (фикстура r.0.0.mca, копия во временном каталоге) ---");

            string region = TempCopy (RegionRel, "region");
            RegionFileDataNode node = RegionFileDataNode.TryCreateFrom (region);
            Check (node != null, "копия r.0.0.mca открыта (RegionFileDataNode.TryCreateFrom)");
            if (node == null) {
                Console.WriteLine ();
                return;
            }

            Check (NbtSearchLogic.IsSearchable (node), "RegionFileDataNode searchable (NodeCapabilities.Search)");
            node.Expand ();
            Eq (node.Nodes.Count, 35, "регион: 35 чанков (тот же эталон, что s7probe/AVD)");

            int levelTotal = CountNamed (node, "Level");
            Console.WriteLine ("  тегов `Level` в дереве чанков: " + Num (levelTotal));
            Check (levelTotal >= 1, "в region-дереве есть именованные compound-теги (обход модели работает)");

            NbtNameValueSearchState st = NbtSearchLogic.BeginNameValueSearch (node, "Level", null, true);
            NbtSearchResult r = new NbtSearchResult ();
            Check (NbtSearchLogic.SearchAll (st, r), "обход region-дерева выполнен");
            Eq (r.Matches, levelTotal, "поиск имени 'Level' по region-дереву даёт столько же совпадений, сколько тегов Level");
            Check (r.LastPath.StartsWith (node.NodePath + "/"), "курсоры — внутри пути region-узла  [" + r.LastPath + "]");
            Check (r.Ended, "region-обход доведён до конца");

            RootRule rules;
            string err;
            Check (NbtSearchLogic.TryParseRules ("all(int:probeNoSuchTag=1)", out rules, out err), "разбор заведомо отсутствующего правила");
            NbtRuleSearchState rs = NbtSearchLogic.BeginRuleSearch (node, rules, true);
            NbtSearchResult rr = new NbtSearchResult ();
            NbtSearchLogic.SearchAll (rs, rr);
            Eq (rr.Matches, 0, "правило по несуществующему тегу в region-дереве: совпадений нет");
            Eq (rr.LastPath, "-", "пустой результат: курсор '-'");

            string line = Logged (delegate {
                NbtProbeLog.Search (node.NodePath, NbtSearchLogic.SearchModeOf (rs), NbtSearchLogic.SearchQueryOf (rs),
                                    rr.Matches, rr.LastPath, NbtSearchLogic.SearchResultToken (rr), rr.Error);
            });
            Rx (line, NbtProbeLog.SearchRx, "NBTE-SEARCH по region-документу разбирается регэкспом");

            Console.WriteLine ();
        }

        // ------------------------------------------------------------------
        //  13. Дисциплина слоя: печать НЕ в NbtSearchLogic.cs
        // ------------------------------------------------------------------

        private static void SourceDisciplineChecks ()
        {
            Console.WriteLine ("--- дисциплина слоя: печать остаётся в NbtProbeLog.cs ---");

            string src = Path.Combine (_repoRoot, "NBTExplorer.Android", "NbtSearchLogic.cs");
            Check (File.Exists (src), "исходник NbtSearchLogic.cs найден для текстового контроля");
            if (!File.Exists (src)) {
                Console.WriteLine ();
                return;
            }

            string text = File.ReadAllText (src);

            Check (!text.Contains ("NbtProbeLog"), "в NbtSearchLogic.cs нет обращений к NbtProbeLog (печатающих вызовов нет)");
            Check (!text.Contains ("Log.Info"), "в NbtSearchLogic.cs нет Log.Info");
            Check (!text.Contains ("Console.Write"), "в NbtSearchLogic.cs нет Console.Write");
            Check (!text.Contains ("Android.Util"), "в NbtSearchLogic.cs нет Android.Util (слой чистый, компилируется net8.0-зондом)");

            string log = Path.Combine (_repoRoot, "NBTExplorer.Android", "NbtProbeLog.cs");
            string logText = File.ReadAllText (log);
            Check (logText.Contains ("NBTE-RULES") && logText.Contains ("NBTE-SEARCH") && logText.Contains ("NBTE-REPLACEALL"),
                   "печататели четырёх новых форматов живут в NbtProbeLog.cs");
            Check (logText.Contains ("NBTE-OPEN") && logText.Contains ("NBTE-TREE") && logText.Contains ("NBTE-SAVE"),
                   "прежние форматы S6/S7/S8 в NbtProbeLog.cs не удалены");
            Check (logText.Contains ("RulesRx") && logText.Contains ("SearchRx") && logText.Contains ("ReplaceAllRx"),
                   "регэкспы новых строк объявлены константами NbtProbeLog (зонд сверяет ИХ, а не свою копию)");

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
            _workDir = Path.Combine (_repoRoot, ".tmp", "s9work",
                                     "run-" + DateTime.Now.ToString ("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                                     + "-" + Guid.NewGuid ().ToString ("N").Substring (0, 8));
            Directory.CreateDirectory (_workDir);

            Console.WriteLine ("s9probe: чистый слой поиска/замены и правил (NBTExplorer.Android\\NbtSearchLogic.cs + NbtProbeLog.cs)");
            Console.WriteLine ("контекст: культура процесса = " + CultureInfo.CurrentCulture.Name
                               + " (легаси-WildcardRule парсится именно текущей культурой — см. раздел «культура»), CodePage="
                               + Encoding.Default.WebName);
            Console.WriteLine ("временный каталог (все мутации только здесь): " + _workDir);
            Console.WriteLine ();

            string levelPath = Fixture (LevelRel);
            string regionPath = Fixture (RegionRel);

            string levelShaBefore = File.Exists (levelPath) ? Sha256 (levelPath) : null;
            string regionShaBefore = File.Exists (regionPath) ? Sha256 (regionPath) : null;
            long levelSizeBefore = File.Exists (levelPath) ? new FileInfo (levelPath).Length : -1;
            long regionSizeBefore = File.Exists (regionPath) ? new FileInfo (regionPath).Length : -1;

            Eq (levelSizeBefore, 1140L, "фикстура level.dat 1_8_3: размер 1140 B");
            Eq (regionSizeBefore, 151552L, "фикстура r.0.0.mca 1_7_10: размер 151 552 B");
            Eq (levelShaBefore, LevelSha, "фикстура level.dat: sha256 совпал с манифестом Tests\\Fixtures\\FIXTURES.md ДО прогона");
            Eq (regionShaBefore, RegionSha, "фикстура r.0.0.mca: sha256 совпал с манифестом ДО прогона");

            try {
                GrammarPositiveChecks ();
                GrammarNegativeChecks ();
                FormatRoundTripChecks ();
                RuleDisplayChecks ();
                TreeChecks ();
                SemanticsChecks ();
                ExpandGateChecks ();
                CultureChecks ();
                NameValueChecks ();
                StepwiseChecks ();
                ReplacementChecks ();
                LogLineChecks ();
                RegionChecks ();
                SourceDisciplineChecks ();
            } finally {
                TryDeleteTree (_workDir);
            }

            string levelShaAfter = File.Exists (levelPath) ? Sha256 (levelPath) : null;
            string regionShaAfter = File.Exists (regionPath) ? Sha256 (regionPath) : null;

            Eq (levelShaAfter, levelShaBefore, "исходный level.dat НЕ изменён (sha256 ДО == ПОСЛЕ)");
            Eq (regionShaAfter, regionShaBefore, "исходный r.0.0.mca НЕ изменён (sha256 ДО == ПОСЛЕ)");

            Console.WriteLine ("Проверок: " + _checks + ", провалено: " + _failed);

            if (_failed == 0) {
                Console.WriteLine ("RESULT: OK");
                return 0;
            }

            Console.WriteLine ("RESULT: FAIL (" + _failed + ")");
            return _failed;
        }
    }
}
