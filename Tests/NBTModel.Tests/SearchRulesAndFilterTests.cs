using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NBTExplorer.Model;
using NBTExplorer.Model.Search;
using Substrate.Nbt;

// Правила поиска/замены (NBTModel/Search/SearchRule.cs) и синтаксис выражений фильтра
// (NBTModel/FilterExpressionParser.cs). Правила строим кодом — так же, как десктопный
// RuleTreeController.cs:94-116 (rule.Name/Value/Operator), и проверяем Matches(...) на реальном
// level.dat 1.8.3 и на синтезированном compound'е.
//
// Что фиксируют тесты (по исходному коду, без «подгонки»):
//   * NumericOperator = { Equals, NotEquals, GreaterThan, LessThan, Any } — операторов >= и <=
//     в модели НЕТ; целые сравниваются через ToTagLong(), вещественные — через ToTagDouble();
//   * правило привязано к ТИПУ тега (IntegralTagRule<TagNodeInt> не сработает на TAG_Long),
//     а свойство TagRule.TagType в Matches(...) не используется;
//   * строковые операторы регистрозависимы (string != / Contains), в отличие от
//     NameValueSearchState, где поиск регистронезависимый;
//   * пустой IntersectRule (и RootRule) матчит любой compound (вакуумная истина), пустой
//     UnionRule — нет; UnionRule вычисляется с коротким замыканием, поэтому matchedNodes
//     заполняется частично;
//   * matchedNodes получает null, если контейнер не раскрыт (GetChild ищет по Nodes);
//   * FilterExpressionParser/FilterExpressionConverter — internal, никем не вызываются, а
//     shunting-yard в Convert зацикливается на цепочках операторов одной приоритетной группы.

namespace NBTExplorer.Tests
{
    public class SearchRulesAndFilterTests
    {
        private const string LevelRel = "1_8_3-survival/level.dat";

        // ---------- синтетический compound для операторов ----------

        private static TagNodeCompound SampleCompound ()
        {
            TagNodeCompound c = new TagNodeCompound();
            c.Add("onFire", new TagNodeByte(1));
            c.Add("Air", new TagNodeShort(300));
            c.Add("Score", new TagNodeInt(42));
            c.Add("LastPlayed", new TagNodeLong(1428128499967L));
            c.Add("Health", new TagNodeFloat(20.5f));
            c.Add("Speed", new TagNodeFloat(0.1f));
            c.Add("Damage", new TagNodeDouble(7.25));
            c.Add("Weight", new TagNodeDouble(8));
            c.Add("id", new TagNodeString("Creeper"));
            c.Add("pos", new TagNodeCompound());
            c.Add("Items", new TagNodeList(TagType.TAG_INT));
            c.Add("BB", new TagNodeIntArray(new int[] { 1, 2 }));
            return c;
        }

        /// <summary>Файл search-rules.dat (несжатый) с одним корневым compound "sample": у детей
        /// есть настоящий родитель-контейнер, поэтому matchedNodes сравниваются по NodeName.</summary>
        private static NbtFileDataNode OpenSampleFile (string owner, out TagCompoundDataNode sample)
        {
            string path = TestEnv.WorkPath(owner, "search-rules.dat");
            TagNodeCompound root = new TagNodeCompound();
            root.Add("sample", SampleCompound());
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                new NbtTree(root, "").WriteTo(fs);

            NbtFileDataNode file = NbtFileDataNode.TryCreateFrom(path);
            Assert.NotNull(file, "TryCreateFrom(search-rules.dat)");
            file.Expand();
            sample = (TagCompoundDataNode)ModelApi.Find(file, "sample");
            sample.Expand();   // GetChild ищёт по Nodes: без Expand правила работали бы «вслепую» (см. отдельный тест)
            Assert.True(sample.IsExpanded, "sample раскрыт");
            Assert.AreEqual(12, sample.TagCount, "число тегов в sample");
            return file;
        }

        private static TagCompoundDataNode CompoundWith (TagNode tag, string name)
        {
            TagNodeCompound c = new TagNodeCompound();
            c.Add(name, tag);
            TagCompoundDataNode node = new TagCompoundDataNode(c);
            node.Expand();
            return node;
        }

        private static bool Match (SearchRule rule, TagCompoundDataNode container, List<TagDataNode> matched)
        {
            return rule.Matches(container, matched);
        }

        // ---------- числовые операторы ----------

