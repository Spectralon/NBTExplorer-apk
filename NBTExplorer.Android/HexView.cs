using System;
using System.Globalization;
using Android.Content;
using Android.Graphics;
using Android.Util;
using Android.Views;

namespace NBTExplorer.Android
{
    // Собственный `View` hex-редактора массивных тегов (фаза S10b).
    //
    // ГЛАВНОЕ ПРАВИЛО ФАЙЛА: только Mono.Android (`Android.Views.View`, `Android.Graphics`,
    // `Android.Views.Keycode/KeyEvent/MotionEvent`). НИКАКОГО AndroidX/`Android.Support.*`, никаких
    // `EditText`/`RecyclerView`/фрагментов: NuGet внутри задач недоступен (report.md §3), а
    // текстовый редактор не даёт ни точной сетки байт, ни каретки на уровне байта.
    //
    // ВСЕ ВЫЧИСЛЕНИЯ — В ЧИСТОМ СЛОЕ: геометрия (прямоугольники ячеек, попадание касания в байт,
    // прокрутка окна) живёт в `NbtHexModel.HexLayout`, состояние буфера/каретки/выделения — в
    // `NbtHexModel.HexDocument`. Здесь только отрисовка и трансляция касаний/клавиш в вызовы слоя,
    // поэтому вся логика проверяется headless-зондом `scripts\verify\s10probe` без устройства, а
    // на устройстве проверяется исключительно живое поведение диалога (тапы, клавиши, прокрутка).
    //
    // ПОТОК: экземпляр живёт в диалоге `AndroidFormHost.PromptHexEditor`, то есть ВСЕ мутации
    // (`OnTouchEvent`/`OnKeyDown`/кнопки клавиатуры диалога) приходят с UI-потока. Это безопасно:
    // `HexDocument` — отдельный объект, НЕ `DataNode` модели, а рабочий поток в это время стоит на
    // `Gate.Waiter` (см. `AndroidFormHost.RunDialog`); снятие гейта даёт happens-before, после
    // которого рабочий поток читает `Document.ToArray ()` уже один-единственный раз.
    //
    // КЛАВИАТУРА — бонус: программный ввод с soft keyboard (IME) намеренно НЕ поддерживается,
    // основным каналом правки делает ряды кнопок диалога (их подписи — в ресурсах `hex_*`, контракт
    // смока). Аппаратная/Bluetooth-клавиатура обрабатывается через `OnKeyDown`.
    public sealed class HexView : View
    {
        // ---- метрики: их же спрашивает AndroidFormHost, задавая ЯВНУЮ высоту вью в диалоге ----
        //
        // ЛОВУШКА: `View` внутри wrap-content-панели `AlertDialog` схлопывается в нулевую высоту
        // (тот же класс, что у `ListView` в `MainActivity.EditorListHeight`), поэтому высота задаётся
        // layouts-параметрами явно, а число видимых строк считается уже слоем `HexLayout`.
        public const float TextSizeSp = 12f;
        public const int CellHeightDp = 20;
        public const int CellGapDp = 2;
        public const int PaddingDp = 6;
        public const int OffsetInsetDp = 4;
        public const int DefaultVisibleRows = 8;
        // Нижняя граница высоты в диалоге (см. `AndroidFormHost.HexViewHeightPx`): при очень тесном экране
        // сетка не должна схлопываться в ноль строк.
        public const int MinVisibleRows = 2;

        // Подсветка выделения — тот же цвет, что у выбранной строки дерева (NbtTreeAdapter).
        private const string SelectionColorHex = "#D6E7F7";

        // Фон недождданного разряда — отдельно от выделения: это ещё не записанный байт.
        private const string PendingColorHex = "#FFF3C0";

        private readonly NbtHexModel.HexDocument _doc;
        private readonly NbtHexModel.HexLayout _layout;

        private readonly Paint _hexPaint;
        private readonly Paint _asciiPaint;
        private readonly Paint _offsetPaint;
        private readonly Paint _selectionPaint;
        private readonly Paint _pendingPaint;
        private readonly Paint _caretPaint;

        private readonly int _cellHeightPx;
        private readonly int _paddingPx;
        private readonly int _caretThicknessPx;

        // Кареточный жест: позиция ACTION_DOWN как anchor для ACTION_MOVE (иначе жест - «выделение
        // от предыдущей каретки», что расходится с поведением текстовых редакторов).
        private int _touchAnchor = -1;
        private bool _touchGesture;

