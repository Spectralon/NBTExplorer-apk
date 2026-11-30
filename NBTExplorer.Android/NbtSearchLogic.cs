using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NBTExplorer.Model;
using NBTExplorer.Model.Search;
using Substrate.Nbt;

namespace NBTExplorer.Android
{
    // =================================================================================================
    //  ЧИСТЫЙ слой поиска/замены и правил (фаза S9a)
    // =================================================================================================
    //
    // Как и `NbtEditLogic.cs`/`NbtEditScript.cs`, файл СОЗНАТЕЛЬНО не содержит ни одной зависимости от
    // Mono.Android: только `System.*`, `Substrate.Nbt`, `NBTExplorer.Model`, `NBTExplorer.Model.Search`
    // и платформо-независимый механизм поиска модели (`NBTExplorer.SearchWorker`/`ISearchState`/
    // `NameValueSearchState` — `NBTModel\Search\SearchWorker.cs`, TFM-независимый). Поэтому его
    // компилирует headless-зонд `scripts\verify\s9probe` (через <Compile Include>, а не копией
    // алгоритмов — ловушка s7probe в report.md §6).
    //
    // ЭТАП S9a: только логика + зонд. UI (кнопка `Search`, диалоги правил), интент-экстра `nbte-act`
    // cо значениями `search:`/`replace:` и вызовы печатателей NBTE-* из MainActivity — фаза S9b.
    //
    // Семантику задают десктопные эталоны, они НЕ правятся:
    //   * `NBTModel\Search\SearchRule.cs`        — дерево правил и `Matches(...)`;
    //   * `NBTModel\Search\SearchWorker.cs`      — обход,TerminareOnDiscover, collapse, cancel;
    //   * `NBTExplorer\Windows\MainForm.cs:345-421` + `Windows\SearchStateWin.cs` — простой поиск;
    //   * `NBTExplorer\Windows\FindReplace.cs`   — поиск по правилам (`ContainerRuleSearchState`,
    //                                              строки 373-409) и замена (`ReplaceCurrent`,
    //                                              строки 328-355), непрерывный режим ReplaceAll
    //                                              (`_buttonReplaceAll_Click` + `SearchDiscovery-
    //                                              ReplaceAllCallback`, строки 212-296);
    //   * `NBTExplorer\Controllers\RuleTreeController.cs` — семантика мутаций дерева правил.
    //
    // ОСОЗНАННЫЕ ОТСТУПЛЕНИЯ ОТ ДЕСКТОПА (все проверены зондом s9probe):
    //   1. `MatchCompound`/`ReplaceOne` РАСКРЫВАЮТ контейнер (`Expand()`), если он не раскрыт. Десктоп
    //      этого не делает, потому что его дерево уже раскрыто UI. В Android-слое дети компаунда
    //      появляются как `TagDataNode` только после `Expand()`, иначе `SearchRule.GetChild` не находит
    //      узла и матчинг даёт `true` с `null` в `matchedNodes` (подтверждено автотестом
    //      `SearchRulesAndFilterTests.UnexpandedContainerProducesNullMatchEntry`, report.md §6).
    //      `SyncTag()` при этом НЕ вызывается — он менял бы состояние дерева.
    //   2. Разбор значений leaf-правил — `CultureInfo.InvariantCulture` + `NumberStyles.Integer`/
    //      `NumberStyles.Float` БЕЗ `AllowThousands`, а не `TryParse` текущей культуры, как в
    //      `NBTExplorer\Windows\Search\ValueRuleForm.cs:42-68`. Десктоп при неудаче МОЛЧА возвращает 0
    //      (`return 0;`), то есть опечатка в значении превращается в правило «= 0»; здесь некорректное
    //      значение — ошибка валидации `"the value is not a valid number for the given rule type."`.
    //      Тысячные разделители запрещены сознательно: в инвариантной культуре `NumberStyles.Float` +
    //      AllowThousands читает «1,5» как 15 (тихая порча значения в 10 раз — тот же дефект, что
    //      зафиксирован для фазы S8 в report.md §6).
    //      ВАЖНО: это касается ТОЛЬКО наших leaf-правил. `WildcardRule.Matches` по-прежнему парсит
    //      `Value` через `long.Parse`/`double.Parse` ТЕКУЩЕЙ культуры внутри `try { } catch { }`
    //      (`SearchRule.cs:347-400`) — это поведение модели, оно не меняется и закреплено зондом
    //      (на ru-RU значение «1,5» разбирается и матчится, на invariant — нет).
    //   3. Текстовый формат выражения правил — собственный (грамматика ниже), а НЕ `NodeDisplay`:
    //      `NodeDisplay` десктопа (`SearchRule.cs:165/226/280/337`) неоднозначно разбирается
    //      (разделители — пробелы, значения строк в кавычках, `ANY` с завершающим пробелом).
    //      `RuleDisplay(...)` остаётся отдельным методом и возвращает ровно `rule.NodeDisplay` —
    //      это текст для дерева правил в UI (S9b, образец: `RuleTreeController.cs:113/135/199`).
    //   4. Парсер фильтров модели НЕ используется: `FilterExpressionParser`/`FilterExpressionConverter`
    //      internal, никем не вызываются, а `Convert` зацикливается на цепочке операторов одной
    //      приоритетной группы (`[KnownIssue] SearchRulesAndFilterTests.ConverterMustHandleEqual-
    //      PrecedenceChain`, report.md §6). Правила строятся объектами `NBTExplorer.Model.Search.*`.
    //   5. Замена повторяет `FindReplace.ReplaceCurrent` ОДИН В ОДИН, включая два легаси-факта:
    //        (а) `CompoundTagContainer.AddTag(TagNode,string)` (`NBTModel\Data\CompoundTagContainer.cs:43`)
    //            возвращает `false` и НИЧЕГО не заменяет, если имя занято → замещение существующего
    //            тега возможно ТОЛЬКО через предварительное удаление (флаг deleteMatching или имя уже
    //            в списке имён корня замен). Добавлен счётчик `Rejected` — он считает такие `false`,
    //            поведение модели не меняя.
    //        (б) в каждый замещённый компаунд вставляется ОДИН И ТОТ ЖЕ экземпляр `TagNode` из корня
    //            замен (`tag.Tag`) — разделяемые экземпляры, как на десктопе; менять нельзя.
    //        (в) НЕ дефект, а инвариант слоя (найдено зондом `scripts\verify\s9probe`): корень замен
    //            раскрывается (`Expand()`) в `AddReplacementTag` ДО мутации. `TagCompoundDataNode.ExpandCore`
    //            добавляет детей ПОВЕРХ уже созданных `SyncTag`, поэтому раскрытие «позже» (как делал
    //            `CollectReplacementTags`) удваивало ребёнка корня замен: одна и та же замена уходила в
    //            целевой компаунд дважды, вторая `AddTag` возвращала false, и в NBTE-REPLACE печатался
    //            ложный `rejected=`. Единственный источник детей корня замен — `SyncTag`.
    //        (г) там же исправлено экранирование строкового значения в каноническом тексте: запись
    //            `sb.Append(...).Replace(...)` — это `StringBuilder.Replace`, который правит ВЕСЬ
    //            накопленный буфер, поэтому каждая кавычка всего выражения удваивалась, и канонический
    //            текст не проходил round-trip (`string:Name=""1.8.3"`).
    //
    // ГРАММАТИКА ВЫРАЖЕНИЯ ПРАВИЛ (одна строка; `;` внутри ЗАПРЕЩЁН — им разделаются операции
    // `nbte-act` в фазе S9b; пробелы внутри скобок и вокруг `,` допустимы):
    //
    //   group   := 'all(' ruleset ')' | 'any(' ruleset ')'
    //   ruleset := [ rule ( ',' rule )* ]                  пустая группа допустима
    //   rule    := group | leaf
    //   leaf    := tagkind ':' name op value | '*' ':' name op value
    //   tagkind := 'byte' | 'short' | 'int' | 'long' | 'float' | 'double' | 'string'
    //   op      := '=' | '!=' | '>' | '<' | 'contains' | '!contains' | 'starts' | 'ends' | 'any'
    //   name    := токен без пробелов/скобок/запятых/двоеточий/кавычек/операторов, либо "квотируемый"
    //   value   := число | "строка в кавычках" | (пусто, если op = 'any')
    //
    // Соответствия операторов: numeric (`byte/short/int/long/float/double`) —
    //   `=`/`!=`/`>`/`<`/`any` -> NumericOperator.{Equals,NotEquals,GreaterThan,LessThan,Any};
    //   string — `=`/`!=`/`contains`/`!contains`/`starts`/`ends`/`any` -> StringOperator.*;
    //   wildcard (`*`) — только `=`/`!=`/`any` -> WildcardOperator.*.
    // Регистр литералов любой (OrdinalIgnoreCase), КАНОНИЧЕСКИЙ вывод — строчными:
    //   `all(int:Difficulty=7,string:GameType!contains"hard")`, `any(byte:probeShortArr any,wildcard:Id=2)`.
    //   ВАЖНО: wildcard-правило в тексте пишется и как `*:Name=…`, и как `wildcard:Name=…` (оба вида
    //   принимает парсер, `BuildFromTokens`), но КАНОНИЧЕСКИЙ текст (`FormatRules`) всегда `wildcard:` —
    //   это токен из `KindTokenOf`, и round-trip устойчив именно на нём (проверено зондом s9probe).
    //   Словесные операторы в канонической форме пишутся с разделителем-пробелом (`string:a starts"x"`),
    //   а `!contains` — слитно (`string:a!contains"x"`): входной пробел перед `!` в канон у не попадает.
    // Имя тега — НЕ путь: `int:Data/Difficulty=7` разбирается, но не находит ничего (правило матчит
    // только детей контейнера по ИМЕНИ, `SearchRule.cs:73-82`).
    //
    // Пустая группа: `all()` -> `IntersectRule.Matches` истин вакуумно (легаси-особенность),
    // пустой `any()` -> ложен (`UnionRule.Matches`, `SearchRule.cs:107-133`).

