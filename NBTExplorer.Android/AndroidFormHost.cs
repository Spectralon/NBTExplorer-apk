using System;
using System.Collections.Generic;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using NBTModel.Interop;
using Substrate.Nbt;

namespace NBTExplorer.Android
{
    // Реализация 5 делегатов `NBTModel.Interop.FormRegistry` + `MessageBox` через фреймворковые
    // Android-диалоги (`Android.App.AlertDialog`, БЕЗ AndroidX — report.md §3).
    //
    // КЛЮЧЕВАЯ СХЕМА (ТЗ фазы S8, п.2/п.4): все вызовы модели (`EditNode`, `RenameNode`,
    // `CreateNode`, …) идут из РАБОЧЕГО ПОТОКА (`Task.Run` в MainActivity). Модель синхронна, а
    // диалог живёт на UI-потоке, поэтому делегат: (1) публикует `AlertDialog` через
    // `Activity.RunOnUiThread`, (2) блокирует рабочий поток на `ManualResetEventSlim` до
    // Positive/Negative/cancel/dismiss. UI-поток при этом не блокируется вообще, вложенных
    // message-loop'ов нет — ровно та же схема, что у десктопного `ShowDialog()`, но без
    // модального цикла.
    //
    // Порядок колбэков важен: исход (принято/отменено) проставляется В КЛИК-ОБРАБОТЧИКЕ ДО
    // `Dialog.Dismiss()` и ДО `mre.Set()`, а слушатели cancel/dismiss ставят флаг только если
    // исход ещё НЕ проставлен (`Gate.Settled`). Поэтому любая возможная перестановка
    // «dismiss раньше клика» даёт отказ (модель не тронута), а не ложную запись.
    //
    // ЗАЩИТА ОТ ВЗАИМОБЛОКИРОВКИ: если делегат вдруг вызовут с UI-потока, `RunOnUiThread`
    // выполнил бы сборку диалога синхронно, а блокировка на `mre` остановила бы сам UI-поток.
    // Такой вызов отсекается (`IsOnUiThread()` → false + NBTE-FAIL), а не превращается в висящее
    // приложение.
    //
    // ОТСЛЕЖИВАЕМЫЕ ДИАЛОГИ: `Abandon()` из `MainActivity.OnDestroy` гасит все незавершённые
    // ожидания — иначе рабочий поток завис бы навсегда на уничтоженном activity
    // (Android на destroy сам не вызывает наши слушатели, он лишь пишет WindowLeaked).
    internal sealed class AndroidFormHost
    {
        // id кнопки OK во фреймворковом AlertDialog (Java DialogInterface.BUTTON_POSITIVE = -1):
        // нужен, чтобы перезаписать OnClickListener кнопки ряда после Show () — см. Gate.AfterShown.
        private const int ButtonPositiveId = -1;

        private const string ButtonOk = "OK";
        private const string ButtonCancel = "Cancel";

        // Подписи кнопок подтверждения УДАЛЕНИЯ (фаза S11b) — те же литералы, что у подтверждения
        // удаления тега замены в панели поиска (`MainActivity.ConfirmReplacementDelete`, фаза
        // S9b-2b). Выбор ровно этих подписей диктуется контрактом смоука: `uiautomator dump`
        // показывает `text=` кнопки ряда, а не ресурс, поэтому подписи ОБЯЗАНЫ совпадать в двух
        // окнах. В `Resources\values\strings.xml` новых записей НЕ появилось: рядовые кнопки
        // фреймворкового `AlertDialog` задаются литералами (как `OK`/`Cancel` выше).
        private const string ButtonYes = "Yes";
        private const string ButtonNo = "No";

        // Сообщения об ошибках hex-редактирования живут в чистом слое `NbtHexModel` (фаза S10a):
        // `HexError`, `HexSizeError` — константы того же файла, их сверяет зонд `s10probe`.

        // Типы ввода EditText (`Android.Text.InputTypes`), выбранные по типу тега.
        // СВОЙСТВО `TextView.InputType` в привязке Mono.Android 34 имеет тип enum
        // `Android.Text.InputTypes`, а НЕ int: `edit.InputType = (int) …` даёт CS0266
        // («Cannot implicitly convert type 'int' to 'Android.Text.InputTypes'») — константы
        // объявлены сразу в типе enum.
        private const InputTypes InputText = InputTypes.ClassText;
        private const InputTypes InputNumber = InputTypes.ClassNumber | InputTypes.NumberFlagSigned;
        private const InputTypes InputDecimal = InputTypes.ClassNumber | InputTypes.NumberFlagSigned | InputTypes.NumberFlagDecimal;
        private const InputTypes InputMultiline = InputTypes.ClassText | InputTypes.TextFlagMultiLine;

        private readonly MainActivity _owner;
        private readonly int _dp;
        private readonly List<Gate> _gates = new List<Gate> ();

        // ---- публичная информация для MainActivity (нужна для логов NBTE-*) ----

        // Исход последнего делегатного вызова: ok | cancel | fail. MainActivity использует его,
        // чтобы различить `result=cancel` (пользователь отменил) и `result=fail` (отказ модели),
        // потому что сама модель возвращает просто false в обоих случаях.
        public string LastOutcome { get; private set; }

        // Имя, которое модель переименовывает, и новое имя (для NBTE-RENAME old/new: у
        // `NbtFileDataNode` имя узла и имя корневого compound — разные вещи, report.md §6).
        public string LastRenameFrom { get; private set; }
        public string LastRenameTo { get; private set; }

        // Имя созданного тега (для NBTE-CREATE name=…; у детей TAG_List имени нет — там имя берётся
        // из последнего ребёнка узла).
        public string LastCreatedName { get; private set; }

        // ФАКТИЧЕСКИЙ тип тега, созданного формой (`NBTE-CREATE actual=…`). Поле нужно потому, что
        // десктопная фабрика тегов умеет подменить тип: для `TAG_Short_Array` она возвращает
        // `TagNodeByte` (перенесённый дефект — `NbtEditLogic.CreateTag`), и по одному `tagtype=`
        // лог утверждал бы на устройстве то, чего в файле нет (поймано смоком S8, report.md §6).
        public string LastCreatedTagType { get; private set; }

        // Последнее сообщение валидации, показанное формой (для `NBTE-EDIT … error=…`, где модель
        // возвращает просто false и текстовая причина иначе терялась бы).
        public string LastFormError { get; private set; }

        public void ResetOutcome ()
        {
            LastOutcome = "cancel";
            LastFormError = null;

            // old/new у rename и name/actual у create читаются ПОСЛЕ вызова модели; без сброса
            // неудачная операция могла бы напечатать поля из ПРЕДЫДУЩЕЙ операции (тот же класс
            // вранья лога, что и `display=`, снятый до правки).
            LastRenameFrom = null;
            LastRenameTo = null;
            LastCreatedName = null;
            LastCreatedTagType = null;
        }

        // ============================================================
        //  РЕЖИМ АВТО-ОТВЕТА (отладочный extra `nbte-act`)
        // ============================================================
        //
        // Нужен, чтобы прогнать ПОЛНЫЙ путь редактирования на устройстве без тапов по диалогам.
        // Когда ответ задан, диалог НЕ показывается: вместо него делегат берёт значение из
        // `AutoReply`. Всё остальное — гейтинг возможностей модели, вызов делегата самой моделью,
        // мутация тега, печатаемые строки NBTE-* — идентичны интерактивному режиму.
        //
        // Повторный показ формы при ошибке в этом режиме невозможен (ответ тот же), поэтому
        // ошибка валидации завершает операцию отказом: `LastOutcome = "fail"` + `LastFormError`,
        // и вызывающий код печатает это в `error=` (в интерактивном режиме на том же месте
        // показывается AlertDialog и форма открывается заново — как на десктопе).

        public sealed class AutoReply
        {
            // Скалярное/строковое значение правки, HEX-текст массива, новое имя (rename/create) —
            // один канал `Text` на все «текстовые» поля.
            public string Text;

            // Поле размера в форме создания (только для `IsSizedType`).
            public string Size = "0";

            // Выбранный тип тега для `PickTagType`.
            public TagType Type = TagType.TAG_END;
            public bool HasType;
        }

        private enum AutoChannel
        {
            Text,
            Size,
        }

        private AutoReply _auto;

        public bool AutoMode {
            get { return _auto != null; }
        }