        // Колбэк «документ изменился» — БЕЗ Android-типов в сигнатуре: диалог обновляет статусный
        // TextView (`NbtHexModel.FormatStatus`), не зная ничего про отрисовку.
        internal event Action StateChanged;

        internal HexView (Context context, NbtHexModel.HexDocument document)
            : base (context)
        {
            _doc = (document != null) ? document : new NbtHexModel.HexDocument (null, 1);

            float density = 1f;
            float scaledDensity = 1f;

            try {
                if (context != null && context.Resources != null && context.Resources.DisplayMetrics != null) {
                    density = context.Resources.DisplayMetrics.Density;
                    scaledDensity = context.Resources.DisplayMetrics.ScaledDensity;
                }
            } catch (Exception) {
                // плотность не получена — метрики остаются 1:1 в dp (тот же резерв, что у AndroidFormHost)
            }

            if (density < 1f)
                density = 1f;

            if (scaledDensity < 1f)
                scaledDensity = 1f;

            _paddingPx = Dp (PaddingDp, density);
            _cellHeightPx = Dp (CellHeightDp, density);
            _caretThicknessPx = Math.Max (1, (int) (density + 0.5f));

            _hexPaint = new Paint ();
            _hexPaint.AntiAlias = true;
            _hexPaint.SetTypeface (Typeface.Monospace);
            _hexPaint.TextSize = TextSizeSp * scaledDensity;
            SetPaintColor (_hexPaint, "#FF202020");

            _asciiPaint = new Paint (_hexPaint);
            SetPaintColor (_asciiPaint, "#FF404040");

            _offsetPaint = new Paint (_hexPaint);
            SetPaintColor (_offsetPaint, "#FF707070");

            _selectionPaint = new Paint ();
            SetPaintColor (_selectionPaint, SelectionColorHex);

            _pendingPaint = new Paint ();
            SetPaintColor (_pendingPaint, PendingColorHex);

            _caretPaint = new Paint ();
            SetPaintColor (_caretPaint, "#FF000000");

            // Ширина ячейки = ширина ПАРЫ разрядов моноширинным шрифтом + небольшой зазор; колонка
            // смещений — ширина 8 разрядов + вставка; ASCII-колонка — по ширине ячейки на символ.
            int pairW = (int) Math.Ceiling (_hexPaint.MeasureText ("00"));
            int cellW = Math.Max (1, pairW + Dp (CellGapDp, density));
            int offsetW = (int) Math.Ceiling (_hexPaint.MeasureText ("00000000")) + Dp (OffsetInsetDp, density);
            int asciiW = NbtHexModel.BytesPerRow * cellW;

            _layout = new NbtHexModel.HexLayout (cellW, _cellHeightPx, offsetW, asciiW, _paddingPx,
                                                 0, 0, _doc.Length, 0);

            // Фокус и клавиши (бонус, смоук их не проверяет): без FocusableInTouchMode аппаратные
            // клавиши не приходят, когда пользователь уже касался экрана.
            Focusable = true;
            FocusableInTouchMode = true;
            SetBackgroundColor (Color.White);
        }

        // ---- документ и геометрия (только для этой сборки: типы чистого слоя internal) ----

        internal NbtHexModel.HexDocument Document {
            get { return _doc; }
        }

        internal new NbtHexModel.HexLayout Layout {
            get { return _layout; }
        }

        public int CellHeightPx {
            get { return _cellHeightPx; }
        }

        public int PaddingPx {
            get { return _paddingPx; }
        }

        // Явная высота вью под `rows` строк (для LayoutParams диалога): 2 отступа + строки.
        public int HeightForRows (int rows)
        {
            if (rows < 1)
                rows = 1;

            return 2 * _paddingPx + rows * _cellHeightPx;
        }

        public int PreferredHeightPx ()
        {
            return HeightForRows (DefaultVisibleRows);
        }

        // ============================================================
        //  Мутации: кнопки диалога и клавиши идут ТОЛЬКО через эти методы
        // ============================================================
        //
        // Иначе прокрутка к каретке, `Invalidate ()` и обновление статуса разъедутся по двум местам.

        public void MoveCaret (int delta)
        {
            _doc.MoveCaret (delta);
            AfterMutation ();
        }

        public void SetCaret (int index)
        {
            _doc.SetCaret (index);
            AfterMutation ();
        }

        public void TypeNibble (char digit)
        {
            _doc.TypingNibble (digit);
            AfterMutation ();
        }

        public void Backspace ()
        {
            _doc.Backspace ();
            AfterMutation ();
        }