        [Test("числовые операторы модели: =, !=, >, <, ANY; операторов >= и <= в SearchRule нет")]
        public void NumericOperatorsAndTheirStrings ()
        {
            TagCompoundDataNode sample;
            OpenSampleFile(nameof(NumericOperatorsAndTheirStrings), out sample);

            Assert.Sequence(new[] { "Any", "Equals", "GreaterThan", "LessThan", "NotEquals" },
                Enum.GetNames(typeof(NumericOperator)).OrderBy(n => n, StringComparer.Ordinal).ToList(),
                "NumericOperator — ровно 5 значений, >=/<= отсутствуют как класс");
            Assert.AreEqual(5, SearchRule.NumericOpStrings.Count, "таблица строк числовых операторов");
            Assert.AreEqual("=", SearchRule.NumericOpStrings[NumericOperator.Equals], "строка Equals");
            Assert.AreEqual("!=", SearchRule.NumericOpStrings[NumericOperator.NotEquals], "строка NotEquals");
            Assert.AreEqual(">", SearchRule.NumericOpStrings[NumericOperator.GreaterThan], "строка GreaterThan");
            Assert.AreEqual("<", SearchRule.NumericOpStrings[NumericOperator.LessThan], "строка LessThan");
            Assert.AreEqual("ANY", SearchRule.NumericOpStrings[NumericOperator.Any], "строка Any");

            IntTagRule score = new IntTagRule { Name = "Score" };
            List<TagDataNode> matched = new List<TagDataNode>();

            score.Operator = NumericOperator.Equals; score.Value = 42;
            Assert.True(Match(score, sample, matched), "Score = 42");
            Assert.AreEqual(1, matched.Count, "совпадение добавлено в matchedNodes");
            Assert.AreEqual("Score", matched[0].NodeName, "matchedNodes содержит сам узел тега");

            score.Value = 43;
            Assert.False(Match(score, sample, new List<TagDataNode>()), "Score = 43 → нет");

            score.Operator = NumericOperator.NotEquals; score.Value = 42;
            Assert.False(Match(score, sample, new List<TagDataNode>()), "Score != 42 → нет");
            score.Value = 43;
            Assert.True(Match(score, sample, new List<TagDataNode>()), "Score != 43 → да");

            // строгие > и <: граничное значение не входит
            score.Operator = NumericOperator.GreaterThan; score.Value = 41;
            Assert.True(Match(score, sample, new List<TagDataNode>()), "Score > 41");
            score.Value = 42;
            Assert.False(Match(score, sample, new List<TagDataNode>()), "Score > 42 → нет (>= не поддерживается)");
            score.Operator = NumericOperator.LessThan; score.Value = 43;
            Assert.True(Match(score, sample, new List<TagDataNode>()), "Score < 43");
            score.Value = 42;
            Assert.False(Match(score, sample, new List<TagDataNode>()), "Score < 42 → нет (<= не поддерживается)");

            score.Operator = NumericOperator.Any; score.Value = 0;
            Assert.True(Match(score, sample, new List<TagDataNode>()), "ANY игнорирует Value");

            // целые идут через ToTagLong → отрицательные значения корректны
            LongTagRule last = new LongTagRule { Name = "LastPlayed", Operator = NumericOperator.GreaterThan, Value = 1000000L };
            Assert.True(Match(last, sample, new List<TagDataNode>()), "LastPlayed > 1000000");
            LongTagRule neg = new LongTagRule { Name = "neg", Operator = NumericOperator.LessThan, Value = 0 };
            Assert.True(Match(neg, CompoundWith(new TagNodeLong(-5), "neg"), new List<TagDataNode>()), "TAG_Long −5 < 0");

            // повторное совпадение не дублируется (проверка matchedNodes.Contains)
            List<TagDataNode> twice = new List<TagDataNode>();
            IntTagRule eq = new IntTagRule { Name = "Score", Operator = NumericOperator.Equals, Value = 42 };
            Match(eq, sample, twice);
            Match(eq, sample, twice);
            Assert.AreEqual(1, twice.Count, "duplicate-защита matchedNodes");
        }

        [Test("правила привязаны к типу тега: IntTagRule не сработает на TAG_Long и наоборот")]
        public void RulesAreStrictAboutTagType ()
        {
            TagCompoundDataNode sample;
            OpenSampleFile(nameof(RulesAreStrictAboutTagType), out sample);

            Assert.True(Match(new ByteTagRule { Name = "onFire", Operator = NumericOperator.Equals, Value = 1 }, sample, new List<TagDataNode>()), "TAG_Byte ↔ ByteTagRule");
            Assert.True(Match(new ShortTagRule { Name = "Air", Operator = NumericOperator.Equals, Value = 300 }, sample, new List<TagDataNode>()), "TAG_Short ↔ ShortTagRule");
            Assert.True(Match(new IntTagRule { Name = "Score", Operator = NumericOperator.Equals, Value = 42 }, sample, new List<TagDataNode>()), "TAG_Int ↔ IntTagRule");
            Assert.True(Match(new LongTagRule { Name = "LastPlayed", Operator = NumericOperator.Equals, Value = 1428128499967L }, sample, new List<TagDataNode>()), "TAG_Long ↔ LongTagRule");
            Assert.True(Match(new StringTagRule { Name = "id", Operator = StringOperator.Equals, Value = "Creeper" }, sample, new List<TagDataNode>()), "TAG_String ↔ StringTagRule");

            Assert.False(Match(new IntTagRule { Name = "LastPlayed", Operator = NumericOperator.Any }, sample, new List<TagDataNode>()), "Any-IntTagRule на TAG_Long → нет");
            Assert.False(Match(new LongTagRule { Name = "Score", Operator = NumericOperator.Any }, sample, new List<TagDataNode>()), "Any-LongTagRule на TAG_Int → нет");
            Assert.False(Match(new ByteTagRule { Name = "Score", Operator = NumericOperator.Any }, sample, new List<TagDataNode>()), "Byte-правило на TAG_Int → нет");
            Assert.False(Match(new StringTagRule { Name = "Score", Operator = StringOperator.Any }, sample, new List<TagDataNode>()), "String-правило на TAG_Int → нет");
            Assert.False(Match(new IntTagRule { Name = "NoSuchTag", Operator = NumericOperator.Any }, sample, new List<TagDataNode>()), "правило по несуществующему имени → нет");
            Assert.False(Match(new IntTagRule { Name = "BB", Operator = NumericOperator.Any }, sample, new List<TagDataNode>()), "TAG_Int_Array не матчится числовым правилом");

            // легаси-факт: TagType у правила декларативен — Matches(...) смотрит только на дженерик-тип
            IntTagRule wrongType = new IntTagRule {
                Name = "Score",
                TagType = TagType.TAG_BYTE,
                Operator = NumericOperator.Equals,
                Value = 42,
            };
            Assert.True(Match(wrongType, sample, new List<TagDataNode>()), "rule.TagType не участвует в Matches (свойство только для UI)");
        }

