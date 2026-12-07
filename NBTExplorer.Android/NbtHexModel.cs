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
    //      которым в фазе S10b управляет собственный `View`; сам `View` здесь НЕ реализуется;
    //   3) арифметика представления (строки по 16 байт) — без какой-либо отрисовки;
    //   4) ФАЗА S10b: `HexLayout` + `RectI` — ЧИСТЫЕ int-метрики сетки (прямоугольники ячеек,
    //      попадание касания в байт, прокрутка окна). Вся геометрия живёт ЗДЕСЬ, чтобы хит-тестинг
    //      и арифметика строки проверялись headless-зондом; `HexView` рисует и только транслирует
    //      касания/клавиши в вызовы `HexLayout`/`HexDocument`;
    //   5) ФАЗА S10b: `FormatStatus` — статусная строка диалога (смоук-контракт по составу полей);
    //   6) ФАЗА S18: `RawToText`/`TextToRaw` — десятичное текстовое представление элементов
    //      массивного тега (паритет десктопа `EditHex.cs:389-482`: переключение Text View /
    //      Hex View в hex-диалоге `AndroidFormHost.PromptHexEditor`).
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
        //  1b. Текстовое представление элементов массива (фаза S18)
        // ============================================================
        //
        // Канон десктопа `NBTExplorer\Windows\EditHex.cs:389-482` (форма `HexEditor` = TabControl
        // с вкладками `Text View`/`Hex View`): десятичное представление элемента по размеру
        // (sbyte/short/int/long, LE через `BitConverter`), по 16/8/4/2/1 элементу в строке в
        // зависимости от размера, разделитель — ДВА пробела, перевод строки после каждого
        // elementsPerLine-го элемента; «хвост» неполного элемента пропускается. `TextToRaw` —
        // обратное преобразование: split по пробельным символам, TryParse по размеру, LE-байты;
        // НЕразобранный элемент → НУЛИ своего размера (молча — паритет десктопа).
        //
        // ДЕВИЦИИ ОТ ДЕСКТОПА (зафиксированы):
        //   • перевод строки — '\n' (десктопный `AppendLine` = `Environment.NewLine`): то же
        //     соглашение, что у `FormatHex` этого файла; `TextToRaw` разбивает по пробельным
        //     символам, поэтому round-trip от выбора перевода строки не зависит;
        //   • форматирование/разбор — `CultureInfo.InvariantCulture` (правило файла:
        //     детерминированность от культуры); для целых десятичных значений результат тот же,
        //     что у десктопной текущей культуры;
        //   • `bytesPerElem <= 0` нормализуется в 1 (`NormalizeElementSize`, правило S8):
        //     десктоп не нормализует, но обработчик Android всегда передаёт нормализованный
        //     размер (`EditByteArrayHandler` → `NormalizeElementSize`), а на входе зонда
        //     нормализация защищает от деления на ноль.

        // Таблица элементов в строке для `RawToText` (`EditHex.cs:391-397`): 1→16, 2→8, 4→4,
        // 8→2, иначе→1.
        private static int ElementsPerLine (int bytesPerElem)
        {
            switch (bytesPerElem) {
                case 1:
                    return 16;

                case 2:
                    return 8;

                case 4:
                    return 4;

                case 8:
                    return 2;

                default:
                    return 1;
            }
        }

        // Канонический десятичный текст документа (`EditHex.cs:389-433`): элементы — десятичные
        // значения по размеру (sbyte/short/int/long, LE), разделитель — два пробела, перевод
        // строки после каждого elementsPerLine-го элемента; остаток меньше `bytesPerElem` байт
        // ПРОПУСКАЕТСЯ (десктопный `break`). Нестандартный `per` (не 1/2/4/8): elementsPerLine = 1,
        // значение НЕ печатается (десктопный switch таких случаев не имеет — паритет: элемент даёт
        // пустой токен, разделители остаются). Пустой/null массив → пустая строка.
        public static string RawToText (byte[] data, int bytesPerElem)
        {
            if (data == null || data.Length == 0)
                return "";

            int per = NormalizeElementSize (bytesPerElem);
            int elementsPerLine = ElementsPerLine (per);
            StringBuilder builder = new StringBuilder ();

            for (int i = 0; i < data.Length; i += per) {
                if (data.Length - i < per)
                    break;

                switch (per) {
                    case 1:
                        builder.Append (((sbyte) data[i]).ToString (CultureInfo.InvariantCulture));
                        break;

                    case 2:
                        builder.Append (BitConverter.ToInt16 (data, i).ToString (CultureInfo.InvariantCulture));
                        break;

                    case 4:
                        builder.Append (BitConverter.ToInt32 (data, i).ToString (CultureInfo.InvariantCulture));
                        break;

                    case 8:
                        builder.Append (BitConverter.ToInt64 (data, i).ToString (CultureInfo.InvariantCulture));
                        break;
                }

                if ((i / per) % elementsPerLine == elementsPerLine - 1)
                    builder.Append ('\n');
                else
                    builder.Append ("  ");
            }

            return builder.ToString ();
        }

        // Обратное преобразование (`EditHex.cs:440-482`): split по пробельным символам
        // (`Split (null, RemoveEmptyEntries)` — тот же вызов, что у десктопа), TryParse по размеру,
        // LE-байты через `BitConverter.GetBytes`; НЕразобранный элемент → НУЛИ своего размера
        // (молча — паритет десктопа). Пустая строка/null → пустой массив байт. Длина результата
        // ВСЕГДА кратна `bytesPerElem` (поэтому у текстового пути нет отказа кратности —
        // паритет десктопа). Нестандартный `per` (не 1/2/4/8): значения не разбираются — все
        // элементы остаются нулями (паритет десктопного switch).
        public static byte[] TextToRaw (string text, int bytesPerElem)
        {
            int per = NormalizeElementSize (bytesPerElem);
            // `null as char[]` — тот же вызов, что у десктопа (`EditHex.cs:442`), и он же снимает
            // неоднозначность с `Split (string?, …)` в net8.0
            string[] items = (text ?? "").Split (null as char[], StringSplitOptions.RemoveEmptyEntries);
            byte[] data = new byte[per * items.Length];

            for (int i = 0; i < items.Length; i++) {
                int index = i * per;

                switch (per) {
                    case 1:
                        sbyte val1;
                        if (sbyte.TryParse (items[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out val1))
                            data[index] = (byte) val1;
                        break;

                    case 2:
                        short val2;
                        if (short.TryParse (items[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out val2)) {
                            byte[] buffer = BitConverter.GetBytes (val2);
                            Array.Copy (buffer, 0, data, index, 2);
                        }
                        break;

                    case 4:
                        int val4;
                        if (int.TryParse (items[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out val4)) {
                            byte[] buffer = BitConverter.GetBytes (val4);
                            Array.Copy (buffer, 0, data, index, 4);
                        }
                        break;

                    case 8:
                        long val8;
                        if (long.TryParse (items[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out val8)) {
                            byte[] buffer = BitConverter.GetBytes (val8);
                            Array.Copy (buffer, 0, data, index, 8);
                        }
                        break;
                }
            }

            return data;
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

        // ============================================================
        //  4. Статусная строка формы hex-редактора (СМОУК-КОНТРАКТ фазы S10b)
        // ============================================================
        //
        // Эталонный формат (ТЗ фазы S10b): ровно один пробел-разделитель между полями, числа БЕЗ
        // разделителей разрядов (инвариантная культура), режим — `ins` при Overwrite == false и `ovr`
        // при Overwrite == true:
        //
        //     len=<N> per=<P> caret=<I> row=<R> col=<C> sel=<S> mode=<ins|ovr>
        //
        // `row`/`col` берутся из арифметики представления (CaretRow/CaretColumn того же документа),
        // поэтому статус и геометрия сетки всегда согласованы. Строка показывается в TextView диалога
        // и сверяется координатором в `uiautomator dump`, то есть является контрактом, а не косметикой.
        public const string StatusModeInsert = "ins";
        public const string StatusModeOverwrite = "ovr";

        public static string FormatStatus (HexDocument doc)
        {
            // null-документ трактуется как пустой: формат обязан печататься всегда (статус диалога не
            // имеет права показать пустую строку или упасть исключением)
            if (doc == null)
                doc = new HexDocument (null, 1);

            StringBuilder sb = new StringBuilder ();

            sb.Append ("len=").Append (Num (doc.Length));
            sb.Append (" per=").Append (Num (doc.BytesPerElement));
            sb.Append (" caret=").Append (Num (doc.Caret));
            sb.Append (" row=").Append (Num (doc.CaretRow));
            sb.Append (" col=").Append (Num (doc.CaretColumn));
            sb.Append (" sel=").Append (Num (doc.SelectionLength));
            sb.Append (" mode=").Append (doc.Overwrite ? StatusModeOverwrite : StatusModeInsert);

            return sb.ToString ();
        }

        // Число для статусной строки: инвариантная культура, никаких разделителей разрядов.
        private static string Num (int value)
        {
            return value.ToString (CultureInfo.InvariantCulture);
        }

        // ============================================================
        //  5. Метрики представления (фаза S10b): собственный прямоугольник и сетка hex-редактора
        // ============================================================
        //
        // ПРЯМОУГОЛЬНИК — свой `RectI` из четырёх int: платформенный `Rect` в net8.0-flavor'е зонда
        // недоступен (чистота слоя — шапка файла), а копировать платформенный тип незачем:
        // координаты всё равно int-овые.
        //
        // СХЕМА (координаты вью, ось Y вниз; `P` = Padding):
        //
        //   x:  P .................. P+OffsetW ......... HexRight ...... HexRight+P ......... AsciiRight
        //       |  внешние отступы  |  колонка offset   | 16 ячеек hex  |     зазор P        |  ASCII 16 |
        //   y:  RowTop (TopRow) = P; далее строки идут друг за другом без зазоров.
        //
        // ПРАВИЛА ГЕОМЕТРИИ (их же фиксирует зонд — любое изменение ломает и отрисовку, и хит-тест):
        //   1) нормализация параметров: CellW/CellH не меньше 1, OffsetW/AsciiW/Padding/ViewW/ViewH/
        //      ByteLength не меньше 0 (иначе деление на ноль и отрицательные прямоугольники);
        //   2) `RowTop (row) = Padding + (row - TopRow) * CellH`: координаты ОТНОСИТЕЛЬНО окна
        //      прокрутки, поэтому строки выше `TopRow` дают отрицательный `Top` (они не рисуются);
        //   3) интервалы строк и ячеек ПОЛУОТКРЫТЫЕ и БЕЗ ЗАЗОРОВ: `RowTop (r+1)` относится к строке
        //      r+1, `CellLeft (c+1)` — к колонке c+1; между строками/ячейками пустых полос нет, и
        //      «межстрочная граница» трактуется в пользу нижней (правой) ячейки;
        //   4) `VisibleRows = (ViewH - 2*Padding) / CellH` (целочисленное деление, не меньше 0):
        //      рисуются и попадают под касание только строки [TopRow, TopRow + VisibleRows); при
        //      НЕнулевой высоте окна `VisibleRows` мог обнулиться, поэтому `RowAt`/`ClampTopRow`
        //      трактуют такое окно как ОДНОСТРОЧНОЕ (каретка не должна теряться из вида);
        //   5) `ByteIndexAt` возвращает РЕАЛЬНЫЙ байт: -1 для offset-колонки, ASCII-колонки, отступов,
        //      точки выше/ниже окна просмотра, строки ниже последней строки контента и для ячеек
        //      «хвоста» неполной последней строки (байта там нет);
        //   6) `ClampTopRow (desired, caretRow)` — кламп верха окна в [0, MaxTopRow] с ОБЯЗАТЕЛЬНЫМ
        //      удержанием строки каретки в окне (навигация и касания автоскроллят нужную строку).
        internal struct RectI
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public RectI (int left, int top, int right, int bottom)
            {
                Left = left;
                Top = top;
                Right = right;
                Bottom = bottom;
            }

            public int Width {
                get { return Right - Left; }
            }

            public int Height {
                get { return Bottom - Top; }
            }

            // Полуоткрытый интервал [Left, Right) x [Top, Bottom) — ровно те же границы, что у
            // `ByteIndexAt` (прямоугольник и хит-тест не могут разойтись).
            public bool Contains (int x, int y)
            {
                return x >= Left && y >= Top && x < Right && y < Bottom;
            }
        }

        internal sealed class HexLayout
        {
            // Та же константа, что у текстового кодека и арифметики строк: переопределения «16» нет.
            public const int BytesPerRow = NbtHexModel.BytesPerRow;

            private readonly int _cellW;
            private readonly int _cellH;
            private readonly int _offsetW;
            private readonly int _asciiW;
            private readonly int _padding;
            private int _viewW;
            private int _viewH;
            private int _byteLength;
            private int _visibleRows;
            private int _topRow;

            public HexLayout (int cellW, int cellH, int offsetW, int asciiW, int padding,
                              int viewW, int viewH, int byteLength)
                : this (cellW, cellH, offsetW, asciiW, padding, viewW, viewH, byteLength, 0)
            { }

            public HexLayout (int cellW, int cellH, int offsetW, int asciiW, int padding,
                              int viewW, int viewH, int byteLength, int topRow)
            {
                _cellW = Floor (cellW, 1);
                _cellH = Floor (cellH, 1);
                _offsetW = Floor (offsetW, 0);
                _asciiW = Floor (asciiW, 0);
                _padding = Floor (padding, 0);

                _viewW = 0;
                _viewH = 0;
                _visibleRows = 0;
                SetViewport (viewW, viewH);

                _byteLength = Floor (byteLength, 0);
                _topRow = ClampTop (topRow);
            }

            // ---- параметры (после нормализации) ----

            public int CellW {
                get { return _cellW; }
            }

            public int CellH {
                get { return _cellH; }
            }

            public int OffsetW {
                get { return _offsetW; }
            }

            public int AsciiW {
                get { return _asciiW; }
            }

            public int Padding {
                get { return _padding; }
            }

            public int ViewW {
                get { return _viewW; }
            }

            public int ViewH {
                get { return _viewH; }
            }

            // Полных строк, помещающихся ВНУТРИ отступов; при высоте меньше двух отступов — 0
            // (рисовать нечего, но `ClampTopRow` такое окно трактует как однострочное).
            public int VisibleRows {
                get { return _visibleRows; }
            }

            // Верх окна просмотра: кламбуется в [0, MaxTopRow] (см. `ClampTopRow` для версии с кареткой).
            public int TopRow {
                get { return _topRow; }
                set { _topRow = ClampTop (value); }
            }

            // Длина байтового буфера, под который построена сетка (обычно HexDocument.Length).
            public int ByteLength {
                get { return _byteLength; }
                set {
                    _byteLength = Floor (value, 0);

                    // контент мог сократиться: верх окна обязан вернуться в допустимый диапазон
                    _topRow = ClampTop (_topRow);
                }
            }

            // ---- границы колонок ----

            public int ContentTop {
                get { return _padding; }
            }

            public int HexLeft {
                get { return _padding + _offsetW; }
            }

            public int HexRight {
                get { return HexLeft + BytesPerRow * _cellW; }
            }

            // Между hex-областью и ASCII-колонкой — такой же зазор, что и внешние отступы.
            public int AsciiLeft {
                get { return HexRight + _padding; }
            }

            public int AsciiRight {
                get { return AsciiLeft + _asciiW; }
            }

            public int AsciiCellW {
                get { return _asciiW / BytesPerRow; }
            }

            // ---- строки/колонки в координатах вью ----

            public int RowTop (int row)
            {
                return _padding + (row - _topRow) * _cellH;
            }

            public int RowBottom (int row)
            {
                return RowTop (row) + _cellH;
            }

            public int CellLeft (int col)
            {
                return HexLeft + col * _cellW;
            }

            public int AsciiCellLeft (int col)
            {
                return AsciiLeft + col * AsciiCellW;
            }

            // Прямоугольник ячейки байта в координатах вью: строка = RowIndexOf (без клампа по
            // документу), колонка = остаток от деления. Для отрицательного индекса — пустой
            // прямоугольник в нулевых координатах (отрисовка обязана его пропустить).
            public RectI CellRect (int byteIndex)
            {
                if (byteIndex < 0)
                    return new RectI (0, 0, 0, 0);

                int row = NbtHexModel.RowIndexOf (byteIndex);
                int left = CellLeft (byteIndex % BytesPerRow);
                int top = RowTop (row);

                return new RectI (left, top, left + _cellW, top + _cellH);
            }

            public RectI OffsetRect (int row)
            {
                int top = RowTop (row);

                return new RectI (_padding, top, _padding + _offsetW, top + _cellH);
            }

            public RectI AsciiRect (int row)
            {
                int top = RowTop (row);

                return new RectI (AsciiLeft, top, AsciiRight, top + _cellH);
            }

            // ---- размеры контента и прокрутка ----

            public int TotalRows {
                get { return NbtHexModel.RowCount (_byteLength); }
            }

            // Высота ВСЕГО контента (без отступов): число строк * высоту ячейки.
            public int ContentHeight {
                get { return TotalRows * _cellH; }
            }

            // Самый нижний допустимый верх окна. При окне не меньше контента — 0.
            public int MaxTopRow {
                get {
                    int max = TotalRows - VisibleRowsOrOne ();

                    return max < 0 ? 0 : max;
                }
            }

            // Новый верх окна при прокрутке: `desired` — желаемый верх, `caretRow` — строка каретки,
            // которую ОБЯЗАНО быть видно (иначе каретка уедет за пределы экрана).
            public int ClampTopRow (int desiredTopRow, int caretRow)
            {
                int top = ClampTop (desiredTopRow);
                int visible = VisibleRowsOrOne ();

                if (caretRow < top)
                    return ClampTop (caretRow);

                if (caretRow > top + visible - 1)
                    return ClampTop (caretRow - visible + 1);

                return top;
            }

            // Размер окна вью: пересчитывает VisibleRows и возвращает верх окна в допустимый диапазон
            // (высота могла стать меньше, чем раньше).
            public void SetViewport (int viewW, int viewH)
            {
                _viewW = Floor (viewW, 0);
                _viewH = Floor (viewH, 0);

                int inner = _viewH - 2 * _padding;
                if (inner < 0)
                    inner = 0;

                _visibleRows = inner / _cellH;
                _topRow = ClampTop (_topRow);
            }

            // Строка, соответствующая точке по Y (или -1: выше контента, ниже окна просмотра).
            // Строки за последней реальной строкой тоже дадут -1 — см. ByteIndexAt.
            public int RowAt (int py)
            {
                if (py < _padding)
                    return -1;

                int inner = py - _padding;
                if (inner >= VisibleRowsOrOne () * _cellH)
                    return -1;

                return _topRow + inner / _cellH;
            }

            // Байт под точкой (px, py) в координатах вью, или -1, если байта там нет (см. правило 5).
            public int ByteIndexAt (int px, int py)
            {
                if (px < HexLeft || px >= HexRight)
                    return -1;

                int row = RowAt (py);
                if (row < 0 || row >= TotalRows)
                    return -1;

                int col = (px - HexLeft) / _cellW;
                int index = NbtHexModel.PositionOf (row, col);

                return (index >= _byteLength) ? -1 : index;
            }

            private int VisibleRowsOrOne ()
            {
                return _visibleRows < 1 ? 1 : _visibleRows;
            }

            private int ClampTop (int topRow)
            {
                int max = MaxTopRow;

                return (topRow < 0) ? 0 : ((topRow > max) ? max : topRow);
            }

            private static int Floor (int value, int minimum)
            {
                return (value < minimum) ? minimum : value;
            }
        }
    }
}