    // Общий контракт состояний поиска слоя S9a: счётчики колбэков + чистые делегаты для UI.
    // Никаких Android-типов: `Action<DataNode>` — это `System` + `NBTExplorer.Model`.
    public interface INbtSearchState : ISearchState
    {
        // Пути совпавших узлов (`DataNode.NodePath`), снятые В МОМЕНТ колбэка: после обхода воркер
        // сворачивает раскрытые им узлы, `Release()` отвязывает детей, и `NodePath` сохранённого узла
        // вырождается в `/*` (ловушка подтверждена автотестом S4b, report.md §6).
        List<string> Discovered { get; }

        string LastProgress { get; set; }

        int CollapseCount { get; }

        // Пути узлов, свёрнутых воркером на обратном ходу (для проверки эффекта collapse).
        List<string> CollapsePaths { get; }

        bool Ended { get; set; }

        bool Cancelled { get; set; }

        // Последний созданный `SearchWorker` — нужен, чтобы `Cancel(...)` попал в обход, который уже
        // идёт (десктоп делает то же самое из модального `CancelSearchForm`: `worker.Cancel()`).
        SearchWorker LastWorker { get; set; }

        Action<DataNode> DiscoverHandler { get; set; }
        Action<DataNode> ProgressHandler { get; set; }
        Action<DataNode> CollapseHandler { get; set; }
        Action<DataNode> EndHandler { get; set; }

        void ResetCounters ();
    }

    // Простой поиск имя/значение — ровно `NBTExplorer.Windows.SearchStateWin`, но без WinForms:
    // коллекционирование путей вместо `_sender.Invoke(...)`.
    public class NbtNameValueSearchState : NameValueSearchState, INbtSearchState
    {
        private readonly List<string> _discovered = new List<string> ();
        private readonly List<string> _collapses = new List<string> ();

        public List<string> Discovered { get { return _discovered; } }
        public List<string> CollapsePaths { get { return _collapses; } }

        public string LastProgress { get; set; }
        public int CollapseCount { get { return _collapses.Count; } }
        public bool Ended { get; set; }
        public bool Cancelled { get; set; }

        public SearchWorker LastWorker { get; set; }

        public Action<DataNode> DiscoverHandler { get; set; }
        public Action<DataNode> ProgressHandler { get; set; }
        public Action<DataNode> CollapseHandler { get; set; }
        public Action<DataNode> EndHandler { get; set; }

        public override void InvokeDiscoverCallback (DataNode node)
        {
            _discovered.Add (NbtSearchLogic.SafeNodePath (node));
            if (DiscoverHandler != null)
                DiscoverHandler (node);
        }

        public override void InvokeProgressCallback (DataNode node)
        {
            LastProgress = NbtSearchLogic.SafeNodePath (node);
            if (ProgressHandler != null)
                ProgressHandler (node);
        }

        public override void InvokeCollapseCallback (DataNode node)
        {
            _collapses.Add (NbtSearchLogic.SafeNodePath (node));
            if (CollapseHandler != null)
                CollapseHandler (node);
        }

        public override void InvokeEndCallback (DataNode node)
        {
            Ended = true;
            if (EndHandler != null)
                EndHandler (node);
        }

        public void ResetCounters ()
        {
            _discovered.Clear ();
            _collapses.Clear ();
            LastProgress = null;
            Ended = false;
            Cancelled = false;
        }
    }

    // Поиск по правилам — копия `NBTExplorer.Windows.FindReplace.ContainerRuleSearchState`
    // (строки 373-409) без WinForms. `TestNode` повторён ОДИН В ОДИН: матчатся ТОЛЬКО
    // `TagCompoundDataNode`, список совпадений при этом локальный и выбрасывается (десктоп делает так
    // же; настоящие совпадения заново собирает `ReplaceOne`).
    public class NbtRuleSearchState : INbtSearchState
    {
        private readonly List<string> _discovered = new List<string> ();
        private readonly List<string> _collapses = new List<string> ();

        public GroupRule RuleTags { get; set; }

        public DataNode RootNode { get; set; }
        public IEnumerator<DataNode> State { get; set; }
        public bool TerminateOnDiscover { get; set; }
        public bool IsTerminated { get; set; }
        public float ProgressRate { get; set; }

        public List<string> Discovered { get { return _discovered; } }
        public List<string> CollapsePaths { get { return _collapses; } }

        public string LastProgress { get; set; }
        public int CollapseCount { get { return _collapses.Count; } }
        public bool Ended { get; set; }
        public bool Cancelled { get; set; }

        public SearchWorker LastWorker { get; set; }

        public Action<DataNode> DiscoverHandler { get; set; }
        public Action<DataNode> ProgressHandler { get; set; }
        public Action<DataNode> CollapseHandler { get; set; }
        public Action<DataNode> EndHandler { get; set; }

        public NbtRuleSearchState ()
        {
            // как в десктопном базовом классе (`FindReplace.cs:388-392`)
            TerminateOnDiscover = true;
            ProgressRate = .5f;
        }

        public bool TestNode (DataNode node)
        {
            if (RuleTags == null)
                return false;

            TagCompoundDataNode tagNode = node as TagCompoundDataNode;
            if (tagNode == null)
                return false;

            List<TagDataNode> matches = new List<TagDataNode> ();
            if (!RuleTags.Matches (tagNode, matches))
                return false;

            return true;
        }

        // Четыре колбэка `ISearchState` (`SearchWorker.cs:24-27`). Здесь класс реализует интерфейс
        // НАПРЯМУЮ, без базового класса `NameValueSearchState`, поэтому методы ОБЪЯВЛЯЮТСЯ без
        // `override` (с ним — CS0115). Тела зеркальны `NbtNameValueSearchState` (строки 151-177):
        // путь узла снимается СРАЗУ в момент колбэка — позже воркер сворачивает раскрытые им узлы,
        // и `NodePath` сохранённого узла вырождается в `/*`.
        public void InvokeDiscoverCallback (DataNode node)
        {
            _discovered.Add (NbtSearchLogic.SafeNodePath (node));
            if (DiscoverHandler != null)
                DiscoverHandler (node);
        }

        public void InvokeProgressCallback (DataNode node)
        {
            LastProgress = NbtSearchLogic.SafeNodePath (node);
            if (ProgressHandler != null)
                ProgressHandler (node);
        }

        public void InvokeCollapseCallback (DataNode node)
        {
            _collapses.Add (NbtSearchLogic.SafeNodePath (node));
            if (CollapseHandler != null)
                CollapseHandler (node);
        }

        public void InvokeEndCallback (DataNode node)
        {
            Ended = true;
            if (EndHandler != null)
                EndHandler (node);
        }

        public void ResetCounters ()
        {
            _discovered.Clear ();
            _collapses.Clear ();
            LastProgress = null;
            Ended = false;
            Cancelled = false;
        }
    }

    // Итог одного шага/серии поиска.
    public sealed class NbtSearchResult
    {
        // Всего совпадений, накопленных состоянием (поиск «Find Next» накапливает их в одном state).
        public int Matches;

        // Индекс последнего совпадения в `state.Discovered` (-1 если совпадений нет).
        public int LastMatchIndex = -1;

        // `DataNode.NodePath` последнего совпадения либо `-`.
        public string LastPath = "-";

        public int Steps;
        public bool Ended;
        public bool Cancelled;
        public string Error;
    }

    // Строка дерева правил (pre-order). `Index` — 0..N-1 в порядке обхода, корень имеет Index 0.
    public sealed class NbtRuleRow
    {
        public SearchRule Rule;
        public GroupRule Parent;
        public int Depth;
        public int Index;