        [Test("вещественные правила: float widened-to-double, точность TAG_Float 0.1 теряется")]
        public void FloatAndDoubleRulesAndPrecision ()
        {
            TagCompoundDataNode sample;
            OpenSampleFile(nameof(FloatAndDoubleRulesAndPrecision), out sample);

            Assert.True(Match(new DoubleTagRule { Name = "Damage", Operator = NumericOperator.Equals, Value = 7.25 }, sample, new List<TagDataNode>()),
                "TAG_Double 7.25 = 7.25");
            Assert.False(Match(new DoubleTagRule { Name = "Damage", Operator = NumericOperator.Equals, Value = 7.5 }, sample, new List<TagDataNode>()),
                "TAG_Double 7.25 ≠ 7.5");
            Assert.True(Match(new DoubleTagRule { Name = "Weight", Operator = NumericOperator.GreaterThan, Value = 7 }, sample, new List<TagDataNode>()),
                "TAG_Double 8 > 7");
            Assert.False(Match(new FloatTagRule { Name = "Damage", Operator = NumericOperator.Any }, sample, new List<TagDataNode>()),
                "FloatTagRule на TAG_Double → нет (тип строгий)");
            Assert.True(Match(new FloatTagRule { Name = "Health", Operator = NumericOperator.Equals, Value = 20.5 }, sample, new List<TagDataNode>()),
                "TAG_Float 20.5f представим в double точно → совпадение");
            Assert.False(Match(new FloatTagRule { Name = "Speed", Operator = NumericOperator.Equals, Value = 0.1 }, sample, new List<TagDataNode>()),
                "TAG_Float 0.1f widened-to-double = 0.10000000149011612 ≠ 0.1 → типичный ложный негатив правила");
            Assert.True(Match(new FloatTagRule { Name = "Speed", Operator = NumericOperator.Equals, Value = (double)0.1f }, sample, new List<TagDataNode>()),
                "то же сравнение с (double)0.1f совпадает");
            Assert.True(Match(new FloatTagRule { Name = "Speed", Operator = NumericOperator.GreaterThan, Value = 0.1 }, sample, new List<TagDataNode>()),
                "0.1f widened больше, чем 0.1");

            // Ловушка на реальной фикстуре (значения из эталонного дампа NBTUtil, report.md §4):
            //   <f> flySpeed: 0,05   → TAG_Float 0.05f
            //   <d> Base: 0,10000000149011612 (Attributes[2]) → TAG_Double, сохранённый Minecraft из float
            NbtFileDataNode level = NbtFileDataNode.TryCreateFrom(TestEnv.WorkCopy(nameof(FloatAndDoubleRulesAndPrecision), LevelRel));
            Assert.NotNull(level, "TryCreateFrom(level.dat)");

            TagCompoundDataNode abilities = (TagCompoundDataNode)ModelApi.Find(level, "Data", "Player", "abilities");
            abilities.Expand();
            Assert.AreEqual(TagType.TAG_FLOAT, ModelApi.TagTypeOf(abilities, "flySpeed"), "flySpeed — TAG_Float (<f> в эталонном дампе)");
            Assert.False(Match(new FloatTagRule { Name = "flySpeed", Operator = NumericOperator.Equals, Value = 0.05 }, abilities, new List<TagDataNode>()),
                "flySpeed=0.05f: правило со значением 0.05 не срабатывает из-за расширения float→double");
            Assert.True(Match(new FloatTagRule { Name = "flySpeed", Operator = NumericOperator.Equals, Value = (double)0.05f }, abilities, new List<TagDataNode>()),
                "flySpeed совпадает с (double)0.05f");
            Assert.False(Match(new DoubleTagRule { Name = "flySpeed", Operator = NumericOperator.Any }, abilities, new List<TagDataNode>()),
                "DoubleTagRule на TAG_Float → нет (тип строгий)");

            TagCompoundDataNode mov = (TagCompoundDataNode)ModelApi.Find(level, "Data", "Player", "Attributes", "2");
            mov.Expand();
            Assert.AreEqual("Name: generic.movementSpeed", ModelApi.Display(mov, "Name"),
                "Attributes[2] — movementSpeed по эталонному дампу NBTUtil");
            Assert.AreEqual(TagType.TAG_DOUBLE, ModelApi.TagTypeOf(mov, "Base"), "Base — TAG_Double (<d> в эталонном дампе)");
            Assert.False(Match(new DoubleTagRule { Name = "Base", Operator = NumericOperator.Equals, Value = 0.1 }, mov, new List<TagDataNode>()),
                "Base ≠ 0.1: в сохранении лежит 0.10000000149011612 (float-шум, внесённый Minecraft)");
            Assert.True(Match(new DoubleTagRule { Name = "Base", Operator = NumericOperator.Equals, Value = 0.10000000149011612 }, mov, new List<TagDataNode>()),
                "Base совпадает с точным значением из дампа");
            Assert.True(Match(new DoubleTagRule { Name = "Base", Operator = NumericOperator.Equals, Value = (double)0.1f }, mov, new List<TagDataNode>()),
                "то же значение равно (double)0.1f");
            Assert.True(Match(new DoubleTagRule { Name = "Base", Operator = NumericOperator.GreaterThan, Value = 0.1 }, mov, new List<TagDataNode>()),
                "Base > 0.1 — следствие float-шума");

            // правила работают и на реальном сохранении: Data — это TagCompoundDataNode
            TagCompoundDataNode data = (TagCompoundDataNode)ModelApi.Find(level, "Data");
            data.Expand();
            RootRule root = new RootRule();
            root.Rules.Add(new IntTagRule { Name = "SpawnX", Operator = NumericOperator.Equals, Value = 200 });
            root.Rules.Add(new StringTagRule { Name = "LevelName", Operator = StringOperator.Equals, Value = "1.8.3-survival" });
            root.Rules.Add(new ByteTagRule { Name = "Difficulty", Operator = NumericOperator.NotEquals, Value = 0 });
            List<TagDataNode> matched = new List<TagDataNode>();
            Assert.True(Match(root, data, matched), "корневое правило на реальном level.dat");
            Assert.Sequence(new[] { "Difficulty", "LevelName", "SpawnX" },
                matched.Select(m => m.NodeName).OrderBy(n => n, StringComparer.Ordinal).ToList(),
                "matchedNodes с реального level.dat (порядок добавления — по правилам, сверяем sorted)");
            Assert.False(Match(new IntTagRule { Name = "SpawnX", Operator = NumericOperator.Equals, Value = 1 }, data, new List<TagDataNode>()),
                "отрицательный кейс на фикстуре: SpawnX=200, а не 1");
            Assert.False(Match(new IntTagRule { Name = "SpawnX", Operator = NumericOperator.GreaterThan, Value = 200 }, data, new List<TagDataNode>()),
                "строгий GreaterThan на граничном 200 → нет");
        }