        // ---- фаза S11a: авто-ответ на ПОДТВЕРЖДЕНИЕ действия при несохранённых изменениях ----
        //
        // Отдельное поле рядом с `SetAutoReply`/`ClearAutoReply`, а НЕ поле внутри `AutoReply`:
        // `AutoReply` создаётся заново под каждую операцию скриптового входа (`edit:`, `create:`…),
        // а ответ на подтверждение задаётся ОДНИМ отладочным extra на весь запуск
        // (`nbte-confirm=deny`) и обязан переживать все операции прогона. Значение по умолчанию —
        // «подтверждаем»: иначе все существующие скриптовые сценарии (S8/S9/S10), где документ после
        // правки грязный, встали бы на диалоге подтверждения.
        //
        // `ClearAutoReply ()` это поле НЕ сбрасывает: оно принадлежит запуску activity, а не одной
        // операции (сброс делает `Register ()`, который вызывается в `OnCreate` каждого экземпляра).
        private bool _confirmAllow = true;

        public bool ConfirmAllow {
            get { return _confirmAllow; }
        }

        public void SetConfirmReply (bool allow)
        {
            _confirmAllow = allow;
        }

        // ---- фаза S11b: авто-ответ на ПОДТВЕРЖДЕНИЕ УДАЛЕНИЯ ----
        //
        // Тот же приём, что у `_confirmAllow`: отдельное поле уровня запуска activity, а не поля
        // `AutoReply` (его пересоздают под каждую операцию), задаётся ОДНИМ отладочным extra
        // (`nbte-delconfirm=deny`) и переживает все операции прогона. По умолчанию — «подтверждаем»:
        // иначе существующие скриптовые сценарии S8/S9 (где `delete:` идёт в прогоне) встали бы на
        // новом окне. Скриптовый одиночный `delete:<путь>` подтверждение НЕ показывает вообще (это
        // атомарная операция S8), поэтому флаг относится к панели действий и `deleteselected`.
        //
        // `ClearAutoReply ()` это поле НЕ сбрасывает: сброс делает `Register ()`.
        private bool _deleteAllow = true;

        public bool DeleteAllow {
            get { return _deleteAllow; }
        }

        public void SetDeleteReply (bool allow)
        {
            _deleteAllow = allow;
        }

        public void SetAutoReply (AutoReply reply)
        {
            _auto = reply;
        }

        public void ClearAutoReply ()
        {
            _auto = null;
        }

        public AndroidFormHost (MainActivity owner)
        {
            _owner = owner;

            float density = 1f;
            try {
                if (owner != null && owner.Resources != null && owner.Resources.DisplayMetrics != null)
                    density = owner.Resources.DisplayMetrics.Density;
            } catch (Exception) {
                // плотность не получена — остаётся 1f (все размеры в dp становятся px 1:1)
            }

            _dp = (int) (Math.Max (density, 1f) + 0.5f);
        }

        // Назначение делегатов модели. Вызывается ОДИН раз в `OnCreate` до любого открытия
        // документа (иначе `RegionFileDataNode.ExpandCore` не сможет сообщить о битом region'е,
        // а rename не пройдёт гейтинг `FormRegistry.EditString != null` — TagDataNode.cs:258).
        // Переназначение НЕ снимается в OnDestroy: `FormRegistry` — статический реестр процесса,
        // и новый экземпляр activity сразу назначает свой хост (старый бы затёр его при Unregister).
        public void Register ()
        {
            // фаза S11a: новый экземпляр activity начинает с «подтверждаем» (extra `nbte-confirm=deny`
            // будет прочитан вызывающей стороной СРАЗУ после Register и переставит флаг, если задан).
            // фаза S11b: то же правило для подтверждения удаления (extra `nbte-delconfirm=deny`).
            _confirmAllow = true;
            _deleteAllow = true;

            FormRegistry.EditString = EditStringHandler;
            FormRegistry.RenameTag = RenameTagHandler;
            FormRegistry.EditTagScalar = EditTagScalarHandler;
            FormRegistry.EditByteArray = EditByteArrayHandler;
            FormRegistry.CreateNode = CreateNodeHandler;

            FormRegistry.MessageBox = MessageBoxHandler;
        }

        // ============================================================
        //  Реализация делегатов FormRegistry
        // ============================================================

        // Правка TAG_String (путь `TagDataNode.EditStringValue`, TagDataNode.cs:330-341) И —
        // через `RenameTag` — переименование корневого compound файла (NbtFileDataNode.cs:156-173).
        private bool EditStringHandler (StringFormData data)
        {
            if (data == null) {
                LastOutcome = "fail";
                return false;
            }

            string initial = data.Value ?? "";
            string text;
            if (!PromptText ("Edit string value", null, initial, InputMultiline, AutoChannel.Text, out text))
                return false;

            // Перенос десктопной `EditString.cs:38-42` ОДИН В ОДИН: значение сохраняется через
            // `Text.Trim()` — ведущие и замыкающие пробелы в TAG_String теряются (легаси-особенность,
            // в десктопе не чинится; фиксация — report.md §6).
            // Поле `AllowEmpty` на этом пути десктопом не используется (EditString пустое значение
            // не отвергает — так можно очистить тег), поэтому и здесь пусто разрешено.
            data.Value = (text ?? "").Trim ();
            LastOutcome = "ok";
            return true;
        }

        // Переименование тега (`TagDataNode.RenameNode`, TagDataNode.cs:256-271).
        private bool RenameTagHandler (RestrictedStringFormData data)
        {
            if (data == null) {
                LastOutcome = "fail";
                return false;
            }

            // DTO мутируется делегатом на месте (report.md §6), поэтому исходное имя фиксируется
            // ДО первого показа формы. Модель кладёт в `Value` ТЕКУЩЕЕ имя, а в `RestrictedValues` —
            // все занятые имена контейнера, включая это же текущее (TagDataNode.cs:259-260).
            string original = data.Value ?? "";
            LastRenameFrom = original;
            LastRenameTo = null;

            while (true) {
                string text;
                if (!PromptText ("Rename tag", "Current name: " + original, original, InputText, AutoChannel.Text, out text))
                    return false;

                string trimmed, error;
                if (!NbtEditLogic.ValidateRenamedName (text, original, data.RestrictedValues, data.AllowEmpty, out trimmed, out error)) {
                    LastFormError = error;

                    // в режиме авто-ответа повторный показ формы бессилен (ответ тот же) — отказ
                    if (!AllowFormRetry ())
                        return false;

                    ShowNotice (error);
                    continue;
                }

                // Перенос `FormHandlers.cs:43`: десктоп требует `form.IsModified`, то есть rename
                // с прежним именем возвращает false и модель ничего не делает.
                if (trimmed == original) {
                    LastOutcome = "cancel";
                    return false;
                }

                data.Value = trimmed;
                LastRenameTo = trimmed;
                LastOutcome = "ok";
                return true;
            }
        }

        // Скалярная правка значения: тег мутируется НА МЕСТЕ (TagDataNode.cs:319-328), модель после
        // `true` только поднимает IsDataModified.
        private bool EditTagScalarHandler (TagScalarFormData data)
        {
            if (data == null || data.Tag == null) {
                LastOutcome = "fail";
                return false;
            }

            TagType type = data.Tag.GetTagType ();
            string initial = TagText (data.Tag);
            string error;

            while (true) {
                string text;
                if (!PromptText ("Edit " + type, "Tag: " + type, initial, InputTypeFor (type), AutoChannel.Text, out text))
                    return false;

                if (NbtEditLogic.TryParseScalar (data.Tag, text, out error)) {
                    LastOutcome = "ok";
                    return true;
                }

                LastFormError = string.IsNullOrEmpty (error) ? NbtEditLogic.ErrorFormat : error;

                if (!AllowFormRetry ())
                    return false;

                // Как на десктопе (EditValue.cs:77-84): показать ошибку и СНОВА открыть форму;
                // в форме остаётся то, что ввёл пользователь.
                ShowNotice (LastFormError);
                initial = text;
            }
        }

