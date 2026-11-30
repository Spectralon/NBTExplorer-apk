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
using NBTModel.Interop;
using Substrate.Nbt;
using OsEnvironment = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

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
                        note = RunScriptedActions (result.Node, path, actions);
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
        }

        // Возврат в режим браузера: список текущего каталога перечисляется заново (одна NBTE-LIST),
        // состояние раскрытия дерева при этом НЕ теряется — модель держит его в DataNode.
        private void ShowBrowser ()
        {
            _treeMode = false;
            _treeButton.Enabled = (_treeRoot != null);

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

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

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;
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

                ActionState state = CaptureActionState (outcome.DropSelection ? null : selection, doc);
                ActionOutcome captured = outcome;

                RunOnUiThread (delegate {
                    EndBusy ();

                    if (captured.DropSelection)
                        ClearSelection ();

                    if (captured.Rebuild && _treeMode)
                        RebuildTree ();

                    if (captured.RestorePosition >= 0 && _list != null)
                        _list.SetSelection (captured.RestorePosition);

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

            Task.Run (delegate {
                ActionState state = CaptureActionState (selection, doc);

                RunOnUiThread (delegate {
                    EndBusy ();
                    ApplyActionState (state);
                    SetSummary (BuildSummaryText ());
                });
            });
        }

        private static ActionState CaptureActionState (DataNode node, DataNode doc)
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
        //  Отладочный вход `nbte-act` (фаза S8)
        // ============================================================
        //
        // Синтаксис и разбор — в ЧИСТОМ `NbtEditScript` (его же проверяет headless-зонд s8probe):
        // `NbtEditScript.Parse` / `TryParseTagType` / `FindByPath`. Здесь остаётся только исполнение:
        // те же ядра операций (`EditNodeCore`, `RenameNodeCore`, …), что и у кнопок панели, плюс
        // режим авто-ответа `AndroidFormHost.SetAutoReply` вместо показа диалогов.
        // `docPath` — путь, переданный в `OpenDocument`: во время скриптового прогона поля
        // `_document`/`_treeRoot` ещё НЕ заполнены (их выставит UI-продолжение ПОСЛЕ операций),
        // поэтому путь для `NBTE-SAVE` приходит из параметра, а корень документа — это `root`.
        private string RunScriptedActions (DataNode root, string docPath, List<NbtEditScript.EditAction> actions)
        {
            int done = 0;
            int failed = 0;

            foreach (NbtEditScript.EditAction action in actions) {
                try {
                    if (RunScriptedAction (root, docPath, action))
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

        private bool RunScriptedAction (DataNode root, string docPath, NbtEditScript.EditAction action)
        {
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

        // Текст вверху экрана: заметка о последнем действии + сводка открытого документа + статус.
        private string BuildSummaryText ()
        {
            string status = StatusLine ();
            string head = string.IsNullOrEmpty (_openSummary) ? status : _openSummary + "\n" + status;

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