        [Test("строковые операторы: =, !=, Contains, NotContains, Begins With, Ends With, ANY (регистрозависимо)")]
        public void StringRuleOperators ()
        {
            TagCompoundDataNode sample;
            OpenSampleFile(nameof(StringRuleOperators), out sample);

            Assert.AreEqual(7, SearchRule.StringOpStrings.Count, "таблица строковых операторов");
            Assert.Sequence(new[] { "!=", "=", "ANY", "Begins With", "Contains", "Does not Contain", "Ends With" },
                SearchRule.StringOpStrings.Values.OrderBy(s => s, StringComparer.Ordinal).ToList(), "строки StringOperator");

            StringTagRule id = new StringTagRule { Name = "id" };
            id.Operator = StringOperator.Equals; id.Value = "Creeper";
            Assert.True(Match(id, sample, new List<TagDataNode>()), "id = \"Creeper\"");
            id.Value = "creeper";
            Assert.False(Match(id, sample, new List<TagDataNode>()), "регистр значим: id = \"creeper\" → нет");

            id.Operator = StringOperator.NotEquals; id.Value = "Skeleton";
            Assert.True(Match(id, sample, new List<TagDataNode>()), "id != \"Skeleton\"");
            id.Operator = StringOperator.Contains; id.Value = "eep";
            Assert.True(Match(id, sample, new List<TagDataNode>()), "id Contains \"eep\"");
            id.Operator = StringOperator.NotContains; id.Value = "zz";
            Assert.True(Match(id, sample, new List<TagDataNode>()), "id Does not Contain \"zz\"");
            id.Operator = StringOperator.NotContains; id.Value = "eep";
            Assert.False(Match(id, sample, new List<TagDataNode>()), "id Does not Contain \"eep\" → нет");
            id.Operator = StringOperator.StartsWith; id.Value = "Cre";
            Assert.True(Match(id, sample, new List<TagDataNode>()), "id Begins With \"Cre\"");
            id.Operator = StringOperator.StartsWith; id.Value = "cre";
            Assert.False(Match(id, sample, new List<TagDataNode>()), "Begins With регистрозависим");
            id.Operator = StringOperator.EndsWith; id.Value = "per";
            Assert.True(Match(id, sample, new List<TagDataNode>()), "id Ends With \"per\"");
            id.Operator = StringOperator.Any; id.Value = null;
            Assert.True(Match(id, sample, new List<TagDataNode>()), "ANY не требует значения");
        }