        public void Delete ()
        {
            _doc.Delete ();
            AfterMutation ();
        }

        public void ToggleOverwrite ()
        {
            _doc.Overwrite = !_doc.Overwrite;
            AfterMutation ();
        }

        public void SelectAll ()
        {
            _doc.SelectAll ();
            AfterMutation ();
        }

        public void ScrollRows (int delta)
        {
            _layout.TopRow = _layout.ClampTopRow (_layout.TopRow + delta, _doc.CaretRow);
            Invalidate ();
        }

        // Прокрутка к строке каретки (после любой мутации и после смены размера вью).
        public void BringCaretIntoView ()
        {
            _layout.TopRow = _layout.ClampTopRow (_layout.TopRow, _doc.CaretRow);
        }

        private void AfterMutation ()
        {
            // пакетные правки меняют длину — сетка обязана узнать о ней ДО отрисовки и хит-тестов
            _layout.ByteLength = _doc.Length;
            BringCaretIntoView ();
            Invalidate ();
            RaiseStateChanged ();
        }

        private void RaiseStateChanged ()
        {
            Action handler = StateChanged;
            if (handler == null)
                return;

            try {
                handler ();
            } catch (Exception e) {
                // статусный TextView не имеет права уронить приложение; причину видно в logcat
                NbtProbeLog.Failure ("hex-view", "state-changed: " + e.GetType ().Name + ": " + e.Message);
            }
        }

        // ============================================================
        //  Размер окна
        // ============================================================

        protected override void OnSizeChanged (int w, int h, int oldw, int oldh)
        {
            base.OnSizeChanged (w, h, oldw, oldh);

            SyncViewport ();
            Invalidate ();
        }

        private void SyncViewport ()
        {
            int w = Width;
            int h = Height;

            if (w < 0)
                w = 0;

            if (h < 0)
                h = 0;

            if (w != _layout.ViewW || h != _layout.ViewH)
                _layout.SetViewport (w, h);
        }

        // ============================================================
        //  Отрисовка
        // ============================================================

        protected override void OnDraw (Canvas canvas)
        {
            base.OnDraw (canvas);

            if (canvas == null)
                return;

            SyncViewport ();
            _layout.ByteLength = _doc.Length;

            int total = _layout.TotalRows;
            int top = _layout.TopRow;
            int visible = _layout.VisibleRows;

            if (visible < 1)
                visible = 1;

            int last = top + visible;
            if (last > total)
                last = total;

            DrawSelection (canvas, top, last);

            for (int row = top; row < last; row++)
                DrawOffset (canvas, row);

            for (int row = top; row < last; row++)
                DrawRow (canvas, row);

            DrawCaret (canvas, top, last);
        }

        private void DrawSelection (Canvas canvas, int top, int last)
        {
            if (!_doc.HasSelection)
                return;

            int start, end;
            _doc.SelectedRange (out start, out end);

            int first = Math.Max (start, top * NbtHexModel.BytesPerRow);
            int limit = Math.Min (end, last * NbtHexModel.BytesPerRow);

            for (int i = first; i < limit; i++) {
                NbtHexModel.RectI r = _layout.CellRect (i);
                canvas.DrawRect (r.Left, r.Top, r.Right, r.Bottom, _selectionPaint);
            }
        }

        // Колонка смещений: номер строки как 8 hex-разрядов (как в десктопном hex-редакторе).
        private void DrawOffset (Canvas canvas, int row)
        {
            NbtHexModel.RectI r = _layout.OffsetRect (row);

            canvas.DrawText (row.ToString ("X8", CultureInfo.InvariantCulture),
                             r.Left + Dp (1, 1f), TextBaseline (r.Top), _offsetPaint);
        }

        private void DrawRow (Canvas canvas, int row)
        {
            int rowTop = _layout.RowTop (row);
            float y = TextBaseline (rowTop);

            for (int col = 0; col < NbtHexModel.BytesPerRow; col++) {
                int index = NbtHexModel.PositionOf (row, col);

                // в «хвосте» неполной последней строки байтов нет — ячейки пустые
                byte? value = _doc.GetByte (index);
                if (!value.HasValue)
                    break;

                string text = value.Value.ToString ("X2", CultureInfo.InvariantCulture);
                canvas.DrawText (text, _layout.CellLeft (col) + Dp (1, 1f), y, _hexPaint);

                char ascii = (char) value.Value;
                string glyph = (ascii >= 0x20 && ascii <= 0x7E) ? ascii.ToString () : ".";

                canvas.DrawText (glyph, _layout.AsciiCellLeft (col) + Dp (1, 1f), y, _asciiPaint);
            }
        }