        // Массивные теги (TAG_Byte_Array / TAG_Short_Array / TAG_Int_Array / TAG_Long_Array).
        //
        // ФАЗА S10b: интерактивный режим ведёт СОБСТВЕННЫЙ `HexView` (фреймворковый `Android.Views.View`,
        // БЕЗ AndroidX/`EditText`/`RecyclerView`) поверх чистого слоя `NbtHexModel` (документ + метрики
        // сетки). Правка — прямая, на уровне байта: каретка, выделение, недождданный разряд,
        // insert-vs-overwrite; состояние для логов и для статуса диалога берётся из того же документа.
        //
        // АВТО-РЕЖИМ (`nbte-act`) ОСТАЁТСЯ ТЕКСТОВЫМ: скриптовый вход проверен на устройстве фазой S10a
        // (тапы по диалогу в скриптовом прогоне невозможны), и его поведение — те же сообщения, те же
        // ветки `AllowFormRetry`/`LastOutcome`, та же валидация — менять нельзя.
        //
        // РАЗМЕР может меняться: легаси `EditByteHexValue` (TagDataNode.cs:343-364) присваивает
        // `data.Data` целиком, в том числе с другой длиной; для `per` = 2/4/8 модель молча отрезает
        // неполный «хвост» (TagDataNode.cs:383/413/447), поэтому кратность проверяется ДО присваивания.
        private bool EditByteArrayHandler (ByteArrayFormData data)
        {
            if (data == null) {
                LastOutcome = "fail";

                // О DTO неизвестно ничего: печатаются значения пустого документа по умолчанию
                // (0 байт, размер элемента 1 — то же нормализующее правило, что ниже).
                LogHexForm (null, new NbtHexModel.HexDocument (null, 1), "fail");
                return false;
            }

            int per = NbtHexModel.NormalizeElementSize (data.BytesPerElement);
            NbtHexModel.HexDocument doc = new NbtHexModel.HexDocument (data.Data, per);

            if (data.Data == null) {
                LastOutcome = "fail";
                LogHexForm (data.NodeName, doc, "fail");
                return false;
            }

            // ---------------- АВТО-РЕЖИМ: ТЕКСТОВЫЙ путь (проверен смоком S10a) ----------------
            if (_auto != null)
                return EditBytesTextPath (data, doc, per);

            // ---------------- ИНТЕРАКТИВ: собственный View ----------------
            //
            // ПОТОК: `doc` мутируется с UI-потока (тапы по сетке и кнопкам диалога), а РАБОЧИЙ поток
            // в это время стоит на `Gate.Waiter` внутри `RunDialog`. Happens-Before даёт сам гейт:
            // `Accept`/`Cancel` пишут исход под `lock (g)` и затем `Waiter.Set ()`, а рабочий поток
            // читает документ уже ПОСЛЕ `Waiter.Wait ()` — то есть все правки видны и упорядочены.
            // `doc` — отдельный объект, НЕ `DataNode`, поэтому модель (`data.Data`) по-прежнему
            // мутируется только рабочим потоком и только после закрытия диалога.
            string nodeName = string.IsNullOrEmpty (data.NodeName) ? "tag" : data.NodeName;
            string title = "Edit bytes: " + nodeName;

            bool accepted;
            if (!PromptHexEditor (title, doc, out accepted)) {
                // диалог вообще не показался (activity мертва либо вызов с UI-потока) — тот же
                // отказ, что у остальных делегатов: модель не тронута, HEX-строка с result=fail
                LogHexForm (data.NodeName, doc, "fail");
                return false;
            }

            if (!accepted) {
                // пользователь закрыл окно (Cancel / «назад» / `Abandon()` из OnDestroy):
                // каретка и выделение остаются такими, как их оставил пользователь
                LogHexForm (data.NodeName, doc, "cancel");
                return false;
            }

            data.Data = doc.ToArray ();
            LastOutcome = "ok";

            // РЕАЛЬНЫЕ `caret=`/`sel=` из документа на момент закрытия (см. LogHexForm)
            LogHexForm (data.NodeName, doc, "ok");
            return true;
        }

        // ТЕКСТОВЫЙ путь правки массивного тега: многострочный EditText с каноничным hex-текстом.
        // Используется ТОЛЬКО в режиме авто-ответа (`nbte-act`) — поведение, сообщения и ветки
        // фазы S8/S10a сохранены один-в-один, потому что на них завязан смоук скриптового входа.
        private bool EditBytesTextPath (ByteArrayFormData data, NbtHexModel.HexDocument doc, int per)
        {
            // ДОКУМЕНТ ПОЗИЦИОНИРУЕТСЯ В КОНЕЦ: у текстового пути каретки нет, и именно так
            // обеспечиваются честные `caret=` = Length и `sel=` = 0 на ВСЕХ ветках завершения
            // текстового пути (ok — после ReplaceAll, cancel/fail — без правки).
            doc.SetCaret (doc.Length);

            string text = NbtHexModel.FormatHex (data.Data);

            string message = "Bytes of " + (string.IsNullOrEmpty (data.NodeName) ? "tag" : data.NodeName) +
                             " (" + data.Data.Length + " bytes, " + per + " byte(s) per element)." +
                             " Edit hex pairs separated by spaces; you may add or remove bytes.";

            while (true) {
                string input;
                if (!PromptText ("Edit bytes", message, text, InputMultiline, AutoChannel.Text, out input)) {
                    // пользователь отменил форму (Cancel / «назад» / `Abandon()` из OnDestroy)
                    LogHexForm (data.NodeName, doc, "cancel");
                    return false;
                }

                byte[] parsed;
                string error;
                if (!NbtHexModel.TryParseHexPairs (input, out parsed, out error)) {
                    LastFormError = error;

                    if (!AllowFormRetry ()) {
                        LogHexForm (data.NodeName, doc, "fail");
                        return false;
                    }

                    ShowNotice (error);
                    continue;
                }

                // Для элементов из 2/4/8 байт модель присваивает `new T[data.Length / per]`, то есть
                // «хвост» из неполного элемента молча отбрасывается (TagDataNode.cs:383/413/447).
                // Количество байт может меняться — но только кратно размеру элемента, иначе данные
                // уехали бы тихо.
                if (per > 1 && !NbtHexModel.ValidateElementSize (parsed.Length, per)) {
                    LastFormError = NbtHexModel.HexSizeError;

                    if (!AllowFormRetry ()) {
                        LogHexForm (data.NodeName, doc, "fail");
                        return false;
                    }

                    ShowNotice (NbtHexModel.HexSizeError);
                    continue;
                }

                // ДОКУМЕНТ — единственный источник состояния на момент закрытия формы: после
                // полной замены он и даёт числа для `bytes=`/`caret=`/`sel=` (см. LogHexForm).
                doc.ReplaceAll (parsed);

                data.Data = parsed;
                LastOutcome = "ok";
                LogHexForm (data.NodeName, doc, "ok");
                return true;
            }
        }

        // РОВНО ОДНА печатаемая строка HEX-формата на завершение формы (печататель и эталонный
        // регэксп — `NbtProbeLog.Hex`/`NbtProbeLog.HexRx`; формат описан в том же файле).
        //
        // `caret=`/`sel=` — честное состояние hex-документа на момент закрытия: в ИНТЕРАКТИВНОМ пути
        // (собственный `View`, фаза S10b) это РЕАЛЬНЫЕ каретка и длина выделения, оставленные
        // пользовательским жестом/клавишами; в ТЕКСТОВОМ пути (авто-режим `nbte-act`) каретки нет
        // вовсе, поэтому `caret=` = `bytes=` (конец документа), `sel=` = 0 — их обеспечивает
        // `doc.SetCaret (doc.Length)` + `HexDocument.ReplaceAll`. Формат и регэксп при этом ОДИН.
        private static void LogHexForm (string nodeName, NbtHexModel.HexDocument doc, string result)
        {
            NbtProbeLog.Hex (nodeName, doc.Length, doc.BytesPerElement, doc.Caret, doc.SelectionLength, result);
        }

        // Форма создания тега: имя (+ размер для массивных типов). Список типов показывает
        // `PickTagType` (см. пояснение в MainActivity: DTO `CreateTagFormData` не содержит
        // узла-родителя, поэтому фильтровать типы по `DataNode.CanCreateTag` изнутри делегата
        // невозможно — выбор типа делает вызывающая сторона ДО model.CreateNode(type)).
        private bool CreateNodeHandler (CreateTagFormData data)
        {
            if (data == null) {
                LastOutcome = "fail";
                return false;
            }

            bool sized = NbtEditLogic.IsSizedType (data.TagType);
            string nameText = "";
            string sizeText = "";

            while (true) {
                string name, sizeTextNow;
                if (!PromptCreateForm ("Create " + data.TagType, data.HasName, sized, nameText, sizeText, out name, out sizeTextNow))
                    return false;

                sizeText = sizeTextNow ?? "";

                string trimmedName = null;
                if (data.HasName) {
                    string error;
                    if (!NbtEditLogic.ValidateNewName (name, data.RestrictedNames, out trimmedName, out error)) {
                        LastFormError = error;

                        if (!AllowFormRetry ())
                            return false;

                        ShowNotice (error);
                        continue;
                    }

                    nameText = trimmedName;
                }

                int size = 0;
                if (sized && !NbtEditLogic.TryParseSize (sizeText, out size)) {
                    LastFormError = NbtEditLogic.ErrorSize;

                    if (!AllowFormRetry ())
                        return false;

                    ShowNotice (NbtEditLogic.ErrorSize);
                    continue;
                }

                data.TagNode = NbtEditLogic.CreateTag (data.TagType, size);
                data.TagName = trimmedName;
                LastCreatedName = trimmedName;

                // ФАКТИЧЕСКИЙ тип тега, а не запрошенный: фабрика `CreateTag` для
                // `TAG_Short_Array` возвращает `TagNodeByte` (десктопный дефект), и `NBTE-CREATE`
                // обязан это показывать полем `actual=`.
                LastCreatedTagType = (data.TagNode != null)
                    ? data.TagNode.GetTagType ().ToString ()
                    : data.TagType.ToString ();

                LastOutcome = "ok";
                return true;
            }
        }

