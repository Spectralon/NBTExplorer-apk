using System;
using System.Collections.Generic;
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

        public static bool IsKnownKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            foreach (string known in KnownKinds) {
                if (known == name)
                    return true;
            }

            return false;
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
