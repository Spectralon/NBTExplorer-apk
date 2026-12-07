using System;
using System.Collections.Generic;
using System.IO;
using Android.Content;
using Android.Runtime;
using Android.Util;
using Android.Views;
using Android.Widget;
using NBTExplorer.Model;
using NBTExplorer.Utility;

namespace NBTExplorer.Android
{
    // Одна строка браузера файлов: каталог или файл (распознанный NBT-файл либо прочий файл).
    public sealed class FileBrowserEntry
    {
        public string Path;
        public string Name;
        public bool IsDirectory;
        public bool IsNbtFile;
        public long Size;
    }

    // Перечисление каталога для браузера.
    // Список строится System.IO-перечислением, а НЕ через DirectoryDataNode.ExpandCore: модельный
    // обход добавляет только файлы, распознанные FileTypeRegistry, тогда как браузер обязан
    // показывать и прочие файлы (иконка `tree_15_question_white`). Распознавание NBT-типов при этом
    // общее с моделью — через те же `FileTypeRegistry.RegisteredTypes` (`NbtDocumentOpener.IsNbtFile`).
    public static class FileBrowser
    {
        public static List<FileBrowserEntry> List (string path)
        {
            List<FileBrowserEntry> entries = new List<FileBrowserEntry> ();
            if (string.IsNullOrEmpty (path) || !Directory.Exists (path))
                return entries;

            using (NaturalComparer comparer = new NaturalComparer ()) {
                List<string> dirs = new List<string> (Directory.GetDirectories (path));
                List<string> files = new List<string> (Directory.GetFiles (path));

                dirs.Sort (comparer);
                files.Sort (comparer);

                foreach (string dir in dirs) {
                    string name = IOName (dir);
                    if (string.IsNullOrEmpty (name))
                        continue;

                    entries.Add (new FileBrowserEntry () {
                        Path = dir,
                        Name = name,
                        IsDirectory = true,
                        IsNbtFile = false,
                        Size = -1,
                    });
                }

                foreach (string file in files) {
                    string name = IOName (file);
                    if (string.IsNullOrEmpty (name))
                        continue;

                    long size = -1;
                    try {
                        size = new FileInfo (file).Length;
                    } catch (Exception) {
                        // размер не критичен для строки списка
                    }

                    entries.Add (new FileBrowserEntry () {
                        Path = file,
                        Name = name,
                        IsDirectory = false,
                        IsNbtFile = NbtDocumentOpener.IsNbtFile (file),
                        Size = size,
                    });
                }
            }

            return entries;
        }

        // ФАЗА S20: подсказки поля ввода имени браузера — канон пользовательского запроса S20
        // («ввожу 'leve...' — выпадает подсказка с level.dat; имени нет в папке — ничего не
        // высвечивается»). ЧИСТЫЙ предикат (Android-зависимостей нет): имена записей ТЕКУЩЕГО
        // каталога браузера (каталоги и файлы alike), ПРЕФИКСНЫЙ фильтр, РЕГИСТРОНЕЗАВИСИМЫЙ
        // (OrdinalIgnoreCase — детерминированно, без культуры); ПУСТОЙ префикс (в том числе
        // null) → подсказок НЕТ (пустой список — пустой dropdown); нет совпадений → пустой
        // список. Порядок результата = порядок entries (каталоги первыми — канон `List`).
        public static List<string> FilterSuggestions (IList<FileBrowserEntry> entries, string prefix)
        {
            List<string> names = new List<string> ();

            if (entries == null || string.IsNullOrEmpty (prefix))
                return names;

            foreach (FileBrowserEntry entry in entries) {
                if (entry == null || string.IsNullOrEmpty (entry.Name))
                    continue;

                if (entry.Name.StartsWith (prefix, StringComparison.OrdinalIgnoreCase))
                    names.Add (entry.Name);
            }

            return names;
        }

