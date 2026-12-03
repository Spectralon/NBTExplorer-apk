using System;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика подтверждения действий при НЕСОХРАНЁННЫХ ИЗМЕНЕНИЯХ открытого документа
    // (фаза S11a) — перенос десктопной подсистемы `ConfirmAction`/`ConfirmExit` на Android-слой.
    //
    // ВЫНЕСЕНА ИЗ MainActivity/AndroidFormHost намеренно: файл НЕ содержит ни одной ссылки на
    // привязку Android (`Android.*`, `Java.*`) и на `System.Drawing`, поэтому его проверяет
    // headless-зонд `scripts\verify\s11probe` тем же исходником, что собирается в APK, — сам факт
    // компиляции этого файла обычным net8.0-консолью и есть доказательство чистоты слоя (тот же
    // приём, что у `NbtEditLogic.cs`, `NbtSearchLogic.cs`, `NbtHexModel.cs`; ловушка «проверяется
    // копия, а не оригинал» — report.md §6).
    //
    // ============================================================
    //  Десктопный оригинал (переносится ДОСЛОВНО, смысл меняется только в точка вызова)
    // ============================================================
    //
    //   `NBTExplorer\Controllers\NodeTreeController.cs:176-190` — событие `ConfirmAction`
    //       (`MessageBoxEventArgs`), `OnConfirmAction (string message)` возвращает `!e.Cancel`;
    //   `NBTExplorer\Controllers\NodeTreeController.cs:407` — сообщение `Refresh data anyway?`
    //       (перед `dataNode.RefreshNode()`, то есть перед перезагрузкой узла с диска);
    //   `NBTExplorer\Controllers\NodeTreeController.cs:779` — `CheckModifications ()`: «есть
    //       несохранённые изменения» = хоть один корневой узел дерева с `DataNode.IsModified`;
    //   `NBTExplorer\Windows\MainForm.cs:317-325` — `ConfirmExit ()`:
    //       `MessageBox.Show("You currently have unsaved changes.  Close anyway?", "Unsaved Changes", OKCancel)`;
    //   `NBTExplorer\Windows\MainForm.cs:327-335` — `ConfirmAction (string actionMessage)`:
    //       `MessageBox.Show("You currently have unsaved changes.  " + actionMessage, "Unsaved Changes", OKCancel)`;
    //   `NBTExplorer\Windows\MainForm.cs:337-343` — обработчик события `ConfirmAction` модели
    //       (тот же текст, отказ ставит `e.Cancel`);
    //   точки вызова десктопа: `MainForm.cs:162` `Open new file anyway?`, `:181`
    //   `Open new folder anyway?`, `:256` `Open Minecraft save folder anyway?`, `:621` — выход.
    //
    // ВСЕ ТРИ проверки десктопа имеют ОДИН и тот же гейтинг `CheckModifications ()`: чистый
    // документ НЕ подтверждается вовсе (диалога нет). Тот же гейтинг здесь — `ShouldConfirm`.
    //
    // ВАЖНО ПРО ПРОБЕЛ: между `changes.` и сообщением действия у десктопа ДВА пробела. Канон
    // сообщения обязан сохранять их ровно как в оригинале (в `UnsavedPrefix` это литерал с двумя
    // пробелами на конце), иначе лог и диалог разойдутся с десктопной строкой, а smokes-сверка
    // текста окна (`uiautomator dump`) станет невозможной.
    //
    // «Что такое несохранённые изменения» берётся ИЗ МОДЕЛИ (`DataNode.IsModified` корневого узла
    // открытого документа — тот же признак, что у индикатора `* unsaved changes` в статусной строке
    // и у пары `modified=`/`wasmodified=` строки сохранения). Модель НИКТО не правит и не обходит.
    //
    // Формат logcat-строки подтверждения живёт в `NbtProbeLog.cs` (печататель + регэксп), как и все
    // остальные форматы: здесь — только решение и тексты.
    internal static class NbtConfirmLogic
    {
        // ---- канонические токены поля `action=` (алфавит строго фиксирован печатателем) ----
        //
        // Токены — СМЫСЛ десктопных точек вызова, а не имена Android-кнопок: именно они попадают в
        // logcat-строку, поэтому их алфавит закреплён регэкспом `NbtProbeLog.ConfirmRx`.
        public const string ActionOpenFile = "openfile";        // MainForm.cs:162 OpenFile ()
        public const string ActionOpenDir = "opendir";          // MainForm.cs:181 OpenFolder ()
        public const string ActionSaveFolder = "savefolder";    // MainForm.cs:256 OpenMinecraftDirectory ()
        public const string ActionRefresh = "refresh";          // NodeTreeController.cs:407 RefreshNode ()
        public const string ActionClose = "close";              // MainForm.cs:320 ConfirmExit ()

        public static readonly string[] ConfirmActions = new string[] {
            ActionOpenFile,
            ActionOpenDir,
            ActionSaveFolder,
            ActionRefresh,
            ActionClose,
        };

        // Заголовок десктопного окна (`MainForm.cs:320/330/340`) — он же заголовок `AlertDialog`
        // на устройстве; подписи кнопок — фреймворковые `OK`/`Cancel` (см. `AndroidFormHost`).
        public const string UnsavedTitle = "Unsaved Changes";

        // Префикс с ДВУМЯ пробелами после точки — часть десктопного канона (`MainForm.cs:320/330/340`).
        public const string UnsavedPrefix = "You currently have unsaved changes.  ";

        // Сообщения действия — ровно строковые аргументы десктопных вызовов.
        public const string MessageOpenFile = "Open new file anyway?";
        public const string MessageOpenDir = "Open new folder anyway?";
        public const string MessageSaveFolder = "Open Minecraft save folder anyway?";
        public const string MessageRefresh = "Refresh data anyway?";
        public const string MessageClose = "Close anyway?";

        // Полные канонические сообщения (префикс + сообщение действия) — их показывает диалог и их
        // же сверяет зонд с десктопными строками.
        public const string ConfirmOpenFileMessage = UnsavedPrefix + MessageOpenFile;
        public const string ConfirmOpenDirMessage = UnsavedPrefix + MessageOpenDir;
        public const string ConfirmSaveFolderMessage = UnsavedPrefix + MessageSaveFolder;
        public const string ConfirmRefreshMessage = UnsavedPrefix + MessageRefresh;
        public const string ConfirmCloseMessage = UnsavedPrefix + MessageClose;

        // ============================================================
        //  Таблица действий
        // ============================================================

        // Сообщение действия по токену (`null` — для неизвестного токена: сочинять текст нельзя).
        public static string ActionMessage (string action)
        {
            string token = NormalizeAction (action);

            if (token == ActionOpenFile)
                return MessageOpenFile;

            if (token == ActionOpenDir)
                return MessageOpenDir;

            if (token == ActionSaveFolder)
                return MessageSaveFolder;

            if (token == ActionRefresh)
                return MessageRefresh;

            if (token == ActionClose)
                return MessageClose;

            return null;
        }

        // ПОЛНОЕ каноническое сообщение диалога = префикс десктопа + сообщение действия
        // (два пробела после `changes.` сохраняются). `null` — для неизвестного токена.
        public static string ConfirmMessage (string action)
        {
            string message = ActionMessage (action);

            return (message == null) ? null : UnsavedPrefix + message;
        }

        // Требует ли действие подтверждение ВООБЩЕ (независимо от состояния документа).
        //
        // НЕИЗВЕСТНЫЙ ТОКЕН ОТВЕЧАЕТ `false` — это осознанное безопасное поведение: диалог с
        // придуманным текстом показан быть не может, а logcat-строка с таким `action=` не
        // разбирается регэкспом формата. Вызывающая сторона обязана на неизвестном токене
        // ОТКАЗАТЬ в действии (и напечатать `NBTE-FAIL` с диагнозом), а не «просто пропустить»:
        // это делает `AndroidFormHost.ConfirmUnsavedChanges` (false + `LastFormError`) и
        // `MainActivity.ConfirmAskCore` (отказ скриптового входа). Фиксация — зонд s11probe.
        public static bool RequiresConfirm (string action)
        {
            return ActionMessage (action) != null;
        }

        // Главный предикат фазы: показывать ли подтверждение СЕЙЧАС.
        //
        // Ровно как на десктопе (`MainForm.cs:319/329/339`, `NodeTreeController.cs:779`):
        // documentModified == false → подтверждения НЕТ ВООБЩЕ, действие проходит молча.
        public static bool ShouldConfirm (bool documentModified, string action)
        {
            return documentModified && RequiresConfirm (action);
        }

        // Токен действия: `trim` + нижний регистр (в `adb shell` лишние пробелы — обычное дело).
        // Ничего не изобретает: неизвестная строка возвращается как есть (в нижнем регистре) и
        // распознаётся как «не требуется подтверждение».
        public static string NormalizeAction (string action)
        {
            if (string.IsNullOrEmpty (action))
                return "";

            return action.Trim ().ToLowerInvariant ();
        }

        public static bool IsConfirmAction (string action)
        {
            return RequiresConfirm (action);
        }

        // Текст отказа для неизвестного токена (`NBTE-FAIL … error=<это>`). Формулировка проверяется
        // зондом, потому что по ней смоук различает «опечатка в действии» и «отказ пользователя».
        public static string UnknownActionError (string action)
        {
            return "unknown confirm action: " + (string.IsNullOrEmpty (action) ? "-" : action.Trim ());
        }

        // Заметка для статусной строки UI после отказа пользователя (НЕ logcat-поле, пробелы легальны).
        public static string CancelledNote (string action)
        {
            return "cancelled: " + NormalizeAction (action) + " — документ не потерян";
        }

        // Заметка для статусной строки UI после подтверждения (подтверждение = действие выполнено).
        public static string ConfirmedNote (string action)
        {
            return "confirmed: " + NormalizeAction (action);
        }
    }
}
