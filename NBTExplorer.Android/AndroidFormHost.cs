using System;
using System.Collections.Generic;
using System.Threading;
using Android.App;
using Android.Content;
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
        private const string ButtonOk = "OK";
        private const string ButtonCancel = "Cancel";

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
        // ВРЕМЕННЫЙ ПУТЬ ФАЗЫ S8 (поведение сохранено один-в-один): полноценного hex-редактора
        // (собственный `View`, как планируется в report.md §3) ещё нет — здесь рабочий, но простой
        // редактор: каноничный текст «по одному байту в 16-ричной форме, через пробел» (по 16 байт на
        // строку) в многострочном EditText. Размер может меняться — легаси `EditByteHexValue`
        // (TagDataNode.cs:343-364) присваивает `data.Data` целиком, в том числе с другой длиной.
        //
        // ФАЗА S10a: сам текстовый кодекс, тексты ошибок и валидация размера переехали в ЧИСТЫЙ слой
        // `NbtHexModel.cs` (его же компилирует desktop-зонд `scripts\verify\s10probe`), а правка
        // описывается документом `NbtHexModel.HexDocument` — в фазе S10b этим документом начнёт
        // управлять собственный `View`, ветки отказа и повторов формы при этом остаются прежними.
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

            // ДОКУМЕНТ ПОЗИЦИОНИРУЕТСЯ В КОНЕЦ: у текстового пути каретки нет, и именно так
            // обеспечиваются честные `caret=` = Length и `sel=` = 0 на ВСЕХ ветках завершения
            // (ok — после ReplaceAll, cancel/fail — без правки). См. формат в `NbtProbeLog`.
            doc.SetCaret (doc.Length);

            if (data.Data == null) {
                LastOutcome = "fail";
                LogHexForm (data.NodeName, doc, "fail");
                return false;
            }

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
        // `caret=`/`sel=` — честное состояние hex-документа на момент закрытия: у ТЕКСТОВОГО пути
        // каретки нет вовсе, поэтому каретка стоит в конце документа (так ставит её
        // `HexDocument.ReplaceAll`), а выделение пусто. В фазе S10b, когда правкой будет управлять
        // собственный `View`, в эти же поля попадут РЕАЛЬНЫЕ каретка и выделение — формат не изменится.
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