        // `FormRegistry.MessageBox` — вызывается, в частности, из `RegionFileDataNode.ExpandCore`
        // (RegionFileDataNode.cs:91-94) при битом region-файле. Toast, а не AlertDialog: вызов мог
        // прийти и с UI-потока (Expand/Collapse), а рабочий поток блокировать нечем.
        private void MessageBoxHandler (string message)
        {
            // тот же non-blocking Toast, что и заметка валидации в hex-диалоге (см. `ToastNote`):
            // блокирующий диалог здесь невозможен — вызов мог прийти и с UI-потока (Expand/Collapse),
            // а рабочий поток на этом пути вообще не заблокирован
            ToastNote (message);
        }

        // ============================================================
        //  Выбор типа тега (делает MainActivity ДО model.CreateNode(type))
        // ============================================================

        // Показывает список типов, разрешённых Узлом-родителем (`DataNode.CanCreateTag`), значения
        // TagType как есть; TAG_END в список не попадает — список строит вызывающая сторона.
        public bool PickTagType (IList<TagType> allowed, out TagType chosen)
        {
            chosen = TagType.TAG_END;

            if (allowed == null || allowed.Count == 0) {
                LastOutcome = "fail";
                LastFormError = "no creatable tag types for this node";
                return false;
            }

            // режим авто-ответа: тип приходит из extra `nbte-act create:…`, диалог не показывается;
            // проверка «тип разрешён этим узлом» выполняется так же, как в интерактивном режиме
            if (_auto != null) {
                if (!_auto.HasType) {
                    LastOutcome = "fail";
                    LastFormError = "no tag type in auto reply";
                    return false;
                }

                if (!allowed.Contains (_auto.Type)) {
                    LastOutcome = "fail";
                    LastFormError = "type " + _auto.Type + " not creatable here";
                    return false;
                }

                chosen = _auto.Type;
                LastOutcome = "ok";
                return true;
            }

            string[] labels = new string[allowed.Count];
            for (int i = 0; i < allowed.Count; i++)
                labels[i] = allowed[i].ToString ();

            Gate g = new Gate ();
            int outcome = RunDialog (g, delegate {
                AlertDialog.Builder builder = new AlertDialog.Builder (_owner);
                builder.SetTitle ("Create tag: choose type");
                builder.SetItems (labels, delegate (object sender, DialogClickEventArgs e) {
                    g.PickedIndex = e.Which;
                    Accept (g, null, null);
                });
                builder.SetNegativeButton (ButtonCancel, delegate { Cancel (g); });
                builder.SetOnCancelListener (new CancelWatcher (g));
                builder.SetOnDismissListener (new DismissWatcher (g));
                return builder;
            });

            if (outcome != 1 || g.PickedIndex < 0 || g.PickedIndex >= allowed.Count)
                return false;

            chosen = allowed[g.PickedIndex];
            return true;
        }

        // ============================================================
        //  Блокирующий показ фреймворкового диалога из рабочего потока
        // ============================================================

        private sealed class Gate
        {
            public readonly ManualResetEventSlim Waiter = new ManualResetEventSlim (false);

            public AlertDialog Dialog;

            public string Title;
            public string Message;

            public int PickedIndex = -1;

            public bool Settled;
            public bool Accepted;
            public string Value;
            public string SecondValue;

            // Хук, выполняемый на UI-потоке СРАЗУ после `dialog.Show ()` — в том же posted-действии,
            // что и сам показ. Нужен hex-диалогу, чтобы перезаписать OnClickListener кнопки OK:
            // фреймворковый ButtonHandler у AlertDialog снимает окно после ЛЮБОГО клика по кнопке
            // ряда, а при отказе валидации окно обязано остаться открытым (повтор — путь десктопной
            // формы). Момент выбора безопасен: Show () только публикует окно, а ввод придёт в Looper
            // уже после того, как это действие (вместе с хуком) выполнится.
            public Action<AlertDialog> AfterShown;
        }

        // 1 = принято (OK / пункт списка), 0 = отменено (Cancel/back/off/touch-outside),
        // -1 = диалог вообще не показан (activity мертва либо вызов с UI-потока).
        private int RunDialog (Gate g, Func<AlertDialog.Builder> build)
        {
            LastOutcome = "cancel";

            if (_owner == null)
                return -1;

            if (IsActivityDead ()) {
                LastOutcome = "fail";
                return -1;
            }

            if (IsOnUiThread ()) {
                // Взаимоблокировка: рабочий поток = UI-поток, а `mre.Wait()` остановил бы Looper.
                LastOutcome = "fail";
                NbtProbeLog.Failure ("form-dialog", "FormRegistry delegate called on UI thread");
                return -1;
            }

            Track (g);

            try {
                try {
                    _owner.RunOnUiThread (delegate {
                        if (IsActivityDead ()) {
                            Cancel (g);
                            return;
                        }

                        AlertDialog.Builder builder = null;
                        try {
                            builder = build ();
                        } catch (Exception e) {
                            NbtProbeLog.Failure ("form-dialog", "build: " + e.GetType ().Name + ": " + e.Message);
                        }

                        if (builder == null) {
                            Cancel (g);
                            return;
                        }

                        AlertDialog dialog = builder.Create ();
                        g.Dialog = dialog;

                        try {
                            dialog.Show ();
                        } catch (Exception e) {
                            g.Dialog = null;
                            NbtProbeLog.Failure ("form-dialog", "show: " + e.GetType ().Name + ": " + e.Message);
                            Cancel (g);
                            return;
                        }

                        // хук после показа (см. Gate.AfterShown); его сбой диалог НЕ отменяет: исход
                        // всё равно проставят штатные обработчики кнопки, «назад» и закрытия
                        if (g.AfterShown != null) {
                            try {
                                g.AfterShown (dialog);
                            } catch (Exception e) {
                                NbtProbeLog.Failure ("form-dialog", "after-show: " + e.GetType ().Name + ": " + e.Message);
                            }
                        }
                    });
                } catch (Exception e) {
                    NbtProbeLog.Failure ("form-dialog", "post: " + e.GetType ().Name + ": " + e.Message);
                    Cancel (g);
                }

                g.Waiter.Wait ();

                LastOutcome = g.Accepted ? "ok" : "cancel";
                return g.Accepted ? 1 : 0;
            } finally {
                Untrack (g);

                try {
                    g.Waiter.Dispose ();
                } catch (Exception) {
                    // gate уже мог быть снят из Abandon() — ничего не делаем
                }
            }
        }

        private bool PromptText (string title, string message, string initial, InputTypes inputType, AutoChannel channel, out string value)
        {
            value = null;

            if (_auto != null) {
                value = AutoTextFor (channel);
                LastOutcome = "ok";
                return true;
            }

            Gate g = new Gate ();
            g.Title = title;
            g.Message = message;

            int outcome = RunDialog (g, delegate {
                EditText edit = NewEdit (initial, inputType);
                return TextBuilder (g, edit);
            });

            value = g.Value;
            return outcome == 1;
        }

        // Значение для авто-ответа по каналу. `null` трактуется как пустая строка — пустой ответ
        // легален (именно так чистят TAG_String), а «нет ответа» задаётся отсутствием AutoReply.
        private string AutoTextFor (AutoChannel channel)
        {
            if (channel == AutoChannel.Size)
                return (_auto != null && _auto.Size != null) ? _auto.Size : "0";

            return (_auto != null && _auto.Text != null) ? _auto.Text : "";
        }

        // Повторный показ формы допустим только в интерактивном режиме.
        private bool AllowFormRetry ()
        {
            if (_auto == null)
                return true;

            LastOutcome = "fail";
            return false;
        }

