// Заглушки фреймворковых привязок для net8.0-зонда s20probe (фаза S20).
//
// `FileBrowser.cs` (производящий файл Android-проекта, линкуется зондом напрямую) содержит
// Android-адаптер строк браузера (`FileBrowserAdapter : BaseAdapter`, `LinearLayout`,
// `ImageView`, `TextView`, `Resource.Drawable`), а net8.0-консоль Mono.Android не имеет —
// типы подставляются здесь (тот же приём, что `Android.Util.Log` у s8probe/s7probe и
// `NbtDocumentOpener`/чистые слои у прежних зондов). Заглушки покрывают ТОЛЬКО те members,
// которые использует `FileBrowser.cs`; сам предикат `FilterSuggestions` от них не зависит —
// факт, что net8.0-проект компилирует `FileBrowser.cs` целиком, и есть доказательство, что
// предикат не втянул Android-зависимостей.
//
// Точность привязок (ловушки §6 продукта) здесь НЕ воспроизводится: заглушке важно лишь
// совпасть по именам/сигнатурам с тем, что вызывает `FileBrowser.cs`.

namespace Android.Content
{
    public class Context
    {
    }
}

namespace Android.Runtime
{
    // `FileBrowser.cs` содержит `using Android.Runtime;` — пространство имён обязано
    // существовать, иначе CS0246. Содержимого нет: Java.Lang.Object линкуется из Java.Lang.
    public static class RuntimeStubMarker
    {
    }
}

namespace Android.Util
{
    // `FileBrowser.cs`: `text.SetTextSize (ComplexUnitType.Sp, 15f)`.
    public enum ComplexUnitType
    {
        Undefined = 0,
        Px = 1,
        Dp = 2,
        Sp = 3,
        Pt = 5,
        In = 6,
        Mm = 7,
    }
}

namespace Android.Views
{
    // `FileBrowser.cs`: `row.SetGravity (GravityFlags.CenterVertical)`.
    public enum GravityFlags
    {
        NoGravity = 0,
        Top = 0x30,
        Bottom = 0x50,
        Left = 0x03,
        Right = 0x05,
        CenterVertical = 0x10,
        CenterHorizontal = 0x01,
    }

    // `FileBrowser.cs`: `row.Orientation = Orientation.Horizontal`.
    public enum Orientation
    {
        Horizontal = 1,
        Vertical = 0,
    }

    public class View
    {
        public ViewGroup.LayoutParams LayoutParameters { get; set; }
    }

    public class ViewGroup : View
    {
        public class LayoutParams
        {
            public const int WrapContent = -2;
            public const int MatchParent = -1;

            // `FileBrowser.cs`: `iconParams.RightMargin = _iconGap;`
            public int RightMargin;

            public LayoutParams (int w, int h)
            {
            }

            public LayoutParams (int w, int h, float weight)
            {
            }
        }
    }
}

namespace Android.Widget
{
    using Android.Content;
    using Android.Views;

    public class LinearLayout : ViewGroup
    {
        // Свойство того же имени, что и тип — законно (color-color rule); `FileBrowser.cs`
        // присваивает `row.Orientation = Orientation.Horizontal`.
        public Orientation Orientation { get; set; }

        public LinearLayout (Context context)
        {
        }

        public void SetGravity (GravityFlags gravity)
        {
        }

        public void SetPadding (int left, int top, int right, int bottom)
        {
        }

        public void AddView (View view)
        {
        }

        public void AddView (View view, ViewGroup.LayoutParams layoutParams)
        {
        }

        public View GetChildAt (int index)
        {
            return null;
        }

        public int ChildCount {
            get { return 0; }
        }

        // `new` — скрытие одноимённого вложенного класса базового ViewGroup (иначе CS0108;
        // в реальной привязке Mono.Android это отдельный Java-класс LinearLayout.LayoutParams).
        public new class LayoutParams : ViewGroup.LayoutParams
        {
            public LayoutParams (int w, int h) : base (w, h)
            {
            }

            public LayoutParams (int w, int h, float weight) : base (w, h, weight)
            {
            }
        }
    }

    public class ImageView : View
    {
        public enum ScaleType
        {
            FitCenter,
            FitStart,
            FitEnd,
            Center,
            CenterInside,
            FitXY,
            CenterCrop,
            FitInside,
        }

        public ImageView (Context context)
        {
        }

        public void SetImageResource (int id)
        {
        }

        public void SetScaleType (ScaleType scaleType)
        {
        }
    }

    public class TextView : View
    {
        public TextView (Context context)
        {
        }

        public string Text { get; set; }

        public void SetTextSize (Android.Util.ComplexUnitType type, float size)
        {
        }

        public void SetSingleLine (bool singleLine)
        {
        }
    }

    // `FileBrowser.cs`: `FileBrowserAdapter : BaseAdapter` переопределяет ровно эти четыре.
    public abstract class BaseAdapter
    {
        public abstract int Count { get; }

        public abstract long GetItemId (int position);

        public abstract Java.Lang.Object GetItem (int position);

        public abstract View GetView (int position, View convertView, ViewGroup parent);
    }
}

namespace Java.Lang
{
    // `FileBrowser.cs`: `public override Java.Lang.Object GetItem (int position)`.
    public class Object
    {
    }
}

namespace NBTExplorer.Android
{
    // Заглушка ГЕНЕРИРУЕМОГО Resource-класса приложения: `FileBrowserAdapter.IconFor`
    // ссылается на drawable-слоты карты imageList1 десктопа (report.md §3). В реальной сборке
    // класс порождает workload Android; в зонде — константы-заглушки (значения не важны).
    internal static class Resource
    {
        internal static class Drawable
        {
            public const int tree_10_folder = 0x7f080001;
            public const int tree_12_wooden_box = 0x7f080002;
            public const int tree_15_question_white = 0x7f080003;
        }
    }
}