        [Test("WildcardRule: ветвление по фактическому типу тега; составные типы не матчатся никогда")]
        public void WildcardRuleDispatchByTagType ()
        {
            TagCompoundDataNode sample;
            OpenSampleFile(nameof(WildcardRuleDispatchByTagType), out sample);

            Assert.AreEqual(3, SearchRule.WildcardOpStrings.Count, "таблица wildcard-операторов");
            Assert.Sequence(new[] { "!=", "=", "ANY" },
                SearchRule.WildcardOpStrings.Values.OrderBy(s => s, StringComparer.Ordinal).ToList(), "строки WildcardOperator");

            Assert.True(Match(new WildcardRule { Name = "Score", Operator = WildcardOperator.Equals, Value = "42" }, sample, new List<TagDataNode>()),
                "TAG_Int по строке \"42\" (long.Parse)");
            Assert.False(Match(new WildcardRule { Name = "Score", Operator = WildcardOperator.Equals, Value = "43" }, sample, new List<TagDataNode>()),
                "TAG_Int ≠ 43");
            Assert.True(Match(new WildcardRule { Name = "Score", Operator = WildcardOperator.NotEquals, Value = "43" }, sample, new List<TagDataNode>()),
                "TAG_Int != 43");
            Assert.True(Match(new WildcardRule { Name = "LastPlayed", Operator = WildcardOperator.Any, Value = null }, sample, new List<TagDataNode>()),
                "TAG_Long ANY");
            Assert.True(Match(new WildcardRule { Name = "Weight", Operator = WildcardOperator.Equals, Value = "8" }, sample, new List<TagDataNode>()),
                "TAG_Double по целочисленной строке «8» (double.Parse, разделитель не нужен)");
            Assert.True(Match(new WildcardRule { Name = "id", Operator = WildcardOperator.Equals, Value = "Creeper" }, sample, new List<TagDataNode>()),
                "TAG_STRING по значению");
            Assert.True(Match(new WildcardRule { Name = "id", Operator = WildcardOperator.Any, Value = null }, sample, new List<TagDataNode>()),
                "TAG_STRING ANY");

            // составные и массивные типы в switch не описаны → матч невозможен даже для ANY
            foreach (string name in new[] { "pos", "Items", "BB" })
                Assert.False(Match(new WildcardRule { Name = name, Operator = WildcardOperator.Any, Value = null }, sample, new List<TagDataNode>()),
                    name + " (составной/массивный тип) не матчится wildcard-правилом");

            // неразбираемое числовое значение проглатывается catch → нет
            Assert.False(Match(new WildcardRule { Name = "Score", Operator = WildcardOperator.Equals, Value = "не-число" }, sample, new List<TagDataNode>()),
                "long.Parse падает в catch → false");
            Assert.False(Match(new WildcardRule { Name = "NoSuchTag", Operator = WildcardOperator.Any, Value = null }, sample, new List<TagDataNode>()),
                "несуществующее имя → false");
        }

        [Test("легаси: wildcard-правило парсит число в текущей культуре процесса (double.Parse без культуры)")]
        public void NumericRuleParsingFollowsCurrentCulture ()
        {
            TagCompoundDataNode node = CompoundWith(new TagNodeDouble(1.5), "dval");

            string text = "1.5";
            double cultureParsed;
            bool cultureParses = double.TryParse(text, CultureInfo.CurrentCulture, out cultureParsed);
            double invariantParsed = double.Parse(text, CultureInfo.InvariantCulture);
            Assert.AreEqual(1.5, invariantParsed, "инвариантная интерпретация «1.5» = 1.5");

            // WildcardRule использует double.Parse(string) БЕЗ указания культуры
            bool matched = Match(new WildcardRule { Name = "dval", Operator = WildcardOperator.Equals, Value = text }, node, new List<TagDataNode>());
            Assert.AreEqual(cultureParses && cultureParsed == 1.5, matched,
                "результат wildcard-правила равен интерпретации текущей культуры (" + CultureInfo.CurrentCulture.Name + ")");

            if (!cultureParses || cultureParsed != invariantParsed)
                Assert.False(matched, "в культуре, где «.» не десятичный разделитель, правило НЕ находит 1.5, хотя инвариантно совпало бы");
            else
                Assert.True(matched, "в культуре с «.»-разделителем правило находит 1.5");
        }