        // Форма создания: имя + размер (размер активен только для `IsSizedType`, как `SetSizeBoxState`
        // в CreateNode.cs:46-56).
        private bool PromptCreateForm (string title, bool hasName, bool sized, string name, string size, out string nameOut, out string sizeOut)
        {
            nameOut = null;
            sizeOut = null;

            if (_auto != null) {
                nameOut = AutoTextFor (AutoChannel.Text);
                sizeOut = AutoTextFor (AutoChannel.Size);
                LastOutcome = "ok";
                return true;
            }

            Gate g = new Gate ();
            g.Title = title;

            int outcome = RunDialog (g, delegate {
                LinearLayout column = new LinearLayout (_owner);
                column.Orientation = Orientation.Vertical;

                EditText nameEdit = NewEdit (name, InputText);
                nameEdit.Enabled = hasName;

                EditText sizeEdit = NewEdit (size, InputNumber);
                sizeEdit.Enabled = sized;

                AddLabeled (column, "Name", nameEdit);
                AddLabeled (column, "Size (bytes/elements)", sizeEdit);

                ScrollView scroll = new ScrollView (_owner);
                scroll.SetPadding (16 * _dp, 6 * _dp, 16 * _dp, 6 * _dp);
                column.LayoutParameters = new ViewGroup.LayoutParams (ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
                scroll.AddView (column);

                AlertDialog.Builder builder = new AlertDialog.Builder (_owner);
                if (!string.IsNullOrEmpty (g.Title))
                    builder.SetTitle (g.Title);
                if (!string.IsNullOrEmpty (g.Message))
                    builder.SetMessage (g.Message);
                builder.SetView (scroll);
                builder.SetNegativeButton (ButtonCancel, delegate { Cancel (g); });
                builder.SetPositiveButton (ButtonOk, delegate { Accept (g, nameEdit, sizeEdit); });
                builder.SetOnCancelListener (new CancelWatcher (g));
                builder.SetOnDismissListener (new DismissWatcher (g));
                return builder;
            });

            nameOut = g.Value;
            sizeOut = g.SecondValue;
            return outcome == 1;
        }

        private AlertDialog.Builder TextBuilder (Gate g, EditText edit)
        {
            ScrollView scroll = new ScrollView (_owner);
            scroll.SetPadding (16 * _dp, 6 * _dp, 16 * _dp, 6 * _dp);
            edit.LayoutParameters = new ViewGroup.LayoutParams (ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            scroll.AddView (edit);

            AlertDialog.Builder builder = new AlertDialog.Builder (_owner);
            if (!string.IsNullOrEmpty (g.Title))
                builder.SetTitle (g.Title);
            if (!string.IsNullOrEmpty (g.Message))
                builder.SetMessage (g.Message);
            builder.SetView (scroll);
            builder.SetNegativeButton (ButtonCancel, delegate { Cancel (g); });
            builder.SetPositiveButton (ButtonOk, delegate { Accept (g, edit, null); });
            builder.SetOnCancelListener (new CancelWatcher (g));
            builder.SetOnDismissListener (new DismissWatcher (g));
            return builder;
        }

        // ============================================================
        //  Hex-редактор массивного тега (фаза S10b): собственный View
        // ============================================================
        //
        // Диалог построен на ТОЙ ЖЕ блокирующей машинерии, что и остальные формы (`RunDialog` +
        // `Gate` + `RunOnUiThread` + guard `IsOnUiThread` + `Abandon()`): рабочий поток стоит на
        // гейте, UI-поток крутит Looper и обрабатывает тапы по сетке и кнопкам.
        //
        // ФАЗА S18 — ПЕРЕКЛЮЧАТЕЛЬ Text View / Hex View (паритет десктопа `EditHex.cs`: форма
        // `HexEditor` = TabControl с вкладками `Text View` (TabIndex 1) и `Hex View` (TabIndex 0)):
        // кнопка-переключатель с меняющимся label (`hex_textview` = `Text view` ↔ `hex_hexview` =
        // `Hex view`; label = вид, на который ПЕРЕКЛЮЧАЕМСЯ, т.е. зависит от АКТИВНОГО вида) и
        // второй вид — многострочный `EditText` (Monospace). Синхронизация при переключении:
        // hex→text = `NbtHexModel.RawToText` (байты текущего doc); text→hex =
        // `NbtHexModel.TextToRaw` (текст EditText) → `doc.ReplaceAll` (каретка в конец — та же
        // семантика, что у текстового пути S8). В текстовом режиме hex-клавиатура СКРЫТА (она
        // act-on-hex); в hex-режиме текстовый EditText скрыт. `OK`/`AcceptHexEdit`: данные = raw
        // АКТИВНОГО вида (text-режим: `TextToRaw` текста; дополнительной валидации НЕТ — паритет
        // десктопа: не разобранное → нули своего размера). Формат печатаемой HEX-строки лога НЕ
        // меняется (печататель — по-прежнему `NbtProbeLog`, S18 новых форматов строк не вводила).
        //
        // СОСТОЯНИЕ ПРАВКИ — ОДИН ОБЪЕКТ: `NbtHexModel.HexDocument`, переданный из делегата. Диалог
        // ничего не «возвращает текстом»; `HexView` мутирует документ с UI-потока, а рабочий поток
        // читает его только после снятия гейта (`Accept`/`Cancel` пишут исход под `lock (g)` и затем
        // `Waiter.Set ()`, рабочий поток продолжает работу после `Waiter.Wait ()`) — это и есть
        // happens-before для всех правок. Документ НЕ является `DataNode`, поэтому модель
        // (`data.Data`) по-прежнему мутируется только рабочим потоком.
        private bool PromptHexEditor (string title, NbtHexModel.HexDocument doc, out bool accepted)
        {
            accepted = false;

            // виджеты создаются на UI-потоке внутри build(); замыкания ссылаются на них через эти
            // переменные, поэтому вне build() они обязаны остаться непрочитанными
            TextView status = null;
            HexView view = null;
            EditText textView = null;          // S18: Text view (десктопный TabControl `Text View`)
            ScrollView textScroll = null;      // S18: контейнер Text view (скролл)
            Button toggle = null;              // S18: переключатель видов
            LinearLayout keyboard = null;      // S18: hex-клавиатура (ряд навигации + ряды разрядов)
            bool textMode = false;             // S18: активный вид (false = Hex view)

            Gate g = new Gate ();
            g.Title = title;

            int outcome = RunDialog (g, delegate {
                status = new TextView (_owner);
                status.SetTextSize (ComplexUnitType.Sp, 11f);
                status.SetSingleLine (false);

                view = new HexView (_owner, doc);

                // статус диалога — тот же формат, что сверяет смоук (`uiautomator dump`), и те же
                // числа, что потом уходят в HEX-строку: расхождение возможно только через слой
                view.StateChanged += delegate { status.Text = NbtHexModel.FormatStatus (doc); };
                status.Text = NbtHexModel.FormatStatus (doc);

                // S18: Text view — многострочный `EditText` с Monospace (паритет десктопной
                // вкладок `Text View`); канонический текст заполняется при переключении hex→text,
                // начальное состояние — активен Hex view (видим `HexView`, клавиатура видна).
                textView = new EditText (_owner);
                textView.InputType = InputMultiline;
                textView.Typeface = Typeface.Monospace;
                textView.SetTextSize (ComplexUnitType.Sp, 12f);
                textView.Gravity = GravityFlags.Top | GravityFlags.Start;
                textView.Visibility = ViewStates.Gone;

                // S18: переключатель видов — компактный стиль `MakeHexButton` (11 sp, `SetMinWidth
                // (0)`, отступ 2 dp), label = вид, на который переключаемся: при активном Hex view
                // кнопка зовётся `Text view`, при активном Text view — `Hex view` (контракт
                // смоука `text=`; подписи — ресурсы `hex_textview`/`hex_hexview`).
                toggle = new Button (_owner);
                toggle.Text = _owner.GetString (Resource.String.hex_textview);
                toggle.SetTextSize (ComplexUnitType.Sp, 11f);
                toggle.SetSingleLine (true);
                toggle.SetMinWidth (0);
                toggle.SetPadding (2 * _dp, toggle.PaddingTop, 2 * _dp, toggle.PaddingBottom);
                toggle.Click += delegate {
                    textMode = !textMode;

                    if (textMode) {
                        // hex→text: канонический десятичный текст из байтов ТЕКУЩЕГО документа
                        textView.Text = NbtHexModel.RawToText (doc.ToArray (), doc.BytesPerElement);
                        toggle.Text = _owner.GetString (Resource.String.hex_hexview);
                    } else {
                        // text→hex: разбор текста; не разобранное → нули своего размера (паритет
                        // десктопа); `ReplaceAll` ставит каретку в конец результата — та же
                        // семантика, что у текстового пути S8 (`caret=` у HEX-строки честный)
                        doc.ReplaceAll (NbtHexModel.TextToRaw (textView.Text, doc.BytesPerElement));
                        toggle.Text = _owner.GetString (Resource.String.hex_textview);
                        status.Text = NbtHexModel.FormatStatus (doc);
                        view.Invalidate ();
                    }

                    // В текстовом режиме hex-клавиатура СКРЫТА (она act-on-hex); в hex-режиме
                    // текстовый EditText скрыт. ВАЖНО (смоук-баг S18): переключатьvidимость САМОГО
                    // `textView` — его начальное состояние Gone (L936), а видимости родителя
                    // `textScroll` недостаточно: GONE-ребёнок внутри видимого контейнера не рисуется
                    // и не попадает в `uiautomator dump`.
                    view.Visibility = textMode ? ViewStates.Gone : ViewStates.Visible;
                    textView.Visibility = textMode ? ViewStates.Visible : ViewStates.Gone;
                    textScroll.Visibility = textMode ? ViewStates.Visible : ViewStates.Gone;
                    keyboard.Visibility = textMode ? ViewStates.Gone : ViewStates.Visible;

                    // РЕШЕНИЕ (S18): в текстовом режиме статусная строка hex-вида СКРЫТА —
                    // `len/per/caret/row/col/sel/mode` есть состояние Hex view, в текстовом режиме
                    // эти поля бессмысленны. Формат HEX-строки лога при этом НЕ меняется: печататель
                    // всегда берёт фактические значения документа на момент закрытия формы.
                    status.Visibility = textMode ? ViewStates.Gone : ViewStates.Visible;
                };

                LinearLayout column = new LinearLayout (_owner);
                column.Orientation = Orientation.Vertical;
                column.SetPadding (16 * _dp, 6 * _dp, 16 * _dp, 6 * _dp);

                column.AddView (status, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                                      ViewGroup.LayoutParams.WrapContent));

                column.AddView (toggle, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                                      ViewGroup.LayoutParams.WrapContent));

                // ВЫСОТА СОБСТВЕННОГО View — ЯВНАЯ: wrap_content внутри панели AlertDialog даёт
                // нулевую высоту (тот же класс ловушки, что у ListView в MainActivity.EditorListHeight),
                // и сетка байт исчезает вместе с хит-тестом тапов.
                int bodyHeight = HexViewHeightPx (view);

                column.AddView (view, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                                     bodyHeight));

                // S18: Text view в `ScrollView` той же высоты, что и сетка Hex view (wrap_content
                // внутри панели AlertDialog — та же ловушка нулевой высоты).
                textScroll = new ScrollView (_owner);
                textView.LayoutParameters = new ViewGroup.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                                        ViewGroup.LayoutParams.WrapContent);
                textScroll.AddView (textView);
                textScroll.Visibility = ViewStates.Gone;
                column.AddView (textScroll, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                                           bodyHeight));

