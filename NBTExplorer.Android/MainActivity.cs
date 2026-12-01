using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Widget;
using NBTExplorer.Model;
using NBTExplorer.Model.Search;
using NBTModel.Interop;
using Substrate.Nbt;
using OsEnvironment = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

// Алиас ОБЯЗАТЕЛЕН: `RootNamespace = NBTExplorer.Android` означает, что внутри namespace
// `NBTExplorer.Android` идентификатор `Android` разрешается во вложенное пространство имён, а не в
// global::Android (CS0234 на `Android.Text.InputTypes`), поэтому имена из `Android.Text` заводятся
// коротким именем на уровне файла (тот же приём, что `OsEnvironment`/`AndroidUri` выше, report.md §6).
using InputTypes = Android.Text.InputTypes;

namespace NBTExplorer.Android
{
    // Главный экран: два режима в одном `ListView` — браузер файлов и дерево тегов открытого документа.
    //
    // Режимы переключаются одним и тем же списком (фаза S7):
    //   * браузер — `FileBrowserAdapter` (строки каталога, навигация тапом, формат `NBTE-LIST` из S6);
    //   * дерево  — `NbtTreeAdapter` (плоский список видимых узлов `result.Node`).
    // В дерево переходим после УСПЕШНОГО открытия файла (`NbtDocumentOpener.Open`, узел ≠ DirectoryDataNode);
    // обратно — кнопка `Files` (сохраняет состояние раскрытия дерева), кнопка `Tree` (возврат к тому же
    // дереву без повторного открытия файла), либо аппаратная «назад». Браузер и его логика НЕ удалены:
    // навигация по каталогам работает ровно как в S6 (те же `NBTE-LIST` строки).
    //
    // ФАЗА S8 (редактирование тегов):
    //   * короткий тап по строке дерева = раскрыть/свернуть (как в S7), ДОЛГИЙ тап = ВЫБОР узла
    //     (`NBTE-SELECT`, подсветка строки, панель кнопок действий); обработчики раздельные
    //     (`ItemClick` и `ItemLongClick`), поэтому короткий и долгий тапы не конфликтуют;
    //   * кнопки `Edit`/`Rename`/`New`/`Paste`/`Copy`/`Cut`/`Delete`/`Save`/`Done` активны строго по
    //     возможностям модели (`CanEditNode`, `CanRenameNode`, `CanCreateTag`, `CanPasteIntoNode`,
    //     `CanCopyNode`, `CanCutNode`, `CanDeleteNode`); неактивные — `Enabled = false`, не скрываются;
    //   * ЛЮБАЯ работа с моделью (мутации, `Expand/Collapse`, `Save`, чтение возможностей, показ
    //     диалогов через делегаты `FormRegistry`) выполняется в рабочем потоке `Task.Run` с флагом
    //     занятости `_busy` (повторный вход игнорируется). На UI-поток возвращаются список, подсветка,
    //     пересборка плоского списка (`RebuildTree`) и статусная строка;
    //   * `Save` сохраняет КОРЕНЬ открытого документа (тот узел, что дал `OpenDocument`), а не
    //     выбранный узел; несохранённые изменения помечены `*` в статусной строке;
    //   * отладочный extra `nbte-act <операции через ';'>` прогоняет ТЕ ЖЕ пути без тапов по диалогам
    //     (режим авто-ответа `AndroidFormHost.AutoReply`), см. `NbtEditScript.Parse`.
    //
    // ФАЗА S9b-2 (интерактивная панель поиска; кнопки вызывают ТЕ ЖЕ ядра, что и `nbte-act`):
    //   * отдельный ряд с кнопкой `Search` (активна, когда у открытого документа есть корень поиска —
    //     `NbtSearchLogic.IsSearchable`, посчитанный рабочим потоком) и скрытая панель из двух рядов:
    //     `EditText` + `Find` + `Next`, затем `mode: name|value|rule` + `Replace` + `Replace all` +
    //     `Del match: off|on` + `Close`;
    //   * `Next`/`Replace` активны только при живом обходе (`_searchState != null`), то есть после
    //     `result=end` ядро гасит их само; `Find`/`Replace all` — при открытом документе;
    //   * в сводке две строки поиска: прогресс `search <mode> '<query>': N matches, cursor <path>`
    //     (С9b-1) и состояние панели `search mode: …, del match: …, replacements: N` (S9b-2);
    //   * редактор правил и редактор замен — С9b-2b: панель корректно работает и без правил, отказ
    //     виден как `NBTE-SEARCH … error=no_search_rules_configured` + заметка/Toast ядра.
    //
    // Имя Java-класса задано ЯВНО (`Name = "ru.specter.nbtexplorerapk.MainActivity"`), чтобы activity
    // запускалась из `am start -n ru.specter.nbtexplorerapk/ru.specter.nbtexplorerapk.MainActivity`.
    // `MainLauncher = true` НЕ ставится: он добавляет в merged-манифест второй лаунчер-`<activity>`.
    // `Exported = true` обязателен при targetSdk >= 31, иначе AMM0000 при слиянии манифеста (report.md §6).
    // `[Activity(MainAction = …)]` в Microsoft.Android.Sdk 34 не компилируется (CS0246) — intent-filter
    // объявлен отдельным атрибутом (report.md §6).
    [Activity (Name = "ru.specter.nbtexplorerapk.MainActivity",
               Label = "@string/app_name",
               Exported = true)]
    [IntentFilter (new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryLauncher })]
    public class MainActivity : Activity
    {
        // Отладочный вход для автотестов: `am start … --es nbte-open <путь к файлу или каталогу>`.
        public const string OpenPathExtra = "nbte-open";

        // Отладочный вход фазы S7: `am start … --es nbte-tree <путь к файлу>` — открыть документ И
        // автоматически раскрыть дерево, чтобы смоук-тест дерева проходил без тапов.
        public const string TreePathExtra = "nbte-tree";

        // Отладочный вход фазы S8: `am start … --es nbte-act <операции через ';'>` — выполнить над
        // открытым документом те же операции, что делает панель кнопок, но БЕЗ тапов по диалогам.
        // Синтаксис — `NbtEditScript.Parse`.
        public const string ActionExtra = "nbte-act";

        // Глубина автоматического раскрытия для `nbte-tree` (константа — ТЗ фазы S7).
        // Смысл числа 2: раскрываются узлы с глубиной < 2, то есть корень документа (depth = 0) и его
        // дети (depth = 1); в плоском списке оказываются строки глубины <= 2 (корень + дети + внуки).
        // Дальше модель не читаем: полное раскрытие level.dat даёт 115 строк, r.0.0.mca — 1430 строк
        // (замеры по `NBTUtil --printtree`, report.md §4), и на устройстве это был бы лишний ввод/IO.
        private const int AutoExpandDepth = 2;

        // Стартовый каталог браузера: фикстуры смоук-теста, иначе — корень внешнего накопителя.
        private const string PreferredStartDirectory = "/sdcard/Download/NBTExplorerTest";

        private TextView _summary;
        private TextView _pathLabel;
        private Button _upButton;
        private Button _filesButton;
        private Button _treeButton;
        private Button _permissionButton;
        private ListView _list;

        // Панель действий фазы S8 (появляется после долгого тапа).
        private LinearLayout _actionPanel;
        private Button _editAction;
        private Button _renameAction;
        private Button _newAction;
        private Button _pasteAction;
        private Button _copyAction;
        private Button _cutAction;
        private Button _deleteAction;
        private Button _saveAction;
        private Button _doneAction;

        // Панель поиска фазы S9b-2. Кнопка `Search` — отдельным рядом (как `Storage access`): в ряд
        // навигации она не влезает, а девять кнопок панели действий S8 трогать нельзя. Сама панель
        // скрыта (`ViewStates.Gone`) до нажатия `Search`; `Close` прячет её, НЕ сбрасывая состояние
        // обхода (иначе `Next` после повторного открытия панели потерял бы курсор).
        private Button _searchAction;
        private LinearLayout _searchPanel;
        private EditText _searchQuery;
        private Button _findAction;
        private Button _findNextAction;
        private Button _modeAction;
        private Button _replaceAction;
        private Button _replaceAllAction;
        private Button _delMatchAction;
        private Button _closeSearchAction;

        // Признак «у открытого документа есть корень поиска» (`NbtSearchLogic.IsSearchable`).
        // Считается ТОЛЬКО рабочим потоком в `CaptureActionState` (`CanSearchNode` — свойство модели),
        // на UI попадает уже bool; сам обработчик клика модель не читает.
        private bool _canSearchDocument;

        // Признак «обход ИСЧЕРПАН» (`result=end`). Ядро обнуляет `_searchState` только у `searchall`
        // и `replaceall`; ОДИН шаг с `result=end` оставляет обход живым (курсор на последнем
        // совпадении), поэтому для панели исчерпанность снимается отдельно — по итогу последнего
        // шага, посчитанному в рабочем потоке (`CaptureSearchEndState`).
        private bool _searchEnded;

        // Кэш числа тегов замен для статусной строки: `CountReplacementTags` — это `Nodes.Count`
        // отдельного дерева замен (без `Expand()` и без IO), но на время занятого рабочего потока
        // значение не пересчитывается: список могут менять параллельно (`repladd`/`replclear` — это
        // фаза S9b-2b), а статусная строка не имеет права уронить UI исключением.
        private int _replacementCountCache;

        private FileBrowserAdapter _adapter;
        private NbtTreeAdapter _treeAdapter;

        private string _currentDir;
        private bool _lastManaged;
        private string _openSummary;   // строка-сводка открытого документа (пусто — если документ не открывали)
        private string _statusNote;    // строка о последнем действии/отказе (видна поверх сводки)

        // Состояние режима дерева: документ + его корневой узел + флаг «список показывает дерево».
        // `_treeRoot != null` — дерево МОЖНО показать (состояние раскрытия сохраняется в самой модели,
        // поэтому возврат из браузера в дерево не перечитывает файл); `_treeMode` — что сейчас в списке.
        // Сериализация состояния между запусками по-прежнему не делается (report.md §3, отложено).
        private DocumentOpenResult _document;
        private DataNode _treeRoot;
        private bool _treeMode;

        // Фаза S8: выбранный узел, флаг занятости рабочего потока и хост форм/диалогов.
        private DataNode _selected;
        private bool _busy;
        private AndroidFormHost _formHost;

        // ---- фаза S9b: состояние поиска/замены (ПОЛЯ activity, НЕ статика) ----
        //
        // Всё это читается и меняется ТОЛЬКО в рабочем потоке (`Task.Run` скриптового прогона или
        // `RunModelAction` в S9b-2): состояния поиска содержат итераторы обхода и ссылки на узлы
        // модели, поэтому обращения с UI-потока к ним запрещены так же, как к самой модели
        // (report.md §6, «Pitfalls фазы S8»). На UI возвращаются только уже готовые СТРОКИ
        // (`_searchSummary`) и подсветка (`_pendingSelection` + `ActionOutcome.SelectNode`).
        //
        //   _searchRules      — текущий набор правил (`ruleset:`); `null` — правил нет;
        //   _replacementRoot  — МНОЖЕСТВО ЗАМЕН (отдельное дерево тегов, десктопный «Replacement
        //                       Tags»); создаётся лениво `NbtSearchLogic.CreateReplacementRoot()`;
        //   _deleteMatching   — флаг «совпавшие теги удалять перед вставкой замен» (`delmatch:`);
        //   _searchState      — активный обход, живой между `search:` и `findnext`;
        //   _searchResult     — итог последнего шага/серии (для статуса и курсора);
        //   _searchCursor     — номер текущего совпадения в `_searchState.Discovered` (0 = нет);
        //   _searchModeToken  — режим последнего запуска/попытки: нужен, чтобы строка отказа
        //                       `findnext` без активного поиска всё равно печатала допустимый
        //                       токен `mode=` (регэксп `SearchRx` не принимает `-`);
        //   _searchSummary    — готовая строка статуса `search <mode> '<query>': N matches, cursor …`;
        //   _pendingSelection — узел, который надо подсветить на UI после рабочего потока.
        private GroupRule _searchRules;
        private DataNode _replacementRoot;
        private bool _deleteMatching;
        private ISearchState _searchState;
        private NbtSearchResult _searchResult;
        private int _searchCursor;
        private string _searchModeToken;
        private string _searchSummary;
        private DataNode _pendingSelection;

        // Тексты отказов домена поиска/замены (печатателем санитизируются: пробел → `_`).
        private const string ErrorNoRules = "no search rules configured";
        private const string ErrorNoSearch = "no active search";
        private const string ErrorNodeNotFound = "node not found: ";
        private const string ErrorBadMode = "unknown search mode: ";
        private const string ErrorBadFlag = "expected 'on' or 'off'";
        private const string ErrorBadTagType = "unknown tag type: ";

        protected override void OnCreate (Bundle savedInstanceState)
        {
            base.OnCreate (savedInstanceState);

            // ФАЗА S8 (п.3/п.4): делегаты форм и контроллер буфера обязаны появиться ДО первого
            // обращения к модели. Иначе: rename недоступен целиком (гейтинг `FormRegistry.EditString
            // != null` в TagDataNode.cs:258), создание тега невозможно (`FormRegistry.CreateNode`),
            // правка значения невозможна (`EditTagScalar`), а `RegionFileDataNode.ExpandCore`
            // (RegionFileDataNode.cs:91-94) молча глотает битый region без `FormRegistry.MessageBox`
            // (report.md §6, пункт 6 «мусорный region даёт 0 чанков молча»).
            NbtClipboardController.Initialize (AndroidNbtClipboard.Instance);
            AndroidNbtClipboard.Instance.Attach (this, true);

            _formHost = new AndroidFormHost (this);
            _formHost.Register ();

            BuildUi ();

            string openPath = (Intent != null) ? Intent.GetStringExtra (OpenPathExtra) : null;
            string treePath = (Intent != null) ? Intent.GetStringExtra (TreePathExtra) : null;
            string actSpec = (Intent != null) ? Intent.GetStringExtra (ActionExtra) : null;

            // Каталог для показа списка: либо каталог из extra, либо каталог файла из extra,
            // либо стартовый каталог браузера. `nbte-tree` приоритетнее, если заданы оба extra.
            string hint = !string.IsNullOrEmpty (treePath) ? treePath : openPath;
            string dir = StartDirectoryFor (hint);
            Navigate (dir);

            List<NbtEditScript.EditAction> actions = NbtEditScript.Parse (actSpec);

            if (!string.IsNullOrEmpty (treePath))
                OpenDocument (treePath, AutoExpandDepth, actions);
            else if (!string.IsNullOrEmpty (openPath))
                OpenDocument (openPath, 0, actions);
            else {
                if (actions.Count > 0) {
                    NbtProbeLog.Failure ("nbte-act", "no document opened (use nbte-open or nbte-tree first)");
                    _statusNote = "nbte-act: нет открытого документа — задай nbte-open или nbte-tree";
                }

                SetSummary (BuildSummaryText ());
            }
        }

        protected override void OnResume ()
        {
            base.OnResume ();

            // Буфер обмена (фаза S8): при возврате из других приложений пробуем импорт из системы.
            // Дороже одного `GetPrimaryClip` это не обходится: разбор кэшируется по признаку текста
            // (AndroidNbtClipboard), а собственный буфер не затирается.
            AndroidNbtClipboard.Instance.Attach (this, true);

            // После возврата из экранов права пересчитываем статус; список перезагружаем ТОЛЬКО если
            // состояние all-files access реально изменилось — иначе каждое onResume печатало бы
            // дубль NBTE-LIST (в логе смоук-теста это мешало бы разбору).
            bool before = _lastManaged;
            SetSummary (BuildSummaryText ());

            if (!string.IsNullOrEmpty (_currentDir) && _lastManaged != before) {
                Navigate (_currentDir);

                // Если до изменения права открыто дерево — возвращаем его поверх обновлённого списка
                // (одна пересборка = одна строка NBTE-TREE).
                if (_treeMode)
                    ShowDocumentTree ();
            }

            // Возможности кнопок могли измениться (например, в системном буфере появился тег из
            // другого приложения) — пересчитываем их тем же рабочим потоком.
            if (_treeMode && !_busy)
                RefreshActionState ();
        }

        // Незавершённые диалоги гасятся вместе с activity, иначе рабочий поток останется ждать
        // `ManualResetEventSlim` навсегда: Android на destroy сам не вызывает наши слушатели,
        // он только пишет WindowLeaked.
        protected override void OnDestroy ()
        {
            if (_formHost != null)
                _formHost.Abandon ();

            base.OnDestroy ();
        }

        // Кнопочная/жестовая навигация «назад»: сначала выход из дерева в браузер того же каталога,
        // затем — шаг на родительский каталог, а не выход из приложения, пока мы не в корне.
        // В привязке Mono.Android 34 метод `Activity.OnBackPressed()` — public virtual (не protected),
        // поэтому override обязан оставаться public (ошибка CS0507). Предупреждение CA1422 об
        // устаревании `base.OnBackPressed()` погашено project-scoped NoWarn в csproj (report.md §6).
        public override void OnBackPressed ()
        {
            if (_treeMode) {
                ShowBrowser ();
                return;
            }

            string parent = ParentDirectory (_currentDir);
            if (parent != null) {
                ClearDocument ();
                Navigate (parent);
                SetSummary (BuildSummaryText ());
                return;
            }

            base.OnBackPressed ();
        }

        private void BuildUi ()
        {
            LinearLayout root = new LinearLayout (this);
            root.Orientation = Orientation.Vertical;
            root.SetPadding (Dp (10), Dp (8), Dp (10), Dp (8));

            _summary = new TextView (this);
            _summary.SetTextSize (ComplexUnitType.Sp, 13f);
            root.AddView (_summary);

            _pathLabel = new TextView (this);
            _pathLabel.SetTextSize (ComplexUnitType.Sp, 12f);
            root.AddView (_pathLabel);

            // Ряд навигационных кнопок. `Files`/`Tree` появились в фазе S7: переключение режимов
            // «браузер файлов ↔ дерево» без потери состояния дерева. `Storage access` вынесен в
            // отдельную строку — четыре кнопки (`Up`, `Files`, `Tree`, `Storage access`) в одном
            // горизонтальном ряду на узком экране не помещаются и обрезаются.
            LinearLayout nav = new LinearLayout (this);
            nav.Orientation = Orientation.Horizontal;

            _upButton = new Button (this);
            _upButton.Text = "Up";
            _upButton.Click += delegate { GoUp (); };
            nav.AddView (_upButton);

            _filesButton = new Button (this);
            _filesButton.Text = "Files";
            _filesButton.Click += delegate { ShowBrowser (); };
            nav.AddView (_filesButton);

            _treeButton = new Button (this);
            _treeButton.Text = "Tree";
            _treeButton.Enabled = false;
            _treeButton.Click += delegate { ShowDocumentTree (); };
            nav.AddView (_treeButton);

            root.AddView (nav);

            LinearLayout perm = new LinearLayout (this);
            perm.Orientation = Orientation.Horizontal;

            _permissionButton = new Button (this);
            _permissionButton.Text = "Storage access";
            _permissionButton.Click += delegate { OpenStorageSettings (); };
            perm.AddView (_permissionButton);

            root.AddView (perm);

            // РЯД КНОПКИ ПОИСКА (фаза S9b-2). Отдельный ряд — по той же причине, что и `Storage
            // access`: в навигационный ряд четвёртой кнопкой она уже не помещается (строка режется).
            // Активность выставляет `ApplyActionState` по флагу `CanSearch`, посчитанному рабочим
            // потоком (панель доступна только когда открыт документ с search-возможностью).
            LinearLayout searchRow = new LinearLayout (this);
            searchRow.Orientation = Orientation.Horizontal;

            _searchAction = MakeSearchAction (searchRow, Resource.String.act_search, delegate { DoOpenSearch (); });

            root.AddView (searchRow);

            // ПАНЕЛЬ ПОИСКА (фаза S9b-2): два ряда.
            //   ряд 1 — поле запроса + `Find` + `Next`;
            //   ряд 2 — `Mode` (в подписи текущий режим) + `Replace` + `Replace all` + `Del match` +
            //           `Close`.
            // Ряд из пяти кнопок с weight=1 — тот же приём, что `actions1`/`actions2` фазы S8: на
            // узком экране строка из пяти подписей иначе не помещается.
            _searchPanel = new LinearLayout (this);
            _searchPanel.Orientation = Orientation.Vertical;
            _searchPanel.Visibility = ViewStates.Gone;

            LinearLayout search1 = new LinearLayout (this);
            search1.Orientation = Orientation.Horizontal;

            _searchQuery = new EditText (this);
            _searchQuery.Hint = GetString (Resource.String.hint_search);
            _searchQuery.SetTextSize (ComplexUnitType.Sp, 12f);
            _searchQuery.SetSingleLine (true);

            // Тип ввода — константа СРАЗУ нужного типа: `TextView.InputType` в привязке Mono.Android
            // 34 имеет тип `Android.Text.InputTypes`, а не int (числовой флаг даёт CS0266, §6 S8).
            // Пишется коротким именем-алиасом: `Android.Text.…` внутри namespace `NBTExplorer.Android`
            // разрешилось бы во вложенное пространство имён (CS0234, §6 S6).
            _searchQuery.InputType = InputTypes.ClassText;

            // Поле получает вес 2 против 1 у `Find`/`Next`: одной трети ширины на ввод имени тега не
            // хватает, кнопки же короткими подписями занимают ровно своё.
            search1.AddView (_searchQuery, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 2f));

            _findAction = MakeSearchAction (search1, Resource.String.act_find, delegate { DoFind (); });
            _findNextAction = MakeSearchAction (search1, Resource.String.act_next, delegate { DoFindNext (); });

            _searchPanel.AddView (search1);

            LinearLayout search2 = new LinearLayout (this);
            search2.Orientation = Orientation.Horizontal;

            _modeAction = MakeSearchAction (search2, Resource.String.act_mode_name, delegate { CycleSearchMode (); });
            _replaceAction = MakeSearchAction (search2, Resource.String.act_replace, delegate { DoReplace (); });
            _replaceAllAction = MakeSearchAction (search2, Resource.String.act_replace_all, delegate { DoReplaceAll (); });
            _delMatchAction = MakeSearchAction (search2, Resource.String.act_del_match_off, delegate { DoDelMatch (); });
            _closeSearchAction = MakeSearchAction (search2, Resource.String.act_close, delegate { DoCloseSearch (); });

            _searchPanel.AddView (search2);

            root.AddView (_searchPanel);

            // ПАНЕЛЬ ДЕЙСТВИЙ ФАЗЫ S8. Скрыта до долгого тапа. Две строки вместо девяти кнопок
            // в одной: на узком экране строка не помещается, а ТЗ требует неактивные кнопки
            // держать видимыми (`Enabled = false`, не скрывать).
            _actionPanel = new LinearLayout (this);
            _actionPanel.Orientation = Orientation.Vertical;
            _actionPanel.Visibility = ViewStates.Gone;

            LinearLayout actions1 = new LinearLayout (this);
            actions1.Orientation = Orientation.Horizontal;

            _editAction = MakeAction (actions1, Resource.String.act_edit, delegate { DoEdit (); });
            _renameAction = MakeAction (actions1, Resource.String.act_rename, delegate { DoRename (); });
            _newAction = MakeAction (actions1, Resource.String.act_new, delegate { DoNew (); });
            _pasteAction = MakeAction (actions1, Resource.String.act_paste, delegate { DoPaste (); });
            _copyAction = MakeAction (actions1, Resource.String.act_copy, delegate { DoCopy (); });

            _actionPanel.AddView (actions1);

            LinearLayout actions2 = new LinearLayout (this);
            actions2.Orientation = Orientation.Horizontal;

            _cutAction = MakeAction (actions2, Resource.String.act_cut, delegate { DoCut (); });
            _deleteAction = MakeAction (actions2, Resource.String.act_delete, delegate { DoDelete (); });
            _saveAction = MakeAction (actions2, Resource.String.act_save, delegate { DoSave (); });
            _doneAction = MakeAction (actions2, Resource.String.act_done, delegate { DoDone (); });

            _actionPanel.AddView (actions2);

            root.AddView (_actionPanel);

            _list = new ListView (this);
            _list.ItemClick += OnItemClick;

            // Долгий тап = выбор узла (фаза S8). В AdapterView короткий и долгий обработчики
            // раздельные, поэтому раскрытие/сворачивание и выбор узла не мешают друг другу.
            _list.ItemLongClick += OnItemLongClick;

            // Вес строки списка в вертикальном LinearLayout: конструктор LayoutParams(int, int, …)
            // в привязке Mono.Android принимает int-вес, поэтому вес задаётся свойством Weight (float).
            LinearLayout.LayoutParams listParams = new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent, 0);
            listParams.Weight = 1f;
            root.AddView (_list, listParams);

            SetContentView (root);
        }

        // Кнопка действия: подпись — ИЗ `Resources/values/strings.xml` (по тексту кнопка ищется в
        // `uiautomator dump`), по умолчанию выключена: активность выставляет `ApplyActionState`
        // по возможностям модели (ТЗ фазы S8 п.4).
        private Button MakeAction (LinearLayout row, int labelRes, Action handler)
        {
            Button button = new Button (this);
            button.Text = GetString (labelRes);
            button.SetTextSize (ComplexUnitType.Sp, 12f);
            button.SetSingleLine (true);
            button.Enabled = false;
            button.Click += delegate { handler (); };

            row.AddView (button, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));

            return button;
        }

        // Кнопка панели поиска: тот же стиль, что `MakeAction` (подпись ИЗ `strings.xml`, по умолчанию
        // выключена, вес 1), но compact — вторым рядом идут пять кнопок (≈74 dp на кнопку на узком
        // экране), поэтому шрифт 11 sp, снят `minWidth` и урезан горизонтальный отступ. Подпись всё
        // равно обязана быть ресурсной: по ней кнопка ищется в `uiautomator dump` (report.md §6).
        private Button MakeSearchAction (LinearLayout row, int labelRes, Action handler)
        {
            Button button = new Button (this);
            button.Text = GetString (labelRes);
            button.SetTextSize (ComplexUnitType.Sp, 11f);
            button.SetSingleLine (true);
            button.SetMinWidth (0);
            button.SetPadding (Dp (2), button.PaddingTop, Dp (2), button.PaddingBottom);
            button.Enabled = false;
            button.Click += delegate { handler (); };

            row.AddView (button, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));

            return button;
        }

        private void OnItemClick (object sender, AdapterView.ItemClickEventArgs e)
        {
            // Режим дерева: короткий тап = toggle Expand()/Collapse() — тоже в рабочем потоке
            // (у region-узлов Expand() читает файл, поэтому на UI-потоке его быть не должно).
            if (_treeMode) {
                NbtTreeRow row = (_treeAdapter != null) ? _treeAdapter.RowAt (e.Position) : null;
                if (row == null || row.Node == null)
                    return;

                int position = e.Position;
                bool expanded = row.Node.IsExpanded;   // только флаг модели — IO нет

                RunModelAction (expanded ? "collapse" : "expand", row.Node, delegate (DataNode node) {
                    ActionOutcome outcome = ToggleTreeNodeCore (node);
                    outcome.RestorePosition = position;
                    return outcome;
                });

                return;
            }

            FileBrowserEntry entry = (_adapter != null) ? _adapter.EntryAt (e.Position) : null;
            if (entry == null)
                return;

            if (entry.IsDirectory) {
                ClearDocument ();
                Navigate (entry.Path);
                SetSummary (BuildSummaryText ());
                return;
            }

            OpenDocument (entry.Path, 0, null);
        }

        // Долгий тап по строке дерева = выбор узла: лог `NBTE-SELECT`, подсветка строки, панель
        // кнопок действий. Во время занятого рабочего потока (`_busy`) выбор игнорируется, иначе
        // рабочий поток посчитает флаги возможностей для одного узла, а покажутся они для другого.
        private void OnItemLongClick (object sender, AdapterView.ItemLongClickEventArgs e)
        {
            if (!_treeMode || _busy)
                return;

            NbtTreeRow row = (_treeAdapter != null) ? _treeAdapter.RowAt (e.Position) : null;
            if (row == null || row.Node == null)
                return;

            e.Handled = true;
            SelectNode (row.Node);
        }

        private void SelectNode (DataNode node)
        {
            _selected = node;

            if (_treeAdapter != null)
                _treeAdapter.SetSelected (node);

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Visible;

            NbtProbeLog.Selected (node);

            _statusNote = "selected: " + node.NodePath;
            SetActionsEnabled (false);
            SetSummary (BuildSummaryText ());

            // Возможности узла считывает рабочий поток (часть свойств модели читает буфер и тип
            // значений списка).
            RefreshActionState ();
        }

        private void ClearSelection ()
        {
            _selected = null;

            if (_treeAdapter != null)
                _treeAdapter.SetSelected (null);
        }

        private void GoUp ()
        {
            string parent = ParentDirectory (_currentDir);
            if (parent == null)
                return;

            // Документ относится к прежнему каталогу — уходя в родительский, дерево сбрасываем.
            ClearDocument ();
            Navigate (parent);
            SetSummary (BuildSummaryText ());
        }

        // Переход в каталог: перечисление + обновление списка и подписи пути.
        private void Navigate (string dir)
        {
            if (string.IsNullOrEmpty (dir))
                return;

            try {
                List<FileBrowserEntry> entries = FileBrowser.List (dir);

                int dirs = 0;
                int files = 0;
                foreach (FileBrowserEntry entry in entries) {
                    if (entry.IsDirectory)
                        dirs++;
                    else
                        files++;
                }

                _currentDir = dir;
                _adapter = new FileBrowserAdapter (this, entries, Density);
                _list.Adapter = _adapter;
                _treeMode = false;
                _pathLabel.Text = "dir: " + dir + "   [" + dirs + " dirs, " + files + " files]";

                _upButton.Enabled = ParentDirectory (dir) != null;
                _filesButton.Enabled = false;

                if (_actionPanel != null)
                    _actionPanel.Visibility = ViewStates.Gone;

                // фаза S9b-2: смена каталога — панель поиска тоже прячем (документ относится к
                // прежнему каталогу, а висящая панель с рабочими кнопками search-домена осталась бы
                // над списком чужого каталога).
                HideSearchPanel ();

                NbtProbeLog.Listing (dir, dirs, files);
            } catch (Exception e) {
                SetSummary ("LIST FAILED " + dir + " " + e.GetType ().Name + ": " + e.Message);
            }
        }

        // Открытие файла платформо-независимой моделью: реестр типов → резерв NbtFileDataNode.
        // `autoExpandDepth > 0` — автоматическое раскрытие дерева ДО первой пересборки списка
        // (чтобы на первичное раскрытие была РОВНО ОДНА строка NBTE-TREE, а не несколько).
        //
        // ФАЗА S8: открытие (чтение файла + ленивое раскрытие) и скриптованные операции `nbte-act`
        // выполняются в ОДНОМ рабочем потоке — это и требование «никаких операций модели на
        // UI-потоке», и гарантия порядка `NBTE-OPEN → NBTE-TREE → NBTE-EDIT …` в логе.
        // `actions == null` — обычный интерактивный путь.
        private void OpenDocument (string path, int autoExpandDepth, List<NbtEditScript.EditAction> actions)
        {
            if (!BeginBusy ("open " + path))
                return;

            // фаза S9b: новый документ = новый набор объектов модели, поэтому старый обход поиска
            // аннулируется ЗДЕСЬ (на UI-потоке трогаются только ссылки-поля, модель не читается).
            // Снимок выбора нужен, чтобы рабочий поток не обращался к `_selected` (UI-поле).
            DataNode selection = _selected;
            ResetSearchRuntime ();

            Task.Run (delegate {
                DocumentOpenResult result = null;
                string note = null;

                try {
                    result = NbtDocumentOpener.Open (path);

                    if (result.IsSuccess) {
                        NbtProbeLog.Opened (path, result.Node, result.ChildCount);

                        if (result.IsRegion)
                            NbtProbeLog.Region (path, result.Node, result.ChunkCount);

                        if (autoExpandDepth > 0)
                            AutoExpandToDepth (result.Node, 0, autoExpandDepth);
                    }
                } catch (Exception e) {
                    NbtProbeLog.Failure (path, "open: " + e.GetType ().Name + ": " + e.Message);
                    note = "OPEN FAILED " + path + ": " + e.GetType ().Name + ": " + e.Message;
                }

                if (actions != null && actions.Count > 0) {
                    if (result != null && result.IsSuccess)
                        note = RunScriptedActions (result.Node, path, result.TagsRoot, selection, actions);
                    else
                        note = "nbte-act: документ не открыт, операции пропущены";
                }

                string capturedNote = note;
                DocumentOpenResult captured = result;

                RunOnUiThread (delegate {
                    EndBusy ();
                    FinishOpen (captured);

                    if (capturedNote != null)
                        _statusNote = capturedNote;

                    SetSummary (BuildSummaryText ());
                });
            });
        }

        // Пост-обработка результата открытия на UI-потоке: сводка, состояние дерева, кнопки.
        private void FinishOpen (DocumentOpenResult result)
        {
            if (result == null)
                return;

            // Сводка открытого документа живёт, пока пользователь не уйдёт в другой каталог:
            // onResume не должен её затирать (иначе строка-сводка исчезает сразу после открытия).
            _openSummary = result.Summary ();

            // Каталог (`DirectoryDataNode`) остаётся в режиме браузера: дерево каталогов — не теги.
            // Неудачное открытие — тоже браузер (список не меняется, NBTE-FAIL уже напечатан модельным
            // открывателем).
            if (!result.IsSuccess || result.Node is DirectoryDataNode) {
                _document = null;
                _treeRoot = null;
                _treeButton.Enabled = false;
                ClearSelection ();
                SetActionsEnabled (false);
                SetSummary (BuildSummaryText ());
                return;
            }

            _document = result;

            // Корень дерева = узел ДОКУМЕНТА (`result.Node`, например NbtFileDataNode), а не
            // `result.TagsRoot`: десктоп показывает в дереве именно файл-узел, а `TagsRoot`
            // (compound `Data`) нужен только для счётчика `rootChildren` в NBTE-OPEN (report.md §3).
            _treeRoot = result.Node;

            ShowDocumentTree ();

            // фаза S9b: курсор поиска подсвечивается ПОСЛЕ первой пересборки плоского списка и ДО
            // пересчёта кнопок — тогда `ApplyActionState` считает возможности именно для найденного
            // узла. Раскрытие цепочки родителей выполнено в рабочем потоке (`RevealNodeCore`), здесь
            // только подсветка строки и прокрутка списка.
            ApplyPendingSelection ();

            RefreshActionState ();
        }

        // Вход в режим дерева: переприсоединить адаптер и пересобрать плоский список (одна NBTE-TREE).
        private void ShowDocumentTree ()
        {
            if (_treeRoot == null)
                return;

            if (_treeAdapter == null)
                _treeAdapter = new NbtTreeAdapter (this, Density);

            if (!ReferenceEquals (_list.Adapter, _treeAdapter))
                _list.Adapter = _treeAdapter;

            _treeMode = true;
            _treeButton.Enabled = true;
            _filesButton.Enabled = true;

            RebuildTree ();

            // фаза S9b-2: возврат в дерево из браузера (кнопка `Tree`) обязан возвращать и панель
            // поиска в рабочее состояние: `ShowBrowser` гасит кнопки, а `ApplyActionState` здесь не
            // вызывается (обращения к модели нет, и оно не нужно — `_canSearchDocument` не менялся).
            ApplySearchActionState ();
        }

        // Возврат в режим браузера: список текущего каталога перечисляется заново (одна NBTE-LIST),
        // состояние раскрытия дерева при этом НЕ теряется — модель держит его в DataNode.
        private void ShowBrowser ()
        {
            _treeMode = false;
            _treeButton.Enabled = (_treeRoot != null);

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

            // фаза S9b-2: в браузере панель поиска не нужна (`Find`/`Replace` работают над деревом
            // тегов); состояние обхода при этом НЕ сбрасывается — возврат в дерево кнопкой `Tree`
            // продолжает тот же курсор.
            HideSearchPanel ();

            if (!string.IsNullOrEmpty (_currentDir))
                Navigate (_currentDir);

            SetSummary (BuildSummaryText ());
        }

        // Пересборка плоского списка видимых узлов. РОВНО одна строка NBTE-TREE на пересборку
        // (ТЗ фазы S7): вызывается из ShowDocumentTree и из продолжения рабочего потока после
        // тапа/операции. Обход читает только состояние модели (`IsExpanded`, `NodeDisplay`) —
        // никакого IO, поэтому UI-поток здесь допустим: ТЗ фазы S8 п.4 прямо предписывает
        // `RunOnUiThread(() => RebuildTree())`.
        private void RebuildTree ()
        {
            if (_treeRoot == null)
                return;

            List<NbtTreeRow> rows = NbtTreeAdapter.Flatten (_treeRoot);

            if (_treeAdapter == null)
                _treeAdapter = new NbtTreeAdapter (this, Density);

            _treeAdapter.SetRows (rows);

            int expanded = NbtTreeAdapter.CountExpanded (rows);
            int maxDepth = NbtTreeAdapter.MaxDepth (rows);
            string docPath = (_document != null) ? _document.FilePath : _treeRoot.NodePath;

            _pathLabel.Text = "tree: " + docPath + "   [" + rows.Count + " visible, " + expanded + " expanded]";
            _upButton.Enabled = ParentDirectory (_currentDir) != null;

            NbtProbeLog.Tree (docPath, rows.Count, expanded, maxDepth);
        }

        // Тап по строке дерева: раскрыть/свернуть узел (тело работает в рабочего потока, пересборка
        // списка — на UI). Правка/создание/удаление/rename — кнопками панели (фаза S8).
        private ActionOutcome ToggleTreeNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // Тап по листу (детей нет и не предвидится) игнорируется: пересборка ничего бы не изменила,
            // а лишняя NBTE-TREE в логе сломала бы правило «одна строка на пересборку».
            if (!node.IsExpanded && !node.HasUnexpandedChildren) {
                outcome.Rebuild = false;
                outcome.Note = "no children: " + node.NodePath;
                return outcome;
            }

            if (node.IsExpanded) {
                // Легаси-модель: `Collapse()` молча отказывает, если узел изменён (`IsModified`) —
                // признак проверяется по факту, а не по намерению (после правок фазы S8 этот путь реален).
                node.Collapse ();

                if (!node.IsExpanded) {
                    NbtProbeLog.Collapsed (node);
                    outcome.Rebuild = true;
                    outcome.Note = "collapsed: " + node.NodePath;
                    return outcome;
                }

                outcome.Rebuild = false;
                outcome.Note = "collapse refused (IsModified): " + node.NodePath;
                return outcome;
            }

            try {
                node.Expand ();
            } catch (Exception e) {
                // Ленивое чтение может упасть на битом поддереве (например chunk в region-файле).
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "EXPAND FAILED " + node.NodePath;
                return outcome;
            }

            if (node.IsExpanded) {
                NbtProbeLog.Expanded (node, node.Nodes.Count);
                outcome.Rebuild = true;
                outcome.Note = "expanded: " + node.NodePath;
            } else {
                outcome.Rebuild = false;
            }

            return outcome;
        }

        // Автоматическое раскрытие (для `nbte-tree`): узлы глубины `depth < maxDepth`, то есть при
        // maxDepth = 2 раскрываются корень (0) и его дети (1), а в списке видны строки глубины <= 2.
        // NBTE-EXPAND здесь НЕ печатается: это первичное раскрытие, а не действие пользователя, —
        // факт фиксирует единственная NBTE-TREE после первой пересборки (формат — NbtProbeLog.cs).
        private static void AutoExpandToDepth (DataNode node, int depth, int maxDepth)
        {
            if (node == null || depth >= maxDepth)
                return;

            try {
                node.Expand ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                return;
            }

            foreach (DataNode child in node.Nodes)
                AutoExpandToDepth (child, depth + 1, maxDepth);
        }

        // Выход из режима дерева со сбросом документа (ушли в другой каталог).
        private void ClearDocument ()
        {
            _document = null;
            _treeRoot = null;
            _treeMode = false;
            _openSummary = null;
            _treeButton.Enabled = false;

            ClearSelection ();

            // фаза S9b: состояние поиска привязано к объектам модели закрытого документа
            // (`ISearchState.RootNode`, итератор обхода, узел-курсор) — при смене/закрытии
            // обязательен полный сброс, иначе `findnext` продолжал бы обход мёртвого дерева.
            // Правила и множество замен остаются: они от документа не зависят (десктопная
            // `FindReplace` живёт между открыми файлов).
            ResetSearchRuntime ();

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

            // фаза S9b-2: панель поиска скрывается вместе с документом; флаг «есть корень поиска»
            // снимается ЗДЕСЬ же, иначе кнопка `Search` осталась бы активной над каталогом, где
            // открывать уже нечего (`ApplyActionState` пересчитает его только при следующем
            // обращении к модели).
            _canSearchDocument = false;
            HideSearchPanel ();
        }

        // ============================================================
        //  ФАЗА S8: рабочий поток, панель действий, операции модели
        // ============================================================

        // Результат модельной операции: считается в рабочем потоке, применяется на UI.
        private sealed class ActionOutcome
        {
            public string Note;
            public bool Rebuild = true;
            public bool DropSelection;
            public bool Failed;
            public int RestorePosition = -1;

            // фаза S9b: узел, который надо выделить в дереве по итогам операции (курсор поиска).
            // Рабочий поток ТОЛЬКО сообщает ссылку; `SetSelected`/прокрутка списка — на UI.
            public DataNode SelectNode;
        }

        // Снимок возможностей узла (модельные свойства читаются в рабочем потоке).
        private struct ActionState
        {
            public bool CanEdit;
            public bool CanRename;
            public bool CanCreate;
            public bool CanPaste;
            public bool CanCopy;
            public bool CanCut;
            public bool CanDelete;
            public bool CanSave;

            // фаза S9b-2: есть ли у открытого документа КОРЕНЬ ПОИСКА (`CanSearchNode` выбранного
            // узла / тег-корня / узла документа) — по этому флагу активна кнопка `Search`.
            public bool CanSearch;
        }

        private bool BeginBusy (string what)
        {
            if (_busy) {
                _statusNote = "ignored (busy): " + what;
                SetSummary (BuildSummaryText ());
                return false;
            }

            _busy = true;
            SetActionsEnabled (false);

            // фаза S9b-2: кнопки панели поиска гасятся на время рабочего потока отдельным методом —
            // девять кнопок S8 при этом не затрагиваются (они переживают работу панели поиска).
            SetSearchActionsEnabled (false);

            _statusNote = "running: " + what;
            SetSummary (BuildSummaryText ());

            return true;
        }

        private void EndBusy ()
        {
            _busy = false;
        }

        // Общий каркас: `work` выполняется в рабочем потоке — в нём же модель вызывает делегаты
        // `FormRegistry`, то здесь же и показывается диалог (он публикуется на UI через
        // `RunOnUiThread`, а рабочий поток ждёт `ManualResetEventSlim` — AndroidFormHost).
        // На UI возвращаются пересборка списка, позиция, активность кнопок и статусная строка.
        private void RunModelAction (string what, DataNode target, Func<DataNode, ActionOutcome> work)
        {
            if (_formHost == null) {
                NbtProbeLog.Failure (NodePathOf (target), "form host is not ready");
                return;
            }

            if (!BeginBusy (what))
                return;

            DataNode doc = DocumentNode ();
            DataNode selection = _selected;

            // фаза S9b-2: снимок полей (НЕ свойств модели) нужен расчёту `CanSearch` в рабочем
            // потоке — `SearchScopeRoot`/`IsSearchable` читают `CanSearchNode`, поэтому с UI-потока
            // их вызывать нельзя (правило фазы S8).
            ScriptScope scope = CaptureScope ();

            Task.Run (delegate {
                ActionOutcome outcome;

                try {
                    outcome = work (target);
                } catch (Exception e) {
                    NbtProbeLog.Failure (NodePathOf (target), what + ": " + e.GetType ().Name + ": " + e.Message);
                    outcome = new ActionOutcome ();
                    outcome.Note = "FAILED " + what + ": " + e.GetType ().Name + ": " + e.Message;
                    outcome.Failed = true;
                }

                ActionState state = CaptureActionState (outcome.DropSelection ? null : selection, doc, scope);
                ActionOutcome captured = outcome;

                RunOnUiThread (delegate {
                    EndBusy ();

                    if (captured.DropSelection)
                        ClearSelection ();

                    if (captured.Rebuild && _treeMode)
                        RebuildTree ();

                    if (captured.RestorePosition >= 0 && _list != null)
                        _list.SetSelection (captured.RestorePosition);

                    // фаза S9b: курсор поиска/замены (рабочий поток только сообщил ссылку) —
                    // подсветка и прокрутка после пересборки плоского списка.
                    if (captured.SelectNode != null) {
                        _pendingSelection = captured.SelectNode;
                        ApplyPendingSelection ();
                    }

                    ApplyActionState (state);
                    _statusNote = captured.Note;
                    SetSummary (BuildSummaryText ());
                });
            });
        }

        // Возможности выбранного узла + корня документа — в рабочем потоке: `CanPasteIntoNode` у
        // TAG_List читает и разбирает буфер (report.md §6), `CanCreateTag` у TAG_List читает тип
        // значений, `Save`-гейтинг смотрит на сам документ. На UI остаётся только показ.
        private void RefreshActionState ()
        {
            if (_treeRoot == null || !_treeMode)
                return;

            if (!BeginBusy ("inspect"))
                return;

            DataNode doc = DocumentNode ();
            DataNode selection = _selected;

            // фаза S9b-2: возможности панели поиска считаются по ТОМУ ЖЕ снимку корня поиска, что и
            // операции кнопок (`SearchScopeRoot`), — иначе `Search` могла бы быть активна для узла,
            // который её кнопки потом не сумеют обработать.
            ScriptScope scope = CaptureScope ();

            Task.Run (delegate {
                ActionState state = CaptureActionState (selection, doc, scope);

                RunOnUiThread (delegate {
                    EndBusy ();
                    ApplyActionState (state);
                    SetSummary (BuildSummaryText ());
                });
            });
        }

        private static ActionState CaptureActionState (DataNode node, DataNode doc, ScriptScope scope)
        {
            ActionState state = new ActionState ();

            if (node != null) {
                state.CanEdit = node.CanEditNode;
                state.CanRename = node.CanRenameNode;
                state.CanCreate = NbtEditScript.HasCreatableType (node);
                state.CanPaste = node.CanPasteIntoNode;
                state.CanCopy = node.CanCopyNode;
                state.CanCut = node.CanCutNode;
                state.CanDelete = node.CanDeleteNode;
            }

            state.CanSave = (doc != null);

            // фаза S9b-2: searchable-флаг считается здесь, а не в обработчике клика:
            // `NbtSearchLogic.IsSearchable` — это `DataNode.CanSearchNode` (свойство модели), и брать
            // его с UI-потока нельзя. Корень берётся тот же, что у ядер (`SearchScopeRoot`):
            // выбранный узел → тег-корень → узел документа.
            state.CanSearch = NbtSearchLogic.IsSearchable (SearchScopeRoot (scope));

            return state;
        }

        private void ApplyActionState (ActionState state)
        {
            if (_editAction == null)
                return;

            _editAction.Enabled = state.CanEdit;
            _renameAction.Enabled = state.CanRename;
            _newAction.Enabled = state.CanCreate;
            _pasteAction.Enabled = state.CanPaste;
            _copyAction.Enabled = state.CanCopy;
            _cutAction.Enabled = state.CanCut;
            _deleteAction.Enabled = state.CanDelete;
            _saveAction.Enabled = state.CanSave;
            _doneAction.Enabled = (_actionPanel != null && _actionPanel.Visibility == ViewStates.Visible);

            // фаза S9b-2: панель поиска обновляется ТОГДА ЖЕ, когда обновляется панель действий —
            // так она получает и посчитанный рабочим потоком флаг `CanSearch`, и актуальный признак
            // живого обхода (`_searchState`) после каждого поиска/замены. Девять кнопок S8 при этом
            // остаются нетронутыми.
            _canSearchDocument = state.CanSearch;
            UpdateSearchLabels ();
            ApplySearchActionState ();
        }

        private void SetActionsEnabled (bool enabled)
        {
            if (_editAction == null)
                return;

            _editAction.Enabled = enabled;
            _renameAction.Enabled = enabled;
            _newAction.Enabled = enabled;
            _pasteAction.Enabled = enabled;
            _copyAction.Enabled = enabled;
            _cutAction.Enabled = enabled;
            _deleteAction.Enabled = enabled;
            _saveAction.Enabled = enabled;
            _doneAction.Enabled = enabled;
        }

        // ---- фаза S9b-2: активность кнопок панели поиска ----

        // Временное гашение кнопок панели поиска на время рабочего потока (`BeginBusy`). Отдельно от
        // `SetActionsEnabled`: панель поиска живёт независимо от панели действий S8, а «реальная»
        // активность возвращается через `ApplySearchActionState`.
        private void SetSearchActionsEnabled (bool enabled)
        {
            if (_findAction == null)
                return;

            _findAction.Enabled = enabled;
            _findNextAction.Enabled = enabled;
            _modeAction.Enabled = enabled;
            _replaceAction.Enabled = enabled;
            _replaceAllAction.Enabled = enabled;
            _delMatchAction.Enabled = enabled;
            _closeSearchAction.Enabled = enabled;
            _searchAction.Enabled = enabled && _canSearchDocument;
        }

        // Активность кнопок панели поиска — по УЖЕ ГОТОВЫМ признакам (никаких обращений к модели):
        //   * `Search`       — документ открыт, показан режим дерева и рабочий поток свободен
        //                      (`_canSearchDocument` посчитан в `CaptureActionState`);
        //   * `Find` / `Replace all` / `Mode` / `Del match` — рабочий поток свободен и есть корень
        //                      поиска (`Replace all` работает и без активного обхода: он сам запускает
        //                      непрерывный проход от тег-корня);
        //   * `Next` / `Replace` — живой обход И курсор не исчерпан: `_searchState != null` и не
        //                      `_searchEnded`. Ядро обнуляет `_searchState` на `runAll` (`searchall`,
        //                      `replaceall`), но ОДИН шаг с `result=end` оставляет обход живым, поэтому
        //                      исчерпанность снимается отдельным флагом (`CaptureSearchEndState`,
        //                      считается в рабочем потоке);
        //   * `Close`        — пока панель видна (закрытие не отменяет рабочий поток и не сбрасывает
        //                      состояние).
        // На устройстве проверяется дампом: у выключенной кнопки `enabled="false"` при сохранённом
        // `text=` (скрывать их нельзя — то же правило, что у девяти кнопок S8).
        private void ApplySearchActionState ()
        {
            if (_findAction == null)
                return;

            bool idle = !_busy;
            bool docReady = idle && _treeMode && _canSearchDocument;
            bool live = docReady && (_searchState != null) && !_searchEnded;

            _searchAction.Enabled = docReady;
            _findAction.Enabled = docReady;
            _replaceAllAction.Enabled = docReady;
            _modeAction.Enabled = docReady;
            _delMatchAction.Enabled = docReady;
            _findNextAction.Enabled = live;
            _replaceAction.Enabled = live;
            _closeSearchAction.Enabled = SearchPanelVisible ();
        }

        // Рабочий поток: «исчерпан ли обход» после операции панели. Проверяется ПОСЛЕ ядра, поэтому
        // видит и состояние счётчиков колбэков (`INbtSearchState.Ended` — ставится `EndCallback`), и
        // итог шага (`NbtSearchResult.Ended`), и `IsTerminated` (через `SearchResultToken`).
        private void CaptureSearchEndState ()
        {
            if (_searchState == null) {
                _searchEnded = false;
                return;
            }

            INbtSearchState counters = _searchState as INbtSearchState;

            bool ended = (counters != null && counters.Ended)
                         || (_searchResult != null && _searchResult.Ended)
                         || (_searchResult != null && NbtSearchLogic.SearchResultToken (_searchResult) == "end");

            _searchEnded = ended;
        }

        // Подписи-состояния панели: режим (`mode: name|value|rule`) и флаг удаления совпавших
        // (`Del match: off|on`). Обе меняются только тапом по соответствующей кнопке, поэтому их
        // пересчёт привязан к обновлению активности, а не к поиску.
        private void UpdateSearchLabels ()
        {
            if (_modeAction != null)
                _modeAction.Text = GetString (ModeLabelRes (CurrentSearchMode ()));

            if (_delMatchAction != null) {
                _delMatchAction.Text = GetString (_deleteMatching
                    ? Resource.String.act_del_match_on
                    : Resource.String.act_del_match_off);
            }
        }

        private bool SearchPanelVisible ()
        {
            return _searchPanel != null && _searchPanel.Visibility == ViewStates.Visible;
        }

        // Скрытие панели поиска (уход в браузер, смена каталога, закрытие документа). Состояние
        // ОБХОДА здесь НЕ сбрасывается — за это отвечает `ResetSearchRuntime` в `OpenDocument`/
        // `ClearDocument`; здесь только видимость и активность кнопок, чтобы над чужим каталогом не
        // осталась панель с рабочими кнопками.
        private void HideSearchPanel ()
        {
            if (_searchPanel == null)
                return;

            _searchPanel.Visibility = ViewStates.Gone;
            ApplySearchActionState ();
        }

        // Узел ДОКУМЕНТА — именно тот, что открыт `OpenDocument` (`result.Node`): `Save()` у него
        // пишет файл/region целиком, сначала обходя изменённых детей (`DataNode.Save`,
        // DataNode.cs:163-171; `NbtFileDataNode.SaveCore` — NbtFileDataNode.cs:134-140).
        private DataNode DocumentNode ()
        {
            if (_document != null && _document.Node != null)
                return _document.Node;

            return _treeRoot;
        }

        // ---- кнопки панели ----

        private void DoEdit ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("edit", node, delegate (DataNode target) { return EditNodeCore (target); });
        }

        private void DoRename ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("rename", node, delegate (DataNode target) { return RenameNodeCore (target); });
        }

        private void DoNew ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("new", node, delegate (DataNode target) { return CreateNodeCore (target); });
        }

        private void DoPaste ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("paste", node, delegate (DataNode target) { return PasteNodeCore (target); });
        }

        private void DoCopy ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("copy", node, delegate (DataNode target) { return CopyNodeCore (target); });
        }

        private void DoCut ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("cut", node, delegate (DataNode target) { return CutNodeCore (target); });
        }

        private void DoDelete ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("delete", node, delegate (DataNode target) { return DeleteNodeCore (target); });
        }

        private void DoSave ()
        {
            DataNode doc = DocumentNode ();
            if (doc == null) {
                _statusNote = "no open document";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("save", doc, delegate (DataNode target) { return SaveDocumentCore (target, null); });
        }

        // Закрыть панель и снять выбор: узел и раскрытость дерева остаются в модели.
        private void DoDone ()
        {
            ClearSelection ();

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

            _statusNote = null;
            SetActionsEnabled (false);
            SetSummary (BuildSummaryText ());
        }

        // ---- ядра операций: ОДНИ И ТЕ ЖЕ методы для интерактивного режима и для `nbte-act` ----

        // NBTE-EDIT <nodePath> tagtype=<TagType> result=… [error=…] [display=…]
        // `display=` при result=ok — узел ПОСЛЕ применения, при cancel/fail — ДО правки
        // (`NbtEditLogic.EditDisplayValue`; формат собирается в чистом коде, его проверяет s8probe).
        private ActionOutcome EditNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string tagType = TagTypeNameOf (node);

            // ЗНАЧЕНИЕ ДО ПРАВКИ: нужно только для отказа/отмены (узла после правки уже нет —
            // старое значение потеряно), для `result=ok` строка берёт состояние после применения.
            string displayBefore = SafeDisplayOf (node);

            if (!node.CanEditNode) {
                NbtProbeLog.Edit (node, tagType, "fail", "node is not editable", displayBefore);
                outcome.Failed = true;
                outcome.Note = "edit refused (not editable): " + node.NodePath;
                return outcome;
            }

            _formHost.ResetOutcome ();

            bool ok;
            try {
                ok = node.EditNode ();
            } catch (Exception e) {
                NbtProbeLog.Edit (node, tagType, "fail", e.GetType ().Name + ": " + e.Message, displayBefore);
                outcome.Failed = true;
                outcome.Note = "EDIT FAILED " + node.NodePath;
                return outcome;
            }

            string result = ok ? "ok" : ClassifyFormFailure ();
            string display = NbtEditLogic.EditDisplayValue (node, result, displayBefore);

            NbtProbeLog.Edit (node, tagType, result, ok ? null : FormFailureReason (), display);

            outcome.Failed = !ok;
            outcome.Note = ok ? ("edited: " + node.NodePath) : ("edit " + result + ": " + node.NodePath);

            return outcome;
        }

        // NBTE-RENAME <nodePath> old=<name> new=<name> result=ok|cancel|fail
        private ActionOutcome RenameNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // явный гейтинг по возможности модели: у детей TAG_List (ordered-контейнер) rename
            // недоступен, и без этой проверки лог дал бы `result=cancel`, хотя диалог не показывался
            if (!node.CanRenameNode) {
                NbtProbeLog.Rename (node, "fail", NodeNameOf (node), "-");
                NbtProbeLog.Failure (node.NodePath, "rename fail: node is not renamable");
                outcome.Failed = true;
                outcome.Note = "rename refused (not renamable): " + node.NodePath;
                return outcome;
            }

            _formHost.ResetOutcome ();

            bool ok;
            try {
                ok = node.RenameNode ();
            } catch (Exception e) {
                // формат NBTE-RENAME фиксирован (old/new/result), поэтому причина исключения уходит
                // отдельной служебной строкой NBTE-FAIL
                NbtProbeLog.Rename (node, "fail", NodeNameOf (node), "-");
                NbtProbeLog.Failure (node.NodePath, "rename: " + e.GetType ().Name + ": " + e.Message);
                outcome.Failed = true;
                outcome.Note = "RENAME FAILED " + node.NodePath;
                return outcome;
            }

            // old/new берём из хоста: у `NbtFileDataNode` rename меняет имя корневого compound, а НЕ
            // имя файла (`NbtFileDataNode.RenameNode`, NbtFileDataNode.cs:156-173), из-за чего
            // `NodeName` узла не меняется вовсе (report.md §6) — по одному только NodeName лог врал бы.
            string oldName = _formHost.LastRenameFrom ?? NodeNameOf (node);
            string newName = ok ? (_formHost.LastRenameTo ?? NodeNameOf (node)) : "-";

            string result = ok ? "ok" : ClassifyFormFailure ();

            // NBTE-RENAME печатается строго по зафиксированному формату (error= там не предусмотрено);
            // причина отказа, если она есть из формы валидации, уходит отдельной NBTE-FAIL
            NbtProbeLog.Rename (node, result, oldName, newName);

            if (!ok) {
                string reason = FormFailureReason ();

                if (!string.IsNullOrEmpty (reason))
                    NbtProbeLog.Failure (node.NodePath, "rename " + result + ": " + reason);
            }

            outcome.Failed = !ok;
            outcome.Note = ok ? ("renamed " + oldName + " -> " + newName) : ("rename " + result + ": " + node.NodePath);

            return outcome;
        }

        // NBTE-CREATE <parentPath> tagtype=<TagType> name=<name> actual=<TagType|-> result=…
        // `tagtype=` — ЗАПРОШЕННЫЙ тип, `actual=` — тип TagNode, реально созданного фабрикой форм
        // (`AndroidFormHost.LastCreatedTagType`): десктопный дефект подменяет TAG_Short_Array на
        // TAG_Byte, и без `actual=` лог утверждал бы в файле то, чего в нём нет (отчёт §6).
        private ActionOutcome CreateNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            List<TagType> allowed = NbtEditScript.CreatableTypes (node);

            if (allowed.Count == 0) {
                NbtProbeLog.Create (node, "-", "-", "-", "fail");
                outcome.Failed = true;
                outcome.Note = "create refused (no creatable tag types): " + node.NodePath;
                return outcome;
            }

            TagType type;
            if (!_formHost.PickTagType (allowed, out type)) {
                string refused = ClassifyFormFailure ();
                NbtProbeLog.Create (node, "-", "-", "-", refused);
                outcome.Failed = true;
                outcome.Note = "create " + refused + ": " + node.NodePath;
                return outcome;
            }

            // OWNER-ПРОВЕРКА ВЫБРАННОГО ТИПА (ТЗ фазы S8 п.4): модель отклоняет тип вне
            // `CanCreateTag` ЭТОГО узла ещё ДО вызова делегата (`TagCompoundDataNode.CreateNode:49-50`,
            // `TagListDataNode.CreateNode:59-60`), поэтому иначе операция провалилась бы молча.
            if (!node.CanCreateTag (type)) {
                NbtProbeLog.Create (node, type.ToString (), "-", "-", "fail");
                outcome.Failed = true;
                outcome.Note = "create refused (type " + type + " not creatable here): " + node.NodePath;
                return outcome;
            }

            int before = node.Nodes.Count;

            _formHost.ResetOutcome ();

            bool ok;
            try {
                ok = node.CreateNode (type);
            } catch (Exception e) {
                NbtProbeLog.Create (node, type.ToString (), "-", "-", "fail");
                NbtProbeLog.Failure (node.NodePath, "create: " + e.GetType ().Name + ": " + e.Message);
                outcome.Failed = true;
                outcome.Note = "CREATE FAILED " + node.NodePath;
                return outcome;
            }

            string name = CreatedTagName (node, before);
            string actual = ok ? (_formHost.LastCreatedTagType ?? "-") : "-";
            string result = ok ? "ok" : ClassifyFormFailure ();
            NbtProbeLog.Create (node, type.ToString (), name, actual, result);

            outcome.Failed = !ok;
            outcome.Note = ok ? ("created " + type + " (" + actual + ") " + name) : ("create " + result + ": " + node.NodePath);

            return outcome;
        }

        // NBTE-DELETE <nodePath> result=ok|fail
        private ActionOutcome DeleteNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (!node.CanDeleteNode) {
                NbtProbeLog.Delete (node, "fail");
                outcome.Failed = true;
                outcome.Note = "delete refused (not deletable): " + node.NodePath;
                return outcome;
            }

            bool ok;
            try {
                ok = node.DeleteNode ();
            } catch (Exception e) {
                // Зафиксированный автотестами легаси-дефект: у cubic-чанка `CanDeleteNode == true`,
                // но `DeleteNode()` бросает NRE, потому что `RegionParent == null` (report.md §6).
                NbtProbeLog.Delete (node, "fail");
                NbtProbeLog.Failure (node.NodePath, "delete: " + e.GetType ().Name + ": " + e.Message);
                outcome.Failed = true;
                outcome.Note = "DELETE FAILED " + node.NodePath;
                return outcome;
            }

            NbtProbeLog.Delete (node, ok ? "ok" : "fail");

            if (ok)
                outcome.DropSelection = true;

            outcome.Failed = !ok;
            outcome.Note = ok ? ("deleted: " + node.NodePath) : ("delete refused: " + node.NodePath);

            return outcome;
        }

        // NBTE-CLIP action=copy node=<nodePath> name=<clipName|-> type=<TagType|-> result=ok|fail|empty
        private ActionOutcome CopyNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            bool ok;
            try {
                ok = node.CanCopyNode && node.CopyNode ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "copy: " + e.GetType ().Name + ": " + e.Message);
                ok = false;
            }

            NbtProbeLog.Clipboard ("copy", node.NodePath, NodeNameOf (node), TagTypeNameOf (node), ok ? "ok" : "fail");

            outcome.Rebuild = false;   // копирование дерево не меняет — NBTE-TREE не печатаем
            outcome.Failed = !ok;
            outcome.Note = ok ? ("copied: " + node.NodePath) : ("copy refused: " + node.NodePath);

            return outcome;
        }

        // NBTE-CLIP action=cut …
        private ActionOutcome CutNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            bool ok;
            try {
                ok = node.CanCutNode && node.CutNode ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "cut: " + e.GetType ().Name + ": " + e.Message);
                ok = false;
            }

            NbtProbeLog.Clipboard ("cut", node.NodePath, NodeNameOf (node), TagTypeNameOf (node), ok ? "ok" : "fail");

            if (ok)
                outcome.DropSelection = true;

            outcome.Failed = !ok;
            outcome.Note = ok ? ("cut: " + node.NodePath) : ("cut refused: " + node.NodePath);

            return outcome;
        }

        // NBTE-CLIP action=paste …  (`result=empty` — если в буфере ничего нет)
        private ActionOutcome PasteNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            bool hasData = false;
            try {
                hasData = NbtClipboardController.ContainsData;
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "clipboard: " + e.GetType ().Name + ": " + e.Message);
            }

            if (!hasData) {
                NbtProbeLog.Clipboard ("paste", node.NodePath, "-", "-", "empty");
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "paste: буфер обмена пуст";
                return outcome;
            }

            NbtClipboardData clip = ReadClipboardSafely ();
            string clipName = (clip != null) ? clip.Name : null;
            string clipType = (clip != null) ? NbtEditLogic.TagTypeName (clip.Node) : "-";

            bool ok;
            try {
                ok = node.CanPasteIntoNode && node.PasteNode ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "paste: " + e.GetType ().Name + ": " + e.Message);
                ok = false;
            }

            NbtProbeLog.Clipboard ("paste", node.NodePath, clipName, clipType, ok ? "ok" : "fail");

            outcome.Failed = !ok;
            outcome.Note = ok ? ("pasted " + clipType + " into " + node.NodePath) : ("paste refused: " + node.NodePath);

            return outcome;
        }

        // NBTE-SAVE <docPath> result=… [error=…] modified=<после Save()> wasmodified=<до Save()>
        // `pathHint` — путь открытия (нужен скриптовому прогону, где `_document` ещё не заполнен).
        private ActionOutcome SaveDocumentCore (DataNode doc, string pathHint)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (doc == null) {
                NbtProbeLog.Saved ("-", "fail", "no open document", false, false);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "SAVE FAILED: нет открытого документа";
                return outcome;
            }

            string docPath = !string.IsNullOrEmpty (pathHint) ? pathHint
                             : (_document != null && !string.IsNullOrEmpty (_document.FilePath)) ? _document.FilePath
                             : doc.NodePath;

            bool wasModified = doc.IsModified;

            try {
                doc.Save ();

                // `modified=` — состояние ПОСЛЕ Save(): `DataNode.Save()` сбрасывает IsDataModified и
                // пересчитывает дочерний флаг (DataNode.cs:163-171), поэтому при успехе там всегда
                // false; о том, было ли что сохранять, сообщает поле `wasmodified=` (снято ДО вызова).
                NbtProbeLog.Saved (docPath, "ok", null, doc.IsModified, wasModified);

                outcome.Note = "saved: " + docPath + (wasModified ? "" : " (ничего не было изменено)");
            } catch (Exception e) {
                NbtProbeLog.Saved (docPath, "fail", e.GetType ().Name + ": " + e.Message, doc.IsModified, wasModified);
                outcome.Failed = true;
                outcome.Note = "SAVE FAILED " + docPath + ": " + e.GetType ().Name + ": " + e.Message;
            }

            return outcome;
        }

        // ============================================================
        //  ФАЗА S9b: поиск, правила, замена и множество замен
        // ============================================================
        //
        // Ядра этого блока — ОДНИ И ТЕ ЖЕ методы для скриптового входа `nbte-act` (уже внутри
        // `Task.Run` открытия документа) и для интерактивного UI фазы S9b-2 (там их обернёт
        // `RunModelAction`). Поэтому:
        //   * работают ТОЛЬКО с моделью и чистым слоем `NbtSearchLogic`, никаких Android-виджетов;
        //   * печать — строго через `NbtProbeLog` (слой `NbtSearchLogic` не печатает намеренно);
        //   * на UI возвращаются только подготовленные строки (`_searchSummary`) и ссылка на узел
        //     (`ActionOutcome.SelectNode` → `ApplyPendingSelection`);
        //   * вызывающий код обязан работать в рабочем потоке (правило фазы S8: модель и состояния
        //     поиска с UI-потока не читаются и не меняются).
        //
        // ---- контекст операции ----
        //
        // `ScriptScope` — снимок, который делает ВЫЗЫВАЮЩИЙ (UI-поток до входа в `Task.Run` либо
        // скриптовый прогон): узел документа, путь открытия, тег-корень и выбранный узел. Поля —
        // только ссылки: чтение `DataNode` в этот момент не выполняется.
        private sealed class ScriptScope
        {
            public DataNode DocRoot;      // узел документа (`result.Node`/`_treeRoot`) — от него ищутся пути
            public string DocPath;        // путь открытия из `nbte-open` (тот же, что в NBTE-OPEN)
            public DataNode TagsRoot;     // тег-корень (`result.TagsRoot`/`_document.TagsRoot`)
            public DataNode Selection;    // выбранный в дереве узел или null
        }

        // Снимок для интерактивных вызовов (S9b-2): поля `_document`/`_treeRoot`/`_selected`.
        private ScriptScope CaptureScope ()
        {
            ScriptScope scope = new ScriptScope ();
            scope.DocRoot = DocumentNode ();
            scope.TagsRoot = (_document != null) ? _document.TagsRoot : null;
            scope.DocPath = (_document != null) ? _document.FilePath : NodePathOf (scope.DocRoot);
            scope.Selection = _selected;

            return scope;
        }

        // Корень обхода: выбранный узел, если он умеет `CanSearchNode`, иначе — тег-корень
        // документа, иначе — узел документа. Это и есть `<docPath>` строк NBTE-RULES/NBTE-SEARCH/
        // NBTE-REPLACEALL (первое поле) — путь КОРНЯ ПОИСКА, а не путь файла (форматный контракт
        // зафиксирован в комментариях `NbtProbeLog.cs`).
        private static DataNode SearchScopeRoot (ScriptScope scope)
        {
            if (scope == null)
                return null;

            if (scope.Selection != null && NbtSearchLogic.IsSearchable (scope.Selection))
                return scope.Selection;

            if (scope.TagsRoot != null && NbtSearchLogic.IsSearchable (scope.TagsRoot))
                return scope.TagsRoot;

            if (scope.DocRoot != null && NbtSearchLogic.IsSearchable (scope.DocRoot))
                return scope.DocRoot;

            if (scope.TagsRoot != null)
                return scope.TagsRoot;

            return scope.DocRoot;
        }

        private static string ScopeProbePath (ScriptScope scope)
        {
            return NbtSearchLogic.SafeNodePath (SearchScopeRoot (scope));
        }

        // Токен `<docPath>` для NBTE-REPLSET: путь узла ДОКУМЕНТА (множество замен привязано к
        // документу, а не к поддереву, и не является ребёнком документа).
        private string ReplSetProbePath (ScriptScope scope)
        {
            DataNode doc = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
            return NbtSearchLogic.SafeNodePath (doc);
        }

        // Сброс состояния ОБХОДА (не правил и не замен!). Трогает только ссылки и строки — модель не
        // читается, поэтому метод безопасен и с UI-потока (`OpenDocument`/`ClearDocument`), и из
        // рабочего потока (`ruleset:`, `searchall`, `replaceall`).
        private void ResetSearchRuntime ()
        {
            _searchState = null;
            _searchResult = null;
            _searchCursor = 0;
            _searchSummary = null;
            _pendingSelection = null;

            // фаза S9b-2: флаг «обход исчерпан» живёт ровно столько, сколько состояние обхода.
            _searchEnded = false;
        }

        // Ленивый корень замен (десктопный узел «Replacement Tags», `FindReplace.cs:47`).
        private DataNode ReplacementRootCore ()
        {
            if (_replacementRoot == null)
                _replacementRoot = NbtSearchLogic.CreateReplacementRoot ();

            return _replacementRoot;
        }

        private static string NormalizeMode (string token)
        {
            if (string.IsNullOrEmpty (token))
                return null;

            string mode = token.Trim ().ToLowerInvariant ();

            if (mode == NbtSearchLogic.ModeName || mode == NbtSearchLogic.ModeValue || mode == NbtSearchLogic.ModeRule)
                return mode;

            return null;
        }

        private static string TokenOr (string value)
        {
            return string.IsNullOrEmpty (value) ? "-" : value;
        }

        // ---- NBTE-RULES ----
        //
        // Успех: набор правил меняется, активный обход аннулируется (правила другие), печатается
        // КАНОНИЧЕСКИЙ текст (`FormatRules`) и счётчики слоя. Отказ: печатается ВХОДНАЯ строка и
        // счётчики `-1`, а СТАРЫЙ набор правил остаётся действующим — иначе одна опечатка в выражении
        // осталась бы «успешным» с пустым поиском (тот же класс вранья, что `display=` в S8).
        private ActionOutcome RulesetCore (ScriptScope scope, string expr)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string exprText = (expr == null) ? "" : expr;

            RootRule parsed;
            string error;
            if (!NbtSearchLogic.TryParseRules (exprText, out parsed, out error)) {
                NbtProbeLog.Rules (ScopeProbePath (scope), exprText, -1, -1, -1, "error", error);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "ruleset: набор НЕ изменён — " + (error ?? NbtSearchLogic.ErrorEmptyExpression);
                return outcome;
            }

            _searchRules = parsed;
            ResetSearchRuntime ();

            NbtProbeLog.Rules (ScopeProbePath (scope), NbtSearchLogic.FormatRules (parsed),
                               NbtSearchLogic.CountLeaves (parsed), NbtSearchLogic.CountGroups (parsed),
                               NbtSearchLogic.MaxDepth (parsed), "ok", null);

            outcome.Rebuild = false;
            outcome.Note = "ruleset: leaf " + NbtSearchLogic.CountLeaves (parsed)
                           + ", групп " + NbtSearchLogic.CountGroups (parsed);
            return outcome;
        }

        // ---- NBTE-SEARCH: запуск обхода (`search:` / `searchall:`) ----
        //
        // `<docPath>` = путь КОРНЯ ПОИСКА (`DataNode.NodePath` через `SafeNodePath`).
        // `search:` делает ОДИН шаг (`SearchStep`), `searchall:` доводит обход до конца (`SearchAll`)
        // и печатает ровно одну строку с `result=end`. Состояние живёт в `_searchState` между
        // `search:` и `findnext`; после `searchall:` оно аннулируется (обход пройден).
        private ActionOutcome SearchCore (ScriptScope scope, string modeToken, string query, bool runAll)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string what = runAll ? "searchall" : "search";

            string mode = NormalizeMode (modeToken);

            // `searchall` БЕЗ режима = «довести ТЕКУЩИЙ обход до конца» (полям `searchall[…]` в ТЗ
            // режим факультативен). Продолжать нечего — отказ как для неизвестного режима.
            if (mode == null && runAll && _searchState != null)
                return RunSearchStepsCore (outcome, scope, _searchState, true);

            if (mode == null) {
                // Режим вне алфавита `SearchRx`, поэтому строка NBTE-SEARCH была бы неразбираемой —
                // отказ печатается в семействе NBTE-FAIL (тот же приём, что `unknown tag type` в S8).
                NbtProbeLog.Failure ("nbte-act " + what, ErrorBadMode + TokenOr (modeToken));
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = what + ": неизвестный режим — " + TokenOr (modeToken);
                return outcome;
            }

            if (mode == NbtSearchLogic.ModeRule && _searchRules == null) {
                NbtProbeLog.Search (ScopeProbePath (scope), mode, "-", 0, "-", "error", ErrorNoRules);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "search: правил нет — сначала ruleset:";
                return outcome;
            }

            DataNode root = SearchScopeRoot (scope);

            // десктопный простой поиск (`MainForm.cs:361-368`): один токен при втором == null;
            // пустая строка, наоборот, матчит всё — это поведение модели, оно сохранено.
            ISearchState state = (mode == NbtSearchLogic.ModeRule)
                ? (ISearchState) NbtSearchLogic.BeginRuleSearch (root, _searchRules, true)
                : (mode == NbtSearchLogic.ModeValue)
                    ? NbtSearchLogic.BeginNameValueSearch (root, null, query ?? "", true)
                    : NbtSearchLogic.BeginNameValueSearch (root, query ?? "", null, true);

            // Гейт проверяется ДО обхода (десктоп: `if (!dataNode.CanSearchNode) return;`).
            string gate = NbtSearchLogic.SearchGate (state);
            if (gate != null) {
                NbtProbeLog.Search (ScopeProbePath (scope), NbtSearchLogic.SearchModeOf (state),
                                    NbtSearchLogic.SearchQueryOf (state), 0, "-", "error", gate);
                _searchState = state;      // состояние осталось «активным», но обход не начинался
                _searchResult = null;
                _searchCursor = 0;
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "search: " + gate + " — " + NodePathOf (root);
                return outcome;
            }

            _searchState = state;
            _searchResult = null;
            _searchCursor = 0;
            _searchModeToken = mode;

            return RunSearchStepsCore (outcome, scope, state, runAll);
        }

        // ---- NBTE-SEARCH: продолжение обхода (`findnext`) ----
        private ActionOutcome FindNextCore (ScriptScope scope)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (_searchState == null) {
                // `mode=` обязан быть из алфавита `SearchRx`, поэтому печатается режим последней
                // попытки/настроенного набора правил — диагноз всё равно даёт поле `error=`.
                string mode = !string.IsNullOrEmpty (_searchModeToken)
                    ? _searchModeToken
                    : (_searchRules != null ? NbtSearchLogic.ModeRule : NbtSearchLogic.ModeName);

                NbtProbeLog.Search (ScopeProbePath (scope), mode, "-", 0, "-", "error", ErrorNoSearch);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "findnext: активного поиска нет — сначала search:";
                return outcome;
            }

            return RunSearchStepsCore (outcome, scope, _searchState, false);
        }

        // Общий шаг/серия обхода + печать ОДНОЙ NBTE-SEARCH. Токен `result=` берётся у слоя
        // (`SearchResultToken`): `ok` — обход продолжается (на этом шаге найдено новое совпадение),
        // `end` — обход завершён, `error` — обход не начинался; `cancel` в скриптовом режиме не
        // появляется (отмены нет).
        //
        // `scope` обязателен: в скриптовом прогоне поля `_document`/`_treeRoot` ЕЩЁ НЕ выставлены
        // (их напишет UI-продолжение после всех операций), поэтому дерево для разбора пути курсора
        // берётся из снимка `scope.DocRoot`, а не из `DocumentNode ()`.
        private ActionOutcome RunSearchStepsCore (ActionOutcome outcome, ScriptScope scope, ISearchState state, bool runAll)
        {
            NbtSearchResult result = new NbtSearchResult ();

            bool ok = runAll
                ? NbtSearchLogic.SearchAll (state, result)
                : NbtSearchLogic.SearchStep (state, out result);

            _searchResult = result;

            int matches = result.Matches;
            string cursor = string.IsNullOrEmpty (result.LastPath) ? "-" : result.LastPath;

            // `cursor` обязан соответствовать НАСТОЯЩЕМУ совпадению: путь берётся из
            // `state.Discovered` (он снят в момент колбэка, пока узел не свёрнут воркером — ловушка
            // с `/*` из report.md §6), при расхождении — уточняем по состоянию.
            INbtSearchState counters = state as INbtSearchState;
            if (counters != null && counters.Discovered.Count > 0) {
                if (matches == 0)
                    matches = counters.Discovered.Count;

                string last = counters.Discovered[counters.Discovered.Count - 1];
                if (cursor == "-" && !string.IsNullOrEmpty (last))
                    cursor = last;
            }

            string token = NbtSearchLogic.SearchResultToken (result);
            NbtProbeLog.Search (NbtSearchLogic.SafeNodePath (state.RootNode), NbtSearchLogic.SearchModeOf (state),
                                NbtSearchLogic.SearchQueryOf (state), matches, cursor, token, result.Error);

            bool fresh = matches > _searchCursor;
            _searchCursor = matches;

            // строка статуса: обязательная форма `search <mode> '<query>': <N> matches, cursor <path>`
            // — её строит ЧИСТЫЙ `NbtEditScript.SearchStatusText` (тот же текст проверяет s9probe
            // дословно, поэтому формат UI и проверка на устройстве не могут разъехаться)
            _searchSummary = NbtEditScript.SearchStatusText (NbtSearchLogic.SearchModeOf (state),
                                                            NbtSearchLogic.SearchQueryOf (state), matches, cursor);

            // Обход меняет раскрытость узлов (SearchWorker раскрывает по пути и сворачивает обратно),
            // поэтому плоский список перечитываем всегда.
            outcome.Rebuild = true;
            outcome.Failed = !ok || !string.IsNullOrEmpty (result.Error);

            if (outcome.Failed)
                outcome.Note = "search: " + (result.Error ?? "обход не начался");
            else
                outcome.Note = "поиск " + NbtSearchLogic.SearchModeOf (state) + ": совпадений " + matches
                               + ", курсор " + cursor;

            // `searchall` доводит обход до конца → продолжения нет; состояние аннулируется
            // (после этого `findnext` корректно даст `error=no_active_search`).
            if (runAll) {
                _searchState = null;
                _searchResult = null;
                _searchCursor = 0;
            } else if (fresh && cursor != "-") {
                // курсор надо ПОКАЗАТЬ в дереве: цепочку родителей раскрываем здесь, в рабочем потоке
                // (это мутация модели), а подсветку и прокрутку — на UI (`ApplyPendingSelection`).
                string findError;
                DataNode docForPath = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
                DataNode found = NbtEditScript.FindByPath (docForPath, cursor, out findError);

                if (found != null) {
                    RevealNodeCore (found);
                    outcome.SelectNode = found;
                }
            }

            return outcome;
        }

        // Раскрытие цепочки родителей узла, чтобы он попал в плоский список (`NbtTreeAdapter.Flatten`
        // показывает ребёнка только при `IsExpanded` родителя). После шага с `TerminateOnDiscover`
        // обход обычно уже оставил родителей раскрытыми, но после серии `Collapse()` воркера
        // (полный обход, изменённые узлы) цепочку приходится восстанавливать.
        private static void RevealNodeCore (DataNode node)
        {
            DataNode parent = (node != null) ? node.Parent : null;

            while (parent != null) {
                if (!parent.IsExpanded) {
                    try {
                        parent.Expand ();
                    } catch (Exception e) {
                        NbtProbeLog.Failure (NbtSearchLogic.SafeNodePath (parent),
                                             "reveal: " + e.GetType ().Name + ": " + e.Message);
                        break;
                    }
                }

                parent = parent.Parent;
            }
        }

        // UI-поток: подсветка курсора поиска + прокрутка списка. Вызывается из продолжения
        // `RunModelAction` и из продолжения `OpenDocument` (уже ПОСЛЕ `RebuildTree`, поэтому
        // позиция берётся по актуальному плоскому списку).
        private void ApplyPendingSelection ()
        {
            DataNode node = _pendingSelection;
            _pendingSelection = null;

            if (node == null || _treeAdapter == null || !_treeMode)
                return;

            _treeAdapter.SetSelected (node);

            int position = TreeRowPositionOf (node);
            if (position >= 0 && _list != null)
                _list.SetSelection (position);
        }

        private int TreeRowPositionOf (DataNode node)
        {
            if (_treeAdapter == null || node == null)
                return -1;

            for (int i = 0; i < _treeAdapter.Count; i++) {
                NbtTreeRow row = _treeAdapter.RowAt (i);
                if (row != null && ReferenceEquals (row.Node, node))
                    return i;
            }

            return -1;
        }

        // ---- NBTE-REPLACE: замена в ОДНОМ компаунде (`replace:<nodePath>`) ----
        //
        // Отказ ЛЮБОГО вида (правил нет / узел не найден / цель не compound) печатается СТРОГО одной
        // строкой NBTE-REPLACE с `result=error`: у новых видов диагноз домена полезнее общей NBTE-FAIL,
        // и правило «одно действие = одна строка» не ломается.
        private ActionOutcome ReplaceCore (ScriptScope scope, string nodePath)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string target = TokenOr (nodePath);

            if (_searchRules == null) {
                NbtProbeLog.Replaced (target, 0, 0, 0, 0, "error", ErrorNoRules);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replace: правил нет — сначала ruleset:";
                return outcome;
            }

            string findError;
            DataNode node = NbtEditScript.FindByPath ((scope != null) ? scope.DocRoot : DocumentNode (), nodePath, out findError);

            if (node == null) {
                NbtProbeLog.Replaced (target, 0, 0, 0, 0, "error", ErrorNodeNotFound + target);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replace: узел не найден — " + target;
                return outcome;
            }

            NbtReplaceOutcome one = NbtSearchLogic.ReplaceOne (_searchRules, node as TagDataNode,
                                                               ReplacementRootCore (), _deleteMatching);

            string path = (one.TargetPath == "-" || string.IsNullOrEmpty (one.TargetPath))
                ? NbtSearchLogic.SafeNodePath (node)
                : one.TargetPath;

            bool ok = string.IsNullOrEmpty (one.Error);
            NbtProbeLog.Replaced (path, one.Matched, one.Deleted, one.Added, one.Rejected,
                                  ok ? "ok" : "error", one.Error);

            outcome.Rebuild = true;
            outcome.Failed = !ok;
            outcome.Note = ok
                ? ("replace: " + path + " matched " + one.Matched + ", deleted " + one.Deleted + ", added " + one.Added)
                : ("replace: " + one.Error);

            if (ok)
                outcome.SelectNode = node;

            return outcome;
        }

        // ---- NBTE-REPLACEALL: непрерывная замена (`replaceall[:<nodePath>]`) ----
        //
        // ПУСТОЙ путь = тег-корень открытого документа. На КАЖДЫЙ замещённый компаунд печатается
        // NBTE-REPLACE из discovery-колбэка, и ровно одна итоговая NBTE-REPLACEALL.
        //
        // ПОЧЕМУ КОЛБЭК ВЁДЕТСЯ ЗДЕСЬ, А НЕ ВНУТРИ `NbtSearchLogic.ReplaceAll`: этот метод слоя
        // подставляет СВОЙ колбэк, который вызывает наш (`previous`) ДО своего `ReplaceOne`, а
        // накопленный `NbtReplaceOutcome` наружу не отдаёт — то есть в момент нашего колбэка счётчики
        // `matched/deleted/added/rejected` текущего компаунда ещё не существует. Печатать их нулями
        // означало бы «лог врёт» (запрет фазы S8), поэтому здесь повторяется ТО ЖЕ тело
        // `ReplaceAll` (BeginRuleSearch + TerminateOnDiscover=false + SearchAll + ReplaceOne на каждом
        // discovery + NbtReplaceOutcome.Add), но печать идёт после реального исхода замены.
        private ActionOutcome ReplaceAllCore (ScriptScope scope, string nodePath)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string probe = string.IsNullOrEmpty (nodePath) ? ScopeProbePath (scope) : nodePath;

            if (_searchRules == null) {
                NbtProbeLog.ReplacedAll (probe, 0, 0, 0, 0, 0, "error", ErrorNoRules);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replaceall: правил нет — сначала ruleset:";
                return outcome;
            }

            DataNode searchRoot;

            if (string.IsNullOrEmpty (nodePath)) {
                searchRoot = (scope != null && scope.TagsRoot != null) ? scope.TagsRoot : DocumentNode ();
            } else {
                string findError;
                searchRoot = NbtEditScript.FindByPath ((scope != null) ? scope.DocRoot : DocumentNode (), nodePath, out findError);

                if (searchRoot == null) {
                    NbtProbeLog.ReplacedAll (probe, 0, 0, 0, 0, 0, "error", ErrorNodeNotFound + nodePath);
                    outcome.Failed = true;
                    outcome.Rebuild = false;
                    outcome.Note = "replaceall: узел не найден — " + nodePath;
                    return outcome;
                }
            }

            NbtRuleSearchState state = NbtSearchLogic.BeginRuleSearch (searchRoot, _searchRules, false);

            string gate = NbtSearchLogic.SearchGate (state);
            if (gate != null) {
                NbtProbeLog.ReplacedAll (NbtSearchLogic.SafeNodePath (searchRoot), 0, 0, 0, 0, 0, "error", gate);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replaceall: " + gate;
                return outcome;
            }

            NbtReplaceOutcome aggregate = new NbtReplaceOutcome ();

            state.DiscoverHandler = delegate (DataNode node) {
                NbtReplaceOutcome one = NbtSearchLogic.ReplaceOne (_searchRules, node as TagDataNode,
                                                                   ReplacementRootCore (), _deleteMatching);

                bool ok = string.IsNullOrEmpty (one.Error);
                NbtProbeLog.Replaced (one.TargetPath, one.Matched, one.Deleted, one.Added, one.Rejected,
                                      ok ? "ok" : "error", one.Error);

                aggregate.Add (one);
            };

            NbtSearchResult swept = new NbtSearchResult ();
            bool ran = NbtSearchLogic.SearchAll (state, swept);

            string finalError = !string.IsNullOrEmpty (aggregate.Error) ? aggregate.Error : swept.Error;
            bool okAll = ran && string.IsNullOrEmpty (finalError);

            NbtProbeLog.ReplacedAll (NbtSearchLogic.SafeNodePath (searchRoot), aggregate.Compounds,
                                     aggregate.Matched, aggregate.Deleted, aggregate.Added, aggregate.Rejected,
                                     okAll ? "ok" : "error", okAll ? null : finalError);

            // обход непрерывного режима исчерпан, а дерево изменено — старое состояние невалидно
            ResetSearchRuntime ();

            outcome.Rebuild = true;
            outcome.Failed = !okAll;
            outcome.Note = "replaceall: compounds " + aggregate.Compounds + ", deleted " + aggregate.Deleted
                           + ", added " + aggregate.Added + ", rejected " + aggregate.Rejected;
            return outcome;
        }

        // ---- NBTE-REPLSET: множество замен и флаг удаления ----
        //
        // Эти операции НЕ трогают дерево документа: меняется отдельный корень замен
        // (`_replacementRoot`) и флаг `_deleteMatching`. `count` = число тегов замен ПОСЛЕ операции,
        // для `delmatch` — новое состояние флага (0|1).
        private ActionOutcome ReplAddCore (ScriptScope scope, string typeToken, string name, string value)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode repl = ReplacementRootCore ();

            TagType type;
            if (!NbtEditScript.TryParseTagType (typeToken, out type)) {
                NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpAdd, name, "-",
                                     NbtSearchLogic.CountReplacementTags (repl), "error",
                                     ErrorBadTagType + TokenOr (typeToken));
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "repladd: неизвестный тип тега — " + TokenOr (typeToken);
                return outcome;
            }

            string error;
            // перегрузка с `sizeText` (строка): явный `(string) null` — размера у вида `repladd` нет,
            // слой сам поставит 0 для `IsSizedType` (массивные замены остаются пустыми: hex-редактор
            // массивов — фаза S10).
            bool ok = NbtSearchLogic.AddReplacementTag (repl, type, name, value, (string) null, out error);

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpAdd, name, type.ToString (),
                                 NbtSearchLogic.CountReplacementTags (repl), ok ? "ok" : "error", error);

            outcome.Rebuild = false;
            outcome.Failed = !ok;
            outcome.Note = ok ? ("repladd: " + name + " (" + type + ")") : ("repladd: " + error);
            return outcome;
        }

        private ActionOutcome ReplDeleteCore (ScriptScope scope, string name)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode repl = ReplacementRootCore ();

            string error;
            bool ok = NbtSearchLogic.DeleteReplacementTag (repl, name, out error);

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpDel, name, "-",
                                 NbtSearchLogic.CountReplacementTags (repl), ok ? "ok" : "error", error);

            outcome.Rebuild = false;
            outcome.Failed = !ok;
            outcome.Note = ok ? ("repldel: " + name) : ("repldel: " + error);
            return outcome;
        }

        private ActionOutcome ReplClearCore (ScriptScope scope)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode repl = ReplacementRootCore ();

            // копия списка ОБЯЗАТЕЛЬНА: `DeleteNode()` вычищает ребёнка из `Nodes` родителя, а
            // `DataNodeCollection` — живой `SnapshotList` (легаси умеет snapshot, но итерация по
            // самой коллекции при мутации не гарантирована).
            List<DataNode> copy = new List<DataNode> (repl.Nodes);
            int removed = 0;

            foreach (DataNode child in copy) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null)
                    continue;

                try {
                    if (tag.DeleteNode ())
                        removed++;
                } catch (Exception e) {
                    NbtProbeLog.Failure (NbtSearchLogic.SafeNodePath (child),
                                         "replclear: " + e.GetType ().Name + ": " + e.Message);
                }
            }

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpClear, "-", "-",
                                 NbtSearchLogic.CountReplacementTags (repl), "ok", null);

            outcome.Rebuild = false;
            outcome.Note = "replclear: снято " + removed;
            return outcome;
        }

        private ActionOutcome DeleteMatchingCore (ScriptScope scope, string flag)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string value = (flag == null) ? "" : flag.Trim ().ToLowerInvariant ();

            if (value != "on" && value != "off") {
                NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpDelMatch, "-", "-",
                                     _deleteMatching ? 1 : 0, "error", ErrorBadFlag);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "delmatch: ожидалось on|off — " + TokenOr (flag);
                return outcome;
            }

            _deleteMatching = (value == "on");

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpDelMatch, "-", "-",
                                 _deleteMatching ? 1 : 0, "ok", null);

            outcome.Rebuild = false;
            outcome.Note = "delmatch: " + (_deleteMatching ? "ON" : "OFF");
            return outcome;
        }

        // Признак «операция относится к домену поиска/замены»: такие виды НЕ ищут узел общим
        // `FindByPath` (их `Path` — режим, тип тега, имя замены или флаг), поэтому ответвляются
        // ДО S8-ветки, но ПОСЛЕ проверки whitelist (тот же порядок: сначала вид — потом всё остальное).
        private static bool IsSearchKind (string kind)
        {
            switch (kind) {
                case "ruleset":
                case "search":
                case "searchall":
                case "findnext":
                case "replace":
                case "replaceall":
                case "repladd":
                case "repldel":
                case "replclear":
                case "delmatch":
                    return true;
            }

            return false;
        }

        // Один вид домена поиска → одна NBTE-строка (плюс NBTE-FAIL для отказов вне алфавитов
        // регэкспов). Возвращает итог для счётчиков скриптового прогона.
        private ActionOutcome RunSearchActionCore (ScriptScope scope, NbtEditScript.EditAction action)
        {
            switch (action.Kind) {
                case "ruleset":
                    return RulesetCore (scope, action.Value);

                case "search":
                    return SearchCore (scope, action.Path, action.Value, false);

                case "searchall":
                    return SearchCore (scope, action.Path, action.Value, true);

                case "findnext":
                    return FindNextCore (scope);

                case "replace":
                    return ReplaceCore (scope, action.Path);

                case "replaceall":
                    return ReplaceAllCore (scope, action.Path);

                case "repladd":
                    return ReplAddCore (scope, action.Path, action.Value, action.Extra);

                case "repldel":
                    return ReplDeleteCore (scope, action.Path);

                case "replclear":
                    return ReplClearCore (scope);

                case "delmatch":
                    return DeleteMatchingCore (scope, action.Path);

                default:
                    // страховка на случай расхождения `IsSearchKind` и `case`-ов
                    NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError (action.Kind));
                    ActionOutcome failed = new ActionOutcome ();
                    failed.Failed = true;
                    failed.Rebuild = false;
                    return failed;
            }
        }

        // ============================================================
        //  ФАЗА S9b-2: интерактивная панель поиска
        // ============================================================
        //
        // Панель — ТОЛЬКО обёртка над готовыми ядрами S9b: `SearchCore` / `FindNextCore` /
        // `ReplaceCore` / `ReplaceAllCore` / `DeleteMatchingCore` вызываются те же самые, что и из
        // скриптового входа `nbte-act`, поэтому печать `NBTE-*` и семантика у тапов идентичны
        // скрипту (форматы и регэкспы не менялись вовсе).
        //
        // Дисциплина потоков (те же правила, что у кнопок S8, report.md §6):
        //   * с UI-потока читаются только ссылки и строки полей activity (`_searchState == null`,
        //     `_searchModeToken`, `_deleteMatching`, `_canSearchDocument`) и текст `EditText`;
        //   * узел/путь курсора, `INbtSearchState.Discovered`, `Nodes.Count` корня замен и любые
        //     `Can*`-свойства модели — только внутри рабочего потока (`RunModelAction` → `Task.Run`);
        //   * `ScriptScope` снимается на UI-потоке ДО входа в рабочий поток (`CaptureScope`) и
        //     передаётся в ядро строками/ссылками;
        //   * переключатель режима не обращается к модели вообще, но защищён проверкой `_busy`,
        //     потому что `ResetSearchRuntime` обнуляет ссылки состояния обхода, которое в этот момент
        //     принадлежит рабочему потоку.
        //
        // Редактор правил и редактор замен (S9b-2b) здесь НЕ сделаны: панель обязана корректно
        // отрабатывать и при `_searchRules == null` — в режиме `rule` ядро само печатает
        // `NBTE-SEARCH … result=error error=no_search_rules_configured`, а кнопка `Replace` даёт
        // `NBTE-REPLACE … result=error error=no_search_rules_configured`. Точки расширения —
        // `ReplacementRootCore`/`ReplAddCore`/`ReplDeleteCore`/`ReplClearCore` и мутации правил
        // (`NbtSearchLogic.AddGroup`/`AddTagRule`/`DeleteRule`/`Edit*`) уже готовы: для них нужен
        // только UI-слой поверх `RunSearchAction (what, scope, core)`.

        // Текущий режим панели = `_searchModeToken`: ТОТ ЖЕ токен, который ядро использует для поля
        // `mode=` в отказе `findnext` (§6: «токен `mode=` в отказе наследуется от последнего
        // поиска»), поэтому переключение режима не вводит нового состояния и не ломает формат.
        // `null` (поиск ещё не запускался) — режим `name`, как в десктопном `Find`.
        private string CurrentSearchMode ()
        {
            string mode = NormalizeMode (_searchModeToken);

            return mode ?? NbtSearchLogic.ModeName;
        }

        private static string NextSearchMode (string mode)
        {
            if (mode == NbtSearchLogic.ModeValue)
                return NbtSearchLogic.ModeRule;

            if (mode == NbtSearchLogic.ModeRule)
                return NbtSearchLogic.ModeName;

            return NbtSearchLogic.ModeValue;
        }

        private static int ModeLabelRes (string mode)
        {
            if (mode == NbtSearchLogic.ModeValue)
                return Resource.String.act_mode_value;

            if (mode == NbtSearchLogic.ModeRule)
                return Resource.String.act_mode_rule;

            return Resource.String.act_mode_name;
        }

        // Открытие панели тапом по `Search`. Никаких обходов не запускается, состояние не меняется.
        private void DoOpenSearch ()
        {
            if (_searchPanel == null)
                return;

            _searchPanel.Visibility = ViewStates.Visible;
            _statusNote = "search panel: open";

            RefreshSearchChrome ();
        }

        // Закрытие панели: `Gone` и ничего не сбрасывать — курсор и число совпадений остаются, и
        // повторное открытие панели даёт `Next` ровно с тем же курсором.
        private void DoCloseSearch ()
        {
            if (_searchPanel == null)
                return;

            _searchPanel.Visibility = ViewStates.Gone;

            ApplySearchActionState ();
            SetSummary (BuildSummaryText ());
        }

        // Тап по `Mode`: name → value → rule → name. Меняется только токен режима, активный обход
        // аннулируется (в другом режиме — ДРУГОЙ обход: другой state и другой курсор). Печать здесь
        // не нужна: операция не модельная, а режим виден и в подписи кнопки, и в строке статуса.
        private void CycleSearchMode ()
        {
            if (_busy) {
                _statusNote = "ignored (busy): mode";
                SetSummary (BuildSummaryText ());
                return;
            }

            _searchModeToken = NextSearchMode (CurrentSearchMode ());
            ResetSearchRuntime ();

            RefreshSearchChrome ();
        }

        // `Find` = ОДИН шаг обхода (`SearchCore(…, runAll:false)` — ровно `search:` из `nbte-act`).
        // Текст запроса читается на UI-потоке и ПЕРЕДАЁТСЯ в ядро строкой: `EditText` в рабочем
        // потоке трогать нельзя.
        private void DoFind ()
        {
            ScriptScope scope = CaptureScope ();
            string mode = CurrentSearchMode ();
            string query = (_searchQuery != null) ? (_searchQuery.Text ?? "") : "";

            RunSearchAction ("search", scope, delegate (ScriptScope s) {
                return SearchCore (s, mode, query, false);
            });
        }

        // `Next` = продолжение ТЕКУЩЕГО обхода (`FindNextCore`). После `result=end` ядро обнуляет
        // `_searchState`, поэтому кнопка к этому моменту уже неактивна; прямое нажатие всё равно
        // даёт корректный отказ `error=no_active_search`.
        private void DoFindNext ()
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("findnext", scope, delegate (ScriptScope s) { return FindNextCore (s); });
        }

        // `Replace all` = непрерывная замена от КОРНЯ ПОИСКА. ПУСТОЙ путь (`null`) ядро трактует как
        // тег-корень открытого документа (`ReplaceAllCore`: `scope.TagsRoot ?? DocumentNode ()`), то
        // есть вызов идентичен скриптовому `replaceall` без аргумента пути.
        private void DoReplaceAll ()
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("replaceall", scope, delegate (ScriptScope s) { return ReplaceAllCore (s, null); });
        }

        // `Del match` — переключатель флага «совпавшие теги удалять перед вставкой замен». Новое
        // значение считается на UI-потоке (это только bool-поле), ядро получает явный токен `on|off`
        // и печатает `NBTE-REPLSET … op=delmatch count=0|1`.
        private void DoDelMatch ()
        {
            ScriptScope scope = CaptureScope ();
            string flag = _deleteMatching ? "off" : "on";

            RunSearchAction ("delmatch", scope, delegate (ScriptScope s) { return DeleteMatchingCore (s, flag); });
        }

        // `Replace` — замена НАД ТЕКУЩИМ КУРСОРОМ поиска (или над компаундом, выбранным долгим
        // тапом: выбор пользователя важнее курсора, как в десктопном `FindReplace.ReplaceCurrent`).
        private void DoReplace ()
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("replace", scope, delegate (ScriptScope s) { return ReplaceCursorCore (s); });
        }

        // Прогон операции панели поверх машинерии кнопок S8 (`BeginBusy` → `Task.Run` →
        // `RunOnUiThread`: пересборка списка, курсор, активность кнопок, статус). Дополнительно —
        // Toast с заметкой ядра при отказе: отказные ветки панели ничего не меняют в дереве, и без
        // заметки отказ был бы незаметен (первая строка статуса всё равно показывает `Note`).
        private void RunSearchAction (string what, ScriptScope scope, Func<ScriptScope, ActionOutcome> core)
        {
            DataNode doc = DocumentNode ();

            RunModelAction (what, doc, delegate (DataNode target) {
                ActionOutcome outcome = core (scope);

                // рабочий поток: здесь же снимается признак «обход исчерпан» — на UI `ApplySearchActionState`
                // читает уже bool, а не состояние обхода.
                CaptureSearchEndState ();

                if (outcome != null && outcome.Failed && !string.IsNullOrEmpty (outcome.Note))
                    ToastNote (outcome.Note);

                return outcome;
            });
        }

        // Уточнение пути курсора живым узлом — в рабочем потоке.
        //
        // `_searchState.Discovered` хранит ПУТИ, снятые в момент discovery-колбэка
        // (`INbtSearchState.Discovered` — `List<string>`, живых узлов в состоянии нет), поэтому путь
        // резолвится от корня документа через `NbtEditScript.FindByPath` (он обязан раскрыть каждый
        // проходимый узел): живой узел даёт актуальный `NodePath` после переименований, а если резолв
        // не удался — остаётся исходный путь, и уже `ReplaceCore` честно напечатает
        // `node not found: <путь>`. Побочный смысл резолва тот же, что у `replace:` в `nbte-act`:
        // цепочка родителей раскрывается, и замена увидит детей цели.
        private string SearchCursorPathCore (ScriptScope scope, string path)
        {
            if (string.IsNullOrEmpty (path) || path == "/*")
                return path;

            DataNode root = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();

            string findError;
            DataNode live = NbtEditScript.FindByPath (root, path, out findError);

            return (live != null) ? NbtSearchLogic.SafeNodePath (live) : path;
        }

        // Замена текущего курсора. Порядок проверок — «причина, а не следствие» (§6 про диагноз):
        //   1) активного обхода нет -> одна NBTE-REPLACE с `error=no active search` (тот же текст
        //      отказа, что у `findnext`), НИКАКОЙ работы с деревом;
        //   2) обход есть, но курсор ещё не установлен (`_searchCursor = 0`, например поиск прошёл
        //      без совпадений) -> тот же отказ `no active search`: менять нечего;
        //   3) выбран долгим тапом compound -> замена над НИМ (выбор пользователя важнее курсора);
        //   4) иначе — путь курсора, уточнённый живым узлом, в `ReplaceCore`; все отказы по пути
        //      (`node not found: …`, `replacement target is not a compound tag`,
        //      `no search rules configured`) печатает ядро своей же NBTE-REPLACE.
        private ActionOutcome ReplaceCursorCore (ScriptScope scope)
        {
            if (_searchState == null)
                return ReplaceFailure (ErrorNoSearch, "replace: " + ErrorNoSearch + " — сначала Find");

            INbtSearchState counters = _searchState as INbtSearchState;
            int index = _searchCursor - 1;

            if (counters == null || index < 0 || index >= counters.Discovered.Count)
                return ReplaceFailure (ErrorNoSearch, "replace: " + ErrorNoSearch + " — курсор ещё не выбран");

            DataNode selection = (scope != null) ? scope.Selection : null;

            if (selection is TagCompoundDataNode)
                return ReplaceCore (scope, NbtSearchLogic.SafeNodePath (selection));

            return ReplaceCore (scope, SearchCursorPathCore (scope, counters.Discovered [index]));
        }

        private static ActionOutcome ReplaceFailure (string probeError, string note)
        {
            NbtProbeLog.Replaced ("-", 0, 0, 0, 0, "error", probeError);

            ActionOutcome outcome = new ActionOutcome ();
            outcome.Failed = true;
            outcome.Rebuild = false;
            outcome.Note = note;

            return outcome;
        }

        // Полный пересчёт панели: подписи-состояния + активность кнопок + статусная строка.
        private void RefreshSearchChrome ()
        {
            UpdateSearchLabels ();
            ApplySearchActionState ();
            SetSummary (BuildSummaryText ());
        }

        // Отказ операции панели поиска показывается и как Toast (UI-поток): рабочий поток только
        // ставит сообщение в очередь через `RunOnUiThread`, модель при этом не читается.
        private void ToastNote (string note)
        {
            if (string.IsNullOrEmpty (note))
                return;

            try {
                RunOnUiThread (delegate {
                    try {
                        if (IsFinishing || IsDestroyed)
                            return;

                        Toast toast = Toast.MakeText (this, note, ToastLength.Short);
                        if (toast != null)
                            toast.Show ();
                    } catch (Exception) {
                        // Toast — украшение статуса, он не имеет права уронить операцию
                    }
                });
            } catch (Exception) {
            }
        }

        // ---- фаза S9b-2: строка состояния панели в сводке ----

        // `search mode: name, del match: off, replacements: 0` — ТРИ значения, которые меняются
        // тапами по панели и без реального поиска (`_searchSummary` появляется только после
        // запуска обхода), поэтому смоук сверяет переключение режима и `Del match` именно по ней.
        private string SearchChromeText ()
        {
            return "search mode: " + CurrentSearchMode ()
                   + ", del match: " + (_deleteMatching ? "on" : "off")
                   + ", replacements: " + ReplacementCountForStatus ().ToString (System.Globalization.CultureInfo.InvariantCulture);
        }

        private int ReplacementCountForStatus ()
        {
            if (!_busy) {
                try {
                    _replacementCountCache = NbtSearchLogic.CountReplacementTags (_replacementRoot);
                } catch (Exception) {
                    // остаётся последнее валидное значение: статус не должен врать исключением
                }
            }

            return _replacementCountCache;
        }

        // ---- мелкая служба операций ----

        private NbtClipboardData ReadClipboardSafely ()
        {
            try {
                return NbtClipboardController.CopyFromClipboard ();
            } catch (Exception e) {
                NbtProbeLog.Failure ("clipboard", "read: " + e.GetType ().Name + ": " + e.Message);
                return null;
            }
        }

        // Модель не различает «отменено» и «отказ» (везде false) — источник разделения: хост форм,
        // который знает, закрыл ли пользователь диалог (cancel) или форма/модель отказали (fail).
        private string ClassifyFormFailure ()
        {
            return (_formHost != null && _formHost.LastOutcome == "cancel") ? "cancel" : "fail";
        }

        private string FormFailureReason ()
        {
            if (_formHost == null)
                return null;

            string error = _formHost.LastFormError;

            return string.IsNullOrEmpty (error) ? _formHost.LastOutcome : error;
        }

        // СПИСОК создаваемых типов и отбор по `DataNode.CanCreateTag` — в чистом
        // `NbtEditScript.CreatableTypes`/`HasCreatableType` (его же проверяет s8probe).

        // Имя созданного тега: у compound/файла — из DTO формы; у детей TAG_List имени нет
        // (`NodeName == null` у ordered-контейнера), поэтому берётся путь-имя (индекс). Если узел был
        // свёрнут, модель НЕ добавляет ребёнка в `Nodes` (`TagCompoundDataNode.AddTag`, report.md §6) —
        // тогда остаётся имя из формы.
        private string CreatedTagName (DataNode parent, int beforeCount)
        {
            try {
                int now = parent.Nodes.Count;

                if (now > beforeCount && beforeCount >= 0) {
                    // `DataNodeCollection` реализует IList<DataNode> с ЯВНЫМ индексатором (report.md §6),
                    // поэтому последний ребёнок берётся через приведение к интерфейсу.
                    IList<DataNode> kids = (IList<DataNode>) parent.Nodes;
                    DataNode added = kids[now - 1];

                    string name = (added != null) ? added.NodeName : null;

                    if (string.IsNullOrEmpty (name) && added != null)
                        name = added.NodePathName;

                    if (!string.IsNullOrEmpty (name))
                        return name;
                }
            } catch (Exception e) {
                NbtProbeLog.Failure (parent.NodePath, "created-name: " + e.GetType ().Name + ": " + e.Message);
            }

            string fromForm = (_formHost != null) ? _formHost.LastCreatedName : null;

            return string.IsNullOrEmpty (fromForm) ? "-" : fromForm;
        }

        private static string TagTypeNameOf (DataNode node)
        {
            TagDataNode tag = node as TagDataNode;

            if (tag != null && tag.Tag != null)
                return tag.Tag.GetTagType ().ToString ();

            return "-";
        }

        private static string NodeNameOf (DataNode node)
        {
            string name = (node != null) ? node.NodeName : null;

            return string.IsNullOrEmpty (name) ? "-" : name;
        }

        // `NodeDisplay` — легаси-свойство, зависящее от типа узла и от его раскрытия; для лога оно
        // опционально, поэтому исключение здесь не должно ронять операцию (report.md §6, пункт 9).
        // Реализация — в чистом `NbtEditLogic.SafeDisplay`, который заодно проверяется s8probe.
        private static string SafeDisplayOf (DataNode node)
        {
            return NbtEditLogic.SafeDisplay (node);
        }

        private static string NodePathOf (DataNode node)
        {
            return (node != null) ? node.NodePath : "*";
        }

        // ============================================================
        //  Отладочный вход `nbte-act` (фазы S8 + S9b)
        // ============================================================
        //
        // Синтаксис и разбор — в ЧИСТОМ `NbtEditScript` (его же проверяют headless-зонды s8probe и
        // s9probe): `NbtEditScript.Parse` / `TryParseTagType` / `FindByPath`. Здесь остаётся только
        // исполнение: те же ядра операций (`EditNodeCore`, `RenameNodeCore`, … и ядра S9b
        // `RulesetCore`/`SearchCore`/`ReplaceCore`/…), что и у кнопок панели/будущего UI, плюс режим
        // авто-ответа `AndroidFormHost.SetAutoReply` вместо показа диалогов.
        // `docPath` — путь, переданный в `OpenDocument`: во время скриптового прогона поля
        // `_document`/`_treeRoot` ещё НЕ заполнены (их выставит UI-продолжение ПОСЛЕ операций),
        // поэтому путь для `NBTE-SAVE` приходит из параметра, корень документа — это `root`,
        // тег-корень — это `tagsRoot` (`result.TagsRoot`), а снимок выбора — `selection` (его читает
        // UI-поток ДО входа в `Task.Run`).
        private string RunScriptedActions (DataNode root, string docPath, DataNode tagsRoot,
                                           DataNode selection, List<NbtEditScript.EditAction> actions)
        {
            ScriptScope scope = new ScriptScope ();
            scope.DocRoot = root;
            scope.DocPath = docPath;
            scope.TagsRoot = tagsRoot;
            scope.Selection = selection;

            int done = 0;
            int failed = 0;

            foreach (NbtEditScript.EditAction action in actions) {
                try {
                    if (RunScriptedAction (scope, action))
                        done++;
                    else
                        failed++;
                } catch (Exception e) {
                    failed++;
                    NbtProbeLog.Failure ("nbte-act " + action.Kind + " " + (action.Path ?? "-"),
                                         e.GetType ().Name + ": " + e.Message);
                }
            }

            if (_formHost != null)
                _formHost.ClearAutoReply ();

            return "nbte-act: выполнено " + done + ", отказов " + failed;
        }

        private bool RunScriptedAction (ScriptScope scope, NbtEditScript.EditAction action)
        {
            DataNode root = (scope != null) ? scope.DocRoot : null;
            string docPath = (scope != null) ? scope.DocPath : null;

            // ВИД ОПЕРАЦИИ ПРОВЕРЯЕТСЯ ПЕРВЫМ — ДО поиска узла. Иначе на опечатке в виде печаталось
            // `NBTE-FAIL nbte-act frobnicate error=node not found: -` (у неизвестной операции путь не
            // разобран), то есть диагноз описывал следствие, а не причину (поймано смоком S8, §6).
            if (!NbtEditScript.IsKnownKind (action.Kind)) {
                NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError (action.Kind));
                return false;
            }

            if (action.Kind == "save") {
                _formHost.ClearAutoReply ();
                ActionOutcome saved = SaveDocumentCore (root, docPath);

                return !saved.Failed;
            }

            // ФАЗА S9b: виды поиска/замены не ищут узел общим `FindByPath` — их `Path` это режим,
            // тип тега замены, имя замены или флаг. Внутри этих ядер поиск узла (для `replace:` и
            // `replaceall:`) выполняется тем же `NbtEditScript.FindByPath`, а диагноз уходит в
            // строку своего домена (NBTE-REPLACE / NBTE-REPLACEALL), а не в NBTE-FAIL.
            if (IsSearchKind (action.Kind)) {
                ActionOutcome search = RunSearchActionCore (scope, action);

                if (search.SelectNode != null)
                    _pendingSelection = search.SelectNode;

                return !search.Failed;
            }

            DataNode node = FindNodeByPath (root, action.Path);

            if (node == null) {
                NbtProbeLog.Failure ("nbte-act " + action.Kind, "node not found: " + (action.Path ?? "-"));
                return false;
            }

            ActionOutcome outcome;

            switch (action.Kind) {
                case "edit":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply { Text = action.Value ?? "" });
                    outcome = EditNodeCore (node);
                    break;

                case "rename":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply { Text = action.Value ?? "" });
                    outcome = RenameNodeCore (node);
                    break;

                case "create": {
                        TagType type;
                        if (!NbtEditScript.TryParseTagType (action.Type, out type)) {
                            NbtProbeLog.Failure ("nbte-act create " + (action.Path ?? "-"),
                                                 "unknown tag type: " + (action.Type ?? "-"));
                            return false;
                        }

                        _formHost.SetAutoReply (new AndroidFormHost.AutoReply {
                            Text = action.Value ?? "",
                            Size = string.IsNullOrEmpty (action.Size) ? "0" : action.Size,
                            Type = type,
                            HasType = true,
                        });

                        outcome = CreateNodeCore (node);
                        break;
                    }

                case "delete":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = DeleteNodeCore (node);
                    break;

                case "copy":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = CopyNodeCore (node);
                    break;

                case "cut":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = CutNodeCore (node);
                    break;

                case "paste":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = PasteNodeCore (node);
                    break;

                default:
                    // Сюда попасть нельзя: `IsKnownKind` выше проверяет ТОТ ЖЕ whitelist, что и
                    // case'ы ниже. Ветка оставлена как страховка на случай расхождения списков.
                    NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError (action.Kind));
                    return false;
            }

            return !outcome.Failed;
        }

        // Поиск узла — в чистом `NbtEditScript.FindByPath` (проверяется s8probe); здесь только
        // фиксация причины отказа в логе.
        private static DataNode FindNodeByPath (DataNode node, string path)
        {
            string error;
            DataNode found = NbtEditScript.FindByPath (node, path, out error);

            if (found == null && !string.IsNullOrEmpty (error))
                NbtProbeLog.Failure (node != null ? node.NodePath : "-", "find: " + error);

            return found;
        }

        private void SetSummary (string text)
        {
            if (_summary != null)
                _summary.Text = text ?? "";
        }

        // Текст вверху экрана: заметка о последнем действии + прогресс поиска + сводка открытого
        // документа + статус.
        private string BuildSummaryText ()
        {
            string status = StatusLine ();
            string head = string.IsNullOrEmpty (_openSummary) ? status : _openSummary + "\n" + status;

            // фаза S9b-2: отдельная строка СОСТОЯНИЯ ПАНЕЛИ ПОИСКА — текущий режим, флаг «удалять
            // совпавшие» и число тегов замен. Она нужна рядом с `_searchSummary`, потому что эти три
            // значения меняются тапами по панели и БЕЗ реального запуска обхода (прогресс поиска
            // появляется только после `Find`), а смоук сверяет переключение режима и `Del match` по
            // `uiautomator dump`. Строка печатается, пока открыт документ либо панель видна.
            if (_treeRoot != null || SearchPanelVisible ())
                head = head + "\n" + SearchChromeText ();

            // фаза S9b: ОТДЕЛЬНАЯ строка прогресса поиска (`search <mode> '<query>': <N> matches,
            // cursor <path>`). В `_statusNote` её держать нельзя: заметка перезаписывается следующим
            // действием (в скриптовом прогоне её вообще затирает итог `nbte-act: выполнено …`), а
            // прогресс поиска обязан оставаться видимым — по нему смоук сверяет поиск по
            // `uiautomator dump`.
            if (!string.IsNullOrEmpty (_searchSummary))
                head = head + "\n" + _searchSummary;

            if (!string.IsNullOrEmpty (_statusNote))
                head = _statusNote + "\n" + head;

            return head;
        }

        // Все форматы logcat-строк (NBTE-OPEN / NBTE-REGION / NBTE-LIST / NBTE-FAIL / NBTE-TREE /
        // NBTE-EXPAND / NBTE-COLLAPSE и новые S8-форматы SELECT/EDIT/RENAME/CREATE/DELETE/CLIP/SAVE)
        // — в NbtProbeLog.cs.
        private string StatusLine ()
        {
            bool granted = HasAllFilesAccess ();
            _lastManaged = granted;

            // Индикатор несохранённых изменений (ТЗ фазы S8 п.4): `*`, пока корневой узел открытого
            // документа `IsModified`. Флаг — чистое свойство модели без IO.
            DataNode doc = DocumentNode ();
            bool modified = false;

            try {
                modified = (doc != null) && doc.IsModified;
            } catch (Exception) {
                modified = false;
            }

            return "all-files access: " + (granted ? "GRANTED" : "MISSING — open 'Storage access' and allow, or `adb shell appops set " + PackageName + " MANAGE_EXTERNAL_STORAGE allow`") +
                   "\nstart directory: " + ResolveStartDirectory () +
                   (modified ? "  * unsaved changes" : "");
        }

        // MANAGE_EXTERNAL_STORAGE (all-files access) доступен только на API 30+; на API 21–29 считается,
        // что легаси-разрешений достаточно (report.md §3).
        private static bool HasAllFilesAccess ()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.R)
                return true;

            try {
                return OsEnvironment.IsExternalStorageManager;
            } catch (Exception) {
                return false;
            }
        }

        // Программно выдать себе all-files access нельзя: открываем системный экран настройки права
        // для этого пакета, при отсутствии экрана — экран приложения.
        private void OpenStorageSettings ()
        {
            string packageUri = "package:" + PackageName;

            try {
                // Константы `Settings.ActionManageAppStorage` в привязке Mono.Android 34 НЕТ (CS0117).
                // Настоящий экран «All files access» для пакета — ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION.
                Intent intent = new Intent (Settings.ActionManageAppAllFilesAccessPermission);
                intent.SetData (AndroidUri.Parse (packageUri));
                StartActivity (intent);
                return;
            } catch (Exception e) {
                NbtProbeLog.Failure (packageUri, "ActionManageAppStorage: " + e.GetType ().Name + ": " + e.Message);
            }

            try {
                Intent fallback = new Intent (Settings.ActionApplicationDetailsSettings);
                fallback.SetData (AndroidUri.Parse (packageUri));
                StartActivity (fallback);
            } catch (Exception e) {
                SetSummary ("CANNOT OPEN SETTINGS: " + e.GetType ().Name + ": " + e.Message + "\n" + StatusLine ());
            }
        }

        private static string StartDirectoryFor (string openPath)
        {
            if (!string.IsNullOrEmpty (openPath)) {
                if (Directory.Exists (openPath))
                    return openPath.TrimEnd ('/', '\\');

                string parent = ParentDirectory (openPath);
                if (parent != null && Directory.Exists (parent))
                    return parent;
            }

            return ResolveStartDirectory ();
        }

        private static string ResolveStartDirectory ()
        {
            if (Directory.Exists (PreferredStartDirectory))
                return PreferredStartDirectory;

            try {
                // Тип свойства в Mono.Android — handle внешнего накопителя; путь снимаем ToString(),
                // чтобы не зависеть от конкретного типа (Java.IO.File / System.IO.FileInfo).
                var ext = OsEnvironment.ExternalStorageDirectory;
                if (ext != null && Directory.Exists (ext.ToString ()))
                    return ext.ToString ();
            } catch (Exception) {
                // нет внешнего накопителя — остаётся резервный путь ниже
            }

            return "/sdcard";
        }

        // Родительский каталог; null — если дальше идти некуда (корень `/`).
        private static string ParentDirectory (string path)
        {
            if (string.IsNullOrEmpty (path))
                return null;

            string trimmed = path.TrimEnd ('/');
            int sep = trimmed.LastIndexOf ('/');
            if (sep <= 0)
                return null;

            return trimmed.Substring (0, sep);
        }

        private float Density {
            get {
                return (Resources != null && Resources.DisplayMetrics != null)
                    ? Resources.DisplayMetrics.Density
                    : 1f;
            }
        }

        private int Dp (float value)
        {
            return (int) (value * Density + 0.5f);
        }
    }
}
