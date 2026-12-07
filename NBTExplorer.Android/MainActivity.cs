using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Widget;
using NBTExplorer.Model;
using NBTExplorer.Model.Search;
using NBTModel.Interop;
using Substrate.Nbt;
using OsEnvironment = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

// Алиас ОБЯЗАТЕЛЕН по той же причине, что и выше (CS0234): внутри namespace
// `NBTExplorer.Android` полное имя `Android.Database.ICursor` разрешилось бы во вложенное
// пространство имён. Нужен только резолвингу Intent.Data фазы S19.
using ICursor = Android.Database.ICursor;

// Алиас той же природы + замена устаревшего `Android.Provider.OpenableColumns` (CS0618:
// «Use the 'Android.Provider.IOpenableColumns' type») — сборка обязана остаться 0W/0E.
using IOpenableColumns = Android.Provider.IOpenableColumns;

// ФАЗА S11b: исход мутации набора выбора (`Applied` / `NoChange` / `NotInSelection` /
// `InvalidArgument`) — ОДИН тип на весь слой вместо булева «да/нет», который смешивал «менять
// нечего» и «такого узла в наборе нет» (на устройстве это давало ложный
// `NBTE-FAIL … not in selection` при `selectprimary` по уже первичному пути). Алиас нужен, что
// тип вложен в `NbtBatchLogic.NbtSelection` и в коде читаability важнее полного имени.
using SelectionOp = NBTExplorer.Android.NbtBatchLogic.NbtSelection.SelectionOp;

// Алиас ОБЯЗАТЕЛЕН: `RootNamespace = NBTExplorer.Android` означает, что внутри namespace
// `NBTExplorer.Android` идентификатор `Android` разрешается во вложенное пространство имён, а не в
// global::Android (CS0234 на `Android.Text.InputTypes`), поэтому имена из `Android.Text` заводятся
// коротким именем на уровне файла (тот же приём, что `OsEnvironment`/`AndroidUri` выше, report.md §6).
using InputTypes = Android.Text.InputTypes;

// Алиасы ОБЯЗАТЕЛЬНЫ по той же причине, что выше: имена из `Android.Graphics` и вложенный тип
// `Android.Text.TextUtils.TruncateAt` внутри namespace `NBTExplorer.Android` разрешились бы во
// вложенное пространство имён (CS0234). Нужны они только редакторам S9b-2b: подсветка выбранной
// строки в `ListView` диалога и обрезка длинной строки правила (report.md §6).
using Color = Android.Graphics.Color;
using TruncateAt = Android.Text.TextUtils.TruncateAt;

namespace NBTExplorer.Android
{
    // Главный экран: два режима в одном `ListView` — браузер файлов и дерево тегов открытого документа.
    //
    // Режимы переключаются одним и тем же списком (фаза S7):
    //   * браузер — `FileBrowserAdapter` (строки каталога, навигация тапом, формат `NBTE-LIST` из S6);
    //   * дерево  — `NbtTreeAdapter` (плоский список видимых узлов `result.Node`).
    // В дерево переходим после УСПЕШНОГО открытия файла (`NbtDocumentOpener.Open`, узел ≠ DirectoryDataNode);
    // обратно — кнопка `Files` (сохраняет состояние раскрытия дерева), кнопка `Tree` (возврат к тому же
    // дереву без повторного открытия файла), либо аппаратная «назад». Браузер и его логика НЕ удалены:
    // навигация по каталогам работает ровно как в S6 (те же `NBTE-LIST` строки).
    //
    // ФАЗА S8 (редактирование тегов):
    //   * короткий тап по строке дерева = раскрыть/свернуть (как в S7), ДОЛГИЙ тап = ВЫБОР узла
    //     (`NBTE-SELECT`, подсветка строки, панель кнопок действий); обработчики раздельные
    //     (`ItemClick` и `ItemLongClick`), поэтому короткий и долгий тапы не конфликтуют;
    //   * кнопки `Edit`/`Rename`/`New`/`Paste`/`Copy`/`Cut`/`Delete`/`Save`/`Done` активны строго по
    //     возможностям модели (`CanEditNode`, `CanRenameNode`, `CanCreateTag`, `CanPasteIntoNode`,
    //     `CanCopyNode`, `CanCutNode`, `CanDeleteNode`); неактивные — `Enabled = false`, не скрываются;
    //   * ЛЮБАЯ работа с моделью (мутации, `Expand/Collapse`, `Save`, чтение возможностей, показ
    //     диалогов через делегаты `FormRegistry`) выполняется в рабочем потоке `Task.Run` с флагом
    //     занятости `_busy` (повторный вход игнорируется). На UI-поток возвращаются список, подсветка,
    //     пересборка плоского списка (`RebuildTree`) и статусная строка;
    //   * `Save` сохраняет КОРЕНЬ открытого документа (тот узел, что дал `OpenDocument`), а не
    //     выбранный узел; несохранённые изменения помечены `*` в статусной строке;
    //   * отладочный extra `nbte-act <операции через ';'>` прогоняет ТЕ ЖЕ пути без тапов по диалогам
    //     (режим авто-ответа `AndroidFormHost.AutoReply`), см. `NbtEditScript.Parse`.
    //
    // ФАЗА S9b-2 (интерактивная панель поиска; кнопки вызывают ТЕ ЖЕ ядра, что и `nbte-act`):
    //   * отдельный ряд с кнопкой `Search` (активна, когда у открытого документа есть корень поиска —
    //     `NbtSearchLogic.IsSearchable`, посчитанный рабочим потоком) и скрытая панель из трёх рядов:
    //     `EditText` + `Find` + `Next`, затем `mode: name|value|rule` + `Replace` + `Replace all` +
    //     `Del match: off|on` + `Close`, затем `Rules` + `Repl`;
    //   * `Next`/`Replace` активны только при живом обходе (`_searchState != null`), то есть после
    //     `result=end` ядро гасит их само; `Find`/`Replace all` — при открытом документе;
    //   * в сводке две строки поиска: прогресс `search <mode> '<query>': N matches, cursor <path>`
    //     (С9b-1) и состояние панели `rules: …, search mode: …, del match: …, replacements: N`
    //     (S9b-2; сегмент `rules:` добавлен фазой S9b-2b);
    //   * панель корректно работает и без правил, отказ виден как
    //     `NBTE-SEARCH … error=no_search_rules_configured` + заметка/Toast ядра.
    //
    // ФАЗА S9b-2b (редактор правил и редактор набора замен — третий ряд панели, `Rules`/`Repl`):
    //   * редактор правил держит ЧЕРНОВИК (отдельное дерево `NBTExplorer.Model.Search.*`, в модель
    //     документа оно не попадает НИКОГДА), а в действующий набор правил черновик уходит ОДНИМ
    //     коммитом через `RulesetCore`: ровно одна `NBTE-RULES … result=ok`, как у `ruleset:` из
    //     `nbte-act`; отмена (Cancel / аппаратная «назад») — черновик discarded, логов НОЛЬ;
    //   * редактор набора замен работает НЕМЕДЛЕННЫМИ операциями через `ReplAddCore`/
    //     `ReplDeleteCore`/`ReplClearCore` — по одной `NBTE-REPLSET op=add|del|clear` на тап, список
    //     переснимается в том же рабочем потоке;
    //   * все диалоги редакторов НЕБЛОКИРУЮЩИЕ (`AlertDialog.Builder` + продолжение в колбэке):
    //     блокирующие формы `AndroidFormHost` (`PromptText`/`PickTagType`/`ConfirmUnsavedChanges`)
    //     показываются через `RunOnUiThread` и ждут на `ManualResetEventSlim`, то есть рассчитаны на
    //     рабочий поток; вызов их с UI-потока взаимно блокирует Looper (report.md §6, «синхронные
    //     делегаты модели нельзя вызывать с UI-потока»).
    //
    // ФАЗА S11a (подтверждение действий при НЕСОХРАНЁННЫХ ИЗМЕНЕНИЯХ — паритет с десктопом):
    //   * решение и канонические тексты — в ЧИСТОМ слое `NbtConfirmLogic` (перенос десктопных
    //     `ConfirmExit`/`ConfirmAction`/`CheckModifications`, два пробела после `changes.` сохраняются);
    //     показ окна и авто-ответы — `AndroidFormHost.ConfirmUnsavedChanges`; формат logcat-строки —
    //     `NbtProbeLog.Confirm`/`ConfirmRx`;
    //   * подтверждение вставляется во ВСЕ точки, где открытый документ теряется или перезагружается:
    //     `Files` (браузер), `Up`, тап по каталогу в браузере, `OnBackPressed` (дерево→браузер,
    //     браузер→родительский каталог, выход из приложения), а также `OpenDocument` — тап по файлу в
    //     браузере и отладочные `nbte-open`/`nbte-tree` поверх уже открытого документа. Кнопка `Tree`
    //     подтверждения НЕ требует: она не роняет документ (тот же `_treeRoot`, состояние раскрытия
    //     живёт в модели), а `Save` — точка сохранения, а не потери;
    //   * отказ (Cancel / «назад» / тап вне окна / `Abandon()` / `nbte-confirm=deny`) НЕ меняет
    //     состояние: документ, выбор, панели и дерево остаются как были, `_busy` снимается в том же
    //     UI-продолжении, активность кнопок возвращается тем же `ApplyActionState`;
    //   * чистый документ (`DataNode.IsModified == false`) НЕ подтверждается вовсе — диалога и строки
    //     лога нет, поведение всех предыдущих сценарий (S6…S10) не меняется;
    //   * скриптовый вход `nbte-act` отвечает автоматически («подтверждаем»; отказ — extra
    //     `nbte-confirm=deny`), добавлены операции `confirm:<action>`, `setmodified:<on|off>[:<путь>]`
    //     и `touch:<nodePath>`, поэтому фича проверяется без устройства зондом `s11probe`.
    //
    // ФАЗА S11b — МНОЖЕСТВЕННЫЙ ВЫБОР И ПАКЕТНОЕ УДАЛЕНИЕ С ПОДТВЕРЖДЕНИЕМ
    //
    //   * набор выбора хранит ЧИСТЫЙ `NbtBatchLogic.NbtSelection` (канонические пути `DataNode.NodePath`),
    //     а НЕ ссылки на узлы: строки плоского списка пересоздаются при пересборке, а путь переживает
    //     и пересборку, и `Expand`/`Collapse`. Поле `_selected` (один узел) СОХРАНЕНО и остаётся
    //     первичным узлом набора — все одиночные операции S8/S9 (`Edit`/`Rename`/`New`/`Paste`/`Copy`/
    //     `Cut`) работают ровно как раньше;
    //   * долгий тап по строке дерева = ПЕРЕКЛЮЧЕНИЕ узла в наборе и назначение его первичным (роль
    //     Ctrl+клик на десктопе). Одиночный тап — прежняя навигация (`Expand`/`Collapse`/переход);
    //     все выбранные строки подсвечены (`NbtTreeAdapter.SetSelectedPaths`), первичная — тем же
    //     цветом, что и раньше, остальные — светлее;
    //   * групповая семантика перенесена с десктопа один в один (`NodeTreeController.cs:299-324`,
    //     `:996-1000`, `:1053-1065`, `:1067-1094`, `:1096-1117`, `:1119-1165`): пересечение
    //     `GroupCapabilities`, отказ при смешивании флага `ElideChildren`, `SufficientCapabilities`
    //     только при числе узлов > 1, схлопывание детей (родитель + потомок удаляются ОДНИМ узлом
    //     с поддеревом). «Улучшений» нет: там, где десктоп возвращает `false`, отказывается и операция;
    //   * подтверждение удаления — ОСОЗНАННОЕ Android-ДОПОЛНЕНИЕ: на десктопе вопроса нет вовсе
    //     (`DeleteSelection ()` → гейт групп и сразу цикл удаления), поэтому тексты окна
    //     (`Confirm Delete`, `Delete the selected tag?`, `Delete the {0} selected tags?`) живут в
    //     `NbtBatchLogic` и к десктопному канону не относятся;
    //   * кнопки окна — `Yes`/`No`, ровно как у подтверждения удаления тега замены в панели поиска
    //     (фаза S9b-2b): контракт смоука сверяет `text=` из `uiautomator dump`, новых подписей в
    //     `Resources\values\strings.xml` НЕ добавлялось;
    //   * строки лога — `NBTE-SELECT <docPath> action=…` (состояние набора, печатается при каждой
    //     реально изменившей набор операции), `NBTE-DELCONFIRM <docPath> count=…` (одна строка на
    //     подтверждение, ВСЕГДА до строк удаления, и при `count == 1` тоже) и сводная
    //     `NBTE-BATCHDEL … requested/deleted/failed/elided/result=` (одна строка, только когда выбор
    //     больше одного тега, ПОСЛЕ строк удаления). Прежние форматы не изменены: одиночная строка
    //     выбора и `NBTE-DELETE … result=ok|fail` печатаются как раньше, у `NBTE-DELETE` добавлено
    //     лишь значение `cancel` (узел не удалён из-за отказа подтверждения);
    //   * подтверждение и мутации модели — в рабочем потоке (`Task.Run`), на UI остаётся показ,
    //     пересборка списка и активность кнопок; набор выбора сбрасывается при смене документа,
    //     выходе из дерева и по кнопке `Done`.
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
    // ФАЗА S19 — ассоциации файлов («Открыть с помощью») и открытие документа из Intent.Data.
    //
    // Канон платформы ИЗМЕРЕН по исходникам AOSP 14 (IntentFilter.java / Intent.java /
    // PatternMatcher.java — копии в .tmp\s19aosp), по ЗАМЕРУ НА УСТРОЙСТВЕ (координатор, adb:
    // query-activities/am start) и по C#-порту `PatternMatcher.matchGlobPattern`/`matchPattern`
    // (секция «замер платформенного матчера» зонда s19probe; источник порта — AOSP
    // PatternMatcher.java:199-293):
    //   • ассоциация = intent-filter c actions VIEW + EDIT, categories DEFAULT + BROWSABLE,
    //     data (schemes content + file, host `*`, mimeType application/octet-stream) +
    //     pathSuffix на расширения;
    //   • список расширений ИЗМЕРЕН из NamePattern'ов `FileTypeRegistry.RegisteredTypes`
    //     (9 штук: dat, dat_old, dat_mcr, nbt, schematic, bpt, rc, mca, mcr — тот же список
    //     в предикате `NbtDocumentOpener.IsSupportedExtension`);
    //   • `android:host="*"` матчит ЛЮБОЙ host, в том числе пустой host URI `file:///…`
    //     (IntentFilter.AuthorityEntry.match: wildcard-запись с mHost="" сравнивается с
    //     хостом "" по суффиксу — измерено);
    //   • ПОЧЕМУ НЕ pathPattern — ЗАМЕР (секции A/B/C зонда s19probe; СОВПАДАЕТ с замером
    //     устройства): pathPattern компилируется как PATTERN_SIMPLE_GLOB (matchGlobPattern —
    //     БЕЗ backtracking, привязка к ПЕРВОМУ вхождению разделителя):
    //       — regex-подобная форма `.*\.ext` матчит ТОЛЬКО имена с ОДНОЙ точкой: `.*\.dat` —
    //         level.dat ДА (устройство: match=0x508000 MATCH_CATEGORY_PATH), а `.*\.mca` —
    //         ПРОМАХ на r.0.0.mca (привязка к первой '.' после "r", затем '0' ≠ 'm');
    //       — glob-форма `*.ext` (ведущая звезда) матчит НЕ ОДИН абсолютный путь: ведущая `*`
    //         потребляет только символы `*`, первый литерал упирается в ведущий '/';
    //       — форма без точки `.*ext` тоже матчит НЕ ВСЕГДА: символы расширения встречаются
    //         в именах каталогов (`/sdcard/`, `Download` — 'd'/'s' не на хвосте пути);
    //   • КАНОН — pathSuffix (PATTERN_SUFFIX — ЛИТЕРАЛЬНЫЙ `endsWith`, детерминированный и
    //     точный): `android:pathSuffix=".dat"` и т.д. — матчит ВСЕ имена, включая r.0.0.mca
    //     (замер D/E зонда s19probe: level.dat / level.dat_old / r.0.0.mca / r2.0.0.0.mcr /
    //     x.schematic / idcounts.dat — ДА; x.txt / x.png / mybackupdat (без точки) / x.src —
    //     НЕТ; пересечений чужих расширений нет);
    //   • ДВА фильтра вместо одного — ИЗМЕРЕННАЯ девиация от буквального текста спеки:
    //     `Intent.resolveType` резолвит MIME ТОЛЬКО для scheme content, поэтому для
    //     `file://…`-интентов без явного типа (`am start -d file://…` без `-t`) тип равен
    //     null, а `findMimeType(null) = false` — фильтр С mimeType на такой интент НЕ матчится.
    //     Первый фильтр — буквальный канон спеки (mimeType application/octet-stream:
    //     типизированные интенты — контент-провайдеры и неизвестные расширения, которые
    //     система резолвит в octet-stream — замер устройства); второй — БЕЗ mimeType
    //     (интенты с нулевым типом — основной сценарий «Открыть с помощью» из файлового
    //     менеджера; для них pathSuffix — единственная работающая привязка).
    // Приоритет входа: отладочные extras `nbte-open`/`nbte-tree` ВСЕГДА важнее Intent.Data
    // (зафиксировано в комментариях OnCreate/OnNewIntent).
    [IntentFilter (new[] { Intent.ActionView, Intent.ActionEdit },
                   Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
                   DataSchemes = new[] { "content", "file" },
                   DataHost = "*",
                   DataMimeTypes = new[] { "application/octet-stream" },
                   DataPathSuffixes = new[] {
                       ".dat", ".dat_old", ".dat_mcr", ".nbt",
                       ".schematic", ".bpt", ".rc", ".mca", ".mcr" })]
    [IntentFilter (new[] { Intent.ActionView, Intent.ActionEdit },
                   Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
                   DataSchemes = new[] { "content", "file" },
                   DataHost = "*",
                   DataPathSuffixes = new[] {
                       ".dat", ".dat_old", ".dat_mcr", ".nbt",
                       ".schematic", ".bpt", ".rc", ".mca", ".mcr" })]
    public class MainActivity : Activity
    {
        // Отладочный вход для автотестов: `am start … --es nbte-open <путь к файлу или каталогу>`.
        public const string OpenPathExtra = "nbte-open";

        // Отладочный вход фазы S7: `am start … --es nbte-tree <путь к файлу>` — открыть документ И
        // автоматически раскрыть дерево, чтобы смоук-тест дерева проходил без тапов.
        public const string TreePathExtra = "nbte-tree";

        // Отладочный вход фазы S8: `am start … --es nbte-act <операции через ';'>` — выполнить над
        // открытым документом те же операции, что делает панель кнопок, но БЕЗ тапов по диалогам.
        // Синтаксис — `NbtEditScript.Parse`.
        public const string ActionExtra = "nbte-act";

        // Отладочный вход фазы S11a: `am start … --es nbte-confirm deny` — в скриптовом режиме
        // (`nbte-act`) отвечать на подтверждение при несохранённых изменениях ОТКАЗОМ. Без extra
        // (или с любым другим значением) авто-ответ — «подтверждаем»: иначе все существующие
        // скриптовые сценарии S8/S9/S10, где документ после правки грязный, встали бы на подтверждении.
        // На интерактивный режим extra не влияет — там решение всегда за пользователем диалога.
        public const string ConfirmExtra = "nbte-confirm";

        // Значение extra `nbte-confirm`, включающее отказ.
        public const string ConfirmDeny = "deny";

        // Отладочный вход фазы S11b: `am start … --es nbte-delconfirm deny` — в скриптовом режиме
        // (`nbte-act`) отвечать на ПОДТВЕРЖДЕНИЕ УДАЛЕНИЯ отказом (тот же приём, что у `nbte-confirm`).
        // Без extra (или с любым другим значением) авто-ответ — «подтверждаем»: иначе существующие
        // сценарии пакетного удаления встали бы на окне. Скриптовый одиночный `delete:<путь>` фазы S8
        // подтверждения не имеет вовсе, поэтому extra на сценарии S8/S9/S10 не влияет.
        public const string DeleteConfirmExtra = "nbte-delconfirm";

        // Глубина автоматического раскрытия для `nbte-tree` (константа — ТЗ фазы S7).
        // Смысл числа 2: раскрываются узлы с глубиной < 2, то есть корень документа (depth = 0) и его
        // дети (depth = 1); в плоском списке оказываются строки глубины <= 2 (корень + дети + внуки).
        // Дальше модель не читаем: полное раскрытие level.dat даёт 115 строк, r.0.0.mca — 1430 строк
        // (замеры по `NBTUtil --printtree`, report.md §4), и на устройстве это был бы лишний ввод/IO.
        private const int AutoExpandDepth = 2;

        // Стартовый каталог браузера: фикстуры смоук-теста, иначе — корень внешнего накопителя.
        private const string PreferredStartDirectory = "/sdcard/Download/NBTExplorerTest";

        private TextView _summary;
        private TextView _pathLabel;
        private Button _upButton;
        private Button _filesButton;
        private Button _treeButton;
        private Button _permissionButton;
        private ListView _list;

        // Панель действий фазы S8 (появляется после долгого тапа).
        private LinearLayout _actionPanel;
        private Button _editAction;
        private Button _renameAction;
        private Button _newAction;
        private Button _pasteAction;
        private Button _copyAction;
        private Button _cutAction;
        private Button _deleteAction;
        private Button _saveAction;
        private Button _doneAction;

        // ФАЗА S16: кнопка `JSON` — экспорт открытого документа (Android-extra: десктопный аналог
        // живёт ВНЕ приложения, в утилите NBTUtil). ПЯТАЯ кнопка ВТОРОГО ряда панели действий
        // (`actions2`: Cut/Delete/Save/Done + JSON), вес 1, тот же `MakeAction` (подпись ресурсная
        // `act_json` = `JSON` — контракт смока `text=`, report.md §6). Гейт — `ActionState.CanJson`
        // = документ открыт (тот же рабочий поток, что `CanSave`); гашение на время рабочего
        // потока — через `SetActionsEnabled`. Путь экспорта = `<FilePath документа>.json`
        // (фиксированный суффикс; перезапись существующего файла БЕЗ подтверждения — девиация,
        // зафиксирована в отчёте). Ровно одна `NBTE-JSON <docPath> bytes=<N> result=ok|fail
        // [ error=<токен>]` на попытку (печататель `NbtProbeLog.Json`, формат — только там; канон
        // данных — ЧИСТЫЙ слой `NbtJsonLogic`, зеркало `NBTUtil --json`, ИЗМЕРЕН).
        private Button _jsonAction;

        // ФАЗА S12a-2: кнопки перемещения тега ВВЕРХ/ВНИЗ внутри упорядоченного контейнера
        // (третий ряд `_actionPanel`). Одиночные операции — по десктопному канону
        // `NodeTreeController.cs:529-535` (`MoveSelectionUp ()` = `MoveNodeUp (SelectedNode)`);
        // при множественном выборе гасятся групповым гейтом меню (см. `CaptureActionState`).
        // Активность — из `ActionState.CanMoveUp`/`CanMoveDown` (рабочий поток), гашение на время
        // рабочего потока — через `SetActionsEnabled` (иначе остались бы кликабельными).
        private Button _moveUpAction;
        private Button _moveDownAction;

        // ФАЗА S12b-2: кнопка очистки `TAG_List` (третий ряд панели, тот же ряд, что и перемещение).
        // Одиночная операция: на десктопе команды очистки нет вовсе — `Nodes.Clear ()` в
        // `NodeTreeController.cs:555/586/721` чистят WinForms-`TreeNode`, а не модель, — поэтому гейт
        // ОДИНОЧНЫЙ (тот же `GroupMoveBlocked`, что у перемещения), а не групповой: это осознанная
        // девиация (Android-extra), а не недосмотр. Активность — из `ActionState.CanClearList`
        // (рабочий поток), гашение на время рабочего потока — через `SetActionsEnabled`
        // (иначе остались бы кликабельными во время чужой операции).
        private Button _clearAction;

        // ФАЗА S13: кнопка `Menu` — ТРИГГЕР Android-адаптации контекстного меню узлов дерева
        // (четвёртая кнопка ТРЕТЬЕГО ряда панели действий). Десктопный эталон —
        // `NodeTreeController.BuildNodeContextMenu` (`NBTExplorer\Controllers\NodeTreeController.cs:804-851`),
        // состав меню — ЧИСТЫЙ слой `NbtTreeMenuLogic`. Долгий тап остаётся выбором (S8/S11b не
        // тронут); триггер меню — именно эта кнопка, объект — первичный выбранный узел `_selected`.
        // Активность — из `ActionState.CanMenu` (рабочий поток: `BuildMenu` читает
        // `HasUnexpandedChildren`, который у file/region/directory-узлов читает файловую систему),
        // гашение на время рабочего потока — через `SetActionsEnabled`.
        private Button _menuAction;

        // ФАЗА S15: undo последнего мутационного изменения открытого документа (Android-extra,
        // десктопного аналога нет — report.md §3). Кнопка `Undo` — ПЯТАЯ в третьем ряду панели
        // действий. Механизм (решения координатора S15):
        //   • снапшот = сериализованные байты документа ДО мутации, файл `nbte_undo_<seq>.dat`
        //     в app-private `Context.CacheDir`; ставится В РАБОЧЕМ ПОТОКЕ хуком в
        //     `RunModelAction` ДО вызова `work`, только для мутационных видов (канон —
        //     ЧИСТЫЙ слой `NbtUndoLogic.IsMutatingKind`);
        //   • стек `_undoStack` — пути файлов снапшотов, LIFO, ёмкость `NbtUndoLogic.Capacity`
        //     (8); переполнение вытесняет самый СТАРЫЙ снапшот вместе с файлом;
        //   • ДеВИЦИИ (зафиксированы спекой S15): стек живёт В ПАМЯТИ — между запусками не
        //     сохраняется; состояние раскрытия/выбора после undo НЕ восстанавливается — выбор
        //     очищается, раскрытие — как при обычном открытии (глубина `UndoExpandDepth`);
        //   • потоки: стек мутирует ТОЛЬКО рабочий поток (push в `RunModelAction`, pop в
        //     `UndoCore`, очистка в `ClearUndoStack` — она вызывается из UI-продолжений, но под
        //     флагом `_busy` рабочих операций; `_undoLock` страхует от гонок с рабочим потоком);
        //     `_undoAvailable` — bool для гейта кнопки, обновляется рабочим потоком при
        //     push/pop (UI читает только bool — та же дисциплина, что у `_canSearchDocument`).
        private readonly List<string> _undoStack = new List<string> ();
        private readonly object _undoLock = new object ();
        private long _undoSeq;
        private bool _undoAvailable;
        private Button _undoAction;

        // Глубина автоматического раскрытия после успешного undo — та же, что у обычного
        // открытия через `nbte-tree` (константа `AutoExpandDepth = 2` выше): корень и его дети.
        private const int UndoExpandDepth = 2;

        // Панель поиска фазы S9b-2. Кнопка `Search` — отдельным рядом (как `Storage access`): в ряд
        // навигации она не влезает, а девять кнопок панели действий S8 трогать нельзя. Сама панель
        // скрыта (`ViewStates.Gone`) до нажатия `Search`; `Close` прячет её, НЕ сбрасывая состояние
        // обхода (иначе `Next` после повторного открытия панели потерял бы курсор).
        private Button _searchAction;
        private LinearLayout _searchPanel;
        private EditText _searchQuery;
        private Button _findAction;
        private Button _findNextAction;
        private Button _modeAction;
        private Button _replaceAction;
        private Button _replaceAllAction;
        private Button _delMatchAction;
        private Button _closeSearchAction;

        // Ряд редакторов S9b-2b (`Rules`/`Repl`) живёт ВНУТРИ `_searchPanel`, поэтому отдельных
        // переключателей видимости у него нет: `HideSearchPanel` скрывает всю панель целиком.
        private Button _editRulesAction;
        private Button _editReplAction;

        // Признак «у открытого документа есть корень поиска» (`NbtSearchLogic.IsSearchable`).
        // Считается ТОЛЬКО рабочим потоком в `CaptureActionState` (`CanSearchNode` — свойство модели),
        // на UI попадает уже bool; сам обработчик клика модель не читает.
        private bool _canSearchDocument;

        // Признак «обход ИСЧЕРПАН» (`result=end`). Ядро обнуляет `_searchState` только у `searchall`
        // и `replaceall`; ОДИН шаг с `result=end` оставляет обход живым (курсор на последнем
        // совпадении), поэтому для панели исчерпанность снимается отдельно — по итогу последнего
        // шага, посчитанному в рабочем потоке (`CaptureSearchEndState`).
        private bool _searchEnded;

        // Кэш числа тегов замен для статусной строки: `CountReplacementTags` — это `Nodes.Count`
        // отдельного дерева замен (без `Expand()` и без IO), но на время занятого рабочего потока
        // значение не пересчитывается: список могут менять параллельно (`repladd`/`replclear` — это
        // фаза S9b-2b), а статусная строка не имеет права уронить UI исключением.
        private int _replacementCountCache;

        private FileBrowserAdapter _adapter;
        private NbtTreeAdapter _treeAdapter;

        // ---- фаза S20: поле ввода имени с подсказками + кнопка обновления папки (browser-режим) ----
        //
        // Ряд НАД списком: фреймворковый `AutoCompleteTextView` (БЕЗ AndroidX) + кнопка `Refresh`.
        // Подсказки — имена записей ТЕКУЩЕГО каталога браузера (ЧИСТЫЙ предикат
        // `FileBrowser.FilterSuggestions`: префикс, регистронезависимый; ПУСТОЙ префикс —
        // подсказок нет; нет совпадений — ничего не высвечивается: адаптер пуст, и AOSP
        // `updateDropDownForFilter` при count=0 dropdown НЕ показывает — замер AOSP 14).
        // Dropdown — системный: `ArrayAdapter<string>` + `simple_dropdown_item_1line`. Выбор
        // подсказки даёт ТОТ ЖЕ исход, что тап по строке браузера — общий `OpenBrowserEntry`
        // (каталог → переход с подтверждением канона S11a; файл → открытие документа).
        // В tree-режиме ряд СКРЫТ (`ShowDocumentTree`: GONE) — поле и кнопка живут только
        // в браузере (фиксация размещения по спеке S20).
        private LinearLayout _browserRow;
        private AutoCompleteTextView _nameFilter;
        private ArrayAdapter<string> _nameSuggestions;
        private readonly List<string> _suggestionNames = new List<string> ();
        private Button _refreshButton;
        private List<FileBrowserEntry> _browserEntries = new List<FileBrowserEntry> ();

        private string _currentDir;
        private bool _lastManaged;
        private string _openSummary;   // строка-сводка открытого документа (пусто — если документ не открывали)
        private string _statusNote;    // строка о последнем действии/отказе (видна поверх сводки)

        // Состояние режима дерева: документ + его корневой узел + флаг «список показывает дерево».
        // `_treeRoot != null` — дерево МОЖНО показать (состояние раскрытия сохраняется в самой модели,
        // поэтому возврат из браузера в дерево не перечитывает файл); `_treeMode` — что сейчас в списке.
        // Сериализация состояния между запусками по-прежнему не делается (report.md §3, отложено).
        private DocumentOpenResult _document;
        private DataNode _treeRoot;
        private bool _treeMode;

        // Фаза S8: выбранный узел, флаг занятости рабочего потока и хост форм/диалогов.
        private DataNode _selected;
        private bool _busy;
        private AndroidFormHost _formHost;

        // ---- фаза S11b: набор множественного выбора (ЧИСТЫЙ слой `NbtBatchLogic`) ----
        //
        // `NbtSelection` хранит канонические пути `DataNode.NodePath`, первичный узел и счётчик
        // изменений набора. Поле `_selected` ВЫШЕ не удалено и не переосмыслено: это первичный узел
        // набора, и все одиночные операции S8/S9 (`Edit`/`Rename`/`New`/`Paste`/`Copy`/`Cut`) идут
        // через него без изменений. Сам набор — пути, а не ссылки, потому что строки `NbtTreeRow`
        // пересоздаются при каждой пересборке списка, а удалённый узел модели теряет родителя; путь
        // остаётся наблюдаемой идентичностью и именно его печатают строки выбора и удаления.
        //
        // Потоки: набор меняется и с UI-потока (долгий тап), и из рабочего (скриптовый вход
        // `select*` и план удаления). Конфликта нет, потому что оба входа идут под флагом `_busy`:
        // долгий тап игнорируется, пока рабочий поток занят (`OnItemLongClick`), а скриптовый прогон
        // держит `_busy` на всё время (`OpenDocument` → `BeginBusy`). На UI из набора читаются только
        // размер и пути (строки) — обращений к модели при этом нет.
        private readonly NbtBatchLogic.NbtSelection _selection = new NbtBatchLogic.NbtSelection ();

        // ---- фаза S14: сохранение состояния дерева между запусками ----
        //
        // Флаг «состояние дерева восстановлено после открытия документа»: ставится в рабочем
        // потоке `RestoreTreeStateCore` (путь `OpenDocument`), потребляется в `FinishOpen` на
        // UI-потоке — там первичный узел набора подбирается из плоского списка по пути и
        // становится `_selected`. Оба поля (`_selection`, `_treeStateRestored`) живут под
        // флагом `_busy` на всём пути открытия — как и весь набор фазы S11b.
        private bool _treeStateRestored;

        // Имя prefs-файла состояния дерева (фреймворковые `SharedPreferences`, БЕЗ AndroidX):
        // один файл на приложение, ключ записи = путь документа (`FilePath`). Запись живёт на
        // устройстве до uninstall/очистки данных (осознанная девиация, спека S14).
        private const string TreeStatePrefsName = "nbte_tree_state";

        // ---- фаза S9b: состояние поиска/замены (ПОЛЯ activity, НЕ статика) ----
        //
        // Всё это читается и меняется ТОЛЬКО в рабочем потоке (`Task.Run` скриптового прогона или
        // `RunModelAction` в S9b-2): состояния поиска содержат итераторы обхода и ссылки на узлы
        // модели, поэтому обращения с UI-потока к ним запрещены так же, как к самой модели
        // (report.md §6, «Pitfalls фазы S8»). На UI возвращаются только уже готовые СТРОКИ
        // (`_searchSummary`) и подсветка (`_pendingSelection` + `ActionOutcome.SelectNode`).
        //
        //   _searchRules      — текущий набор правил (`ruleset:`); `null` — правил нет;
        //   _replacementRoot  — МНОЖЕСТВО ЗАМЕН (отдельное дерево тегов, десктопный «Replacement
        //                       Tags»); создаётся лениво `NbtSearchLogic.CreateReplacementRoot()`;
        //   _deleteMatching   — флаг «совпавшие теги удалять перед вставкой замен» (`delmatch:`);
        //   _searchState      — активный обход, живой между `search:` и `findnext`;
        //   _searchResult     — итог последнего шага/серии (для статуса и курсора);
        //   _searchCursor     — номер текущего совпадения в `_searchState.Discovered` (0 = нет);
        //   _searchModeToken  — режим последнего запуска/попытки: нужен, чтобы строка отказа
        //                       `findnext` без активного поиска всё равно печатала допустимый
        //                       токен `mode=` (регэксп `SearchRx` не принимает `-`);
        //   _searchSummary    — готовая строка статуса `search <mode> '<query>': N matches, cursor …`;
        //   _pendingSelection — узел, который надо подсветить на UI после рабочего потока.
        private GroupRule _searchRules;
        private DataNode _replacementRoot;
        private bool _deleteMatching;
        private ISearchState _searchState;
        private NbtSearchResult _searchResult;
        private int _searchCursor;
        private string _searchModeToken;
        private string _searchSummary;
        private DataNode _pendingSelection;

        // Фаза S9b-2b: КАНОНИЧЕСКИЙ текст текущего набора правил для сегмента статусной строки
        // `rules: …`. `NbtSearchLogic.FormatRules` читает дерево правил, а `_searchRules` принадлежит
        // рабочему потоку, поэтому поле обновляется ТОЛЬКО из рабочего потока — в конце удачного
        // `RulesetCore` и при снятии `ActionState` (`CaptureActionState` через `RunModelAction`/
        // `RefreshActionState`). На UI из него читается уже готовая строка; пустое значение = «правил
        // нет» (`none`), потому что «пустое правило» — это другой случай: `all()` (легаси-истинна).
        private string _rulesSummaryCache;

        // Тексты отказов домена поиска/замены (печатателем санитизируются: пробел → `_`).
        private const string ErrorNoRules = "no search rules configured";
        private const string ErrorNoSearch = "no active search";
        private const string ErrorNodeNotFound = "node not found: ";
        private const string ErrorBadMode = "unknown search mode: ";
        private const string ErrorBadFlag = "expected 'on' or 'off'";
        private const string ErrorBadTagType = "unknown tag type: ";

        protected override void OnCreate (Bundle savedInstanceState)
        {
            base.OnCreate (savedInstanceState);

            // ФАЗА S8 (п.3/п.4): делегаты форм и контроллер буфера обязаны появиться ДО первого
            // обращения к модели. Иначе: rename недоступен целиком (гейтинг `FormRegistry.EditString
            // != null` в TagDataNode.cs:258), создание тега невозможно (`FormRegistry.CreateNode`),
            // правка значения невозможна (`EditTagScalar`), а `RegionFileDataNode.ExpandCore`
            // (RegionFileDataNode.cs:91-94) молча глотает битый region без `FormRegistry.MessageBox`
            // (report.md §6, пункт 6 «мусорный region даёт 0 чанков молча»).
            NbtClipboardController.Initialize (AndroidNbtClipboard.Instance);
            AndroidNbtClipboard.Instance.Attach (this, true);

            _formHost = new AndroidFormHost (this);
            _formHost.Register ();

            BuildUi ();

            string openPath = (Intent != null) ? Intent.GetStringExtra (OpenPathExtra) : null;
            string treePath = (Intent != null) ? Intent.GetStringExtra (TreePathExtra) : null;
            string actSpec = (Intent != null) ? Intent.GetStringExtra (ActionExtra) : null;

            // ФАЗА S11a: ответ авто-режима на подтверждение при несохранённых изменениях. Читается ДО
            // любого открытия документа: `nbte-open`/`nbte-tree` поверх уже открытого грязного
            // документа спрашивает подтверждение ДО перезагрузки, и ответ обязан быть известен к этому
            // моменту. Отказ включает только `deny`; любое другое значение (в том числе пустое) —
            // «подтверждаем», то есть поведение прежних скриптовых сценариев не меняется.
            string confirmToken = (Intent != null) ? Intent.GetStringExtra (ConfirmExtra) : null;
            bool confirmAllow = !string.Equals ((confirmToken ?? "").Trim (), ConfirmDeny, StringComparison.OrdinalIgnoreCase);

            if (_formHost != null)
                _formHost.SetConfirmReply (confirmAllow);

            // ФАЗА S11b: ответ авто-режима на ПОДТВЕРЖДЕНИЕ УДАЛЕНИЯ (тот же приём, то же значение
            // отказа `deny`). Extra относится к скриптовому входу: в интерактивном режиме решение
            // всегда за пользователем окна, а одиночный `delete:<путь>` фазы S8 подтверждения не
            // имеет вовсе. По умолчанию — «подтверждаем»: иначе пакетные удаления в старых прогонах
            // встали бы на окне.
            string deleteToken = (Intent != null) ? Intent.GetStringExtra (DeleteConfirmExtra) : null;
            bool deleteAllow = !string.Equals ((deleteToken ?? "").Trim (), ConfirmDeny, StringComparison.OrdinalIgnoreCase);

            if (_formHost != null)
                _formHost.SetDeleteReply (deleteAllow);

            // ФАЗА S19 (ассоциации файлов): `Intent.Data` — вход сценария VIEW/EDIT «Открыть
            // с помощью». ПРИОРИТЕТ ЗАФИКСИРОВАН: отладочные extras `nbte-open`/`nbte-tree`
            // ВСЕГДА важнее Intent.Data (все смоук-сценарии S6…S18 идут через extras;
            // Intent.Data — младший приоритет). Резолвинг: scheme file → `uri.Path` как есть;
            // scheme content → копирование потока в `CacheDir/open_<имя>` и открытие копии
            // (ДЕВИАЦИЯ: сохранение пишет в копию — зафиксировано в `MaterializeContentCopy`).
            // Неподдерживаемое расширение → `NBTE-FAIL` существующим каноником, остаёмся в
            // браузере (гейт — `NbtDocumentOpener.IsSupportedExtension`).
            string dataPath = ResolveIntentDataPath (Intent);

            // Каталог для показа списка: либо каталог из extra, либо каталог файла из extra,
            // либо каталог файла из Intent.Data, либо стартовый каталог браузера.
            // `nbte-tree` приоритетнее, если заданы оба extra.
            string hint = !string.IsNullOrEmpty (treePath) ? treePath
                : !string.IsNullOrEmpty (openPath) ? openPath
                : dataPath;
            string dir = StartDirectoryFor (hint);
            Navigate (dir);

            List<NbtEditScript.EditAction> actions = NbtEditScript.Parse (actSpec);

            if (!string.IsNullOrEmpty (treePath))
                OpenDocument (treePath, AutoExpandDepth, actions);
            else if (!string.IsNullOrEmpty (openPath))
                OpenDocument (openPath, 0, actions);
            else if (!string.IsNullOrEmpty (dataPath))
                OpenDocument (dataPath, 0, null);
            else {
                if (actions.Count > 0) {
                    NbtProbeLog.Failure ("nbte-act", "no document opened (use nbte-open or nbte-tree first)");
                    _statusNote = "nbte-act: нет открытого документа — задай nbte-open или nbte-tree";
                }

                SetSummary (BuildSummaryText ());
            }
        }

        // ФАЗА S19: переиспользование экземпляра activity — система может доставить «Открыть с
        // помощью» сюда вместо нового OnCreate. Приоритет тот же, что в OnCreate: отладочные
        // extras `nbte-open`/`nbte-tree` ВСЕГДА важнее Intent.Data; при стандартном launchMode
        // запуск с extras обычно доставляется через OnCreate (новый экземпляр), поэтому здесь
        // обрабатывается только сценарий Intent.Data на переиспользованном экземпляре.
        // Открытие — через СУЩЕСТВУЮЩУЮ цепочку (`OpenDocument` → `NBTE-OPEN`/`NBTE-TREE` как
        // обычно; подтверждение грязного документа — канон S11a).
        protected override void OnNewIntent (Intent intent)
        {
            base.OnNewIntent (intent);

            if (intent == null)
                return;

            // Приоритет extras зафиксирован: если задан хотя бы один отладочный вход —
            // состояние не трогаем (такой запуск обрабатывает OnCreate нового экземпляра).
            string openPath = intent.GetStringExtra (OpenPathExtra);
            string treePath = intent.GetStringExtra (TreePathExtra);
            if (!string.IsNullOrEmpty (openPath) || !string.IsNullOrEmpty (treePath))
                return;

            string dataPath = ResolveIntentDataPath (intent);
            if (!string.IsNullOrEmpty (dataPath))
                OpenDocument (dataPath, 0, null);
        }

        // ФАЗА S19: резолвинг `Intent.Data` (VIEW/EDIT «Открыть с помощью») в путь для
        // существующей цепочки открытия документа. Возвращает null, если Data нет, scheme не
        // поддерживается, расширение не поддерживается (`NBTE-FAIL` существующим каноником)
        // или копирование потока не удалось. Копирование content-потока выполняется на UI-потоке
        // вызова (OnCreate/OnNewIntent): потоки фикстур малы (1–150 КБ), сценарий content://
        // смоук не покрывает (нужен MediaStore-провайдер) — девиация зафиксирована в отчёте S19.
        private string ResolveIntentDataPath (Intent intent)
        {
            if (intent == null || intent.Data == null)
                return null;

            AndroidUri data = intent.Data;
            string scheme = data.Scheme;

            try {
                // scheme file — `uri.Path` как есть (процентное декодирование делает Uri.getPath).
                if ("file".Equals (scheme, StringComparison.OrdinalIgnoreCase)) {
                    string path = data.Path;

                    if (string.IsNullOrEmpty (path))
                        return null;

                    if (!NbtDocumentOpener.IsSupportedExtension (path)) {
                        NbtProbeLog.Failure (path, "unsupported extension");
                        return null;
                    }

                    return path;
                }

                // scheme content — ДЕВИАЦИЯ (зафиксирована в отчёте S19): поток копируется в
                // app-private кэш `CacheDir/open_<санитизированное-имя>`, открывается КОПИЯ;
                // сохранение пишет в копию, а не в оригинал (поток провайдера для записи не
                // пригоден — чтение только).
                if ("content".Equals (scheme, StringComparison.OrdinalIgnoreCase))
                    return MaterializeContentCopy (data);

                return null;
            } catch (Exception e) {
                NbtProbeLog.Failure (data.ToString (), "intent data: " + e.GetType ().Name + ": " + e.Message);
                return null;
            }
        }

        // ФАЗА S19: копирование потока content-URI в app-private кэш (`open_<имя>`; имя
        // санитизируется: сепуторы пути и недопустимые символы имени файла → `_`). Имя берётся
        // из `OpenableColumns.DISPLAY_NAME` провайдера, резерв — последний сегмент URI.
        // Перезапись при каждом открытии (FileMode.Create): документ перечитывается с начала.
        private string MaterializeContentCopy (AndroidUri data)
        {
            string name = null;

            ICursor cursor = ContentResolver.Query (data, null, null, null, null);
            if (cursor != null) {
                try {
                    if (cursor.MoveToFirst ()) {
                        int idx = cursor.GetColumnIndex (IOpenableColumns.DisplayName);
                        if (idx >= 0 && !cursor.IsNull (idx))
                            name = cursor.GetString (idx);
                    }
                } finally {
                    cursor.Close ();
                }
            }

            if (string.IsNullOrEmpty (name))
                name = data.LastPathSegment;

            if (string.IsNullOrEmpty (name))
                name = "open";

            // Гейт расширения — ДО копирования (дешевле): неподдерживаемое расширение →
            // `NBTE-FAIL` существующим каноником, копия не создаётся.
            if (!NbtDocumentOpener.IsSupportedExtension (name)) {
                NbtProbeLog.Failure (data.ToString (), "unsupported extension");
                return null;
            }

            char[] invalid = Path.GetInvalidFileNameChars ();
            StringBuilder sb = new StringBuilder (name.Length + 5);
            sb.Append ("open_");
            foreach (char c in name) {
                // Сепараторы пути заменяются явно: на Unix `Path.GetInvalidFileNameChars()`
                // содержит только '\0', а `/` и `\` в имени файла ломали бы схему кэша.
                if (c == '/' || c == '\\' || Array.IndexOf (invalid, c) >= 0)
                    sb.Append ('_');
                else
                    sb.Append (c);
            }

            string target = Path.Combine (CacheDir.AbsolutePath, sb.ToString ());

            using (Stream input = ContentResolver.OpenInputStream (data))
            using (FileStream output = new FileStream (target, FileMode.Create, FileAccess.Write)) {
                input.CopyTo (output);
            }

            return target;
        }

        protected override void OnResume ()
        {
            base.OnResume ();

            // Буфер обмена (фаза S8): при возврате из других приложений пробуем импорт из системы.
            // Дороже одного `GetPrimaryClip` это не обходится: разбор кэшируется по признаку текста
            // (AndroidNbtClipboard), а собственный буфер не затирается.
            AndroidNbtClipboard.Instance.Attach (this, true);

            // После возврата из экранов права пересчитываем статус; список перезагружаем ТОЛЬКО если
            // состояние all-files access реально изменилось — иначе каждое onResume печатало бы
            // дубль NBTE-LIST (в логе смоук-теста это мешало бы разбору).
            bool before = _lastManaged;
            SetSummary (BuildSummaryText ());

            if (!string.IsNullOrEmpty (_currentDir) && _lastManaged != before) {
                Navigate (_currentDir);

                // Если до изменения права открыто дерево — возвращаем его поверх обновлённого списка
                // (одна пересборка = одна строка NBTE-TREE).
                if (_treeMode)
                    ShowDocumentTree ();
            }

            // Возможности кнопок могли измениться (например, в системном буфере появился тег из
            // другого приложения) — пересчитываем их тем же рабочим потоком.
            if (_treeMode && !_busy)
                RefreshActionState ();
        }

        // Незавершённые диалоги гасятся вместе с activity, иначе рабочий поток останется ждать
        // `ManualResetEventSlim` навсегда: Android на destroy сам не вызывает наши слушатели,
        // он только пишет WindowLeaked.
        protected override void OnDestroy ()
        {
            if (_formHost != null)
                _formHost.Abandon ();

            base.OnDestroy ();
        }

        // ФАЗА S14: сохранение состояния дерева между запусками (Android-extra).
        //
        // `OnPause` вызывается НЕ только при уходе приложения в фон, но и при `force-stop`
        // (гарантия Android) — поэтому смоук-сценарий `force-stop → start` обязан сохранять
        // состояние раскрытия/выбора открытого документа: именно это состояние здесь и
        // снимается. Сохранение АСИНХРОННОЕ: рабочий поток собирает снимок (`SaveTreeStateCore`
        // — чтение модели строго в рабочем потоке), UI-поток лишь пишет prefs-запись и печатает
        // строку — UI не блокируется дольше одной записи prefs (решение 1 спеки S14). Пока
        // рабочий поток занят (`_busy`) — сохранение пропускается: снимок был бы рваным.
        protected override void OnPause ()
        {
            base.OnPause ();

            if (_document == null || _busy)
                return;

            SaveTreeStateOnPause ();
        }

        // Кнопочная/жестовая навигация «назад»: сначала выход из дерева в браузер того же каталога,
        // затем — шаг на родительский каталог, а не выход из приложения, пока мы не в корне.
        // В привязке Mono.Android 34 метод `Activity.OnBackPressed()` — public virtual (не protected),
        // поэтому override обязан оставаться public (ошибка CS0507). Предупреждение CA1422 об
        // устаревании `base.OnBackPressed()` погашено project-scoped NoWarn в csproj (report.md §6).
        public override void OnBackPressed ()
        {
            if (_treeMode) {
                // ФАЗА S11a (ветка «дерево → браузер»): подтверждение по тому же канону, что у кнопки
                // `Files` — из браузера открывают другой файл. Отказ = остаться в дереве.
                ConfirmThenProceed ("confirm back to browser", NbtConfirmLogic.ActionOpenFile, delegate {
                    ShowBrowser ();
                });
                return;
            }

            string parent = ParentDirectory (_currentDir);
            if (parent != null) {
                // ФАЗА S11a (ветка «браузер → родительский каталог»): тот же класс потери документа,
                // что у `Up` и у тапа по каталогу (`Open new folder anyway?`). Отказ = остаться в
                // текущем каталоге; документ и дерево (если оно было) не трогаются.
                ConfirmThenProceed ("confirm parent dir", NbtConfirmLogic.ActionOpenDir, delegate {
                    ClearDocument ();
                    Navigate (parent);
                    SetSummary (BuildSummaryText ());
                });
                return;
            }

            // ФАЗА S11a (ветка «выход из приложения»): десктопный `ConfirmExit ()`
            // (`NBTExplorer\Windows\MainForm.cs:317-325`, вызов — `MainForm.cs:621` в `MainForm_Closing`),
            // канон `You currently have unsaved changes.  Close anyway?`. Отказ = НЕ закрывать
            // activity: приложение остаётся на том же экране, `_busy` при этом снят.
            ConfirmThenProceed ("confirm exit", NbtConfirmLogic.ActionClose, delegate { FinishExit (); });
        }

        // Базовая реализация «назад» (закрытие activity), вынесенная методом: обращаться к `base` из
        // анонимного делегата нельзя, а подтверждение — асинхронное (рабочий поток + гейт), поэтому
        // продолжение обязано быть обычным вызовом метода этого класса.
        private void FinishExit ()
        {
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

            // Ряд навигационных кнопок. `Files`/`Tree` появились в фазе S7: переключение режимов
            // «браузер файлов ↔ дерево» без потери состояния дерева. `Storage access` вынесен в
            // отдельную строку — четыре кнопки (`Up`, `Files`, `Tree`, `Storage access`) в одном
            // горизонтальном ряду на узком экране не помещаются и обрезаются.
            LinearLayout nav = new LinearLayout (this);
            nav.Orientation = Orientation.Horizontal;

            _upButton = new Button (this);
            _upButton.Text = "Up";
            _upButton.Click += delegate { GoUp (); };
            nav.AddView (_upButton);

            _filesButton = new Button (this);
            _filesButton.Text = "Files";
            // ФАЗА S11a: переход в браузер файлов — точка, из которой открывают ДРУГОЙ файл, поэтому
            // он подтверждается по десктопному образцу `Open new file anyway?` (`MainForm.cs:162`).
            // При отказе не меняется ничего: дерево, документ, выбор и панели остаются как были
            // (пользователь вправе остаться в дереве, раз он отказался менять вид на браузер).
            _filesButton.Click += delegate {
                ConfirmThenProceed ("confirm files", NbtConfirmLogic.ActionOpenFile, delegate { ShowBrowser (); });
            };
            nav.AddView (_filesButton);

            _treeButton = new Button (this);
            _treeButton.Text = "Tree";
            _treeButton.Enabled = false;
            // ФАЗА S11a: подтверждения ЗДЕСЬ НЕТ намеренно: `Tree` не роняет и не перезагружает
            // документ — показывается тот же `_treeRoot` (состояние раскрытия живёт в модели, report.md
            // §3), то есть ни один несохранённый тег не теряется. Требование «Tree-переключение, если
            // оно роняет документ» на этой реализации ложно по построению.
            _treeButton.Click += delegate { ShowDocumentTree (); };
            nav.AddView (_treeButton);

            root.AddView (nav);

            LinearLayout perm = new LinearLayout (this);
            perm.Orientation = Orientation.Horizontal;

            _permissionButton = new Button (this);
            _permissionButton.Text = "Storage access";
            _permissionButton.Click += delegate { OpenStorageSettings (); };
            perm.AddView (_permissionButton);

            root.AddView (perm);

            // РЯД КНОПКИ ПОИСКА (фаза S9b-2). Отдельный ряд — по той же причине, что и `Storage
            // access`: в навигационный ряд четвёртой кнопкой она уже не помещается (строка режется).
            // Активность выставляет `ApplyActionState` по флагу `CanSearch`, посчитанному рабочим
            // потоком (панель доступна только когда открыт документ с search-возможностью).
            LinearLayout searchRow = new LinearLayout (this);
            searchRow.Orientation = Orientation.Horizontal;

            _searchAction = MakeSearchAction (searchRow, Resource.String.act_search, delegate { DoOpenSearch (); });

            root.AddView (searchRow);

            // ПАНЕЛЬ ПОИСКА (фаза S9b-2, третий ряд — фаза S9b-2b): три ряда.
            //   ряд 1 — поле запроса + `Find` + `Next`;
            //   ряд 2 — `Mode` (в подписи текущий режим) + `Replace` + `Replace all` + `Del match` +
            //           `Close`;
            //   ряд 3 — `Rules` (редактор набора правил) + `Repl` (редактор множества замен).
            // Ряд из пяти кнопок с weight=1 — тот же приём, что `actions1`/`actions2` фазы S8: на
            // узком экране строка из пяти подписей иначе не помещается.
            _searchPanel = new LinearLayout (this);
            _searchPanel.Orientation = Orientation.Vertical;
            _searchPanel.Visibility = ViewStates.Gone;

            LinearLayout search1 = new LinearLayout (this);
            search1.Orientation = Orientation.Horizontal;

            _searchQuery = new EditText (this);
            _searchQuery.Hint = GetString (Resource.String.hint_search);
            _searchQuery.SetTextSize (ComplexUnitType.Sp, 12f);
            _searchQuery.SetSingleLine (true);

            // Тип ввода — константа СРАЗУ нужного типа: `TextView.InputType` в привязке Mono.Android
            // 34 имеет тип `Android.Text.InputTypes`, а не int (числовой флаг даёт CS0266, §6 S8).
            // Пишется коротким именем-алиасом: `Android.Text.…` внутри namespace `NBTExplorer.Android`
            // разрешилось бы во вложенное пространство имён (CS0234, §6 S6).
            _searchQuery.InputType = InputTypes.ClassText;

            // Поле получает вес 2 против 1 у `Find`/`Next`: одной трети ширины на ввод имени тега не
            // хватает, кнопки же короткими подписями занимают ровно своё.
            search1.AddView (_searchQuery, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 2f));

            _findAction = MakeSearchAction (search1, Resource.String.act_find, delegate { DoFind (); });
            _findNextAction = MakeSearchAction (search1, Resource.String.act_next, delegate { DoFindNext (); });

            _searchPanel.AddView (search1);

            LinearLayout search2 = new LinearLayout (this);
            search2.Orientation = Orientation.Horizontal;

            _modeAction = MakeSearchAction (search2, Resource.String.act_mode_name, delegate { CycleSearchMode (); });
            _replaceAction = MakeSearchAction (search2, Resource.String.act_replace, delegate { DoReplace (); });
            _replaceAllAction = MakeSearchAction (search2, Resource.String.act_replace_all, delegate { DoReplaceAll (); });
            _delMatchAction = MakeSearchAction (search2, Resource.String.act_del_match_off, delegate { DoDelMatch (); });
            _closeSearchAction = MakeSearchAction (search2, Resource.String.act_close, delegate { DoCloseSearch (); });

            _searchPanel.AddView (search2);

            // РЯД РЕДАКТОРОВ (фаза S9b-2b): `Rules` — интерактивный редактор набора правил, `Repl` —
            // редактор множества замен. Тот же компактный приём, что у `search1`/`search2`
            // (`MakeSearchAction`: 11 sp, `SetMinWidth(0)`, отступ 2 dp): подписи `+ tag`/`+ wild`
            // внутри ряда обрезаются по ширине, но в `uiautomator dump` `text=` остаётся ПОЛНЫМ —
            // тексты ради ширины не меняются (контракт смока).
            // Ряд ВНУТРИ `_searchPanel`, поэтому `HideSearchPanel`/`ShowBrowser`/`ClearDocument`
            // скрывают его без отдельных переключателей видимости.
            LinearLayout search3 = new LinearLayout (this);
            search3.Orientation = Orientation.Horizontal;

            _editRulesAction = MakeSearchAction (search3, Resource.String.act_rules, delegate { DoEditRules (); });
            _editReplAction = MakeSearchAction (search3, Resource.String.act_repl, delegate { DoEditReplacements (); });

            _searchPanel.AddView (search3);

            root.AddView (_searchPanel);

            // ПАНЕЛЬ ДЕЙСТВИЙ ФАЗЫ S8. Скрыта до долгого тапа. Две строки вместо девяти кнопок
            // в одной: на узком экране строка не помещается, а ТЗ требует неактивные кнопки
            // держать видимыми (`Enabled = false`, не скрывать).
            _actionPanel = new LinearLayout (this);
            _actionPanel.Orientation = Orientation.Vertical;
            _actionPanel.Visibility = ViewStates.Gone;

            LinearLayout actions1 = new LinearLayout (this);
            actions1.Orientation = Orientation.Horizontal;

            _editAction = MakeAction (actions1, Resource.String.act_edit, delegate { DoEdit (); });
            _renameAction = MakeAction (actions1, Resource.String.act_rename, delegate { DoRename (); });
            _newAction = MakeAction (actions1, Resource.String.act_new, delegate { DoNew (); });
            _pasteAction = MakeAction (actions1, Resource.String.act_paste, delegate { DoPaste (); });
            _copyAction = MakeAction (actions1, Resource.String.act_copy, delegate { DoCopy (); });

            _actionPanel.AddView (actions1);

            LinearLayout actions2 = new LinearLayout (this);
            actions2.Orientation = Orientation.Horizontal;

            _cutAction = MakeAction (actions2, Resource.String.act_cut, delegate { DoCut (); });
            _deleteAction = MakeAction (actions2, Resource.String.act_delete, delegate { DoDelete (); });
            _saveAction = MakeAction (actions2, Resource.String.act_save, delegate { DoSave (); });
            _doneAction = MakeAction (actions2, Resource.String.act_done, delegate { DoDone (); });

            // ФАЗА S16: кнопка `JSON` — ПЯТАЯ во ВТОРОМ ряду (вес 1, тот же `MakeAction`): экспорт
            // открытого документа в `<FilePath>.json`. Активность — из `ActionState.CanJson`
            // (документ открыт, рабочий поток), гашение на время рабочего потока — через
            // `SetActionsEnabled`; см. комментарий к полю `_jsonAction` выше и `DoJson`/
            // `JsonExportCore` ниже.
            _jsonAction = MakeAction (actions2, Resource.String.act_json, delegate { DoJson (); });

            _actionPanel.AddView (actions2);

            // РЯД ПЕРЕМЕЩЕНИЯ (фаза S12a-2): отдельным третьим рядом, а не в `actions2` — ряды S8
            // (5 + 4 кнопки; фазой S16 во втором ряду появилась пятая `JSON`) уже размечены под
            // смоук-координаты, а две широкие подписи `Move up`/`Move down` в шестикнопочный ряд
            // влезли бы с обрезкой. Тот же `MakeAction`
            // (подпись из strings.xml, по умолчанию выключена, вес 1): неактивные кнопки видимы.
            LinearLayout actions3 = new LinearLayout (this);
            actions3.Orientation = Orientation.Horizontal;

            _moveUpAction = MakeAction (actions3, Resource.String.act_move_up, delegate { DoMoveUp (); });
            _moveDownAction = MakeAction (actions3, Resource.String.act_move_down, delegate { DoMoveDown (); });

            // ФАЗА S12b-2: кнопка очистки — ТЕМ ЖЕ `MakeAction` и в ТОМ ЖЕ третьем ряду (вес 1);
            // отдельный ряд НЕ создаётся: если при смоуке окажется тесно, ряд перенесёт координатор
            // отдельной правкой (критерий — подпись `Clear list` в `uiautomator dump`).
            _clearAction = MakeAction (actions3, Resource.String.act_clear_list, delegate { DoClearList (); });

            // ФАЗА S13: кнопка `Menu` — триггер Android-адаптации контекстного меню узлов дерева:
            // ТЕМ ЖЕ `MakeAction` и в ТОМ ЖЕ третьем ряду (четвёртая, вес 1). Решения координатора
            // (спека S13 п.«Решения» 1-3): долгий тап остаётся выбором, `Open in Explorer` не
            // переносится, оформление — фреймворковый `AlertDialog` со `SetItems`; см. комментарий к
            // полю `_menuAction` выше и `DoMenu`/`MenuCore`/`ShowNodeMenuDialog` ниже.
            _menuAction = MakeAction (actions3, Resource.String.act_menu, delegate { DoMenu (); });

            // ФАЗА S15: кнопка `Undo` — ПЯТАЯ в ТОМ ЖЕ третьем ряду (вес 1, тот же `MakeAction`).
            // Активность — из `ActionState.CanUndo` (стек снапшотов непустой; флаг обновляет
            // рабочий поток при push/pop), гашение на время рабочего потока — через
            // `SetActionsEnabled`. Подпись ресурсная (`act_undo`, strings.xml) — контракт смока
            // `text=` (report.md §6).
            _undoAction = MakeAction (actions3, Resource.String.act_undo, delegate { DoUndo (); });

            _actionPanel.AddView (actions3);

            root.AddView (_actionPanel);

            // РЯД БРАУЗЕРА ФАЙЛОВ (фаза S20): поле ввода имени с подсказками + кнопка `Refresh`.
            // РАЗМЕЩЕНИЕ ЗАФИКСИРОВАНО (спека S20): ряд НАД списком, ОТДЕЛЬНЫМ LinearLayout'ом
            // между панелью действий и `_list` (в навигационный ряд кнопка не влезает — те же
            // причины, что у `Storage access`/`Search`; в tree-режиме весь ряд GONE — см.
            // `ShowDocumentTree`). Подсказки наполняет `TextChanged` через ЧИСТЫЙ предикат
            // `FileBrowser.FilterSuggestions` (порядок записей каталога; пустой префикс — пусто).
            _browserRow = new LinearLayout (this);
            _browserRow.Orientation = Orientation.Horizontal;

            _nameFilter = new AutoCompleteTextView (this);

            // HINT — ЛИТЕРАЛ (решение спеки S20 зафиксировано здесь): в strings.xml разрешена
            // ровно одна новая запись фазы (`act_refresh` — подпись кнопки), а hint — не подпись
            // кнопки: смоук-контракт `text=`/`hint=` допускает литерал (поле ищется в дампе и по
            // классу, и по hint). Значение строго ASCII.
            _nameFilter.Hint = "Name filter...";
            _nameFilter.SetTextSize (ComplexUnitType.Sp, 13f);
            _nameFilter.SetSingleLine (true);

            // Порог — 1 символ: дефолт AOSP AutoCompleteTextView = 2 (ИЗМЕРЕНО по исходникам AOSP
            // 14: `mThreshold = a.getInt (…, completionThreshold, 2)`), а подсказка обязана
            // появляться уже на первой букве ('L' → level.dat). При пустом тексте `enoughToFilter`
            // ложен → пустой префикс не показывает dropdown (канон спеки S20).
            // Свойство `Threshold` (не метод): Java-сеттер `setThreshold` в привязке Mono.Android
            // спроецирован как свойство (тот же класс ловушек, что `Visibility`/`InputType`, §6).
            _nameFilter.Threshold = 1;

            // Адаптер подсказок — фреймворковый `ArrayAdapter<string>`; layout строк dropdown —
            // системный `simple_dropdown_item_1line` (полное имя через `global::`: внутри
            // namespace `NBTExplorer.Android` короткое `Android.Resource` разрешилось бы во
            // вложенное пространство имён — CS0234, тот же урок, что у `InputTypes` выше).
            _nameSuggestions = new ArrayAdapter<string> (this,
                global::Android.Resource.Layout.SimpleDropDownItem1Line, new List<string> ());
            _nameFilter.Adapter = _nameSuggestions;

            // Наполнение подсказок: ЧИСТЫЙ предикат `FileBrowser.FilterSuggestions` по записям
            // ТЕКУЩЕГО каталога (`_browserEntries` — снимок из `Navigate`). Платформенный фильтр
            // ArrayAdapter прогоняет подсказки повторно (префикс уже учтён — результат тот же);
            // при пустом списке адаптер пуст, и dropdown не показывается (канон AOSP).
            _nameFilter.TextChanged += delegate {
                _suggestionNames.Clear ();
                _suggestionNames.AddRange (FileBrowser.FilterSuggestions (_browserEntries, _nameFilter.Text));

                _nameSuggestions.Clear ();

                foreach (string name in _suggestionNames)
                    _nameSuggestions.Add (name);

                _nameSuggestions.NotifyDataSetChanged ();
            };

            // Выбор подсказки = ТОТ ЖЕ исход, что тап по строке браузера: позиция даёт имя из
            // `_suggestionNames` (параллельный список — строки адаптера пересоздаются), имя
            // сопоставляется с записью каталога, исход — через общий `OpenBrowserEntry`.
            _nameFilter.ItemClick += delegate (object sender, AdapterView.ItemClickEventArgs e) {
                if (e.Position < 0 || e.Position >= _suggestionNames.Count)
                    return;

                OpenBrowserEntry (FindBrowserEntryByName (_suggestionNames[e.Position]));
            };

            // Кнопка `Refresh` (фаза S20) — в ТОМ ЖЕ ряду (размещение зафиксировано выше):
            // повторное перечисление ТЕКУЩЕГО каталога + пересборка адаптера + строка лога
            // перечисления прежнего формата (`dirs=`/`files=` — печататель `NbtProbeLog.Listing`
            // не менялся). Подпись — ИЗ strings.xml (контракт смока `text=`).
            _refreshButton = new Button (this);
            _refreshButton.Text = GetString (Resource.String.act_refresh);
            _refreshButton.SetTextSize (ComplexUnitType.Sp, 12f);
            _refreshButton.SetSingleLine (true);
            _refreshButton.Click += delegate { RefreshBrowser (); };

            // Поле получает вес 1 (растягивается), кнопка — wrap_content: подпись `Refresh`
            // короткая, weight-ряду не нужна.
            _browserRow.AddView (_nameFilter, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));
            _browserRow.AddView (_refreshButton, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));

            root.AddView (_browserRow);

            _list = new ListView (this);
            _list.ItemClick += OnItemClick;

            // Долгий тап = выбор узла (фаза S8). В AdapterView короткий и долгий обработчики
            // раздельные, поэтому раскрытие/сворачивание и выбор узла не мешают друг другу.
            _list.ItemLongClick += OnItemLongClick;

            // Вес строки списка в вертикальном LinearLayout: конструктор LayoutParams(int, int, …)
            // в привязке Mono.Android принимает int-вес, поэтому вес задаётся свойством Weight (float).
            LinearLayout.LayoutParams listParams = new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent, 0);
            listParams.Weight = 1f;
            root.AddView (_list, listParams);

            SetContentView (root);
        }

        // Кнопка действия: подпись — ИЗ `Resources/values/strings.xml` (по тексту кнопка ищется в
        // `uiautomator dump`), по умолчанию выключена: активность выставляет `ApplyActionState`
        // по возможностям модели (ТЗ фазы S8 п.4).
        private Button MakeAction (LinearLayout row, int labelRes, Action handler)
        {
            Button button = new Button (this);
            button.Text = GetString (labelRes);
            button.SetTextSize (ComplexUnitType.Sp, 12f);
            button.SetSingleLine (true);
            button.Enabled = false;
            button.Click += delegate { handler (); };

            row.AddView (button, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));

            return button;
        }

        // Кнопка панели поиска: тот же стиль, что `MakeAction` (подпись ИЗ `strings.xml`, по умолчанию
        // выключена, вес 1), но compact — вторым рядом идут пять кнопок (≈74 dp на кнопку на узком
        // экране), поэтому шрифт 11 sp, снят `minWidth` и урезан горизонтальный отступ. Подпись всё
        // равно обязана быть ресурсной: по ней кнопка ищется в `uiautomator dump` (report.md §6).
        private Button MakeSearchAction (LinearLayout row, int labelRes, Action handler)
        {
            Button button = new Button (this);
            button.Text = GetString (labelRes);
            button.SetTextSize (ComplexUnitType.Sp, 11f);
            button.SetSingleLine (true);
            button.SetMinWidth (0);
            button.SetPadding (Dp (2), button.PaddingTop, Dp (2), button.PaddingBottom);
            button.Enabled = false;
            button.Click += delegate { handler (); };

            row.AddView (button, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));

            return button;
        }

        private void OnItemClick (object sender, AdapterView.ItemClickEventArgs e)
        {
            // Режим дерева: короткий тап = toggle Expand()/Collapse() — тоже в рабочем потоке
            // (у region-узлов Expand() читает файл, поэтому на UI-потоке его быть не должно).
            if (_treeMode) {
                NbtTreeRow row = (_treeAdapter != null) ? _treeAdapter.RowAt (e.Position) : null;
                if (row == null || row.Node == null)
                    return;

                int position = e.Position;
                bool expanded = row.Node.IsExpanded;   // только флаг модели — IO нет

                RunModelAction (expanded ? "collapse" : "expand", row.Node, delegate (DataNode node) {
                    ActionOutcome outcome = ToggleTreeNodeCore (node);
                    outcome.RestorePosition = position;
                    return outcome;
                });

                return;
            }

            FileBrowserEntry entry = (_adapter != null) ? _adapter.EntryAt (e.Position) : null;
            if (entry == null)
                return;

            // ФАЗА S20: исход — общий `OpenBrowserEntry`: ТОТ ЖЕ исход для тапа по строке
            // браузера и для выбора подсказки поля ввода имени (канон S11a-подтверждений каталога
            // и открытие документов — без изменений).
            OpenBrowserEntry (entry);
        }

        // Исход тапа по строке браузера файлов (фаза S20 — ЕДИНЫЙ источник для тапа по строке
        // и для выбора подсказки `AutoCompleteTextView`): каталог → подтверждение грязного
        // документа + переход; файл → открытие документа.
        private void OpenBrowserEntry (FileBrowserEntry entry)
        {
            if (entry == null)
                return;

            if (entry.IsDirectory) {
                // ФАЗА S11a: вход в другой каталог роняет открытый документ → десктопный канон
                // `Open new folder anyway?` (`MainForm.cs:181`). Отказ = остаться в текущем каталоге
                // с тем же документом и деревом.
                string dir = entry.Path;
                ConfirmThenProceed ("confirm folder", NbtConfirmLogic.ActionOpenDir, delegate {
                    ClearDocument ();
                    Navigate (dir);
                    SetSummary (BuildSummaryText ());
                });
                return;
            }

            // ФАЗА S11a: подтверждение «открыть новый файл» / «перезагрузить этот файл» живёт внутри
            // `OpenDocument` — оно обязано выполниться ДО обращения к модели, в том же рабочем потоке.
            // Прочий файл (не NBT) — канонический отказ открытия существующим печатателем.
            OpenDocument (entry.Path, 0, null);
        }

        // Запись браузера по имени подсказки (фаза S20): имена записей каталога уникальны, а
        // подсказка приходит из `FileBrowser.FilterSuggestions` — то есть это имя ОДНОЙ из
        // записей `_browserEntries`; сопоставление точное (Ordinal).
        private FileBrowserEntry FindBrowserEntryByName (string name)
        {
            if (string.IsNullOrEmpty (name))
                return null;

            foreach (FileBrowserEntry entry in _browserEntries) {
                if (entry != null && string.Equals (entry.Name, name, StringComparison.Ordinal))
                    return entry;
            }

            return null;
        }

        // фаза S20: обновление папки — повторное перечисление ТЕКУЩЕГО каталога браузера
        // (`FileBrowser.List`) + пересборка адаптера + строка лога перечисления прежнего формата
        // (`dirs=`/`files=` — печататель `NbtProbeLog.Listing` НЕ менялся; формат строки лога
        // перечисления прежний). Реализация — через `Navigate`: тот же путь перечисления/печати,
        // что у перехода и возврата в браузер; состояние дерева не затрагивается (браузерный
        // режим).
        private void RefreshBrowser ()
        {
            if (string.IsNullOrEmpty (_currentDir))
                return;

            Navigate (_currentDir);
        }

        // Сброс поля ввода имени (фаза S20): текст и подсказки очищаются — старые подсказки
        // относятся к прежнему каталогу; пустой префикс не показывает dropdown (канон спеки S20).
        private void ResetNameFilter ()
        {
            if (_nameFilter != null && _nameFilter.Text.Length > 0)
                _nameFilter.Text = "";   // TextChanged пересчитает подсказки (пустой префикс — пусто)

            _suggestionNames.Clear ();

            if (_nameSuggestions != null) {
                _nameSuggestions.Clear ();
                _nameSuggestions.NotifyDataSetChanged ();
            }
        }

        // Долгий тап по строке дерева = ПЕРЕКЛЮЧЕНИЕ узла в наборе выбора и назначение его первичным
        // (фаза S11b; роль «Ctrl+клик» на десктопном `MultiSelectTreeView`, на касании модификатора
        // нет). Одиночный тап — прежняя навигация (`Expand`/`Collapse`/переход), выбор он не меняет.
        // Во время занятого рабочего потока (`_busy`) выбор игнорируется, иначе рабочий поток
        // посчитает флаги возможностей для одного набора, а покажутся они для другого.
        private void OnItemLongClick (object sender, AdapterView.ItemLongClickEventArgs e)
        {
            if (!_treeMode || _busy)
                return;

            NbtTreeRow row = (_treeAdapter != null) ? _treeAdapter.RowAt (e.Position) : null;
            if (row == null || row.Node == null)
                return;

            e.Handled = true;
            ToggleNodeSelection (row.Node);
        }

        // Одиночный выбор узла (прежний вход S8, используется и курсором поиска, и скриптовым вводом):
        // набор становится РОВНО {узел}, то есть поведение и лог S8 сохранены полностью — печатается
        // та же одиночная строка `NBTE-SELECT <nodePath>`, что и раньше. Рядом печатается строка
        // СОСТОЯНИЯ набора (`action=add`): если до этого было выбрано несколько тегов, именно она
        // честно показывает, что набор сузился до одного (отдельной строки `clear` здесь нет:
        // одна пользовательская операция = одна строка состояния).
        private void SelectNode (DataNode node)
        {
            if (node == null) {
                ClearSelection ();
                return;
            }

            _selection.Clear ();
            _selection.Add (NodePathOf (node));
            _selected = node;

            if (_treeAdapter != null) {
                _treeAdapter.SetSelected (node);
                _treeAdapter.SetSelectedPaths (_selection.Paths ());
            }

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Visible;

            NbtProbeLog.Selected (node);
            PrintSelectionState (DocumentProbePath (_treeRoot), NbtProbeLog.SelOpAdd, NodePathOf (node));

            _statusNote = "selected: " + node.NodePath;
            SetActionsEnabled (false);
            SetSummary (BuildSummaryText ());

            // Возможности узла считывает рабочий поток (часть свойств модели читает буфер и тип
            // значений списка).
            RefreshActionState ();
        }

        // Переключение узла в наборе (долгий тап). `NbtSelection.Toggle` добавляет узел и делает его
        // первичным либо снимает его, передав первичность последнему оставшемуся.
        //
        // Лог: одиночная строка S8 (`NBTE-SELECT <nodePath>`) печатается ТОЛЬКО когда узел СТАЛ
        // выбранным. Прежняя строка означает «этот узел выбран», поэтому на снятии она была бы
        // неправдой — снятие описывает только строка состояния (`action=toggle`, в `count=`/`paths=`
        // видно, что узла больше нет в наборе). Формат S8 при этом не тронут ни на символ.
        private void ToggleNodeSelection (DataNode node)
        {
            string path = NodePathOf (node);

            // Направление переключения определяется ДО вызова: у `Toggle` ОДИН осмысленный исход
            // (`Applied`), а активности нужно лишь знать, стал узел выбранным или снят — от этого
            // зависит, печатать ли прежнюю одиночную строку выбора S8 (см. комментарий выше).
            bool added = !_selection.Contains (path);
            SelectionOp op = _selection.Toggle (path);

            if (op == SelectionOp.InvalidArgument)
                return;

            _selected = PrimaryNodeOfSelection (node, path);

            if (_treeAdapter != null) {
                _treeAdapter.SetSelected (_selected);
                _treeAdapter.SetSelectedPaths (_selection.Paths ());
            }

            if (_actionPanel != null)
                _actionPanel.Visibility = (_selection.Count > 0) ? ViewStates.Visible : ViewStates.Gone;

            if (added)
                NbtProbeLog.Selected (node);

            PrintSelectionState (DocumentProbePath (_treeRoot), NbtProbeLog.SelOpToggle, path);

            _statusNote = SelectionStatusNote (path);
            SetActionsEnabled (false);
            SetSummary (BuildSummaryText ());

            RefreshActionState ();
        }

        // Полный сброс выбора (смена документа, выход из дерева, `Done`, отказ от несуществующего
        // узла). Строка состояния печатается ТОЛЬКО если набор реально был непустым: «сброс пустого
        // набора» — не событие, и лишняя строка ломала бы правило «одна строка на изменение».
        private void ClearSelection ()
        {
            // `NoChange` (набор уже пуст) — не событие: лишняя строка ломала бы правило «одна
            // строка состояния на изменение» (этот путь вызывается и при каждом открытии, и при
            // `Done` уже без выбора).
            bool changed = _selection.Clear () == SelectionOp.Applied;

            _selected = null;

            if (_treeAdapter != null) {
                _treeAdapter.SetSelected (null);
                _treeAdapter.SetSelectedPaths (null);
            }

            if (changed)
                PrintSelectionState (DocumentProbePath (_treeRoot), NbtProbeLog.SelOpClear, null);
        }

        // Сброс набора при СМЕНЕ ДОКУМЕНТА. Вызывается из рабочего потока (путь `OpenDocument`,
        // сразу после подтверждения и перед чтением нового файла): здесь нельзя трогать адаптер
        // (`NotifyDataSetChanged` требует UI-потока), поэтому подсветка строк синхронизируется
        // позже — в `RebuildTree` через `SyncSelectionChrome`.
        private void ResetSelectionForDocumentChange ()
        {
            // `NoChange` (набор уже пуст) — строки нет: это не событие пользователя, а внутренний
            // сброс перед чтением нового файла
            if (_selection.Clear () != SelectionOp.Applied)
                return;

            PrintSelectionState (_document != null ? _document.FilePath : null, NbtProbeLog.SelOpClear, null);
        }

        // Подсветка строк выбора после очередной пересборки плоского списка: и первичный узел
        // (цвет фазы S8), и остальные члены набора (светлый оттенок фазы S11b). Вызывается из
        // `RebuildTree`, то есть выбор переживает пересборку, `Expand`/`Collapse` и возврат из
        // браузера в дерево.
        private void SyncSelectionChrome ()
        {
            if (_treeAdapter == null)
                return;

            _treeAdapter.SetSelected (_selected);
            _treeAdapter.SetSelectedPaths (_selection.Paths ());
        }

        // Единая точка печати строки СОСТОЯНИЯ набора (формат — только в `NbtProbeLog.cs`).
        // `<docPath>` — путь ФАЙЛА документа (тот же, что у `NBTE-TREE`/`NBTE-SAVE`), а не узла.
        private void PrintSelectionState (string docPath, string action, string nodePath)
        {
            NbtProbeLog.SelectionState (docPath, action, nodePath,
                                        _selection.Count, _selection.Primary, _selection.Describe ());
        }

        // Первичный узел набора после переключения. Ссылка на узел, к которому пришёл тап, известна
        // сразу; если первичным стал ДРУГОЙ узел набора, он ищется среди строк дерева по пути
        // (строки уже раскрыты, иначе узел был бы не виден). `null` — набор пуст.
        private DataNode PrimaryNodeOfSelection (DataNode touched, string touchedPath)
        {
            string primary = _selection.Primary;

            if (string.IsNullOrEmpty (primary))
                return null;

            if (touched != null && primary == touchedPath)
                return touched;

            if (_treeAdapter != null) {
                for (int i = 0; i < _treeAdapter.Count; i++) {
                    NbtTreeRow row = _treeAdapter.RowAt (i);

                    if (row != null && row.Node != null && row.Node.NodePath == primary)
                        return row.Node;
                }
            }

            // Первичный узел ещё не виден в списке (например, узел добавлен скриптовым
            // `selectprimary:` до пересборки): `_selected` остаётся прежним, только если он всё ещё
            // в наборе, иначе — null, чтобы одиночные операции не работали над снятым тегом.
            if (_selected != null && _selection.Contains (NodePathOf (_selected)))
                return _selected;

            return null;
        }

        // Заметка о выборе: для одного тега — прежняя формулировка S8, для нескольких — число и
        // первичный тег (иначе пользователь не понял бы, к кому относятся `Edit`/`Copy`/`Paste`).
        private string SelectionStatusNote (string touchedPath)
        {
            if (_selection.Count == 0)
                return "selection cleared: " + (string.IsNullOrEmpty (touchedPath) ? "-" : touchedPath);

            if (_selection.Count == 1)
                return "selected: " + _selection.Primary;

            return "selected: " + _selection.Count + " tags, primary: " + _selection.Primary;
        }

        private void GoUp ()
        {
            string parent = ParentDirectory (_currentDir);
            if (parent == null)
                return;

            // ФАЗА S11a: родительский каталог роняет открытый документ → тот же десктопный канон,
            // что у входа в каталог (`Open new folder anyway?`, `MainForm.cs:181`). Отказ = никуда не
            // идти: текущий каталог, документ и дерево остаются как были.
            ConfirmThenProceed ("confirm up", NbtConfirmLogic.ActionOpenDir, delegate {
                // Документ относится к прежнему каталогу — уходя в родительский, дерево сбрасываем.
                ClearDocument ();
                Navigate (parent);
                SetSummary (BuildSummaryText ());
            });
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
                _treeMode = false;
                _pathLabel.Text = "dir: " + dir + "   [" + dirs + " dirs, " + files + " files]";

                // фаза S20: записи нового каталога — источник подсказок поля ввода имени;
                // введённый фильтр сбрасывается (старые подсказки относятся к прежнему каталогу).
                _browserEntries = entries;
                ResetNameFilter ();

                // фаза S20: ряд браузера (поле ввода + `Refresh`) виден в браузере файлов.
                if (_browserRow != null)
                    _browserRow.Visibility = ViewStates.Visible;

                _upButton.Enabled = ParentDirectory (dir) != null;
                _filesButton.Enabled = false;

                if (_actionPanel != null)
                    _actionPanel.Visibility = ViewStates.Gone;

                // фаза S9b-2: смена каталога — панель поиска тоже прячем (документ относится к
                // прежнему каталогу, а висящая панель с рабочими кнопками search-домена осталась бы
                // над списком чужого каталога).
                HideSearchPanel ();

                NbtProbeLog.Listing (dir, dirs, files);
            } catch (Exception e) {
                SetSummary ("LIST FAILED " + dir + " " + e.GetType ().Name + ": " + e.Message);
            }
        }

        // Открытие файла платформо-независимой моделью: реестр типов → резерв NbtFileDataNode.
        // `autoExpandDepth > 0` — автоматическое раскрытие дерева ДО первой пересборки списка
        // (чтобы на первичное раскрытие была РОВНО ОДНА строка NBTE-TREE, а не несколько).
        //
        // ФАЗА S8: открытие (чтение файла + ленивое раскрытие) и скриптованные операции `nbte-act`
        // выполняются в ОДНОМ рабочем потоке — это и требование «никаких операций модели на
        // UI-потоке», и гарантия порядка `NBTE-OPEN → NBTE-TREE → NBTE-EDIT …` в логе.
        // `actions == null` — обычный интерактивный путь.
        //
        // ФАЗА S11a: если уже открыт ГРЯЗНЫЙ документ, открытие другого (или перезагрузка этого же
        // файла) сначала подтверждается — строка подтверждения печатается ДО `NBTE-OPEN`, а при отказе
        // открытие вообще не начинается (прежний документ, выбор и курсор поиска остаются как были).
        // В скриптовом режиме (`actions != null`) подтверждение отвечает само: авто-ответ
        // «подтверждаем», отказ — extra `nbte-confirm=deny`.
        private void OpenDocument (string path, int autoExpandDepth, List<NbtEditScript.EditAction> actions)
        {
            if (!BeginBusy ("open " + path))
                return;

            // фаза S9b: новый документ = новый набор объектов модели, поэтому старый обход поиска
            // аннулируется ДО открытия (на UI-потоке трогаются только ссылки-поля, модель не читается).
            // Снимок выбора нужен, чтобы рабочий поток не обращался к `_selected` (UI-поле).
            // ФАЗА S11a: сам сброс перенесён в рабочий поток ПОСЛЕ подтверждения — при отказе
            // состояние не должно меняться вовсе (курсор поиска обязан пережить отказ).
            DataNode selection = _selected;
            ScriptScope scope = CaptureScope ();

            // ФАЗА S14: снимок корня СТАРОГО дерева для сохранения его состояния перед потерей
            // документа (смена файла/каталога или перезагрузка). Чтение поля на UI-потоке —
            // тот же приём, что у снимка `selection` выше; сама модель в рабочем потоке ещё
            // не тронута, обход сделан ниже в `SaveTreeStateCore`.
            DataNode oldRoot = _treeRoot;

            // ФАЗА S11a: снимок «что теряется/перезагружается» ДО подтверждения. Читаются поля и
            // флаг модели без IO (тот же приём, что индикатор `* unsaved changes` в `StatusLine`).
            // Токен подтверждения различает десктопные случаи: ДРУГОЙ файл — `openfile`
            // (`Open new file anyway?`), ТОТ ЖЕ файл — `refresh` (`Refresh data anyway?`,
            // `NodeTreeController.cs:407`, то есть перезагрузка узла с диска с потерей правок).
            DataNode losingDoc = DocumentNode ();
            string losingPath = DocumentProbePath (losingDoc);
            bool losingModified = IsDocumentModified (losingDoc);
            string confirmAction = SameDocumentPath (losingPath, path)
                ? NbtConfirmLogic.ActionRefresh
                : NbtConfirmLogic.ActionOpenFile;
            bool scripted = (actions != null && actions.Count > 0);

            Task.Run (delegate {
                DocumentOpenResult result = null;
                string note = null;

                // ФАЗА S11a: подтверждение выполняется ДО всякой работы с моделью — именно открытие
                // другого файла (или перезагрузка этого) теряет несохранённые изменения. Рабочий поток
                // тот же, что и для всех блокирующих форм (§6 фазы S8). В скриптовом режиме ответ
                // автоматический: «подтверждаем» либо отказ при extra `nbte-confirm=deny`.
                if (NbtConfirmLogic.ShouldConfirm (losingModified, confirmAction)) {
                    if (scripted && _formHost != null)
                        _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());

                    bool allowed = ConfirmLoseCore (losingDoc, losingPath, confirmAction, losingModified);

                    if (scripted && _formHost != null)
                        _formHost.ClearAutoReply ();

                    if (!allowed) {
                        note = scripted
                            ? "nbte-act: перезагрузка открытого документа отклонена (nbte-confirm=deny)"
                            : NbtConfirmLogic.CancelledNote (confirmAction);

                        // активность кнопок возвращается тем же расчётом, что и после любой операции:
                        // `BeginBusy` их гасил, а отказ не обязан ничего пересчитывать в модели
                        ActionState declined = CaptureActionState (selection, losingDoc, scope, _searchRules, _undoAvailable);
                        _rulesSummaryCache = declined.RulesSummary;

                        RunOnUiThread (delegate {
                            EndBusy ();
                            ApplyActionState (declined);
                            _statusNote = note;
                            SetSummary (BuildSummaryText ());
                        });
                        return;
                    }
                }

                // ФАЗА S14: сохранить состояние СТАРОГО документа перед его потерей (смена
                // документа или перезагрузка того же файла). Снимок берётся ДО сброса набора
                // выбора — набор и первичный узел часть состояния. Рабочий поток уже держится
                // `OpenDocument`, поэтому запись prefs выполняется прямо здесь (`SharedPreferences`
                // потокобезопасен; модель с UI-потока не читается — обход в `SaveTreeStateCore`).
                if (oldRoot != null && _document != null && !string.IsNullOrEmpty (losingPath))
                    SaveTreeStateForDocumentChange (oldRoot, losingPath);

                ResetSearchRuntime ();

                // ФАЗА S11b: новый документ = новые объекты модели и новые пути, поэтому набор выбора
                // сбрасывается ЗДЕСЬ же (в рабочем потоке, после подтверждения и до чтения файла):
                // при отказе выше состояние не меняется вовсе, а пути старого документа в новом
                // дереве разыменовались бы в чужие теги.
                ResetSelectionForDocumentChange ();

                // ФАЗА S15: СТАРЫЙ документ теряется — его снапшоты больше не относятся ни к
                // какому открытому документу: файлы удаляются с диска, стек и флаг гейта
                // сбрасываются (кнопка `Undo` погаснет до первой мутации нового документа).
                ClearUndoStack ();

                try {
                    result = NbtDocumentOpener.Open (path);

                    if (result.IsSuccess) {
                        NbtProbeLog.Opened (path, result.Node, result.ChildCount);

                        if (result.IsRegion)
                            NbtProbeLog.Region (path, result.Node, result.ChunkCount);

                        if (autoExpandDepth > 0)
                            AutoExpandToDepth (result.Node, 0, autoExpandDepth);

                        // ФАЗА S14: восстановить состояние дерева этого документа (если запись
                        // есть). Ключ записи — путь документа (тот же, что у хуков сохранения:
                        // `FilePath`), поэтому повторное открытие того же файла возвращает
                        // раскрытие, набор выбора и primary. Рабочий поток тот же — модель
                        // (`Expand ()`, `FindByPath`) трогать с UI-потока нельзя.
                        string stateKey = !string.IsNullOrEmpty (result.FilePath) ? result.FilePath : path;

                        RestoreTreeStateCore (result.Node, stateKey);
                    }
                } catch (Exception e) {
                    NbtProbeLog.Failure (path, "open: " + e.GetType ().Name + ": " + e.Message);
                    note = "OPEN FAILED " + path + ": " + e.GetType ().Name + ": " + e.Message;
                }

                if (actions != null && actions.Count > 0) {
                    if (result != null && result.IsSuccess)
                        note = RunScriptedActions (result.Node, path, result.TagsRoot, selection, actions);
                    else
                        note = "nbte-act: документ не открыт, операции пропущены";
                }

                string capturedNote = note;
                DocumentOpenResult captured = result;

                RunOnUiThread (delegate {
                    EndBusy ();
                    FinishOpen (captured);

                    if (capturedNote != null)
                        _statusNote = capturedNote;

                    SetSummary (BuildSummaryText ());
                });
            });
        }

        // Пост-обработка результата открытия на UI-потоке: сводка, состояние дерева, кнопки.
        private void FinishOpen (DocumentOpenResult result)
        {
            if (result == null)
                return;

            // Сводка открытого документа живёт, пока пользователь не уйдёт в другой каталог:
            // onResume не должен её затирать (иначе строка-сводка исчезает сразу после открытия).
            _openSummary = result.Summary ();

            // Каталог (`DirectoryDataNode`) остаётся в режиме браузера: дерево каталогов — не теги.
            // Неудачное открытие — тоже браузер (список не меняется, NBTE-FAIL уже напечатан модельным
            // открывателем).
            if (!result.IsSuccess || result.Node is DirectoryDataNode) {
                _document = null;
                _treeRoot = null;
                _treeButton.Enabled = false;
                ClearSelection ();
                SetActionsEnabled (false);
                SetSummary (BuildSummaryText ());
                return;
            }

            _document = result;

            // Корень дерева = узел ДОКУМЕНТА (`result.Node`, например NbtFileDataNode), а не
            // `result.TagsRoot`: десктоп показывает в дереве именно файл-узел, а `TagsRoot`
            // (compound `Data`) нужен только для счётчика `rootChildren` в NBTE-OPEN (report.md §3).
            _treeRoot = result.Node;

            ShowDocumentTree ();

            // ФАЗА S14: если состояние дерева восстановлено, первичный узел набора подбирается
            // из плоского списка по пути и становится `_selected` (поле UI — выставляется здесь;
            // рабочий поток восстановил только сам набор и раскрытие). Подсветка всех выбранных
            // строк уже сделана `RebuildTree` → `SyncSelectionChrome` внутри `ShowDocumentTree`.
            if (_treeStateRestored) {
                _treeStateRestored = false;
                _selected = PrimaryNodeOfSelection (null, null);
            }

            // фаза S9b: курсор поиска подсвечивается ПОСЛЕ первой пересборки плоского списка и ДО
            // пересчёта кнопок — тогда `ApplyActionState` считает возможности именно для найденного
            // узла. Раскрытие цепочки родителей выполнено в рабочем потоке (`RevealNodeCore`), здесь
            // только подсветка строки и прокрутка списка.
            ApplyPendingSelection ();

            RefreshActionState ();
        }

        // Вход в режим дерева: переприсоединить адаптер и пересобрать плоский список (одна NBTE-TREE).
        private void ShowDocumentTree ()
        {
            if (_treeRoot == null)
                return;

            if (_treeAdapter == null)
                _treeAdapter = new NbtTreeAdapter (this, Density);

            if (!ReferenceEquals (_list.Adapter, _treeAdapter))
                _list.Adapter = _treeAdapter;

            _treeMode = true;
            _treeButton.Enabled = true;
            _filesButton.Enabled = true;

            // фаза S20: в tree-режиме поле ввода имени и кнопка `Refresh` СКРЫТЫ — они живут
            // только в браузере файлов (фиксация размещения по спеке S20: строка НАД списком,
            // видимость переключается здесь и в `Navigate`).
            if (_browserRow != null)
                _browserRow.Visibility = ViewStates.Gone;

            RebuildTree ();

            // фаза S9b-2: возврат в дерево из браузера (кнопка `Tree`) обязан возвращать и панель
            // поиска в рабочее состояние: `ShowBrowser` гасит кнопки, а `ApplyActionState` здесь не
            // вызывается (обращения к модели нет, и оно не нужно — `_canSearchDocument` не менялся).
            ApplySearchActionState ();
        }

        // Возврат в режим браузера: список текущего каталога перечисляется заново (одна NBTE-LIST),
        // состояние раскрытия дерева при этом НЕ теряется — модель держит его в DataNode.
        private void ShowBrowser ()
        {
            _treeMode = false;
            _treeButton.Enabled = (_treeRoot != null);

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

            // фаза S9b-2: в браузере панель поиска не нужна (`Find`/`Replace` работают над деревом
            // тегов); состояние обхода при этом НЕ сбрасывается — возврат в дерево кнопкой `Tree`
            // продолжает тот же курсор.
            HideSearchPanel ();

            // ФАЗА S11b: уход из дерева роняет набор выбора. Панель действий скрыта, а строк дерева в
            // списке нет — набор «за окном» был бы скрытым состоянием: `Delete` удалил бы теги,
            // которые пользователь уже не видит. Возврат кнопкой `Tree` начинается с чистого набора
            // (подсветка первичного узла снята тем же сбросом).
            ClearSelection ();

            if (!string.IsNullOrEmpty (_currentDir))
                Navigate (_currentDir);

            SetSummary (BuildSummaryText ());
        }

        // Пересборка плоского списка видимых узлов. РОВНО одна строка NBTE-TREE на пересборку
        // (ТЗ фазы S7): вызывается из ShowDocumentTree и из продолжения рабочего потока после
        // тапа/операции. Обход читает только состояние модели (`IsExpanded`, `NodeDisplay`) —
        // никакого IO, поэтому UI-поток здесь допустим: ТЗ фазы S8 п.4 прямо предписывает
        // `RunOnUiThread(() => RebuildTree())`.
        private void RebuildTree ()
        {
            if (_treeRoot == null)
                return;

            List<NbtTreeRow> rows = NbtTreeAdapter.Flatten (_treeRoot);

            if (_treeAdapter == null)
                _treeAdapter = new NbtTreeAdapter (this, Density);

            _treeAdapter.SetRows (rows);

            // фаза S11b: выбор (первичный узел и весь набор) обязан переживать пересборку списка —
            // `NbtTreeRow` создаются заново, а подсветка держится на `_selected` и на путях набора.
            SyncSelectionChrome ();

            int expanded = NbtTreeAdapter.CountExpanded (rows);
            int maxDepth = NbtTreeAdapter.MaxDepth (rows);
            string docPath = (_document != null) ? _document.FilePath : _treeRoot.NodePath;

            _pathLabel.Text = "tree: " + docPath + "   [" + rows.Count + " visible, " + expanded + " expanded]";
            _upButton.Enabled = ParentDirectory (_currentDir) != null;

            NbtProbeLog.Tree (docPath, rows.Count, expanded, maxDepth);
        }

        // Тап по строке дерева: раскрыть/свернуть узел (тело работает в рабочего потока, пересборка
        // списка — на UI). Правка/создание/удаление/rename — кнопками панели (фаза S8).
        private ActionOutcome ToggleTreeNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // Тап по листу (детей нет и не предвидится) игнорируется: пересборка ничего бы не изменила,
            // а лишняя NBTE-TREE в логе сломала бы правило «одна строка на пересборку».
            if (!node.IsExpanded && !node.HasUnexpandedChildren) {
                outcome.Rebuild = false;
                outcome.Note = "no children: " + node.NodePath;
                return outcome;
            }

            if (node.IsExpanded) {
                // Легаси-модель: `Collapse()` молча отказывает, если узел изменён (`IsModified`) —
                // признак проверяется по факту, а не по намерению (после правок фазы S8 этот путь реален).
                node.Collapse ();

                if (!node.IsExpanded) {
                    NbtProbeLog.Collapsed (node);
                    outcome.Rebuild = true;
                    outcome.Note = "collapsed: " + node.NodePath;
                    return outcome;
                }

                outcome.Rebuild = false;
                outcome.Note = "collapse refused (IsModified): " + node.NodePath;
                return outcome;
            }

            try {
                node.Expand ();
            } catch (Exception e) {
                // Ленивое чтение может упасть на битом поддереве (например chunk в region-файле).
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "EXPAND FAILED " + node.NodePath;
                return outcome;
            }

            if (node.IsExpanded) {
                NbtProbeLog.Expanded (node, node.Nodes.Count);
                outcome.Rebuild = true;
                outcome.Note = "expanded: " + node.NodePath;
            } else {
                outcome.Rebuild = false;
            }

            return outcome;
        }

        // Автоматическое раскрытие (для `nbte-tree`): узлы глубины `depth < maxDepth`, то есть при
        // maxDepth = 2 раскрываются корень (0) и его дети (1), а в списке видны строки глубины <= 2.
        // NBTE-EXPAND здесь НЕ печатается: это первичное раскрытие, а не действие пользователя, —
        // факт фиксирует единственная NBTE-TREE после первой пересборки (формат — NbtProbeLog.cs).
        private static void AutoExpandToDepth (DataNode node, int depth, int maxDepth)
        {
            if (node == null || depth >= maxDepth)
                return;

            try {
                node.Expand ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                return;
            }

            foreach (DataNode child in node.Nodes)
                AutoExpandToDepth (child, depth + 1, maxDepth);
        }

        // Выход из режима дерева со сбросом документа (ушли в другой каталог).
        private void ClearDocument ()
        {
            _document = null;
            _treeRoot = null;
            _treeMode = false;
            _openSummary = null;
            _treeButton.Enabled = false;

            ClearSelection ();

            // фаза S15: выход из режима дерева теряет документ — стек снапшотов очищается
            // (файлы удаляются с диска, флаг гейта снимается; undo для закрытого документа
            // невозможен в принципе).
            ClearUndoStack ();

            // фаза S9b: состояние поиска привязано к объектам модели закрытого документа
            // (`ISearchState.RootNode`, итератор обхода, узел-курсор) — при смене/закрытии
            // обязательен полный сброс, иначе `findnext` продолжал бы обход мёртвого дерева.
            // Правила и множество замен остаются: они от документа не зависят (десктопная
            // `FindReplace` живёт между открыми файлов).
            ResetSearchRuntime ();

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

            // фаза S9b-2: панель поиска скрывается вместе с документом; флаг «есть корень поиска»
            // снимается ЗДЕСЬ же, иначе кнопка `Search` осталась бы активной над каталогом, где
            // открывать уже нечего (`ApplyActionState` пересчитает его только при следующем
            // обращении к модели).
            _canSearchDocument = false;
            HideSearchPanel ();
        }

        // ============================================================
        //  ФАЗА S14: сохранение состояния дерева между запусками
        // ============================================================
        //
        // Android-extra (десктопного аналога нет): для каждого документа переживают перезапуск
        // (а) список раскрытых узлов (канонические `NodePath`), (б) набор выбора (пути +
        // `Primary`); позиция прокрутки НЕ сохраняется (осознанно). Хранилище — фреймворковые
        // `SharedPreferences` (БЕЗ AndroidX): prefs-файл `nbte_tree_state` (константа
        // `TreeStatePrefsName` выше), ключ = путь документа. Канон записи — ЧИСТЫЙ слой
        // `NbtTreeStateLogic` (три секции через '\u001E' — ASCII RECORD SEPARATOR, пути внутри
        // секции через '\u001F'; УРОК СМОУКА S14b: разделитель '\n' ЛОМАЕТСЯ платформенным
        // XML-writer'ом `SharedPreferences` — значение с переводом строки читается с лишними
        // хвостовыми пробелами, поэтому секции делятся '\u001E', который writer не экранирует).
        //
        // Поток-дисциплина (решение 1 спеки S14): модель (`IsExpanded`-обход, `Expand ()`,
        // `FindByPath`) трогается ТОЛЬКО в рабочем потоке, поэтому
        //   * `SaveTreeStateCore` — снимок в рабочем потоке и возврат готовой строки; запись
        //     prefs в UI-продолжении (путь `OnPause`) или прямо в рабочем (путь смены документа,
        //     где рабочего потока достаточно и UI-продолжения до чтения нового файла нет);
        //   * `RestoreTreeStateCore` — чтение записи, мутации модели и печать строки — всё в
        //     рабочем потоке `OpenDocument`; UI-продолжение (`FinishOpen`) лишь подбирает
        //     первичный узел `_selected` из плоского списка.
        //
        // Печать: ровно одна `NBTE-STATE … action=save|restore …` на каждое сохранение и на
        // каждое восстановление (печататель `NbtProbeLog.State`, формат — только в нём).
        // Тихая ветка «записи нет» строки НЕ печатает вовсе (решение 2 спеки S14).

        // Точка сохранения из `OnPause` (UI-поток): снимок — в рабочем потоке, запись prefs и
        // печать — в UI-продолжении (без блокировки UI дольше одной записи prefs).
        private void SaveTreeStateOnPause ()
        {
            DataNode root = _treeRoot;
            string docPath = _document.FilePath;

            if (root == null || string.IsNullOrEmpty (docPath))
                return;

            Task.Run (delegate {
                string error;
                int expandedCount;
                int selectedCount;
                string data = SaveTreeStateCore (root, out error, out expandedCount, out selectedCount);
                string capturedError = error;

                RunOnUiThread (delegate {
                    PersistTreeState (docPath, data, capturedError, expandedCount, selectedCount);
                });
            });
        }

        // Точка сохранения СТАРОГО документа перед его сменой/перезагрузкой (вызывается из
        // рабочего потока `OpenDocument` до сброса выбора и до чтения нового файла): снимок
        // и запись prefs в одном месте — отдельного UI-продолжения до открытия нового документа
        // нет, а `SharedPreferences` потокобезопасен.
        private void SaveTreeStateForDocumentChange (DataNode root, string docPath)
        {
            string error;
            int expandedCount;
            int selectedCount;
            string data = SaveTreeStateCore (root, out error, out expandedCount, out selectedCount);

            PersistTreeState (docPath, data, error, expandedCount, selectedCount);
        }

        // Ядро снимка (ТОЛЬКО рабочий поток): раскрытые пути (порядок обхода `Flatten`) + пути
        // набора выбора + primary → каноническая строка записи (`NbtTreeStateLogic.Serialize`).
        // Мутиций и IO нет: читаются только признаки модели (`IsExpanded`, `NodePath`, дети)
        // и КОПИЯ набора выбора (строки путей — контракт фазы S11b: набор хранит строки, а не
        // ссылки на узлы, поэтому `Paths ()` безопасно вызывать из рабочего потока).
        private string SaveTreeStateCore (DataNode root, out string error, out int expandedCount, out int selectedCount)
        {
            error = null;
            expandedCount = 0;
            selectedCount = 0;

            if (root == null) {
                error = "no document root";
                return null;
            }

            List<string> expanded = new List<string> ();
            CollectExpandedPaths (root, expanded);

            List<string> selected = _selection.Paths ();
            string primary = _selection.Primary;

            expandedCount = expanded.Count;
            selectedCount = selected.Count;

            return NbtTreeStateLogic.Serialize (expanded, selected, primary);
        }

        // Сбор раскрытых узлов (ТОЛЬКО рабочий поток): обход зеркалит `NbtTreeAdapter.AppendSubtree`
        // — узел попадает в снимок только если `IsExpanded`, и рекурсия вниз идёт только через
        // раскрытые узлы (дети существуют лишь после `Expand ()`; `Collapse ()` в модели снимает
        // `IsExpanded` рекурсивно через `Release ()`, поэтому «раскрытый родитель со свёрнутым
        // ребёнком» в снимок не попадает). Пустые пути пропускаются (модель пустых имён не даёт:
        // пустое имя заменяется на `*`).
        private static void CollectExpandedPaths (DataNode node, List<string> into)
        {
            if (node == null || !node.IsExpanded)
                return;

            string path = node.NodePath;

            if (!string.IsNullOrEmpty (path))
                into.Add (path);

            foreach (DataNode child in node.Nodes)
                CollectExpandedPaths (child, into);
        }

        // Запись prefs + одна строка `NBTE-STATE … action=save …`. Вызывается и с UI-потока
        // (UI-продолжение `OnPause`), и из рабочего (смена документа): `SharedPreferences`
        // потокобезопасен, модель не читается. При `data == null` (снимок не собран) или сбое
        // записи — `result=fail error=io` (единственный токен отказа сохранения, решение 3
        // спеки S14).
        private void PersistTreeState (string docPath, string data, string error, int expanded, int selected)
        {
            try {
                if (data == null)
                    throw new IOException (error ?? "tree state snapshot unavailable");

                // УРОК СМОУКА S14a (region: save ok → force-stop → restore corrupt): запись
                // СИНХРОННАЯ — `Commit ()`, а не асинхронный `Apply ()`. Запись обязана лечь
                // на диск ДО выхода из `OnPause`: force-stop прерывает отложенную запись, и
                // восстановление читает устаревшую/битую версию. Спека S14 разрешает блокировать
                // UI на одну запись prefs — `Commit ()` и есть ровно одна (маленькая) запись.
                TreeStatePrefs ().Edit ().PutString (docPath, data).Commit ();

                NbtProbeLog.State (docPath, "save", expanded, selected, true, null);
            } catch (Exception) {
                NbtProbeLog.State (docPath, "save", expanded, selected, false, NbtTreeStateLogic.IoError);
            }
        }

        // Ядро восстановления (ТОЛЬКО рабочий поток `OpenDocument`, после успешного открытия):
        // прочитать запись документа, применить раскрытие (`NbtEditScript.FindByPath` +
        // `Expand ()`; пути, которые не разыменовываются, пропускаются МОЛЧА — решение 2 спеки
        // S14), восстановить набор выбора и primary, напечатать РОВНО ОДНУ строку
        // `NBTE-STATE … action=restore …`. Записи нет — тихая ветка БЕЗ строки лога.
        // Повреждённая запись — `result=fail error=corrupt`, состояние НЕ применяется, запись
        // НЕ удаляется (повреждение видно в логе — решение 3 спеки S14).
        //
        // `expanded=`/`selected=` строки — числа ПРИМЕНЁННЫХ путей (не записи): путь, не
        // разыменовавшийся в новом дереве, восстановлен не был, и лог не имеет права о нём
        // врать. `FindByPath` раскрывает всех узлов на пути, поэтому восстановление глубокого
        // пути автоматически восстанавливает раскрытие его предков.
        private void RestoreTreeStateCore (DataNode docNode, string docPath)
        {
            string data = null;

            try {
                data = TreeStatePrefs ().GetString (docPath, null);
            } catch (Exception) {
                NbtProbeLog.State (docPath, "restore", 0, 0, false, NbtTreeStateLogic.IoError);
                return;
            }

            if (data == null)
                return;   // тихая ветка: записи для этого документа нет — строки лога нет

            List<string> expanded;
            List<string> selected;
            string primary;

            if (!NbtTreeStateLogic.TryDeserialize (data, out expanded, out selected, out primary)) {
                // Повреждённая запись: состояние не восстанавливается. Запись СОЗНАТЕЛЬНО не
                // удаляется: повреждение обязано остаться видимым (в логе и в prefs).
                NbtProbeLog.State (docPath, "restore", 0, 0, false, NbtTreeStateLogic.CorruptError);
                return;
            }

            int expandedApplied = 0;

            foreach (string path in expanded) {
                string findError;
                DataNode node = NbtEditScript.FindByPath (docNode, path, out findError);

                if (node == null)
                    continue;   // не разыменовавшийся путь — пропускается молча (решение 2 спеки)

                try {
                    node.Expand ();
                } catch (Exception) {
                    continue;   // ленивое чтение может упасть на битом поддереве — тот же пропуск
                }

                if (node.IsExpanded)
                    expandedApplied++;
            }

            int selectedApplied = 0;

            foreach (string path in selected) {
                // Набор на момент восстановления ПУСТ (сброшен `ResetSelectionForDocumentChange`
                // до чтения файла), поэтому каждый путь — `Applied`; счётчик на всякий случай
                // считает именно применённые добавления. `Add` двигает primary на себя, но
                // финальный primary выставляется ниже явным `TrySetPrimary`.
                if (_selection.Add (path) == SelectionOp.Applied)
                    selectedApplied++;
            }

            if (!string.IsNullOrEmpty (primary))
                _selection.TrySetPrimary (primary);

            _treeStateRestored = _selection.Count > 0;

            NbtProbeLog.State (docPath, "restore", expandedApplied, selectedApplied, true, null);
        }

        // Prefs-файл состояния дерева: фреймворковые `SharedPreferences` (БЕЗ AndroidX —
        // ограничение проекта, report.md §3). Один файл на приложение, режим private.
        // Тип возврата — интерфейс `ISharedPreferences` (привязка .NET for Android:
        // `Context.GetSharedPreferences` возвращает его, класса-обёртки `SharedPreferences`
        // в референсной сборке API 34 нет — CS0246 замерено сборкой этой фазы).
        private ISharedPreferences TreeStatePrefs ()
        {
            return GetSharedPreferences (TreeStatePrefsName, FileCreationMode.Private);
        }

        // ============================================================
        //  ФАЗА S11a: подтверждение действий при НЕСОХРАНЁННЫХ ИЗМЕНЕНИЯХ
        // ============================================================
        //
        // Перенос десктопной подсистемы: `NBTExplorer\Windows\MainForm.cs:317-343`
        // (`ConfirmExit`/`ConfirmAction` + обработчик события `ConfirmAction` модели),
        // `NBTExplorer\Controllers\NodeTreeController.cs:176-190` (событие и `!e.Cancel`),
        // `:407` (`Refresh data anyway?`), `:779` (`CheckModifications ()`).
        //
        // Разделение слоёв: решение и канонические тексты — ЧИСТЫЙ `NbtConfirmLogic` (его проверяет
        // `scripts\verify\s11probe`); окно и авто-ответы — `AndroidFormHost.ConfirmUnsavedChanges`;
        // формат и печать logcat-строки — `NbtProbeLog.Confirm`/`ConfirmRx`. Строку печатает ОДНА
        // точка — `ConfirmLoseCore`, поэтому «ровно одна строка на каждое подтверждение» следует из
        // структуры кода, а не из соглашения (и каждая точка вставки вызывает именно её).
        //
        // ПОТОКИ. Блокирующий диалог публикуется на UI-поток, а ждёт его рабочий (`Gate` +
        // `ManualResetEventSlim`), поэтому каркас `ConfirmThenProceed` повторяет `RunModelAction`:
        // снимок полей на UI → `Task.Run` (решение + печать) → `RunOnUiThread` (исход). Вызывать
        // подтверждение прямо из обработчика клика нельзя: `RunOnUiThread` выполнил бы сборку окна
        // синхронно, а ожидание остановило бы Looper (§6 «Pitfalls фазы S8»).
        //
        // ЧИСТЫЙ ДОКУМЕНТ НЕ ПОДТВЕРЖДАЕТСЯ ВООБЩЕ (`ShouldConfirm` переносит гейтинг
        // `CheckModifications ()`): `proceed ()` выполняется синхронно, ни диалога, ни строки лога
        // нет — поэтому сценарии фаз S6…S10 ведут себя ровно как раньше.
        //
        // ОТКАЗ (Cancel / «назад» / тап вне окна / `Abandon ()` из `OnDestroy` / авто-ответ `deny`):
        // состояние не меняется — документ, выбор, панели и дерево остаются как были; `_busy` снимается
        // в том же UI-продолжении (залипание исключено: `EndBusy ()` вызывается ДО `ApplyActionState`,
        // иначе `ApplySearchActionState` посчитал бы кнопки как «поток занят»), активность кнопок
        // возвращается тем же `ApplyActionState`, что и после любой операции.

        // Каркас: подтвердить действие, теряющее/перезагружающее документ, и если разрешено —
        // выполнить `proceed ()` на UI-потоке. `what` — подпись для статуса (`running: …`).
        private void ConfirmThenProceed (string what, string action, Action proceed)
        {
            DataNode doc = DocumentNode ();
            string docPath = DocumentProbePath (doc);
            bool modified = IsDocumentModified (doc);

            // подтверждение не требуется (чистый документ либо неизвестный токен) — прежний путь без
            // рабочего потока, без диалога и без строки лога
            if (!NbtConfirmLogic.ShouldConfirm (modified, action)) {
                proceed ();
                return;
            }

            if (_formHost == null) {
                NbtProbeLog.Failure (docPath, "confirm: form host is not ready");
                _statusNote = NbtConfirmLogic.CancelledNote (action);
                SetSummary (BuildSummaryText ());
                return;
            }

            if (!BeginBusy (what))
                return;

            ScriptScope scope = CaptureScope ();
            DataNode target = doc;

            Task.Run (delegate {
                bool accepted;

                try {
                    accepted = ConfirmLoseCore (target, docPath, action, modified);
                } catch (Exception e) {
                    // исключение рабочего потока не имеет права оставить `_busy` взведённым
                    NbtProbeLog.Failure (docPath, "confirm: " + e.GetType ().Name + ": " + e.Message);
                    accepted = false;
                }

                // снимок возможностей — тем же рабочим потоком, что и у `RunModelAction`: он нужен
                // только для отказа, чтобы вернуть кнопкам реальную активность
                ActionState state = new ActionState ();
                try {
                    state = CaptureActionState (scope.Selection, target, scope, _searchRules, _undoAvailable);
                } catch (Exception e) {
                    NbtProbeLog.Failure (docPath, "confirm inspect: " + e.GetType ().Name + ": " + e.Message);
                }

                _rulesSummaryCache = state.RulesSummary;

                bool allowed = accepted;
                ActionState captured = state;

                RunOnUiThread (delegate {
                    EndBusy ();

                    if (allowed) {
                        _statusNote = NbtConfirmLogic.ConfirmedNote (action);
                        proceed ();
                        SetSummary (BuildSummaryText ());
                    } else {
                        ApplyActionState (captured);
                        _statusNote = NbtConfirmLogic.CancelledNote (action);
                        SetSummary (BuildSummaryText ());
                    }
                });
            });
        }

        // ЕДИНАЯ точка решения и печати строки подтверждения (формат — в `NbtProbeLog.cs`).
        // Вызывается ТОЛЬКО из рабочего потока. Возврат: true = действие разрешено.
        //
        // `docPath` и `modified` передаются СНЯТЫМИ ДО действия: после перезагрузки файла и флаг, и
        // путь были бы уже другими, а строка обязана описывать документ, который под угрозой.
        private bool ConfirmLoseCore (DataNode doc, string docPath, string action, bool modified)
        {
            if (!NbtConfirmLogic.RequiresConfirm (action)) {
                // неизвестный токен: диалога с придуманным текстом показывать нельзя, а logcat-строка
                // с таким `action=` не разбирается эталонным регэкспом → безопасный отказ + диагноз
                NbtProbeLog.Failure (docPath, NbtConfirmLogic.UnknownActionError (action));
                return false;
            }

            bool accepted = (_formHost != null) && _formHost.ConfirmUnsavedChanges (action);

            NbtProbeLog.Confirm (docPath, action, modified, accepted);

            return accepted;
        }

        // «Несущественные» чтения модели: `IsModified` — чистое свойство без IO (тот же приём, что
        // индикатор `* unsaved changes` в `StatusLine`), поэтому вызов допустим и с UI-потока.
        private static bool IsDocumentModified (DataNode doc)
        {
            try {
                return (doc != null) && doc.IsModified;
            } catch (Exception) {
                return false;
            }
        }

        // Первое поле строки подтверждения: АБСОЛЮТНЫЙ путь файла, как у `NBTE-SAVE`. У открытого
        // документа это `DocumentOpenResult.FilePath` (путь из `nbte-open`/тапа), резерв — путь узла.
        private string DocumentProbePath (DataNode doc)
        {
            if (_document != null && !string.IsNullOrEmpty (_document.FilePath))
                return _document.FilePath;

            return (doc != null) ? doc.NodePath : null;
        }

        // Совпадает ли открываемый путь с уже открытым документом (→ токен `refresh`, а не `openfile`).
        // Сравнение порядковое: файловая система гостя чувствительна к регистру, «такой же файл» —
        // это ровно тот же путь, а не похожий.
        private static bool SameDocumentPath (string current, string opening)
        {
            if (string.IsNullOrEmpty (current) || string.IsNullOrEmpty (opening))
                return false;

            return string.Equals (current.Trim (), opening.Trim (), StringComparison.Ordinal);
        }

        // ---- скриптовый вход `nbte-act`: операции фазы S11a (проверяются без устройства) ----

        // Вид фазы S11a БЕЗ узлового поиска: `confirm:<action>` (пути нет вовсе) и
        // `setmodified:<on|off>[:<путь>]` (путь нужен только для `on`, и он лежит в `Value`).
        // `touch:<nodePath>` — обычный узловой вид: он ищется общим `FindByPath` со своим диагнозом.
        private static bool IsConfirmKind (string kind)
        {
            switch (kind) {
                case "confirm":
                case "setmodified":
                    return true;
            }

            return false;
        }

        // ---- скриптовый вход `nbte-act`: операции фазы S11b (выбор и пакетное удаление) ----
        //
        // Вид фазы S11b БЕЗ узлового поиска общим путём: у `selectclear`/`deleteselected` второго
        // поля нет, а путь четырёх остальных видов — член НАБОРА выбора, а не объект операции.
        private static bool IsBatchKind (string kind)
        {
            switch (kind) {
                case "selectadd":
                case "selectdel":
                case "selecttoggle":
                case "selectprimary":
                case "selectclear":
                case "deleteselected":
                    return true;
            }

            return false;
        }

        // `selectadd|selectdel|selecttoggle|selectprimary:<nodePath>` и `selectclear` — операция над
        // набором выбора. Модель при этом только разыменовывается (обязательный `Expand()` внутри
        // `FindByPath`), но НЕ мутируется: удаление делает отдельное ядро `deleteselected`.
        //
        // Набор — живое поле `_selection`, а НЕ снимок `scope.SelectedPaths`: `select*` и
        // `deleteselected` идут в ОДНОМ рабочем потоке прогона, и добавленное `selectadd:` обязано
        // быть видно следующему за ним `deleteselected:`. Пересборка списка при этом не нужна
        // (`Rebuild = false`): после скриптового прогона дерево пересобирается в `FinishOpen`, и
        // именно там `RebuildTree` → `SyncSelectionChrome` ставит подсветку всех выбранных строк.
        // Политика печати скриптовых команд выбора — РОВНО по исходу операции (фаза S11b,
        // дефект-фикс по смоку: булев «false = отказ» смешивал «менять нечего» и «узла нет в
        // наборе», из-за чего `selectprimary` по уже первичному пути печатал ложный
        // `NBTE-FAIL … not in selection` и строка состояния пропадала):
        //
        //   Applied         → ровно ОДНА строка состояния `NBTE-SELECT … action=<токен> …` с
        //                     актуальными `count=`/`primary=`/`paths=`, `Failed = false`;
        //   NoChange        → строка состояния ТОЖЕ печатается (это честное подтверждение ТЕКУЩЕГО
        //                     состояния: набор и первичный узел уже такие, как запрошено), но БЕЗ
        //                     NBTE-FAIL и с заметкой `already selected: …` / `primary already set: …`
        //                     / `selection already empty`; `Failed = false`;
        //   NotInSelection  → ОДНА `NBTE-FAIL … not in selection: <путь>`, `Failed = true`, строки
        //                     состояния НЕТ (набор не менялся, печатать «новое состояние» =
        //                     выдавать отказ за успех);
        //   InvalidArgument → прежний диагноз `node path is required: <вид>`, `Failed = true`.
        //
        // Правило «одна строка на что», таким образом: ОДНА строка состояния (или ОДНА NBTE-FAIL)
        // на каждую скриптовую команду `select*`. Интерактивные сбросы (`ClearSelection`,
        // смена документа) при `NoChange` строку НЕ печатают — они не события пользователя.
        private ActionOutcome SelectCore (ScriptScope scope, string kind, string path)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode doc = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
            string docPath = (scope != null && !string.IsNullOrEmpty (scope.DocPath))
                ? scope.DocPath
                : DocumentProbePath (doc);

            outcome.Rebuild = false;

            if (kind == "selectclear") {
                SelectionOp cleared = _selection.Clear ();

                _selected = null;

                PrintSelectionState (docPath, NbtProbeLog.SelOpClear, null);

                outcome.Note = (cleared == SelectionOp.Applied)
                    ? "selection cleared"
                    : "selection already empty";

                return outcome;
            }

            if (string.IsNullOrEmpty (path)) {
                NbtProbeLog.Failure ("nbte-act " + kind, "node path is required: " + kind);
                outcome.Failed = true;
                outcome.Note = "select refused: node path is required";
                return outcome;
            }

            DataNode node = FindNodeByPath (doc, path);

            if (node == null) {
                // диагноз уже напечатан `FindNodeByPath` (`node not found: <путь>`)
                outcome.Failed = true;
                outcome.Note = "select refused: node not found: " + path;
                return outcome;
            }

            string token;
            SelectionOp op;

            switch (kind) {
                case "selectadd":
                    op = _selection.Add (path);
                    token = NbtProbeLog.SelOpAdd;
                    break;

                case "selectdel":
                    // пути нет в наборе → `NotInSelection` (отказ), а НЕ «ничего не изменилось»:
                    // прежняя булева семантика печатала здесь строку `action=remove`, которой быть
                    // не должно
                    op = _selection.Remove (path);
                    token = NbtProbeLog.SelOpRemove;
                    break;

                case "selecttoggle":
                    op = _selection.Toggle (path);
                    token = NbtProbeLog.SelOpToggle;
                    break;

                default:
                    // `selectprimary`: состав набора НЕ меняется, меняется только первичный узел.
                    // Сделать первичным невыбранный тег нельзя (иначе `Edit`/`Copy`/`Paste`
                    // работали бы над тем, что не подсвечено) → `NotInSelection`; если узел УЖЕ
                    // первичный → `NoChange` (состояние корректно, отказа нет)
                    op = _selection.TrySetPrimary (path);
                    token = NbtProbeLog.SelOpPrimary;
                    break;
            }

            if (op == SelectionOp.NotInSelection) {
                NbtProbeLog.Failure (docPath, "not in selection: " + path);
                outcome.Failed = true;
                outcome.Note = kind + " refused (not in selection): " + path;
                return outcome;
            }

            if (op == SelectionOp.InvalidArgument) {
                NbtProbeLog.Failure ("nbte-act " + kind, "node path is required: " + kind);
                outcome.Failed = true;
                outcome.Note = "select refused: node path is required";
                return outcome;
            }

            // Первичный узел набора обязан совпадать с `_selected`, иначе одиночные операции
            // (`Edit`/`Rename`/`Copy`/`Cut`/`Paste`) поедут не туда. Поток тот же, что и у остальных
            // полей прогона; UI-подсветка ставится позже — в `RebuildTree`.
            _selected = PrimaryNodeForScript (doc, node, path);

            PrintSelectionState (docPath, token, path);

            if (op == SelectionOp.NoChange)
                outcome.Note = (kind == "selectprimary")
                    ? ("primary already set: " + path)
                    : ("already selected: " + path);
            else
                outcome.Note = "selection: " + token + " " + path + " (" + _selection.Count + " selected)";

            return outcome;
        }

        // Первичный узел после скриптовой операции выбора: если набор пуст — `null`, если первичный
        // узел и есть обработанный путь — уже разыменованный узел, иначе путь ищется в дереве
        // (`FindByPath` раскрыл родителей, поэтому узел разыменовывается).
        private DataNode PrimaryNodeForScript (DataNode doc, DataNode touched, string touchedPath)
        {
            string primary = _selection.Primary;

            if (string.IsNullOrEmpty (primary))
                return null;

            if (primary == touchedPath)
                return touched;

            string error;

            return NbtEditScript.FindByPath (doc, primary, out error);
        }

        // `deleteselected` — тот же путь, что у кнопки `Delete`: подтверждение, групповой гейт,
        // схлопывание детей, цикл `DeleteNodeCore` и сводная `NBTE-BATCHDEL`. Набор берётся ЖИВОЙ
        // (тот же рабочий поток), как и в `SelectCore` выше.
        private ActionOutcome DeleteSelectedCore (ScriptScope scope)
        {
            return DeleteSelectionCore (scope, _selection.Paths ());
        }

        // `confirm:<action>` — явный вызов подтверждения по каноническому токену действия: ровно одна
        // строка подтверждения и НИКАКОГО изменения состояния (ни при `ok`, ни при `cancel`): операция
        // проверяет решение, а не выполняет действие. Диалог не показывается — ответ авто-режима.
        private ActionOutcome ConfirmAskCore (ScriptScope scope, string token)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string action = NbtConfirmLogic.NormalizeAction (token);

            outcome.Rebuild = false;

            if (!NbtConfirmLogic.RequiresConfirm (action)) {
                NbtProbeLog.Failure ("nbte-act confirm", NbtConfirmLogic.UnknownActionError (token));
                outcome.Failed = true;
                outcome.Note = "confirm refused: " + NbtConfirmLogic.UnknownActionError (token);
                return outcome;
            }

            DataNode doc = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
            string docPath = (scope != null && !string.IsNullOrEmpty (scope.DocPath))
                ? scope.DocPath
                : DocumentProbePath (doc);

            bool modified = IsDocumentModified (doc);

            if (!NbtConfirmLogic.ShouldConfirm (modified, action)) {
                // чистый документ: подтверждения нет вовсе — ни окна, ни строки (десктопный гейтинг
                // `CheckModifications ()`); отсутствие строки в смоуке — и есть проверка гейтинга
                outcome.Note = "confirm: " + action + " — подтверждения нет (несохранённых изменений нет)";
                return outcome;
            }

            if (_formHost == null) {
                NbtProbeLog.Failure (docPath, "confirm: form host is not ready");
                outcome.Failed = true;
                outcome.Note = "confirm refused: form host is not ready";
                return outcome;
            }

            _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());

            bool accepted = ConfirmLoseCore (doc, docPath, action, modified);

            outcome.Note = "confirm: " + action + (accepted ? " → ok" : " → cancel");
            return outcome;
        }

        // `setmodified:<on|off>[:<nodePath>]` — перевод документа в «грязное»/«чистое» состояние БЕЗ
        // записи на диск. Модель не правится: `IsModified` — только для чтения, `IsDataModified` —
        // protected, поэтому «легально» флаг меняется только штатными операциями модели:
        //   `on`  — правка модели со значением = текущее значение тега (см. `TouchNodeCore`);
        //   `off` — `DataNode.RefreshNode ()`: Release + восстановление раскрытия, то есть
        //           перечитывание с диска (флаг сбрасывается, несохранённые изменения теряются — ровно
        //           то по смыслу, что подтверждённый десктопный `Refresh data anyway?`).
        private ActionOutcome SetModifiedCore (ScriptScope scope, string flag, string nodePath)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string token = (flag ?? "").Trim ().ToLowerInvariant ();

            DataNode doc = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();

            if (token == "on") {
                if (string.IsNullOrEmpty (nodePath)) {
                    NbtProbeLog.Failure ("nbte-act setmodified", "node path required: setmodified:on:<nodePath>");
                    outcome.Failed = true;
                    outcome.Rebuild = false;
                    outcome.Note = "setmodified on: не задан путь узла";
                    return outcome;
                }

                DataNode node = FindNodeByPath (doc, nodePath);

                if (node == null) {
                    NbtProbeLog.Failure ("nbte-act setmodified", ErrorNodeNotFound + (nodePath ?? "-"));
                    outcome.Failed = true;
                    outcome.Rebuild = false;
                    outcome.Note = "setmodified on: " + ErrorNodeNotFound + (nodePath ?? "-");
                    return outcome;
                }

                return TouchNodeCore (node);
            }

            if (token == "off") {
                outcome.Rebuild = false;

                if (doc == null) {
                    NbtProbeLog.Failure ("nbte-act setmodified", "no open document");
                    outcome.Failed = true;
                    outcome.Note = "setmodified off: нет открытого документа";
                    return outcome;
                }

                if (!doc.CanRefreshNode) {
                    NbtProbeLog.Failure ("nbte-act setmodified", "document cannot be refreshed");
                    outcome.Failed = true;
                    outcome.Note = "setmodified off: документ не перезагружается";
                    return outcome;
                }

                try {
                    doc.RefreshNode ();
                } catch (Exception e) {
                    NbtProbeLog.Failure ("nbte-act setmodified", e.GetType ().Name + ": " + e.Message);
                    outcome.Failed = true;
                    outcome.Note = "setmodified off: FAILED " + e.GetType ().Name;
                    return outcome;
                }

                // дерево перечитано с диска: плоский список обязан пересобраться (у скриптового прогона
                // это делает `FinishOpen`, при интерактивном вызове — `RebuildTree`)
                outcome.Rebuild = true;
                outcome.Note = "setmodified off: IsModified=" + (IsDocumentModified (doc) ? "true" : "false");
                return outcome;
            }

            NbtProbeLog.Failure ("nbte-act setmodified", ErrorBadFlag);
            outcome.Failed = true;
            outcome.Rebuild = false;
            outcome.Note = "setmodified: " + ErrorBadFlag;

            return outcome;
        }

        // `touch:<nodePath>` — «правка в себя»: ТЕ ЖЕ ядро и ТЕ ЖЕ тексты, что у кнопки `Edit` и у
        // `edit:`, но значением присваивается текущее значение тега. Байты не меняются (кроме легаси-
        // обрезки пробелов у TAG_String — перенос `EditString.cs:38-42`), а `EditScalarValue` поднимает
        // `IsDataModified` по факту принятого ответа формы (`NBTModel\Data\Nodes\TagDataNode.cs:319-328`),
        // поэтому документ становится грязным без всякой записи на диск.
        //
        // ОГРАНИЧЕНИЕ (фиксация фактического поведения, а не «починка»): скалярные теги, чьё
        // предзаполнение собственный разбор не принимает, дают обычный отказ — прежде всего TAG_Byte со
        // значением ≥ 128: десктопный парсер `sbyte.Parse` (`NbtEditLogic.cs:78`) такой текст не читает,
        // то есть на устройстве `touch:` по байту 200 провалится ровно так же, как ручная правка этого
        // же тега. Для смоука берут `Difficulty` (TAG_Byte = 2) или TAG_Int.
        private ActionOutcome TouchNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string text = NbtEditScript.EditValueText (node);

            if (text == null) {
                NbtProbeLog.Failure ("nbte-act touch " + NodePathOf (node),
                                     "touch supports scalar tags only (compound/list/arrays are not editable this way)");
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "touch refused (not a scalar tag): " + NodePathOf (node);
                return outcome;
            }

            _formHost.SetAutoReply (new AndroidFormHost.AutoReply { Text = text });

            return EditNodeCore (node);
        }

        // ============================================================
        //  ФАЗА S8: рабочий поток, панель действий, операции модели
        // ============================================================

        // Результат модельной операции: считается в рабочем потоке, применяется на UI.
        private sealed class ActionOutcome
        {
            public string Note;
            public bool Rebuild = true;
            public bool DropSelection;
            public bool Failed;
            public int RestorePosition = -1;

            // фаза S9b: узел, который надо выделить в дереве по итогам операции (курсор поиска).
            // Рабочий поток ТОЛЬКО сообщает ссылку; `SetSelected`/прокрутка списка — на UI.
            public DataNode SelectNode;

            // фаза S13: пункты контекстного меню, которые надо показать после рабочего потока
            // (`MenuCore` только сообщает список; диалог показывает UI-продолжение
            // `RunModelAction` через `ShowNodeMenuDialog`). Пункты — канон ЧИСТОГО слоя
            // `NbtTreeMenuLogic.MenuItem`; строку `NBTE-MENU` рабочий поток печатает сам, ДО
            // диалога (решение координатора S13 п.4).
            public List<NbtTreeMenuLogic.MenuItem> ShowMenu;
        }

        // Снимок возможностей узла (модельные свойства читаются в рабочем потоке).
        private struct ActionState
        {
            public bool CanEdit;
            public bool CanRename;
            public bool CanCreate;
            public bool CanPaste;
            public bool CanCopy;
            public bool CanCut;
            public bool CanDelete;
            public bool CanSave;

            // фаза S16: JSON-экспорт доступен, когда ДОКУМЕНТ ОТКРЫТ — тот же гейт, что `CanSave`
            // (спека S16, часть A п.2), считанный тем же рабочим потоком. Region-документы тоже
            // активны: экспорт корня region — пустой компаунд (чанки — не `TagDataNode`), а
            // `NBTUtil` region-документы отвергает вовсе (`JsonOperation.CanProcess`) — ограничение
            // зафиксировано в отчёте S16.
            public bool CanJson;

            // фаза S12a-2: перемещение вверх/вниз выбранного узла. Считается ТОЛЬКО в рабочем потоке
            // (обёртки `NbtMoveLogic.MoveNodeUpPred`/`MoveNodeDownPred` читают модельные
            // `CanMoveNodeUp`/`CanMoveNodeDown`) и ТОЛЬКО для одиночного выбора: групповой гейт
            // десктопа для перемещения всегда отказывает (см. комментарий в `CaptureActionState`).
            public bool CanMoveUp;
            public bool CanMoveDown;

            // фаза S12b-2: очистка выбранного `TAG_List`. Считается ТОЛЬКО в рабочем потоке (обёртка
            // `NbtClearLogic.IsClearable` читает модельный признак типа) и ТОЛЬКО для одиночного
            // выбора: тот же одиночный гейт `GroupMoveBlocked`, что у перемещения.
            public bool CanClearList;

            // фаза S13: контекстное меню доступно, когда у выбранного узла меню НЕПУСТОЕ
            // (`NbtTreeMenuLogic.BuildMenu`). Считается ТОЛЬКО в рабочем потоке: `BuildMenu` читает
            // `HasUnexpandedChildren`, который у file/region/directory-узлов читает файловую
            // систему. Одиночный гейт НЕ вводится: десктопное меню работает и при групповом выборе
            // (`BuildNodeContextMenu` на набор не смотрит), объект меню — первичный узел.
            public bool CanMenu;

            // фаза S15: undo доступен, когда стек снапшотов НЕПУСТ. Флаг НЕ считается по модели —
            // это состояние activity (`_undoAvailable`, обновляет рабочий поток при push/pop);
            // в `CaptureActionState` он принимается параметром (метод статический и полей activity
            // не читает). Гейт ОДИНОЧНЫЙ: undo работает и при групповом выборе (откатывает
            // документ целиком, а не выбранные теги).
            public bool CanUndo;

            // фаза S9b-2: есть ли у открытого документа КОРЕНЬ ПОИСКА (`CanSearchNode` выбранного
            // узла / тег-корня / узла документа) — по этому флагу активна кнопка `Search`.
            public bool CanSearch;

            // фаза S9b-2b: КАНОН набора правил для сегмента статусной строки `rules: …`. Считается
            // тем же рабочим потоком, что и остальные поля, — `FormatRules` читает дерево правил, а
            // `_searchRules` принадлежит рабочему потоку (на UI попадает уже строка).
            public string RulesSummary;
        }

        private bool BeginBusy (string what)
        {
            if (_busy) {
                _statusNote = "ignored (busy): " + what;
                SetSummary (BuildSummaryText ());
                return false;
            }

            _busy = true;
            SetActionsEnabled (false);

            // фаза S9b-2: кнопки панели поиска гасятся на время рабочего потока отдельным методом —
            // девять кнопок S8 при этом не затрагиваются (они переживают работу панели поиска).
            SetSearchActionsEnabled (false);

            _statusNote = "running: " + what;
            SetSummary (BuildSummaryText ());

            return true;
        }

        private void EndBusy ()
        {
            _busy = false;
        }

        // Общий каркас: `work` выполняется в рабочем потоке — в нём же модель вызывает делегаты
        // `FormRegistry`, то здесь же и показывается диалог (он публикуется на UI через
        // `RunOnUiThread`, а рабочий поток ждёт `ManualResetEventSlim` — AndroidFormHost).
        // На UI возвращаются пересборка списка, позиция, активность кнопок и статусная строка.
        private void RunModelAction (string what, DataNode target, Func<DataNode, ActionOutcome> work)
        {
            if (_formHost == null) {
                NbtProbeLog.Failure (NodePathOf (target), "form host is not ready");
                return;
            }

            if (!BeginBusy (what))
                return;

            DataNode doc = DocumentNode ();
            DataNode selection = _selected;

            // фаза S9b-2: снимок полей (НЕ свойств модели) нужен расчёту `CanSearch` в рабочем
            // потоке — `SearchScopeRoot`/`IsSearchable` читают `CanSearchNode`, поэтому с UI-потока
            // их вызывать нельзя (правило фазы S8).
            ScriptScope scope = CaptureScope ();

            Task.Run (delegate {
                ActionOutcome outcome;

                // ФАЗА S15: снимок документа ДО мутации (рабочий поток, ДО `work`): только для
                // мутационных видов (канон — `NbtUndoLogic.IsMutatingKind`; вид меню приходит как
                // `menu:<токен>` — префикс учитывает сам предикат). Метод сам исключение-proof:
                // сбой снапшота НЕ отменяет операцию (undo просто не получит этот слой).
                if (NbtUndoLogic.IsMutatingKind (what))
                    TryPushUndoSnapshot ();

                try {
                    outcome = work (target);
                } catch (Exception e) {
                    NbtProbeLog.Failure (NodePathOf (target), what + ": " + e.GetType ().Name + ": " + e.Message);
                    outcome = new ActionOutcome ();
                    outcome.Note = "FAILED " + what + ": " + e.GetType ().Name + ": " + e.Message;
                    outcome.Failed = true;
                }

                ActionState state = CaptureActionState (outcome.DropSelection ? null : selection, doc, scope, _searchRules, _undoAvailable);

                // фаза S9b-2b: кэш канона правил обновляется ЗДЕСЬ, в рабочем потоке: строку уже
                // посчитал `CaptureActionState`, а `FormatRules` на UI-потоке вызван быть не может
                // (дерево правил принадлежит рабочему потоку).
                _rulesSummaryCache = state.RulesSummary;

                ActionOutcome captured = outcome;

                RunOnUiThread (delegate {
                    EndBusy ();

                    if (captured.DropSelection)
                        ClearSelection ();

                    if (captured.Rebuild && _treeMode)
                        RebuildTree ();

                    if (captured.RestorePosition >= 0 && _list != null)
                        _list.SetSelection (captured.RestorePosition);

                    // фаза S9b: курсор поиска/замены (рабочий поток только сообщил ссылку) —
                    // подсветка и прокрутка после пересборки плоского списка.
                    if (captured.SelectNode != null) {
                        _pendingSelection = captured.SelectNode;
                        ApplyPendingSelection ();
                    }

                    ApplyActionState (state);

                    // фаза S13: диалог контекстного меню показывается в UI-продолжении (рабочий
                    // поток только сообщил список пунктов через `ActionOutcome.ShowMenu`): сам
                    // диалог модели и лог не трогает — строка `NBTE-MENU` уже напечатана в
                    // `MenuCore` ДО диалога (решение координатора S13 п.4).
                    if (captured.ShowMenu != null)
                        ShowNodeMenuDialog (target, captured.ShowMenu);

                    _statusNote = captured.Note;
                    SetSummary (BuildSummaryText ());
                });
            });
        }

        // Возможности выбранного узла + корня документа — в рабочем потоке: `CanPasteIntoNode` у
        // TAG_List читает и разбирает буфер (report.md §6), `CanCreateTag` у TAG_List читает тип
        // значений, `Save`-гейтинг смотрит на сам документ. На UI остаётся только показ.
        private void RefreshActionState ()
        {
            if (_treeRoot == null || !_treeMode)
                return;

            if (!BeginBusy ("inspect"))
                return;

            DataNode doc = DocumentNode ();
            DataNode selection = _selected;

            // фаза S9b-2: возможности панели поиска считаются по ТОМУ ЖЕ снимку корня поиска, что и
            // операции кнопок (`SearchScopeRoot`), — иначе `Search` могла бы быть активна для узла,
            // который её кнопки потом не сумеют обработать.
            ScriptScope scope = CaptureScope ();

            Task.Run (delegate {
                ActionState state = CaptureActionState (selection, doc, scope, _searchRules, _undoAvailable);

                // фаза S9b-2b: тот же рабочий поток обновляет и кэш канона правил (см. `RunModelAction`)
                _rulesSummaryCache = state.RulesSummary;

                RunOnUiThread (delegate {
                    EndBusy ();
                    ApplyActionState (state);
                    SetSummary (BuildSummaryText ());
                });
            });
        }

        // Возможности узла + корня документа + канон правил. ВСЁ это считается в рабочем потоке, а
        // `rules` передаётся параметром (снимок поля `_searchRules`, который делает вызывающий код
        // внутри `Task.Run`), чтобы метод оставался статическим и явно не читал полей activity.
        // ФАЗА S15: по той же причине флаг undo (`_undoAvailable`) принимается параметром
        // `undoAvailable` — вызывающий код читает его в рабочем потоке (там же, где его пишут).
        private static ActionState CaptureActionState (DataNode node, DataNode doc, ScriptScope scope, GroupRule rules, bool undoAvailable)
        {
            ActionState state = new ActionState ();

            if (node != null) {
                state.CanEdit = node.CanEditNode;
                state.CanRename = node.CanRenameNode;
                state.CanCreate = NbtEditScript.HasCreatableType (node);
                state.CanPaste = node.CanPasteIntoNode;
                state.CanCopy = node.CanCopyNode;
                state.CanCut = node.CanCutNode;
                state.CanDelete = node.CanDeleteNode;
            }

            // ФАЗА S11b: когда выбрано НЕСКОЛЬКО тегов, `Delete` гейтится групповыми возможностями
            // ровно тем же кодом, что и сама операция (`NbtBatchLogic.CanOperateOnNodesEx`:
            // пересечение `GroupCapabilities`, отказ при смешивании флага `ElideChildren`,
            // `SufficientCapabilities` при числе > 1). Десктоп делает то же ДО удаления:
            // `NodeTreeController.cs:1053-1065` (`CanOperateOnSelection (Predicates.DeleteNodePred)`)
            // включает или гасит пункт меню удаления. Одиночный выбор остаётся прежним
            // `DataNode.CanDeleteNode` — совместимость S8 сохранена.
            state.CanDelete = GroupDeleteAllowed (doc, scope, state.CanDelete);

            // ФАЗА S12a-2: активность `Move up`/`Move down` — ПЕРЕНОС ДЕСКТОПНОЙ СЕМАНТИКИ КАСТЬ.
            // Одиночный узел: десктопный гейт меню `MainForm.cs:541-542`
            // (`CanOperateOnSelection (Predicates.MoveNodeUpPred)`) для одного узла сводится к
            // `DataNode.CanMoveNodeUp`/`CanMoveNodeDown` — сюда те же значения несут обёртки
            // `NbtMoveLogic.MoveNodeUpPred`/`MoveNodeDownPred` (порт `NodeTreeController.cs:1002-1012`).
            // ГРУППА: перемещаемый флаг узла — `ReorderNodeCapabilities` = `GroupCapabilities.Single`
            // (`NBTModel\Data\Nodes\DataNode.cs:351-354`), а `Single == 0x0` (`NodeCapabilities.cs:24`),
            // поэтому пересечение `caps &=` в `CanOperateOnNodesEx` (:1081) даёт `Single` и
            // `SufficientCapabilities` (:1149-1165) при числе узлов > 1 ОТКАЗЫВАЕТ. Значит при
            // множественном выборе (`_selection.Count > 1`) кнопки неактивны ДАЖЕ когда первичный
            // узел двигается: группового API перемещения нет — это не недоделка, а точный перенос
            // десктопного запрета (в отличие от удаления S11b, где `DeleteNodeCapabilities`
            // содержит групповые флаги и группа проходима).
            GroupCapabilities moveCaps;

            if (node != null && !GroupMoveBlocked (scope)) {
                state.CanMoveUp = NbtMoveLogic.MoveNodeUpPred (node, out moveCaps);
                state.CanMoveDown = NbtMoveLogic.MoveNodeDownPred (node, out moveCaps);

                // фаза S12b-2: отдельный гейт НЕ вводится — тот же одиночный гейт общий для
                // перемещения (S12a) и очистки (S12b); при группе оба флага остаются `false`
                state.CanClearList = NbtClearLogic.IsClearable (node);
            }

            // ФАЗА S13: гейт кнопки `Menu` — ВНЕ группового гейта: десктопное контекстное меню
            // работает и при групповом выборе (`BuildNodeContextMenu` на набор выбора не смотрит),
            // объект меню — первичный выбранный узел. `BuildMenu` читает `HasUnexpandedChildren`
            // (у file/region/directory-узлов — файловая система), поэтому считается ТОЛЬКО здесь,
            // в рабочем потоке. Out-отказ не нужен: кнопка активна ровно тогда, когда меню
            // непустое, а тексты отказа печатает ядро `MenuCore`.
            state.CanMenu = (node != null) && NbtTreeMenuLogic.BuildMenu (node, out _).Count > 0;

            // ФАЗА S15: гейт кнопки `Undo` — ВНЕ группового блока: undo откатывает ДОКУМЕНТ
            // ЦЕЛИКОМ (последний снапшот), а не выбранные теги, поэтому групповой выбор
            // (`GroupMoveBlocked`) его не гасит. Считается по параметру `undoAvailable` (снимок
            // `_undoAvailable`, сделанный вызывающим кодом в рабочем потоке — там же, где поле
            // обновляется при push/pop).
            state.CanUndo = undoAvailable;

            state.CanSave = (doc != null);

            // фаза S16: гейт кнопки `JSON` — ТОТ ЖЕ «документ открыт», что и `CanSave` (спека S16,
            // часть A п.2): сериализация и запись `<FilePath>.json` выполняются в `JsonExportCore`
            // (рабочий поток `RunModelAction`); модель для гейта не читается глубже наличия узла.
            state.CanJson = (doc != null);

            // фаза S9b-2: searchable-флаг считается здесь, а не в обработчике клика:
            // `NbtSearchLogic.IsSearchable` — это `DataNode.CanSearchNode` (свойство модели), и брать
            // его с UI-потока нельзя. Корень берётся тот же, что у ядер (`SearchScopeRoot`):
            // выбранный узел → тег-корень → узел документа.
            state.CanSearch = NbtSearchLogic.IsSearchable (SearchScopeRoot (scope));

            // фаза S9b-2b: канон правил для статусной строки. Считается здесь, потому что это снятие
            // состояния; `RulesetCore` обновляет кэш сам (сразу после `_searchRules = parsed`).
            state.RulesSummary = RulesSummaryFor (rules);

            return state;
        }

        // Групповой допуск удаления (фаза S11b) — в том же рабочем потоке, что и остальной расчёт
        // `ActionState`: план разыменовывает пути через `NbtEditScript.FindByPath`, а тот обязан
        // вызывать `Expand()` на посещённых узлах (ленивое чтение модели), то есть трогает модель.
        // Для уже выбранных тегов родителей эти узлы раскрыты самим деревом (иначе строк выбора не
        // было бы в списке), поэтому раскрытие здесь — проверка «пути всё ещё существуют», а не
        // новая работа. Число путей больше одного — единственный случай, когда гейт вообще может
        // отказаться: десктопная `SufficientCapabilities` вызывается только при `Count > 1`.
        private static bool GroupDeleteAllowed (DataNode doc, ScriptScope scope, bool singleAllowed)
        {
            List<string> paths = (scope != null) ? scope.SelectedPaths : null;

            if (paths == null || paths.Count < 2)
                return singleAllowed;

            return NbtBatchLogic.BuildDeletePlan (doc, paths).IsExecutable;
        }

        // Групповой запрет перемещения (фаза S12a-2) — ровно десктопная граница «узлов больше одного»
        // (`NodeTreeController.cs:1090-1091`: `SufficientCapabilities` вызывается только при
        // `Count > 1`, и для `caps = Single` она всегда отказывает). Разыменовывать пути и читать
        // модель здесь НЕ нужно — в отличие от группового удаления, где план проверяет пересечение
        // флагов каждого узла. Снимок `SelectedPaths` сделан на UI-потоке (`CaptureScope`), поэтому
        // метод остаётся статическим и не трогает живое поле `_selection` из рабочего потока.
        // ФАЗА S12b-2: тот же одиночный гейт общий для перемещения (S12a) и очистки (S12b).
        private static bool GroupMoveBlocked (ScriptScope scope)
        {
            List<string> paths = (scope != null) ? scope.SelectedPaths : null;

            return paths != null && paths.Count > 1;
        }

        private void ApplyActionState (ActionState state)
        {
            if (_editAction == null)
                return;

            _editAction.Enabled = state.CanEdit;
            _renameAction.Enabled = state.CanRename;
            _newAction.Enabled = state.CanCreate;
            _pasteAction.Enabled = state.CanPaste;
            _copyAction.Enabled = state.CanCopy;
            _cutAction.Enabled = state.CanCut;
            _deleteAction.Enabled = state.CanDelete;
            _saveAction.Enabled = state.CanSave;

            // фаза S16: кнопка `JSON` — из флага, посчитанного рабочим потоком (документ открыт)
            _jsonAction.Enabled = state.CanJson;

            // фаза S12a-2: кнопки перемещения — из полей одиночного гейта, посчитанных рабочим
            // потоком (при множественном выборе они уже `false`)
            _moveUpAction.Enabled = state.CanMoveUp;
            _moveDownAction.Enabled = state.CanMoveDown;

            // фаза S12b-2: кнопка очистки — из того же одиночного гейта (при группе уже `false`)
            _clearAction.Enabled = state.CanClearList;

            // фаза S13: кнопка `Menu` — из флага, посчитанного рабочим потоком (у узла есть
            // непустое меню); при групповом выборе остаётся активной — объект меню первичный узел
            _menuAction.Enabled = state.CanMenu;

            // фаза S15: кнопка `Undo` — из флага, принятого рабочим потоком параметром
            // `undoAvailable` (стек снапшотов непустой); групповой выбор его НЕ гасит
            _undoAction.Enabled = state.CanUndo;

            _doneAction.Enabled = (_actionPanel != null && _actionPanel.Visibility == ViewStates.Visible);

            // фаза S9b-2: панель поиска обновляется ТОГДА ЖЕ, когда обновляется панель действий —
            // так она получает и посчитанный рабочим потоком флаг `CanSearch`, и актуальный признак
            // живого обхода (`_searchState`) после каждого поиска/замены. Девять кнопок S8 при этом
            // остаются нетронутыми.
            _canSearchDocument = state.CanSearch;
            UpdateSearchLabels ();
            ApplySearchActionState ();
        }

        private void SetActionsEnabled (bool enabled)
        {
            if (_editAction == null)
                return;

            _editAction.Enabled = enabled;
            _renameAction.Enabled = enabled;
            _newAction.Enabled = enabled;
            _pasteAction.Enabled = enabled;
            _copyAction.Enabled = enabled;
            _cutAction.Enabled = enabled;
            _deleteAction.Enabled = enabled;
            _saveAction.Enabled = enabled;

            // фаза S16: ОБЯЗАТЕЛЬНАЯ точка — кнопка `JSON` гаснет вместе со всей панелью на время
            // рабочего потока (`BeginBusy`), иначе тап попал бы в запись файла во время чужой
            // операции; реальная активность возвращается через `ApplyActionState`
            _jsonAction.Enabled = enabled;

            // фаза S12a-2: ОБЯЗАТЕЛЬНАЯ точка — новые кнопки обязаны гаснуть вместе с остальной
            // панелью на время рабочего потока (`BeginBusy`), иначе тап по ним попал бы в модель
            // во время чужой операции
            _moveUpAction.Enabled = enabled;
            _moveDownAction.Enabled = enabled;

            // фаза S12b-2: ОБЯЗАТЕЛЬНАЯ точка — кнопка очистки гаснет вместе со всей панелью на
            // время рабочего потока (`BeginBusy`), иначе тап попал бы в модель во время чужой операции
            _clearAction.Enabled = enabled;

            // фаза S13: ОБЯЗАТЕЛЬНАЯ точка — кнопка `Menu` гаснет вместе со всей панелью на время
            // рабочего потока (`BeginBusy`), иначе тап попал бы в модель во время чужой операции
            _menuAction.Enabled = enabled;

            // фаза S15: ОБЯЗАТЕЛЬНАЯ точка — кнопка `Undo` гаснет вместе со всей панелью на время
            // рабочего потока (`BeginBusy`), иначе тап попал бы в рабочий поток отката во время
            // чужой операции; реальная активность возвращается через `ApplyActionState`
            _undoAction.Enabled = enabled;

            _doneAction.Enabled = enabled;
        }

        // ---- фаза S9b-2: активность кнопок панели поиска ----

        // Временное гашение кнопок панели поиска на время рабочего потока (`BeginBusy`). Отдельно от
        // `SetActionsEnabled`: панель поиска живёт независимо от панели действий S8, а «реальная»
        // активность возвращается через `ApplySearchActionState`.
        private void SetSearchActionsEnabled (bool enabled)
        {
            if (_findAction == null)
                return;

            _findAction.Enabled = enabled;
            _findNextAction.Enabled = enabled;
            _modeAction.Enabled = enabled;
            _replaceAction.Enabled = enabled;
            _replaceAllAction.Enabled = enabled;
            _delMatchAction.Enabled = enabled;
            _closeSearchAction.Enabled = enabled;
            _editRulesAction.Enabled = enabled;
            _editReplAction.Enabled = enabled;
            _searchAction.Enabled = enabled && _canSearchDocument;
        }

        // Активность кнопок панели поиска — по УЖЕ ГОТОВЫМ признакам (никаких обращений к модели):
        //   * `Search`       — документ открыт, показан режим дерева и рабочий поток свободен
        //                      (`_canSearchDocument` посчитан в `CaptureActionState`);
        //   * `Find` / `Replace all` / `Mode` / `Del match` — рабочий поток свободен и есть корень
        //                      поиска (`Replace all` работает и без активного обхода: он сам запускает
        //                      непрерывный проход от тег-корня);
        //   * `Next` / `Replace` — живой обход И курсор не исчерпан: `_searchState != null` и не
        //                      `_searchEnded`. Ядро обнуляет `_searchState` на `runAll` (`searchall`,
        //                      `replaceall`), но ОДИН шаг с `result=end` оставляет обход живым, поэтому
        //                      исчерпанность снимается отдельным флагом (`CaptureSearchEndState`,
        //                      считается в рабочем потоке);
        //   * `Close`        — пока панель видна (закрытие не отменяет рабочий поток и не сбрасывает
        //                      состояние);
        //   * `Rules` / `Repl` (фаза S9b-2b) — пока панель ОТКРЫТА, есть документ с поисковой
        //                      возможностью и поток свободен. `SearchPanelVisible()` здесь строже, чем
        //                      `docReady` у соседних кнопок: редакторы открывают модальные диалоги, и
        //                      активная под скрытой панелью кнопка `Rules` означала бы «действие
        //                      недоступно, но доступно», что ломает и смысл ряда, и смоук-проверку
        //                      `enabled` для спрятанного ряда.
        // На устройстве проверяется дампом: у выключенной кнопки `enabled="false"` при сохранённом
        // `text=` (скрывать их нельзя — то же правило, что у девяти кнопок S8).
        private void ApplySearchActionState ()
        {
            if (_findAction == null)
                return;

            bool idle = !_busy;
            bool docReady = idle && _treeMode && _canSearchDocument;
            bool live = docReady && (_searchState != null) && !_searchEnded;

            _searchAction.Enabled = docReady;
            _findAction.Enabled = docReady;
            _replaceAllAction.Enabled = docReady;
            _modeAction.Enabled = docReady;
            _delMatchAction.Enabled = docReady;
            _findNextAction.Enabled = live;
            _replaceAction.Enabled = live;
            _closeSearchAction.Enabled = SearchPanelVisible ();
            _editRulesAction.Enabled = idle && SearchPanelVisible () && _canSearchDocument;
            _editReplAction.Enabled = idle && SearchPanelVisible () && _canSearchDocument;
        }

        // Рабочий поток: «исчерпан ли обход» после операции панели. Проверяется ПОСЛЕ ядра, поэтому
        // видит и состояние счётчиков колбэков (`INbtSearchState.Ended` — ставится `EndCallback`), и
        // итог шага (`NbtSearchResult.Ended`), и `IsTerminated` (через `SearchResultToken`).
        private void CaptureSearchEndState ()
        {
            if (_searchState == null) {
                _searchEnded = false;
                return;
            }

            INbtSearchState counters = _searchState as INbtSearchState;

            bool ended = (counters != null && counters.Ended)
                         || (_searchResult != null && _searchResult.Ended)
                         || (_searchResult != null && NbtSearchLogic.SearchResultToken (_searchResult) == "end");

            _searchEnded = ended;
        }

        // Подписи-состояния панели: режим (`mode: name|value|rule`) и флаг удаления совпавших
        // (`Del match: off|on`). Обе меняются только тапом по соответствующей кнопке, поэтому их
        // пересчёт привязан к обновлению активности, а не к поиску.
        private void UpdateSearchLabels ()
        {
            if (_modeAction != null)
                _modeAction.Text = GetString (ModeLabelRes (CurrentSearchMode ()));

            if (_delMatchAction != null) {
                _delMatchAction.Text = GetString (_deleteMatching
                    ? Resource.String.act_del_match_on
                    : Resource.String.act_del_match_off);
            }
        }

        private bool SearchPanelVisible ()
        {
            return _searchPanel != null && _searchPanel.Visibility == ViewStates.Visible;
        }

        // Скрытие панели поиска (уход в браузер, смена каталога, закрытие документа). Состояние
        // ОБХОДА здесь НЕ сбрасывается — за это отвечает `ResetSearchRuntime` в `OpenDocument`/
        // `ClearDocument`; здесь только видимость и активность кнопок, чтобы над чужим каталогом не
        // осталась панель с рабочими кнопками.
        private void HideSearchPanel ()
        {
            if (_searchPanel == null)
                return;

            _searchPanel.Visibility = ViewStates.Gone;
            ApplySearchActionState ();
        }

        // Узел ДОКУМЕНТА — именно тот, что открыт `OpenDocument` (`result.Node`): `Save()` у него
        // пишет файл/region целиком, сначала обходя изменённых детей (`DataNode.Save`,
        // DataNode.cs:163-171; `NbtFileDataNode.SaveCore` — NbtFileDataNode.cs:134-140).
        private DataNode DocumentNode ()
        {
            if (_document != null && _document.Node != null)
                return _document.Node;

            return _treeRoot;
        }

        // ---- кнопки панели ----

        private void DoEdit ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("edit", node, delegate (DataNode target) { return EditNodeCore (target); });
        }

        private void DoRename ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("rename", node, delegate (DataNode target) { return RenameNodeCore (target); });
        }

        private void DoNew ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("new", node, delegate (DataNode target) { return CreateNodeCore (target); });
        }

        private void DoPaste ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("paste", node, delegate (DataNode target) { return PasteNodeCore (target); });
        }

        private void DoCopy ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("copy", node, delegate (DataNode target) { return CopyNodeCore (target); });
        }

        private void DoCut ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("cut", node, delegate (DataNode target) { return CutNodeCore (target); });
        }

        // ФАЗА S12a-2: `Move up`/`Move down` — ОДИНОЧНЫЕ команды, объект операции — первичный
        // выбранный узел `_selected` (ровно десктопная цепочка `MainForm.cs:884-892` →
        // `MoveSelectionUp ()` → `MoveNodeUp (SelectedNode)`, `NodeTreeController.cs:529-535`:
        // и на десктопе при множественном выборе двигается ОДИН `SelectedNode`). Набор целиком здесь
        // не участвует; при множественном выборе кнопки погашены групповым гейтом
        // (`GroupMoveBlocked`), поэтому ход сюда с группы невозможен и отдельной проверки в
        // обработчике нет — тот же порядок, что у `DoEdit`/`DoCopy`.
        private void DoMoveUp ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("moveup", node, delegate (DataNode target) { return MoveNodeCore (target, NbtMoveLogic.OffsetUp); });
        }

        // То же вниз (`ChangeRelativePosition (+1)`), см. комментарий к `DoMoveUp`.
        private void DoMoveDown ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("movedown", node, delegate (DataNode target) { return MoveNodeCore (target, NbtMoveLogic.OffsetDown); });
        }

        // ФАЗА S12b-2: `Clear list` — ОДИНОЧНАЯ команда, объект операции — первичный выбранный узел
        // `_selected`. Группового API очистки нет (осознанная девиация: на десктопе команды очистки
        // нет вовсе, см. комментарий к полю `_clearAction`); при множественном выборе кнопка погашена
        // тем же одиночным гейтом `GroupMoveBlocked`, поэтому ход сюда с группы невозможен и отдельной
        // проверки в обработчике нет — тот же порядок, что у `DoMoveUp`/`DoMoveDown`.
        private void DoClearList ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("clearlist", node, delegate (DataNode target) { return ClearListCore (target); });
        }

        // ФАЗА S13: `Menu` — триггер Android-адаптации контекстного меню узлов дерева (кнопка
        // ТРЕТЬЕГО ряда панели действий). Объект операции — первичный выбранный узел `_selected`
        // (десктопный эталон — `BuildNodeContextMenu`, `NodeTreeController.cs:804-851`); при
        // групповом выборе кнопка остаётся активной (десктопное меню от набора не зависит), а меню
        // действует на первичный узел. Долгий тап остаётся выбором (S8/S11b) и НЕ переопределяется;
        // `Open in Explorer` не переносится (осознанная девиация: в режиме дерева `DirectoryDataNode`
        // не встречается — см. комментарий к полю `_menuAction`).
        private void DoMenu ()
        {
            DataNode node = _selected;
            if (node == null) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("menu", node, delegate (DataNode target) { return MenuCore (target); });
        }

        // ============================================================
        //  ФАЗА S15: undo последнего мутационного изменения (Android-extra)
        // ============================================================
        //
        // Десктопного аналога нет вовсе (report.md §3 «Не реализовано: undo»). Механизм —
        // решения координатора S15 (спека п.«Решения» 1/3/4):
        //   • снапшот = сериализованные байты документа ДО мутации: файл
        //     `nbte_undo_<seq>.dat` в app-private `Context.CacheDir`; сериализация — ТЕМ ЖЕ
        //     модельным writer'ом, что и `NbtFileDataNode.SaveCore` (`NbtTree.WriteTo` через
        //     `NBTFile.GetDataOutputStream`), сжатие — как у документа (`_compressionType`);
        //     `NbtFileDataNode.TryCreateFrom` пробует gzip, затем none — любой из них годен;
        //   • снапшот ставится В РАБОЧЕМ ПОТОКЕ ДО мутации (хук в `RunModelAction` перед
        //     `work`); виды — канон ЧИСТОГО слоя `NbtUndoLogic.IsMutatingKind` (включая вид
        //     меню `menu:moveup`/`menu:movedown`); скриптовые `nbte-act`-операции хуком НЕ
        //     покрыты (спека фиксирует хук именно в `RunModelAction`);
        //   • стек — LIFO, ёмкость `NbtUndoLogic.Capacity` (8); переполнение вытесняет самый
        //     СТАРЫЙ снапшот вместе с файлом; стек живёт В ПАМЯТИ (между запусками не
        //     сохраняется — девиация спеки S15 п.3);
        //   • успешный undo заменяет документ разобранным узлом, раскрывает до глубины
        //     `UndoExpandDepth` (как при обычном открытии), ОЧИЩАЕТ выбор (девиация: состояние
        //     раскрытия/выбора после undo не восстанавливается) и удаляет файл снапшота;
        //   • ровно одна `NBTE-UNDO <docPath> result=ok|fail[ error=<токен>]` на попытку
        //     (печататель `NbtProbeLog.Undo`, формат — только там); при успехе Rebuild=true —
        //     ровно одна `NBTE-TREE` в UI-продолжении.
        //   • РЕГИОН/КАТАЛОГ: single-file-сериализация region-документа невозможна (это набор
        //     чанков), поэтому `TryPushUndoSnapshot` для них снапшот НЕ ставит — кнопка `Undo`
        //     для таких документов гаснет (стек пуст). Зафиксировано как девиация в отчёте.
        //
        // Потоки: `_undoStack` мутирует рабочий поток (push — хук `RunModelAction`, pop —
        // `UndoCore`); `ClearUndoStack` вызывается из рабочего потока `OpenDocument` и из
        // UI-продолжения `ClearDocument` — `_undoLock` страхует от гонки. `_undoAvailable` —
        // bool для гейта (UI читает только bool — дисциплина `_canSearchDocument`).

        // Рефлексия в приватные поля `NbtFileDataNode` (`_tree` — NbtTree с ТЕКУЩИМ
        // in-memory-состоянием, `_compressionType` — сжатие документа). Зачем рефлексия: у
        // модели НЕТ публичного API сериализации узла документа в произвольный путь
        // (`NbtFileDataNode.SaveCore` пишет только в свой `_path`, `_tree` приватен;
        // `CompoundTagContainer` корневой `TagNodeCompound` не отдаёт), а правка NBTModel
        // спеку S15 не входит. Поля стабильны (модель с фазы S5 не менялась); если поле
        // исчезнет — `UndoTreeField == null` и снапшоты не ставятся (операция НЕ прерывается).
        private static readonly System.Reflection.FieldInfo UndoTreeField =
            typeof (NbtFileDataNode).GetField ("_tree",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        private static readonly System.Reflection.FieldInfo UndoCompressionField =
            typeof (NbtFileDataNode).GetField ("_compressionType",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        // Кнопка `Undo` (пятая в третьем ряду): объект операции — ДОКУМЕНТ ЦЕЛИКОМ, а не
        // выбранный тег, поэтому выбор не требуется и цель — узел документа (как у `save`).
        private void DoUndo ()
        {
            DataNode doc = DocumentNode ();

            RunModelAction ("undo", doc, delegate (DataNode target) { return UndoCore (); });
        }

        // Снапшот ДО мутации (рабочий поток, хук `RunModelAction` до `work`). Любой отказ —
        // МОЛЧАЛИВЫЙ и НЕ отменяет операцию: неудачный снапшот означает лишь, что undo не
        // получит этот слой. Исключение наружу не выпускается намеренно (каркас `work` уже
        // имеет свой обработчик, и сбой кэша не имеет права уронить операцию модели).
        private void TryPushUndoSnapshot ()
        {
            try {
                DataNode doc = DocumentNode ();
                NbtFileDataNode fileDoc = doc as NbtFileDataNode;

                // region/каталог/модель без дерева — single-file-сериализации нет (см. выше).
                if (fileDoc == null || UndoTreeField == null)
                    return;

                NbtTree tree = (NbtTree) UndoTreeField.GetValue (fileDoc);
                string docFile = (_document != null) ? _document.FilePath : null;

                if (tree == null) {
                    // Документ НИ РАЗУ не раскрывался (`_tree` появляется только в
                    // `ExpandCore`): мутаций в нём до этой операции быть не могло, поэтому
                    // состояние на диске РАВНО состоянию до мутации — снапшот есть копия
                    // самого файла (`NbtFileDataNode.TryCreateFrom` читает gzip/none как есть).
                    if (string.IsNullOrEmpty (docFile) || !File.Exists (docFile))
                        return;

                    lock (_undoLock) {
                        _undoSeq++;
                        string snapshot = Path.Combine (CacheDir.AbsolutePath, NbtUndoLogic.SnapshotName (_undoSeq));

                        File.Copy (docFile, snapshot, true);
                        PushUndoLocked (snapshot);
                    }

                    return;
                }

                // Документ раскрыт: сериализуем ТЕКУЩЕЕ in-memory-состояние тем же writer'ом,
                // что и `NbtFileDataNode.SaveCore` (сжатие — как у документа; резерв — GZip,
                // его тоже разбирает `TryCreateFrom`).
                Substrate.Core.CompressionType compression = (UndoCompressionField != null)
                    ? (Substrate.Core.CompressionType) UndoCompressionField.GetValue (fileDoc)
                    : Substrate.Core.CompressionType.GZip;

                lock (_undoLock) {
                    _undoSeq++;
                    string snapshot = Path.Combine (CacheDir.AbsolutePath, NbtUndoLogic.SnapshotName (_undoSeq));

                    using (Stream stream = new Substrate.Core.NBTFile (snapshot).GetDataOutputStream (compression)) {
                        tree.WriteTo (stream);
                    }

                    PushUndoLocked (snapshot);
                }
            } catch (Exception) {
                // сбой снапшота — не сбой операции (см. комментарий выше)
            }
        }

        // Push под `_undoLock` + вытеснение по ёмкости: самый СТАРЫЙ снапшот (`_undoStack[0]`)
        // удаляется вместе с файлом (LIFO — стек дописывается в конец). Вызывается из рабочего
        // потока под `_undoLock`.
        private void PushUndoLocked (string snapshotPath)
        {
            _undoStack.Add (snapshotPath);

            while (_undoStack.Count > NbtUndoLogic.Capacity) {
                string oldest = _undoStack[0];

                _undoStack.RemoveAt (0);
                DeleteUndoSnapshot (oldest);
            }

            _undoAvailable = true;
        }

        // Ядро undo (рабочий поток): pop снапшота → разбор → замена документа → удаление файла.
        // РОВНО одна `NBTE-UNDO` на попытку (печататель `NbtProbeLog.Undo`); при отказе
        // документ НЕ тронут (десктопная дисциплина отказа S12a/S12b).
        private ActionOutcome UndoCore ()
        {
            ActionOutcome outcome = new ActionOutcome ();
            string docPath = DocumentProbePath (DocumentNode ());

            string snapshotPath = null;

            lock (_undoLock) {
                // `_document == null` при непустом стеке недостижим (очистка стека привязана к
                // смене/закрытию документа), но проверка делает отказ единым (`nostack`).
                if (_document != null && _undoStack.Count > 0) {
                    snapshotPath = _undoStack[_undoStack.Count - 1];
                    _undoStack.RemoveAt (_undoStack.Count - 1);
                    _undoAvailable = _undoStack.Count > 0;
                }
            }

            // 1. Стек пуст (или документа нет) — откатывать нечего. Кнопка по гейту погашена,
            //    но ядро печатает отказ само: пробел в логе «кнопка не сработала» недопустим.
            if (string.IsNullOrEmpty (snapshotPath)) {
                NbtProbeLog.Undo (docPath, false, NbtUndoLogic.ErrorToken (NbtUndoLogic.UndoOp.NoStack));

                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = NbtUndoLogic.ErrorText (NbtUndoLogic.UndoOp.NoStack);

                return outcome;
            }

            // 2. Разбор снапшота: `NbtFileDataNode.TryCreateFrom` пробует gzip, затем none —
            //    любой годен; null — отказ разбора, исключение — отказ ввода-вывода. Файл
            //    удаляется в обоих случаях: битый снапшот не должен занимать кэш и не должен
            //    переигрываться повторно.
            NbtFileDataNode restored = null;
            NbtUndoLogic.UndoOp failOp = NbtUndoLogic.UndoOp.Parse;

            try {
                restored = NbtFileDataNode.TryCreateFrom (snapshotPath);
            } catch (Exception) {
                failOp = NbtUndoLogic.UndoOp.Io;
            }

            if (restored == null) {
                DeleteUndoSnapshot (snapshotPath);

                NbtProbeLog.Undo (docPath, false, NbtUndoLogic.ErrorToken (failOp));

                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = NbtUndoLogic.ErrorText (failOp) + ": " + snapshotPath;

                return outcome;
            }

            // 3. Замена документа разобранным узлом (рабочий поток — модель трогается здесь;
            //    `_document` перезаписывается целиком, как при открытии; `FilePath` — прежний:
            //    откатывается ТОТ ЖЕ файл).
            _document.Node = restored;
            _treeRoot = restored;
            _document.ChunkCount = -1;
            _document.Error = null;

            // Раскрытие — как при обычном открытии (глубина `UndoExpandDepth`); NBTE-EXPAND не
            // печатается: первичное раскрытие фиксирует единственная `NBTE-TREE` UI-продолжения
            // (комментарий `AutoExpandToDepth`).
            AutoExpandToDepth (restored, 0, UndoExpandDepth);

            // Тег-корень — канон `NbtDocumentOpener.ResolveTagsRoot` (приватный; логика
            // продублирована здесь дословно: одиночный compound-ребро → спуск на уровень ниже и
            // его раскрытие; иначе — сам узел). Без этого `CaptureScope.TagsRoot` указывал бы на
            // узлы СТАРОГО дерева (поиск/замена обошли бы мёртвый узел).
            _document.TagsRoot = UndoTagsRootCore (restored);
            _document.ChildCount = (_document.TagsRoot != null) ? _document.TagsRoot.Nodes.Count : 0;

            // 4. Файл снапшота удалён — undo израсходован.
            DeleteUndoSnapshot (snapshotPath);

            NbtProbeLog.Undo (docPath, true, null);

            // Девиация (спека S15 решение 4): состояние раскрытия/выбора НЕ восстанавливается —
            // выбор очищается (UI-продолжение по `ActionOutcome.DropSelection` вызывает
            // `ClearSelection`: строка `NBTE-SELECT … action=clear` печатается, только если
            // набор был непустым).
            outcome.Rebuild = true;
            outcome.DropSelection = true;
            outcome.Note = "undo: " + docPath;

            return outcome;
        }

        // Удаление файла снапшота (best-effort: отсутствующий файл — не ошибка; сбой удаления
        // не имеет права сделать отказ undo/вытеснения видимым как сбой операции).
        private static void DeleteUndoSnapshot (string snapshotPath)
        {
            try {
                if (!string.IsNullOrEmpty (snapshotPath))
                    File.Delete (snapshotPath);
            } catch (Exception) {
                // удаление не отменяет итог операции
            }
        }

        // Очистка стека при СМЕНЕ/ЗАКРЫТИИ документа (правка 3 спеки S15): все файлы удаляются
        // с диска, флаг гейта снимается. Вызывается из рабочего потока `OpenDocument` (перед
        // открытием нового документа) и из `ClearDocument` (UI-поток; файлы кэша малы,
        // удаление best-effort). Под `_undoLock` — против параллельного рабочего потока.
        private void ClearUndoStack ()
        {
            lock (_undoLock) {
                foreach (string snapshot in _undoStack)
                    DeleteUndoSnapshot (snapshot);

                _undoStack.Clear ();
                _undoAvailable = false;
            }
        }

        // Тег-корень после undo — канон `NbtDocumentOpener.ResolveTagsRoot` (метод приватный,
        // логика продублирована дословно). Узел уже раскрыт `AutoExpandToDepth`, поэтому
        // `child.Expand ()` здесь — повторный no-op (`ExpandCore` ленив и идемпотентен).
        private static DataNode UndoTagsRootCore (DataNode node)
        {
            if (node is NbtFileDataNode && node.Nodes.Count == 1) {
                DataNode child = null;

                foreach (DataNode n in node.Nodes) {
                    child = n;
                    break;
                }

                if (child is TagCompoundDataNode) {
                    child.Expand ();
                    return child;
                }
            }

            return node;
        }

        // ФАЗА S11b: `Delete` удаляет ВЕСЬ набор выбора (одиночный выбор — частный случай того же
        // пути) с подтверждением и групповым гейтом. Скриптовый `delete:<путь>` фазы S8 — по-прежнему
        // атомарная операция БЕЗ подтверждения: её семантика и лог не тронуты (иначе все старые
        // сценарии S8/S9 изменили бы свой лог).
        private void DoDelete ()
        {
            ScriptScope scope = CaptureScope ();
            List<string> paths = SelectionPathsSnapshot ();

            if (paths.Count == 0) {
                _statusNote = "no node selected";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("delete", _selected, delegate (DataNode target) {
                return DeleteSelectionCore (scope, paths);
            });
        }

        // Снимок набора выбора для удаления (UI-поток, чтения модели нет — только строки путей).
        // Если набор пуст, но первичный узел выбран (например, курсором поиска), удаляется он один:
        // именно это и показывает пользовательская подсветка.
        private List<string> SelectionPathsSnapshot ()
        {
            List<string> paths = _selection.Paths ();

            if (paths.Count == 0 && _selected != null) {
                string path = NodePathOf (_selected);

                if (!string.IsNullOrEmpty (path))
                    paths.Add (path);
            }

            return paths;
        }

        private void DoSave ()
        {
            DataNode doc = DocumentNode ();
            if (doc == null) {
                _statusNote = "no open document";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("save", doc, delegate (DataNode target) { return SaveDocumentCore (target, null); });
        }

        // ФАЗА S16: `JSON` — экспорт открытого документа (кнопка `JSON`, ВТОРОЙ ряд панели
        // действий). Объект операции — ДОКУМЕНТ ЦЕЛИКОМ (как у `save`), выбор не требуется.
        // Ровно одна `NBTE-JSON` на попытку печатается в `JsonExportCore` (рабочий поток).
        private void DoJson ()
        {
            DataNode doc = DocumentNode ();
            if (doc == null) {
                _statusNote = "no open document";
                SetSummary (BuildSummaryText ());
                return;
            }

            RunModelAction ("json", doc, delegate (DataNode target) { return JsonExportCore (target); });
        }

        // NBTE-JSON <docPath> bytes=<N> result=ok|fail[ error=<токен>] — РОВНО ОДНА строка на
        // попытку (отказная тоже: иначе «кнопка не сработала» неотличима от «кнопки нет»).
        // Канон данных — ЧИСТЫЙ слой `NbtJsonLogic` (зеркало `NBTUtil --json`, ИЗМЕРЕН: файл-
        // уровень — корневой компаунд tag-детей документа, `level.dat` → `{"Data": …}`; массивы
        // байт/инт — числовые; short/long массивы — числовые вместо легаси-дефекта «пустое
        // значение»; форматирование — STJ; девиации — в комментариях слоя и в отчёте S16).
        // Путь = `<FilePath документа>.json` (фиксированный суффикс `NbtJsonLogic.ExportPathOf`;
        // ПЕРЕЗАПИСЬ существующего файла БЕЗ подтверждения — девиация, зафиксированная спекой
        // S16 часть A п.3 и в отчёте). При успехе `Rebuild = false` (экспорт модель и дерево НЕ
        // меняет — ни `NBTE-TREE`, ни пересборки), Note = `json: <path> (<N> bytes)`. Токены:
        // `io` — сбой сериализации/записи; `none` — нет документа (защитная ветка; гейт
        // `ActionState.CanJson` её недостижим — как «no open document» у `SaveDocumentCore`).
        private ActionOutcome JsonExportCore (DataNode doc)
        {
            ActionOutcome outcome = new ActionOutcome ();

            outcome.Rebuild = false;

            if (doc == null) {
                NbtProbeLog.Json ("-", 0, false, NbtJsonLogic.NoneError);
                outcome.Failed = true;
                outcome.Note = "JSON FAILED: нет открытого документа";
                return outcome;
            }

            // Путь документа — тот же, что у `NBTE-SAVE`/`NBTE-TREE` (снимок `_document.FilePath`
            // в рабочем потоке — та же дисциплина, что у `SaveDocumentCore`).
            string docPath = (_document != null && !string.IsNullOrEmpty (_document.FilePath))
                ? _document.FilePath
                : doc.NodePath;
            string jsonPath = NbtJsonLogic.ExportPathOf (docPath);

            try {
                string json = NbtJsonLogic.SerializeDocument (doc);
                byte[] bytes = Encoding.UTF8.GetBytes (json);

                // Перезапись без подтверждения — девиация спеки S16 (фиксирована выше).
                File.WriteAllBytes (jsonPath, bytes);

                // `bytes=` — число байт записанного файла (равно длине UTF-8-последовательности).
                NbtProbeLog.Json (docPath, bytes.Length, true, null);

                outcome.Note = "json: " + jsonPath + " (" + bytes.Length + " bytes)";
            } catch (Exception e) {
                NbtProbeLog.Json (docPath, 0, false, NbtJsonLogic.IoError);
                outcome.Failed = true;
                outcome.Note = "JSON FAILED " + jsonPath + ": " + e.GetType ().Name + ": " + e.Message;
            }

            return outcome;
        }

        // Закрыть панель и снять выбор: узел и раскрытость дерева остаются в модели.
        private void DoDone ()
        {
            ClearSelection ();

            if (_actionPanel != null)
                _actionPanel.Visibility = ViewStates.Gone;

            _statusNote = null;
            SetActionsEnabled (false);
            SetSummary (BuildSummaryText ());
        }

        // ---- ядра операций: ОДНИ И ТЕ ЖЕ методы для интерактивного режима и для `nbte-act` ----

        // NBTE-EDIT <nodePath> tagtype=<TagType> result=… [error=…] [display=…]
        // `display=` при result=ok — узел ПОСЛЕ применения, при cancel/fail — ДО правки
        // (`NbtEditLogic.EditDisplayValue`; формат собирается в чистом коде, его проверяет s8probe).
        private ActionOutcome EditNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string tagType = TagTypeNameOf (node);

            // ЗНАЧЕНИЕ ДО ПРАВКИ: нужно только для отказа/отмены (узла после правки уже нет —
            // старое значение потеряно), для `result=ok` строка берёт состояние после применения.
            string displayBefore = SafeDisplayOf (node);

            if (!node.CanEditNode) {
                NbtProbeLog.Edit (node, tagType, "fail", "node is not editable", displayBefore);
                outcome.Failed = true;
                outcome.Note = "edit refused (not editable): " + node.NodePath;
                return outcome;
            }

            _formHost.ResetOutcome ();

            bool ok;
            try {
                ok = node.EditNode ();
            } catch (Exception e) {
                NbtProbeLog.Edit (node, tagType, "fail", e.GetType ().Name + ": " + e.Message, displayBefore);
                outcome.Failed = true;
                outcome.Note = "EDIT FAILED " + node.NodePath;
                return outcome;
            }

            string result = ok ? "ok" : ClassifyFormFailure ();
            string display = NbtEditLogic.EditDisplayValue (node, result, displayBefore);

            NbtProbeLog.Edit (node, tagType, result, ok ? null : FormFailureReason (), display);

            outcome.Failed = !ok;
            outcome.Note = ok ? ("edited: " + node.NodePath) : ("edit " + result + ": " + node.NodePath);

            return outcome;
        }

        // NBTE-RENAME <nodePath> old=<name> new=<name> result=ok|cancel|fail
        private ActionOutcome RenameNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // явный гейтинг по возможности модели: у детей TAG_List (ordered-контейнер) rename
            // недоступен, и без этой проверки лог дал бы `result=cancel`, хотя диалог не показывался
            if (!node.CanRenameNode) {
                NbtProbeLog.Rename (node, "fail", NodeNameOf (node), "-");
                NbtProbeLog.Failure (node.NodePath, "rename fail: node is not renamable");
                outcome.Failed = true;
                outcome.Note = "rename refused (not renamable): " + node.NodePath;
                return outcome;
            }

            _formHost.ResetOutcome ();

            bool ok;
            try {
                ok = node.RenameNode ();
            } catch (Exception e) {
                // формат NBTE-RENAME фиксирован (old/new/result), поэтому причина исключения уходит
                // отдельной служебной строкой NBTE-FAIL
                NbtProbeLog.Rename (node, "fail", NodeNameOf (node), "-");
                NbtProbeLog.Failure (node.NodePath, "rename: " + e.GetType ().Name + ": " + e.Message);
                outcome.Failed = true;
                outcome.Note = "RENAME FAILED " + node.NodePath;
                return outcome;
            }

            // old/new берём из хоста: у `NbtFileDataNode` rename меняет имя корневого compound, а НЕ
            // имя файла (`NbtFileDataNode.RenameNode`, NbtFileDataNode.cs:156-173), из-за чего
            // `NodeName` узла не меняется вовсе (report.md §6) — по одному только NodeName лог врал бы.
            string oldName = _formHost.LastRenameFrom ?? NodeNameOf (node);
            string newName = ok ? (_formHost.LastRenameTo ?? NodeNameOf (node)) : "-";

            string result = ok ? "ok" : ClassifyFormFailure ();

            // NBTE-RENAME печатается строго по зафиксированному формату (error= там не предусмотрено);
            // причина отказа, если она есть из формы валидации, уходит отдельной NBTE-FAIL
            NbtProbeLog.Rename (node, result, oldName, newName);

            if (!ok) {
                string reason = FormFailureReason ();

                if (!string.IsNullOrEmpty (reason))
                    NbtProbeLog.Failure (node.NodePath, "rename " + result + ": " + reason);
            }

            outcome.Failed = !ok;
            outcome.Note = ok ? ("renamed " + oldName + " -> " + newName) : ("rename " + result + ": " + node.NodePath);

            return outcome;
        }

        // NBTE-CREATE <parentPath> tagtype=<TagType> name=<name> actual=<TagType|-> result=…
        // `tagtype=` — ЗАПРОШЕННЫЙ тип, `actual=` — тип TagNode, реально созданного фабрикой форм
        // (`AndroidFormHost.LastCreatedTagType`): десктопный дефект подменяет TAG_Short_Array на
        // TAG_Byte, и без `actual=` лог утверждал бы в файле то, чего в нём нет (отчёт §6).
        private ActionOutcome CreateNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            List<TagType> allowed = NbtEditScript.CreatableTypes (node);

            if (allowed.Count == 0) {
                NbtProbeLog.Create (node, "-", "-", "-", "fail");
                outcome.Failed = true;
                outcome.Note = "create refused (no creatable tag types): " + node.NodePath;
                return outcome;
            }

            TagType type;
            if (!_formHost.PickTagType (allowed, out type)) {
                string refused = ClassifyFormFailure ();
                NbtProbeLog.Create (node, "-", "-", "-", refused);
                outcome.Failed = true;
                outcome.Note = "create " + refused + ": " + node.NodePath;
                return outcome;
            }

            // OWNER-ПРОВЕРКА ВЫБРАННОГО ТИПА (ТЗ фазы S8 п.4): модель отклоняет тип вне
            // `CanCreateTag` ЭТОГО узла ещё ДО вызова делегата (`TagCompoundDataNode.CreateNode:49-50`,
            // `TagListDataNode.CreateNode:59-60`), поэтому иначе операция провалилась бы молча.
            if (!node.CanCreateTag (type)) {
                NbtProbeLog.Create (node, type.ToString (), "-", "-", "fail");
                outcome.Failed = true;
                outcome.Note = "create refused (type " + type + " not creatable here): " + node.NodePath;
                return outcome;
            }

            int before = node.Nodes.Count;

            _formHost.ResetOutcome ();

            bool ok;
            try {
                ok = node.CreateNode (type);
            } catch (Exception e) {
                NbtProbeLog.Create (node, type.ToString (), "-", "-", "fail");
                NbtProbeLog.Failure (node.NodePath, "create: " + e.GetType ().Name + ": " + e.Message);
                outcome.Failed = true;
                outcome.Note = "CREATE FAILED " + node.NodePath;
                return outcome;
            }

            string name = CreatedTagName (node, before);
            string actual = ok ? (_formHost.LastCreatedTagType ?? "-") : "-";
            string result = ok ? "ok" : ClassifyFormFailure ();
            NbtProbeLog.Create (node, type.ToString (), name, actual, result);

            outcome.Failed = !ok;
            outcome.Note = ok ? ("created " + type + " (" + actual + ") " + name) : ("create " + result + ": " + node.NodePath);

            return outcome;
        }

        // NBTE-DELETE <nodePath> result=ok|fail
        private ActionOutcome DeleteNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // ФАЗА S11b (дефект-фикс по смоку на устройстве): ПУТЬ СНИМАЕТСЯ ДО ЛЮБОЙ МУТАЦИИ
            // МОДЕЛИ. `DataNode.DeleteNode ()` ОТКРЕПЛЯЕТ узел (`Parent = null`), а `NodePath`
            // откреплённого узла легаси-модель строит как `/*` (цепочки родителей больше нет).
            // Десктоп путь после удаления не печатает (у него есть `TreeNode`), а нашему логу
            // удалённый тег обязан называть: иначе (а) идентификатор тега теряется, (б) элизация
            // «родитель + потомки» неотличима от удаления нескольких отдельных тегов, (в) ветка
            // отказа (`result=cancel`, где пути настоящие) расходится с веткой успеха.
            // Формат `NBTE-DELETE <nodePath> result=ok|fail|cancel` НЕ меняется — меняется только
            // МОМЕНТ снятия пути; модель (`NodePath`/`DeleteNode`) не тронута.
            string path = NodePathOf (node);

            if (!node.CanDeleteNode) {
                NbtProbeLog.Delete (path, "fail");
                outcome.Failed = true;
                outcome.Note = "delete refused (not deletable): " + path;
                return outcome;
            }

            bool ok;
            try {
                ok = node.DeleteNode ();
            } catch (Exception e) {
                // Зафиксированный автотестами легаси-дефект: у cubic-чанка `CanDeleteNode == true`,
                // но `DeleteNode()` бросает NRE, потому что `RegionParent == null` (report.md §6).
                // Печатаем ПРЕЖНИЙ снимок пути: после исключения состояние узла непредсказуемо
                // (узел мог быть откреплён уже частично), повторное чтение `NodePath` дало бы `/*`.
                NbtProbeLog.Delete (path, "fail");
                NbtProbeLog.Failure (path, "delete: " + e.GetType ().Name + ": " + e.Message);
                outcome.Failed = true;
                outcome.Note = "DELETE FAILED " + path;
                return outcome;
            }

            NbtProbeLog.Delete (path, ok ? "ok" : "fail");

            if (ok)
                outcome.DropSelection = true;

            outcome.Failed = !ok;
            outcome.Note = ok ? ("deleted: " + path) : ("delete refused: " + path);

            return outcome;
        }

        // NBTE-MOVE <nodePath> dir=up|down old=<i> new=<i> result=ok|fail [error=<token>]
        //
        // ЕДИНОЕ ядро перемещения для кнопок `Move up`/`Move down` и для `nbte-act
        // moveup:`/`movedown:` (тот же образец, что `DeleteNodeCore`/`CutNodeCore`). Единственный
        // исполнитель мутации — модель (`NbtMoveLogic.TryMove` → `ChangeRelativePosition (±1)`);
        // при отказе модель НЕ тронута (десктопная дисциплина `NodeTreeController.cs:499-527`),
        // поэтому `Rebuild = false` и пересборка плоского списка не печатает лишнюю NBTE-TREE.
        // Исключения из модели сюда не долетают по своей природе (гейты сняты в слое), а любая
        // нештатная ситуация ловится каркасом `RunModelAction`/`RunScriptedActions` — одна
        // служебная NBTE-FAIL, и правило «один MOVE + одна FAIL» не нарушается.
        private ActionOutcome MoveNodeCore (DataNode node, int offset)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // ПУТЬ СНИМАЕТСЯ ДО ЛЮБОЙ МУТАЦИИ (урок §6 фазы S11b: у откреплённого узла NodePath
            // становится `/*`; у перемещённого ребёнка TAG_List путь МЕНЯЕТСЯ — сегментом списка
            // является индекс, `/…/Pos/1` после хода вверх становится `/…/Pos/0`, и это измерено
            // s12probe). Строка лога и диагноз обязаны называть узел так, как он назывался в
            // момент ЗАПРОСА операции.
            string path = NodePathOf (node);
            string dir = NbtMoveLogic.DirectionToken (offset);

            if (dir == null) {
                // смещения нет (`offset == 0`): поля `dir=` печатать нечем и формат `MoveRx` такую
                // строку отвергает (доказано s12probe, секция 5) — исполнитель обязан отказаться ДО
                // печати строки перемещения. В продукции ветка недосягаема: кнопки несут канон
                // `OffsetUp`/`OffsetDown`, диспетчер — `MoveOffsetOf` видов `moveup`/`movedown` (= ±1)
                NbtProbeLog.Failure ("move", NbtMoveLogic.ErrorText (NbtMoveLogic.MoveOp.InvalidArgument, path, null));
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "move refused: direction is required";
                return outcome;
            }

            NbtMoveLogic.MoveOp op;
            int oldIndex;
            int newIndex;
            bool ok = NbtMoveLogic.TryMove (node, offset, out op, out oldIndex, out newIndex);

            // РОВНО ОДНА строка перемещения на операцию (формат живёт только в `NbtProbeLog.cs`);
            // при успехе поля `error=` не печатается — печататель добавляет его только для непустого
            // текста, сюда при `ok` передаётся `null`.
            NbtProbeLog.Move (path, dir, oldIndex, newIndex, ok, ok ? null : NbtMoveLogic.ErrorToken (op));

            if (!ok) {
                // вторая строка — только человекочитаемый диагноз отказа (домен `move`); в самой
                // NBTE-MOVE лежит короткий токен, различающий «нельзя в принципе» и «упёрлось в
                // границу» — булева подмена причин запрещена уроком S11b
                NbtProbeLog.Failure ("move", NbtMoveLogic.ErrorText (op, path, dir));
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "move " + NbtMoveLogic.OpToken (op) + ": " + path;
                return outcome;
            }

            // КОРРЕКЦИЯ ПУТИ В НАБОРЕ ВЫБОРА (п.2 фазы S12a-2): после успеха путь узла изменился
            // (у детей TAG_List сегмент пути = индекс), а набор хранит КАНОНИЧЕСКИЕ СТРОКИ —
            // оставленная строка `Pos/1` начала бы описывать ДРУГОЙ узел (тот, что сдвинулся на
            // позицию 1). Меняем запись точечно: `NbtSelection.TryReplacePath` обновляет и
            // `Primary`, и `Version` (подсветка и групповые гейты пересчитаются).
            //
            // `NBTE-SELECT` при этом НЕ печатается: СОСТАВ набора не менялся — по правилу «одна
            // строка на изменение» коррекция канонической строки одного члена не является событием
            // выбора (событие — уже пересборка дерева: одна NBTE-TREE на NBTE-MOVE). Десктоп
            // аналогичной проблемы не имеет: его `SelectedNodes` держат ссылки `TreeNode`, а пути
            // перестраивает `RefreshChildNodes` (`NodeTreeController.cs:509`).
            //
            // Гонки нет: живой `_selection` меняется только под флагом `_busy` (долгий тап
            // отсекается проверкой `_busy`, скриптовый вход идёт в том же рабочем потоке) — тот же
            // инвариант, что у `DeleteSelectedCore`, читающего набор живо.
            string movedPath = NodePathOf (node);

            if (!string.IsNullOrEmpty (path) && path != movedPath)
                _selection.TryReplacePath (path, movedPath);

            outcome.Rebuild = true;
            outcome.Note = "moved " + dir + ": " + path + " (" + oldIndex + " -> " + newIndex + ")";

            return outcome;
        }

        // Формат строки очистки (печататель — `NbtProbeLog.Clear`): <путь> old=<N> new=<N>
        // result=ok|fail [error=<token>]
        //
        // ЕДИНОЕ ядро очистки `TAG_List` для кнопки `Clear list` и для `nbte-act clearlist:`.
        // Единственный исполнитель мутации — модель (`TagListDataNode.cs:107-116`:
        // `if (TagCount == 0) return; Nodes.Clear (); Tag.Clear (); IsDataModified = true;`);
        // слой `NbtClearLogic.TryClear` лишь проверяет и сообщает исход. Окна подтверждения НЕТ
        // (у операции нет десктопного аналога подтверждения; `AndroidFormHost` не трогается) —
        // осознанное отличие от S11b (удаление). Исключения из модели не ожидаются (гейты сняты
        // в слое), но каркас `RunModelAction` их всё равно ловит — одна служебная NBTE-FAIL.
        private ActionOutcome ClearListCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // ПУТЬ СНИМАЕТСЯ ДО ЛЮБОЙ МУТАЦИИ (урок S11b/S12a): путь очищенного узла не меняется,
            // но диагноз обязан называть узел так, как он назывался в момент ЗАПРОСА операции.
            string path = NodePathOf (node);

            NbtClearLogic.ClearOp op;
            int removed;
            int newCount;
            bool ok = NbtClearLogic.TryClear (node, out op, out removed, out newCount);

            // РОВНО ОДНА строка очистки на операцию (формат живёт только в `NbtProbeLog.cs`;
            // литерал формата в этом файле появляться не должен — это закреплено эталоном зонда).
            // `old=` — это `removed` слоя (пре-снимок; -1 когда снимать нечего — канон NotClearable закреплён эталоном s12bprobe), а НЕ `TagCountOf` (у компаунда TagCountOf вернул бы число тегов — измерено смоуком: 36).
            NbtProbeLog.Clear (path, removed, newCount, ok, ok ? null : NbtClearLogic.ErrorToken (op));

            if (!ok) {
                // вторая строка — только человекочитаемый диагноз отказа (домен `clear`). Модель при
                // отказе НЕ тронута — пересборка и лишняя `NBTE-TREE` не нужны (`Rebuild = false`).
                // Отдельного отказа «узел не выбран» нет: узел разыменован до входа (кнопка —
                // `_selected`; в скриптовом входе его отсутствие отсекается общим кодом диспетчера
                // диагнозом `node not found:`).
                NbtProbeLog.Failure ("clear", NbtClearLogic.ErrorText (op, path));
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "clear " + NbtClearLogic.OpToken (op) + ": " + path;
                return outcome;
            }

            outcome.Rebuild = true;

            // ОЧИСТКА ВЫБОРА: из набора удаляются ТОЛЬКО записи, ЯВЛЯЮЩИЕСЯ ПОТОМКАМИ очищенного
            // пути — их канонические строки после `Clear ()` перестают разыменовываться (дети
            // откреплены, `NodePath` становится `/*`). `NBTE-SELECT` НЕ печатается: это не событие
            // выбора, а поддержка каноничности набора — мусор в наборе дал бы отказ всей группе в
            // пакетном удалении S11b. Сам очищенный узел в наборе остаётся (путь не меняется,
            // узел жив). `TryReplacePath` не нужен: путь самого узла не меняется (в отличие от
            // move, где сегмент списка = индекс).
            List<string> paths = _selection.Paths ();

            foreach (string p in paths) {
                if (p != path && p.StartsWith (path + "/", StringComparison.Ordinal)) {
                    _selection.Remove (p);
                }
            }

            outcome.Note = "cleared " + path + " (" + removed + " -> " + newCount + ")";

            return outcome;
        }

        // ============================================================
        //  ФАЗА S13: контекстное меню узлов дерева (Android-адаптация десктопного
        //  `BuildNodeContextMenu`, `NodeTreeController.cs:804-851`)
        // ============================================================
        //
        // Решения координатора (спека S13 п.«Решения» 1-5): триггер — кнопка `Menu` третьего ряда
        // (`DoMenu`), объект — первичный выбранный узел; состав меню — ЧИСТЫЙ слой
        // `NbtTreeMenuLogic.BuildMenu` (десктопный канон, без `Open in Explorer`); оформление —
        // фреймворковый `AlertDialog` со `SetItems`, заголовок ЛИТЕРАЛОМ (урок §6: окна со
        // `SetItems` получают литеральный `SetTitle`); лог — ровно одна `NBTE-MENU` на показ, ДО
        // диалога и в рабочем потоке; при отказе — ровно одна `NBTE-FAIL menu error=<текст>` и
        // НИ ОДНОЙ MENU-строки. Скриптового вида `nbte-act menu:` НЕТ (меню — только интерактив;
        // см. комментарий у case-блока диспетчера ниже).
        //
        // ФАЗА S16: в меню добавлен пункт `Select children` (`NbtTreeMenuLogic.MenuItem.
        // SelectChildren`, токен `selectchildren`) — выбрать ВСЕХ прямых детей узла; исполнение —
        // `SelectChildrenCore` (на каждого ребёнка строка `NBTE-SELECT … action=add …` + одна
        // пересборка `NBTE-TREE`). Скриптовый вид `nbte-act` для операции НЕ вводился (whitelist
        // `NbtEditScript.AllKinds` = 30 не менялся).
        //
        // ФАЗА S17: в меню добавлен пункт `Select all` (`NbtTreeMenuLogic.MenuItem.SelectAll`,
        // токен `selectall`) — выбрать ВСЕХ ПОТОМКОВ узла (рекурсивно, DFS в порядке модели, БЕЗ
        // самого узла; десктопного канона нет — Android-дополнение); исполнение —
        // `SelectAllCore` (collector `NbtBatchLogic.CollectDescendantPaths` + на каждый путь тот
        // же core, что у скриптового `selectadd:` + одна пересборка `NBTE-TREE`). Скриптовый вид
        // `nbte-act` для операции НЕ вводился (whitelist `AllKinds` = 30 не менялся).

        // NBTE-MENU <nodePath> items=<tok,tok,…|->
        //
        // ЕДИНОЕ ядро показа контекстного меню для кнопки `Menu` (фаза S13). Состав считает
        // ЧИСТЫЙ слой `NbtTreeMenuLogic.BuildMenu` (он читает `HasUnexpandedChildren`/`Nodes`/
        // `IsExpanded`/`CanReoderNode` — это допустимо ТОЛЬКО в рабочем потоке: у file/region/
        // directory-узлов чтение может потребовать файловой систему). Строка печатается РОВНО
        // ОДИН раз на показ, ДО диалога; сам диалог здесь НЕ показывается — он принадлежит UI-
        // потоку и открывается UI-продолжением `RunModelAction` через `ActionOutcome.ShowMenu`.
        // Отказ (пустой состав) — ровно одна `NBTE-FAIL` домена `menu` и НИ ОДНОЙ MENU-строки:
        // формат `MenuRx` требует непустой список пунктов, пустое меню десктоп не показывает вовсе
        // (`NodeTreeController.cs:850` возвращает `null`).
        private ActionOutcome MenuCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string path = NodePathOf (node);
            string refusal;
            List<NbtTreeMenuLogic.MenuItem> items = NbtTreeMenuLogic.BuildMenu (node, out refusal);

            if (items.Count == 0) {
                // Отказ: человекочитаемый диагноз в домене `menu` (тексты отказов — канон слоя
                // `NbtTreeMenuLogic`: `no menu items` / `node required`)
                NbtProbeLog.Failure ("menu", refusal);
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "menu refused: " + refusal;
                return outcome;
            }

            // РОВНО ОДНА строка на показ меню (формат живёт только в `NbtProbeLog.cs`). Меню само
            // по себе модель НЕ меняет, поэтому `Rebuild = false` и лишней `NBTE-TREE` нет:
            // пересборку дают ТОЛЬКО действия пунктов меню (каждое — ровно одна `NBTE-TREE`).
            string itemsText = NbtTreeMenuLogic.MenuItemsText (items);
            NbtProbeLog.Menu (path, itemsText);

            outcome.Rebuild = false;
            outcome.Note = "menu: " + path + " [" + itemsText + "]";
            outcome.ShowMenu = items;

            return outcome;
        }

        // Диалог контекстного меню (фаза S13): фреймворковый `AlertDialog` со `SetItems`.
        // Заголовок — ЛИТЕРАЛ `Node menu: <nodePath>` (урок §6: окна со `SetItems` получают
        // литеральный `SetTitle`; с `SetMessage` список подавляется — см. комментарий у
        // `ShowRuleTagForm` и `strings.xml`). Пункты — человеческие тексты десктопа БЕЗ мнемоник
        // и с КАПИТАЛИЗАЦИЕЙ десктопа (`NbtTreeMenuLogic.ItemText`: `Collapse`, `Expand`,
        // `Expand Children`, `Expand Tree`, `Move Up`, `Move Down`); в `strings.xml` их НЕТ —
        // это тексты диалога, а не подписи кнопок, канон живёт в чистом слое. Серых состояний в
        // `AlertDialog` нет, поэтому `Move Up`/`Move Down` входят в меню всегда, когда узел
        // reorderable; граница ряда и прочие отказы остаются на `MoveNodeCore`
        // (`NBTE-MOVE … error=outrange`) — решение координатора S13 п.3.
        //
        // Тап по пункту закрывает диалог (колбэк `SetItems` срабатывает после закрытия) и запускает
        // действие в рабочем потоке, ПЕРЕИСпользуя существующие ядра и их логи: Collapse/Expand →
        // `ToggleTreeNodeCore` (NBTE-EXPAND/NBTE-COLLAPSE), Expand Children → `ExpandChildrenCore`,
        // Expand Tree → `ExpandTreeCore`, Move Up/Move Down → `MoveNodeCore`
        // (`NbtMoveLogic.OffsetUp`/`OffsetDown`), Select children (фаза S16) → `SelectChildrenCore`
        // (на каждого ребёнка строка `NBTE-SELECT … action=add …` + одна пересборка `NBTE-TREE`),
        // Select all (фаза S17) → `SelectAllCore` (на каждого ПОТОМКА строка
        // `NBTE-SELECT … action=add …` + одна пересборка `NBTE-TREE`).
        // Каждое действие даёт ровно одну строку своего формата и ровно одну пересборку
        // `NBTE-TREE` при успехе (у `Select children`/`Select all` строк выбора РОВНО ПО ЧИСЛУ
        // узлов — политика печатей канона `SelectCore`); выбор пункта НЕ печатает никаких
        // отдельных строк (строка показа `NBTE-MENU` напечатана ДО диалога в `MenuCore`).
        private void ShowNodeMenuDialog (DataNode node, List<NbtTreeMenuLogic.MenuItem> items)
        {
            if (node == null || items == null || items.Count == 0)
                return;

            string[] labels = new string[items.Count];

            for (int i = 0; i < items.Count; i++)
                labels[i] = NbtTreeMenuLogic.ItemText (items[i]);

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle ("Node menu: " + NodePathOf (node));
            builder.SetItems (labels, delegate (object sender, DialogClickEventArgs e) {
                int picked = e.Which;

                if (picked < 0 || picked >= items.Count)
                    return;

                NbtTreeMenuLogic.MenuItem item = items[picked];

                RunModelAction ("menu:" + NbtTreeMenuLogic.Token (item), node, delegate (DataNode target) {
                    switch (item) {
                        case NbtTreeMenuLogic.MenuItem.Collapse:
                        case NbtTreeMenuLogic.MenuItem.Expand:
                            // раскрыть/свернуть — то же ядро, что у короткого тапа (NBTE-EXPAND/
                            // NBTE-COLLAPSE + одна пересборка)
                            return ToggleTreeNodeCore (target);

                        case NbtTreeMenuLogic.MenuItem.ExpandChildren:
                            return ExpandChildrenCore (target);

                        case NbtTreeMenuLogic.MenuItem.ExpandTree:
                            return ExpandTreeCore (target);

                        case NbtTreeMenuLogic.MenuItem.MoveUp:
                            return MoveNodeCore (target, NbtMoveLogic.OffsetUp);

                        case NbtTreeMenuLogic.MenuItem.MoveDown:
                            return MoveNodeCore (target, NbtMoveLogic.OffsetDown);

                        case NbtTreeMenuLogic.MenuItem.SelectChildren:
                            // ФАЗА S16: выбрать ВСЕХ прямых детей узла — на каждого ребёнка тот же
                            // core, что у скриптового `selectadd:` (строка `NBTE-SELECT … action=add
                            // …`), затем одна пересборка `NBTE-TREE` (см. `SelectChildrenCore` ниже)
                            return SelectChildrenCore (target);

                        case NbtTreeMenuLogic.MenuItem.SelectAll:
                            // ФАЗА S17: выбрать ВСЕХ ПОТОМКОВ узла (рекурсивно, DFS в порядке
                            // модели, БЕЗ самого узла) — на каждый собранный путь тот же core, что
                            // у скриптового `selectadd:` (строка `NBTE-SELECT … action=add …`),
                            // затем одна пересборка `NBTE-TREE` (см. `SelectAllCore` ниже)
                            return SelectAllCore (target);

                        default:
                            // недостижимо: канон слоя покрывает все восемь пунктов
                            ActionOutcome unknown = new ActionOutcome ();
                            unknown.Rebuild = false;
                            unknown.Failed = true;
                            unknown.Note = "menu item is not supported: " + NbtTreeMenuLogic.Token (item);
                            return unknown;
                    }
                });
            });

            builder.Show ();
        }

        // ФАЗА S13: пункт `Expand Children` контекстного меню — раскрыть ВСЕХ прямых детей узла
        // (десктопный эталон — `_contextExpandChildren_Click`, `NodeTreeController.cs:865-871`:
        // `foreach (TreeNode node in SelectedNode.Nodes) node.Expand ()`). Рабочий поток: `Expand ()`
        // может лениво читать (у region/чанк-узлов — файл), поэтому на UI-потоке быть не должно
        // (то же правило, что у `ToggleTreeNodeCore`). На КАЖДОГО реально раскрытого ребёнка
        // (состояние перешло из свёрнутого в раскрытый) — ровно одна `NBTE-EXPAND <ребёнок>
        // children=<N>` (печататель тот же, что у тапа — `NbtProbeLog.Expanded`); уже раскрытые
        // и не раскрывшиеся дети строки не дают (исключение диагностируется одной `NBTE-FAIL`
        // и не останавливает остальных детей). При нуле раскрытых — `Rebuild = false` и заметка
        // с объяснением (NBTE-EXPAND нет, пересборка ничего бы не изменила).
        private ActionOutcome ExpandChildrenCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string path = NodePathOf (node);
            int expanded = 0;

            foreach (DataNode child in node.Nodes) {
                bool wasExpanded = child.IsExpanded;

                try {
                    child.Expand ();
                } catch (Exception e) {
                    // Ленивое чтение может упасть на битом поддереве — диагноз и продолжение
                    // с остальными детьми (та же дисциплина, что у `ToggleTreeNodeCore`).
                    NbtProbeLog.Failure (child.NodePath, e.GetType ().Name + ": " + e.Message);
                    continue;
                }

                if (!wasExpanded && child.IsExpanded) {
                    NbtProbeLog.Expanded (child, child.Nodes.Count);
                    expanded++;
                }
            }

            if (expanded == 0) {
                outcome.Rebuild = false;
                outcome.Note = "nothing to expand (children are already expanded or absent): " + path;
                return outcome;
            }

            outcome.Rebuild = true;
            outcome.Note = "expanded children: " + path + " (" + expanded + ")";

            return outcome;
        }

        // ФАЗА S13: пункт `Expand Tree` контекстного меню — рекурсивно раскрыть ВСЕХ потомков
        // узла (десктопный эталон — `_contextExpandTree_Click`, `NodeTreeController.cs:873-878`:
        // `SelectedNode.ExpandAll ()`). Рабочий поток (те же причины, что у `ExpandChildrenCore`).
        // На КАЖДОГО реально раскрытого потомка (свёрнутый и ИМЕЮЩИЙ детей; уже раскрытый или
        // бездетный — пропуск) — ровно одна `NBTE-EXPAND <узел> children=<N>`; обход
        // глубина-в-глубину НЕ останавливается на уже раскрытых узлах (их дети могут быть
        // свёрнуты). При нуле раскрытых — `Rebuild = false` и заметка с объяснением
        // (NBTE-EXPAND нет).
        private ActionOutcome ExpandTreeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string path = NodePathOf (node);
            int expanded = ExpandTreeCoreWalk (node);

            if (expanded == 0) {
                outcome.Rebuild = false;
                outcome.Note = "nothing to expand (the subtree is already fully expanded): " + path;
                return outcome;
            }

            outcome.Rebuild = true;
            outcome.Note = "expanded tree: " + path + " (" + expanded + ")";

            return outcome;
        }

        // Рекурсивный обход потомков (helper `ExpandTreeCore`): возвращает число реально
        // раскрытых узлов; строка `NBTE-EXPAND` печатается здесь — на каждый такой узел.
        private static int ExpandTreeCoreWalk (DataNode node)
        {
            int expanded = 0;

            foreach (DataNode child in node.Nodes) {
                bool wasExpanded = child.IsExpanded;

                // Свёрнутый узел С детьми раскрываем; бездетный (или уже раскрытый) — пропуск
                // (у бездетного `Expand ()` ничего не поменяло бы, а строка врали бы о действии).
                if (!wasExpanded && child.HasUnexpandedChildren) {
                    try {
                        child.Expand ();
                    } catch (Exception e) {
                        NbtProbeLog.Failure (child.NodePath, e.GetType ().Name + ": " + e.Message);
                    }
                }

                if (!wasExpanded && child.IsExpanded) {
                    NbtProbeLog.Expanded (child, child.Nodes.Count);
                    expanded++;
                }

                // Обход продолжается вглубь и у уже раскрытых узлов: их дети могут быть свёрнуты.
                expanded += ExpandTreeCoreWalk (child);
            }

            return expanded;
        }

        // ФАЗА S16: пункт `Select children` контекстного меню — выбрать ВСЕХ прямых детей узла
        // (Android-extra: десктопного аналога пункта нет). Рабочий поток: у свёрнутого узла дети
        // ещё не прочитаны (пункт включается предикатом `HasUnexpandedChildren || Nodes.Count > 0`
        // `NbtTreeMenuLogic.BuildMenu`, поэтому `Expand ()` обязателен — ленивое чтение, на
        // UI-потоке быть не должно; та же дисциплина, что у `ExpandChildrenCore`).
        //
        // На КАЖДОГО прямого ребёнка — ТЕМ ЖЕ core, что у скриптового `selectadd:` (`SelectCore`
        // с видом `selectadd` по `child.NodePath`): политика печатей канона `SelectCore` даёт на
        // каждого ребёнка РОВНО ОДНУ строку `NBTE-SELECT … action=add …` (`Applied` — путь
        // добавлен, `NoChange` — уже был в наборе и первичен; обе честные, обе печатаются), живой
        // набор `_selection` и первичный узел `_selected` продвигаются добавлениями. Затем
        // `Rebuild = true` — РОВНО ОДНА пересборка `NBTE-TREE` на всю операцию (подсветка всех
        // выбранных строк ставится в `RebuildTree` → `SyncSelectionChrome`).
        //
        // При нуле детей ветка НЕДОСТИЖИМА в продукции (пункт меню не включается —
        // `NbtTreeMenuLogic.BuildMenu`), но защита на месте (спека S16, часть B п.2): отказ без
        // строк состояний, модель не тронута. Скриптового вида `nbte-act` для этой операции НЕТ
        // (whitelist `NbtEditScript.AllKinds` = 30 не менялся — меню только интерактив).
        private ActionOutcome SelectChildrenCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (node == null) {
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "select children refused: node required";
                return outcome;
            }

            // Ленивое чтение (рабочий поток): у свёрнутого узла дети могли ещё не быть прочитаны.
            try {
                node.Expand ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "select children failed: " + NodePathOf (node);
                return outcome;
            }

            // Защита на месте: ноль детей — ветка недостижима (пункт не включается), но есть.
            if (node.Nodes.Count == 0) {
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "select children refused: the node has no children";
                return outcome;
            }

            // Тот же core, что у скриптового `selectadd:` — `SelectCore`. Снимок скоупа строится
            // из документа (`SelectCore` читает из него `DocRoot`/`DocPath` — первое поле строк
            // `NBTE-SELECT`; остальные поля скоупа этому core не нужны — дисциплина `CaptureScope`:
            // снимок делает вызывающий, рабочий поток живёт со своим снимком).
            ScriptScope scope = new ScriptScope ();
            scope.DocRoot = DocumentNode ();
            scope.DocPath = (_document != null && !string.IsNullOrEmpty (_document.FilePath))
                ? _document.FilePath
                : NodePathOf (scope.DocRoot);

            foreach (DataNode child in node.Nodes) {
                // На каждого прямого ребёнка — `SelectCore` по `child.NodePath`: РОВНО ОДНА
                // `NBTE-SELECT … action=add …` (политика `Applied`/`NoChange` канона); отказы
                // (теоретически невозможные сразу после перечисления) диагностирует сам core.
                SelectCore (scope, "selectadd", child.NodePath);
            }

            // РОВНО ОДНА пересборка на всю операцию (не по строке на ребёнка).
            outcome.Rebuild = true;
            outcome.Note = "selected children: " + NodePathOf (node) + " (" + node.Nodes.Count + ")";

            return outcome;
        }

        // ФАЗА S17: пункт `Select all` контекстного меню — выбрать ВСЕХ ПОТОМКОВ узла (ВСЕХ
        // детей рекурсивно, DFS в порядке модели, БЕЗ самого узла; Android-extra: десктопного
        // канона «select all» для дерева нет — единственный SelectAll на десктопе — вендорский
        // `Be.Windows.Forms.HexBox`, на Android уже реализован кнопкой `selall`). Парная
        // семантика с `Select children` (S16): прямые потомки против всех потомков.
        // Рабочий поток: у свёрнутого узла потомки ещё не прочитаны (пункт включается тем же
        // гейтом детей, что у `SelectChildren` — `NbtTreeMenuLogic.BuildMenu`), поэтому
        // `Expand ()` узла и collector `NbtBatchLogic.CollectDescendantPaths` (ленивое чтение
        // на каждом ребёнке) — в рабочем потоке; та же дисциплина, что у `SelectChildrenCore`.
        //
        // На КАЖДЫЙ собранный путь — ТЕМ ЖЕ core, что у скриптового `selectadd:` (`SelectCore`
        // с видом `selectadd` по пути): политика печатей канона `SelectCore` даёт РОВНО ОДНУ
        // строку `NBTE-SELECT … action=add …` на узел (`Applied` — путь добавлен, `NoChange` —
        // уже был в наборе и первичен; обе честные, обе печатаются), живой набор `_selection` и
        // первичный узел `_selected` продвигаются добавлениями. Затем `Rebuild = true` —
        // РОВНО ОДНА пересборка `NBTE-TREE` на всю операцию (подсветка всех выбранных строк
        // ставится в `RebuildTree` → `SyncSelectionChrome`).
        //
        // При нуле потомков ветка НЕДОСТИЖИМА в продукции (пункт меню не включается —
        // `NbtTreeMenuLogic.BuildMenu`), но защита на месте (спека S17, часть A п.3): отказ
        // БЕЗ строк состояний, модель не тронута. Скриптового вида `nbte-act` для этой
        // операции НЕТ (whitelist `NbtEditScript.AllKinds` = 30 не менялся — меню только
        // интерактив, как у `selectchildren`).
        private ActionOutcome SelectAllCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (node == null) {
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "select all refused: node required";
                return outcome;
            }

            // Ленивое чтение (рабочий поток): у свёрнутого узла потомки могли ещё не быть
            // прочитаны; collector раскрывает каждого ребёнка сам, исключение ленивого чтения
            // на битом поддереве диагностируется одной `NBTE-FAIL` и прерывает операцию.
            List<string> paths = new List<string> ();

            try {
                node.Expand ();
                NbtBatchLogic.CollectDescendantPaths (node, paths);
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "select all failed: " + NodePathOf (node);
                return outcome;
            }

            // Защита на месте: ноль потомков — ветка недостижима (пункт не включается), но есть.
            if (paths.Count == 0) {
                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "select all refused: the node has no descendants";
                return outcome;
            }

            // Тот же core, что у скриптового `selectadd:` — `SelectCore`. Снимок скоупа строится
            // из документа (дисциплина `SelectChildrenCore`: снимок делает вызывающий, рабочий
            // поток живёт со своим снимком).
            ScriptScope scope = new ScriptScope ();
            scope.DocRoot = DocumentNode ();
            scope.DocPath = (_document != null && !string.IsNullOrEmpty (_document.FilePath))
                ? _document.FilePath
                : NodePathOf (scope.DocRoot);

            for (int i = 0; i < paths.Count; i++) {
                // На каждый путь — `SelectCore`: РОВНО ОДНА `NBTE-SELECT … action=add …` (политика
                // `Applied`/`NoChange` канона); отказы (теоретически невозможные сразу после
                // перечисления) диагностирует сам core.
                SelectCore (scope, "selectadd", paths[i]);
            }

            // РОВНО ОДНА пересборка на всю операцию (не по строке на узел).
            outcome.Rebuild = true;
            outcome.Note = "select all: " + NodePathOf (node) + " (" + paths.Count + " nodes)";

            return outcome;
        }

        // ---- фаза S11b: пакетное удаление набора выбора (рабочий поток) ----
        //
        // Порядок шагов фиксирован контрактом логов:
        //   1) подтверждение (`ConfirmDelete`) и РОВНО одна строка `NBTE-DELCONFIRM` — ДО строк
        //      удаления и при `count == 1`, и для пакета;
        //   2) при отказе — прежние строки удаления с новым значением `result=cancel` по каждому
        //      ЗАПРОШЕННОМУ тегу (узлы не тронуты) и одна сводная `NBTE-BATCHDEL result=cancel`
        //      для пакета;
        //   3) при согласии — план `NbtBatchLogic.BuildDeletePlan`: разыменование путей от корня
        //      документа с обязательным `Expand()`, групповой гейт (пересечение `GroupCapabilities`,
        //      отказ при смешивании `ElideChildren`, `SufficientCapabilities` при числе > 1) и
        //      схлопывание детей. Причины отказа — в `NBTE-FAIL`;
        //   4) цикл удаления ТЕМ ЖЕ `DeleteNodeCore`, что и для одиночного `delete:` (формат
        //      `NBTE-DELETE` не изменён), и одна сводная строка `NBTE-BATCHDEL` — только когда
        //      выбор больше одного тега.
        //
        // Подтверждение и мутации модели идут в одном рабочем потоке (`RunModelAction`), окно
        // публикуется через `RunOnUiThread`, UI-поток не блокируется (§6 фазы S8).
        private ActionOutcome DeleteSelectionCore (ScriptScope scope, IList<string> paths)
        {
            ActionOutcome outcome = new ActionOutcome ();

            DataNode doc = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
            string docPath = (scope != null && !string.IsNullOrEmpty (scope.DocPath))
                ? scope.DocPath
                : DocumentProbePath (doc);

            int requested = (paths != null) ? paths.Count : 0;

            if (requested == 0) {
                // спрашивать не о чём: пустого набора подтверждение не имеет (иначе окно с пустым
                // вопросом), диагноз — одна NBTE-FAIL
                NbtProbeLog.Failure ((docPath ?? "-"), "delete refused: no nodes selected");
                outcome.Failed = true;
                outcome.Note = "delete refused: selection is empty";
                return outcome;
            }

            if (_formHost == null) {
                NbtProbeLog.Failure ((docPath ?? "-"), "delete: form host is not ready");
                outcome.Failed = true;
                outcome.Note = "delete refused: form host is not ready";
                return outcome;
            }

            // 1. подтверждение — ДО всякого обращения к модели. Десктоп вопроса не задаёт вовсе
            //    (`DeleteSelection ()` → гейт групп и сразу цикл), так что это Android-дополнение.
            bool accepted = _formHost.ConfirmDelete (requested);

            NbtProbeLog.DeleteConfirm (docPath, requested, accepted);

            if (!accepted) {
                // 2. отказ: ни один узел не тронут, но каждый запрошенный тег зафиксирован прежней
                //    строкой удаления с `result=cancel` — иначе лог молчал бы о попытке удаления
                foreach (string path in paths)
                    NbtProbeLog.Delete (path, NbtProbeLog.DelResultCancel);

                if (requested > 1)
                    NbtProbeLog.BatchDelete (docPath, false, requested, 0, 0, 0, "cancel");

                outcome.Rebuild = false;
                outcome.Failed = false;
                outcome.Note = "delete cancelled: " + requested + " tag(s)";
                return outcome;
            }

            // 3. план удаления: тот же групповой гейт, что у десктопного
            //    `DeleteNode (IList<TreeNode>)` (`NodeTreeController.cs:299-324`)
            NbtBatchLogic.DeletePlan plan = NbtBatchLogic.BuildDeletePlan (doc, paths);

            for (int i = 0; i < plan.Blocked.Count; i++)
                NbtProbeLog.Failure (docPath, plan.Blocked[i]);

            if (!plan.IsExecutable) {
                if (requested > 1)
                    NbtProbeLog.BatchDelete (docPath, true, requested, 0, 0, plan.Elided, "fail");

                outcome.Rebuild = false;
                outcome.Failed = true;
                outcome.Note = "delete refused: " + ((plan.Blocked.Count > 0) ? plan.Blocked[0] : ("group not deletable (" + plan.Refusal + ")"));
                return outcome;
            }

            // 4. цикл удаления. Десктоп при этом обновляет текст родителя (`UpdateNodeText`),
            //    здесь роль той же операции выполняет пересборка плоского списка (`Rebuild`)
            for (int i = 0; i < plan.Targets.Count; i++) {
                ActionOutcome one = DeleteNodeCore (plan.Targets[i]);

                if (one.Failed)
                    plan.Failed++;
                else
                    plan.Deleted++;
            }

            if (requested > 1) {
                string result = NbtBatchLogic.ResultToken (true, plan.GatePassed, requested,
                                                          plan.Deleted, plan.Failed, plan.Elided);

                NbtProbeLog.BatchDelete (docPath, true, requested, plan.Deleted, plan.Failed, plan.Elided, result);
            }

            outcome.Rebuild = true;
            outcome.DropSelection = true;
            outcome.Failed = plan.Failed > 0;
            outcome.Note = "deleted: " + plan.Deleted + " of " + requested
                           + ((plan.Elided > 0) ? (" (" + plan.Elided + " elided)") : "")
                           + ((plan.Failed > 0) ? (", failed: " + plan.Failed) : "");

            return outcome;
        }

        // NBTE-CLIP action=copy node=<nodePath> name=<clipName|-> type=<TagType|-> result=ok|fail|empty
        private ActionOutcome CopyNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            bool ok;
            try {
                ok = node.CanCopyNode && node.CopyNode ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "copy: " + e.GetType ().Name + ": " + e.Message);
                ok = false;
            }

            NbtProbeLog.Clipboard ("copy", node.NodePath, NodeNameOf (node), TagTypeNameOf (node), ok ? "ok" : "fail");

            outcome.Rebuild = false;   // копирование дерево не меняет — NBTE-TREE не печатаем
            outcome.Failed = !ok;
            outcome.Note = ok ? ("copied: " + node.NodePath) : ("copy refused: " + node.NodePath);

            return outcome;
        }

        // NBTE-CLIP action=cut …
        private ActionOutcome CutNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            // ФАЗА S11b (дефект-фикс по смоку): СНИМОК ПУТИ И ИМЕНИ ДО МУТАЦИИ. Легаси
            // `TagDataNode.CutNode ()` (TagDataNode.cs:283-291) НЕ ТОЛЬКО кладёт тег в буфер, но и
            // ОТКРЕПЛЯЕТ узел от родителя (`TagParent.DeleteTag (Tag)` + `Parent.Nodes.Remove (this)`).
            // Поэтому после вызова `NodePath` превращается в `/*`, а имя узла (оно берётся из
            // контейнера) становится пустым → в логе было `NBTE-CLIP action=cut node=/* name=-`.
            // Формат `NBTE-CLIP action=… node=… name=… type=… result=…` не меняется; модель не
            // тронута. `type` открепление не ломает (тег живёт в буфере), но снимается там же, где
            // и путь, чтобы вся строка описывала ОДИН и тот же момент времени.
            string path = NodePathOf (node);
            string name = NodeNameOf (node);
            string type = TagTypeNameOf (node);

            bool ok;
            try {
                ok = node.CanCutNode && node.CutNode ();
            } catch (Exception e) {
                NbtProbeLog.Failure (path, "cut: " + e.GetType ().Name + ": " + e.Message);
                ok = false;
            }

            NbtProbeLog.Clipboard ("cut", path, name, type, ok ? "ok" : "fail");

            if (ok)
                outcome.DropSelection = true;

            outcome.Failed = !ok;
            outcome.Note = ok ? ("cut: " + path) : ("cut refused: " + path);

            return outcome;
        }

        // NBTE-CLIP action=paste …  (`result=empty` — если в буфере ничего нет)
        private ActionOutcome PasteNodeCore (DataNode node)
        {
            ActionOutcome outcome = new ActionOutcome ();

            bool hasData = false;
            try {
                hasData = NbtClipboardController.ContainsData;
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "clipboard: " + e.GetType ().Name + ": " + e.Message);
            }

            if (!hasData) {
                NbtProbeLog.Clipboard ("paste", node.NodePath, "-", "-", "empty");
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "paste: буфер обмена пуст";
                return outcome;
            }

            NbtClipboardData clip = ReadClipboardSafely ();
            string clipName = (clip != null) ? clip.Name : null;
            string clipType = (clip != null) ? NbtEditLogic.TagTypeName (clip.Node) : "-";

            bool ok;
            try {
                ok = node.CanPasteIntoNode && node.PasteNode ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, "paste: " + e.GetType ().Name + ": " + e.Message);
                ok = false;
            }

            NbtProbeLog.Clipboard ("paste", node.NodePath, clipName, clipType, ok ? "ok" : "fail");

            outcome.Failed = !ok;
            outcome.Note = ok ? ("pasted " + clipType + " into " + node.NodePath) : ("paste refused: " + node.NodePath);

            return outcome;
        }

        // NBTE-SAVE <docPath> result=… [error=…] modified=<после Save()> wasmodified=<до Save()>
        // `pathHint` — путь открытия (нужен скриптовому прогону, где `_document` ещё не заполнен).
        private ActionOutcome SaveDocumentCore (DataNode doc, string pathHint)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (doc == null) {
                NbtProbeLog.Saved ("-", "fail", "no open document", false, false);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "SAVE FAILED: нет открытого документа";
                return outcome;
            }

            string docPath = !string.IsNullOrEmpty (pathHint) ? pathHint
                             : (_document != null && !string.IsNullOrEmpty (_document.FilePath)) ? _document.FilePath
                             : doc.NodePath;

            bool wasModified = doc.IsModified;

            try {
                doc.Save ();

                // `modified=` — состояние ПОСЛЕ Save(): `DataNode.Save()` сбрасывает IsDataModified и
                // пересчитывает дочерний флаг (DataNode.cs:163-171), поэтому при успехе там всегда
                // false; о том, было ли что сохранять, сообщает поле `wasmodified=` (снято ДО вызова).
                NbtProbeLog.Saved (docPath, "ok", null, doc.IsModified, wasModified);

                outcome.Note = "saved: " + docPath + (wasModified ? "" : " (ничего не было изменено)");
            } catch (Exception e) {
                NbtProbeLog.Saved (docPath, "fail", e.GetType ().Name + ": " + e.Message, doc.IsModified, wasModified);
                outcome.Failed = true;
                outcome.Note = "SAVE FAILED " + docPath + ": " + e.GetType ().Name + ": " + e.Message;
            }

            return outcome;
        }

        // ============================================================
        //  ФАЗА S9b: поиск, правила, замена и множество замен
        // ============================================================
        //
        // Ядра этого блока — ОДНИ И ТЕ ЖЕ методы для скриптового входа `nbte-act` (уже внутри
        // `Task.Run` открытия документа) и для интерактивного UI фазы S9b-2 (там их обернёт
        // `RunModelAction`). Поэтому:
        //   * работают ТОЛЬКО с моделью и чистым слоем `NbtSearchLogic`, никаких Android-виджетов;
        //   * печать — строго через `NbtProbeLog` (слой `NbtSearchLogic` не печатает намеренно);
        //   * на UI возвращаются только подготовленные строки (`_searchSummary`) и ссылка на узел
        //     (`ActionOutcome.SelectNode` → `ApplyPendingSelection`);
        //   * вызывающий код обязан работать в рабочем потоке (правило фазы S8: модель и состояния
        //     поиска с UI-потока не читаются и не меняются).
        //
        // ---- контекст операции ----
        //
        // `ScriptScope` — снимок, который делает ВЫЗЫВАЮЩИЙ (UI-поток до входа в `Task.Run` либо
        // скриптовый прогон): узел документа, путь открытия, тег-корень и выбранный узел. Поля —
        // только ссылки: чтение `DataNode` в этот момент не выполняется.
        private sealed class ScriptScope
        {
            public DataNode DocRoot;      // узел документа (`result.Node`/`_treeRoot`) — от него ищутся пути
            public string DocPath;        // путь открытия из `nbte-open` (тот же, что в NBTE-OPEN)
            public DataNode TagsRoot;     // тег-корень (`result.TagsRoot`/`_document.TagsRoot`)
            public DataNode Selection;    // выбранный в дереве узел или null

            // фаза S11b: СНИМОК набора множественного выбора (пути) на момент вызова. Он нужен
            // рабочему потоку, чтобы посчитать групповой гейт кнопки `Delete` без обращения к полю
            // `_selection` (его меняет другой поток). Для скриптового входа снимок не используется:
            // операции `select*` и `deleteselected` идут в том же рабочем потоке и читают живой
            // набор, иначе `deleteselected` удалял бы набор, каким он был ДО `selectadd:` этого же
            // прогона.
            public List<string> SelectedPaths;
        }

        // Снимок для интерактивных вызовов (S9b-2): поля `_document`/`_treeRoot`/`_selected`
        // (+ набор выбора фазы S11b).
        private ScriptScope CaptureScope ()
        {
            ScriptScope scope = new ScriptScope ();
            scope.DocRoot = DocumentNode ();
            scope.TagsRoot = (_document != null) ? _document.TagsRoot : null;
            scope.DocPath = (_document != null) ? _document.FilePath : NodePathOf (scope.DocRoot);
            scope.Selection = _selected;
            scope.SelectedPaths = _selection.Paths ();

            return scope;
        }

        // Корень обхода: выбранный узел, если он умеет `CanSearchNode`, иначе — тег-корень
        // документа, иначе — узел документа. Это и есть `<docPath>` строк NBTE-RULES/NBTE-SEARCH/
        // NBTE-REPLACEALL (первое поле) — путь КОРНЯ ПОИСКА, а не путь файла (форматный контракт
        // зафиксирован в комментариях `NbtProbeLog.cs`).
        private static DataNode SearchScopeRoot (ScriptScope scope)
        {
            if (scope == null)
                return null;

            if (scope.Selection != null && NbtSearchLogic.IsSearchable (scope.Selection))
                return scope.Selection;

            if (scope.TagsRoot != null && NbtSearchLogic.IsSearchable (scope.TagsRoot))
                return scope.TagsRoot;

            if (scope.DocRoot != null && NbtSearchLogic.IsSearchable (scope.DocRoot))
                return scope.DocRoot;

            if (scope.TagsRoot != null)
                return scope.TagsRoot;

            return scope.DocRoot;
        }

        private static string ScopeProbePath (ScriptScope scope)
        {
            return NbtSearchLogic.SafeNodePath (SearchScopeRoot (scope));
        }

        // Токен `<docPath>` для NBTE-REPLSET: путь узла ДОКУМЕНТА (множество замен привязано к
        // документу, а не к поддереву, и не является ребёнком документа).
        private string ReplSetProbePath (ScriptScope scope)
        {
            DataNode doc = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
            return NbtSearchLogic.SafeNodePath (doc);
        }

        // Сброс состояния ОБХОДА (не правил и не замен!). Трогает только ссылки и строки — модель не
        // читается, поэтому метод безопасен и с UI-потока (`OpenDocument`/`ClearDocument`), и из
        // рабочего потока (`ruleset:`, `searchall`, `replaceall`).
        private void ResetSearchRuntime ()
        {
            _searchState = null;
            _searchResult = null;
            _searchCursor = 0;
            _searchSummary = null;
            _pendingSelection = null;

            // фаза S9b-2: флаг «обход исчерпан» живёт ровно столько, сколько состояние обхода.
            _searchEnded = false;
        }

        // Ленивый корень замен (десктопный узел «Replacement Tags», `FindReplace.cs:47`).
        private DataNode ReplacementRootCore ()
        {
            if (_replacementRoot == null)
                _replacementRoot = NbtSearchLogic.CreateReplacementRoot ();

            return _replacementRoot;
        }

        private static string NormalizeMode (string token)
        {
            if (string.IsNullOrEmpty (token))
                return null;

            string mode = token.Trim ().ToLowerInvariant ();

            if (mode == NbtSearchLogic.ModeName || mode == NbtSearchLogic.ModeValue || mode == NbtSearchLogic.ModeRule)
                return mode;

            return null;
        }

        private static string TokenOr (string value)
        {
            return string.IsNullOrEmpty (value) ? "-" : value;
        }

        // ---- NBTE-RULES ----
        //
        // Успех: набор правил меняется, активный обход аннулируется (правила другие), печатается
        // КАНОНИЧЕСКИЙ текст (`FormatRules`) и счётчики слоя. Отказ: печатается ВХОДНАЯ строка и
        // счётчики `-1`, а СТАРЫЙ набор правил остаётся действующим — иначе одна опечатка в выражении
        // осталась бы «успешным» с пустым поиском (тот же класс вранья, что `display=` в S8).
        private ActionOutcome RulesetCore (ScriptScope scope, string expr)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string exprText = (expr == null) ? "" : expr;

            RootRule parsed;
            string error;
            if (!NbtSearchLogic.TryParseRules (exprText, out parsed, out error)) {
                NbtProbeLog.Rules (ScopeProbePath (scope), exprText, -1, -1, -1, "error", error);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "ruleset: набор НЕ изменён — " + (error ?? NbtSearchLogic.ErrorEmptyExpression);
                return outcome;
            }

            _searchRules = parsed;
            ResetSearchRuntime ();

            // КАНОН считается ОДИН раз: его печатает `NBTE-RULES`, им же заполняется сегмент `rules:`
            // статусной строки (`_rulesSummaryCache` — только из рабочего потока, ТЗ фазы S9b-2b), и
            // он же предзаполняет поле `expr` редактора правил.
            string canon = NbtSearchLogic.FormatRules (parsed);

            NbtProbeLog.Rules (ScopeProbePath (scope), canon,
                               NbtSearchLogic.CountLeaves (parsed), NbtSearchLogic.CountGroups (parsed),
                               NbtSearchLogic.MaxDepth (parsed), "ok", null);

            _rulesSummaryCache = RulesSummaryFor (_searchRules);

            outcome.Rebuild = false;
            outcome.Note = "ruleset: leaf " + NbtSearchLogic.CountLeaves (parsed)
                           + ", групп " + NbtSearchLogic.CountGroups (parsed);
            return outcome;
        }

        // ---- NBTE-SEARCH: запуск обхода (`search:` / `searchall:`) ----
        //
        // `<docPath>` = путь КОРНЯ ПОИСКА (`DataNode.NodePath` через `SafeNodePath`).
        // `search:` делает ОДИН шаг (`SearchStep`), `searchall:` доводит обход до конца (`SearchAll`)
        // и печатает ровно одну строку с `result=end`. Состояние живёт в `_searchState` между
        // `search:` и `findnext`; после `searchall:` оно аннулируется (обход пройден).
        private ActionOutcome SearchCore (ScriptScope scope, string modeToken, string query, bool runAll)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string what = runAll ? "searchall" : "search";

            string mode = NormalizeMode (modeToken);

            // `searchall` БЕЗ режима = «довести ТЕКУЩИЙ обход до конца» (полям `searchall[…]` в ТЗ
            // режим факультативен). Продолжать нечего — отказ как для неизвестного режима.
            if (mode == null && runAll && _searchState != null)
                return RunSearchStepsCore (outcome, scope, _searchState, true);

            if (mode == null) {
                // Режим вне алфавита `SearchRx`, поэтому строка NBTE-SEARCH была бы неразбираемой —
                // отказ печатается в семействе NBTE-FAIL (тот же приём, что `unknown tag type` в S8).
                NbtProbeLog.Failure ("nbte-act " + what, ErrorBadMode + TokenOr (modeToken));
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = what + ": неизвестный режим — " + TokenOr (modeToken);
                return outcome;
            }

            if (mode == NbtSearchLogic.ModeRule && _searchRules == null) {
                NbtProbeLog.Search (ScopeProbePath (scope), mode, "-", 0, "-", "error", ErrorNoRules);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "search: правил нет — сначала ruleset:";
                return outcome;
            }

            DataNode root = SearchScopeRoot (scope);

            // десктопный простой поиск (`MainForm.cs:361-368`): один токен при втором == null;
            // пустая строка, наоборот, матчит всё — это поведение модели, оно сохранено.
            ISearchState state = (mode == NbtSearchLogic.ModeRule)
                ? (ISearchState) NbtSearchLogic.BeginRuleSearch (root, _searchRules, true)
                : (mode == NbtSearchLogic.ModeValue)
                    ? NbtSearchLogic.BeginNameValueSearch (root, null, query ?? "", true)
                    : NbtSearchLogic.BeginNameValueSearch (root, query ?? "", null, true);

            // Гейт проверяется ДО обхода (десктоп: `if (!dataNode.CanSearchNode) return;`).
            string gate = NbtSearchLogic.SearchGate (state);
            if (gate != null) {
                NbtProbeLog.Search (ScopeProbePath (scope), NbtSearchLogic.SearchModeOf (state),
                                    NbtSearchLogic.SearchQueryOf (state), 0, "-", "error", gate);
                _searchState = state;      // состояние осталось «активным», но обход не начинался
                _searchResult = null;
                _searchCursor = 0;
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "search: " + gate + " — " + NodePathOf (root);
                return outcome;
            }

            _searchState = state;
            _searchResult = null;
            _searchCursor = 0;
            _searchModeToken = mode;

            return RunSearchStepsCore (outcome, scope, state, runAll);
        }

        // ---- NBTE-SEARCH: продолжение обхода (`findnext`) ----
        private ActionOutcome FindNextCore (ScriptScope scope)
        {
            ActionOutcome outcome = new ActionOutcome ();

            if (_searchState == null) {
                // `mode=` обязан быть из алфавита `SearchRx`, поэтому печатается режим последней
                // попытки/настроенного набора правил — диагноз всё равно даёт поле `error=`.
                string mode = !string.IsNullOrEmpty (_searchModeToken)
                    ? _searchModeToken
                    : (_searchRules != null ? NbtSearchLogic.ModeRule : NbtSearchLogic.ModeName);

                NbtProbeLog.Search (ScopeProbePath (scope), mode, "-", 0, "-", "error", ErrorNoSearch);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "findnext: активного поиска нет — сначала search:";
                return outcome;
            }

            return RunSearchStepsCore (outcome, scope, _searchState, false);
        }

        // Общий шаг/серия обхода + печать ОДНОЙ NBTE-SEARCH. Токен `result=` берётся у слоя
        // (`SearchResultToken`): `ok` — обход продолжается (на этом шаге найдено новое совпадение),
        // `end` — обход завершён, `error` — обход не начинался; `cancel` в скриптовом режиме не
        // появляется (отмены нет).
        //
        // `scope` обязателен: в скриптовом прогоне поля `_document`/`_treeRoot` ЕЩЁ НЕ выставлены
        // (их напишет UI-продолжение после всех операций), поэтому дерево для разбора пути курсора
        // берётся из снимка `scope.DocRoot`, а не из `DocumentNode ()`.
        private ActionOutcome RunSearchStepsCore (ActionOutcome outcome, ScriptScope scope, ISearchState state, bool runAll)
        {
            NbtSearchResult result = new NbtSearchResult ();

            bool ok = runAll
                ? NbtSearchLogic.SearchAll (state, result)
                : NbtSearchLogic.SearchStep (state, out result);

            _searchResult = result;

            int matches = result.Matches;
            string cursor = string.IsNullOrEmpty (result.LastPath) ? "-" : result.LastPath;

            // `cursor` обязан соответствовать НАСТОЯЩЕМУ совпадению: путь берётся из
            // `state.Discovered` (он снят в момент колбэка, пока узел не свёрнут воркером — ловушка
            // с `/*` из report.md §6), при расхождении — уточняем по состоянию.
            INbtSearchState counters = state as INbtSearchState;
            if (counters != null && counters.Discovered.Count > 0) {
                if (matches == 0)
                    matches = counters.Discovered.Count;

                string last = counters.Discovered[counters.Discovered.Count - 1];
                if (cursor == "-" && !string.IsNullOrEmpty (last))
                    cursor = last;
            }

            string token = NbtSearchLogic.SearchResultToken (result);
            NbtProbeLog.Search (NbtSearchLogic.SafeNodePath (state.RootNode), NbtSearchLogic.SearchModeOf (state),
                                NbtSearchLogic.SearchQueryOf (state), matches, cursor, token, result.Error);

            bool fresh = matches > _searchCursor;
            _searchCursor = matches;

            // строка статуса: обязательная форма `search <mode> '<query>': <N> matches, cursor <path>`
            // — её строит ЧИСТЫЙ `NbtEditScript.SearchStatusText` (тот же текст проверяет s9probe
            // дословно, поэтому формат UI и проверка на устройстве не могут разъехаться)
            _searchSummary = NbtEditScript.SearchStatusText (NbtSearchLogic.SearchModeOf (state),
                                                            NbtSearchLogic.SearchQueryOf (state), matches, cursor);

            // Обход меняет раскрытость узлов (SearchWorker раскрывает по пути и сворачивает обратно),
            // поэтому плоский список перечитываем всегда.
            outcome.Rebuild = true;
            outcome.Failed = !ok || !string.IsNullOrEmpty (result.Error);

            if (outcome.Failed)
                outcome.Note = "search: " + (result.Error ?? "обход не начался");
            else
                outcome.Note = "поиск " + NbtSearchLogic.SearchModeOf (state) + ": совпадений " + matches
                               + ", курсор " + cursor;

            // `searchall` доводит обход до конца → продолжения нет; состояние аннулируется
            // (после этого `findnext` корректно даст `error=no_active_search`).
            if (runAll) {
                _searchState = null;
                _searchResult = null;
                _searchCursor = 0;
            } else if (fresh && cursor != "-") {
                // курсор надо ПОКАЗАТЬ в дереве: цепочку родителей раскрываем здесь, в рабочем потоке
                // (это мутация модели), а подсветку и прокрутку — на UI (`ApplyPendingSelection`).
                string findError;
                DataNode docForPath = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();
                DataNode found = NbtEditScript.FindByPath (docForPath, cursor, out findError);

                if (found != null) {
                    RevealNodeCore (found);
                    outcome.SelectNode = found;
                }
            }

            return outcome;
        }

        // Раскрытие цепочки родителей узла, чтобы он попал в плоский список (`NbtTreeAdapter.Flatten`
        // показывает ребёнка только при `IsExpanded` родителя). После шага с `TerminateOnDiscover`
        // обход обычно уже оставил родителей раскрытыми, но после серии `Collapse()` воркера
        // (полный обход, изменённые узлы) цепочку приходится восстанавливать.
        private static void RevealNodeCore (DataNode node)
        {
            DataNode parent = (node != null) ? node.Parent : null;

            while (parent != null) {
                if (!parent.IsExpanded) {
                    try {
                        parent.Expand ();
                    } catch (Exception e) {
                        NbtProbeLog.Failure (NbtSearchLogic.SafeNodePath (parent),
                                             "reveal: " + e.GetType ().Name + ": " + e.Message);
                        break;
                    }
                }

                parent = parent.Parent;
            }
        }

        // UI-поток: подсветка курсора поиска + прокрутка списка. Вызывается из продолжения
        // `RunModelAction` и из продолжения `OpenDocument` (уже ПОСЛЕ `RebuildTree`, поэтому
        // позиция берётся по актуальному плоскому списку).
        private void ApplyPendingSelection ()
        {
            DataNode node = _pendingSelection;
            _pendingSelection = null;

            if (node == null || _treeAdapter == null || !_treeMode)
                return;

            _treeAdapter.SetSelected (node);

            int position = TreeRowPositionOf (node);
            if (position >= 0 && _list != null)
                _list.SetSelection (position);
        }

        private int TreeRowPositionOf (DataNode node)
        {
            if (_treeAdapter == null || node == null)
                return -1;

            for (int i = 0; i < _treeAdapter.Count; i++) {
                NbtTreeRow row = _treeAdapter.RowAt (i);
                if (row != null && ReferenceEquals (row.Node, node))
                    return i;
            }

            return -1;
        }

        // ---- NBTE-REPLACE: замена в ОДНОМ компаунде (`replace:<nodePath>`) ----
        //
        // Отказ ЛЮБОГО вида (правил нет / узел не найден / цель не compound) печатается СТРОГО одной
        // строкой NBTE-REPLACE с `result=error`: у новых видов диагноз домена полезнее общей NBTE-FAIL,
        // и правило «одно действие = одна строка» не ломается.
        private ActionOutcome ReplaceCore (ScriptScope scope, string nodePath)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string target = TokenOr (nodePath);

            if (_searchRules == null) {
                NbtProbeLog.Replaced (target, 0, 0, 0, 0, "error", ErrorNoRules);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replace: правил нет — сначала ruleset:";
                return outcome;
            }

            string findError;
            DataNode node = NbtEditScript.FindByPath ((scope != null) ? scope.DocRoot : DocumentNode (), nodePath, out findError);

            if (node == null) {
                NbtProbeLog.Replaced (target, 0, 0, 0, 0, "error", ErrorNodeNotFound + target);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replace: узел не найден — " + target;
                return outcome;
            }

            NbtReplaceOutcome one = NbtSearchLogic.ReplaceOne (_searchRules, node as TagDataNode,
                                                               ReplacementRootCore (), _deleteMatching);

            string path = (one.TargetPath == "-" || string.IsNullOrEmpty (one.TargetPath))
                ? NbtSearchLogic.SafeNodePath (node)
                : one.TargetPath;

            bool ok = string.IsNullOrEmpty (one.Error);
            NbtProbeLog.Replaced (path, one.Matched, one.Deleted, one.Added, one.Rejected,
                                  ok ? "ok" : "error", one.Error);

            outcome.Rebuild = true;
            outcome.Failed = !ok;
            outcome.Note = ok
                ? ("replace: " + path + " matched " + one.Matched + ", deleted " + one.Deleted + ", added " + one.Added)
                : ("replace: " + one.Error);

            if (ok)
                outcome.SelectNode = node;

            return outcome;
        }

        // ---- NBTE-REPLACEALL: непрерывная замена (`replaceall[:<nodePath>]`) ----
        //
        // ПУСТОЙ путь = тег-корень открытого документа. На КАЖДЫЙ замещённый компаунд печатается
        // NBTE-REPLACE из discovery-колбэка, и ровно одна итоговая NBTE-REPLACEALL.
        //
        // ПОЧЕМУ КОЛБЭК ВЁДЕТСЯ ЗДЕСЬ, А НЕ ВНУТРИ `NbtSearchLogic.ReplaceAll`: этот метод слоя
        // подставляет СВОЙ колбэк, который вызывает наш (`previous`) ДО своего `ReplaceOne`, а
        // накопленный `NbtReplaceOutcome` наружу не отдаёт — то есть в момент нашего колбэка счётчики
        // `matched/deleted/added/rejected` текущего компаунда ещё не существует. Печатать их нулями
        // означало бы «лог врёт» (запрет фазы S8), поэтому здесь повторяется ТО ЖЕ тело
        // `ReplaceAll` (BeginRuleSearch + TerminateOnDiscover=false + SearchAll + ReplaceOne на каждом
        // discovery + NbtReplaceOutcome.Add), но печать идёт после реального исхода замены.
        private ActionOutcome ReplaceAllCore (ScriptScope scope, string nodePath)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string probe = string.IsNullOrEmpty (nodePath) ? ScopeProbePath (scope) : nodePath;

            if (_searchRules == null) {
                NbtProbeLog.ReplacedAll (probe, 0, 0, 0, 0, 0, "error", ErrorNoRules);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replaceall: правил нет — сначала ruleset:";
                return outcome;
            }

            DataNode searchRoot;

            if (string.IsNullOrEmpty (nodePath)) {
                searchRoot = (scope != null && scope.TagsRoot != null) ? scope.TagsRoot : DocumentNode ();
            } else {
                string findError;
                searchRoot = NbtEditScript.FindByPath ((scope != null) ? scope.DocRoot : DocumentNode (), nodePath, out findError);

                if (searchRoot == null) {
                    NbtProbeLog.ReplacedAll (probe, 0, 0, 0, 0, 0, "error", ErrorNodeNotFound + nodePath);
                    outcome.Failed = true;
                    outcome.Rebuild = false;
                    outcome.Note = "replaceall: узел не найден — " + nodePath;
                    return outcome;
                }
            }

            NbtRuleSearchState state = NbtSearchLogic.BeginRuleSearch (searchRoot, _searchRules, false);

            string gate = NbtSearchLogic.SearchGate (state);
            if (gate != null) {
                NbtProbeLog.ReplacedAll (NbtSearchLogic.SafeNodePath (searchRoot), 0, 0, 0, 0, 0, "error", gate);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "replaceall: " + gate;
                return outcome;
            }

            NbtReplaceOutcome aggregate = new NbtReplaceOutcome ();

            state.DiscoverHandler = delegate (DataNode node) {
                NbtReplaceOutcome one = NbtSearchLogic.ReplaceOne (_searchRules, node as TagDataNode,
                                                                   ReplacementRootCore (), _deleteMatching);

                bool ok = string.IsNullOrEmpty (one.Error);
                NbtProbeLog.Replaced (one.TargetPath, one.Matched, one.Deleted, one.Added, one.Rejected,
                                      ok ? "ok" : "error", one.Error);

                aggregate.Add (one);
            };

            NbtSearchResult swept = new NbtSearchResult ();
            bool ran = NbtSearchLogic.SearchAll (state, swept);

            string finalError = !string.IsNullOrEmpty (aggregate.Error) ? aggregate.Error : swept.Error;
            bool okAll = ran && string.IsNullOrEmpty (finalError);

            NbtProbeLog.ReplacedAll (NbtSearchLogic.SafeNodePath (searchRoot), aggregate.Compounds,
                                     aggregate.Matched, aggregate.Deleted, aggregate.Added, aggregate.Rejected,
                                     okAll ? "ok" : "error", okAll ? null : finalError);

            // обход непрерывного режима исчерпан, а дерево изменено — старое состояние невалидно
            ResetSearchRuntime ();

            outcome.Rebuild = true;
            outcome.Failed = !okAll;
            outcome.Note = "replaceall: compounds " + aggregate.Compounds + ", deleted " + aggregate.Deleted
                           + ", added " + aggregate.Added + ", rejected " + aggregate.Rejected;
            return outcome;
        }

        // ---- NBTE-REPLSET: множество замен и флаг удаления ----
        //
        // Эти операции НЕ трогают дерево документа: меняется отдельный корень замен
        // (`_replacementRoot`) и флаг `_deleteMatching`. `count` = число тегов замен ПОСЛЕ операции,
        // для `delmatch` — новое состояние флага (0|1).
        private ActionOutcome ReplAddCore (ScriptScope scope, string typeToken, string name, string value)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode repl = ReplacementRootCore ();

            TagType type;
            if (!NbtEditScript.TryParseTagType (typeToken, out type)) {
                NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpAdd, name, "-",
                                     NbtSearchLogic.CountReplacementTags (repl), "error",
                                     ErrorBadTagType + TokenOr (typeToken));
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "repladd: неизвестный тип тега — " + TokenOr (typeToken);
                return outcome;
            }

            string error;
            // перегрузка с `sizeText` (строка): явный `(string) null` — размера у вида `repladd` нет,
            // слой сам поставит 0 для `IsSizedType` (массивные замены остаются пустыми: hex-редактор
            // массивов — фаза S10).
            bool ok = NbtSearchLogic.AddReplacementTag (repl, type, name, value, (string) null, out error);

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpAdd, name, type.ToString (),
                                 NbtSearchLogic.CountReplacementTags (repl), ok ? "ok" : "error", error);

            outcome.Rebuild = false;
            outcome.Failed = !ok;
            outcome.Note = ok ? ("repladd: " + name + " (" + type + ")") : ("repladd: " + error);
            return outcome;
        }

        private ActionOutcome ReplDeleteCore (ScriptScope scope, string name)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode repl = ReplacementRootCore ();

            string error;
            bool ok = NbtSearchLogic.DeleteReplacementTag (repl, name, out error);

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpDel, name, "-",
                                 NbtSearchLogic.CountReplacementTags (repl), ok ? "ok" : "error", error);

            outcome.Rebuild = false;
            outcome.Failed = !ok;
            outcome.Note = ok ? ("repldel: " + name) : ("repldel: " + error);
            return outcome;
        }

        private ActionOutcome ReplClearCore (ScriptScope scope)
        {
            ActionOutcome outcome = new ActionOutcome ();
            DataNode repl = ReplacementRootCore ();

            // копия списка ОБЯЗАТЕЛЬНА: `DeleteNode()` вычищает ребёнка из `Nodes` родителя, а
            // `DataNodeCollection` — живой `SnapshotList` (легаси умеет snapshot, но итерация по
            // самой коллекции при мутации не гарантирована).
            List<DataNode> copy = new List<DataNode> (repl.Nodes);
            int removed = 0;

            foreach (DataNode child in copy) {
                TagDataNode tag = child as TagDataNode;
                if (tag == null)
                    continue;

                try {
                    if (tag.DeleteNode ())
                        removed++;
                } catch (Exception e) {
                    NbtProbeLog.Failure (NbtSearchLogic.SafeNodePath (child),
                                         "replclear: " + e.GetType ().Name + ": " + e.Message);
                }
            }

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpClear, "-", "-",
                                 NbtSearchLogic.CountReplacementTags (repl), "ok", null);

            outcome.Rebuild = false;
            outcome.Note = "replclear: снято " + removed;
            return outcome;
        }

        private ActionOutcome DeleteMatchingCore (ScriptScope scope, string flag)
        {
            ActionOutcome outcome = new ActionOutcome ();
            string value = (flag == null) ? "" : flag.Trim ().ToLowerInvariant ();

            if (value != "on" && value != "off") {
                NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpDelMatch, "-", "-",
                                     _deleteMatching ? 1 : 0, "error", ErrorBadFlag);
                outcome.Failed = true;
                outcome.Rebuild = false;
                outcome.Note = "delmatch: ожидалось on|off — " + TokenOr (flag);
                return outcome;
            }

            _deleteMatching = (value == "on");

            NbtProbeLog.ReplSet (ReplSetProbePath (scope), NbtProbeLog.ReplOpDelMatch, "-", "-",
                                 _deleteMatching ? 1 : 0, "ok", null);

            outcome.Rebuild = false;
            outcome.Note = "delmatch: " + (_deleteMatching ? "ON" : "OFF");
            return outcome;
        }

        // Признак «операция относится к домену поиска/замены»: такие виды НЕ ищут узел общим
        // `FindByPath` (их `Path` — режим, тип тега, имя замены или флаг), поэтому ответвляются
        // ДО S8-ветки, но ПОСЛЕ проверки whitelist (тот же порядок: сначала вид — потом всё остальное).
        private static bool IsSearchKind (string kind)
        {
            switch (kind) {
                case "ruleset":
                case "search":
                case "searchall":
                case "findnext":
                case "replace":
                case "replaceall":
                case "repladd":
                case "repldel":
                case "replclear":
                case "delmatch":
                    return true;
            }

            return false;
        }

        // Один вид домена поиска → одна NBTE-строка (плюс NBTE-FAIL для отказов вне алфавитов
        // регэкспов). Возвращает итог для счётчиков скриптового прогона.
        private ActionOutcome RunSearchActionCore (ScriptScope scope, NbtEditScript.EditAction action)
        {
            switch (action.Kind) {
                case "ruleset":
                    return RulesetCore (scope, action.Value);

                case "search":
                    return SearchCore (scope, action.Path, action.Value, false);

                case "searchall":
                    return SearchCore (scope, action.Path, action.Value, true);

                case "findnext":
                    return FindNextCore (scope);

                case "replace":
                    return ReplaceCore (scope, action.Path);

                case "replaceall":
                    return ReplaceAllCore (scope, action.Path);

                case "repladd":
                    return ReplAddCore (scope, action.Path, action.Value, action.Extra);

                case "repldel":
                    return ReplDeleteCore (scope, action.Path);

                case "replclear":
                    return ReplClearCore (scope);

                case "delmatch":
                    return DeleteMatchingCore (scope, action.Path);

                default:
                    // страховка на случай расхождения `IsSearchKind` и `case`-ов
                    NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError (action.Kind));
                    ActionOutcome failed = new ActionOutcome ();
                    failed.Failed = true;
                    failed.Rebuild = false;
                    return failed;
            }
        }

        // ============================================================
        //  ФАЗА S9b-2: интерактивная панель поиска
        // ============================================================
        //
        // Панель — ТОЛЬКО обёртка над готовыми ядрами S9b: `SearchCore` / `FindNextCore` /
        // `ReplaceCore` / `ReplaceAllCore` / `DeleteMatchingCore` вызываются те же самые, что и из
        // скриптового входа `nbte-act`, поэтому печать `NBTE-*` и семантика у тапов идентичны
        // скрипту (форматы и регэкспы не менялись вовсе).
        //
        // Дисциплина потоков (те же правила, что у кнопок S8, report.md §6):
        //   * с UI-потока читаются только ссылки и строки полей activity (`_searchState == null`,
        //     `_searchModeToken`, `_deleteMatching`, `_canSearchDocument`) и текст `EditText`;
        //   * узел/путь курсора, `INbtSearchState.Discovered`, `Nodes.Count` корня замен и любые
        //     `Can*`-свойства модели — только внутри рабочего потока (`RunModelAction` → `Task.Run`);
        //   * `ScriptScope` снимается на UI-потоке ДО входа в рабочий поток (`CaptureScope`) и
        //     передаётся в ядро строками/ссылками;
        //   * переключатель режима не обращается к модели вообще, но защищён проверкой `_busy`,
        //     потому что `ResetSearchRuntime` обнуляет ссылки состояния обхода, которое в этот момент
        //     принадлежит рабочему потоку.
        //
        // Редактор правил и редактор замен (S9b-2b, ниже по файлу) — надстройка над ТЕМИ ЖЕ ядрами:
        // набор правил коммитится одним `RulesetCore`, замены — `ReplAddCore`/`ReplDeleteCore`/
        // `ReplClearCore`. Новых форматов логов нет; отказные ветки панели по-прежнему видны как
        // `NBTE-SEARCH … error=no_search_rules_configured` / `NBTE-REPLACE … error=…` + Toast ядра.

        // Текущий режим панели = `_searchModeToken`: ТОТ ЖЕ токен, который ядро использует для поля
        // `mode=` в отказе `findnext` (§6: «токен `mode=` в отказе наследуется от последнего
        // поиска»), поэтому переключение режима не вводит нового состояния и не ломает формат.
        // `null` (поиск ещё не запускался) — режим `name`, как в десктопном `Find`.
        private string CurrentSearchMode ()
        {
            string mode = NormalizeMode (_searchModeToken);

            return mode ?? NbtSearchLogic.ModeName;
        }

        private static string NextSearchMode (string mode)
        {
            if (mode == NbtSearchLogic.ModeValue)
                return NbtSearchLogic.ModeRule;

            if (mode == NbtSearchLogic.ModeRule)
                return NbtSearchLogic.ModeName;

            return NbtSearchLogic.ModeValue;
        }

        private static int ModeLabelRes (string mode)
        {
            if (mode == NbtSearchLogic.ModeValue)
                return Resource.String.act_mode_value;

            if (mode == NbtSearchLogic.ModeRule)
                return Resource.String.act_mode_rule;

            return Resource.String.act_mode_name;
        }

        // Открытие панели тапом по `Search`. Никаких обходов не запускается, состояние не меняется.
        private void DoOpenSearch ()
        {
            if (_searchPanel == null)
                return;

            _searchPanel.Visibility = ViewStates.Visible;
            _statusNote = "search panel: open";

            RefreshSearchChrome ();
        }

        // Закрытие панели: `Gone` и ничего не сбрасывать — курсор и число совпадений остаются, и
        // повторное открытие панели даёт `Next` ровно с тем же курсором.
        private void DoCloseSearch ()
        {
            if (_searchPanel == null)
                return;

            _searchPanel.Visibility = ViewStates.Gone;

            ApplySearchActionState ();
            SetSummary (BuildSummaryText ());
        }

        // Тап по `Mode`: name → value → rule → name. Меняется только токен режима, активный обход
        // аннулируется (в другом режиме — ДРУГОЙ обход: другой state и другой курсор). Печать здесь
        // не нужна: операция не модельная, а режим виден и в подписи кнопки, и в строке статуса.
        private void CycleSearchMode ()
        {
            if (_busy) {
                _statusNote = "ignored (busy): mode";
                SetSummary (BuildSummaryText ());
                return;
            }

            _searchModeToken = NextSearchMode (CurrentSearchMode ());
            ResetSearchRuntime ();

            RefreshSearchChrome ();
        }

        // `Find` = ОДИН шаг обхода (`SearchCore(…, runAll:false)` — ровно `search:` из `nbte-act`).
        // Текст запроса читается на UI-потоке и ПЕРЕДАЁТСЯ в ядро строкой: `EditText` в рабочем
        // потоке трогать нельзя.
        private void DoFind ()
        {
            ScriptScope scope = CaptureScope ();
            string mode = CurrentSearchMode ();
            string query = (_searchQuery != null) ? (_searchQuery.Text ?? "") : "";

            RunSearchAction ("search", scope, delegate (ScriptScope s) {
                return SearchCore (s, mode, query, false);
            });
        }

        // `Next` = продолжение ТЕКУЩЕГО обхода (`FindNextCore`). После `result=end` ядро обнуляет
        // `_searchState`, поэтому кнопка к этому моменту уже неактивна; прямое нажатие всё равно
        // даёт корректный отказ `error=no_active_search`.
        private void DoFindNext ()
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("findnext", scope, delegate (ScriptScope s) { return FindNextCore (s); });
        }

        // `Replace all` = непрерывная замена от КОРНЯ ПОИСКА. ПУСТОЙ путь (`null`) ядро трактует как
        // тег-корень открытого документа (`ReplaceAllCore`: `scope.TagsRoot ?? DocumentNode ()`), то
        // есть вызов идентичен скриптовому `replaceall` без аргумента пути.
        private void DoReplaceAll ()
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("replaceall", scope, delegate (ScriptScope s) { return ReplaceAllCore (s, null); });
        }

        // `Del match` — переключатель флага «совпавшие теги удалять перед вставкой замен». Новое
        // значение считается на UI-потоке (это только bool-поле), ядро получает явный токен `on|off`
        // и печатает `NBTE-REPLSET … op=delmatch count=0|1`.
        private void DoDelMatch ()
        {
            ScriptScope scope = CaptureScope ();
            string flag = _deleteMatching ? "off" : "on";

            RunSearchAction ("delmatch", scope, delegate (ScriptScope s) { return DeleteMatchingCore (s, flag); });
        }

        // `Replace` — замена НАД ТЕКУЩИМ КУРСОРОМ поиска (или над компаундом, выбранным долгим
        // тапом: выбор пользователя важнее курсора, как в десктопном `FindReplace.ReplaceCurrent`).
        private void DoReplace ()
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("replace", scope, delegate (ScriptScope s) { return ReplaceCursorCore (s); });
        }

        // Прогон операции панели поверх машинерии кнопок S8 (`BeginBusy` → `Task.Run` →
        // `RunOnUiThread`: пересборка списка, курсор, активность кнопок, статус). Дополнительно —
        // Toast с заметкой ядра при отказе: отказные ветки панели ничего не меняют в дереве, и без
        // заметки отказ был бы незаметен (первая строка статуса всё равно показывает `Note`).
        private void RunSearchAction (string what, ScriptScope scope, Func<ScriptScope, ActionOutcome> core)
        {
            DataNode doc = DocumentNode ();

            RunModelAction (what, doc, delegate (DataNode target) {
                ActionOutcome outcome = core (scope);

                // рабочий поток: здесь же снимается признак «обход исчерпан» — на UI `ApplySearchActionState`
                // читает уже bool, а не состояние обхода.
                CaptureSearchEndState ();

                if (outcome != null && outcome.Failed && !string.IsNullOrEmpty (outcome.Note))
                    ToastNote (outcome.Note);

                return outcome;
            });
        }

        // Уточнение пути курсора живым узлом — в рабочем потоке.
        //
        // `_searchState.Discovered` хранит ПУТИ, снятые в момент discovery-колбэка
        // (`INbtSearchState.Discovered` — `List<string>`, живых узлов в состоянии нет), поэтому путь
        // резолвится от корня документа через `NbtEditScript.FindByPath` (он обязан раскрыть каждый
        // проходимый узел): живой узел даёт актуальный `NodePath` после переименований, а если резолв
        // не удался — остаётся исходный путь, и уже `ReplaceCore` честно напечатает
        // `node not found: <путь>`. Побочный смысл резолва тот же, что у `replace:` в `nbte-act`:
        // цепочка родителей раскрывается, и замена увидит детей цели.
        private string SearchCursorPathCore (ScriptScope scope, string path)
        {
            if (string.IsNullOrEmpty (path) || path == "/*")
                return path;

            DataNode root = (scope != null && scope.DocRoot != null) ? scope.DocRoot : DocumentNode ();

            string findError;
            DataNode live = NbtEditScript.FindByPath (root, path, out findError);

            return (live != null) ? NbtSearchLogic.SafeNodePath (live) : path;
        }

        // Замена текущего курсора. Порядок проверок — «причина, а не следствие» (§6 про диагноз):
        //   1) активного обхода нет -> одна NBTE-REPLACE с `error=no active search` (тот же текст
        //      отказа, что у `findnext`), НИКАКОЙ работы с деревом;
        //   2) обход есть, но курсор ещё не установлен (`_searchCursor = 0`, например поиск прошёл
        //      без совпадений) -> тот же отказ `no active search`: менять нечего;
        //   3) выбран долгим тапом compound -> замена над НИМ (выбор пользователя важнее курсора);
        //   4) иначе — путь курсора, уточнённый живым узлом, в `ReplaceCore`; все отказы по пути
        //      (`node not found: …`, `replacement target is not a compound tag`,
        //      `no search rules configured`) печатает ядро своей же NBTE-REPLACE.
        private ActionOutcome ReplaceCursorCore (ScriptScope scope)
        {
            if (_searchState == null)
                return ReplaceFailure (ErrorNoSearch, "replace: " + ErrorNoSearch + " — сначала Find");

            INbtSearchState counters = _searchState as INbtSearchState;
            int index = _searchCursor - 1;

            if (counters == null || index < 0 || index >= counters.Discovered.Count)
                return ReplaceFailure (ErrorNoSearch, "replace: " + ErrorNoSearch + " — курсор ещё не выбран");

            DataNode selection = (scope != null) ? scope.Selection : null;

            if (selection is TagCompoundDataNode)
                return ReplaceCore (scope, NbtSearchLogic.SafeNodePath (selection));

            return ReplaceCore (scope, SearchCursorPathCore (scope, counters.Discovered [index]));
        }

        private static ActionOutcome ReplaceFailure (string probeError, string note)
        {
            NbtProbeLog.Replaced ("-", 0, 0, 0, 0, "error", probeError);

            ActionOutcome outcome = new ActionOutcome ();
            outcome.Failed = true;
            outcome.Rebuild = false;
            outcome.Note = note;

            return outcome;
        }

        // Полный пересчёт панели: подписи-состояния + активность кнопок + статусная строка.
        private void RefreshSearchChrome ()
        {
            UpdateSearchLabels ();
            ApplySearchActionState ();
            SetSummary (BuildSummaryText ());
        }

        // Отказ операции панели поиска показывается и как Toast (UI-поток): рабочий поток только
        // ставит сообщение в очередь через `RunOnUiThread`, модель при этом не читается.
        private void ToastNote (string note)
        {
            if (string.IsNullOrEmpty (note))
                return;

            try {
                RunOnUiThread (delegate {
                    try {
                        if (IsFinishing || IsDestroyed)
                            return;

                        Toast toast = Toast.MakeText (this, note, ToastLength.Short);
                        if (toast != null)
                            toast.Show ();
                    } catch (Exception) {
                        // Toast — украшение статуса, он не имеет права уронить операцию
                    }
                });
            } catch (Exception) {
            }
        }

        // ============================================================
        //  ФАЗА S9b-2b: интерактивный редактор правил и редактор набора замен
        // ============================================================
        //
        // Кнопки `Rules`/`Repl` (ряд `search3` внутри `_searchPanel`) открывают по диалогу. Ни один
        // редактор НЕ печатает собственных логов: печать — обязанность существующих ядер S9b
        // (`RulesetCore`, `ReplAddCore`, `ReplDeleteCore`, `ReplClearCore`). Поэтому черновик правил
        // уходит в набор правил ОДНИМ коммитом по OK — ровно одна `NBTE-RULES … result=ok`, как у
        // `ruleset:` из `nbte-act`; операции набора замен НЕМЕДЛЕННЫЕ — по одной
        // `NBTE-REPLSET op=add|del|clear` на тап. Отмена (Cancel, аппаратная «назад», тап вне окна)
        // не даёт ни одной строки.
        //
        // Дисциплина потоков — та же, что у панели S9b-2 (report.md §6):
        //   * КАНОН правил (`RulesCanonicalCore`) и строки набора замен (`ReplacementLinesCore`)
        //     снимаются в рабочем потоке: `_searchRules` и `_replacementRoot` принадлежат рабочему
        //     потоку, на UI возвращаются только готовые строки;
        //   * черновик правил — ОТДЕЛЬНОЕ дерево `NBTExplorer.Model.Search.*`, построенное разбором
        //     канона (`TryParseRules`). Это НЕ модель документа, поэтому `AddGroup`/`AddTagRule`/
        //     `AddWildcardRule`/`Edit*`/`DeleteRule` вызываются с UI-потока без нарушения
        //     тред-контракта: к `DataNode` они отношения не имеют, а в действующий набор правил
        //     черновик попадает только через `RulesetCore (FormatRules (draft))`;
        //   * диалоги НЕБЛОКИРУЮЩИЕ: продолжение каскада («выбор вида тега → форма значения») живёт в
        //     колбэках `SetItems`/`SetPositiveButton`. Блокирующие формы `AndroidFormHost`
        //     (`PromptText`/`PickTagType`/`Confirm`) показываются через `RunOnUiThread` и ждут на
        //     `ManualResetEventSlim`, то есть рассчитаны на вызов ИЗ РАБОЧЕГО ПОТОКА; вызов их с
        //     UI-потока означал бы взаимную блокировку Looper'а (report.md §6, «синхронные делегаты
        //     модели нельзя вызывать с UI-потока»);
        //   * окна выбора вида тега (`SetItems`) получают подпись В ЗАГОЛОВОК литералом, а НЕ в
        //     `SetMessage`: во фреймворковом `AlertDialog` заданный `mMessage` вытесняет список пунктов
        //     (на устройстве в дампе оставались заголовок, текст и кнопки) — тот же приём, что у
        //     работающего `AndroidFormHost.PickTagType` (`AndroidFormHost.cs:481`). Ресурсные
        //     `ttl_rules`/`ttl_repl` остаются на основных диалогах редакторов.

        // Надписи кнопок самих диалогов. Это НЕ новые подписи приложения: те же `OK`/`Cancel`
        // показывает `AndroidFormHost` (`ButtonOk`/`ButtonCancel`) в диалогах S8, и смоук ищет их по
        // стандартному `text=`. В `strings.xml` добавлены только подписи и заголовки редакторов —
        // контракт смока покрывает их (ТЗ фазы S9b-2b, п.E).
        private const string ButtonOk = "OK";
        private const string ButtonCancel = "Cancel";
        private const string ButtonYes = "Yes";
        private const string ButtonNo = "No";

        // ---- редактор набора правил ----

        // `Rules`: сначала рабочий поток отдаёт КАНОН действующих правил, затем на UI открывается
        // диалог-черновик. Лога этот снимок не даёт: он ничего не меняет в наборе правил.
        private void DoEditRules ()
        {
            if (!BeginBusy ("rules"))
                return;

            Task.Run (delegate {
                string canonical = RulesCanonicalCore ();

                RunOnUiThread (delegate {
                    EndBusy ();

                    // Кнопки возвращаются тем же путём, что после операций панели: активность
                    // считается по готовым полям, обращений к модели нет.
                    RefreshSearchChrome ();

                    ShowRulesEditor (canonical);
                });
            });
        }

        // Рабочий поток: канонический текст набора правил. `_searchRules == null` -> `all()`: пустая
        // группа легаси-ИСТИННА (`IntersectRule.Matches`, см. грамматику в шапке `NbtSearchLogic`),
        // поэтому «нет правил» и «пустое правило» — разные наборы, и редактор обязан открывать именно
        // пустое выражение, а не отказ.
        private string RulesCanonicalCore ()
        {
            GroupRule rules = _searchRules;

            if (rules == null)
                return "all()";

            try {
                string canon = NbtSearchLogic.FormatRules (rules);
                return string.IsNullOrEmpty (canon) ? "all()" : canon;
            } catch (Exception e) {
                // дерево построено самим слоем, падать оно не должно; если всё же упало — черновик
                // открывается пустым выражением, а причина уходит в NBTE-FAIL (формат S7, не новый)
                NbtProbeLog.Failure ("rules-editor", "canonical: " + e.GetType ().Name + ": " + e.Message);
                return "all()";
            }
        }

        // Канон набора правил для сегмента `rules:` статусной строки (`null` = «правил нет»).
        private static string RulesSummaryFor (GroupRule rules)
        {
            if (rules == null)
                return "none";

            try {
                string canon = NbtSearchLogic.FormatRules (rules);
                return string.IsNullOrEmpty (canon) ? "none" : canon;
            } catch (Exception) {
                // статусная строка не имеет права уронить приложение исключением
                return "none";
            }
        }

        // Диалог-черновик правил. Строки — `FlattenRules` (pre-order, индекс строки = индекс API
        // мутаций); мутации — только API слоя; коммит — один `RulesetCore` по OK.
        private void ShowRulesEditor (string canonical)
        {
            RootRule draft;
            string parseError;

            // Черновик строится из КАНОНА, а не из объектов `_searchRules`: междупоточный канал здесь
            // — только строка (см. шапку раздела), а round-trip `FormatRules` → `TryParseRules`
            // устойчив (проверен зондом s9probe), так что канон и есть легальный способ скопировать
            // набор правил в черновик.
            if (!NbtSearchLogic.TryParseRules (canonical, out draft, out parseError)) {
                ToastNote ("rules: " + (parseError ?? NbtSearchLogic.ErrorEmptyExpression));
                return;
            }

            RulesEditorState st = new RulesEditorState ();
            st.Draft = draft;
            st.Adapter = new EditorRowAdapter (this);

            // Строки снимаются ДО сборки панели: высота списка считается по их числу (см.
            // `EditorListHeight`), а выделение корня (`focus = st.Draft`) нужно сразу, чтобы кнопки
            // `+ all`/`+ any`/`+ tag` с первого тапа вставляли в корень, а не «в никуда».
            RefreshRuleRows (st, st.Draft);

            LinearLayout panel = new LinearLayout (this);
            panel.Orientation = Orientation.Vertical;
            panel.SetPadding (Dp (8), Dp (4), Dp (8), Dp (4));

            st.List = new ListView (this);
            st.List.Adapter = st.Adapter;
            st.List.ItemClick += delegate (object sender, AdapterView.ItemClickEventArgs e) {
                st.Selected = e.Position;
                st.Adapter.SetSelected (e.Position);
            };

            // Высота списка задаётся ЯВНО: `ListView` внутри wrap-content-панели диалога не получает
            // высоту от weight'а и без неё схлопывается в 0 строк (строки нельзя выбрать тапом).
            panel.AddView (st.List, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent, EditorListHeight (st.Rows.Count)));

            LinearLayout rules1 = new LinearLayout (this);
            rules1.Orientation = Orientation.Horizontal;

            MakeDialogButton (rules1, Resource.String.act_add_all, delegate { AddRuleGroup (st, false); });
            MakeDialogButton (rules1, Resource.String.act_add_any, delegate { AddRuleGroup (st, true); });
            MakeDialogButton (rules1, Resource.String.act_add_tag, delegate { ShowTagRuleCascade (st, null); });

            panel.AddView (rules1);

            LinearLayout rules2 = new LinearLayout (this);
            rules2.Orientation = Orientation.Horizontal;

            MakeDialogButton (rules2, Resource.String.act_add_wild, delegate { ShowWildcardForm (st, null); });
            MakeDialogButton (rules2, Resource.String.act_edit_rule, delegate { ShowRuleEditForm (st); });
            MakeDialogButton (rules2, Resource.String.act_del_rule, delegate { DeleteSelectedRule (st); });
            MakeDialogButton (rules2, Resource.String.act_expr, delegate { ShowRuleExpressionForm (st); });

            panel.AddView (rules2);

            st.Status = new TextView (this);
            st.Status.SetTextSize (ComplexUnitType.Sp, 11f);
            panel.AddView (st.Status);

            // Стартовый статус — счётчики черновика в составе полей `NBTE-RULES`: диалог и лог
            // сверяются глазами ещё до первой мутации.
            st.SetStatus ("черновик: " + RuleCountsLine (st));

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle (Resource.String.ttl_rules);
            builder.SetView (panel);

            // OK — коммит ИТОГОМ: один вызов `RulesetCore`, который печатает NBTE-RULES, инвалидирует
            // обход и обновляет `_searchRules`/кэш канона. Диалог закрывается (штатно, кликом) ДО
            // входа в рабочий поток, поэтому «OK на занятом потоке» не оставляет висящий диалог:
            // `BeginBusy` честно откажет, а заметка `ignored (busy): rules` появится в статусе.
            builder.SetPositiveButton (ButtonOk, delegate {
                ScriptScope scope = CaptureScope ();

                RunSearchAction ("rules", scope, delegate (ScriptScope s) {
                    // КАНОН черновика — тот же текст, что печатает `NBTE-RULES` и что принимает
                    // `ruleset:` из `nbte-act`: редактор и скриптовый вход неразличимы для слоя и для
                    // логов, отдельного «формата черновика» нет. `Draft` при этом — plain-объекты
                    // редактора (не модель документа), их канон считается в рабочем потоке безопасно:
                    // после закрытия диалога черновик больше не мутируется.
                    return RulesetCore (s, NbtSearchLogic.FormatRules (st.Draft));
                });
            });

            // Cancel и аппаратная «назад» — ничего не делают: диалог закрывается штатно, черновик
            // остаётся неиспользованным, логов НОЛЬ (печать — только у `RulesetCore`, которого на этом
            // пути нет).
            builder.SetNegativeButton (ButtonCancel, delegate { });
            builder.Show ();
        }

        // Родитель для вставки: выбранный GROUP-узел, иначе — корень (индекс 0). Это перенос
        // десктопного `RuleTreeController.SelectedOrRootNode` (:89-92), который слой уже реализует
        // через параметр `parentIndex` мутаций.
        private static int RuleParentIndex (RulesEditorState st)
        {
            NbtRuleRow row = st.SelectedRow ();

            return (row != null && (row.Rule is GroupRule)) ? row.Index : 0;
        }

        private void AddRuleGroup (RulesEditorState st, bool union)
        {
            string error;
            GroupRule added = NbtSearchLogic.AddGroup (st.Draft, RuleParentIndex (st), union, out error);

            AfterRuleMutation (st, union ? "any" : "all", error, added);
        }

        private void DeleteSelectedRule (RulesEditorState st)
        {
            NbtRuleRow row = st.SelectedRow ();

            if (row == null) {
                st.SetStatus ("del: выбери строку правила");
                return;
            }

            string error;
            NbtSearchLogic.DeleteRule (st.Draft, row.Index, out error);

            // после удаления выделение теряется (потомки удалены вместе с узлом), поэтому фокус —
            // «никакой»: `RefreshRuleRows` сам схлопнет индекс в пределах нового списка
            AfterRuleMutation (st, "del", error, null);
        }

        // `edit`: wildcard-строка правится wildcard-формой, остальные листы — каскадом «вид тега →
        // форма значения». Группа не правится: слой меняет leaf заменой объекта (`EditTagRule`), а у
        // группы меняется только состав детей — для него есть `+ all`/`+ any`/`del`.
        private void ShowRuleEditForm (RulesEditorState st)
        {
            NbtRuleRow row = st.SelectedRow ();

            if (row == null) {
                st.SetStatus ("edit: выбери строку правила");
                return;
            }

            if (row.Rule is GroupRule) {
                // состав группы правится мутациями детей (`+ all`/`+ any`/`+ tag`/`+ wild` + `del`):
                // сам слой leaf-мутацией группу не меняет, поэтому здесь нет и попытки
                st.SetStatus ("edit: группа — это + all/+ any/+ tag/+ wild в неё и del для её детей");
                return;
            }

            if (row.Rule is WildcardRule) {
                ShowWildcardForm (st, row);
                return;
            }

            ShowTagRuleCascade (st, row);
        }

        // Каскад «вид тега → форма значения» для `+ tag` и для `edit` НЕ-wildcard листа.
        private void ShowTagRuleCascade (RulesEditorState st, NbtRuleRow row)
        {
            bool editing = (row != null);

            TagType[] types = SupportedRuleTypes ();
            string[] labels = new string[types.Length];
            for (int i = 0; i < types.Length; i++)
                labels[i] = types[i].ToString ();

            // Предзаполнение по строке: имя и оператор отдаёт слой (`NameOfRule`/`OpTokenOf`).
            // ЗНАЧЕНИЕ leaf-правила слой наружу строкой НЕ отдаёт (только канон всего дерева), поэтому
            // при правке оно задаётся заново: выковыривать его из канона означало бы вторую реализацию
            // грамматики в UI, которой нет ни в слое, ни в легаси.
            string prefillName = (row == null) ? "" : (NbtSearchLogic.NameOfRule (row.Rule) ?? "");
            string prefillOp = (row == null) ? "=" : (NbtSearchLogic.OpTokenOf (row.Rule) ?? "=");
            int index = (row == null) ? -1 : row.Index;

            AlertDialog.Builder builder = new AlertDialog.Builder (this);

            // Подпись выбора вида — В ЗАГОЛОВКЕ, а не в `SetMessage`: фреймворковый `AlertDialog` при
            // заданном `mMessage` НЕ показывает список `SetItems` (в `AlertController` пунктам не
            // остаётся места) — доказано `uiautomator dump` на устройстве: в окне оставались только
            // заголовок, текст и кнопки, без пунктов. Рабочий образец — `AndroidFormHost.PickTagType`
            // (`AndroidFormHost.cs:481`: `SetTitle (литерал)` + `SetItems (…)`, БЕЗ `SetMessage`).
            // Ресурсный `ttl_rules` остаётся на основном диалоге редактора (`ShowRulesEditor`).
            builder.SetTitle (editing ? "Edit tag rule: tag type" : "New tag rule: tag type");

            // Продолжение каскада — в колбэке: `SetItems` сам закрывает список и отдаёт индекс пункта
            // (`Which`), поэтому вложенный выбор вида не перекрывает основной диалог и не блокирует
            // поток (блокирующий `AndroidFormHost.PickTagType` здесь недопустим — см. шапку раздела).
            builder.SetItems (labels, delegate (object sender, DialogClickEventArgs e) {
                int picked = e.Which;
                if (picked < 0 || picked >= types.Length)
                    return;

                ShowRuleLeafForm (st,
                                  (editing ? "Edit " : "New ") + types[picked] + " rule",
                                  prefillName, prefillOp, "",
                                  delegate (string ruleName, string opToken, string value) {
                                      string error;
                                      SearchRule added;

                                      if (editing)
                                          added = NbtSearchLogic.EditTagRule (st.Draft, index, types[picked], ruleName, opToken, value, out error);
                                      else
                                          added = NbtSearchLogic.AddTagRule (st.Draft, RuleParentIndex (st), types[picked], ruleName, opToken, value, out error);

                                      AfterRuleMutation (st, (editing ? "edit " : "add ") + types[picked], error, added);
                                  });
            });

            builder.Show ();
        }

        // `+ wild` / `edit` wildcard-строки. Операторы wildcard — только `=`/`!=`/`any` (грамматика в
        // шапке `NbtSearchLogic`), поэтому форма не обещает `contains`/`starts`.
        private void ShowWildcardForm (RulesEditorState st, NbtRuleRow row)
        {
            bool editing = (row != null);
            int index = (row == null) ? -1 : row.Index;

            ShowRuleLeafForm (st, editing ? "Edit wildcard rule" : "New wildcard rule",
                              (row == null) ? "*" : (NbtSearchLogic.NameOfRule (row.Rule) ?? ""),
                              (row == null) ? "=" : (NbtSearchLogic.OpTokenOf (row.Rule) ?? "="),
                              // значение wildcard по умолчанию `*`: имя и значение wildcard-токена —
                              // паттерны, поэтому `wildcard:*=*` матчит любой тег и правило можно
                              // править, а не заполнять с нуля
                              (row == null) ? "*" : "",
                              delegate (string ruleName, string opToken, string value) {
                                  string error;
                                  WildcardRule added;

                                  if (editing)
                                      added = NbtSearchLogic.EditWildcardRule (st.Draft, index, ruleName, opToken, value, out error);
                                  else
                                      added = NbtSearchLogic.AddWildcardRule (st.Draft, RuleParentIndex (st), ruleName, opToken, value, out error);

                                  AfterRuleMutation (st, (editing ? "edit " : "add ") + "wildcard", error, added);
                              });
        }

        // Форма leaf-правила: `name` / `op` / `value`. Все три поля — текстовые (`ClassText`): разбор
        // оператора и значения делает слой (`TryParseNumericOp`/`TryParseStringOp`/`TryParseWildcardOp`
        // + `TryRuleLongValue`/`TryRuleDoubleValue`), а числовая клавиатура только мешает операторам
        // `any`/`contains`/`!contains`.
        private void ShowRuleLeafForm (RulesEditorState st, string caption, string name, string op, string value, Action<string,string,string> apply)
        {
            LinearLayout column = new LinearLayout (this);
            column.Orientation = Orientation.Vertical;
            column.SetPadding (Dp (12), Dp (2), Dp (12), Dp (2));

            EditText nameEdit = NewDialogEdit (name);
            EditText opEdit = NewDialogEdit (op);
            EditText valueEdit = NewDialogEdit (value);

            AddDialogField (column, "name", nameEdit);
            AddDialogField (column, "op (= != > < any / contains starts ends)", opEdit);
            AddDialogField (column, "value", valueEdit);

            ScrollView scroll = new ScrollView (this);
            column.LayoutParameters = new ViewGroup.LayoutParams (ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            scroll.AddView (column);

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle (Resource.String.ttl_rules);
            builder.SetMessage (caption);
            builder.SetView (scroll);

            // Отказ мутации показывается в статусе ОСНОВНОГО диалога редактора: черновик при этом не
            // меняется (слой не добавляет ничего при `error`), поэтому «форму не приняли» видно прямо
            // под списком строк, а не только коротким Toast'ом.
            builder.SetPositiveButton (ButtonOk, delegate {
                apply (TextOf (nameEdit), TextOf (opEdit), TextOf (valueEdit));
            });

            builder.SetNegativeButton (ButtonCancel, delegate { });
            builder.Show ();
        }

        // `expr`: выражение правил как механизм редактирования — то же самое поле принимает
        // `ruleset:` из `nbte-act`, его же печатает `NBTE-RULES`, поэтому «строка ↔ дерево» делает
        // единственный в проекте парсер/канон (`TryParseRules`/`FormatRules`), а не редактор.
        private void ShowRuleExpressionForm (RulesEditorState st)
        {
            EditText edit = new EditText (this);
            edit.SetTextSize (ComplexUnitType.Sp, 13f);

            // Одна строка: многострочное выражение дало бы `expr=` с переводом строки, а регэксп
            // `RulesRx` ждёт `\S+` (формат зафиксирован в `NbtProbeLog.cs`).
            edit.SetSingleLine (true);
            edit.InputType = InputTypes.ClassText;

            // Канон черновика (plain-объекты, не модель документа) — предзаполнение поля.
            edit.Text = NbtSearchLogic.FormatRules (st.Draft);

            ScrollView scroll = new ScrollView (this);
            edit.LayoutParameters = new ViewGroup.LayoutParams (ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            scroll.AddView (edit);

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle (Resource.String.ttl_rules);
            builder.SetMessage ("Rule expression");
            builder.SetView (scroll);

            builder.SetPositiveButton (ButtonOk, delegate {
                RootRule parsed;
                string error;

                if (!NbtSearchLogic.TryParseRules (TextOf (edit), out parsed, out error)) {
                    // отказ: черновик НЕ меняется — то же правило, что у `RulesetCore` с `result=error`
                    // (старый набор остаётся действующим, одна опечатка не «стирает» поиск)
                    st.SetStatus ("expr: " + (error ?? NbtSearchLogic.ErrorEmptyExpression));
                    return;
                }

                st.Draft = parsed;

                // выделение после замены черновика — на корне: `FlattenRules` даёт pre-order, и
                // следующий `+ tag`/`+ all` вставляется именно в корень, а не в «бывшую» строку
                AfterRuleMutation (st, "expr", null, st.Draft);
            });

            builder.SetNegativeButton (ButtonCancel, delegate { });
            builder.Show ();
        }

        // Пересъёмка строк после мутации + выделение изменённого узла. `focus` — объект правила,
        // который вернули `Add*`/`Edit*`: индекс после вставки сдвигается, поэтому выделение ищется по
        // ссылке в СВЕЖЕМ pre-order-списке, а не берётся «вслепую» за последний индекс.
        private void RefreshRuleRows (RulesEditorState st, SearchRule focus)
        {
            st.Rows = NbtSearchLogic.FlattenRules (st.Draft);

            if (focus != null)
                st.Selected = IndexOfRuleRow (st, focus);
            else if (st.Selected >= st.Rows.Count)
                st.Selected = -1;

            List<string> lines = new List<string> (st.Rows.Count);
            foreach (NbtRuleRow row in st.Rows)
                lines.Add (RuleRowText (row));

            st.Adapter.SetLines (lines);

            if (st.List != null && st.Selected > 0)
                st.List.SetSelection (st.Selected);

            st.Adapter.SetSelected (st.Selected);
        }

        private void AfterRuleMutation (RulesEditorState st, string what, string error, SearchRule focus)
        {
            RefreshRuleRows (st, focus);

            if (string.IsNullOrEmpty (error)) {
                st.SetStatus (what + ": " + RuleCountsLine (st));
                return;
            }

            // отказ мутации — и в статусе диалога, и Toast'ом: список пересобирается, и без всплывающей
            // заметки «строки-то не изменились» выглядят как успешное добавление
            st.SetStatus (what + ": " + error);
            ToastNote (what + ": " + error);
        }

        private static int IndexOfRuleRow (RulesEditorState st, SearchRule rule)
        {
            for (int i = 0; i < st.Rows.Count; i++) {
                if (st.Rows[i] != null && ReferenceEquals (st.Rows[i].Rule, rule))
                    return i;
            }

            return -1;
        }

        // Счётчики черновика в том же составе, что печатает `NBTE-RULES` (`leaves/groups/maxdepth`),
        // чтобы диалог и лог сверялись глазами. Считает слой.
        private static string RuleCountsLine (RulesEditorState st)
        {
            return "leaf " + NbtSearchLogic.CountLeaves (st.Draft)
                   + ", групп " + NbtSearchLogic.CountGroups (st.Draft)
                   + ", глубина " + NbtSearchLogic.MaxDepth (st.Draft);
        }

        // Текст строки дерева правил: отступ `"  " * Depth` + токен вида + пробел + `RuleDisplay`.
        // Для ГРУПП токен берётся НЕ из `KindTokenOf`: в алфавите слоя нет групповых токенов
        // (`RuleKindTokens` = byte…wildcard), и `KindTokenOf` на группе вернул бы `int`
        // («int Search Rules»); канон того же узла в `FormatRules` — `all(`/`any(`, отсюда и токены.
        private static string RuleRowText (NbtRuleRow row)
        {
            if (row == null || row.Rule == null)
                return "";

            StringBuilder indent = new StringBuilder ();
            for (int i = 0; i < row.Depth; i++)
                indent.Append ("  ");

            SearchRule rule = row.Rule;
            string kind = (rule is GroupRule) ? ((rule is UnionRule) ? "any" : "all") : NbtSearchLogic.KindTokenOf (rule);

            return indent.ToString () + kind + " " + NbtSearchLogic.RuleDisplay (rule);
        }

        // Семь видов, которые вообще умеют быть правилами: `NbtEditScript.CreatableTagTypes`,
        // отфильтрованные по `NbtSearchLogic.IsRuleTypeSupported`. Массивные типы, TAG_List и
        // TAG_Compound в список не попадают — правило такого вида слой отвергает
        // (`ErrorUnsupportedRuleType`), и тип правила ОБЯЗАН совпасть с типом матчащегося тега.
        private static TagType[] SupportedRuleTypes ()
        {
            List<TagType> list = new List<TagType> ();

            foreach (TagType type in NbtEditScript.CreatableTagTypes) {
                if (NbtSearchLogic.IsRuleTypeSupported (type))
                    list.Add (type);
            }

            return list.ToArray ();
        }

        // ---- редактор множества замен ----

        // `Repl`: рабочий поток снимает строки набора замен, на UI открывается диалог с уже
        // НЕМЕДЛЕННЫМИ операциями (каждая — своя `NBTE-REPLSET`).
        private void DoEditReplacements ()
        {
            if (!BeginBusy ("replset"))
                return;

            Task.Run (delegate {
                int count;
                List<string> lines = ReplacementLinesCore (out count);

                RunOnUiThread (delegate {
                    EndBusy ();
                    RefreshSearchChrome ();
                    ShowReplacementsEditor (lines, count);
                });
            });
        }

        // Рабочий поток: строки набора замен — `<TagType> <имя> = <display>` — и их число
        // (`NbtSearchLogic.CountReplacementTags`). Тип и значение берутся из детей корня замен
        // (`ReplacementRootCore().Nodes`), который лениво создаётся тем же ядром, что и операции.
        // Корень замен НЕ раскрывается: `TagCompoundDataNode.ExpandCore` ДОБАВЛЯЕТ детей, не очищая
        // список (ловушка слоя, комментарий `AddReplacementTag`), а раскрытым его держит сама мутация
        // `AddReplacementTag`.
        private List<string> ReplacementLinesCore (out int count)
        {
            List<string> lines = new List<string> ();
            DataNode repl = ReplacementRootCore ();
            count = 0;

            try {
                count = NbtSearchLogic.CountReplacementTags (repl);

                foreach (DataNode child in repl.Nodes) {
                    TagDataNode tag = child as TagDataNode;
                    if (tag == null)
                        continue;

                    string tagType = (tag.Tag != null) ? NbtEditLogic.TagTypeName (tag.Tag) : "-";
                    lines.Add (tagType + " " + NodeNameOf (tag) + " = " + NbtEditLogic.SafeDisplay (tag));
                }
            } catch (Exception e) {
                NbtProbeLog.Failure (ReplSetProbePath (null), "replset-list: " + e.GetType ().Name + ": " + e.Message);
            }

            return lines;
        }

        private void ShowReplacementsEditor (List<string> lines, int count)
        {
            ReplEditorState st = new ReplEditorState ();
            st.Adapter = new EditorRowAdapter (this);

            LinearLayout panel = new LinearLayout (this);
            panel.Orientation = Orientation.Vertical;
            panel.SetPadding (Dp (8), Dp (4), Dp (8), Dp (4));

            st.List = new ListView (this);
            st.List.Adapter = st.Adapter;
            st.List.ItemClick += delegate (object sender, AdapterView.ItemClickEventArgs e) {
                st.Selected = e.Position;
                st.Adapter.SetSelected (e.Position);
                st.SetStatus ("выбрана замена: " + TextOfLine (st, e.Position));
            };

            panel.AddView (st.List, new LinearLayout.LayoutParams (ViewGroup.LayoutParams.MatchParent, EditorListHeight ((lines != null) ? lines.Count : 1)));

            // Переключатель `Del match` в этом диалоге НЕ дублируется: он уже есть в ряду `search2`
            // и печатает `NBTE-REPLSET op=delmatch`, а два переключателя на одно состояние означали бы
            // разошедшиеся подписи в дампе.
            LinearLayout replRow = new LinearLayout (this);
            replRow.Orientation = Orientation.Horizontal;

            MakeDialogButton (replRow, Resource.String.act_repl_add, delegate { ShowReplacementAddCascade (st); });
            MakeDialogButton (replRow, Resource.String.act_repl_del, delegate { ConfirmReplacementDelete (st); });
            MakeDialogButton (replRow, Resource.String.act_repl_clear, delegate { DoReplClear (st); });

            panel.AddView (replRow);

            st.Status = new TextView (this);
            st.Status.SetTextSize (ComplexUnitType.Sp, 11f);
            panel.AddView (st.Status);

            SetReplacementLines (st, lines, count);

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle (Resource.String.ttl_repl);
            builder.SetView (panel);

            // OK только закрывает диалог: операции набора замен НЕМЕДЛЕННЫЕ, «коммита набора» нет —
            // множество замен применяется в момент `Replace`/`Replace all`.
            builder.SetPositiveButton (ButtonOk, delegate { });
            builder.Show ();
        }

        // Одна и та же механика для всех трёх операций: ядро + ПЕРЕСНИМ строк в ОДНОМ рабочем потоке
        // (отдельный `Task.Run` читал бы и менял `_replacementRoot` параллельно с операцией), а на UI
        // уходит готовый список.
        private ActionOutcome ReplAddOpCore (ScriptScope scope, ReplEditorState st, string typeToken, string name, string value)
        {
            ActionOutcome outcome = ReplAddCore (scope, typeToken, name, value);
            PublishReplacementLines (st);

            return outcome;
        }

        private ActionOutcome ReplDeleteOpCore (ScriptScope scope, ReplEditorState st, string name)
        {
            ActionOutcome outcome = ReplDeleteCore (scope, name);
            PublishReplacementLines (st);

            return outcome;
        }

        private ActionOutcome ReplClearOpCore (ScriptScope scope, ReplEditorState st)
        {
            ActionOutcome outcome = ReplClearCore (scope);
            PublishReplacementLines (st);

            return outcome;
        }

        // Вызывается ИЗ РАБОЧЕГО ПОТОКА сразу после ядра: строки уже посчитаны, виджеты диалога
        // обновляются через `RunOnUiThread`.
        private void PublishReplacementLines (ReplEditorState st)
        {
            int count;
            List<string> lines = ReplacementLinesCore (out count);

            RunOnUiThread (delegate { SetReplacementLines (st, lines, count); });
        }

        // Обновление списка диалога: `count` — снятое в рабочем потоке число тегов замен
        // (`CountReplacementTags`), а не `Lines.Count`: строка-заглушка пустого набора не должна
        // выглядеть как одна замена.
        private void SetReplacementLines (ReplEditorState st, List<string> lines, int count)
        {
            st.Lines = (lines != null) ? lines : new List<string> ();

            if (st.Lines.Count == 0) {
                // пустой набор показывается одной строкой-заглушкой: пустой `ListView` не отличим от
                // незагруженного списка, а `del` по такой строке честно объясняется в статусе
                st.Lines.Add ("none");
            }

            if (st.Selected >= st.Lines.Count)
                st.Selected = -1;

            st.Adapter.SetLines (st.Lines);
            st.Adapter.SetSelected (st.Selected);
            st.SetStatus ("замен: " + count.ToString (System.Globalization.CultureInfo.InvariantCulture));
        }

        // `add`: каскад «вид тега → форма» (НЕБЛОКИРУЮЩИЙ, как в редакторе правил) и немедленный
        // `ReplAddCore` — тот же путь, что `repladd:` из `nbte-act`.
        private void ShowReplacementAddCascade (ReplEditorState st)
        {
            TagType[] types = NbtEditScript.CreatableTagTypes;
            string[] labels = new string[types.Length];
            for (int i = 0; i < types.Length; i++)
                labels[i] = types[i].ToString ();

            AlertDialog.Builder builder = new AlertDialog.Builder (this);

            // Тот же приём, что у выбора вида тега в редакторе правил: подпись — В ЗАГОЛОВКЕ, потому
            // что `SetMessage` + `SetItems` во фреймворковом `AlertDialog` оставляет окно БЕЗ пунктов
            // (проверка на устройстве, `uiautomator dump`), а рабочий образец — `AndroidFormHost.cs:481`.
            // Ресурсный `ttl_repl` остаётся на основном диалоге редактора замен.
            builder.SetTitle ("New replacement tag: tag type");
            builder.SetItems (labels, delegate (object sender, DialogClickEventArgs e) {
                int picked = e.Which;
                if (picked < 0 || picked >= types.Length)
                    return;

                ShowReplacementAddForm (st, types[picked]);
            });
            builder.Show ();
        }

        // Форма `add`: `name` / `value`. Поле `size` для `IsSizedType` НЕ показывается осознанно:
        // ядро `ReplAddCore` вызывает `AddReplacementTag (…, (string) null)`, то есть массивная замена
        // всегда создаётся пустой (hex-редактор массивов — фаза S10), и поле размера создало бы в UI
        // значение, которое никуда не уходит (запрет «UI не должен врать», report.md §6).
        private void ShowReplacementAddForm (ReplEditorState st, TagType type)
        {
            LinearLayout column = new LinearLayout (this);
            column.Orientation = Orientation.Vertical;
            column.SetPadding (Dp (12), Dp (2), Dp (12), Dp (2));

            EditText nameEdit = NewDialogEdit ("");
            EditText valueEdit = NewDialogEdit ("");

            AddDialogField (column, "name", nameEdit);
            AddDialogField (column, "value", valueEdit);

            ScrollView scroll = new ScrollView (this);
            column.LayoutParameters = new ViewGroup.LayoutParams (ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            scroll.AddView (column);

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle (Resource.String.ttl_repl);
            builder.SetMessage ("New replacement tag " + type);
            builder.SetView (scroll);

            builder.SetPositiveButton (ButtonOk, delegate {
                ScriptScope scope = CaptureScope ();
                string typeToken = type.ToString ();
                string name = TextOf (nameEdit);
                string value = TextOf (valueEdit);

                RunSearchAction ("repladd", scope, delegate (ScriptScope s) {
                    return ReplAddOpCore (s, st, typeToken, name, value);
                });
            });

            builder.SetNegativeButton (ButtonCancel, delegate { });
            builder.Show ();
        }

        // `del`: подтверждение существующим `AlertDialog.Builder` + `SetMessage` (не блокирующее),
        // имя — из снятой строки, а НЕ из дерева замен: тред-контракт разрешает UI видеть только
        // строки, полученные из рабочего потока. Разделитель имени — первый ` = ` и первый пробел;
        // имя с встроенным ` = ` дало бы отказ ядра `replacement tag not found: …`, то есть честную
        // ошибку вместо молчаливого удаления не того тега.
        private void ConfirmReplacementDelete (ReplEditorState st)
        {
            string line = TextOfLine (st, st.Selected);
            string name = ReplacementNameOfLine (line);

            if (string.IsNullOrEmpty (name)) {
                st.SetStatus ("del: выбери строку замены");
                return;
            }

            AlertDialog.Builder builder = new AlertDialog.Builder (this);
            builder.SetTitle (Resource.String.ttl_repl);
            builder.SetMessage ("Delete replacement tag: " + name);
            builder.SetPositiveButton (ButtonYes, delegate {
                ScriptScope scope = CaptureScope ();

                RunSearchAction ("repldel", scope, delegate (ScriptScope s) { return ReplDeleteOpCore (s, st, name); });
            });
            builder.SetNegativeButton (ButtonNo, delegate { });
            builder.Show ();
        }

        private void DoReplClear (ReplEditorState st)
        {
            ScriptScope scope = CaptureScope ();

            RunSearchAction ("replclear", scope, delegate (ScriptScope s) { return ReplClearOpCore (s, st); });
        }

        private static string ReplacementNameOfLine (string line)
        {
            if (string.IsNullOrEmpty (line) || line == "none")
                return null;

            int eq = line.IndexOf (" = ", StringComparison.Ordinal);
            string head = (eq > 0) ? line.Substring (0, eq) : line;

            int space = head.IndexOf (' ');
            if (space <= 0 || space >= head.Length - 1)
                return null;

            return head.Substring (space + 1);
        }

        private string TextOfLine (ReplEditorState st, int position)
        {
            if (st == null || st.Lines == null || position < 0 || position >= st.Lines.Count)
                return "";

            return st.Lines[position] ?? "";
        }

        // ---- мелкие служебные виджеты диалогов ----

        // Кнопка ряда диалога — compact-копия `MakeSearchAction` (11 sp, `SetMinWidth(0)`, отступ
        // 2 dp, вес 1), НО активная сразу: ряды редакторов не входят в машину состояний панели
        // (`ApplySearchActionState`), а от повторного входа защищает только `BeginBusy` внутри ядер.
        private Button MakeDialogButton (LinearLayout row, int labelRes, Action handler)
        {
            Button button = new Button (this);
            button.Text = GetString (labelRes);
            button.SetTextSize (ComplexUnitType.Sp, 11f);
            button.SetSingleLine (true);
            button.SetMinWidth (0);
            button.SetPadding (Dp (2), button.PaddingTop, Dp (2), button.PaddingBottom);
            button.Click += delegate { handler (); };

            row.AddView (button, new LinearLayout.LayoutParams (0, ViewGroup.LayoutParams.WrapContent, 1f));

            return button;
        }

        private void AddDialogField (LinearLayout column, string label, EditText edit)
        {
            // Подпись поля — литерал в коде: контракт `uiautomator dump` завязан на подписи кнопок и
            // заголовки (`text=`), а подсказки полей в нём не участвуют — так же, как `Name`/`Size` в
            // `AndroidFormHost.AddLabeled`.
            TextView caption = new TextView (this);
            caption.SetTextSize (ComplexUnitType.Sp, 11f);
            caption.Text = label;
            caption.SetSingleLine (false);

            column.AddView (caption);
            column.AddView (edit);
        }

        private EditText NewDialogEdit (string initial)
        {
            EditText edit = new EditText (this);
            edit.SetTextSize (ComplexUnitType.Sp, 13f);
            edit.SetSingleLine (true);
            edit.InputType = InputTypes.ClassText;

            if (!string.IsNullOrEmpty (initial))
                edit.Text = initial;

            return edit;
        }

        private static string TextOf (EditText edit)
        {
            return (edit == null || edit.Text == null) ? "" : edit.Text;
        }

        // Высота списка в диалоге: явная, потому что `ListView` внутри wrap-content-панели AlertDialog
        // высоты от weight'а не получает и схлопывается в ноль (строки нельзя выбрать тапом).
        private int EditorListHeight (int rows)
        {
            int rowHeight = Dp (30);
            int count = (rows < 1) ? 1 : rows;
            int height = count * rowHeight;

            try {
                int screen = (Resources != null && Resources.DisplayMetrics != null)
                    ? (Resources.DisplayMetrics.HeightPixels / 2)
                    : 0;

                if (screen > 0 && height > screen)
                    height = screen;
            } catch (Exception) {
                // нет DisplayMetrics — остаётся высота по числу строк
            }

            return height + Dp (8);
        }

        // ---- состояние и виджеты диалогов ----

        // Черновик правил: ОТДЕЛЬНОЕ дерево `NBTExplorer.Model.Search.*` (plain-объекты), плоские
        // строки, выбранная строка и виджеты диалога. Живёт, пока открыт диалог; на Cancel просто
        // выбрасывается — в действующий набор правил и в лог не попадает ничего.
        private sealed class RulesEditorState
        {
            public RootRule Draft;
            public List<NbtRuleRow> Rows = new List<NbtRuleRow> ();
            public int Selected = -1;
            public EditorRowAdapter Adapter;
            public ListView List;
            public TextView Status;

            public NbtRuleRow SelectedRow ()
            {
                return (Selected >= 0 && Selected < Rows.Count) ? Rows[Selected] : null;
            }

            public void SetStatus (string text)
            {
                if (Status != null)
                    Status.Text = text ?? "";
            }
        }

        // Состояние диалога набора замен: строки, снятые рабочим потоком, плюс виджеты.
        private sealed class ReplEditorState
        {
            public List<string> Lines = new List<string> ();
            public int Selected = -1;
            public EditorRowAdapter Adapter;
            public ListView List;
            public TextView Status;

            public void SetStatus (string text)
            {
                if (Status != null)
                    Status.Text = text ?? "";
            }
        }

        // Адаптер строк обоих редакторов: один `TextView` на строку. Собственная подсветка выбранной
        // строки нужна, потому что штатный activated-selector темы недоступен без AndroidX
        // (report.md §3), а выделение строки — единственный способ указать, к какому правилу или
        // замене относятся кнопки `edit`/`del`.
        private sealed class EditorRowAdapter : BaseAdapter
        {
            // Цвет выбранной строки — тот же, что у дерева тегов (`NbtTreeAdapter.SelectedRowColor`):
            // тема приложения — `@android:style/Theme.DeviceDefault.Light` (манифест), стандартный
            // тёмный activated-фон нечитаем.
            private const string SelectedRowColor = "#D6E7F7";

            private readonly MainActivity _owner;
            private readonly List<string> _lines = new List<string> ();
            private int _selected = -1;

            public EditorRowAdapter (MainActivity owner)
            {
                _owner = owner;
            }

            public void SetLines (List<string> lines)
            {
                _lines.Clear ();
                if (lines != null)
                    _lines.AddRange (lines);

                NotifyDataSetChanged ();
            }

            public void SetSelected (int position)
            {
                _selected = position;
                NotifyDataSetChanged ();
            }

            public override int Count {
                get { return _lines.Count; }
            }

            public override long GetItemId (int position)
            {
                return position;
            }

            // Указатель живёт в C#-списке, Java-объект для `GetItem` не нужен (тот же приём, что у
            // `NbtTreeAdapter.GetItem`).
            public override Java.Lang.Object GetItem (int position)
            {
                return null;
            }

            public override View GetView (int position, View convertView, ViewGroup parent)
            {
                TextView view = convertView as TextView;

                if (view == null) {
                    view = new TextView (_owner);
                    view.SetTextSize (ComplexUnitType.Sp, 12f);
                    view.SetSingleLine (true);

                    // канон правила длиннее ширины экрана — обрезаем многоточием, отступ строки при
                    // этом остаётся частью текста (`RuleRowText`), поэтому вложенность видна всегда
                    view.Ellipsize = TruncateAt.End;
                }

                int pad = _owner.Dp (4);
                view.SetPadding (pad, pad, pad, pad);

                view.Text = (position >= 0 && position < _lines.Count) ? _lines[position] : "";

                // Фон обязан выставляться на КАЖДОЙ строке, включая сброс в Transparent: `convertView`
                // переиспользуется ListView, иначе подсветка «уезжает» на чужие строки при прокрутке
                // (та же ловушка §6, что с padding в `NbtTreeAdapter.GetView`).
                view.SetBackgroundColor ((position == _selected && _selected >= 0)
                    ? Color.ParseColor (SelectedRowColor)
                    : Color.Transparent);

                return view;
            }
        }

        // ---- фаза S9b-2: строка состояния панели в сводке ----

        // `rules: all(byte:Difficulty=2), search mode: name, del match: off, replacements: 0` — ЧЕТЫРЕ
        // значения, которые меняются тапами по панели и без реального поиска (`_searchSummary`
        // появляется только после запуска обхода), поэтому смоук сверяет переключение режима,
        // `Del match` и результат редактора правил именно по ней.
        private string SearchChromeText ()
        {
            return "rules: " + RulesSummaryForStatus ()
                   + ", search mode: " + CurrentSearchMode ()
                   + ", del match: " + (_deleteMatching ? "on" : "off")
                   + ", replacements: " + ReplacementCountForStatus ().ToString (System.Globalization.CultureInfo.InvariantCulture);
        }

        // Сегмент `rules:` берётся ТОЛЬКО из кэша `_rulesSummaryCache`: `NbtSearchLogic.FormatRules`
        // читает дерево правил, а оно принадлежит рабочему потоку (тред-контракт фазы S9b), так что
        // пересчитывать канон на UI-потоке нельзя. Кэш пишут `RulesetCore` и `CaptureActionState`.
        // `none` — «правил нет» (`_searchRules == null`); пустое правило показывается как канон
        // `all()`, потому что легаси-семантика `all()` истинна и это ДРУГОЙ набор, а не его отсутствие.
        private string RulesSummaryForStatus ()
        {
            return string.IsNullOrEmpty (_rulesSummaryCache) ? "none" : _rulesSummaryCache;
        }

        private int ReplacementCountForStatus ()
        {
            if (!_busy) {
                try {
                    _replacementCountCache = NbtSearchLogic.CountReplacementTags (_replacementRoot);
                } catch (Exception) {
                    // остаётся последнее валидное значение: статус не должен врать исключением
                }
            }

            return _replacementCountCache;
        }

        // ---- мелкая служба операций ----

        private NbtClipboardData ReadClipboardSafely ()
        {
            try {
                return NbtClipboardController.CopyFromClipboard ();
            } catch (Exception e) {
                NbtProbeLog.Failure ("clipboard", "read: " + e.GetType ().Name + ": " + e.Message);
                return null;
            }
        }

        // Модель не различает «отменено» и «отказ» (везде false) — источник разделения: хост форм,
        // который знает, закрыл ли пользователь диалог (cancel) или форма/модель отказали (fail).
        private string ClassifyFormFailure ()
        {
            return (_formHost != null && _formHost.LastOutcome == "cancel") ? "cancel" : "fail";
        }

        private string FormFailureReason ()
        {
            if (_formHost == null)
                return null;

            string error = _formHost.LastFormError;

            return string.IsNullOrEmpty (error) ? _formHost.LastOutcome : error;
        }

        // СПИСОК создаваемых типов и отбор по `DataNode.CanCreateTag` — в чистом
        // `NbtEditScript.CreatableTypes`/`HasCreatableType` (его же проверяет s8probe).

        // Имя созданного тега: у compound/файла — из DTO формы; у детей TAG_List имени нет
        // (`NodeName == null` у ordered-контейнера), поэтому берётся путь-имя (индекс). Если узел был
        // свёрнут, модель НЕ добавляет ребёнка в `Nodes` (`TagCompoundDataNode.AddTag`, report.md §6) —
        // тогда остаётся имя из формы.
        private string CreatedTagName (DataNode parent, int beforeCount)
        {
            try {
                int now = parent.Nodes.Count;

                if (now > beforeCount && beforeCount >= 0) {
                    // `DataNodeCollection` реализует IList<DataNode> с ЯВНЫМ индексатором (report.md §6),
                    // поэтому последний ребёнок берётся через приведение к интерфейсу.
                    IList<DataNode> kids = (IList<DataNode>) parent.Nodes;
                    DataNode added = kids[now - 1];

                    string name = (added != null) ? added.NodeName : null;

                    if (string.IsNullOrEmpty (name) && added != null)
                        name = added.NodePathName;

                    if (!string.IsNullOrEmpty (name))
                        return name;
                }
            } catch (Exception e) {
                NbtProbeLog.Failure (parent.NodePath, "created-name: " + e.GetType ().Name + ": " + e.Message);
            }

            string fromForm = (_formHost != null) ? _formHost.LastCreatedName : null;

            return string.IsNullOrEmpty (fromForm) ? "-" : fromForm;
        }

        private static string TagTypeNameOf (DataNode node)
        {
            TagDataNode tag = node as TagDataNode;

            if (tag != null && tag.Tag != null)
                return tag.Tag.GetTagType ().ToString ();

            return "-";
        }

        private static string NodeNameOf (DataNode node)
        {
            string name = (node != null) ? node.NodeName : null;

            return string.IsNullOrEmpty (name) ? "-" : name;
        }

        // `NodeDisplay` — легаси-свойство, зависящее от типа узла и от его раскрытия; для лога оно
        // опционально, поэтому исключение здесь не должно ронять операцию (report.md §6, пункт 9).
        // Реализация — в чистом `NbtEditLogic.SafeDisplay`, который заодно проверяется s8probe.
        private static string SafeDisplayOf (DataNode node)
        {
            return NbtEditLogic.SafeDisplay (node);
        }

        private static string NodePathOf (DataNode node)
        {
            return (node != null) ? node.NodePath : "*";
        }

        // ============================================================
        //  Отладочный вход `nbte-act` (фазы S8 + S9b)
        // ============================================================
        //
        // Синтаксис и разбор — в ЧИСТОМ `NbtEditScript` (его же проверяют headless-зонды s8probe и
        // s9probe): `NbtEditScript.Parse` / `TryParseTagType` / `FindByPath`. Здесь остаётся только
        // исполнение: те же ядра операций (`EditNodeCore`, `RenameNodeCore`, … и ядра S9b
        // `RulesetCore`/`SearchCore`/`ReplaceCore`/…), что и у кнопок панели/будущего UI, плюс режим
        // авто-ответа `AndroidFormHost.SetAutoReply` вместо показа диалогов.
        // `docPath` — путь, переданный в `OpenDocument`: во время скриптового прогона поля
        // `_document`/`_treeRoot` ещё НЕ заполнены (их выставит UI-продолжение ПОСЛЕ операций),
        // поэтому путь для `NBTE-SAVE` приходит из параметра, корень документа — это `root`,
        // тег-корень — это `tagsRoot` (`result.TagsRoot`), а снимок выбора — `selection` (его читает
        // UI-поток ДО входа в `Task.Run`).
        private string RunScriptedActions (DataNode root, string docPath, DataNode tagsRoot,
                                           DataNode selection, List<NbtEditScript.EditAction> actions)
        {
            ScriptScope scope = new ScriptScope ();
            scope.DocRoot = root;
            scope.DocPath = docPath;
            scope.TagsRoot = tagsRoot;
            scope.Selection = selection;

            int done = 0;
            int failed = 0;

            foreach (NbtEditScript.EditAction action in actions) {
                try {
                    if (RunScriptedAction (scope, action))
                        done++;
                    else
                        failed++;
                } catch (Exception e) {
                    failed++;
                    NbtProbeLog.Failure ("nbte-act " + action.Kind + " " + (action.Path ?? "-"),
                                         e.GetType ().Name + ": " + e.Message);
                }
            }

            if (_formHost != null)
                _formHost.ClearAutoReply ();

            return "nbte-act: выполнено " + done + ", отказов " + failed;
        }

        private bool RunScriptedAction (ScriptScope scope, NbtEditScript.EditAction action)
        {
            DataNode root = (scope != null) ? scope.DocRoot : null;
            string docPath = (scope != null) ? scope.DocPath : null;

            // ВИД ОПЕРАЦИИ ПРОВЕРЯЕТСЯ ПЕРВЫМ — ДО поиска узла. Иначе на опечатке в виде печаталось
            // `NBTE-FAIL nbte-act frobnicate error=node not found: -` (у неизвестной операции путь не
            // разобран), то есть диагноз описывал следствие, а не причину (поймано смоком S8, §6).
            if (!NbtEditScript.IsKnownKind (action.Kind)) {
                NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError (action.Kind));
                return false;
            }

            if (action.Kind == "save") {
                _formHost.ClearAutoReply ();
                ActionOutcome saved = SaveDocumentCore (root, docPath);

                return !saved.Failed;
            }

            // ФАЗА S9b: виды поиска/замены не ищут узел общим `FindByPath` — их `Path` это режим,
            // тип тега замены, имя замены или флаг. Внутри этих ядер поиск узла (для `replace:` и
            // `replaceall:`) выполняется тем же `NbtEditScript.FindByPath`, а диагноз уходит в
            // строку своего домена (NBTE-REPLACE / NBTE-REPLACEALL), а не в NBTE-FAIL.
            if (IsSearchKind (action.Kind)) {
                ActionOutcome search = RunSearchActionCore (scope, action);

                if (search.SelectNode != null)
                    _pendingSelection = search.SelectNode;

                return !search.Failed;
            }

            // ФАЗА S11a: `confirm:` и `setmodified:` — ядра своего домена, они НЕ ищут узел общим
            // путём: у `confirm:` второе поле — токен действия, у `setmodified:off` пути нет вовсе.
            // `touch:` — обычный узловой вид, он ищется ниже тем же `FindByPath`, что и `edit:`.
            if (IsConfirmKind (action.Kind)) {
                ActionOutcome asked = (action.Kind == "confirm")
                    ? ConfirmAskCore (scope, action.Path)
                    : SetModifiedCore (scope, action.Path, action.Value);

                return !asked.Failed;
            }

            // ФАЗА S11b: `selectadd/selectdel/selecttoggle/selectprimary/selectclear/deleteselected`
            // — ядра своего домена. Общий `FindByPath` к ним неприменим: у `selectclear` и
            // `deleteselected` пути нет вовсе, а путь четырёх остальных — это член НАБОРА выбора, а
            // не объект операции (диагноз `node not found:` описывал бы причину неверно). Разыменование
            // такого пути ядро делает само — ровно тем же `FindByPath`, но с правильным диагнозом.
            if (IsBatchKind (action.Kind)) {
                // подтверждение удаления в скриптовом режиме отвечает авто-режим (как и остальные
                // формы прогона): без `AutoReply` ядро пыталось бы показать окно из рабочего потока
                if (action.Kind == "deleteselected" && _formHost != null)
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());

                ActionOutcome batch = (action.Kind == "deleteselected")
                    ? DeleteSelectedCore (scope)
                    : SelectCore (scope, action.Kind, action.Path);

                return !batch.Failed;
            }

            DataNode node = FindNodeByPath (root, action.Path);

            if (node == null) {
                NbtProbeLog.Failure ("nbte-act " + action.Kind, "node not found: " + (action.Path ?? "-"));
                return false;
            }

            ActionOutcome outcome;

            switch (action.Kind) {
                case "edit":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply { Text = action.Value ?? "" });
                    outcome = EditNodeCore (node);
                    break;

                case "rename":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply { Text = action.Value ?? "" });
                    outcome = RenameNodeCore (node);
                    break;

                case "create": {
                        TagType type;
                        if (!NbtEditScript.TryParseTagType (action.Type, out type)) {
                            NbtProbeLog.Failure ("nbte-act create " + (action.Path ?? "-"),
                                                 "unknown tag type: " + (action.Type ?? "-"));
                            return false;
                        }

                        _formHost.SetAutoReply (new AndroidFormHost.AutoReply {
                            Text = action.Value ?? "",
                            Size = string.IsNullOrEmpty (action.Size) ? "0" : action.Size,
                            Type = type,
                            HasType = true,
                        });

                        outcome = CreateNodeCore (node);
                        break;
                    }

                case "delete":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = DeleteNodeCore (node);
                    break;

                case "copy":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = CopyNodeCore (node);
                    break;

                case "cut":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = CutNodeCore (node);
                    break;

                case "paste":
                    _formHost.SetAutoReply (new AndroidFormHost.AutoReply ());
                    outcome = PasteNodeCore (node);
                    break;

                case "moveup":
                case "movedown":
                    // ФАЗА S12a-2: ОБЫЧНЫЕ узловые виды — `action.Path` есть объект операции,
                    // поэтому общий диагноз `node not found:` выше корректен (в отличие от доменов
                    // S11a/S11b, где путь — член набора или токен). Форм нет: перемещение выполняет
                    // модель, `SetAutoReply` не нужен; направление берётся из вида
                    // (`moveup` → -1, `movedown` → +1, `NbtEditScript.MoveOffsetOf`).
                    outcome = MoveNodeCore (node, NbtEditScript.MoveOffsetOf (action.Kind));
                    break;

                case "clearlist":
                    // ФАЗА S12b-2: обычный узловой вид — путь и `node not found:` разбирает общий код
                    // над switch (как у moveup/movedown). Диалогов нет (окна подтверждения у очистки
                    // нет — AndroidFormHost не трогается), поэтому `SetAutoReply` не нужен.
                    outcome = ClearListCore (node);
                    break;

                // ФАЗА S13: вид `menu:` НЕ вводится — контекстное меню ТОЛЬКО интерактивно (кнопка
                // `Menu` панели действий, `DoMenu`/`MenuCore`/`ShowNodeMenuDialog`). Скриптового
                // входа у него нет: состав меню считается от ЖИВОГО состояния модели и выбора, а
                // действия пунктов — это обычные операции существующих видов whitelist
                // (`NbtEditScript.AllKinds` = 30 не менялся: `KnownKinds` — эталон s8probe).

                case "touch":
                    // фаза S11a: «правка в себя» — то же ядро `EditNodeCore`, значение берётся из
                    // самого узла (`NbtEditScript.EditValueText`), поэтому байты тега не меняются,
                    // а `IsModified` поднимается (записи на диск нет: `save:` в скрипте не было)
                    outcome = TouchNodeCore (node);
                    break;

                default:
                    // Сюда попасть нельзя: `IsKnownKind` выше проверяет ТОТ ЖЕ whitelist, что и
                    // case'ы ниже. Ветка оставлена как страховка на случай расхождения списков.
                    NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError (action.Kind));
                    return false;
            }

            return !outcome.Failed;
        }

        // Поиск узла — в чистом `NbtEditScript.FindByPath` (проверяется s8probe); здесь только
        // фиксация причины отказа в логе.
        private static DataNode FindNodeByPath (DataNode node, string path)
        {
            string error;
            DataNode found = NbtEditScript.FindByPath (node, path, out error);

            if (found == null && !string.IsNullOrEmpty (error))
                NbtProbeLog.Failure (node != null ? node.NodePath : "-", "find: " + error);

            return found;
        }

        private void SetSummary (string text)
        {
            if (_summary != null)
                _summary.Text = text ?? "";
        }

        // Текст вверху экрана: заметка о последнем действии + прогресс поиска + сводка открытого
        // документа + статус.
        private string BuildSummaryText ()
        {
            string status = StatusLine ();
            string head = string.IsNullOrEmpty (_openSummary) ? status : _openSummary + "\n" + status;

            // фаза S9b-2: отдельная строка СОСТОЯНИЯ ПАНЕЛИ ПОИСКА — канон набора правил (сегмент
            // `rules:`, добавлен фазой S9b-2b), текущий режим, флаг «удалять совпавшие» и число тегов
            // замен. Она нужна рядом с `_searchSummary`, потому что эти значения меняются тапами по
            // панели и БЕЗ реального запуска обхода (прогресс поиска появляется только после `Find`),
            // а смоук сверяет переключение режима, `Del match` и результат редактора правил по
            // `uiautomator dump`. Строка печатается, пока открыт документ либо панель видна.
            if (_treeRoot != null || SearchPanelVisible ())
                head = head + "\n" + SearchChromeText ();

            // ФАЗА S11b: отдельная строка СОСТОЯНИЯ ВЫБОРА — ровно `selected: <N>`, пока открыт
            // документ и список показывает дерево. Она НЕ в `_statusNote`: заметку затирает следующее
            // действие, а число выбранных тегов обязано оставаться видимым — по нему смоук сверяет
            // долгий тап (переключение), `selectclear`/выход из дерева (сброс до `selected: 0`) и то,
            // сколько тегов пакетное удаление просит подтвердить. Чтение — только размер набора;
            // обращений к модели здесь нет.
            if (_treeRoot != null && _treeMode)
                head = head + "\n" + "selected: " + _selection.Count;

            // фаза S9b: ОТДЕЛЬНАЯ строка прогресса поиска (`search <mode> '<query>': <N> matches,
            // cursor <path>`). В `_statusNote` её держать нельзя: заметка перезаписывается следующим
            // действием (в скриптовом прогоне её вообще затирает итог `nbte-act: выполнено …`), а
            // прогресс поиска обязан оставаться видимым — по нему смоук сверяет поиск по
            // `uiautomator dump`.
            if (!string.IsNullOrEmpty (_searchSummary))
                head = head + "\n" + _searchSummary;

            if (!string.IsNullOrEmpty (_statusNote))
                head = _statusNote + "\n" + head;

            return head;
        }

        // Все форматы logcat-строк (NBTE-OPEN / NBTE-REGION / NBTE-LIST / NBTE-FAIL / NBTE-TREE /
        // NBTE-EXPAND / NBTE-COLLAPSE и новые S8-форматы SELECT/EDIT/RENAME/CREATE/DELETE/CLIP/SAVE)
        // — в NbtProbeLog.cs.
        private string StatusLine ()
        {
            bool granted = HasAllFilesAccess ();
            _lastManaged = granted;

            // Индикатор несохранённых изменений (ТЗ фазы S8 п.4): `*`, пока корневой узел открытого
            // документа `IsModified`. Флаг — чистое свойство модели без IO.
            DataNode doc = DocumentNode ();
            bool modified = false;

            try {
                modified = (doc != null) && doc.IsModified;
            } catch (Exception) {
                modified = false;
            }

            return "all-files access: " + (granted ? "GRANTED" : "MISSING — open 'Storage access' and allow, or `adb shell appops set " + PackageName + " MANAGE_EXTERNAL_STORAGE allow`") +
                   "\nstart directory: " + ResolveStartDirectory () +
                   (modified ? "  * unsaved changes" : "");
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
