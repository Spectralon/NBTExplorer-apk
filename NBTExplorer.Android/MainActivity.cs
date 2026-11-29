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
    // Главный экран: браузер файлов + строка-сводка открытого NBT-документа.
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

        // Стартовый каталог браузера: фикстуры смоук-теста, иначе — корень внешнего накопителя.
        private const string PreferredStartDirectory = "/sdcard/Download/NBTExplorerTest";

        private TextView _summary;
        private TextView _pathLabel;
        private Button _upButton;
        private Button _permissionButton;
        private ListView _list;

        private FileBrowserAdapter _adapter;
        private string _currentDir;
        private bool _lastManaged;
        private string _openSummary;   // строка-сводка открытого документа (пусто — если документ не открывали)

        protected override void OnCreate (Bundle savedInstanceState)
        {
            base.OnCreate (savedInstanceState);

            BuildUi ();

            string openPath = (Intent != null) ? Intent.GetStringExtra (OpenPathExtra) : null;

            // Каталог для показа списка: либо каталог из extra, либо каталог файла из extra,
            // либо стартовый каталог браузера.
            string dir = StartDirectoryFor (openPath);
            Navigate (dir);

            if (!string.IsNullOrEmpty (openPath))
                OpenDocument (openPath);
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

            if (!string.IsNullOrEmpty (_currentDir) && _lastManaged != before)
                Navigate (_currentDir);
        }

        // Кнопочная/жестовая навигация «назад»: шаг на родительский каталог, а не выход из приложения,
        // пока мы не в корне доступного пути.
        // В привязке Mono.Android 34 метод `Activity.OnBackPressed()` — public virtual (не protected),
        // поэтому override обязан оставаться public (ошибка CS0507 иначе). Предупреждения об устаревании
        // привязка не выдаёт, поэтому точечных NoWarn/pragma не требуется.
        public override void OnBackPressed ()
        {
            string parent = ParentDirectory (_currentDir);
            if (parent != null) {
                _openSummary = null;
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

            LinearLayout nav = new LinearLayout (this);
            nav.Orientation = Orientation.Horizontal;

            _upButton = new Button (this);
            _upButton.Text = "Up";
            _upButton.Click += delegate { GoUp (); };
            nav.AddView (_upButton);

            _permissionButton = new Button (this);
            _permissionButton.Text = "Storage access";
            _permissionButton.Click += delegate { OpenStorageSettings (); };
            nav.AddView (_permissionButton);

            root.AddView (nav);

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
            FileBrowserEntry entry = (_adapter != null) ? _adapter.EntryAt (e.Position) : null;
            if (entry == null)
                return;

            if (entry.IsDirectory) {
                _openSummary = null;
                Navigate (entry.Path);
                SetSummary (BuildSummaryText ());
                return;
            }

            OpenDocument (entry.Path);
        }

        private void GoUp ()
        {
            string parent = ParentDirectory (_currentDir);
            if (parent == null)
                return;

            _openSummary = null;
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
                _pathLabel.Text = "dir: " + dir + "   [" + dirs + " dirs, " + files + " files]";

                _upButton.Enabled = ParentDirectory (dir) != null;

                NbtProbeLog.Listing (dir, dirs, files);
            } catch (Exception e) {
                SetSummary ("LIST FAILED " + dir + " " + e.GetType ().Name + ": " + e.Message);
            }
        }

        // Открытие файла платформо-независимой моделью: реестр типов → резерв NbtFileDataNode.
        private void OpenDocument (string path)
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
        }

        private void SetSummary (string text)
        {
            if (_summary != null)
                _summary.Text = text ?? "";
        }

        // Текст в верхней части экрана: сводка открытого документа (если он открывали) + строка статуса.
        private string BuildSummaryText ()
        {
            string status = StatusLine ();
            return string.IsNullOrEmpty (_openSummary) ? status : _openSummary + "\n" + status;
        }

        // Все три формы logcat-строк (NBTE-OPEN / NBTE-REGION / NBTE-LIST) — в NbtProbeLog.cs.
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