        [Test("групповые правила: RootRule=Match All, Intersect, Union, вложенность и короткое замыкание")]
        public void GroupRulesSemantics ()
        {
            TagCompoundDataNode sample;
            OpenSampleFile(nameof(GroupRulesSemantics), out sample);

            Assert.AreEqual("Search Rules", new RootRule().NodeDisplay, "подпись RootRule");
            Assert.AreEqual("Match All", new IntersectRule().NodeDisplay, "подпись IntersectRule");
            Assert.AreEqual("Match Any", new UnionRule().NodeDisplay, "подпись UnionRule");
            Assert.True(new RootRule() is IntersectRule, "RootRule наследует IntersectRule");
            Assert.True(new RootRule().CanAddRules, "групповые правила расширяемы");
            Assert.False(new IntTagRule { Name = "x" }.CanAddRules, "листовые правила не расширяемы");

            // пустая группа «Match All» истинна вакуумно, пустая «Match Any» — ложна
            Assert.True(Match(new IntersectRule(), sample, new List<TagDataNode>()), "пустой Intersect → true (легаси-вакуум)");
            Assert.True(Match(new RootRule(), sample, new List<TagDataNode>()), "пустой RootRule → true для ЛЮБОГО compound");
            Assert.False(Match(new UnionRule(), sample, new List<TagDataNode>()), "пустой Union → false");

            IntersectRule and = new IntersectRule();
            and.Rules.Add(new IntTagRule { Name = "Score", Operator = NumericOperator.GreaterThan, Value = 10 });
            and.Rules.Add(new StringTagRule { Name = "id", Operator = StringOperator.Equals, Value = "Creeper" });
            List<TagDataNode> andMatched = new List<TagDataNode>();
            Assert.True(Match(and, sample, andMatched), "пересечение двух выполненных правил");
            Assert.Sequence(new[] { "Score", "id" }, andMatched.Select(m => m.NodeName).ToList(), "порядок matchedNodes = порядок правил");

            and.Rules.Add(new ShortTagRule { Name = "Air", Operator = NumericOperator.Equals, Value = 0 });
            Assert.False(Match(and, sample, new List<TagDataNode>()), "одно невыполненное правило (Air=300 ≠ 0) ломает пересечение");

            UnionRule or = new UnionRule();
            or.Rules.Add(new IntTagRule { Name = "Score", Operator = NumericOperator.Equals, Value = 0 });
            or.Rules.Add(new ByteTagRule { Name = "onFire", Operator = NumericOperator.Equals, Value = 1 });
            List<TagDataNode> orMatched = new List<TagDataNode>();
            Assert.True(Match(or, sample, orMatched), "объединение: второе правило выполнилось");
            Assert.Sequence(new[] { "onFire" }, orMatched.Select(m => m.NodeName).ToList(),
                "первое невыполненное правило ничего не добавило");

            // короткое замыкание Union: первое выполненное правило останавливает обход
            UnionRule shortcircuit = new UnionRule();
            List<string> seen = new List<string>();
            shortcircuit.Rules.Add(new LoggingRule("Score", true, seen));
            shortcircuit.Rules.Add(new LoggingRule("id", true, seen));
            Assert.True(Match(shortcircuit, sample, new List<TagDataNode>()), "union истинен на первом же выполненном правиле");
            Assert.Sequence(new[] { "Score" }, seen, "второе правило не вызывалось (короткое замыкание)");

            // короткое замыкание Intersect: первое невыполненное правило останавливает обход
            IntersectRule andShort = new IntersectRule();
            List<string> seenAnd = new List<string>();
            andShort.Rules.Add(new LoggingRule("Score", false, seenAnd));
            andShort.Rules.Add(new LoggingRule("id", true, seenAnd));
            Assert.False(Match(andShort, sample, new List<TagDataNode>()), "intersect ложен на первом невыполненном правиле");
            Assert.Sequence(new[] { "Score" }, seenAnd, "второе правило не вызывалось");

            // вложенность: Root( And( Int>10, Or( String, Wildcard ) ) )
            RootRule root = new RootRule();
            IntersectRule inner = new IntersectRule();
            inner.Rules.Add(new IntTagRule { Name = "Score", Operator = NumericOperator.GreaterThan, Value = 10 });
            UnionRule innerOr = new UnionRule();
            innerOr.Rules.Add(new StringTagRule { Name = "id", Operator = StringOperator.StartsWith, Value = "Cre" });
            innerOr.Rules.Add(new WildcardRule { Name = "Air", Operator = WildcardOperator.Equals, Value = "300" });
            inner.Rules.Add(innerOr);
            root.Rules.Add(inner);
            List<TagDataNode> nested = new List<TagDataNode>();
            Assert.True(Match(root, sample, nested), "вложенная конструкция");
            Assert.Sequence(new[] { "Score", "id" }, nested.Select(m => m.NodeName).ToList(),
                "union внутри intersect добавил только своё первое выполненное правило");

            // матчится только compound: правило нельзя применить к «файловому» узлу напрямую —
            // Matches принимает TagCompoundDataNode (легаси-сигнатура)
            NbtFileDataNode file = OpenSampleFile(nameof(GroupRulesSemantics) + "File", out sample);
            Assert.True(Match(new RootRule(), (TagCompoundDataNode)ModelApi.Find(file, "sample"), new List<TagDataNode>()),
                "compound-потомок файла — валидный контейнер");
        }

        /// <summary>Вспомогательное правило, фиксирующее сам факт вызова Matches
        /// (для проверки короткого замыкания групповых правил).</summary>
        private class LoggingRule : SearchRule
        {
            private readonly string _name;
            private readonly bool _result;
            private readonly List<string> _seen;

            public LoggingRule (string name, bool result, List<string> seen)
            {
                _name = name;
                _result = result;
                _seen = seen;
            }

            public override string NodeDisplay { get { return _name; } }

            public override bool Matches (TagCompoundDataNode container, List<TagDataNode> matchedNodes)
            {
                _seen.Add(_name);
                return _result;
            }
        }