        public NbtRuleRow (SearchRule rule, GroupRule parent, int depth, int index)
        {
            Rule = rule;
            Parent = parent;
            Depth = depth;
            Index = index;
        }
    }

    // Результат замены (один компаунд или агрегат ReplaceAll).
    public sealed class NbtReplaceOutcome
    {
        public string TargetPath = "-";

        // Сколько компаундов обработано (1 для ReplaceOne; для ReplaceAll — их число).
        public int Compounds;

        public int Matched;
        public int Deleted;
        public int Added;

        // Сколько раз `NamedTagContainer.AddTag(...)` вернул `false` (имя занято) — новый счётчик
        // доказательств, поведение модели не меняет (легаси-факт №1 в шапке файла).
        public int Rejected;

        public string Error;
        public bool Applied;

        // Итог обхода, который привёл к замене (заполняется только для ReplaceAll).
        public bool Ended;
        public bool Cancelled;

        public void Add (NbtReplaceOutcome other)
        {
            if (other == null)
                return;

            Compounds += other.Compounds;
            Matched += other.Matched;
            Deleted += other.Deleted;
            Added += other.Added;
            Rejected += other.Rejected;

            if (string.IsNullOrEmpty (Error))
                Error = other.Error;
        }
    }

    public static class NbtSearchLogic
    {
        // ---- тексты ошибок (закреплены задачей; зонд сверяет их буквально) ----

        public const string ErrorNotSearchable = "node is not searchable";
        public const string ErrorNoState = "search state is not initialized";
        public const string ErrorMissingName = "rule missing name";
        public const string ErrorMissingValue = "rule missing value";
        public const string ErrorBadNumber = "the value is not a valid number for the given rule type.";
        public const string ErrorNotCompound = "replacement target is not a compound tag";
        public const string ErrorNoContainer = "replacement root has no named tag container";
        public const string ErrorDeleteRoot = "cannot delete the root rule";
        public const string ErrorNoGroupParent = "rule has no group parent";
        public const string ErrorEmptyExpression = "rule expression is empty";
        public const string ErrorSemicolon = "';' is not allowed in a rule expression";

        // Вид правила для сообщения `"unsupported operator for <kind>: <op>"`.
        public const string KindNumeric = "numeric";
        public const string KindString = "string";
        public const string KindWildcard = "wildcard";

        public const string ModeName = "name";
        public const string ModeValue = "value";
        public const string ModeRule = "rule";

        public static string ErrorRuleNotFound (int index)
        {
            return "rule not found: " + index.ToString (CultureInfo.InvariantCulture);
        }

        public static string ErrorUnsupportedRuleType (TagType type)
        {
            return "unsupported rule type: " + type.ToString ();
        }

        public static string ErrorUnsupportedOperator (string kind, string op)
        {
            return "unsupported operator for " + kind + ": " + op;
        }

        public static string ErrorReplacementNameTaken (string name)
        {
            return "a replacement tag with this name already exists: " + name;
        }

        // ============================================================
        //  1. Состояния, шаги поиска, отмена
        // ============================================================

        // Десктопный простой поиск (`MainForm.cs:361-368`): оба токена передаются ВСЕГДА, чекбоксы
        // Match name/value в MainForm не используются (легаси-особенность). `null` снимает соответствующее
        // условие; пустая строка, наоборот, матчит всё (`IndexOf("") >= 0`).
        public static NbtNameValueSearchState BeginNameValueSearch (DataNode root, string name, string value, bool terminateOnDiscover)
        {
            NbtNameValueSearchState state = new NbtNameValueSearchState () {
                RootNode = root,
                SearchName = name,
                SearchValue = value,
                TerminateOnDiscover = terminateOnDiscover,
            };

            return state;
        }

        // Десктопный поиск по правилам (`FindReplace.cs:196-210`): state создаётся один раз, дальше
        // каждый клик «Find» = новый `SearchWorker` поверх того же state (продолжение обхода).
        public static NbtRuleSearchState BeginRuleSearch (DataNode root, GroupRule rules, bool terminateOnDiscover)
        {
            NbtRuleSearchState state = new NbtRuleSearchState () {
                RootNode = root,
                RuleTags = rules,
                TerminateOnDiscover = terminateOnDiscover,
            };

            return state;
        }

        // Один шаг поиска: НОВЫЙ `SearchWorker` поверх того же state + `Run()` — ровно как десктоп
        // (`MainForm.cs:378`, `FindReplace.cs:232`). `ISearchState.State` сохраняет итератор, поэтому
        // следующий шаг продолжает обход, а не начинает его заново.
        //
        // Гейт: `RootNode == null` или `RootNode.CanSearchNode == false` -> `Error =
        // "node is not searchable"`, обход НЕ начинается (десктоп проверяет то же самое в
        // `MainForm.SearchNode`: `if (!dataNode.CanSearchNode) return;`, `MainForm.cs:354`).
        public static bool SearchStep (ISearchState state, out NbtSearchResult result)
        {
            result = new NbtSearchResult ();

            if (state == null) {
                result.Error = ErrorNoState;
                return false;
            }

            string gate = SearchGate (state);
            if (gate != null) {
                result.Error = gate;
                return false;
            }

            INbtSearchState counters = state as INbtSearchState;

            SearchWorker worker = new SearchWorker (state);
            if (counters != null)
                counters.LastWorker = worker;

            worker.Run ();

            // `Collect` заполняет результат НОВЫМ объектом, поэтому `Steps` ставится ПОСЛЕ него:
            // иначе присваивание до вызова уходило в вытесненный экземпляр (CS1620 лечится так,
            // чтобы счётчик шагов не терялся).
            Collect (counters, state, out result);
            result.Steps = 1;

            return true;
        }

        // Серия шагов до `state.IsTerminated`. Возвращает false, если был шаг с ошибкой.
        public static bool SearchAll (ISearchState state, NbtSearchResult result, int maxSteps)
        {
            if (result == null)
                result = new NbtSearchResult ();

            if (state == null) {
                result.Error = ErrorNoState;
                return false;
            }

            string gate = SearchGate (state);
            if (gate != null) {
                result.Error = gate;
                return false;
            }

            INbtSearchState counters = state as INbtSearchState;
            bool ok = true;
            int steps = 0;

            while (!state.IsTerminated) {
                NbtSearchResult step;
                if (!SearchStep (state, out step)) {
                    result.Error = step.Error;
                    ok = false;
                    break;
                }

                steps++;

                // Отмена посреди серии: десктоп при отмене выбрасывает state (`worker.Cancel();
                // _searchState = null`), продолжения обхода нет.
                if (step.Cancelled) {
                    result.Cancelled = true;
                    break;
                }

                if (maxSteps > 0 && steps >= maxSteps) {
                    result.Cancelled = true;
                    break;
                }
            }

            NbtSearchResult final;
            Collect (counters, state, out final);

            result.Matches = final.Matches;
            result.LastMatchIndex = final.LastMatchIndex;
            result.LastPath = final.LastPath;
            result.Ended = final.Ended || result.Ended;
            result.Steps = steps;

            if (counters != null && counters.Cancelled)
                result.Cancelled = true;

            return ok;
        }

        public static bool SearchAll (ISearchState state, NbtSearchResult result)
        {
            return SearchAll (state, result, 0);
        }

        // Отмена: десктопная пара `worker.Cancel()` + `state = null` (`MainForm.cs:385-387`).
        // Флаг `_cancel` в воркере проверяется на входе каждого фрейма рекурсии
        // (`SearchWorker.cs:117-120`), поэтому обход долистывается до конца текущих фреймов
        // (collapse-колбэки на них придут) и завершается EndCallback.
        public static bool Cancel (ISearchState state)
        {
            INbtSearchState counters = state as INbtSearchState;
            if (counters == null)
                return false;

            counters.Cancelled = true;
            if (counters.LastWorker != null)
                counters.LastWorker.Cancel ();

            return true;
        }

        // `null` — искать можно. Иначе — текст ошибки. Capability `NodeCapabilities.Search` есть у
        // `NbtFileDataNode`, `DirectoryDataNode`, `RegionFileDataNode`, `RegionChunkDataNode`,
        // `CubicRegionDataNode` и у `TagDataNode.Container` (`DataNode.cs:282` + наследники);
        // у скалярного тега её НЕТ.
        public static string SearchGate (ISearchState state)
        {
            if (state == null)
                return ErrorNoState;

            DataNode root = state.RootNode;
            if (root == null || !root.CanSearchNode)
                return ErrorNotSearchable;

            return null;
        }

        public static bool IsSearchable (DataNode node)
        {
            return node != null && node.CanSearchNode;
        }

        private static void Collect (INbtSearchState counters, ISearchState state, out NbtSearchResult result)
        {
            result = new NbtSearchResult ();

            if (counters != null) {
                result.Matches = counters.Discovered.Count;
                result.LastMatchIndex = counters.Discovered.Count - 1;
                result.LastPath = (counters.Discovered.Count > 0) ? counters.Discovered[counters.Discovered.Count - 1] : "-";
                result.Ended = counters.Ended || state.IsTerminated;
                result.Cancelled = counters.Cancelled;
            }
            else {
                result.Ended = state.IsTerminated;
            }
        }