                // S18: hex-клавиатура — ОТДЕЛЬНЫЙ контейнер (ряд навигации + два ряда разрядов):
                // в текстовом режиме скрывается ЦЕЛИКОМ одним вызовом.
                keyboard = new LinearLayout (_owner);
                keyboard.Orientation = Orientation.Vertical;

                AddHexNavigationRow (keyboard, view);
                AddHexDigitRows (keyboard, view);

                column.AddView (keyboard, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                                        ViewGroup.LayoutParams.WrapContent));

                AlertDialog.Builder builder = new AlertDialog.Builder (_owner);

                // ЗАГОЛОВОК — ЛИТЕРАЛЬНАЯ СТРОКА (`SetTitle`), БЕЗ `SetMessage`: во фреймворковом
                // AlertDialog заданный SetMessage вытесняет часть содержимого окна (для списков —
                // целиком, см. PickTagType), а имя редактируемого узла — часть смоук-контракта.
                if (!string.IsNullOrEmpty (g.Title))
                    builder.SetTitle (g.Title);

                builder.SetView (column);
                builder.SetNegativeButton (ButtonCancel, delegate { Cancel (g); });
                builder.SetPositiveButton (ButtonOk, delegate { AcceptHexEdit (g, doc, status, textView, textMode); });
                builder.SetOnCancelListener (new CancelWatcher (g));
                builder.SetOnDismissListener (new DismissWatcher (g));

                // Кнопка OK обязана УМЕТЬ НЕ ЗАКРЫВАТЬ диалог (повтор при отказе валидации — путь
                // десктопной формы). Фреймворковый ButtonHandler AlertDialog снимает окно после
                // ЛЮБОГО клика по кнопке ряда, поэтому сразу после Show() обработчик кнопки
                // перезаписывается нашим: `Click +=` ставит наш OnClickListener и снимает фреймворковый.
                g.AfterShown = delegate (AlertDialog dialog) {
                    // Java-идентификатор кнопки ряда: DialogInterface.BUTTON_POSITIVE == -1. В привязке Mono.Android 34
                    // константа помечена устаревшей (CS0619), а `GetButton` доступен только в int-перегрузке,
                    // поэтому значение фиксруется буквально — тот же id, что использует фреймворк внутри.
                    Button ok = dialog.GetButton (ButtonPositiveId);

                    if (ok == null) {
                        // диалог остаётся работоспособным: OK продолжит работать через обработчик
                        // Builder (с закрытием окна при отказе — хуже, но не смертельно)
                        NbtProbeLog.Failure ("form-dialog", "hex editor OK button not found");
                        return;
                    }

                    ok.Click += delegate { AcceptHexEdit (g, doc, status, textView, textMode); };
                };