        [Test("подписи правил (NodeDisplay) — текст, который показывает дерево правил в UI")]
        public void RuleDisplayTexts ()
        {
            Assert.AreEqual("Score = 42", new IntTagRule { Name = "Score", Operator = NumericOperator.Equals, Value = 42 }.NodeDisplay, "int-правило");
            Assert.AreEqual("Score ANY ", new IntTagRule { Name = "Score", Operator = NumericOperator.Any }.NodeDisplay,
                "ANY: формат «{0} {1} {2}» с пустым третьим полем даёт завершающий пробел");
            Assert.AreEqual("Air != 300", new ShortTagRule { Name = "Air", Operator = NumericOperator.NotEquals, Value = 300 }.NodeDisplay, "short-правило");
            Assert.AreEqual("LastPlayed > 5", new LongTagRule { Name = "LastPlayed", Operator = NumericOperator.GreaterThan, Value = 5 }.NodeDisplay, "long-правило");
            Assert.AreEqual("Damage < 7", new DoubleTagRule { Name = "Damage", Operator = NumericOperator.LessThan, Value = 7 }.NodeDisplay, "double-правило");
            Assert.AreEqual("id = \"Creeper\"", new StringTagRule { Name = "id", Operator = StringOperator.Equals, Value = "Creeper" }.NodeDisplay, "string-правило: значение в кавычках");
            Assert.AreEqual("id Contains \"eep\"", new StringTagRule { Name = "id", Operator = StringOperator.Contains, Value = "eep" }.NodeDisplay, "Contains — значение тоже в кавычках");
            Assert.AreEqual("id ANY ", new StringTagRule { Name = "id", Operator = StringOperator.Any }.NodeDisplay, "string ANY без значения");
            Assert.AreEqual("Score = 42", new WildcardRule { Name = "Score", Operator = WildcardOperator.Equals, Value = "42" }.NodeDisplay, "wildcard — без кавычек");
            Assert.AreEqual("Score ANY ", new WildcardRule { Name = "Score", Operator = WildcardOperator.Any }.NodeDisplay, "wildcard ANY");
        }

        [Test("легаси-ловушка: правило по нераскрытому контейнеру даёт true и добавляет null в matchedNodes")]
        public void UnexpandedContainerProducesNullMatchEntry ()
        {
            TagCompoundDataNode closed = new TagCompoundDataNode(SampleCompound());
            Assert.False(closed.IsExpanded, "контейнер намеренно не раскрыт");

            List<TagDataNode> matched = new List<TagDataNode>();
            IntTagRule score = new IntTagRule { Name = "Score", Operator = NumericOperator.Equals, Value = 42 };
            Assert.True(Match(score, closed, matched),
                "легаси-факт: Matches опирается на TagNode-дерево (NamedTagContainer) и возвращает true");
            Assert.AreEqual(1, matched.Count, "в matchedNodes добавлен один элемент");
            Assert.IsNull(matched[0],
                "легаси-факт: GetChild не нашёл узел (Nodes пусты) → в список добавлен null; десктопный " +
                "FindReplace.ReplaceCurrent обратился бы к replNode.NodeName и получил NullReferenceException");
        }

        // ---------- парсер выражений фильтра ----------

        private const string ConverterTypeName = "NBTExplorer.Model.FilterExpressionConverter";
        private const string ParserTypeName = "NBTExplorer.Model.FilterExpressionParser";

        private static Type ModelType (string name)
        {
            return typeof(DataNode).Assembly.GetType(name, throwOnError: false);
        }