        // ---- режим/запрос/итог для строк NBTE-SEARCH ----

        // mode: `rule` — поиск по правилам; `value` — только токен значения; `name` — токен имени
        // (в том числе когда заданы ОБА токена, как в десктопном `Find`).
        public static string SearchModeOf (ISearchState state)
        {
            if (state is NbtRuleSearchState)
                return ModeRule;

            NameValueSearchState nv = state as NameValueSearchState;
            if (nv == null)
                return ModeName;

            if (nv.SearchName == null && nv.SearchValue != null)
                return ModeValue;

            return ModeName;
        }

        // query: для правил — канонический текст выражения; для простого поиска — токен (при обоих
        // токенах они соединяются `&`), пустой токен печатается печатателем как `-`.
        public static string SearchQueryOf (ISearchState state)
        {
            NbtRuleSearchState rule = state as NbtRuleSearchState;
            if (rule != null)
                return (rule.RuleTags == null) ? "" : FormatRules (rule.RuleTags);

            NameValueSearchState nv = state as NameValueSearchState;
            if (nv == null)
                return "";

            if (nv.SearchName != null && nv.SearchValue != null)
                return nv.SearchName + "&" + nv.SearchValue;
            if (nv.SearchName != null)
                return nv.SearchName;
            if (nv.SearchValue != null)
                return nv.SearchValue;

            return "";
        }

        // Токен `result=` строки NBTE-SEARCH: error|cancel|end|ok.
        public static string SearchResultToken (NbtSearchResult result)
        {
            if (result == null)
                return "error";
            if (!string.IsNullOrEmpty (result.Error))
                return "error";
            if (result.Cancelled)
                return "cancel";
            if (result.Ended)
                return "end";

            return "ok";
        }

        // `DataNode.NodePath` без исключений (у скалярных тегов `NodeName` требует родителя-контейнера).
        public static string SafeNodePath (DataNode node)
        {
            if (node == null)
                return "-";

            try {
                string path = node.NodePath;
                return string.IsNullOrEmpty (path) ? "-" : path;
            } catch (Exception) {
                return "-";
            }
        }

        // ============================================================
        //  2. Дерево правил: разбор, канонический текст, обход, мутации
        // ============================================================

        public static readonly string[] RuleKindTokens = new[] {
            "byte", "short", "int", "long", "float", "double", "string", "wildcard",
        };

        public static readonly string[] NumericOpTokens = new[] { "=", "!=", ">", "<", "any" };
        public static readonly string[] StringOpTokens = new[] { "=", "!=", "contains", "!contains", "starts", "ends", "any" };
        public static readonly string[] WildcardOpTokens = new[] { "=", "!=", "any" };

        // Разбор выражения. Корень ВСЕГДА `RootRule` (он же `IntersectRule`, `SearchRule.cs:136-142`);
        // одиночный `all(...)` верхнего уровня становится самим корнем (иначе канонический текст
        // получил бы `all(all(...))` и round-trip был бы неустойчивым).
        public static bool TryParseRules (string expr, out RootRule root, out string error)
        {
            root = null;
            error = null;

            if (expr == null) {
                error = ErrorEmptyExpression;
                return false;
            }

            if (expr.IndexOf (';') >= 0) {
                error = ErrorSemicolon;
                return false;
            }

            RuleExpressionParser parser = new RuleExpressionParser (expr);

            SearchRule parsed = parser.ParseTop ();
            if (parser.Error != null) {
                error = parser.Error;
                return false;
            }

            RootRule newRoot = new RootRule ();

            IntersectRule asIntersect = parsed as IntersectRule;
            if (asIntersect != null && !(asIntersect is RootRule)) {
                newRoot.Rules = asIntersect.Rules;
            }
            else {
                newRoot.Rules.Add (parsed);
            }

            root = newRoot;
            return true;
        }

        // Публичный разбор leaf-правила по тем же правилам, что и грамматика (нужно UI S9b:
        // поля формы -> объект правила). `type` — вид тега, `opToken` — токен оператора грамматики.
        public static SearchRule BuildLeafRule (TagType type, string name, string opToken, string value, out string error)
        {
            error = null;

            if (type == TagType.TAG_END) {
                error = ErrorUnsupportedRuleType (type);
                return null;
            }

            if (type == TagType.TAG_STRING)
                return BuildStringRule (name, opToken, value, out error);

            if (type == TagType.TAG_FLOAT || type == TagType.TAG_DOUBLE)
                return BuildFloatRule (type, name, opToken, value, out error);

            if (IsIntegralRuleType (type))
                return BuildIntegralRule (type, name, opToken, value, out error);

            if (type == TagType.TAG_BYTE_ARRAY || type == TagType.TAG_INT_ARRAY
                || type == TagType.TAG_LONG_ARRAY || type == TagType.TAG_SHORT_ARRAY
                || type == TagType.TAG_LIST || type == TagType.TAG_COMPOUND) {
                error = ErrorUnsupportedRuleType (type);
                return null;
            }

            error = ErrorUnsupportedRuleType (type);
            return null;
        }

        // Wildcard-правило: `Value` хранится СТРОКОЙ как есть (легаси парсит его внутри `Matches`
        // в текущей культуре и глотает исключение), поэтому число здесь не проверяется.
        public static WildcardRule BuildWildcardRule (string name, string opToken, string value, out string error)
        {
            error = null;

            if (string.IsNullOrEmpty (name)) {
                error = ErrorMissingName;
                return null;
            }

            WildcardOperator op;
            if (!TryParseWildcardOp (opToken, out op)) {
                error = ErrorUnsupportedOperator (KindWildcard, opToken ?? "");
                return null;
            }

            if (op != WildcardOperator.Any && string.IsNullOrEmpty (value)) {
                error = ErrorMissingValue;
                return null;
            }

            WildcardRule rule = new WildcardRule ();
            rule.Name = name;
            rule.Value = value ?? "";
            rule.Operator = op;

            return rule;
        }

        public static string RuleDisplay (SearchRule rule)
        {
            return (rule == null) ? "" : rule.NodeDisplay;
        }

        // Канонический текст дерева правил (см. грамматику в шапке).Round-trip:
        // `TryParseRules(FormatRules(parsed))` даёт дерево с идентичным обходом.
        public static string FormatRules (SearchRule rule)
        {
            StringBuilder sb = new StringBuilder ();
            AppendRule (rule, sb);

            return sb.ToString ();
        }

        private static void AppendRule (SearchRule rule, StringBuilder sb)
        {
            if (rule == null)
                return;

            GroupRule group = rule as GroupRule;
            if (group != null) {
                sb.Append ((group is UnionRule) ? "any(" : "all(");

                bool first = true;
                foreach (SearchRule child in group.Rules) {
                    if (!first)
                        sb.Append (',');
                    first = false;

                    AppendRule (child, sb);
                }

                sb.Append (')');
                return;
            }

            AppendLeaf (rule, sb);
        }

        private static void AppendLeaf (SearchRule rule, StringBuilder sb)
        {
            string kind = KindTokenOf (rule);
            string name = NameOfRule (rule) ?? "";
            string opToken = OpTokenOf (rule);
            bool any = (opToken == "any");

            sb.Append (kind).Append (':').Append (FormatToken (name));

            // словесные операторы нельзя сливать с именем (`byte:xany` прочиталось бы как имя `xany`),
            // поэтому перед ними обязателен разделитель-пробел.
            if (char.IsLetter (opToken, 0))
                sb.Append (' ');

            sb.Append (opToken);

            if (any)
                return;

            if (rule is StringTagRule) {
                // ЛОВУШКА (найдена зондом s9probe): у `sb.Append(...).Replace(...)` Replace — это метод
                // StringBuilder, он правит ВЕСЬ накопленный буфер, а не только что добавленный фрагмент.
                // Прежняя запись удваивала КАЖДУЮ кавычку всего выражения, поэтому канонический текст
                // был некорректным (`string:Name=""1.8.3"`) и не проходил round-trip. Экранируется
                // значение КАК СТРОКА, и только потом добавляется в буфер.
                string quoted = ((StringTagRule) rule).Value ?? "";
                sb.Append ('"').Append (quoted.Replace ("\"", "\"\"")).Append ('"');
                return;
            }

            if (rule is WildcardRule) {
                sb.Append (FormatToken (((WildcardRule) rule).Value ?? ""));
                return;
            }

            sb.Append (NumericValueText (rule));
        }

