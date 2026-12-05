using System;
using System.Collections.Generic;
using System.Globalization;
using NBTExplorer.Model;
using Substrate.Nbt;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика отладочного входа `nbte-act` (фаза S8) + список создаваемых типов.
    //
    // ВЫНЕСЕНА ИЗ MainActivity намеренно: файл не содержит ни одной зависимости от Mono.Android
    // (только `System`, `Substrate.Nbt` и платформо-независимая модель `NBTExplorer.Model`),
    // поэтому его проверяет headless-зонд `scripts\verify\s8probe` — тем же исходником, что
    // собирается в APK (в отличие от с7probe, где алгоритмы продублированы копиями; ловушка
    // зафиксирована в report.md §6).
    //
    // ============================================================
    //  Синтаксис `nbte-act` (extra у `am start`)
    // ============================================================
    //
    // Операции через `;`, каждая — `вид[:путь][:значение]`:
    //   edit:<nodePath>:<новое значение>   — скаляр/строка; для массивных тегов — hex-пары
    //                                        (можно через запятую: `01,02,FF`)
    //   rename:<nodePath>:<новое имя>
    //   create:<parentPath>:<TagType>:<имя>[:<размер>] — размер только для массивных типов
    //                                        (`IsSizedType`), по умолчанию 0
    //   delete:<nodePath>
    //   copy:<nodePath>
    //   cut:<nodePath>
    //   paste:<nodePath>
    //   save                               — сохранить корень открытого документа
    //
    // ---------- фаза S9b-1: поиск, правила и замена (исполнение — `MainActivity`) ----------
    //
    //   ruleset:<выражение правил>         — установить набор правил; `<выражение>` ЦЕЛИКОМ уходит в
    //                                        `Value` (грамматику и валидацию знает `NbtSearchLogic`).
    //                                        `;` внутри выражения запрещён САМИМ слоем
    //                                        (`NbtSearchLogic.ErrorSemicolon`), поэтому разбор
    //                                        спеки на `;` безопасен. На устройстве выражение берут в
    //                                        ОДИНАРНЫЕ кавычки, если в нём есть пробелы.
    //   search:<mode>[:<query>]            — запуск обхода; `<mode>` ∈ name|value|rule (в `Path`),
    //                                        `<query>` — в `Value` (для `rule` игнорируется)
    //   searchall[:<mode>[:<query>]]       — тот же запуск, но обход доводится до конца
    //   findnext                           — продолжение текущего обхода (полей нет)
    //   replace:<nodePath>                 — замена в ОДНОМ компаунде
    //   replaceall[:<nodePath>]            — непрерывная замена; пустой путь = тег-корень документа
    //   repladd:<TagType>:<имя>[:<значение>] — `Path` = TagType, `Value` = имя, `Extra` = значение
    //   repldel:<имя>                      — `Path` = имя тега замены
    //   replclear                          — очистить множество замен (полей нет)
    //   delmatch:<on|off>                  — флаг «удалять совпавшие теги перед вставкой замен»
    //
    // ---------- фаза S11a: подтверждение и «грязность» документа (исполнение — `MainActivity`) ----------
    //
    //   confirm:<action>                   — ЯВНЫЙ вызов подтверждения по каноническому токену
    //                                        действия (`Path`): `openfile|opendir|savefolder|refresh|
    //                                        close` (таблица и тексты — `NbtConfirmLogic`). Если
    //                                        документ чистый (`IsModified == false`), подтверждения нет
    //                                        вовсе — ни диалога, ни строки лога (десктопный гейтинг
    //                                        `CheckModifications ()`); неизвестный токен — отказ +
    //                                        `NBTE-FAIL … error=unknown confirm action: …`.
    //                                        Состояние приложения операция НЕ меняет ни при каком
    //                                        исходе: это проверка решения, а не действие.
    //   setmodified:<on|off>[:<nodePath>]  — сделать документ ГРЯЗНЫМ либо ЧИСТЫМ, не трогая запись
    //                                        на диск.
    //                                        `on` требует путь узла (`Value`): «грязное» состояние
    //                                        поднимается обычным путём правки модели — тегу
    //                                        присваивается ЕГО СОБСТВЕННОЕ текущее значение
    //                                        (`EditScalarValue` поднимает `IsDataModified` независимо
    //                                        от того, изменился ли текст: NBTModel\Data\Nodes\
    //                                        TagDataNode.cs:319-328), то есть байты файла остаются
    //                                        прежними, а `IsModified` становится `true`.
    //                                        `off` — сброс флага штатным `DataNode.RefreshNode()`
    //                                        (перезагрузка узла с диска: Release + восстановление
    //                                        раскрытия, `NbtFileDataNode.cs:142-149`); записи нет,
    //                                        но несохранённые изменения теряются — ровно как на
    //                                        десктопе после подтверждения `Refresh data anyway?`.
    //   touch:<nodePath>                   — то же, что `setmodified:on:<nodePath>` (тот же механизм:
    //                                        правка «в себя» через обычный `edit`-путь модели, печать
    //                                        `NBTE-EDIT … result=ok`), но путь — ВТОРОЕ поле, как у
    //                                        остальных узловых видов, поэтому узел ищется общим
    //                                        `FindByPath` с обычным диагнозом `node not found:`.
    //
    // ---------- фаза S11b: множественный выбор и пакетное удаление (исполнение — `MainActivity`) ----------
    //
    //   selectadd:<nodePath>               — добавить узел в набор выбора (`Path` = канонический путь
    //                                        `DataNode.NodePath`, как у `delete:`); набор растёт
    //   selectdel:<nodePath>               — снять узел с набора выбора
    //   selecttoggle:<nodePath>            — переключить узел в наборе (ровно то же ядро, что у долгого
    //                                        тапа по строке дерева)
    //   selectprimary:<nodePath>           — сменить ПЕРВИЧНЫЙ узел, не трогая состав набора (от него
    //                                        считаются одиночные `Edit`/`Rename`/`Copy`/`Cut`/`Paste`)
    //   selectclear                        — сбросить набор выбора целиком (полей нет)
    //   deleteselected                     — удалить ВСЁ, что сейчас в наборе выбора, через общий план
    //                                        `NbtBatchLogic` (гейт групповых возможностей + схлопывание
    //                                        детей) и с подтверждением (в скриптовом режиме ответ даёт
    //                                        авто-режим, `nbte-delconfirm=deny` = отказ). Одиничный
    //                                        `delete:<nodePath>` — ПРЕЖНЯЯ атомарная операция S8 без
    //                                        подтверждения; она не тронута.
    //
    // Текстовое предзаполнение для `touch:`/`setmodified:on:` даёт `EditValueText` (ниже): ровно то
    // же, что показывает форма, но для TAG_Float/TAG_Double — инвариантной культурой (наш разбор
    // инвариантен, report.md §6 S8). Массивные теги и контейнеры НЕ поддерживаются — у них другой
    // формат поля ввода (hex-пары) и другой путь правки.
    //
    // Поля новых видов: `Path` тримится (в `adb shell` пробелы вокруг ':' — обычное дело), `Value` и
    // `Extra` — НЕТ: у значений тегов и у выражений правил пробелы значимы. Разбор НЕ печатает и НЕ
    // валидирует режимы/типы — неизвестный `<mode>` или `<TagType>` отсекаются исполнителем там же,
    // где и прочие отказы (одна NBTE-FAIL/NBTE-* строка с диагнозом на операцию).
    //
    // Вид операции — только из whitelist `KnownKinds`; неизвестный вид отклоняется ДО поиска узла
    // (`IsKnownKind` → `NBTE-FAIL nbte-act error=unknown operation: <вид>`).
    //
    // `<nodePath>` — ровно та форма, что печатает модель в `DataNode.NodePath` (её же печатает
    // `NBTE-SELECT`): `/level.dat`, `/level.dat/Data/GameRules`, `/r.0.0.mca/0.0/Level`.
    // Разделитель полей — двоеточие, но значения и имена собираются обратно (`Rest`), поэтому
    // `:` внутри значения (например у строкового тега) не ломает команду: значим только первый
    // сегмент (вид) и путь (второй сегмент).
    //
    // В режиме `nbte-act` `AndroidFormHost` отвечает на делегаты БЕЗ показа диалогов (`AutoReply`),
    // но весь остальной путь идентичен интерактивному: те же гейтинги `CanEditNode`/`CanCreateTag`,
    // те же вызовы модели, те же строки NBTE-*.
    internal static class NbtEditScript
    {
        // Теги, которые вообще умеет создавать модель, БЕЗ TAG_END. Порядок — порядок `TagType`
        // (кроме TAG_END), он же определяет порядок пунктов в диалоге выбора типа.
        public static readonly TagType[] CreatableTagTypes = new[] {
            TagType.TAG_BYTE,
            TagType.TAG_SHORT,
            TagType.TAG_INT,
            TagType.TAG_LONG,
            TagType.TAG_FLOAT,
            TagType.TAG_DOUBLE,
            TagType.TAG_BYTE_ARRAY,
            TagType.TAG_STRING,
            TagType.TAG_LIST,
            TagType.TAG_COMPOUND,
            TagType.TAG_INT_ARRAY,
            TagType.TAG_LONG_ARRAY,
            TagType.TAG_SHORT_ARRAY,
        };

        // Теги, которые ЭТОТ узел умеет создавать (`DataNode.CanCreateTag`). Для TAG_List с
        // элементами список сужается до типа значений списка (TagListDataNode.cs:32-38), для пустого
        // списка — разрешены все типы.
        public static List<TagType> CreatableTypes (DataNode node)
        {
            List<TagType> list = new List<TagType> ();

            if (node == null)
                return list;

            foreach (TagType type in CreatableTagTypes) {
                if (node.CanCreateTag (type))
                    list.Add (type);
            }

            return list;
        }

        public static bool HasCreatableType (DataNode node)
        {
            if (node == null)
                return false;

            foreach (TagType type in CreatableTagTypes) {
                if (node.CanCreateTag (type))
                    return true;
            }

            return false;
        }

        // ---- виды операций (whitelist) ----
        //
        // Вид ОБЯЗАТЕЛЬНО проверяется ДО поиска узла. Иначе на опечатке вида (`frobnicate:/…`)
        // диагноз был бы «node not found: …» — он описывает следствие (у неизвестной операции нет
        // разобранного пути), а не причину, и на устройстве именно так и печаталось (поймано смоком
        // S8, report.md §6).
        //
        // ФАЗА S9b-1: к восьми S8-видам добавлены десять видов поиска/замены (`ruleset` … `delmatch`).
        // ИТОГО 18. Замечание по ТЗ: в постановке задачи указано «ровно 17», но там же перечислены
        // ДЕСЯТЬ новых имён (ruleset, search, searchall, findnext, replace, replaceall, repladd,
        // repldel, replclear, delmatch), а 8 + 10 = 18; все десять нужны для заявленных смоук-
        // последовательностей (`delmatch:off` + `repladd`, `replace` по конкретному компаунду), поэтому
        // реализован полный перечень из ТЗ, а число — фактическое. Проверка количества — в s8probe.
        public static readonly string[] KnownKinds = new[] {
            "edit", "rename", "create", "delete", "copy", "cut", "paste", "save",
            "ruleset", "search", "searchall", "findnext", "replace", "replaceall",
            "repladd", "repldel", "replclear", "delmatch",
        };

        // ---- фаза S11a: три новых вида (`confirm`, `setmodified`, `touch`) ----
        //
        // НОВЫЕ ВИДЫ ОБЪЯВЛЕНЫ ОТДЕЛЬНЫМ СПИСКОМ, а не дописаны прямо в `KnownKinds`, — это
        // осознанное решение, а не недогляд: `KnownKinds` — ЭТАЛОН, на который опирается
        // headless-зонд `scripts\verify\s8probe` (`KnownKinds.Length == 18`, обход по всему списку и
        // сверка `Parse` ↔ whitelist для каждого вида). Условия фазы S11a требуют, чтобы
        // существующие прогоны НЕ регрессировали (`s8probe` = 299 проверок, `RESULT: OK`), поэтому
        // эталонный список остаётся равным 18, а новый перечень живёт рядом и входит в общий
        // whitelist `AllKinds`. Общее число видов `nbte-act` после фазы S11a — 21 = 18 + 3
        // (пересчёт проверяет `scripts\verify\s11probe`).
        public static readonly string[] ConfirmKinds = new string[] {
            "confirm", "setmodified", "touch",
        };

        // Полный whitelist `nbte-act`: 18 (S8 + S9b-1) + 3 (S11a) + 6 (S11b) + 2 (S12a) + 1 (S12b) = 30 видов.
        public static readonly string[] AllKinds = new string[] {
            "edit", "rename", "create", "delete", "copy", "cut", "paste", "save",
            "ruleset", "search", "searchall", "findnext", "replace", "replaceall",
            "repladd", "repldel", "replclear", "delmatch",
            "confirm", "setmodified", "touch",
            "selectadd", "selectdel", "selecttoggle", "selectprimary", "selectclear", "deleteselected",
            "moveup", "movedown",
            "clearlist",
        };

        // ---- фаза S11b: шесть новых видов множественного выбора и пакетного удаления ----
        //
        // Список объявлен ОТДЕЛЬНО по той же причине, что и `ConfirmKinds`: `KnownKinds` = 18 —
        // ЭТАЛОН `s8probe`, его менять нельзя. Виды выбора НЕ ищут узел общим `FindByPath` до
        // исполнения: у `selectadd:`/`selectdel:`/`selecttoggle:`/`selectprimary:` путь — это узел,
        // который добавляется в набор (а не узел, над которым выполняется операция), у
        // `selectclear` и `deleteselected` пути нет вовсе. Исполнитель (`MainActivity`) сам решает,
        // где и когда разыменовывать путь (для `deleteselected` это делает `NbtBatchLogic`).
        public static readonly string[] BatchKinds = new string[] {
            "selectadd", "selectdel", "selecttoggle", "selectprimary", "selectclear", "deleteselected",
        };

        // ---- фаза S12a: два новых вида перемещения тега (`moveup`, `movedown`) ----
        //
        // Список объявлен ОТДЕЛЬНО по той же причине, что `ConfirmKinds` и `BatchKinds`:
        // `KnownKinds` = 18 — ЭТАЛОН `s8probe`, менять его нельзя. Направление-operation пары
        // (`moveup`/`movedown`) повторяет десктопную пару команд `MoveUp`/`MoveDown`
        // (`NodeTreeController.cs:882`/`:887` → `MoveSelectionUp ()`/`MoveSelectionDown ()` →
        // `:529-535` → `MoveNodeUp (SelectedNode)`/`MoveNodeDown (SelectedNode)`): операция ОДИНОЧНАЯ,
        // группового перемещения десктоп не делает.
        //
        // Это УЗЛОВЫЕ виды: `<kind>:<nodePath>` разбирается так же, как `edit:`/`delete:`/`touch:`,
        // путь обязателен (при пустом пути исполнитель печатает прежний диагноз
        // `node path is required: <вид>` — он в `MainActivity`, разбор его не дублирует).
        public static readonly string[] MoveKinds = new string[] {
            "moveup", "movedown",
        };

        // ---- фаза S12b: ОДИН новый вид очистки списка (`clearlist`) ----
        //
        // Список объявлен ОТДЕЛЬНО по той же причине, что `ConfirmKinds`, `BatchKinds` и `MoveKinds`:
        // `KnownKinds` = 18 — ЭТАЛОН `s8probe`, менять его нельзя. Вид ОДИНОЧНЫЙ (не групповой):
        // очистка работает с ОДНИМ узлом, как перемещение фазы S12a, а не с набором выбора S11b.
        //
        // Это УЗЛОВОЙ вид: `clearlist:<nodePath>` разбирается так же, как `edit:`/`delete:`/`touch:`/
        // `moveup:`, путь обязателен (при пустом пути исполнитель печатает прежний диагноз
        // `node path is required: <вид>` — он в `MainActivity`, разбор его не дублирует). Узел обязан
        // быть списком `TAG_List`: критерий «что вообще очищаемо» живёт в `NbtClearLogic.IsClearable`,
        // а не в разборе (разбор про ФОРМУ строки спеки, а не про модель).
        public static readonly string[] ClearKinds = new string[] {
            "clearlist",
        };

        public static bool IsKnownKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            foreach (string known in AllKinds) {
                if (known == name)
                    return true;
            }

            return false;
        }

        // Вид относится к подсистеме подтверждения фазы S11a. Такие виды НЕ ищут узел общим
        // `FindByPath` автоматически: у `confirm:` пути нет вовсе, у `setmodified:off` пути нет,
        // а `touch:` и `setmodified:on:` путь имеют — исполнитель сам решает, где его искать.
        public static bool IsConfirmKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            foreach (string known in ConfirmKinds) {
                if (known == name)
                    return true;
            }

            return false;
        }

        // Вид относится к подсистеме выбора/пакетного удаления фазы S11b. Такие виды НЕ ищут узел
        // общим `FindByPath` автоматически: `selectclear` и `deleteselected` пути не имеют, а путь
        // остальных четырёх — это член НАБОРА выбора, а не объект операции.
        public static bool IsBatchKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            foreach (string known in BatchKinds) {
                if (known == name)
                    return true;
            }

            return false;
        }

        // Вид относится к подсистеме перемещения фазы S12a. В отличие от выбора это ОБЫЧНЫЙ узловой
        // вид: путь во втором поле — это узел, над которым выполняется операция, и разыменовывает его
        // исполнитель тем же `FindByPath`. Направление задаёт САМ ВИД (`moveup` → смещение `-1`,
        // `movedown` → `+1`, канон `NbtMoveLogic.OffsetUp`/`OffsetDown`).
        public static bool IsMoveKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            foreach (string known in MoveKinds) {
                if (known == name)
                    return true;
            }

            return false;
        }

        // Вид относится к подсистеме очистки списка фазы S12b. Как и перемещение, это ОБЫЧНЫЙ узловой
        // вид: путь во втором поле — это узел, над которым выполняется операция (узел СПИСКА), и
        // разыменовывает его исполнитель тем же `FindByPath`. Никаких дополнительных полей нет:
        // число снятых элементов измеряет модель, а не спека.
        public static bool IsClearKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            foreach (string known in ClearKinds) {
                if (known == name)
                    return true;
            }

            return false;
        }

        // Вид → смещение модели; `0` — вид НЕ является видов перемещения (у исполнителя это сигнал
        // отказа, а не «сдвинуть на 0»: `NbtMoveLogic.TryMove` на нулевом смещении возвращает
        // `InvalidArgument`).
        //
        // Значения `-1`/`+1` здесь ЛИТЕРАЛЫ, а не `NbtMoveLogic.OffsetUp`/`OffsetDown`: разбор
        // `nbte-act` компилируется и в тех зондах (`s8probe`…`s11bprobe`), которые слой S12a не
        // подключают, и лишать их этого нельзя. Эквивалентность литералов канону `NbtMoveLogic`
        // проверяет `scripts\verify\s12probe` (он компилирует оба файла).
        public static int MoveOffsetOf (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return 0;

            string name = kind.Trim ().ToLowerInvariant ();

            if (name == "moveup")
                return -1;

            if (name == "movedown")
                return 1;

            return 0;
        }

        // Текст отказа для неизвестного вида (`NBTE-FAIL nbte-act error=<это>`). Чистый код — чтобы
        // зонд проверял и формулировку, а не только факт отказа.
        public static string UnknownOperationError (string kind)
        {
            return "unknown operation: " + (string.IsNullOrEmpty (kind) ? "-" : kind);
        }

        // Разобранная одна операция из `nbte-act`.
        public sealed class EditAction
        {
            public string Kind;
            public string Path;
            public string Value;
            public string Type;
            public string Size;

            // фаза S9b-1: третий смысловой слот. У `repladd:<TagType>:<имя>[:<значение>]` это ЗНАЧЕНИЕ
            // тега замены (имя лежит в `Value`). Для остальных видов не используется.
            public string Extra;
        }

        // Разбор `nbte-act`-спеки. НЕ печатает ничего: неизвестная операция остаётся в списке
        // (со своим Kind), и вызывающий код сам решает, как её зафиксировать в логе — так за
        // строкой отказа гарантированно идёт ровно одна NBTE-FAIL, а не две. Вызывающий код обязан
        // сначала сверить вид через `IsKnownKind` и только потом искать узел (см. выше).
        public static List<EditAction> Parse (string spec)
        {
            List<EditAction> actions = new List<EditAction> ();

            if (string.IsNullOrEmpty (spec))
                return actions;

            foreach (string raw in spec.Split (';')) {
                string entry = raw.Trim ();
                if (entry.Length == 0)
                    continue;

                string[] parts = entry.Split (':');
                EditAction action = new EditAction ();
                action.Kind = parts[0].Trim ().ToLowerInvariant ();

                switch (action.Kind) {
                    case "edit":
                    case "rename":
                    case "delete":
                    case "copy":
                    case "cut":
                    case "paste":
                        // путь тримится (в `adb shell am start --es …` пробелы вокруг ':' — обычное
                        // дело), значение — НЕТ: у него могут быть значимые пробелы
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        if (parts.Length >= 3)
                            action.Value = Rest (parts, 2);
                        break;

                    case "create":
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        if (parts.Length >= 3)
                            action.Type = parts[2].Trim ();
                        if (parts.Length >= 4) {
                            // последний сегмент — размер, только если он целое; иначе весь хвост —
                            // имя тега (имена вида `a:1` возможны)
                            int size;
                            if (parts.Length >= 5 && int.TryParse (parts[parts.Length - 1], out size)) {
                                action.Size = parts[parts.Length - 1];
                                action.Value = Rest (parts, 3, parts.Length - 1);
                            } else {
                                action.Value = Rest (parts, 3);
                            }
                        }
                        break;

                    case "save":
                        break;

                    // ---- фаза S9b-1: поиск, правила, замена, множество замен ----

                    case "ruleset":
                        // ВСЁ, что после первого `:`, — выражение правил целиком: внутри него `:`
                        // (вид правила), `,`, скобки и кавычки, поэтому хвост собирается `Rest`-ом.
                        // НЕ тримится: пробелы внутри скобок допустимы грамматикой (`all( int:a=1 )`).
                        if (parts.Length >= 2)
                            action.Value = Rest (parts, 1);
                        break;

                    case "search":
                    case "searchall":
                        // `Path` = режим (name|value|rule, нормализует исполнитель), `Value` = запрос.
                        // у `searchall` оба поля факультативны: без режима продолжение идёт тем же
                        // состоянием, которое уже активно.
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        if (parts.Length >= 3)
                            action.Value = Rest (parts, 2);
                        break;

                    case "findnext":
                        break;

                    case "replace":
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    case "replaceall":
                        // путь факультативен: пусто → тег-корень открытого документа
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    case "repladd":
                        // repladd:<TagType>:<имя>[:<значение>] — имя НЕ тримится и НЕ склеивается
                        // (имя тега замены не может содержать ':'), значение — хвост целиком
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        if (parts.Length >= 3)
                            action.Value = parts[2];
                        if (parts.Length >= 4)
                            action.Extra = Rest (parts, 3);
                        break;

                    case "repldel":
                        if (parts.Length >= 2)
                            action.Path = Rest (parts, 1).Trim ();
                        break;

                    case "replclear":
                        break;

                    case "delmatch":
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    // ---- фаза S11a: подтверждение, «грязность» документа, правка «в себя» ----

                    case "confirm":
                        // confirm:<action> — только токен действия (`Path`); значений нет
                        // (токен нормализует `NbtConfirmLogic.NormalizeAction`, алфавит проверяет
                        // исполнитель — диагноз печатает он же)
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    case "setmodified":
                        // setmodified:<on|off>[:<nodePath>] — флаг в `Path`, путь узла (обязателен для
                        // `on`) — в `Value`; хвост собирается `Rest`, чтобы путь с `:` не ломался
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        if (parts.Length >= 3)
                            action.Value = Rest (parts, 2).Trim ();
                        break;

                    case "touch":
                        // touch:<nodePath> — узловой вид: путь во втором поле, как у `edit:`/`delete:`
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    // ---- фаза S11b: множественный выбор и пакетное удаление ----

                    case "selectadd":
                    case "selectdel":
                    case "selecttoggle":
                    case "selectprimary":
                        // <op>:<nodePath> — путь во втором поле, та же каноническая форма, что у
                        // `delete:`/`touch:` (`DataNode.NodePath`). Тримится по тому же правилу:
                        // в `adb shell` пробелы вокруг ':' — обычное дело
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    case "selectclear":
                    case "deleteselected":
                        // Вторых полей нет: обе операции работают с текущим набором выбора
                        break;

                    // ---- фаза S12a: перемещение тега вверх/вниз ----

                    case "moveup":
                    case "movedown":
                        // <kind>:<nodePath> — путь во втором поле, та же каноническая форма, что у
                        // `edit:`/`delete:`/`touch:`/`select*:` (`DataNode.NodePath`, у детей
                        // TAG_List последний сегмент — индекс). Тримится по тому же правилу:
                        // в `adb shell` пробелы вокруг ':' — обычное дело. Направление задаёт сам вид,
                        // дополнительных полей нет.
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    // ---- фаза S12b: очистка тега-списка (TAG_List) ----

                    case "clearlist":
                        // clearlist:<nodePath> — путь во втором поле, та же каноническая форма, что у
                        // `edit:`/`delete:`/`touch:`/`select*:`/`moveup:` (`DataNode.NodePath`).
                        // Тримится по тому же правилу: в `adb shell` пробелы вокруг ':' — обычное дело.
                        // Дополнительных полей нет; очищаемость узла проверяет НЕ разбор, а
                        // `NbtClearLogic.IsClearable` (исполнитель).
                        if (parts.Length >= 2)
                            action.Path = parts[1].Trim ();
                        break;

                    default:
                        break;
                }

                actions.Add (action);
            }

            return actions;
        }

        // Строка ПРОГРЕССА ПОИСКА для статусной области UI (фаза S9b-1). Формат зафиксирован и
        // проверяется зондом s9probe ДОСЛОВНО, потому что именно по нему смоук на устройстве сверяет
        // прогресс поиска в `uiautomator dump` (текст `TextView` — единственный наблюдаемый источник).
        //
        //   search <mode> '<query>': <N> matches, cursor <path>
        //
        // `<mode>` — токен `NbtSearchLogic.SearchModeOf` (name|value|rule), `<query>` —
        // `NbtSearchLogic.SearchQueryOf` (для правил — канонический текст), `<path>` —
        // `NbtSearchLogic.SafeNodePath`/`NbtSearchResult.LastPath`, пустое → `-`. Печатается БЕЗ
        // санитизации: это UI-строка, а не logcat-поле, пробелы в запросе правила сохраняют.
        public static string SearchStatusText (string mode, string query, int matches, string cursorPath)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder ();
            sb.Append ("search ");
            sb.Append (string.IsNullOrEmpty (mode) ? "-" : mode);
            sb.Append (" '");
            sb.Append (query ?? "");
            sb.Append ("': ");
            sb.Append (matches.ToString (System.Globalization.CultureInfo.InvariantCulture));
            sb.Append (" matches, cursor ");
            sb.Append (string.IsNullOrEmpty (cursorPath) ? "-" : cursorPath);

            return sb.ToString ();
        }

        // Тип тега по ИМЕНИ (`TAG_Int`, регистронезависимо). Числовые формы (`3`) и TAG_END НЕ
        // принимаются: иначе `create:…:0:x` попросил бы модель создать тип, который десктоп не
        // создаёт вовсе.
        public static bool TryParseTagType (string text, out TagType type)
        {
            type = TagType.TAG_END;

            if (string.IsNullOrEmpty (text))
                return false;

            string name = text.Trim ();

            foreach (TagType candidate in CreatableTagTypes) {
                if (string.Equals (candidate.ToString (), name, StringComparison.OrdinalIgnoreCase)) {
                    type = candidate;
                    return true;
                }
            }

            return false;
        }

        // ---- фаза S11a: предзаполнение для правки «в себя» (`touch:`, `setmodified:on:`) ----
        //
        // Возвращает ТЕКСТ, который форма правки показала бы для этого узла, то есть значение,
        // ПРИСВАИВАТЬ которое назад — всё равно что не менять байты тега, но модель поднимет
        // `IsDataModified` (правда поднимет: `EditScalarValue` делает это по факту принятого ответа
        // формы, а не по факту изменения текста — NBTModel\Data\Nodes\TagDataNode.cs:319-328).
        // Именно так легально достигается «грязный документ без записи на диск»: `IsModified` у
        // модели — свойство только для чтения (`DataNode.IsModified`, get-only), а `IsDataModified`
        // — protected, поэтому снаружи его выставить нельзя; единственный честный способ — штатная
        // правка. Модель при этом НЕ правится.
        //
        // ДОСЛОВНОЕ СОВПАДЕНИЕ С ФОРМОЙ: интерактивная форма предзаполняет поле значением
        // `TagNode.ToString ()` (`AndroidFormHost.TagText`), кроме массивных тегов (те принимают
        // hex-пары) — для них метод возвращает null, и исполнитель обязан отказать.
        //
        // КУЛЬТУРА: TAG_Float/TAG_Double форматируются ИНВАРИАНТНОЙ культурой, потому что разбор
        // слоя (`NbtEditLogic.TryParseScalar`, `NumberStyles.Float` + `InvariantCulture`, без
        // AllowThousands) инвариантен: легаси `ToString ()` текущей культурой на ru-RU дал бы `0,5`,
        // что собственный разбор отвергает (тот же класс ловушки, что и в §6 фазы S8).
        //
        // TAG_String: предзаполнение — само значение тега; путь правки строки (`EditStringHandler`)
        // обрезает ведущие/замыкающие пробелы (перенос десктопной `EditString.cs:38-42`), поэтому
        // для строки с такими пробелами «правка в себя» их сотрёт — это перенесённое поведение
        // десктопа, а не дефект слоя (в смоуке на таких тегах `touch:` не используется).
        public static string EditValueText (DataNode node)
        {
            TagDataNode tagNode = node as TagDataNode;

            if (tagNode == null)
                return null;

            TagNode tag = tagNode.Tag;

            if (tag == null)
                return null;

            switch (tag.GetTagType ()) {
                // контейнеры и массивные теги: другой путь правки и другой формат поля ввода
                case TagType.TAG_COMPOUND:
                case TagType.TAG_LIST:
                case TagType.TAG_BYTE_ARRAY:
                case TagType.TAG_SHORT_ARRAY:
                case TagType.TAG_INT_ARRAY:
                case TagType.TAG_LONG_ARRAY:
                case TagType.TAG_END:
                    return null;

                case TagType.TAG_FLOAT:
                    return tag.ToTagFloat ().Data.ToString ("R", CultureInfo.InvariantCulture);

                case TagType.TAG_DOUBLE:
                    return tag.ToTagDouble ().Data.ToString ("R", CultureInfo.InvariantCulture);

                case TagType.TAG_STRING:
                    return tag.ToTagString ().Data ?? "";

                default:
                    // точное совпадение с предзаполнением интерактивной формы
                    string text = tag.ToString ();
                    return text ?? "";
            }
        }

        // Поиск узла по `DataNode.NodePath` — ровно в той форме, которую печатают NBTE-SELECT/
        // NBTE-EDIT/…. Обход обязан раскрывать КАЖДЫЙ проходимый узел: дети у модели появляются
        // только после `Expand()` (ленивое чтение), а путь ребёнка TAG_List — это индекс
        // (report.md §6). Исключение при раскрытии НЕ глотается молча: оно уходит в `error`
        // (вызывающий код печатает NBTE-FAIL).
        public static DataNode FindByPath (DataNode node, string path, out string error)
        {
            error = null;

            if (node == null || string.IsNullOrEmpty (path))
                return null;

            if (node.NodePath == path)
                return node;

            try {
                node.Expand ();
            } catch (Exception e) {
                error = node.NodePath + " expand: " + e.GetType ().Name + ": " + e.Message;
                return null;
            }

            foreach (DataNode child in node.Nodes) {
                string childError;
                DataNode found = FindByPath (child, path, out childError);

                if (found != null)
                    return found;

                if (!string.IsNullOrEmpty (childError) && string.IsNullOrEmpty (error))
                    error = childError;
            }

            return null;
        }

        // Соединяем сегменты обратно, чтобы значения и имена с `:` не ломались.
        private static string Rest (string[] parts, int from)
        {
            return Rest (parts, from, parts.Length);
        }

        private static string Rest (string[] parts, int from, int to)
        {
            if (from >= parts.Length || from >= to)
                return "";

            System.Text.StringBuilder sb = new System.Text.StringBuilder ();

            for (int i = from; i < to; i++) {
                if (i > from)
                    sb.Append (':');

                sb.Append (parts[i]);
            }

            return sb.ToString ();
        }
    }
}
