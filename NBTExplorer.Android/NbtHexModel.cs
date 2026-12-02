using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace NBTExplorer.Android
{
    // ЧИСТЫЙ hex-слой редактора массивных тегов (фаза S10a).
    //
    // ГЛАВНОЕ ПРАВИЛО ФАЙЛА: ни одной ссылки на привязку платформы — только BCL. Доказательство —
    // этот файл подключается через `<Compile Include>` в desktop-зонд `scripts\verify\s10probe`
    // (net8.0) и компилируется ИМ, то есть любая зависимость от привязки платформы сломала бы зонд
    // ДО сборки APK (тот же приём, что у `NbtSearchLogic.cs`/`NbtEditLogic.cs` в s9probe — report.md §6).
    // Поэтому здесь нет и `namespace`-квалификаторов платформы: внутри namespace NBTExplorer.Android
    // идентификатор `Android` разрешается во вложенное пространство имён (report.md §6), и обращение
    // к привязке всё равно требовало бы алиасов — их тут нет намеренно.
    //
    // ЧТО ЗДЕСЬ:
    //   1) текстовый кодек массивного тега — перенесён из `AndroidFormHost` (фаза S8) БЕЗ изменения
    //      поведения: тот же канонический вывод, те же тексты ошибок, те же правила разбора;
    //   2) `HexDocument` — документ hex-редактора (буфер + каретка + выделение + режимы ввода),
    //      которым в фазе S10b будет управлять собственный `View`; сам `View` здесь НЕ реализуется;
    //   3) арифметика представления (строки по 16 байт) — без какой-либо отрисовки.
    //
    // ВСЕ ВЫЧИСЛЕНИЯ детерминированы: форматирование идёт через CultureInfo.InvariantCulture, культура
    // процесса на результат не влияет.
    internal static class NbtHexModel
    {
        // ---- сообщения об ошибках (ЭТИ тексты — эталон; их же ждёт смоук и зонд) ----

        // Отказ разбора hex-текста (перенесён из `AndroidFormHost`, где был приватной константой).
        public const string HexError = "Each value must be one byte in hexadecimal (00 to FF).";

        // РОВНО этот текст (ТЗ фазы S10a): длина байтового буфера кратна размеру элемента тега.
        public const string HexSizeError = "The byte count must be a multiple of the element size.";

        // Строка hex-представления = 16 байт (канон и текстового ввода S8, и будущего `View`).
        public const int BytesPerRow = 16;

        // ============================================================
        //  1. Текстовый кодек массивного тега
        // ============================================================
        //
        // Разделители токенов: все горизонтальные пробельные символы, перевод строки И запятая
        // (запятая нужна скриптовому входу `nbte-act edit:<путь>:AA,BB,CC`, где пробел в аргументе
        // adb неудобен — перенесённое поведение фазы S8).

        private static readonly char[] Separators = new char[] { ' ', '\t', '\r', '\n', '\f', '\v', ',' };

        // Каноничный текст массива: 2 hex-цифры на байт, ВЕРХНИЙ регистр, по 16 байт на строку.
        // Байт-в-байт совпадает с выводом прежнего `AndroidFormHost.FormatHex` (перенос фазы S10a):
        // разделитель вставляется ПЕРЕД каждым байтом, кроме первого, и это '\n' на границе строки
        // (каждый 16-й байт, i % 16 == 0) и ' ' иначе. Пустой массив → пустая строка; переводов
        // строк на концах строк нет (строки склеены одиночным '\n').
        public static string FormatHex (byte[] data)
        {
            StringBuilder sb = new StringBuilder ();
            if (data == null)
                return sb.ToString ();

            for (int i = 0; i < data.Length; i++) {
                if (i > 0)
                    sb.Append ((i % BytesPerRow) == 0 ? '\n' : ' ');

                sb.Append (data[i].ToString ("X2", CultureInfo.InvariantCulture));
            }

            return sb.ToString ();
        }

        // Разбор каноничного текста. ФАКТИЧЕСКОЕ (перенесённое) поведение, фиксировано зондом:
        //   * текст режется по любому из `Separators` с подавлением пустых токенов — пустой вход
        //     (null, "", "   ") даёт НОЛЬ байт и успех;
        //   * токен длиннее 2 символов → отказ (поэтому `0x12` и десятичное `1234` ОТВЕРГАЮТСЯ,
        //     а НЕ трактуются как пары; это прежнее поведение, «улучшать» его нельзя — на него
        //     опирается смоук `nbte-act`);
        //   * токен из одного символа — легален и читается как младший разряд (0x0..0xF);
        //   * не-16-ричный символ → отказ с токеном в скобках;
        //   * регистр букв свободный ('a'..'f' и 'A'..'F').
        public static bool TryParseHexPairs (string text, out byte[] data, out string error)
        {
            data = null;
            error = null;

            text = text ?? "";

            string[] parts = text.Split (Separators, StringSplitOptions.RemoveEmptyEntries);
            byte[] bytes = new byte[parts.Length];

            for (int i = 0; i < parts.Length; i++) {
                string part = parts[i];

                if (part.Length == 0 || part.Length > 2) {
                    error = HexError;
                    return false;
                }

                int value = 0;

                for (int k = 0; k < part.Length; k++) {
                    int digit = HexDigit (part[k]);
                    if (digit < 0) {
                        error = HexError + " (bad token: " + part + ")";
                        return false;
                    }

                    value = (value << 4) | digit;
                }

                bytes[i] = (byte) value;
            }

            data = bytes;
            return true;
        }

        // 0..15 для 0-9/a-f/A-F, иначе -1.
        public static int HexDigit (char c)
        {
            if (c >= '0' && c <= '9')
                return c - '0';

            if (c >= 'a' && c <= 'f')
                return c - 'a' + 10;

            if (c >= 'A' && c <= 'F')
                return c - 'A' + 10;

            return -1;
        }

        // Нормализация размера элемента: модель даёт `BytesPerElement` 1/2/4/8
        // (`TagDataNode.EditByteHexValue`/`EditShortHexValue`/`EditIntHexValue`/`EditLongHexValue`),
        // но нуль/отрицательное значение легальны в DTO — трактуются как 1 (правило обработчика S8).
        public static int NormalizeElementSize (int bytesPerElement)
        {
            return (bytesPerElement <= 0) ? 1 : bytesPerElement;
        }

        // Размер байтового буфера годится для элементов размера `bytesPerElement`?
        // То же условие, что в обработчике S8 (`per > 1 && parsed.Length % per != 0` → отказ):
        // при per == 1 кратность выполняется всегда; отрицательная длина невозможна → отказ.
        public static bool ValidateElementSize (int byteCount, int bytesPerElement)
        {
            if (byteCount < 0)
                return false;

            int per = NormalizeElementSize (bytesPerElement);
            if (per == 1)
                return true;

            return (byteCount % per) == 0;
        }

        // ============================================================
        //  2. Арифметика представления (без отрисовки)
        // ============================================================
        //
        // Статические варианты работают с «бесконечной сеткой» и явной длиной — они пригодны и для
        // документов, и для любых буферов; варианты `HexDocument` клампуют результат в реальный
        // документ (см. HexDocument.RowCount/RowIndexOf/PositionOf/ClampViewport).

        // Число строк представления для длины в байтах (0 байт → 0 строк).
        public static int RowCount (int byteLength)
        {
            if (byteLength <= 0)
                return 0;

            return (byteLength + BytesPerRow - 1) / BytesPerRow;
        }

        // Строка, в которой лежит позиция: без клампа по документу (позиция 16 у документа из 16
        // байт даёт строку 1 — «строка после данных», это позиция каретки в конце).
        public static int RowIndexOf (int pos)
        {
            return (pos < 0) ? 0 : pos / BytesPerRow;
        }

        // Позиция ячейки (row, col) в линейной нумерации байтов; без клампа.
        public static int PositionOf (int row, int col)
        {
            return (row * BytesPerRow) + col;
        }

        // ============================================================
        //  3. Документ hex-редактора
        // ============================================================
        //
        // ИНВARIANTЫ: 0 <= Caret <= Length, 0 <= Anchor <= Length; выделение непустое, когда
        // Anchor != Caret; `PendingNibble` живёт ровно между двумя нажатиями разряда.
        internal sealed class HexDocument
        {
            private readonly List<byte> _bytes = new List<byte> ();
            private readonly int _per;
            private int _caret;
            private int _anchor;
            private bool _overwrite;
            private bool _hasPending;
            private int _pending;

            public HexDocument ()
                : this (null, 1)
            { }

            public HexDocument (byte[] data)
                : this (data, 1)
            { }

            // Вход КОПИРУЕТСЯ: правки документа не задевают исходный массив (и наоборот), иначе
            // делегат модели мог бы мутировать `data.Data` до присваивания результата.
            public HexDocument (byte[] data, int bytesPerElement)
            {
                _per = NbtHexModel.NormalizeElementSize (bytesPerElement);
                Load (data);
            }

            private void Load (byte[] data)
            {
                _bytes.Clear ();
                if (data != null)
                    _bytes.AddRange (data);

                _caret = 0;
                _anchor = 0;
                _hasPending = false;
                _pending = 0;
            }

            // ---- состояние ----

            public int Length {
                get { return _bytes.Count; }
            }

            // Размер элемента тега (1/2/4/8), нормализованный в конструкторе.
            public int BytesPerElement {
                get { return _per; }
            }

            public int Caret {
                get { return _caret; }
            }

            public int Anchor {
                get { return _anchor; }
            }

            // false = вставка (insert), true = замена под кареткой (overwrite).
            public bool Overwrite {
                get { return _overwrite; }
                set {
                    // смена режима при недождданном разряде делает ввод неоднозначным — разряд снимается
                    if (_overwrite != value) {
                        _overwrite = value;
                        ClearPending ();
                    }
                }
            }

            // Незавершённый ввод: первый разряд байта уже набран, второго ещё нет. Рисуется как
            // подсветка половины байта; значение осмысленно только при HasPendingNibble == true.
            public bool HasPendingNibble {
                get { return _hasPending; }
            }

            public byte PendingNibble {
                get { return (byte) _pending; }
            }

            public int SelectionLength {
                get { return Math.Abs (_caret - _anchor); }
            }

            public bool HasSelection {
                get { return _anchor != _caret; }
            }

            // ---- каретка и выделение ----

            // Кламп в [0, Length]; выделение СБРАСЫВАЕТСЯ (Anchor = Caret); недождданный разряд снимается.
            public void SetCaret (int pos)
            {
                _caret = Clamp (pos, 0, _bytes.Count);
                _anchor = _caret;
                ClearPending ();
            }

            public void MoveCaret (int delta)
            {
                SetCaret (_caret + delta);
            }

            // Выделение всего документа: Anchor = 0, Caret = Length (каретка в конце).
            public void SelectAll ()
            {
                _anchor = 0;
                _caret = _bytes.Count;
                ClearPending ();
            }

            // Выделение схлопнуто на каретке (каретка НЕ двигается).
            public void ClearSelection ()
            {
                _anchor = _caret;
            }

            // Прямая установка выделения (для touch-выделения из `View`): оба конца клампуются,
            // недождданный разряд снимается.
            public void SetSelection (int anchor, int caret)
            {
                _anchor = Clamp (anchor, 0, _bytes.Count);
                _caret = Clamp (caret, 0, _bytes.Count);
                ClearPending ();
            }

            public void SelectedRange (out int start, out int end)
            {
                start = Math.Min (_anchor, _caret);
                end = Math.Max (_anchor, _caret);
            }

            // ---- чтение/запись байтов ----

            // побайтовое чтение для отрисовки; null — вне диапазона (исключение не бросается:
            // `View` рисует и «пустые» ячейки строки)
            public byte? GetByte (int index)
            {
                if (index < 0 || index >= _bytes.Count)
                    return null;

                return _bytes[index];
            }

            // Замена существующего байта БЕЗ движения каретки/выделения. Границы проверяются.
            public bool SetByte (int index, byte value)
            {
                if (index < 0 || index >= _bytes.Count)
                    return false;

                _bytes[index] = value;
                return true;
            }

            // ---- ввод шестнадцатеричного разряда ----

            // true — символ разбора был 16-ричным разрядом (документ мог измениться на втором
            // нажатии), false — символ отвергнут (состояние НЕ меняется вовсе).
            public bool TypingNibble (char c)
            {
                int digit = NbtHexModel.HexDigit (c);
                if (digit < 0)
                    return false;

                if (!_hasPending) {
                    // первый разряд только копится: буфер ещё не меняется, каретка не двигается
                    _hasPending = true;
                    _pending = digit;
                    return true;
                }

                int value = ((_pending << 4) | digit) & 0xFF;
                ClearPending ();

                // ввод по непустому выделению снимает выделенные байты (как в текстовом редакторе)
                DropSelection ();

                if (_overwrite && _caret < _bytes.Count) {
                    // байт ПОД кареткой заменяется целиком: старший разряд — из ожидания,
                    // младший — из этого нажатия
                    _bytes[_caret] = (byte) value;
                    _caret++;
                } else {
                    _bytes.Insert (_caret, (byte) value);
                    _caret++;
                }

                _anchor = _caret;
                return true;
            }

            // ---- удаление ----

            // Backspace: сначала снимает недождданный разряд (байт ещё НЕ был вставлен — удалять
            // нечего), иначе удаляет выделение, иначе байт ПЕРЕД кареткой; на 0 — ничего.
            public void Backspace ()
            {
                if (_hasPending) {
                    ClearPending ();
                    return;
                }

                if (HasSelection) {
                    DropSelection ();
                    return;
                }

                if (_caret > 0) {
                    _bytes.RemoveAt (_caret - 1);
                    _caret--;
                    _anchor = _caret;
                }
            }

            // Delete: снимает недождданный разряд, иначе удаляет выделение, иначе байт ПОД кареткой;
            // на конце документа — ничего.
            public void Delete ()
            {
                if (_hasPending) {
                    ClearPending ();
                    return;
                }

                if (HasSelection) {
                    DropSelection ();
                    return;
                }

                if (_caret < _bytes.Count) {
                    _bytes.RemoveAt (_caret);
                    _anchor = _caret;
                }
            }

            // ---- пакетные операции ----

            // Вставка в позицию каретки (выделение предварительно схлопнуто на каретке, НЕ удаляется:
            // для замены выделения есть ReplaceSelection). Каретка — за вставленными байтами.
            public void InsertBytes (byte[] data)
            {
                ClearPending ();
                _anchor = _caret;

                if (data == null || data.Length == 0)
                    return;

                _bytes.InsertRange (_caret, data);
                _caret += data.Length;
                _anchor = _caret;
            }

            // Замена выделения (при пустом выделении — вставка в позицию каретки).
            // Каретка — за записанными байтами, выделение сброшено.
            public void ReplaceSelection (byte[] data)
            {
                ClearPending ();
                DropSelection ();

                if (data != null && data.Length > 0) {
                    _bytes.InsertRange (_caret, data);
                    _caret += data.Length;
                }

                _anchor = _caret;
            }

            // Полная замена документа — семантика текстового пути S8 (модель присваивает `data.Data`
            // целиком). Каретка ставится в КОНЕЦ результата, поэтому `caret=` у текстового пути всегда
            // равен длине документа на момент закрытия формы (число печатает вызывающая сторона).
            public void ReplaceAll (byte[] data)
            {
                ClearPending ();
                _bytes.Clear ();

                if (data != null)
                    _bytes.AddRange (data);

                _caret = _bytes.Count;
                _anchor = _caret;
            }

            // ---- снимок и представление ----

            // Копия буфера (то, что модель присваивает тегу).
            public byte[] ToArray ()
            {
                return _bytes.ToArray ();
            }

            // Канонический hex-текст документа (тот же кодек, что у текстового ввода).
            public string ToHexText ()
            {
                return NbtHexModel.FormatHex (ToArray ());
            }

            // ---- арифметика представления для ЭТОГО документа ----

            public int RowCount {
                get { return NbtHexModel.RowCount (_bytes.Count); }
            }

            // Строка, в которую попадает позиция (клампруется и позицией документа, и последней
            // реальной строкой — каретка в конце полного ряда остаётся в этом ряде).
            public int RowIndexOf (int pos)
            {
                int row = NbtHexModel.RowIndexOf (Clamp (pos, 0, _bytes.Count));
                int max = RowCount - 1;

                return (max < 0 || row > max) ? (max < 0 ? 0 : max) : row;
            }

            // Позиция ячейки (row, col) документа с клампом в [0, Length].
            public int PositionOf (int row, int col)
            {
                return Clamp (NbtHexModel.PositionOf (row, col), 0, _bytes.Count);
            }

            // Верхняя строка окна просмотра: в [0, max(RowCount - visibleRows, 0)]; при окне
            // не меньше документа — 0; `visibleRows < 1` трактуется как 1.
            public int ClampViewport (int topRow, int visibleRows)
            {
                if (visibleRows < 1)
                    visibleRows = 1;

                int max = RowCount - visibleRows;
                if (max < 0)
                    max = 0;

                return (topRow < 0) ? 0 : ((topRow > max) ? max : topRow);
            }

            // позиция каретки в строке/колонке (для прокрутки `View` к каретке)
            public int CaretRow {
                get { return RowIndexOf (_caret); }
            }

            public int CaretColumn {
                get {
                    int pos = Clamp (_caret, 0, _bytes.Count);
                    return pos % BytesPerRow;
                }
            }

            private void ClearPending ()
            {
                _hasPending = false;
                _pending = 0;
            }

            // Удаляет выделенный диапазон; каретка — на начале снятого диапазона.
            private void DropSelection ()
            {
                int start, end;
                SelectedRange (out start, out end);

                if (end > start) {
                    _bytes.RemoveRange (start, end - start);
                    _caret = start;
                    _anchor = start;
                }
            }

            private static int Clamp (int value, int min, int max)
            {
                if (value < min)
                    return min;

                return (value > max) ? max : value;
            }
        }
    }
}