        public static string KindTokenOf (SearchRule rule)
        {
            if (rule is WildcardRule)
                return "wildcard";
            if (rule is ByteTagRule)
                return "byte";
            if (rule is ShortTagRule)
                return "short";
            if (rule is LongTagRule)
                return "long";
            if (rule is FloatTagRule)
                return "float";
            if (rule is DoubleTagRule)
                return "double";
            if (rule is StringTagRule)
                return "string";

            // Интовое правило по умолчанию (ByteTagRule/ShortTagRule/... проверены выше).
            return "int";
        }

        public static string NameOfRule (SearchRule rule)
        {
            TagRule tag = rule as TagRule;
            if (tag != null)
                return tag.Name;

            WildcardRule wild = rule as WildcardRule;
            if (wild != null)
                return wild.Name;

            return null;
        }

        public static string OpTokenOf (SearchRule rule)
        {
            if (rule is StringTagRule)
                return StringOpToken (((StringTagRule) rule).Operator);
            if (rule is WildcardRule)
                return WildcardOpToken (((WildcardRule) rule).Operator);
            if (rule is IntTagRule)
                return NumericOpToken (((IntTagRule) rule).Operator);
            if (rule is ByteTagRule)
                return NumericOpToken (((ByteTagRule) rule).Operator);
            if (rule is ShortTagRule)
                return NumericOpToken (((ShortTagRule) rule).Operator);
            if (rule is LongTagRule)
                return NumericOpToken (((LongTagRule) rule).Operator);
            if (rule is FloatTagRule)
                return NumericOpToken (((FloatTagRule) rule).Operator);
            if (rule is DoubleTagRule)
                return NumericOpToken (((DoubleTagRule) rule).Operator);

            return "=";
        }

        private static string NumericValueText (SearchRule rule)
        {
            if (rule is IntTagRule)
                return ((IntTagRule) rule).Value.ToString (CultureInfo.InvariantCulture);
            if (rule is ByteTagRule)
                return ((ByteTagRule) rule).Value.ToString (CultureInfo.InvariantCulture);
            if (rule is ShortTagRule)
                return ((ShortTagRule) rule).Value.ToString (CultureInfo.InvariantCulture);
            if (rule is LongTagRule)
                return ((LongTagRule) rule).Value.ToString (CultureInfo.InvariantCulture);
            if (rule is FloatTagRule)
                return ((FloatTagRule) rule).Value.ToString ("R", CultureInfo.InvariantCulture);
            if (rule is DoubleTagRule)
                return ((DoubleTagRule) rule).Value.ToString ("R", CultureInfo.InvariantCulture);

            return "0";
        }

        // Квотирование токена имени/значка wildcard: кавычки нужны, если токен нельзя прочитать целиком.
        public static string FormatToken (string token)
        {
            if (string.IsNullOrEmpty (token))
                return "\"\"";

            if (NeedsQuoting (token))
                return "\"" + token.Replace ("\"", "\"\"") + "\"";

            return token;
        }

        private static bool NeedsQuoting (string token)
        {
            for (int i = 0; i < token.Length; i++) {
                char c = token[i];

                if (char.IsWhiteSpace (c))
                    return true;
                if (c == '(' || c == ')' || c == ',' || c == ':' || c == '"' || c == ';'
                    || c == '=' || c == '!' || c == '<' || c == '>')
                    return true;
            }

            return false;
        }

        public static string NumericOpToken (NumericOperator op)
        {
            switch (op) {
                case NumericOperator.Equals: return "=";
                case NumericOperator.NotEquals: return "!=";
                case NumericOperator.GreaterThan: return ">";
                case NumericOperator.LessThan: return "<";
                case NumericOperator.Any: return "any";
                default: return "=";
            }
        }

        public static string StringOpToken (StringOperator op)
        {
            switch (op) {
                case StringOperator.Equals: return "=";
                case StringOperator.NotEquals: return "!=";
                case StringOperator.Contains: return "contains";
                case StringOperator.NotContains: return "!contains";
                case StringOperator.StartsWith: return "starts";
                case StringOperator.EndsWith: return "ends";
                case StringOperator.Any: return "any";
                default: return "=";
            }
        }

        public static string WildcardOpToken (WildcardOperator op)
        {
            switch (op) {
                case WildcardOperator.Equals: return "=";
                case WildcardOperator.NotEquals: return "!=";
                case WildcardOperator.Any: return "any";
                default: return "=";
            }
        }

        public static bool TryParseNumericOp (string token, out NumericOperator op)
        {
            op = NumericOperator.Equals;

            if (string.IsNullOrEmpty (token))
                return false;

            string t = token.Trim ();

            if (t == "=") { op = NumericOperator.Equals; return true; }
            if (t == "!=") { op = NumericOperator.NotEquals; return true; }
            if (t == ">") { op = NumericOperator.GreaterThan; return true; }
            if (t == "<") { op = NumericOperator.LessThan; return true; }
            if (string.Equals (t, "any", StringComparison.OrdinalIgnoreCase)) { op = NumericOperator.Any; return true; }

            return false;
        }

        public static bool TryParseStringOp (string token, out StringOperator op)
        {
            op = StringOperator.Equals;

            if (string.IsNullOrEmpty (token))
                return false;

            string t = token.Trim ();

            if (t == "=") { op = StringOperator.Equals; return true; }
            if (t == "!=") { op = StringOperator.NotEquals; return true; }
            if (string.Equals (t, "contains", StringComparison.OrdinalIgnoreCase)) { op = StringOperator.Contains; return true; }
            if (string.Equals (t, "!contains", StringComparison.OrdinalIgnoreCase)) { op = StringOperator.NotContains; return true; }
            if (string.Equals (t, "starts", StringComparison.OrdinalIgnoreCase)) { op = StringOperator.StartsWith; return true; }
            if (string.Equals (t, "ends", StringComparison.OrdinalIgnoreCase)) { op = StringOperator.EndsWith; return true; }
            if (string.Equals (t, "any", StringComparison.OrdinalIgnoreCase)) { op = StringOperator.Any; return true; }

            return false;
        }

        public static bool TryParseWildcardOp (string token, out WildcardOperator op)
        {
            op = WildcardOperator.Equals;

            if (string.IsNullOrEmpty (token))
                return false;

            string t = token.Trim ();

            if (t == "=") { op = WildcardOperator.Equals; return true; }
            if (t == "!=") { op = WildcardOperator.NotEquals; return true; }
            if (string.Equals (t, "any", StringComparison.OrdinalIgnoreCase)) { op = WildcardOperator.Any; return true; }

            return false;
        }

        public static bool IsIntegralRuleType (TagType type)
        {
            return type == TagType.TAG_BYTE || type == TagType.TAG_SHORT || type == TagType.TAG_INT || type == TagType.TAG_LONG;
        }

        public static bool IsRuleTypeSupported (TagType type)
        {
            return IsIntegralRuleType (type) || type == TagType.TAG_FLOAT || type == TagType.TAG_DOUBLE || type == TagType.TAG_STRING;
        }

