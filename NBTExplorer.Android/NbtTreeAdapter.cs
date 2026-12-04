using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Views;
using Android.Widget;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // Одна строка ПЛОСКОГО списка видимых узлов дерева (фаза S7).
    //
    // Дерево тегов на Android рендерится не вложенными виджетами, а одной плоской прокручиваемой
    // колонкой строк (ListView + BaseAdapter): AndroidX/`RecyclerView` недоступен (NuGet внутри задач
    // недосягаем — report.md §3), а фреймворковый `ExpandableListView` требует `BaseExpandableListAdapter`
    // с отдельной моделью «группа/ребёнок», что конфликтует с ленивой моделью DataNode (дети появляются
    // только после Expand()). Поэтому в списке живут только реально видимые узлы: узел виден, если все
    // его предки раскрыты (`IsExpanded`), глубина хранится в строке и рисуется отступом.
    public sealed class NbtTreeRow
    {
        public DataNode Node;
        public int Depth;

        public NbtTreeRow (DataNode node, int depth)
        {
            Node = node;
            Depth = depth;
        }
    }

    // Адаптер плоского списка видимых узлов открытого документа.
    //
    // Пересборка списка = обход дерева сверху вниз (`Flatten`): узел добавляется всегда, его дети —
    // только если узел раскрыт (`DataNode.IsExpanded`). Это обязательное следствие ленивого чтения
    // модели: `DataNodeCollection` пуст до `Expand()`, а `NodeDisplay` у контейнеров показывает число
    // детей только после раскрытия (report.md §6 — «NbtFileDataNode.NodeDisplay до Expand() = только
    // имя файла»).
    public sealed class NbtTreeAdapter : BaseAdapter
    {
        // Отступ одного уровня вложения, в dp. Число выбрано по плотности десктопного дерева
        // (иконка 16×16 + небольшой сдвиг), масштабируется плотностью экрана в GetView.
        public const int DepthIndentDp = 16;

        // Цвет фона выбранной строки (фаза S8). Светло-синий выбран вручную: тема приложения —
        // `@android:style/Theme.DeviceDefault.Light` (манифест), поэтому стандартный тёмный
        // activated-фон был бы нечитаем, а selector из AndroidX недоступен (report.md §3).
        private const string SelectedRowColor = "#D6E7F7";

        // Фон СТРОК МНОЖЕСТВЕННОГО выбора (фаза S11b), кроме первичной строки. Оттенок — тот же
        // светло-синий, что и `SelectedRowColor`, но заметно светлее: первичный узел обязан
        // различаться в любом дампе, а просто «две одинаковые подсветки» не показали бы, какая
        // кнопка (`Edit`/`Rename`/`Copy`/`Cut`/`Paste`) работает над ОДиночным тегом.
        private const string MultiSelectedRowColor = "#EAF2FB";

        // Маркеры раскрытости в тексте строки. Решение зафиксировано (ТЗ фазы S7 требует выбора):
        //   «+» — узел свернут, но детей имеет (тап = Expand);
        //   «-» — узел раскрыт и имеет детей (тап = Collapse);
        //   пусто — узел-лист (детей нет и не будет).
        // Маркер стоит ДО текста, а не после: `NodeDisplay` у контейнеров заканчивается числом
        // («Data: 36 entries»), поэтому хвостовой маркер «отъезжал» бы на разное число позиций,
        // а маркер в начале строки даёт ровный столбец переключения при прокрутке.
        private const string CollapsedMarker = "+ ";
        private const string ExpandedMarker = "- ";

        private readonly Context _context;
        private readonly List<NbtTreeRow> _rows;
        private readonly int _iconSize;
        private readonly int _iconGap;
        private readonly int _rowPadding;
        private readonly int _depthIndent;

        // Подсветка ВЫБРАННОЙ строки (фаза S8): выбор узла делается долгим тапом, а действия —
        // кнопками над списком, поэтому выбранная строка должна быть видна и при прокрутке.
        // Сравнение по ссылке: узлы дерева уникальны внутри документа (`DataNode` — единственный
        // экземпляр на тег), а `NbtTreeRow` при каждой пересборке создаётся новый.
        private DataNode _selected;

        // Множественный выбор (фаза S11b): ПОДТВЕРЖДЁННЫЕ пути узлов, а не ссылки. Ключ — канонический
        // `DataNode.NodePath` (та же форма, что хранит `NbtBatchLogic.NbtSelection` и что печатает
        // строка выбора), потому что строки `NbtTreeRow` пересоздаются при каждой пересборке списка,
        // а сравнение ссылок на `DataNode` потеряло бы выбор после мутаций модели. Путь переживает и
        // пересборку дерева, и `Expand`/`Collapse` (report.md §6: узел — единственный экземпляр на тег,
        // но ряд — нет).
        private readonly List<string> _selectedPaths = new List<string> ();

        public NbtTreeAdapter (Context context, float density)
        {
            _context = context;
            _rows = new List<NbtTreeRow> ();
            _iconSize = Scale (16, density);
            _iconGap = Scale (8, density);
            _rowPadding = Scale (6, density);
            _depthIndent = Scale (DepthIndentDp, density);
        }

        // ----- плоский список (обход) -----

        // Обход дерева: узел + (если раскрыт) его дети рекурсивно.
        public static List<NbtTreeRow> Flatten (DataNode root)
        {
            List<NbtTreeRow> rows = new List<NbtTreeRow> ();
            if (root != null)
                AppendSubtree (rows, root, 0);

            return rows;
        }

        private static void AppendSubtree (List<NbtTreeRow> rows, DataNode node, int depth)
        {
            rows.Add (new NbtTreeRow (node, depth));

            // Дети существуют только после Expand(); IsExpanded — единственный источник истины модели.
            if (!node.IsExpanded)
                return;

            foreach (DataNode child in node.Nodes) {
                if (child != null)
                    AppendSubtree (rows, child, depth + 1);
            }
        }

        // Число раскрытых узлов в плоском списке (для `NBTE-TREE … expanded=<M>`).
        // Счёт идёт по видимым строкам: узел вне списка раскрыт быть не может — Collapse() в модели
        // вызывает Release(), который рекурсивно снимает IsExpanded со всего поддерева.
        public static int CountExpanded (List<NbtTreeRow> rows)
        {
            int n = 0;
            if (rows != null) {
                foreach (NbtTreeRow row in rows)
                    if (row != null && row.Node != null && row.Node.IsExpanded)
                        n++;
            }

            return n;
        }

        // Максимальная глубина в плоском списке (для `NBTE-TREE … maxDepth=<D>`); -1 для пустого списка.
        public static int MaxDepth (List<NbtTreeRow> rows)
        {
            int max = -1;
            if (rows != null) {
                foreach (NbtTreeRow row in rows)
                    if (row != null && row.Depth > max)
                        max = row.Depth;
            }

            return max;
        }

        // ----- BaseAdapter -----

        public void SetRows (List<NbtTreeRow> rows)
        {
            _rows.Clear ();
            if (rows != null)
                _rows.AddRange (rows);

            NotifyDataSetChanged ();
        }

        public NbtTreeRow RowAt (int position)
        {
            if (position < 0 || position >= _rows.Count)
                return null;

            return _rows[position];
        }

        // Выбор узла (долгий тап, фаза S8). `null` — выбора нет. Пересборка плоского списка
        // (`SetRows`) выбор НЕ сбрасывает: узел остаётся тем же объектом модели.
        public void SetSelected (DataNode node)
        {
            _selected = node;
            NotifyDataSetChanged ();
        }

        public DataNode Selected {
            get { return _selected; }
        }

        // Пути множественного выбора (фаза S11b). `null` и пустой перечень означают сброс.
        // Вызов обязательно на UI-потоке: `NotifyDataSetChanged` трогает `ListView`.
        public void SetSelectedPaths (IEnumerable<string> paths)
        {
            _selectedPaths.Clear ();

            if (paths != null) {
                foreach (string path in paths) {
                    if (!string.IsNullOrEmpty (path) && _selectedPaths.IndexOf (path) < 0)
                        _selectedPaths.Add (path);
                }
            }

            NotifyDataSetChanged ();
        }

        public int SelectedPathCount {
            get { return _selectedPaths.Count; }
        }

        public bool IsPathSelected (string path)
        {
            if (string.IsNullOrEmpty (path))
                return false;

            return _selectedPaths.IndexOf (path) >= 0;
        }

        // Канон пути узла строки: `NodePath` модели, пустое/`null` — пустая строка (такое сравнение
        // никогда не должно совпасть с настоящим путём, потому что `DataNode.NodePath` пустых имён
        // не даёт — модель подставляет `*`).
        private static string SelectionPathOf (NbtTreeRow row)
        {
            if (row == null || row.Node == null)
                return "";

            return row.Node.NodePath ?? "";
        }

        public override int Count {
            get { return _rows.Count; }
        }

        public override long GetItemId (int position)
        {
            return position;
        }

        // Позиция указателя живёт в C#-списке _rows, Java-объект для GetItem не нужен.
        public override Java.Lang.Object GetItem (int position)
        {
            return null;
        }

        public override View GetView (int position, View convertView, ViewGroup parent)
        {
            NbtTreeRow row = RowAt (position);
            if (row == null || row.Node == null)
                return convertView ?? new View (_context);

            LinearLayout view = convertView as LinearLayout;
            ImageView icon = null;
            TextView text = null;

            if (view != null && view.ChildCount == 2) {
                icon = view.GetChildAt (0) as ImageView;
                text = view.GetChildAt (1) as TextView;
            }

            if (view == null || icon == null || text == null) {
                view = new LinearLayout (_context);
                view.Orientation = Orientation.Horizontal;
                view.SetGravity (GravityFlags.CenterVertical);

                icon = new ImageView (_context);
                LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams (_iconSize, _iconSize);
                iconParams.RightMargin = _iconGap;
                icon.LayoutParameters = iconParams;
                icon.SetScaleType (ImageView.ScaleType.CenterInside);

                text = new TextView (_context);
                text.SetTextSize (ComplexUnitType.Sp, 14f);
                text.SetSingleLine (true);
                text.LayoutParameters = new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f);

                view.AddView (icon);
                view.AddView (text);
            }

            // Отступ по глубине — левый padding строки (SetPadding), а не вложенные LinearLayout'ы:
            // convertView переиспользуется ListView, поэтому padding обязан выставляться на КАЖДОЙ строке.
            int left = _rowPadding + row.Depth * _depthIndent;
            view.SetPadding (left, _rowPadding / 2, _rowPadding, _rowPadding / 2);

            icon.SetImageResource (IconFor (row.Node));
            text.Text = MarkerFor (row.Node) + (row.Node.NodeDisplay ?? "");

            // Подсветка выбранного узла (фаза S8, долгий тап = выбор). Фон обязан выставляться на
            // КАЖДОЙ строке, включая сброс в Transparent: `convertView` переиспользуется ListView,
            // иначе подсветка «уезжает» на чужие строки при прокрутке (тот же класс ловушек, что с
            // padding выше — report.md §6).
            // Подсветка выбранного узла (фаза S8, долгий тап = выбор) и строк множественного выбора
            // (фаза S11b). Фон обязан выставляться на КАЖДОЙ строке, включая сброс в Transparent:
            // `convertView` переиспользуется ListView, иначе подсветка «уезжает» на чужие строки при
            // прокрутке (тот же класс ловушек, что с padding выше — report.md §6).
            if (ReferenceEquals (row.Node, _selected))
                view.SetBackgroundColor (Color.ParseColor (SelectedRowColor));
            else if (IsPathSelected (SelectionPathOf (row)))
                view.SetBackgroundColor (Color.ParseColor (MultiSelectedRowColor));
            else
                view.SetBackgroundColor (Color.Transparent);

            return view;
        }

        private static string MarkerFor (DataNode node)
        {
            if (node.IsExpanded)
                return (node.Nodes.Count > 0) ? ExpandedMarker : "";

            return node.HasUnexpandedChildren ? CollapsedMarker : "";
        }

        // Карта «тип узла → drawable» — перенос реестра `NBTExplorer/Controllers/NodeTreeController.cs:744-768`
        // (`InitializeIconRegistry`) один в один: поиск ИМЕННО по точному типу (`IconRegistry.Lookup`
        // не ходит по базовым классам), резерв — `DefaultIcon = 15` (`tree_15_question_white`).
        // Имена ресурсов = номера слотов `imageList1` десктопа (dist/icons/manifest.tsv, колонка
        // `android_resource` с префиксом `tree`), поэтому таблица сверяется по номерам слотов:
        //
        //   слот 00 Byte   01 Short  02 Int    03 Long   04 Float  05 Double 06 ByteArray
        //   слот 07 String 08 List  09 Compound И ЖЕ 09 RegionChunk           10 Directory
        //   слот 11 RegionFile И ЖЕ 11 CubicRegion    12 NbtFile   (13 map — не используется)
        //   слот 14 IntArray  15 резерв/неизвестный   16 ShortArray  17 LongArray
        //
        // РАСХОЖДЕНИЕ, перенесённое СОЗНАТЕЛЬНО (report.md §6 — «Дублирование реестра иконок в
        // десктопе»): десктоп регистрирует `RootDataNode → 18`, но слотов `imageList1` всего 18
        // (индексы 0…17), то есть на десктопе у корневого узла иконки НЕТ — легаси-дефект, который
        // в десктопном коде НЕ чиним. На Android для `RootDataNode` взят слот 15
        // (`tree_15_question_white`, он же `IconRegistry.DefaultIcon`), чтобы у узла вообще была
        // иконка; это единственный отступ от десктопной таблицы (фиксация — ТЗ фазы S7).
        // Слот 18 в drawable отсутствует физически: `Resources/drawable/` содержит tree_00…tree_17.
        private static readonly Dictionary<Type, int> _iconByType = BuildIconTable ();

        private static Dictionary<Type, int> BuildIconTable ()
        {
            Dictionary<Type, int> table = new Dictionary<Type, int> ();

            table[typeof (TagByteDataNode)] = Resource.Drawable.tree_00_document_attribute_b;
            table[typeof (TagShortDataNode)] = Resource.Drawable.tree_01_document_attribute_s;
            table[typeof (TagIntDataNode)] = Resource.Drawable.tree_02_document_attribute_i;
            table[typeof (TagLongDataNode)] = Resource.Drawable.tree_03_document_attribute_l;
            table[typeof (TagFloatDataNode)] = Resource.Drawable.tree_04_document_attribute_f;
            table[typeof (TagDoubleDataNode)] = Resource.Drawable.tree_05_document_attribute_d;
            table[typeof (TagByteArrayDataNode)] = Resource.Drawable.tree_06_edit_code;
            table[typeof (TagStringDataNode)] = Resource.Drawable.tree_07_edit_small_caps;
            table[typeof (TagListDataNode)] = Resource.Drawable.tree_08_edit_list;
            table[typeof (TagCompoundDataNode)] = Resource.Drawable.tree_09_box;
            table[typeof (RegionChunkDataNode)] = Resource.Drawable.tree_09_box;
            table[typeof (DirectoryDataNode)] = Resource.Drawable.tree_10_folder;
            table[typeof (RegionFileDataNode)] = Resource.Drawable.tree_11_block;
            table[typeof (CubicRegionDataNode)] = Resource.Drawable.tree_11_block;
            table[typeof (NbtFileDataNode)] = Resource.Drawable.tree_12_wooden_box;
            table[typeof (TagIntArrayDataNode)] = Resource.Drawable.tree_14_edit_code_i;
            table[typeof (TagShortArrayDataNode)] = Resource.Drawable.tree_16_edit_code_s;
            table[typeof (TagLongArrayDataNode)] = Resource.Drawable.tree_17_edit_code_l;

            // Десктоп: `_iconRegistry.Register(typeof(RootDataNode), 18)` — см. комментарий выше.
            table[typeof (RootDataNode)] = Resource.Drawable.tree_15_question_white;

            return table;
        }

        private static int IconFor (DataNode node)
        {
            if (node == null)
                return Resource.Drawable.tree_15_question_white;

            int res;
            if (_iconByType.TryGetValue (node.GetType (), out res))
                return res;

            // Неизвестный тип узла — резервная иконка (десктопный DefaultIcon = 15).
            return Resource.Drawable.tree_15_question_white;
        }

        private static int Scale (float value, float density)
        {
            if (density <= 0f)
                density = 1f;

            return (int) (value * density + 0.5f);
        }
    }
}