        // Имя из пути без зависимости от типа `System.IO.Path` в наших using'ах.
        private static string IOName (string path)
        {
            string trimmed = path.TrimEnd ('/', '\\');
            int sep = Math.Max (trimmed.LastIndexOf ('/'), trimmed.LastIndexOf ('\\'));
            return (sep >= 0) ? trimmed.Substring (sep + 1) : trimmed;
        }
    }

    // Адаптер строк браузера: собственный BaseAdapter + программная строка (LinearLayout: ImageView + TextView),
    // потому что фреймворковый `android.R.layout.simple_list_item_1` — только текст, а AndroidX-разметки
    // с ImageView у нас нет (NuGet недоступен, report.md §3).
    // Иконки — уже подготовленные drawable-ресурсы (карта слотов imageList1 десктопа, report.md §3):
    //   каталог        → tree_10_folder
    //   распознанный NBT-файл → tree_12_wooden_box (слот NbtFile)
    //   прочие файлы   → tree_15_question_white
    public sealed class FileBrowserAdapter : BaseAdapter
    {
        private readonly Context _context;
        private readonly List<FileBrowserEntry> _entries;
        private readonly int _iconSize;
        private readonly int _iconGap;
        private readonly int _rowPadding;

        public FileBrowserAdapter (Context context, List<FileBrowserEntry> entries, float density)
        {
            _context = context;
            _entries = (entries != null) ? entries : new List<FileBrowserEntry> ();
            _iconSize = Scale (16, density);
            _iconGap = Scale (12, density);
            _rowPadding = Scale (10, density);
        }

        public FileBrowserEntry EntryAt (int position)
        {
            if (position < 0 || position >= _entries.Count)
                return null;

            return _entries[position];
        }

        public override int Count {
            get { return _entries.Count; }
        }

        public override long GetItemId (int position)
        {
            return position;
        }

        // Позиция хранится в C#-списке _entries, поэтому Java-объект для GetItem не нужен.
        public override Java.Lang.Object GetItem (int position)
        {
            return null;
        }

        public override View GetView (int position, View convertView, ViewGroup parent)
        {
            FileBrowserEntry entry = EntryAt (position);
            LinearLayout row = convertView as LinearLayout;
            ImageView icon = null;
            TextView text = null;

            if (row != null && row.ChildCount == 2) {
                icon = row.GetChildAt (0) as ImageView;
                text = row.GetChildAt (1) as TextView;
            }

            if (row == null || icon == null || text == null) {
                row = new LinearLayout (_context);
                row.Orientation = Orientation.Horizontal;
                row.SetGravity (GravityFlags.CenterVertical);
                row.SetPadding (_rowPadding, _rowPadding / 2, _rowPadding, _rowPadding / 2);

                icon = new ImageView (_context);
                LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams (_iconSize, _iconSize);
                iconParams.RightMargin = _iconGap;
                icon.LayoutParameters = iconParams;
                icon.SetScaleType (ImageView.ScaleType.CenterInside);

                text = new TextView (_context);
                text.SetTextSize (ComplexUnitType.Sp, 15f);
                text.SetSingleLine (true);
                text.LayoutParameters = new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f);

                row.AddView (icon);
                row.AddView (text);
            }

            icon.SetImageResource (IconFor (entry));
            text.Text = LabelFor (entry);

            return row;
        }

        private static int IconFor (FileBrowserEntry entry)
        {
            if (entry == null)
                return Resource.Drawable.tree_15_question_white;

            if (entry.IsDirectory)
                return Resource.Drawable.tree_10_folder;

            return entry.IsNbtFile ? Resource.Drawable.tree_12_wooden_box : Resource.Drawable.tree_15_question_white;
        }

        private static string LabelFor (FileBrowserEntry entry)
        {
            if (entry == null)
                return "";

            if (entry.IsDirectory)
                return entry.Name + "/";

            return entry.Name + "  (" + entry.Size + " B)";
        }

        private static int Scale (float value, float density)
        {
            if (density <= 0f)
                density = 1f;

            return (int) (value * density + 0.5f);
        }
    }
}