        // Разбор значения leaf-правила. ОСОЗНАННОЕ ОТСТУПЛЕНИЕ №2 (см. шапку): инвариантная культура,
        // без разделителей тысяч, некорректное значение = ошибка валидации, а не молчаливый 0.
        public static bool TryRuleLongValue (string text, out long value)
        {
            return long.TryParse (text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        public static bool TryRuleDoubleValue (string text, out double value)
        {
            return double.TryParse (text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static SearchRule BuildIntegralRule (TagType type, string name, string opToken, string value, out string error)
        {
            error = null;

            if (string.IsNullOrEmpty (name)) {
                error = ErrorMissingName;
                return null;
            }

            NumericOperator op;
            if (!TryParseNumericOp (opToken, out op)) {
                error = ErrorUnsupportedOperator (KindNumeric, opToken ?? "");
                return null;
            }

            long v = 0;
            if (op != NumericOperator.Any) {
                if (string.IsNullOrEmpty (value)) {
                    error = ErrorMissingValue;
                    return null;
                }
                if (!TryRuleLongValue (value, out v)) {
                    error = ErrorBadNumber;
                    return null;
                }
            }

            switch (type) {
                case TagType.TAG_BYTE: {
                        ByteTagRule rule = new ByteTagRule ();
                        rule.TagType = type; rule.Name = name; rule.Value = v; rule.Operator = op;
                        return rule;
                    }
                case TagType.TAG_SHORT: {
                        ShortTagRule rule = new ShortTagRule ();
                        rule.TagType = type; rule.Name = name; rule.Value = v; rule.Operator = op;
                        return rule;
                    }
                case TagType.TAG_LONG: {
                        LongTagRule rule = new LongTagRule ();
                        rule.TagType = type; rule.Name = name; rule.Value = v; rule.Operator = op;
                        return rule;
                    }
                default: {
                        IntTagRule rule = new IntTagRule ();
                        rule.TagType = type; rule.Name = name; rule.Value = v; rule.Operator = op;
                        return rule;
                    }
            }
        }

        private static SearchRule BuildFloatRule (TagType type, string name, string opToken, string value, out string error)
        {
            error = null;

            if (string.IsNullOrEmpty (name)) {
                error = ErrorMissingName;
                return null;
            }

            NumericOperator op;
            if (!TryParseNumericOp (opToken, out op)) {
                error = ErrorUnsupportedOperator (KindNumeric, opToken ?? "");
                return null;
            }

            double v = 0;
            if (op != NumericOperator.Any) {
                if (string.IsNullOrEmpty (value)) {
                    error = ErrorMissingValue;
                    return null;
                }
                if (!TryRuleDoubleValue (value, out v)) {
                    error = ErrorBadNumber;
                    return null;
                }
            }

            if (type == TagType.TAG_FLOAT) {
                FloatTagRule rule = new FloatTagRule ();
                rule.TagType = type; rule.Name = name; rule.Value = v; rule.Operator = op;
                return rule;
            }

            DoubleTagRule d = new DoubleTagRule ();
            d.TagType = type; d.Name = name; d.Value = v; d.Operator = op;
            return d;
        }

        private static SearchRule BuildStringRule (string name, string opToken, string value, out string error)
        {
            error = null;

            if (string.IsNullOrEmpty (name)) {
                error = ErrorMissingName;
                return null;
            }

            StringOperator op;
            if (!TryParseStringOp (opToken, out op)) {
                error = ErrorUnsupportedOperator (KindString, opToken ?? "");
                return null;
            }

            if (op != StringOperator.Any && string.IsNullOrEmpty (value)) {
                error = ErrorMissingValue;
                return null;
            }

            StringTagRule rule = new StringTagRule ();
            rule.TagType = TagType.TAG_STRING;
            rule.Name = name;
            rule.Value = value ?? "";
            rule.Operator = op;

            return rule;
        }

        // ---- обход дерева ----

        public static List<NbtRuleRow> FlattenRules (RootRule root)
        {
            List<NbtRuleRow> rows = new List<NbtRuleRow> ();

            if (root == null)
                return rows;

            AppendRows (root, null, 0, rows);
            return rows;
        }

        private static void AppendRows (SearchRule rule, GroupRule parent, int depth, List<NbtRuleRow> rows)
        {
            rows.Add (new NbtRuleRow (rule, parent, depth, rows.Count));

            GroupRule group = rule as GroupRule;
            if (group == null)
                return;

            foreach (SearchRule child in group.Rules)
                AppendRows (child, group, depth + 1, rows);
        }

        public static int CountLeaves (RootRule root)
        {
            int n = 0;
            foreach (NbtRuleRow row in FlattenRules (root))
                if (!(row.Rule is GroupRule))
                    n++;

            return n;
        }

        public static int CountGroups (RootRule root)
        {
            int n = 0;
            foreach (NbtRuleRow row in FlattenRules (root))
                if (row.Rule is GroupRule)
                    n++;

            return n;
        }

        public static int MaxDepth (RootRule root)
        {
            int max = -1;
            foreach (NbtRuleRow row in FlattenRules (root))
                if (row.Depth > max)
                    max = row.Depth;

            return max;
        }

        // ---- мутации (семантика `RuleTreeController`) ----
        //
        // Новый лист/группа добавляется в выбранный узел, а если выбора нет — в корень
        // (`RuleTreeController.cs:89-92` `SelectedOrRootNode`); удалить можно только узел, у которого
        // родитель — `GroupRule` (`:68-82`), корень удалять нельзя.

        public static GroupRule AddGroup (RootRule root, int parentIndex, bool union)
        {
            string error;
            return AddGroup (root, parentIndex, union, out error);
        }

        public static GroupRule AddGroup (RootRule root, int parentIndex, bool union, out string error)
        {
            error = null;

            NbtRuleRow row = RowAt (root, parentIndex);
            if (row == null) {
                error = ErrorRuleNotFound (parentIndex);
                return null;
            }

            GroupRule parent = row.Rule as GroupRule;
            if (parent == null) {
                error = ErrorNoGroupParent;
                return null;
            }

            GroupRule group = union ? (GroupRule) new UnionRule () : new IntersectRule ();
            parent.Rules.Add (group);

            return group;
        }

        public static SearchRule AddTagRule (RootRule root, int parentIndex, TagType type, string name, string opToken, string value, out string error)
        {
            error = null;

            NbtRuleRow row = RowAt (root, parentIndex);
            if (row == null) {
                error = ErrorRuleNotFound (parentIndex);
                return null;
            }

            GroupRule parent = row.Rule as GroupRule;
            if (parent == null) {
                error = ErrorNoGroupParent;
                return null;
            }

            SearchRule rule = BuildLeafRule (type, name, opToken, value, out error);
            if (rule == null)
                return null;

            parent.Rules.Add (rule);
            return rule;
        }

        public static WildcardRule AddWildcardRule (RootRule root, int parentIndex, string name, string opToken, string value, out string error)
        {
            error = null;

            NbtRuleRow row = RowAt (root, parentIndex);
            if (row == null) {
                error = ErrorRuleNotFound (parentIndex);
                return null;
            }

            GroupRule parent = row.Rule as GroupRule;
            if (parent == null) {
                error = ErrorNoGroupParent;
                return null;
            }

            WildcardRule rule = BuildWildcardRule (name, opToken, value, out error);
            if (rule == null)
                return null;

            parent.Rules.Add (rule);
            return rule;
        }

        public static bool DeleteRule (RootRule root, int index, out string error)
        {
            error = null;

            if (index == 0) {
                error = ErrorDeleteRoot;
                return false;
            }

            NbtRuleRow row = RowAt (root, index);
            if (row == null) {
                error = ErrorRuleNotFound (index);
                return false;
            }

            GroupRule parent = row.Parent;
            if (parent == null) {
                error = ErrorNoGroupParent;
                return false;
            }

            if (!parent.Rules.Remove (row.Rule)) {
                error = ErrorRuleNotFound (index);
                return false;
            }

            return true;
        }

        // Правка leaf-правила вида тега. Тип меняется заменой объекта: `ByteTagRule` и `IntTagRule` —
        // разные классы, «перекрасить» легаси-правило нельзя (позиция в списке родителя сохраняется).
        public static SearchRule EditTagRule (RootRule root, int index, TagType type, string name, string opToken, string value, out string error)
        {
            error = null;

            NbtRuleRow row = RowAt (root, index);
            if (row == null) {
                error = ErrorRuleNotFound (index);
                return null;
            }

            if (row.Rule is GroupRule) {
                error = ErrorDeleteRoot;
                return null;
            }

            GroupRule parent = row.Parent;
            if (parent == null) {
                error = ErrorNoGroupParent;
                return null;
            }

            SearchRule replacement = BuildLeafRule (type, name, opToken, value, out error);
            if (replacement == null)
                return null;

            int position = parent.Rules.IndexOf (row.Rule);
            if (position < 0) {
                error = ErrorNoGroupParent;
                return null;
            }

            parent.Rules[position] = replacement;
            return replacement;
        }

        public static WildcardRule EditWildcardRule (RootRule root, int index, string name, string opToken, string value, out string error)
        {
            error = null;

            NbtRuleRow row = RowAt (root, index);
            if (row == null) {
                error = ErrorRuleNotFound (index);
                return null;
            }

            WildcardRule current = row.Rule as WildcardRule;
            if (current == null) {
                error = ErrorUnsupportedRuleType (TagType.TAG_END);
                return null;
            }

            GroupRule parent = row.Parent;
            if (parent == null) {
                error = ErrorNoGroupParent;
                return null;
            }

            WildcardRule replacement = BuildWildcardRule (name, opToken, value, out error);
            if (replacement == null)
                return null;

            parent.Rules[parent.Rules.IndexOf (current)] = replacement;
            return replacement;
        }

        public static NbtRuleRow RowAt (RootRule root, int index)
        {
            if (index < 0)
                return null;

            List<NbtRuleRow> rows = FlattenRules (root);
            return (index < rows.Count) ? rows[index] : null;
        }

        // ============================================================
        //  3. Применение правил и замена
        // ============================================================

        // Матчинг правил по КОНКРЕТНОМУ контейнеру.
        //
        // ОТСТУПЛЕНИЕ №1 (см. шапку): контейнер раскрывается, если ещё не раскрыт. `SyncTag()` НЕ
        // вызывается — он менял бы состояние дерева. Проверка в зонде: без `Expand()` то же правило
        // на том же compound'е даёт `true` и добавляет в `matchedNodes` значение `null`.
        public static bool MatchCompound (GroupRule rules, TagCompoundDataNode target, out List<TagDataNode> matched)
        {
            matched = new List<TagDataNode> ();

            if (rules == null || target == null)
                return false;

            if (!target.IsExpanded)
                target.Expand ();

            return rules.Matches (target, matched);
        }

        // Замена в ОДНОМ компаунде — ОДИН В ОДИН `FindReplace.ReplaceCurrent` (328-355).
        public static NbtReplaceOutcome ReplaceOne (GroupRule rules, TagDataNode target, DataNode replacementRoot, bool deleteMatching)
        {
            NbtReplaceOutcome outcome = new NbtReplaceOutcome ();

            TagCompoundDataNode node = target as TagCompoundDataNode;
            if (node == null) {
                outcome.Error = ErrorNotCompound;
                outcome.TargetPath = SafeNodePath (target);
                return outcome;
            }

            outcome.TargetPath = SafeNodePath (node);
            outcome.Compounds = 1;

            // ОТСТУПЛЕНИЕ №1: раскрытие нужно, иначе `matchedNodes` наполнится `null` и цикл удалений
            // упал бы NullReferenceException'ом (десктоп от этого застрахован раскрытым UI-деревом).
            if (!node.IsExpanded)
                node.Expand ();

            List<TagDataNode> matches = new List<TagDataNode> ();
            if (rules != null)
                rules.Matches (node, matches);

            outcome.Matched = matches.Count;

            List<string> replaceNames = new List<string> ();
            List<TagDataNode> replTags = new List<TagDataNode> ();
            CollectReplacementTags (replacementRoot, replaceNames, replTags);

            foreach (TagDataNode replNode in matches) {
                if (replNode == null)
                    continue;

                if (deleteMatching || replaceNames.Contains (replNode.NodeName)) {
                    if (replNode.DeleteNode ())
                        outcome.Deleted++;
                }
            }

            // Замещающие теги вставляются списком-копией: `SyncTag()` меняет дети целевого узла, а
            // если корень замен и есть целевой узел — ещё и итерируемую коллекцию.
            foreach (TagDataNode tag in replTags) {
                if (tag == null || tag.Tag == null)
                    continue;

                if (node.NamedTagContainer.AddTag (tag.Tag, tag.NodeName))
                    outcome.Added++;
                else
                    outcome.Rejected++;

                node.SyncTag ();
            }

            outcome.Applied = true;
            return outcome;
        }

        // Непрерывный режим: state c `TerminateOnDiscover = false`, замена в discovery-колбэке
        // (десктопные `_buttonReplaceAll_Click` + `SearchDiscoveryReplaceAllCallback`, FindReplace.cs
        // 212-225 и 288-296). Один `Run()` при этом проходит всё дерево, потому что `yield` нет.
        public static NbtReplaceOutcome ReplaceAll (GroupRule rules, DataNode searchRoot, DataNode replacementRoot, bool deleteMatching, NbtRuleSearchState state)
        {
            NbtReplaceOutcome aggregate = new NbtReplaceOutcome ();

            if (state == null)
                state = BeginRuleSearch (searchRoot, rules, false);
            else {
                state.RootNode = searchRoot;
                state.RuleTags = rules;
                state.TerminateOnDiscover = false;
            }

            aggregate.TargetPath = SafeNodePath (searchRoot);

            string gate = SearchGate (state);
            if (gate != null) {
                aggregate.Error = gate;
                return aggregate;
            }

            Action<DataNode> previous = state.DiscoverHandler;

            state.DiscoverHandler = delegate (DataNode node) {
                if (previous != null)
                    previous (node);

                NbtReplaceOutcome one = ReplaceOne (rules, node as TagDataNode, replacementRoot, deleteMatching);
                aggregate.Add (one);
            };

            NbtSearchResult result = new NbtSearchResult ();
            SearchAll (state, result);

            state.DiscoverHandler = previous;

            if (string.IsNullOrEmpty (aggregate.Error))
                aggregate.Error = result.Error;

            aggregate.Ended = result.Ended;
            aggregate.Cancelled = result.Cancelled;
            aggregate.Applied = (aggregate.Compounds > 0) && string.IsNullOrEmpty (aggregate.Error);

            return aggregate;
        }

        private static void CollectReplacementTags (DataNode replacementRoot, List<string> names, List<TagDataNode> tags)
        {
            if (replacementRoot == null)
                return;

            TagDataNode.Container container = replacementRoot as TagDataNode.Container;
            if (container != null && !container.IsExpanded && container.TagCount > 0)
                container.Expand ();

            foreach (DataNode child in replacementRoot.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null)
                    continue;

                names.Add (tag.NodeName);
                tags.Add (tag);
            }
        }

        // ---- корень замен ----

        // Десктопный корень замен — виртуальный узел «Replacement Tags» (`FindReplace.cs:47`), его
        // дети и есть теги замен. Здесь это обычный пустой TAG_Compound.
        public static TagCompoundDataNode CreateReplacementRoot ()
        {
            return new TagCompoundDataNode (new TagNodeCompound ());
        }

        // Добавление тега замены существующими хелперами слоя S8 (`NbtEditLogic.CreateTag`,
        // `TryParseScalar`, `IsSizedType`, `TryParseSize`) + модельный `AddTag`/`SyncTag`, чтобы дети
        // появились как `TagDataNode` (`ReplaceOne` читает именно `Nodes`).
        public static bool AddReplacementTag (DataNode replacementRoot, TagType type, string name, string value, int size, out string error)
        {
            error = null;

            TagDataNode.Container container = replacementRoot as TagDataNode.Container;
            if (container == null || container.NamedTagContainer == null) {
                error = ErrorNoContainer;
                return false;
            }

            // ЛОВУШКА (найдена зондом s9probe): `TagCompoundDataNode.ExpandCore` ДОБАВЛЯЕТ детей, НЕ
            // очищая список. Если корень замен был закрыт, а дети в нём уже есть (их создал `SyncTag`
            // ниже), то последующее раскрытие в `CollectReplacementTags` удваивало ребёнка: одна и та же
            // замена уходила в целевой компаунд дважды, и вторая `AddTag` возвращала false — ложный
            // `rejected=` в NBTE-REPLACE и лишний тег в дереве. Раскрытие ДО мутации делает `SyncTag`
            // единственным источником детей корня замен.
            if (!container.IsExpanded)
                container.Expand ();

            string trimmed;
            if (!NbtEditLogic.ValidateNewName (name, null, out trimmed, out error))
                return false;

            if (NbtEditLogic.IsSizedType (type) && size < 0)
                size = 0;

            TagNode tag = NbtEditLogic.CreateTag (type, size);
            if (tag == null) {
                error = NbtEditLogic.ErrorFormat;
                return false;
            }

            if (!string.IsNullOrEmpty (value) && !NbtEditLogic.TryParseScalar (tag, value, out error))
                return false;

            if (!container.NamedTagContainer.AddTag (tag, trimmed)) {
                error = ErrorReplacementNameTaken (trimmed);
                return false;
            }

            container.SyncTag ();
            return true;
        }

        public static bool AddReplacementTag (DataNode replacementRoot, TagType type, string name, string value, string sizeText, out string error)
        {
            int size = 0;

            if (NbtEditLogic.IsSizedType (type)) {
                if (!NbtEditLogic.TryParseSize (string.IsNullOrEmpty (sizeText) ? "0" : sizeText, out size)) {
                    error = NbtEditLogic.ErrorSize;
                    return false;
                }
            }

            return AddReplacementTag (replacementRoot, type, name, value, size, out error);
        }

        // Удаление замены — `DeleteNode()` на ребёнке корня замен (десктоп:
        // `_tbReplaceDelete_Click` -> `NodeTreeController.DeleteSelection`).
        public static bool DeleteReplacementTag (DataNode replacementRoot, string name, out string error)
        {
            error = null;

            if (replacementRoot == null) {
                error = ErrorNoContainer;
                return false;
            }

            foreach (DataNode child in replacementRoot.Nodes) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null || tag.NodeName != name)
                    continue;

                if (!tag.DeleteNode ()) {
                    error = ErrorRuleNotFound (-1);
                    return false;
                }

                return true;
            }

            error = "replacement tag not found: " + name;
            return false;
        }

        public static int CountReplacementTags (DataNode replacementRoot)
        {
            return (replacementRoot == null) ? 0 : replacementRoot.Nodes.Count;
        }

        // ============================================================
        //  4. Разбор выражения правил (рекурсивный спуск по грамматике выше)
        // ============================================================

        private sealed class RuleExpressionParser
        {
            private readonly string _s;
            private int _pos;

            public string Error;

            public RuleExpressionParser (string s)
            {
                _s = s;
                _pos = 0;
            }

            private bool AtEnd { get { return _pos >= _s.Length; } }

            private char Current { get { return AtEnd ? '\0' : _s[_pos]; } }

            private void SkipSpaces ()
            {
                while (!AtEnd && char.IsWhiteSpace (_s[_pos]))
                    _pos++;
            }

            private bool Fail (string message)
            {
                if (Error == null)
                    Error = message;

                return false;
            }

            public SearchRule ParseTop ()
            {
                SkipSpaces ();

                if (AtEnd) {
                    Fail (ErrorEmptyExpression);
                    return null;
                }

                SearchRule rule = ParseRule ();
                if (Error != null)
                    return null;

                SkipSpaces ();

                // ruleset верхнего уровня: `int:a=1,byte:b=2` -> корень с двумя детьми
                List<SearchRule> more = null;
                while (!AtEnd && Current == ',') {
                    _pos++;
                    SkipSpaces ();

                    SearchRule next = ParseRule ();
                    if (Error != null)
                        return null;

                    if (more == null)
                        more = new List<SearchRule> { rule };

                    more.Add (next);
                    SkipSpaces ();
                }

                if (!AtEnd) {
                    if (Current == ')')
                        Fail ("unexpected ')' in rule expression");
                    else
                        Fail ("unexpected text in rule expression: " + _s.Substring (_pos));

                    return null;
                }

                if (more == null)
                    return rule;

                IntersectRule top = new IntersectRule ();
                foreach (SearchRule r in more)
                    top.Rules.Add (r);

                return top;
            }

            private SearchRule ParseRule ()
            {
                SkipSpaces ();

                if (AtEnd) {
                    Fail ("missing rule in rule expression");
                    return null;
                }

                if (Current == ')' || Current == ',') {
                    Fail ("missing rule in rule expression");
                    return null;
                }

                string head = ReadToken ();
                if (head == null)
                    return null;

                SkipSpaces ();

                if (!AtEnd && Current == '(')
                    return ParseGroup (head);

                if (AtEnd || Current != ':') {
                    Fail ("missing ':' in rule: " + head);
                    return null;
                }

                _pos++;
                return ParseLeaf (head);
            }

            private SearchRule ParseGroup (string head)
            {
                bool union = string.Equals (head, "any", StringComparison.OrdinalIgnoreCase);
                bool intersect = string.Equals (head, "all", StringComparison.OrdinalIgnoreCase);

                if (!union && !intersect) {
                    Fail ("unknown rule group: " + head);
                    return null;
                }

                _pos++;    // '('

                GroupRule group = union ? (GroupRule) new UnionRule () : new IntersectRule ();

                SkipSpaces ();

                // пустая группа допустима грамматикой: лёгаси-семантика `all()` = true, `any()` = false
                if (!AtEnd && Current == ')') {
                    _pos++;
                    return group;
                }

                while (true) {
                    SearchRule child = ParseRule ();
                    if (Error != null)
                        return null;

                    group.Rules.Add (child);

                    SkipSpaces ();

                    if (AtEnd) {
                        Fail ("missing ')' in rule expression");
                        return null;
                    }

                    if (Current == ',') {
                        _pos++;
                        SkipSpaces ();
                        continue;
                    }

                    if (Current == ')') {
                        _pos++;
                        return group;
                    }

                    Fail ("expected ',' or ')' in rule expression");
                    return null;
                }
            }

            private SearchRule ParseLeaf (string kind)
            {
                SkipSpaces ();

                string name = ReadToken ();
                if (name == null)
                    return null;

                SkipSpaces ();

                string op = ReadOpToken ();
                if (op == null)
                    return null;

                SkipSpaces ();

                bool valueQuoted;
                string value = ReadValueToken (out valueQuoted);
                if (Error != null)
                    return null;

                if (value != null && valueQuoted)
                    value = Unescape (value);

                return BuildFromTokens (kind, name, op, value);
            }

            // Лист по разобранным токенам: вид тега -> фабрика правил (`BuildLeafRule`/
            // `BuildWildcardRule`), т.е. те же тексты ошибок, что и у мутаций UI.
            private SearchRule BuildFromTokens (string kind, string name, string op, string value)
            {
                if (string.Equals (kind, "*", StringComparison.OrdinalIgnoreCase)
                    || string.Equals (kind, "wildcard", StringComparison.OrdinalIgnoreCase))
                    return BuildWildcardRule (name, op, value, out Error);

                TagType type;
                if (!TryKindToken (kind, out type)) {
                    Fail ("unknown rule kind: " + kind);
                    return null;
                }

                return BuildLeafRule (type, name, op, value, out Error);
            }

            // Токен имени/значка wildcard: до пробела, скобок, запятой, двоеточия, кавычки или
            // символа, начинающего оператор (`=`,`!`,`<`,`>`). Имена с такими символами — только в
            // кавычках.
            private string ReadToken ()
            {
                if (Current == '"')
                    return ReadQuoted ();

                int start = _pos;

                while (!AtEnd) {
                    char c = _s[_pos];

                    if (char.IsWhiteSpace (c))
                        break;
                    if (c == '(' || c == ')' || c == ',' || c == ':' || c == '"' || c == ';'
                        || c == '=' || c == '!' || c == '<' || c == '>')
                        break;

                    _pos++;
                }

                if (_pos == start) {
                    Fail ("missing rule name");
                    return null;
                }

                return _s.Substring (start, _pos - start);
            }

            private string ReadOpToken ()
            {
                if (AtEnd) {
                    Fail ("missing operator in rule");
                    return null;
                }

                char c = Current;

                if (c == '=' || c == '>' || c == '<') {
                    _pos++;
                    return c.ToString ();
                }

                if (c == '!') {
                    _pos++;
                    if (!AtEnd && Current == '=') {
                        _pos++;
                        return "!=";
                    }

                    string word = ReadWord ();
                    if (word == null)
                        return null;

                    return "!" + word;
                }

                return ReadWord ();
            }

            private string ReadWord ()
            {
                int start = _pos;

                while (!AtEnd) {
                    char c = _s[_pos];

                    if (char.IsWhiteSpace (c))
                        break;
                    if (!char.IsLetter (c) && c != '_')
                        break;

                    _pos++;
                }

                if (_pos == start) {
                    Fail ("missing operator in rule");
                    return null;
                }

                return _s.Substring (start, _pos - start);
            }

            private string ReadValueToken (out bool quoted)
            {
                quoted = false;

                if (AtEnd || Current == ',' || Current == ')')
                    return null;

                if (Current == '"') {
                    string raw = ReadRawQuoted ();
                    if (raw == null)
                        return null;

                    quoted = true;
                    return raw;
                }

                int start = _pos;

                while (!AtEnd) {
                    char c = _s[_pos];

                    if (char.IsWhiteSpace (c))
                        break;
                    if (c == ',' || c == ')' || c == '(' || c == '"' || c == ';')
                        break;

                    _pos++;
                }

                if (_pos == start) {
                    Fail ("missing rule value");
                    return null;
                }

                return _s.Substring (start, _pos - start);
            }

            // Сырое содержимое кавычек (без внешних кавычек), `""` — экранированная кавычка.
            private string ReadRawQuoted ()
            {
                _pos++;    // открывающая "

                StringBuilder sb = new StringBuilder ();

                while (true) {
                    if (AtEnd) {
                        Fail ("unterminated quoted text in rule expression");
                        return null;
                    }

                    char c = _s[_pos];

                    if (c == '"') {
                        if (_pos + 1 < _s.Length && _s[_pos + 1] == '"') {
                            sb.Append ('"');
                            _pos += 2;
                            continue;
                        }

                        _pos++;
                        return sb.ToString ();
                    }

                    if (c == ';') {
                        Fail (ErrorSemicolon);
                        return null;
                    }

                    sb.Append (c);
                    _pos++;
                }
            }

            private string ReadQuoted ()
            {
                string raw = ReadRawQuoted ();
                return raw;
            }

            private static string Unescape (string value)
            {
                // внешние кавычки уже сняты, а `""` разобраны в ReadRawQuoted
                return value;
            }
        }

        // Вид тега по токену грамматики. Поддерживаемые виды — ровно десктопный набор правил
        // (`RuleTreeController.cs:270-292`); прочие `TagType` дают `unsupported rule type: <TAG_X>`.
        public static bool TryKindToken (string token, out TagType type)
        {
            type = TagType.TAG_END;

            if (string.IsNullOrEmpty (token))
                return false;

            switch (token.Trim ().ToLowerInvariant ()) {
                case "byte": type = TagType.TAG_BYTE; return true;
                case "short": type = TagType.TAG_SHORT; return true;
                case "int": type = TagType.TAG_INT; return true;
                case "long": type = TagType.TAG_LONG; return true;
                case "float": type = TagType.TAG_FLOAT; return true;
                case "double": type = TagType.TAG_DOUBLE; return true;
                case "string": type = TagType.TAG_STRING; return true;
                case "bytearray":
                case "byte_array": type = TagType.TAG_BYTE_ARRAY; return true;
                case "intarray":
                case "int_array": type = TagType.TAG_INT_ARRAY; return true;
                case "longarray":
                case "long_array": type = TagType.TAG_LONG_ARRAY; return true;
                case "shortarray":
                case "short_array": type = TagType.TAG_SHORT_ARRAY; return true;
                case "list": type = TagType.TAG_LIST; return true;
                case "compound": type = TagType.TAG_COMPOUND; return true;
                default: return false;
            }
        }
    }
}