        private void DrawCaret (Canvas canvas, int top, int last)
        {
            int index = CaretCell ();

            if (index < 0)
                return;

            // каретный ряд мог выпасть из окна (например, после сужения вью без мутации) — рамка
            // рисуется только для видимых строк; для ПУСТОГО документа ряд один и он всегда «виден»
            int row = NbtHexModel.RowIndexOf (index);

            if (_layout.TotalRows > 0 && (row < top || row >= last))
                return;

            NbtHexModel.RectI r = _layout.CellRect (index);

            if (_doc.HasPendingNibble) {
                canvas.DrawRect (r.Left, r.Top, r.Right, r.Bottom, _pendingPaint);

                // недождданный разряд: набранный старший разряд + подчёркивание на месте младшего
                string staged = NibbleText (_doc.PendingNibble) + "_";
                canvas.DrawText (staged, r.Left + Dp (1, 1f), TextBaseline (r.Top), _hexPaint);
            }

            DrawFrame (canvas, r);
        }

        // Рамка каретки — четыре ЗАПОЛНЕННЫХ прямоугольника: `Paint.SetStyle(…Stroke…)` здесь не
        // нужен, а тонкие полосы гарантированно видны на любой плотности.
        private void DrawFrame (Canvas canvas, NbtHexModel.RectI r)
        {
            int t = _caretThicknessPx;

            canvas.DrawRect (r.Left, r.Top, r.Right, r.Top + t, _caretPaint);
            canvas.DrawRect (r.Left, r.Bottom - t, r.Right, r.Bottom, _caretPaint);
            canvas.DrawRect (r.Left, r.Top, r.Left + t, r.Bottom, _caretPaint);
            canvas.DrawRect (r.Right - t, r.Top, r.Right, r.Bottom, _caretPaint);
        }

        // Ячейка под кареткой: каретка в конце документа (Caret == Length) относится к ПЕРВОЙ
        // несуществующей ячейке, поэтому для рамки берётся последний реальный байт — иначе рамка
        // ушла бы в строку ниже контента.
        private int CaretCell ()
        {
            int caret = _doc.Caret;

            if (_doc.Length == 0)
                return 0;

            if (caret > _doc.Length - 1)
                return _doc.Length - 1;

            return caret < 0 ? 0 : caret;
        }

        private static string NibbleText (byte nibble)
        {
            return nibble.ToString ("X1", CultureInfo.InvariantCulture);
        }

        // Базовая линия текста по верхней границе строки: текст по высоте ячейки с резервом на
        // выносные элементы (ascent отрицательный).
        private float TextBaseline (int rowTop)
        {
            float ascent = _hexPaint.Ascent ();
            float descent = _hexPaint.Descent ();

            return rowTop + (_cellHeightPx - (descent - ascent)) / 2f - ascent;
        }

        // ЦВЕТ ПАЛИТРЫ — ТОЛЬКО ЧЕРЕЗ ЭТОТ ХЕЛПЕР. ЛОВУШКА ПРИВЯЗКИ Mono.Android 34 (подтверждена
        // падением на устройстве при сборке панели диалога): перегрузка `Paint.SetColor (Color)`
        // биндится на Java `setColor (long colorSpaceRgb)`, то есть ARGB-целое трактуется как
        // ColorSpace-qualified значение и `ColorSpace.get (<число>)` бросает
        // IllegalArgumentException («Invalid ID: …») прямо в конструкторе вью. Свойство `Paint.Color`
        // биндится на безопасное `setColor (int)` — отсюда единственная форма присваивания ниже.
        private static void SetPaintColor (Paint paint, string argbHex)
        {
            paint.Color = Color.ParseColor (argbHex);
        }

        private static int Dp (int dp, float density)
        {
            return (int) (dp * density + 0.5f);
        }