                return builder;
            });

            // Исходы РАЗНОСИМ ЯВНО: возвращаемое значение — факт, что окно вообще показалось
            // (-1 = activity мертва либо делегат пришёл с UI-потока: тогда result=fail),
            // `accepted` — что пользователь нажал OK и валидация кратности прошла (иначе cancel).
            accepted = g.Accepted;
            return outcome >= 0;
        }

        // OK в hex-диалоге (фаза S18: данные = raw АКТИВНОГО вида).
        // Hex view: валидация кратности РАЗМЕРУ ЭЛЕМЕНТА выполняется ДО присваивания, на
        // UI-потоке. При отказе — в статусный TextView РОВНО текст `NbtHexModel.HexSizeError`,
        // заметка Toast'ом, диалог НЕ закрывается, `data.Data` не присваивается (повтор разрешён:
        // так же ведёт себя десктопная форма).
        // Text view: ДОПОЛНИТЕЛЬНОЙ валидации НЕТ — паритет десктопа (`EditHex.cs`: не разобранное
        // → нули своего размера, молча); `TextToRaw` всегда возвращает буфер, кратный размеру
        // элемента, поэтому документ заменяется разобранными байтами и гейт снимается.
        // При успехе — гейт снимается, и рабочий поток заберёт `doc.ToArray ()`.
        private void AcceptHexEdit (Gate g, NbtHexModel.HexDocument doc, TextView status, EditText textView, bool textMode)
        {
            if (textMode) {
                // S18: данные — raw текстового вида (текст EditText на момент нажатия OK)
                doc.ReplaceAll (NbtHexModel.TextToRaw (textView == null ? "" : textView.Text,
                                                       doc.BytesPerElement));
                Accept (g, null, null);
                return;
            }

            if (NbtHexModel.ValidateElementSize (doc.Length, doc.BytesPerElement)) {
                if (status != null)
                    status.Text = NbtHexModel.FormatStatus (doc);

                Accept (g, null, null);
                return;
            }

            LastFormError = NbtHexModel.HexSizeError;

            if (status != null)
                status.Text = NbtHexModel.HexSizeError;

            // НЕ ShowNotice: он ждал бы СОБСТВЕННОГО гейта, а вызван с UI-потока — публикация
            // второго диалога в тот же Looper взаимно заблокировала бы его с уже ждущим hex-диалогом.
            ToastNote (NbtHexModel.HexSizeError);
        }

        // Ряд навигации hex-клавиатуры: каретка, удаление, режим ввода, выделение всего.
        private void AddHexNavigationRow (LinearLayout column, HexView view)
        {
            LinearLayout row = new LinearLayout (_owner);
            row.Orientation = Orientation.Horizontal;

            MakeHexButton (row, Resource.String.hex_left, delegate { view.MoveCaret (-1); });
            MakeHexButton (row, Resource.String.hex_right, delegate { view.MoveCaret (1); });
            MakeHexButton (row, Resource.String.hex_up, delegate { view.MoveCaret (-NbtHexModel.BytesPerRow); });
            MakeHexButton (row, Resource.String.hex_down, delegate { view.MoveCaret (NbtHexModel.BytesPerRow); });
            MakeHexButton (row, Resource.String.hex_bksp, delegate { view.Backspace (); });
            MakeHexButton (row, Resource.String.hex_del, delegate { view.Delete (); });
            MakeHexButton (row, Resource.String.hex_ins, delegate { view.ToggleOverwrite (); });
            MakeHexButton (row, Resource.String.hex_selall, delegate { view.SelectAll (); });

            column.AddView (row, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                               ViewGroup.LayoutParams.WrapContent));
        }

        // 16 кнопок разрядов по 8 в ряд: `0..7`, затем `8 9 A B C D E F` (порядок подписей совпадает
        // с порядком в strings.xml — контракт `uiautomator dump`).
        private void AddHexDigitRows (LinearLayout column, HexView view)
        {
            AddHexDigitRow (column, view,
                            new int[] {
                                Resource.String.hex_0, Resource.String.hex_1, Resource.String.hex_2, Resource.String.hex_3,
                                Resource.String.hex_4, Resource.String.hex_5, Resource.String.hex_6, Resource.String.hex_7,
                            },
                            new char[] { '0', '1', '2', '3', '4', '5', '6', '7' });

            AddHexDigitRow (column, view,
                            new int[] {
                                Resource.String.hex_8, Resource.String.hex_9,
                                Resource.String.hex_a, Resource.String.hex_b, Resource.String.hex_c,
                                Resource.String.hex_d, Resource.String.hex_e, Resource.String.hex_f,
                            },
                            new char[] { '8', '9', 'A', 'B', 'C', 'D', 'E', 'F' });
        }

        private void AddHexDigitRow (LinearLayout column, HexView view, int[] labels, char[] digits)
        {
            LinearLayout row = new LinearLayout (_owner);
            row.Orientation = Orientation.Horizontal;

            for (int i = 0; i < labels.Length && i < digits.Length; i++) {
                // копия переменного цикла в локальную: обработчик обязан увидеть СВОЙ разряд,
                // а не значение после последней итерации
                char digit = digits[i];
                int label = labels[i];

                MakeHexButton (row, label, delegate { view.TypeNibble (digit); });
            }

            column.AddView (row, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent,
                                                               ViewGroup.LayoutParams.WrapContent));
        }

        // Кнопка ряда hex-клавиатуры — тот же compact-стиль, что `MakeDialogButton` в MainActivity
        // (11 sp, `SetMinWidth (0)`, отступ 2 dp, вес 1): 8 кнопок в ряд на узком экране иначе не
        // помещаются, а обрезка по ширине НЕ меняет `text=` в дампе.
        private Button MakeHexButton (LinearLayout row, int labelRes, Action handler)
        {
            Button button = new Button (_owner);
            button.Text = _owner.GetString (labelRes);
            button.SetTextSize (ComplexUnitType.Sp, 11f);
            button.SetSingleLine (true);
            button.SetMinWidth (0);
            button.SetPadding (2 * _dp, button.PaddingTop, 2 * _dp, button.PaddingBottom);
            button.Click += delegate { handler (); };

            row.AddView (button, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));

            return button;
        }

        // Явная высота `HexView` в диалоге: сколько строк сетки влезает. Верхняя граница — треть
        // экрана (иначе ряды кнопок и кнопка OK уходят за нижний край окна диалога), нижняя —
        // `HexView.MinVisibleRows` строк (иначе при тесном экране от сетки нечего было бы рисовать).
        private int HexViewHeightPx (HexView view)
        {
            int wanted = view.HeightForRows (HexView.DefaultVisibleRows);

            try {
                if (_owner != null && _owner.Resources != null && _owner.Resources.DisplayMetrics != null) {
                    int cap = _owner.Resources.DisplayMetrics.HeightPixels / 3;

                    if (cap > 0 && wanted > cap)
                        wanted = cap;
                }
            } catch (Exception) {
                // DisplayMetrics недоступен — остаётся высота по числу строк
            }

            int min = view.HeightForRows (HexView.MinVisibleRows);

            return (wanted < min) ? min : wanted;
        }

        // Заметка без блокировки: Toast публикуется в UI-поток и НЕ ждёт своего гейта, поэтому его
        // можно показывать и из рабочего потока (`MessageBoxHandler`), и из обработчика клика кнопки
        // уже открытого диалога (`AcceptHexEdit`). `ShowNotice` для второго случая запрещён.
        private void ToastNote (string message)
        {
            string text = message ?? "";

            try {
                _owner.RunOnUiThread (delegate {
                    if (IsActivityDead ())
                        return;

                    Toast toast = Toast.MakeText (_owner, text, ToastLength.Long);
                    if (toast != null)
                        toast.Show ();
                });
            } catch (Exception e) {
                NbtProbeLog.Failure ("toast", e.GetType ().Name + ": " + e.Message);
            }
        }

        // Одиночный «понятный» диалог с OK — аналог десктопного `MessageBox.Show` внутри формы
        // (EditValue.cs:78/82, EditName.cs:58/63, CreateNode.cs:134/139/153).
        private void ShowNotice (string message)
        {
            // в режиме авто-ответа ничего не показываем: причина уже ушла в `LastFormError`,
            // а вызывающий код (делегат) прервал цикл через AllowFormRetry()
            if (_auto != null) {
                LastFormError = message;
                return;
            }

            string savedOutcome = LastOutcome;

            Gate g = new Gate ();
            g.Message = string.IsNullOrEmpty (message) ? NbtEditLogic.ErrorFormat : message;

            RunDialog (g, delegate {
                AlertDialog.Builder builder = new AlertDialog.Builder (_owner);
                builder.SetMessage (g.Message);
                builder.SetPositiveButton (ButtonOk, delegate { Accept (g, null, null); });
                builder.SetOnCancelListener (new CancelWatcher (g));
                builder.SetOnDismissListener (new DismissWatcher (g));
                return builder;
            });

            LastOutcome = savedOutcome;
        }

        // ============================================================
        //  ФАЗА S11a: подтверждение действия при НЕСОХРАНЁННЫХ ИЗМЕНЕНИЯХ
        // ============================================================
        //
        // Десктопный оригинал — `NBTExplorer\Windows\MainForm.cs:317-343`: `ConfirmExit ()`,
        // `ConfirmAction (string)` и обработчик события `ConfirmAction` модели показывают окно с
        // заголовком `Unsaved Changes`, текстом «You currently have unsaved changes.  <сообщение
        // действия>» (ДВА пробела после точки — часть канона) и кнопками OK/Cancel; исход, отличный
        // от OK, = отказ. Тексты и заголовок берёт чистый слой `NbtConfirmLogic` (его сверяет зонд
        // `scripts\verify\s11probe` с десктопными строками), здесь — только показ.
        //
        // МАШИНЕРИЯ — та же, что у всех форм этого класса: `Gate` + `RunOnUiThread` + ожидание на
        // `ManualResetEventSlim`, guard `IsOnUiThread ()` (иначе Looper взаимно заблокируется),
        // `Abandon ()` из `MainActivity.OnDestroy` снимает ожидание как отказ. Значит метод обязан
        // вызываться из РАБОЧЕГО ПОТОКА (каркас `RunModelAction`/`ConfirmThenProceed` в MainActivity),
        // а не из обработчика клика.
        //
        // `SetItems` здесь НЕТ: с `SetMessage` фреймворковый AlertDialog подавляет показ списка
        // (§6 «Pitfalls фазы S9»), а нужны ровно две кнопки ряда. Подписи — существующие константы
        // `ButtonOk`/`ButtonCancel`, поэтому `Resources/values/strings.xml` не менялся (контракт
        // смока по подписям кнопок здесь фреймворковый: `text="OK"`/`text="Cancel"` из кнопки ряда).
        //
        // АВТО-РЕЖИМ (`_auto != null`, скриптовый вход `nbte-act`): диалог НЕ показывается, ответ по
        // умолчанию «подтверждаем» — иначе все существующие скриптовые сценарии S8/S9/S10, где после
        // правки документ грязный, встали бы на подтверждении. Отказ включается отдельным extra
        // `nbte-confirm=deny` (`SetConfirmReply (false)`, хранится здесь же, рядом с `SetAutoReply`).
        //
        // ПЕЧАТИ ЗДЕСЬ НЕТ: строку лога печатает вызывающая сторона (`NbtProbeLog.Confirm` из
        // MainActivity), чтобы «ровно одна строка на подтверждение» обеспечивалась ОДНОЙ точкой.
        // Возврат: true = действие разрешено (OK / allow), false = отказ (Cancel, «назад», тап вне
        // окна, `Abandon ()`, `nbte-confirm=deny`, неизвестный токен, окно не показалось).
        public bool ConfirmUnsavedChanges (string action)
        {
            string message = NbtConfirmLogic.ConfirmMessage (action);

            if (message == null) {
                // НЕИЗВЕСТНОЕ ДЕЙСТВИЕ: диалог с придуманным текстом показан быть не может, а
                // logcat-строка с таким `action=` не разбирается регэкспом формата. Решение —
                // безопасный отказ (документ остаётся на месте), диагноз — в `LastFormError`.
                LastOutcome = "fail";
                LastFormError = NbtConfirmLogic.UnknownActionError (action);
                return false;
            }

            if (_auto != null) {
                LastOutcome = _confirmAllow ? "ok" : "cancel";
                return _confirmAllow;
            }

            Gate g = new Gate ();
            g.Title = NbtConfirmLogic.UnsavedTitle;
            g.Message = message;

            int outcome = RunDialog (g, delegate {
                AlertDialog.Builder builder = new AlertDialog.Builder (_owner);
                builder.SetTitle (g.Title);
                builder.SetMessage (g.Message);
                builder.SetNegativeButton (ButtonCancel, delegate { Cancel (g); });
                builder.SetPositiveButton (ButtonOk, delegate { Accept (g, null, null); });
                builder.SetOnCancelListener (new CancelWatcher (g));
                builder.SetOnDismissListener (new DismissWatcher (g));
                return builder;
            });

            // outcome == -1 — окно вообще не показалось (activity мертва либо вызов пришёл с
            // UI-потока): тот же безопасный исход, что у остальных форм, — отказ, состояние не меняется
            return outcome == 1;
        }

        private EditText NewEdit (string initial, InputTypes inputType)
        {
            EditText edit = new EditText (_owner);
            edit.InputType = inputType;
            edit.SetTextSize (ComplexUnitType.Sp, 15f);

            if (!string.IsNullOrEmpty (initial))
                edit.Text = initial;

            return edit;
        }

        private static void AddLabeled (LinearLayout column, string label, EditText edit)
        {
            TextView caption = new TextView (column.Context);
            caption.SetTextSize (ComplexUnitType.Sp, 12f);
            caption.Text = label;
            column.AddView (caption);

            edit.LayoutParameters = new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            column.AddView (edit);
        }

        // ============================================================
        //  Подтверждение удаления (фаза S11b)
        // ============================================================
        //
        // Десктоп подтверждения удаления НЕ имеет вовсе: `NodeTreeController.cs:350-356`
        // (`DeleteSelection ()`) → `:299-324` (`DeleteNode (IList<TreeNode>)`) — гейт групповых
        // возможностей и сразу цикл удаления. Поэтому окно `Confirm Delete` — осознанное
        // Android-дополнение, а не паритет: заголовок и вопросы живут в чистом `NbtBatchLogic`
        // (`DeleteTitle`, `DeleteSingleMessage`, `DeletePluralFormat`), здесь они НЕ дублируются.
        //
        // Машинерия та же, что у `ConfirmUnsavedChanges`: `Gate` + `ManualResetEventSlim` внутри
        // `RunDialog`, публикация окна через `RunOnUiThread`, guard `IsOnUiThread ()`, отказ по
        // `Abandon ()` из `OnDestroy` и по слушателям cancel/dismiss. Метод БЛОКИРУЕТ вызывающий
        // поток до ответа, поэтому вызывается ТОЛЬКО из рабочего потока (`Task.Run` в активности),
        // никогда из обработчика клика.
        //
        // ПЕЧАТИ ЗДЕСЬ НЕТ: строку `NBTE-DELCONFIRM` печатает активность в одной точке (то же
        // правило, что у подтверждения несохранённых изменений фазы S11a).
        //
        // Возврат: true = удалять (кнопка `Yes` либо авто-ответ allow), false = отказ (кнопка `No`,
        // аппаратная «назад», тап вне окна, `Abandon ()`, `nbte-delconfirm=deny`, окно не показалось).
        // Подписи кнопок — те же литералы, что у подтверждения удаления тега замены (фаза S9b-2b):
        // контракт смоука сверяет `text=` из `uiautomator dump`, новых записей в strings.xml нет.
        public bool ConfirmDelete (int count)
        {
            string message = NbtBatchLogic.DeleteMessage (count);

            if (message == null) {
                // Спрашивать не о чём: набор пуст. Показывать диалог с пустым вопросом нельзя,
                // поэтому безопасный отказ + диагноз в `LastFormError` (печатает вызывающая сторона)
                LastOutcome = "fail";
                LastFormError = "nothing selected to delete";
                return false;
            }

            if (_auto != null) {
                LastOutcome = _deleteAllow ? "ok" : "cancel";
                return _deleteAllow;
            }

            Gate g = new Gate ();
            g.Title = NbtBatchLogic.DeleteTitle;
            g.Message = message;

            int outcome = RunDialog (g, delegate {
                AlertDialog.Builder builder = new AlertDialog.Builder (_owner);
                builder.SetTitle (g.Title);
                builder.SetMessage (g.Message);
                builder.SetNegativeButton (ButtonNo, delegate { Cancel (g); });
                builder.SetPositiveButton (ButtonYes, delegate { Accept (g, null, null); });
                builder.SetOnCancelListener (new CancelWatcher (g));
                builder.SetOnDismissListener (new DismissWatcher (g));
                return builder;
            });

            // outcome == -1 — окно вообще не показалось (activity мертва либо вызов пришёл с
            // UI-потока): тот же безопасный исход, что у остальных форм, — отказ, ничего не удаляется
            return outcome == 1;
        }

        // ---- слушатели cancel/dismiss (реализация Java-интерфейсов Mono.Android) ----

        private sealed class CancelWatcher : Java.Lang.Object, IDialogInterfaceOnCancelListener
        {
            private readonly Gate _gate;

            public CancelWatcher (Gate gate)
            {
                _gate = gate;
            }

            public void OnCancel (IDialogInterface dialog)
            {
                Cancel (_gate);
            }
        }

        private sealed class DismissWatcher : Java.Lang.Object, IDialogInterfaceOnDismissListener
        {
            private readonly Gate _gate;

            public DismissWatcher (Gate gate)
            {
                _gate = gate;
            }

            public void OnDismiss (IDialogInterface dialog)
            {
                Cancel (_gate);
            }
        }

        // Проставляет исход ДО закрытия диалога и только один раз (см. комментарий к порядку
        // колбэков в шапке класса).
        private static void Accept (Gate g, EditText first, EditText second)
        {
            string value = null;
            string secondValue = null;

            try {
                if (first != null)
                    value = first.Text;
                if (second != null)
                    secondValue = second.Text;
            } catch (Exception e) {
                NbtProbeLog.Failure ("form-dialog", "read: " + e.GetType ().Name + ": " + e.Message);
            }

            bool release = false;

            lock (g) {
                if (!g.Settled) {
                    g.Settled = true;
                    g.Accepted = true;
                    g.Value = value;
                    g.SecondValue = secondValue;
                    release = true;
                }
            }

            if (!release)
                return;

            DismissQuietly (g);
            SetGate (g);
        }

        private static void Cancel (Gate g)
        {
            bool release = false;

            lock (g) {
                if (!g.Settled) {
                    g.Settled = true;
                    g.Accepted = false;
                    release = true;
                }
            }

            if (!release)
                return;

            DismissQuietly (g);
            SetGate (g);
        }

        private static void SetGate (Gate g)
        {
            try {
                g.Waiter.Set ();
            } catch (ObjectDisposedException) {
                // рабочий поток уже ушёл
            }
        }

        private static void DismissQuietly (Gate g)
        {
            AlertDialog dialog = g.Dialog;
            if (dialog == null)
                return;

            try {
                dialog.Dismiss ();
            } catch (Exception) {
                // диалог мог быть снят системой — исход уже проставлен
            }
        }

        // Снимает все незавершённые ожидания (вызывается из `MainActivity.OnDestroy`).
        public void Abandon ()
        {
            List<Gate> copy;

            lock (_gates) {
                copy = new List<Gate> (_gates);
                _gates.Clear ();
            }

            foreach (Gate g in copy)
                Cancel (g);
        }

        private void Track (Gate g)
        {
            lock (_gates) {
                _gates.Add (g);
            }
        }

        private void Untrack (Gate g)
        {
            lock (_gates) {
                _gates.Remove (g);
            }
        }

        private bool IsActivityDead ()
        {
            try {
                return _owner == null || _owner.IsFinishing || _owner.IsDestroyed;
            } catch (Exception) {
                return true;
            }
        }

        private static bool IsOnUiThread ()
        {
            try {
                Looper me = Looper.MyLooper ();
                Looper main = Looper.MainLooper;

                return me != null && main != null && me.Handle == main.Handle;
            } catch (Exception) {
                return false;
            }
        }

        // ============================================================
        //  Мелкая служебная логика форм
        // ============================================================

        private static string TagText (TagNode tag)
        {
            try {
                // предзаполнение, как в десктопном EditValue.cs:23 (`textBox1.Text = _tag.ToString()`).
                // Вещественные значения легаси форматирует без инвариантной культуры
                // (report.md §6, пункт 8) — при вводе на устройстве с ru-RU это видно.
                string text = tag.ToString ();
                return text ?? "";
            } catch (Exception) {
                return "";
            }
        }

        private static InputTypes InputTypeFor (TagType type)
        {
            switch (type) {
                case TagType.TAG_BYTE:
                case TagType.TAG_SHORT:
                case TagType.TAG_INT:
                case TagType.TAG_LONG:
                    return InputNumber;

                case TagType.TAG_FLOAT:
                case TagType.TAG_DOUBLE:
                    return InputDecimal;

                default:
                    return InputText;
            }
        }

        // Каноничный текст массива и его разбор (бывшие локальные помощники формы) переехали в
        // чистый слой `NbtHexModel.FormatHex`/`NbtHexModel.TryParseHexPairs`/`NbtHexModel.HexDigit`
        // (фаза S10a) — здесь вызовов этих помощников больше нет, кроме делегата формы выше.
    }
}