        private static MethodInfo ConverterConvert ()
        {
            Type converter = ModelType(ConverterTypeName);
            Assert.NotNull(converter, "тип " + ConverterTypeName + " присутствует в сборке модели");
            MethodInfo m = converter.GetMethod("Convert", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(m, "у FilterExpressionConverter есть статический Convert(List<string>)");
            return m;
        }

        private static List<string> ConvertTokens (MethodInfo convert, List<string> tokens)
        {
            object raw = convert.Invoke(null, new object[] { tokens });
            return ((IEnumerable)raw).Cast<object>().Select(o => o.ToString()).ToList();
        }

        private static Exception InvokeExpectingError (MethodInfo convert, List<string> tokens)
        {
            try {
                convert.Invoke(null, new object[] { tokens });
            } catch (TargetInvocationException tie) {
                return tie.InnerException ?? tie;
            } catch (Exception ex) {
                return ex;
            }
            throw new TestFailureException("ожидалось исключение, но Convert(" + string.Join(" ", tokens) + ") вернул результат");
        }

        [Test("фильтры в модели не реализованы: оба парсера internal, их Parse закомментирован, вызовов нет")]
        public void FilterParserIsInternalAndUnused ()
        {
            Type parser = ModelType(ParserTypeName);
            Type converter = ModelType(ConverterTypeName);
            Assert.NotNull(parser, "тип " + ParserTypeName + " присутствует в сборке модели");

            Assert.False(parser.IsPublic, "FilterExpressionParser — internal (UI/Android не может вызвать напрямую)");
            Assert.False(converter.IsPublic, "FilterExpressionConverter — internal");
            Assert.AreEqual(0, parser.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length,
                "публичных объявленных методов у FilterExpressionParser нет: единственный Parse закомментирован в исходнике");
            Assert.AreEqual(1, parser.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Length,
                "конструктор только неявный, без параметров");
            Assert.AreEqual(0, parser.GetConstructors(BindingFlags.Public | BindingFlags.Instance)[0].GetParameters().Length,
                "неявный конструктор без параметров");
            Assert.NotNull(parser.GetField("argStack", BindingFlags.NonPublic | BindingFlags.Instance),
                "у парсера осталось только приватное поле argStack (мёртвый код)");

            List<string> filterTypes = typeof(DataNode).Assembly.GetTypes()
                .Where(t => t.Name.IndexOf("Filter", StringComparison.Ordinal) >= 0)
                .Select(t => (t.IsPublic ? "public " : "internal ") + t.FullName)
                .OrderBy(s => s, StringComparer.Ordinal).ToList();
            Assert.Sequence(new[] { "internal " + ConverterTypeName, "internal " + ParserTypeName }, filterTypes,
                "единственные «фильтрующие» типы модели — internal-заготовки; публичного API фильтров нет");
        }

        [Test("FilterExpressionConverter: одиночный оператор, разные приоритеты и скобки → корректная RPN")]
        public void ConverterProducesReversePolishForTerminatingInputs ()
        {
            MethodInfo convert = ConverterConvert();

            // ["Score","equal","42"]: данные на выход, оператор на стек; в конце стек сливается
            Assert.Sequence(new[] { "Score", "42", "equal" },
                ConvertTokens(convert, new List<string> { "Score", "equal", "42" }),
                "простое инфиксное выражение → постфиксная запись");

            // «and» (группа 2) выталкивает «equal» (группа 0): Precedence(and)=2 > Precedence(equal)=0
            Assert.Sequence(new[] { "a", "b", "equal", "c", "and" },
                ConvertTokens(convert, new List<string> { "a", "equal", "b", "and", "c" }),
                "цепочка с разным приоритетом (equal→and)");

            // «not» (группа 1) тоже выталкивает «equal» (группа 0), затем снимается со стека в конце
            Assert.Sequence(new[] { "a", "b", "equal", "c", "not" },
                ConvertTokens(convert, new List<string> { "a", "equal", "b", "not", "c" }),
                "not после equal выталкивает его");

            // скобки обрывают сравнение приоритетов: «(» не является оператором
            Assert.Sequence(new[] { "a", "b", "equal", "c", "and" },
                ConvertTokens(convert, new List<string> { "(", "a", "equal", "b", ")", "and", "c" }),
                "скобки работают и снимают операторы со стека");

            // неизвестные токены проходят на выход как данные
            Assert.Sequence(new[] { "что", "угодно" },
                ConvertTokens(convert, new List<string> { "что", "угодно" }),
                "не-операторы — просто данные");
        }

        [Test("FilterExpressionConverter: рассогласованные скобки бросают Exception(\"Mismatched grouping\")")]
        public void ConverterThrowsOnMismatchedGroups ()
        {
            MethodInfo convert = ConverterConvert();

            Assert.AreEqual("Mismatched grouping", InvokeExpectingError(convert, new List<string> { "a", ")", "b" }).Message,
                "закрывающая скобка без открывающей");
            Assert.AreEqual("Mismatched grouping", InvokeExpectingError(convert, new List<string> { "(", "a", "equal", "b" }).Message,
                "незакрытая открывающая скобка");
            Assert.AreEqual("Mismatched grouping", InvokeExpectingError(convert, new List<string> { "a", "equal", ")", "b" }).Message,
                "пустая группа тоже ошибка");
        }

        [Test("легаси: FilterExpressionConverter не завершается на цепочке операторов одной приоритетной группы")]
        [KnownIssue("легаси-несоответствие: в shunting-yard (FilterExpressionConverter.Convert) условие выталкивания перевёрнуто — «Precedence(входящий) > Precedence(вершина стека)» вместо «<=»; когда на стеке уже лежит оператор той же или более высокой приоритетной группы (например «equal» под «equal»), условие никогда не истинно, стек не меняется → бесконечный цикл. Тип internal и никем не вызывается (фильтры в модели не реализованы), production-код не правим (S4b).")]
        public void ConverterMustHandleEqualPrecedenceChain ()
        {
            MethodInfo convert = ConverterConvert();
            List<string> tokens = new List<string> { "Score", "equal", "1", "and", "Air", "equal", "2" };

            // Эталонная постфиксная запись шunting-yard для «Score equal 1 and Air equal 2»:
            // Score 1 equal Air 2 equal and. Реализация на этом входе зацикливается.
            Task<List<string>> job = Task.Run(() => ConvertTokens(convert, tokens));
            if (!job.Wait(400))
                throw new TestFailureException("Convert(...) не завершился за 400 мс — бесконечный цикл (см. причину KnownIssue)");

            Assert.Sequence(new[] { "Score", "1", "equal", "Air", "2", "equal", "and" }, job.Result,
                "левоассоциативная постфиксная запись для «Score equal 1 and Air equal 2»");
        }
    }
}