        // ============================================================
        //  Клавиши (бонус): стрелки, Del/Backspace, Insert, 0-9, A-F
        // ============================================================
        //
        // ЛОВУШКА ИМЕН: в привязке Mono.Android 34 цифровые клавиши — `Keycode.Num0`…`Keycode.Num9`
        // (это KEYCODE_0…KEYCODE_9 верхней клавиатурной строки), а НЕ `Keycode0`…; цифры additional
        // цифровой клавиатуры — `Keycode.Numpad0`…`Keycode.Numpad9`. Буквы — `Keycode.A`…`Keycode.F`.
        //
        // ЛОВУШКА СМЫСЛА: в Android `Keycode.Del` = KEYCODE_DEL, то есть BACKSPACE (удаляет ПЕРЕД
        // кареткой), а удаление ПОСЛЕ каретки — `Keycode.ForwardDel`. Путаница дала бы обратное
        // поведение на физической клавиатуре.
        public override bool OnKeyDown (Keycode keyCode, KeyEvent e)
        {
            bool handled = true;

            switch (keyCode) {
                case Keycode.DpadLeft:
                    _doc.MoveCaret (-1);
                    break;

                case Keycode.DpadRight:
                    _doc.MoveCaret (1);
                    break;

                case Keycode.DpadUp:
                    _doc.MoveCaret (-NbtHexModel.BytesPerRow);
                    break;

                case Keycode.DpadDown:
                    _doc.MoveCaret (NbtHexModel.BytesPerRow);
                    break;

                case Keycode.MoveHome:
                    _doc.SetCaret (0);
                    break;

                case Keycode.MoveEnd:
                    _doc.SetCaret (_doc.Length);
                    break;

                case Keycode.Del:
                    _doc.Backspace ();
                    break;

                case Keycode.ForwardDel:
                    _doc.Delete ();
                    break;

                case Keycode.Insert:
                    _doc.Overwrite = !_doc.Overwrite;
                    break;

                default: {
                    int nibble = NibbleFromKey (keyCode);

                    if (nibble >= 0)
                        _doc.TypingNibble (NibbleChar (nibble));
                    else
                        handled = false;

                    break;
                }
            }

            if (!handled)
                return base.OnKeyDown (keyCode, e);

            AfterMutation ();
            return true;
        }

        // 0..15 для аппаратных клавиш цифр и букв A-F, иначе -1.
        private static int NibbleFromKey (Keycode keyCode)
        {
            if (keyCode >= Keycode.A && keyCode <= Keycode.F)
                return (int) (keyCode - Keycode.A) + 10;

            if (keyCode >= Keycode.Num0 && keyCode <= Keycode.Num9)
                return (int) (keyCode - Keycode.Num0);

            if (keyCode >= Keycode.Numpad0 && keyCode <= Keycode.Numpad9)
                return (int) (keyCode - Keycode.Numpad0);

            return -1;
        }

        private static char NibbleChar (int nibble)
        {
            return (nibble < 10) ? (char) ('0' + nibble) : (char) ('A' + (nibble - 10));
        }

        // ============================================================
        //  Касания: DOWN — каретка, MOVE — выделение, UP — завершение жеста
        // ============================================================

        public override bool OnTouchEvent (MotionEvent e)
        {
            if (e == null)
                return false;

            MotionEventActions action = e.Action & MotionEventActions.Mask;

            switch (action) {
                case MotionEventActions.Down:
                    return TouchDown (e);

                case MotionEventActions.Move:
                    return TouchMove (e);

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    return TouchUp ();
            }

            return base.OnTouchEvent (e);
        }

        private bool TouchDown (MotionEvent e)
        {
            if (!HasFocus)
                RequestFocus ();

            int index = _layout.ByteIndexAt ((int) e.GetX (), (int) e.GetY ());

            if (index < 0) {
                // мимо hex-области (колонка смещений, ASCII, отступы, пустота ниже контента):
                // жест не начинаем, пусть обработает базовое поведение
                _touchGesture = false;
                _touchAnchor = -1;
                return base.OnTouchEvent (e);
            }

            _touchGesture = true;
            _touchAnchor = index;

            _doc.SetCaret (index);
            AfterMutation ();

            return true;
        }

        private bool TouchMove (MotionEvent e)
        {
            // выделение тянется только ЖЕСТОМ, начатым в hex-области (иначе MOVE после тапа мимо
            // сетки рисовал бы выделение «из ниоткуда»)
            if (!_touchGesture)
                return base.OnTouchEvent (e);

            int index = _layout.ByteIndexAt ((int) e.GetX (), (int) e.GetY ());

            if (index < 0) {
                // точка ушла за пределы hex-области: состояние НЕ меняется, жест продолжается
                return true;
            }

            _doc.SetSelection (_touchAnchor, index);
            AfterMutation ();

            return true;
        }

        private bool TouchUp ()
        {
            bool wasGesture = _touchGesture;

            _touchGesture = false;
            _touchAnchor = -1;

            if (!wasGesture)
                return false;

            Invalidate ();
            RaiseStateChanged ();

            return true;
        }
    }
}