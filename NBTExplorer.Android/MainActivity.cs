using System;
using System.Collections.Generic;
using System.IO;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Widget;
using NBTExplorer.Model;
using OsEnvironment = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

namespace NBTExplorer.Android
{
    // Главный экран: два режима в одном `ListView` — браузер файлов и дерево тегов открытого документа.
    //
    // Режимы переключаются одним и тем же списком (фаза S7):
    //   * браузер — `FileBrowserAdapter` (строки каталога, навигация тапом, формат `NBTE-LIST` из S6);
    //   * дерево  — `NbtTreeAdapter` (плоский список видимых узлов `result.Node`, тап = Expand/Collapse).
    // В дерево переходим после УСПЕШНОГО открытия файла (`NbtDocumentOpener.Open`, узел ≠ DirectoryDataNode);
    // обратно — кнопка `Files` (сохраняет состояние раскрытия дерева), кнопка `Tree` (возврат к тому же
    // дереву без повторного открытия файла), либо аппаратная «назад». Браузер и его логика НЕ удалены:
    // навигация по каталогам работает ровно как в S6 (те же `NBTE-LIST` строки).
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

        private FileBrowserAdapter _adapter;
        private NbtTreeAdapter _treeAdapter;

        private string _currentDir;
        private bool _lastManaged;
        private string _openSummary;   // строка-сводка открытого документа (пусто — если документ не открывали)

        // Состояние режима дерева: документ + его корневой узел + флаг «список показывает дерево».
        // `_treeRoot != null` — дерево МОЖНО показать (состояние раскрытия сохраняется в самой модели,
        // поэтому возврат из браузера в дерево не перечитывает файл); `_treeMode` — что сейчас в списке.
        // Сериализация состояния между запусками по-прежнему не делается (report.md §3, отложено).
        private DocumentOpenResult _document;
        private DataNode _treeRoot;
        private bool _treeMode;

        protected override void OnCreate (Bundle savedInstanceState)
        {
            base.OnCreate (savedInstanceState);

            BuildUi ();

            string openPath = (Intent != null) ? Intent.GetStringExtra (OpenPathExtra) : null;
            string treePath = (Intent != null) ? Intent.GetStringExtra (TreePathExtra) : null;

            // Каталог для показа списка: либо каталог из extra, либо каталог файла из extra,
            // либо стартовый каталог браузера. `nbte-tree` приоритетнее, если заданы оба extra.
            string hint = !string.IsNullOrEmpty (treePath) ? treePath : openPath;
            string dir = StartDirectoryFor (hint);
            Navigate (dir);

            if (!string.IsNullOrEmpty (treePath))
                OpenDocument (treePath, AutoExpandDepth);
            else if (!string.IsNullOrEmpty (openPath))
                OpenDocument (openPath, 0);
            else
                SetSummary (BuildSummaryText ());
        }

        protected override void OnResume ()
        {
            base.OnResume ();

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

            _list = new ListView (this);
            _list.ItemClick += OnItemClick;

            // Вес строки списка в вертикальном LinearLayout: конструктор LayoutParams(int, int, …)
            // в привязке Mono.Android принимает int-вес, поэтому вес задаётся свойством Weight (float).
            LinearLayout.LayoutParams listParams = new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent, 0);
            listParams.Weight = 1f;
            root.AddView (_list, listParams);

            SetContentView (root);
        }

        private void OnItemClick (object sender, AdapterView.ItemClickEventArgs e)
        {
            // Режим дерева: тап по строке = toggle Expand()/Collapse() (редактирование тегов — S8).
            if (_treeMode) {
                ToggleTreeNode (e.Position);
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

            OpenDocument (entry.Path, 0);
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

                NbtProbeLog.Listing (dir, dirs, files);
            } catch (Exception e) {
                SetSummary ("LIST FAILED " + dir + " " + e.GetType ().Name + ": " + e.Message);
            }
        }

        // Открытие файла платформо-независимой моделью: реестр типов → резерв NbtFileDataNode.
        // `autoExpandDepth > 0` — автоматическое раскрытие дерева ДО первой пересборки списка
        // (чтобы на первичное раскрытие была РОВНО ОДНА строка NBTE-TREE, а не несколько).
        private void OpenDocument (string path, int autoExpandDepth)
        {
            DocumentOpenResult result = NbtDocumentOpener.Open (path);

            if (result.IsSuccess) {
                NbtProbeLog.Opened (path, result.Node, result.ChildCount);

                if (result.IsRegion)
                    NbtProbeLog.Region (path, result.Node, result.ChunkCount);
            }

            // Сводка открытого документа живёт, пока пользователь не уйдёт в другой каталог:
            // onResume не должен её затирать (иначе строка-сводка исчезает сразу после открытия).
            _openSummary = result.Summary ();
            SetSummary (BuildSummaryText ());

            // Каталог (`DirectoryDataNode`) остаётся в режиме браузера: дерево каталогов — не теги.
            // Неудачное открытие — тоже браузер (список не меняется, NBTE-FAIL уже напечатан модельным
            // открывателем).
            if (!result.IsSuccess || result.Node is DirectoryDataNode) {
                _document = null;
                _treeRoot = null;
                _treeButton.Enabled = false;
                return;
            }

            _document = result;

            // Корень дерева = узел ДОКУМЕНТА (`result.Node`, например NbtFileDataNode), а не
            // `result.TagsRoot`: десктоп показывает в дереве именно файл-узел, а `TagsRoot`
            // (compound `Data`) нужен только для счётчика `rootChildren` в NBTE-OPEN (report.md §3).
            _treeRoot = result.Node;

            if (autoExpandDepth > 0)
                AutoExpandToDepth (_treeRoot, 0, autoExpandDepth);

            ShowDocumentTree ();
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

            if (!string.IsNullOrEmpty (_currentDir))
                Navigate (_currentDir);

            SetSummary (BuildSummaryText ());
        }

        // Пересборка плоского списка видимых узлов. РОВНО одна строка NBTE-TREE на пересборку
        // (ТЗ фазы S7): вызывается из ShowDocumentTree/AutoExpand-пути и из тапа по строке дерева.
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

        // Тап по строке дерева: раскрыть/свернуть узел и пересобрать список.
        // Редактирование, создание, удаление тегов, long-press, контекстные меню и hex — НЕ здесь (S8+).
        private void ToggleTreeNode (int position)
        {
            NbtTreeRow row = (_treeAdapter != null) ? _treeAdapter.RowAt (position) : null;
            if (row == null || row.Node == null)
                return;

            DataNode node = row.Node;

            // Тап по листу (детей нет и не предвидится) игнорируется: пересборка ничего бы не изменила,
            // а лишняя NBTE-TREE в логе сломала бы правило «одна строка на пересборку».
            if (!node.IsExpanded && !node.HasUnexpandedChildren)
                return;

            if (node.IsExpanded) {
                // Легаси-модель: `Collapse()` молча отказывает, если узел изменён (`IsModified`) —
                // признак проверяется по факту, а не по намерению (редактирования в S7 нет, но путь есть).
                node.Collapse ();

                if (!node.IsExpanded)
                    NbtProbeLog.Collapsed (node);
            } else {
                try {
                    node.Expand ();
                } catch (Exception e) {
                    // Ленивое чтение может упасть на битом поддереве (например chunk в region-файле).
                    NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                }

                if (node.IsExpanded)
                    NbtProbeLog.Expanded (node, node.Nodes.Count);
            }

            RebuildTree ();

            // Тронутая строка остаётся на экране: после пересборки проматываем список к той же позиции.
            _list.SetSelection (position);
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
        }

        private void SetSummary (string text)
        {
            if (_summary != null)
                _summary.Text = text ?? "";
        }

        // Текст в верхней части экрана: сводка открытого документа (если его открывали) + строка статуса.
        private string BuildSummaryText ()
        {
            string status = StatusLine ();
            return string.IsNullOrEmpty (_openSummary) ? status : _openSummary + "\n" + status;
        }

        // Все форматы logcat-строк (NBTE-OPEN / NBTE-REGION / NBTE-LIST / NBTE-FAIL и новые
        // NBTE-TREE / NBTE-EXPAND / NBTE-COLLAPSE) — в NbtProbeLog.cs.
        private string StatusLine ()
        {
            bool granted = HasAllFilesAccess ();
            _lastManaged = granted;

            return "all-files access: " + (granted ? "GRANTED" : "MISSING — open 'Storage access' and allow, or `adb shell appops set " + PackageName + " MANAGE_EXTERNAL_STORAGE allow`") +
                   "\nstart directory: " + ResolveStartDirectory ();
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
