using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // Машинночитаемый лог для смоук-тестов через `adb logcat -s NBTExplorer`.
    //
    // Форматы строк зафиксированы задачей S6 и менять их нельзя:
    //   NBTE-OPEN <путь> node=<тип узла> rootChildren=<N>
    //   NBTE-REGION <путь> chunks=<N>
    //   NBTE-LIST <каталог> dirs=<N> files=<N>   (навигация браузера файлов)
    //   NBTE-FAIL <путь> error=<текст>           (негативные случаи, обязательных форматов не ломают)
    //
    // Новые строки фазы S7 (дерево тегов) — добавлены БЕЗ изменения перечисленных выше:
    //   NBTE-EXPAND <nodePath> children=<N>
    //       тап по свёрнутому узлу дерева: `Expand()` выполнен, N = DataNode.Nodes.Count после
    //       раскрытия. `<nodePath>` = DataNode.NodePath (путь узла ВНУТРИ документа, например
    //       `/level.dat/Data/GameType`; у anonymous-узлов — `*`; у детей TAG_List это индекс).
    //       NBTE-EXPAND печатается ТОЛЬКО по действию пользователя (тап); автоматическое раскрытие
    //       из `nbte-tree` фиксируется единственной NBTE-TREE (пересборка списка).
    //   NBTE-COLLAPSE <nodePath>
    //       тап по раскрытому узлу: `Collapse()` реально сработал. Легаси `Collapse()` молча
    //       отказывает на изменённом узле (`IsModified`) — тогда строка НЕ печатается.
    //   NBTE-TREE <docPath> visible=<N> expanded=<M> maxDepth=<D>
    //       после КАЖДОЙ пересборки плоского списка видимых узлов (первичное раскрытие, тап,
    //       возврат из браузера в дерево) — ровно одна строка на пересборку, дублей нет.
    //       visible = число строк в списке (строки глубины <= maxDepth),
    //       expanded = сколько из видимых узлов сейчас раскрыто (IsExpanded),
    //       maxDepth = максимальная глубина строки (корень документа = 0); -1 если список пуст.
    //       `<docPath>` — путь файла-документа, тот же, что в NBTE-OPEN.
    //
    // Новая строка фазы S11a (подтверждение действия при несохранённых изменениях) — добавлена
    // БЕЗ изменения перечисленных выше форматов; её печататель и эталонный регэксп — ниже, в
    // блоке «фаза S11a»:
    //   NBTE-CONFIRM <docPath> action=<openfile|opendir|savefolder|refresh|close> modified=<true|false> result=ok|cancel
    //
    // Строки фазы S11b (множественный выбор, подтверждение и пакетное удаление) — добавлены БЕЗ
    // изменения перечисленных выше форматов; их печататели и эталонные регэкспы — ниже, в блоке
    // «фаза S11b»:
    //   NBTE-SELECT <docPath> action=<add|remove|toggle|clear|primary> node=<path|-> count=<N> primary=<path|-> paths=<p1,p2,…|->
    //   NBTE-DELCONFIRM <docPath> count=<N> result=ok|cancel
    //   NBTE-BATCHDEL <docPath> confirm=<ok|cancel> requested=<N> deleted=<N> failed=<N> elided=<N> result=<ok|partial|cancel|fail>
    //
    // Новая строка фазы S12a (перемещение тега внутри упорядоченного контейнера) — добавлена БЕЗ
    // изменения перечисленных выше форматов; её печататель и эталонный регэксп — ниже, в блоке
    // «фаза S12a»:
    //   NBTE-MOVE <nodePath> dir=<up|down> old=<i> new=<i> result=<ok|fail>[ error=<токен>]
    //
    // Новая строка фазы S12b (очистка тега-списка `TAG_List`; на десктопе такой операции нет) —
    // добавлена БЕЗ изменения перечисленных выше форматов; её печататель и эталонный регэксп —
    // ниже, в блоке «фаза S12b»:
    //   NBTE-CLEAR <nodePath> old=<N> new=<N> result=<ok|fail>[ error=<токен>]
    //
    // Новая строка фазы S13 (контекстное меню узлов дерева — Android-адаптация десктопного
    // `BuildNodeContextMenu`) — добавлена БЕЗ изменения перечисленных выше форматов; её печататель
    // и эталонный регэксп — ниже, в блоке «фаза S13»:
    //   NBTE-MENU <nodePath> items=<tok,tok,…|->
    //
    // Новая строка фазы S14 (сохранение состояния дерева между запусками: раскрытые узлы, набор
    // выбора и primary открытого документа — Android-extra, десктопного аналога нет) — добавлена
    // БЕЗ изменения перечисленных выше форматов; её печататель и эталонный регэксп — ниже, в
    // блоке «фаза S14»:
    //   NBTE-STATE <docPath> action=<save|restore> expanded=<N> selected=<N> result=ok|fail[ error=<токен>]
    //
    // Новая строка фазы S15 (undo последнего мутационного изменения открытого документа —
    // Android-extra, десктопного аналога нет) — добавлена БЕЗ изменения перечисленных выше
    // форматов; её печататель и эталонный регэксп — ниже, в блоке «фаза S15»:
    //   NBTE-UNDO <docPath> result=ok|fail[ error=<токен>]
    //
    // Новая строка фазы S16 (JSON-экспорт открытого документа — Android-extra: десктопный аналог
    // живёт вне приложения, в утилите NBTUtil) — добавлена БЕЗ изменения перечисленных выше
    // форматов; её печататель и эталонный регэксп — ниже, в блоке «фаза S16»:
    //   NBTE-JSON <docPath> bytes=<N> result=ok|fail[ error=<токен>]
    //
    // Расширение фазы S16 (НЕ ломает формат): у строки показа меню `NBTE-MENU … items=…` к
    // алфавиту пунктов добавлен токен `selectchildren` (пункт меню «Select children» — выбор
    // ВСЕХ прямых детей узла; канон — `NbtTreeMenuLogic.Token`); прежние составы и
    // регэксп-поведение для них не изменились.
    //
    // Расширение фазы S17 (НЕ ломает формат): к алфавиту пунктов той же строки добавлен токен
    // `selectall` (пункт меню «Select all» — выбор ВСЕХ ПОТОМКОВ узла, рекурсивно, без самого
    // узла; канон — `NbtTreeMenuLogic.Token`); прежние составы и регэксп-поведение для них не
    // изменились. НОВЫХ форматов строк фаза S17 НЕ добавляла.
    //
    // Парсинг: `<путь>`, `<nodePath>` и `<docPath>` могут содержать пробелы, поэтому поля «путь»
    // берут жадной группой до следующего ключевого маркера, например:
    //   ^NBTE-TREE (.+) visible=(\d+) expanded=(\d+) maxDepth=(-?\d+)$
    //   ^NBTE-EXPAND (.+) children=(\d+)$
    //   ^NBTE-COLLAPSE (.+)$
    internal static class NbtProbeLog
    {
        public const string Tag = "NBTExplorer";

        public static void Info (string message)
        {
            Log.Info (Tag, message);
        }

        public static void Opened (string path, DataNode node, int rootChildren)
        {
            Info ("NBTE-OPEN " + path + " node=" + node.GetType ().Name + " rootChildren=" + rootChildren);
        }

        public static void Region (string path, DataNode node, int chunks)
        {
            Info ("NBTE-REGION " + path + " chunks=" + chunks);
        }

        public static void Listing (string path, int dirs, int files)
        {
            Info ("NBTE-LIST " + path + " dirs=" + dirs + " files=" + files);
        }

        public static void Failure (string path, string error)
        {
            Info ("NBTE-FAIL " + path + " error=" + (error ?? ""));
        }

        // ----- фаза S7: дерево тегов -----

        public static void Expanded (DataNode node, int children)
        {
            Info ("NBTE-EXPAND " + NodePathOf (node) + " children=" + children);
        }

        public static void Collapsed (DataNode node)
        {
            Info ("NBTE-COLLAPSE " + NodePathOf (node));
        }

        public static void Tree (string docPath, int visible, int expanded, int maxDepth)
        {
            Info ("NBTE-TREE " + docPath + " visible=" + visible + " expanded=" + expanded + " maxDepth=" + maxDepth);
        }

        // DataNode.NodePath пустых/корневых имён не даёт: пустое имя узла модель заменяет на `*`.
        private static string NodePathOf (DataNode node)
        {
            return (node != null) ? node.NodePath : "*";
        }

        // ----- фаза S8: редактирование, создание, удаление, rename, буфер обмена, сохранение -----
        //
        // Форматы ниже — РОВНО то, что печатает код (ТЗ фазы S8 п.5 + правки по итогам смока S8 на
        // устройстве). Прежние строки S6/S7 не менялись. Меняя формат, меняй и регэксп, и
        // expectations смоука, и проверку в `scripts\verify\s8probe` (он компилирует ЭТОТ файл с
        // заглушкой `Android.Util.Log`, то есть проверяются те же строки, что уходят в logcat).
        //
        //   NBTE-SELECT <nodePath>
        //   NBTE-EDIT <nodePath> tagtype=<TagType> result=ok|cancel|fail [error=<одна строка>] [display=<NodeDisplay>]
        //   NBTE-RENAME <nodePath> old=<name> new=<name> result=ok|cancel|fail
        //   NBTE-CREATE <parentPath> tagtype=<TagType> name=<name> actual=<TagType|-> result=ok|cancel|fail
        //   NBTE-DELETE <nodePath> result=ok|fail   (фазой S11b к значениям добавлено `cancel` — ниже)
        //   NBTE-CLIP action=copy|cut|paste|import|export node=<nodePath> name=<clipName|-> type=<TagType|-> result=ok|fail|empty
        //   NBTE-SAVE <docPath> result=ok|fail [error=<...>] modified=<true|false> wasmodified=<true|false>
        //
        // ОТЛИЧИЕ ОТ СТРОК S6/S7 (важно для парсеров): здесь ВСЕ значения — без пробелов. Пробелы и
        // прочие горизонтальные пробельные символы заменены на `_`, переводы строк — на `¶` (0x00B6,
        // тот же маркер, что у `TagStringDataNode.NodeDisplay`). Поэтому новые поля разбираются как
        // `\S+`, а не жадной группой:
        //   ^NBTE-SELECT (\S+)$
        //   ^NBTE-EDIT (\S+) tagtype=(\S+) result=(ok|cancel|fail)(?: error=(\S+))?(?: display=(\S+))?$
        //   ^NBTE-RENAME (\S+) old=(\S+) new=(\S+) result=(ok|cancel|fail)$
        //   ^NBTE-CREATE (\S+) tagtype=(\S+) name=(\S+) actual=(\S+) result=(ok|cancel|fail)$
        //   ^NBTE-DELETE (\S+) result=(ok|fail)$
        //   ^NBTE-CLIP action=(copy|cut|paste|import|export) node=(\S+) name=(\S+) type=(\S+) result=(ok|fail|empty)$
        //   ^NBTE-SAVE (\S+) result=(ok|fail)(?: error=(\S+))? modified=(true|false) wasmodified=(true|false)$
        //
        // Поля, которые нельзя понять из названия (смысл правок после смока S8):
        //   `display=` у NBTE-EDIT — при `result=ok` узел ПОСЛЕ применения правки (значение берёт
        //       `NbtEditLogic.EditDisplayValue`, см. также `MainActivity.EditNodeCore`), при
        //       `cancel`/`fail` — ДО правки; иначе строка противоречит и дереву, и файлу;
        //   `tagtype=` у NBTE-CREATE — тип, который ЗАПРОСИЛИ, `actual=` — тип TagNode, который
        //       реально вернула фабрика форм (`NbtEditLogic.CreateTag` для `TAG_Short_Array` даёт
        //       `TagNodeByte` — перенесённый десктопный дефект), при отказе `actual=-`;
        //   `modified=` у NBTE-SAVE — флаг ПОСЛЕ `Save()` (при успехе обязано `false`, иначе `Save()`
        //       не сбросил изменение), `wasmodified=` — флаг ДО `Save()`; именно второй отвечает на
        //       вопрос «было ли что сохранять».
        //
        // Одно действие = РОВНО одна строка (диалоги, показанные делегатами FormRegistry, своих
        // строк не печатают; исключение — `NBTE-CLIP action=export`, которое печатает сам
        // AndroidNbtClipboard рядом со строкой действия copy/cut, и служебные NBTE-FAIL из
        // ClipboardManager).

        public static void Selected (DataNode node)
        {
            Info ("NBTE-SELECT " + Safe (NodePathOf (node)));
        }

        public static void Edit (DataNode node, string tagType, string result, string error, string display)
        {
            string line = "NBTE-EDIT " + Safe (NodePathOf (node))
                          + " tagtype=" + Safe (Fallback (tagType, "-"))
                          + " result=" + Safe (Fallback (result, "fail"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            if (display != null)
                line += " display=" + Safe (display);

            Info (line);
        }

        public static void Rename (DataNode node, string result, string oldName, string newName)
        {
            Info ("NBTE-RENAME " + Safe (NodePathOf (node))
                 + " old=" + Safe (Fallback (oldName, "-"))
                 + " new=" + Safe (Fallback (newName, "-"))
                 + " result=" + Safe (Fallback (result, "fail")));
        }

        // `tagType` — запрошенный тип, `actual` — фактический тип созданного `TagNode` (`-` при
        // отказе/отмене: тега нет, придумывать ему тип нельзя).
        public static void Create (DataNode parentNode, string tagType, string name, string actual, string result)
        {
            Info ("NBTE-CREATE " + Safe (NodePathOf (parentNode))
                  + " tagtype=" + Safe (Fallback (tagType, "-"))
                  + " name=" + Safe (Fallback (name, "-"))
                  + " actual=" + Safe (Fallback (actual, "-"))
                  + " result=" + Safe (Fallback (result, "fail")));
        }

        public static void Delete (DataNode node, string result)
        {
            Delete (NodePathOf (node), result);
        }

        // `nodePath` у import/export отсутствует (у контроллера буфера нет узла) → `node=-`.
        public static void Clipboard (string action, string nodePath, string clipName, string tagType, string result)
        {
            Info ("NBTE-CLIP action=" + Safe (Fallback (action, "-"))
                  + " node=" + Safe (Fallback (nodePath, "-"))
                  + " name=" + Safe (Fallback (clipName, "-"))
                  + " type=" + Safe (Fallback (tagType, "-"))
                  + " result=" + Safe (Fallback (result, "fail")));
        }

        // `modified` — состояние ПОСЛЕ `Save()`, `wasModified` — ДО него (см. форматы выше).
        public static void Saved (string docPath, string result, string error, bool modified, bool wasModified)
        {
            string line = "NBTE-SAVE " + Safe (Fallback (docPath, "-")) + " result=" + Safe (Fallback (result, "fail"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line + " modified=" + (modified ? "true" : "false") + " wasmodified=" + (wasModified ? "true" : "false"));
        }

        // ----- фаза S9: поиск, правила и замена (печататели; вызываются из MainActivity в фазе S9b) -----
        //
        // Строки ДОБАВЛЕНЫ без изменения форматов S6/S7/S8. Стиль санитизации — S8: все значения без
        // пробелов (пробел → `_`, перевод строки → `¶`), пустое/null → `-`, поэтому поля разбираются
        // как `\S+`. Регэкспы ниже — публичные константы ЭТОГО файла: `scripts\verify\s9probe` сверяет
        // перехваченные строки ИМИ, а не своей копией (ловушка «проверяется копия форматов» — §6).
        //
        // ВАЖНО про первое поле (`<docPath>`) ВСЕХ строк S9 (зафиксировано фазой S9b-1 смоком):
        // это ПУТЬ КОРНЯ ПОИСКА, то есть `DataNode.NodePath` узла, от которого запущен обход
        // (выбранный узел, если он `CanSearchNode`, иначе тег-корень документа — для `level.dat`
        // это `/level.dat/Data`), снятый через `NbtSearchLogic.SafeNodePath` и дополнительно
        // санитизированный этим печатателем. Это НЕ путь файла из `nbte-open` (его печатает
        // NBTE-OPEN/NBTE-SAVE/NBTE-TREE): у S9-строк первое поле обязано совпадать с деревом, по
        // которому шёл обход, иначе `cursor=`/`matched=` нельзя соотнести с узлом.
        //
        //   NBTE-RULES <docPath> expr=<sanitized-expr> leaves=<N> groups=<G> maxdepth=<D> result=<ok|error> [error=<sanitized>]
        //       итог разбора/применения выражения правил к документу: `expr` — КАНОНИЧЕСКИЙ текст
        //       дерева (`NbtSearchLogic.FormatRules`), leaves/groups/maxdepth — счётчики
        //       `CountLeaves`/`CountGroups`/`MaxDepth` (maxdepth = -1 у пустого дерева; при
        //       `result=error` ВСЕ ТРИ счётчика = -1), result=error
        //       — ошибка валидации (`;`, незакрытая скобка, нечисловое значение и т.п.); при отказе
        //       прежний набор правил СОХРАНЯЕТСЯ, а в `expr` печатается ВХОДНАЯ строка;
        //   NBTE-SEARCH <docPath> mode=<name|value|rule> query=<sanitized> matches=<N> cursor=<sanitized-nodePath|-> result=<ok|end|cancel|error> [error=<sanitized>]
        //       один шаг/серия обхода: `mode` — из `NbtSearchLogic.SearchModeOf` (`-` не печатается: он
        //       всегда возвращает один из трёх токенов), `query` — `SearchQueryOf` (при обоих токенах
        //       простого поиска они склеены `&`), `cursor` — путь последнего совпадения (`-` если
        //       совпадений нет), result-токены — из `SearchResultToken`: ok — обход продолжается,
        //       end — достигнут конец результатов, cancel — отменён (в скриптовом режиме НЕ печатается),
        //       error — обход не начинался (гейт `CanSearchNode`, нет правил, нет активного поиска);
        //   NBTE-REPLACE <compoundPath> matched=<N> deleted=<D> added=<A> rejected=<R> result=<ok|error> [error=<sanitized>]
        //       замена в ОДНОМ компаунде (`NbtSearchLogic.ReplaceOne`): matched — сколько детей
        //       совпало с правилами, deleted/added — снятые и вставленные теги, rejected — сколько раз
        //       `AddTag` вернул false (имя занято; легаси-факт, см. шапку `NbtSearchLogic.cs`);
        //   NBTE-REPLACEALL <docPath> compounds=<C> matched=<N> deleted=<D> added=<A> rejected=<R> result=<ok|error> [error=<sanitized>]
        //       непрерывный режим (`ReplaceAll`): compounds — сколько компаундов обработано (агрегат
        //       по всем строкам NBTE-REPLACE, если они тоже печатаются);
        //   NBTE-REPLSET <docPath> op=<add|del|clear|delmatch> name=<имя|-> tagtype=<TAG_X|-> count=<N> result=<ok|error> [error=<sanitized>]
        //       изменение МНОЖЕСТВА ЗАМЕН (не дерева документа!): `op` — вид (`repladd` → add,
        //       `repldel` → del, `replclear` → clear, `delmatch` → delmatch), `name`/`tagtype` —
        //       запрошенные имя и тип (`-`, если поля у вида отсутствуют: clear/delmatch), `count` —
        //       ЧИСЛО тегов в множестве замен ПОСЛЕ операции (`NbtSearchLogic.CountReplacementTags`),
        //       а для `op=delmatch` — новое состояние флага (0|1). При отказе `count` = прежнее
        //       состояние, `error` — текст слоя.
        //
        //   ^NBTE-RULES (\S+) expr=(\S+) leaves=(-?\d+) groups=(-?\d+) maxdepth=(-?\d+) result=(ok|error)(?: error=(\S+))?$
        //       ВСЕ ТРИ счётчика при `result=error` равны `-1` (`MainActivity.RulesetCore`), поэтому и
        //       leaves/groups допускают знак минуса: иначе регэксп не разбирал бы собственную
        //       негативную строку приложения (проверено зондом s9probe).
        //   ^NBTE-SEARCH (\S+) mode=(name|value|rule) query=(\S+) matches=(\d+) cursor=(\S+) result=(ok|end|cancel|error)(?: error=(\S+))?$
        //   ^NBTE-REPLACE (\S+) matched=(\d+) deleted=(\d+) added=(\d+) rejected=(\d+) result=(ok|error)(?: error=(\S+))?$
        //   ^NBTE-REPLACEALL (\S+) compounds=(\d+) matched=(\d+) deleted=(\d+) added=(\d+) rejected=(\d+) result=(ok|error)(?: error=(\S+))?$
        //   ^NBTE-REPLSET (\S+) op=(add|del|clear|delmatch) name=(\S+) tagtype=(\S+) count=(-?\d+) result=(ok|error)(?: error=(\S+))?$
        //
        // NBTE-REPLACE, NBTE-REPLACEALL и NBTE-REPLSET различаются регэкспами строго: после
        // `NBTE-REPLACE` обязателен пробел, а `NBTE-REPLSET` отличается и префиксом, поэтому ни одна
        // из трёх строк не матчится чужим регэкспом (проверено зондом s9probe).

        public const string RulesRx = @"^NBTE-RULES (\S+) expr=(\S+) leaves=(-?\d+) groups=(-?\d+) maxdepth=(-?\d+) result=(ok|error)(?: error=(\S+))?$";
        public const string SearchRx = @"^NBTE-SEARCH (\S+) mode=(name|value|rule) query=(\S+) matches=(\d+) cursor=(\S+) result=(ok|end|cancel|error)(?: error=(\S+))?$";
        public const string ReplaceRx = @"^NBTE-REPLACE (\S+) matched=(\d+) deleted=(\d+) added=(\d+) rejected=(\d+) result=(ok|error)(?: error=(\S+))?$";
        public const string ReplaceAllRx = @"^NBTE-REPLACEALL (\S+) compounds=(\d+) matched=(\d+) deleted=(\d+) added=(\d+) rejected=(\d+) result=(ok|error)(?: error=(\S+))?$";
        public const string ReplSetRx = @"^NBTE-REPLSET (\S+) op=(add|del|clear|delmatch) name=(\S+) tagtype=(\S+) count=(-?\d+) result=(ok|error)(?: error=(\S+))?$";

        // ----- фаза S10a: hex-слой массивных тегов (печататель `Hex`, вызывается делегатом формы) -----
        //
        //   NBTE-HEX <nodeName|-> bytes=<N> per=<P> caret=<C> sel=<S> result=ok|cancel|fail
        //       РОВНО ОДНА строка на завершение формы правки массивного тега (`AndroidFormHost`
        //       `EditByteArrayHandler`): `ok` — данные приняты, `cancel` — пользователь закрыл
        //       диалог (Cancel/back/`Abandon()`), `fail` — отказ DTO/валидации (в том числе отказ
        //       авто-режима `nbte-act`).
        //   поля:
        //     `<nodeName>` — ИМЯ узла (НЕ путь; в отличие от остальных строк), из DTO
        //          `ByteArrayFormData.NodeName`; санитизируется как строки S8/S9 (пробел → `_`,
        //          перевод строки → `¶`), пустое/null → `-`;
        //     `bytes=` — длина байтового буфера НА МОМЕНТ ЗАВЕРШЕНИЯ: при `ok` это НОВЫЕ данные,
        //          при `cancel`/`fail` — исходные (модель не тронута);
        //     `per=` — `BytesPerElement`, нормализованный правилом обработчика (`<= 0` → 1); у
        //          отказа «DTO отсутствует» печатается то же значение по умолчанию 1 (иначе поле
        //          было бы выдуманным);
        //     `caret=`/`sel=` — позиция каретки и длина выделения на момент закрытия, ВЗЯТЫЕ ИЗ
        //          hex-документа (`HexDocument.Caret`/`SelectionLength`), а не выдуманные: в
        //          ИНТЕРАКТИВНОМ пути (собственный `View`, фаза S10b) это РЕАЛЬНЫЕ каретка и
        //          выделение, оставленные пользовательским жестом или кнопками — при `ok` после
        //          правки, при `cancel` ровно такими, как их оставил пользователь; в ТЕКСТОВОМ пути
        //          (режим авто-ответа `nbte-act`, фаза S8) каретки нет вовсе, поэтому печатаются
        //          «конец документа и пустое выделение»: `caret=` = `bytes=` (так ставит каретку
        //          `HexDocument.ReplaceAll`, а обработчик дополнительно вызывает `SetCaret (Length)`),
        //          `sel=` = 0;
        //     `result=` — исход формы.
        //   Все числовые поля неположительные по построению печатателя (берутся из `Length`/`Caret`/
        //   `SelectionLength`), поэтому регэксп — `\d+`; имя узла — `\S+` по той же причине, что у
        //   строк S8/S9 (значения санитизированы).
        //   ^NBTE-HEX (\S+) bytes=(\d+) per=(\d+) caret=(\d+) sel=(\d+) result=(ok|cancel|fail)$

        // Эталонный шаблон строки NBTE-HEX (тот же текст, что в комментарии выше).
        public const string HexPattern = @"^NBTE-HEX (\S+) bytes=(\d+) per=(\d+) caret=(\d+) sel=(\d+) result=(ok|cancel|fail)$";

        // Регэксп ЭТОГО же шаблона: зонд `scripts\verify\s10probe` сверяет перехваченные LogStub
        // строки ИМ, а не своей копией (ловушка «проверяется копия форматов» — report.md §6).
        public static readonly Regex HexRx = new Regex (HexPattern, RegexOptions.CultureInvariant);

        // ----- фаза S11a: подтверждение действия при несохранённых изменениях -----
        //
        //   NBTE-CONFIRM <docPath> action=<openfile|opendir|savefolder|refresh|close> modified=<true|false> result=ok|cancel
        //       РОВНО ОДНА строка на КАЖДОЕ подтверждение (не на попытку: если документ чистый,
        //       подтверждения нет вовсе и строки тоже нет — десктопный гейтинг `CheckModifications ()`,
        //       `NBTExplorer\Windows\MainForm.cs:319/329/339`).
        //   поля:
        //     `<docPath>` — АБСОЛЮТНЫЙ ПУТЬ ФАЙЛА открытого документа, тот же, что у `NBTE-SAVE`/
        //          `NBTE-OPEN`/`NBTE-TREE` (НЕ путь узла, как у строк S9). Это путь ДОКУМЕНТА, КОТОРЫЙ
        //          ТЕРЯЕТСЯ или ПЕРЕЗАГРУЖАЕТСЯ: снимается ДО выполнения действия, поэтому при отказе
        //          строка всё равно называет правильный файл. Санитизируется как строки S8/S9/S10
        //          (пробел → `_`, перевод строки → `¶`), пустое/null → `-`;
        //     `action=` — канонический токен действия из таблицы `NbtConfirmLogic` (перенос десктопных
        //          точек вызова): `openfile` (открыть/перейти к выбору нового файла, выход дерева в
        //          браузер), `opendir` (смена каталога: `Up`, тап по каталогу, «назад» на родительский
        //          каталог), `savefolder` (десктопный «Open Minecraft save folder» — на Android точки
        //          вызова нет, токен сохранён для паритета и проверяется скриптовым входом),
        //          `refresh` (перезагрузка УЖЕ ОТКРЫТОГО файла — десктопный `Refresh data anyway?`,
        //          `NodeTreeController.cs:407`), `close` (выход из приложения);
        //     `modified=` — значение `DataNode.IsModified` узла документа, СНЯТОЕ ДО подтверждения
        //          (тот же признак, что у индикатора `* unsaved changes` и у `wasmodified=` в
        //          `NBTE-SAVE`). В приложении строка печатается только когда подтверждение реально
        //          запрошено, поэтому на устройстве здесь `true`; `false` — легальное значение
        //          формата (печататель поддерживает оба), зонд сверяет обе ветки;
        //     `result=` — исход подтверждения: `ok` = пользователь нажал OK (или авто-ответ `allow`
        //          в скриптовом режиме), `cancel` = Cancel/аппаратная «назад»/outside-tap/`Abandon()`
        //          из `OnDestroy`/авто-ответ `nbte-confirm=deny`. При `cancel` состояние приложения НЕ
        //          меняется: документ, выбор, панели и дерево остаются как были.
        //   Стиль санитизации — S8/S9/S10 (все значения без пробелов), поэтому поля разбираются как
        //   `\S+`, а алфавиты `action=`/`result=` — строгими перечислениями: лишнее поле, неизвестный
        //   `action=` или неизвестный `result=` собственный регэксп ОТВЕРГАЕТ (строка с таким
        //   значением напечатать нечего: вызывающая сторона обязана отказать и пойти в `NBTE-FAIL`).
        //     ^NBTE-CONFIRM (\S+) action=(openfile|opendir|savefolder|refresh|close) modified=(true|false) result=(ok|cancel)$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в настоящем
        // файле; в `MainActivity.cs` / `AndroidFormHost.cs` — только вызовы печатателя (проверяет
        // зонд `scripts\verify\s11probe`).

        // Эталонный шаблон строки подтверждения (тот же текст, что в комментарии выше).
        public const string ConfirmPattern = @"^NBTE-CONFIRM (\S+) action=(openfile|opendir|savefolder|refresh|close) modified=(true|false) result=(ok|cancel)$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука.
        public static readonly Regex ConfirmRx = new Regex (ConfirmPattern, RegexOptions.CultureInvariant);

        // ----- фаза S11b: множественный выбор, подтверждение удаления, пакетное удаление -----
        //
        // Три НОВЫХ строки. ПРЕЖНИЕ форматы (S6…S11a) НЕ изменены ни на символ; в частности
        // одиночная строка выбора `NBTE-SELECT <nodePath>` и строка удаления `NBTE-DELETE <nodePath>
        // result=ok|fail` печатаются ровно как раньше, а у `NBTE-DELETE` расширен лишь алфавит
        // значения `result=` (см. ниже), потому что сценарий «подтверждение удаления отклонено»
        // обязан остаться в том же формате.
        //
        //   NBTE-SELECT <docPath> action=<add|remove|toggle|clear|primary> node=<path|-> count=<N> primary=<path|-> paths=<p1,p2,…|->
        //       СОСТОЯНИЕ набора выбора после каждой реально изменившей набор операции (одиночный
        //       тап/скриптовый `selectadd:` и т.п.). Отличается от прежней одиночной строки выбора
        //       наличием поля `action=` — прежняя строка `^NBTE-SELECT (\S+)$` остаётся как есть,
        //       обе формы различаются по нему же. Поля:
        //         `<docPath>` — АБСОЛЮТНЫЙ путь файла-документа, тот же, что у `NBTE-TREE`/`NBTE-SAVE`
        //              (здесь первое поле — путь ДОКУМЕНТА, а не узла, в отличие от строк S9), sanitized;
        //         `action=` — что именно изменилось: `add` (путь добавлен), `remove` (снят),
        //              `toggle` (долгий тап: переключение — токен единый, что добавлено, что снято,
        //              видно по `count=`/`paths=`), `clear` (набор сброшен: смена документа, выход
        //              из дерева, `Done`), `primary` (набор НЕ изменился, сменился только первичный
        //              узел — именно поэтому отдельный токен: иначе `remove`/`add` врали бы о наборе);
        //         `node=` — узел, к которому относится операция (`-` у `clear` и у скриптового
        //              `selectclear`);
        //         `count=` — размер набора ПОСЛЕ операции (не дельта);
        //         `primary=` — путь первичного узла после операции, `-` если набор пуст;
        //         `paths=` — ВСЕ пути набора в порядке добавления через запятую, `-` если набор пуст.
        //              Пути внутри значения разделены запятой, поэтому имя тега с запятой делает
        //              это поле неоднозначно для разбора (известное ограничение; каждое имя по
        //              отдельности остаётся различимым в `node=`, `primary=` и в строках `NBTE-DELETE`).
        //     ^NBTE-SELECT (\S+) action=(add|remove|toggle|clear|primary) node=(\S+) count=(\d+) primary=(\S+) paths=(\S+)$
        //
        //   NBTE-DELCONFIRM <docPath> count=<N> result=ok|cancel
        //       РОВНО ОДНА строка на КАЖДОЕ подтверждение удаления, и она ВСЕГДА идёт ДО строк
        //       удаления (по ней смоук сверяет, что отказ действительно отменил операцию). Печатается
        //       и при `count=1` — подтверждение удаления есть у любого удаления через панель
        //       действий/скриптовый `deleteselected`, а не только у пакета. `count=` — сколько тегов
        //       ЗАПРОШЕНО (размер набора, до схлопывания детей). `result=`: `ok` = «Yes»/авто-ответ
        //       allow, `cancel` = «No»/«назад»/тап вне окна/`Abandon ()`/`nbte-delconfirm=deny`.
        //       Строкой удаления это подтверждение НЕ является: само окно на десктопе отсутствует
        //       (паритета нет) — см. комментарий к `NbtBatchLogic`.
        //     ^NBTE-DELCONFIRM (\S+) count=(\d+) result=(ok|cancel)$
        //
        //   NBTE-BATCHDEL <docPath> confirm=<ok|cancel> requested=<N> deleted=<N> failed=<N> elided=<N> result=<ok|partial|cancel|fail>
        //       РОВНО ОДНА сводная строка пакетного удаления, и только когда выбор БОЛЬШЕ одного тега
        //       (одиночное удаление остаётся в прежних форматах). Сводка идёт ПОСЛЕ всех строк
        //       удаления. Счётчики: `requested=` — размер набора выбора (запрошено), `deleted=` —
        //       сколько узлов реально удалено моделью, `failed=` — сколько попыток удаления дало
        //       отказ/исключение, `elided=` — сколько выпало из списка из-за схлопывания детей
        //       (узел внутри уже удаляемого узла; десктопная `ElideChildren`,
        //       `NodeTreeController.cs:1096-1117`). Итог `result=`: `cancel` — подтверждения нет;
        //       `fail` — группа не допущена гейтом либо не удалён ни один узел; `partial` — есть и
        //       успешные, и проваленные; `ok` — удалено всё, что должно было удалиться
        //       (`deleted + elided >= requested`). `confirm=` — исход самого подтверждения (окно
        //       спросили всегда, иначе сводной строки нет).
        //     ^NBTE-BATCHDEL (\S+) confirm=(ok|cancel) requested=(\d+) deleted=(\d+) failed=(\d+) elided=(\d+) result=(ok|partial|cancel|fail)$
        //
        //   Расширение прежнего формата (НЕ ломает его): у `NBTE-DELETE <nodePath> result=…` к
        //   значениям `ok|fail` добавлено `cancel` — узел НЕ удалён, потому что пользователь отказался
        //   от подтверждения. Прежние сценарии (`delete:` из `nbte-act`, удалённые `ok`/`fail`)
        //   печатаются без изменений; прежнее поле `<nodePath>` остаётся путём УЗЛА (не документа).
        //
        // Дисциплина: литералы этих строк живут ТОЛЬКО в настоящем файле; в `MainActivity.cs`,
        // `NbtBatchLogic.cs` и `AndroidFormHost.cs` — только вызовы печатателей (проверяет зонд
        // `scripts\verify\s11bprobe`).

        // Эталонные шаблоны строк фазы S11b (тот же текст, что в комментарии выше).
        public const string SelectPattern = @"^NBTE-SELECT (\S+) action=(add|remove|toggle|clear|primary) node=(\S+) count=(\d+) primary=(\S+) paths=(\S+)$";
        public const string DelConfirmPattern = @"^NBTE-DELCONFIRM (\S+) count=(\d+) result=(ok|cancel)$";
        public const string BatchDelPattern = @"^NBTE-BATCHDEL (\S+) confirm=(ok|cancel) requested=(\d+) deleted=(\d+) failed=(\d+) elided=(\d+) result=(ok|partial|cancel|fail)$";

        // Регэкспы ЭТИХ же шаблонов — их же использует координатор для разбора смоука и зонд.
        public static readonly Regex SelectRx = new Regex (SelectPattern, RegexOptions.CultureInvariant);
        public static readonly Regex DelConfirmRx = new Regex (DelConfirmPattern, RegexOptions.CultureInvariant);
        public static readonly Regex BatchDelRx = new Regex (BatchDelPattern, RegexOptions.CultureInvariant);

        // Токены поля `action=` строки выбора (один источник истины: их же использует `MainActivity`).
        public const string SelOpAdd = "add";
        public const string SelOpRemove = "remove";
        public const string SelOpToggle = "toggle";
        public const string SelOpClear = "clear";
        public const string SelOpPrimary = "primary";

        // Токен отказа подтверждения удаления для прежнего формата строк удаления (`result=cancel`).
        public const string DelResultCancel = "cancel";

        // ----- фаза S12a: перемещение тега ВВЕРХ/ВНИЗ внутри упорядоченного контейнера -----
        //
        //   NBTE-MOVE <nodePath> dir=<up|down> old=<i> new=<i> result=<ok|fail>[ error=<токен>]
        //       РОВНО ОДНА строка на КАЖДУЮ попытку перемещения (в том числе отказную — отказ тоже
        //       должен быть виден, иначе «кнопка не сработала» неотличима от «кнопки нет»). Строка
        //       одиночной операции: группового перемещения ни десктоп, ни Android не делают
        //       (`NodeTreeController.cs:529-535`, `DataNode.ReorderNodeCapabilities` = `Single`).
        //   поля:
        //     `<nodePath>` — ПУТЬ ПЕРЕМЕЩАЕМОГО УЗЛА ДО мутации (`DataNode.NodePath`, например
        //          `/level.dat/Data/Player/Pos/1`). Снимается ДО, потому что у детей упорядоченного
        //          контейнера имя сегмента — это ИНДЕКС (`TagDataNode.cs:217-229`), и после успеха путь
        //          уже другой. Санитайз как у всех строк S8…S11b (пробел → `_`, перевод строки → `¶`),
        //          пустое/null → `-`;
        //     `dir=` — направление: `up` = к началу контейнера (`ChangeRelativePosition (-1)`),
        //          `down` = к концу (`+1`); канонический алфавит — `NbtMoveLogic.DirUp`/`DirDown`
        //          (ровно то же, что печатает `NbtMoveLogic.DirectionToken`). Иное значение — ошибка
        //          вызывающей стороны: она обязана отказать через `NBTE-FAIL`, а не печатать сюда;
        //     `old=`/`new=` — позиция узла в контейнере ДО и ПОСЛЕ. Снимаются ДО мутации; при отказе
        //          `new=` = ЗАПРОШЕННАЯ позиция (для границы ряда она вне `[0, TagCount)` — по ней и
        //          видно, о какой границе речь), а `old=` = `-1` означает «индекс снять было нечего»
        //          (не тег / нет упорядоченного родителя / узла нет вовсе). Поэтому поля — `-?\d+`;
        //     `result=` — `ok` = модель выполнила перемещение (`ChangeRelativePosition` вернул `true`),
        //          `fail` = нет; при `fail` модель НЕ тронута (десктопная дисциплина
        //          `NodeTreeController.cs:499-527`: при отказе — никаких побочных эффектов);
        //     `error=` — только при `fail`: короткий токен БЕЗ пробелов из
        //          `NbtMoveLogic.ErrorToken` (`notreorderable` — нельзя перемещать в принципе,
        //          `outrange` — упёрлось в границу, `notfound` — узла нет, `baddirection` — направления
        //          нет). Разделение двух разных отказов обязательно: булева подмена «всё одно fail»
        //          скрывала причину ещё в фазе S11b.
        //   Строка НЕ является строкой изменения дерева: перечитывание/пересборка списка — обязанность
        //   вызывающего кода при `result=ok` (десктоп: `RefreshChildNodes` + `OnSelectionInvalidated`,
        //   `:509-510`).
        //     ^NBTE-MOVE (\S+) dir=(up|down) old=(-?\d+) new=(-?\d+) result=(ok|fail)(?: error=([a-z]+))?$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в настоящем
        // файле; в `MainActivity.cs` / `NbtMoveLogic.cs` — только вызовы печатателя и тексты отказа
        // (проверяет зонд `scripts\verify\s12probe`).

        // Эталонный шаблон строки перемещения (тот же текст, что в комментарии выше).
        public const string MovePattern = @"^NBTE-MOVE (\S+) dir=(up|down) old=(-?\d+) new=(-?\d+) result=(ok|fail)(?: error=([a-z]+))?$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука и зонд.
        public static readonly Regex MoveRx = new Regex (MovePattern, RegexOptions.CultureInvariant);

        // ----- фаза S12b: ОЧИСТКА тега-списка (TAG_List) -----
        //
        //   NBTE-CLEAR <nodePath> old=<N> new=<N> result=<ok|fail>[ error=<токен>]
        //       РОВНО ОДНА строка на КАЖДУЮ попытку очистки (отказная тоже печатается: иначе
        //       «кнопка не сработала» неотличима от «кнопки нет»). Операция ОДИНОЧНАЯ: набора
        //       выбора она не касается (в отличие от удаления фазы S11b, где есть сводная
        //       `NBTE-BATCHDEL`). Очистки списка на десктопе НЕТ ВОВСЕ — это Android-дополнение
        //       (в `NodeTreeController.cs` вызова модели `Clear()` нет), поэтому здесь нет
        //       десктопного эталона формата: поля описывают фактические числа модели.
        //   поля:
        //     `<nodePath>` — ПУТЬ УЗЛА СПИСКА (`DataNode.NodePath`, например
        //          `/level.dat/Data/Player/Pos`). Снимается ДО мутации: у самого списка путь при
        //          очистке НЕ меняется (модель открепляет только ДЕТЕЙ — `Nodes.Clear()` в
        //          `TagListDataNode.cs:112` + `DataNodeCollection.cs:91-98`), но снимок ДО — единая
        //          дисциплина всех строк изменений S11b/S12a. Санитайз обычный (пробел → `_`,
        //          перевод строки → `¶`), пустое/null → `-`;
        //     `old=`/`new=` — ЧИСЛО ЭЛЕМЕНТОВ списка ДО и ПОСЛЕ. `old` снимается ДО мутации
        //          (после неё считать уже нечего), `new` замеряется ФАКТИЧЕСКИ после вызова модели
        //          (при успехе это всегда 0). При отказе `old = new = -1` — «снять было нечего»
        //          (не список / узла нет / аргумента нет); при `alreadyempty` обе пары равны 0,
        //          потому что измерять было что. Поэтому поля — `-?\d+`;
        //     `result=` — `ok` = модель очистила список (`TagListDataNode.Clear` отработал,
        //          `TagListDataNode.cs:107-116`), `fail` = нет; при `fail` модель НЕ тронута;
        //     `error=` — только при `fail`: короткий токен БЕЗ пробелов из `NbtClearLogic.ErrorToken`
        //          (`notclearable` — узел не список, `alreadyempty` — список уже пуст (это НЕ ошибка
        //          пользователя, но и не изменение), `notfound` — узла нет, `badarg` — аргумента нет).
        //          Разделение обязательно: булева подмена «всё одно fail» скрывала причину в S11b/S12a.
        //   Строка НЕ является строкой изменения дерева: перечитывание/пересборка списка — обязанность
        //   вызывающего кода при `result=ok` (тот же контракт, что у `NBTE-MOVE`).
        //     ^NBTE-CLEAR (\S+) old=(-?\d+) new=(-?\d+) result=(ok|fail)(?: error=([a-z]+))?$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в настоящем
        // файле; в `MainActivity.cs` / `NbtClearLogic.cs` — только вызовы печатателя и тексты отказа
        // (проверяет зонд `scripts\verify\s12bprobe`).

        // Эталонный шаблон строки очистки (тот же текст, что в комментарии выше).
        public const string ClearPattern = @"^NBTE-CLEAR (\S+) old=(-?\d+) new=(-?\d+) result=(ok|fail)(?: error=([a-z]+))?$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука и зонд.
        public static readonly Regex ClearRx = new Regex (ClearPattern, RegexOptions.CultureInvariant);

        // ----- фаза S13: контекстное меню узлов дерева -----
        //
        //   NBTE-MENU <nodePath> items=<tok,tok,…|->
        //       РОВНО ОДНА строка на ПОКАЗ меню (меню показывает кнопка `Menu` панели действий —
        //       Android-адаптация десктопного `BuildNodeContextMenu`,
        //       `NBTExplorer\Controllers\NodeTreeController.cs:804-851`). Строка печатается ДО
        //       диалога и в рабочем потоке: состав меню там же считается
        //       (`NbtTreeMenuLogic.BuildMenu`), сам диалог строк не печатает. При отказе — ровно
        //       одна `NBTE-FAIL menu error=<текст>` и НИ ОДНОЙ строки MENU (формат требует
        //       непустого списка пунктов: пустой состав — это отказ, а не показ пустого меню).
        //   поля:
        //     `<nodePath>` — путь узла, ДЛЯ КОТОРОГО построено меню (`DataNode.NodePath`,
        //          например `/level.dat/Data/Player`). Санитайз обычный (пробел → `_`,
        //          перевод строки → `¶`), пустое/null → `-`;
        //     `items=` — состав меню: токены пунктов через запятую в порядке списка; алфавит
        //          СТРОГО `collapse|expandchildren|expandtree|expand|moveup|movedown|selectchildren|selectall`
        //          (канон — `NbtTreeMenuLogic.Token`, тот же алфавит, что в регэксп; токен
        //          `selectchildren` добавлен фазой S16 — пункт «Select children», токен
        //          `selectall` добавлен фазой S17 — пункт «Select all»); `-` — списка нет
        //          (печататель такое значение поддерживает, но в продукции всегда печатается
        //          непустой состав: пустой отказывается ДО печати строки). Строгий алфавит
        //          отвергает пункты ЧУЖИХ доменов (например `clear` из S9 или `add` из S11b) и
        //          битые списки (`collapse,`, `,expand`, дубли полей). Строка НЕ является строкой
        //          изменения дерева: дерево перестраивают ТОЛЬКО действия пунктов меню (каждое
        //          даёт ровно одну `NBTE-TREE`), само меню модель не меняет.
        //     ^NBTE-MENU (\S+) items=(-|(collapse|expandchildren|expandtree|expand|moveup|movedown|selectchildren|selectall)(,(collapse|expandchildren|expandtree|expand|moveup|movedown|selectchildren|selectall))*)$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в настоящем
        // файле; в `MainActivity.cs` / `NbtTreeMenuLogic.cs` — только вызовы печатателя и тексты
        // пунктов (проверяет зонд `scripts\verify\s13probe`).

        // Эталонный шаблон строки показа меню (тот же текст, что в комментарии выше).
        public const string MenuPattern = @"^NBTE-MENU (\S+) items=(-|(collapse|expandchildren|expandtree|expand|moveup|movedown|selectchildren|selectall)(,(collapse|expandchildren|expandtree|expand|moveup|movedown|selectchildren|selectall))*)$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука и зонд.
        public static readonly Regex MenuRx = new Regex (MenuPattern, RegexOptions.CultureInvariant);

        // ----- фаза S14: сохранение состояния дерева между запусками -----
        //
        //   NBTE-STATE <docPath> action=<save|restore> expanded=<N> selected=<N> result=ok|fail[ error=<токен>]
        //       РОВНО ОДНА строка на КАЖДОЕ сохранение состояния дерева (момент `OnPause`
        //       активности и сохранение перед сменой документа в `OpenDocument`) и на КАЖДОЕ
        //       восстановление после успешного `OpenDocument`. Android-extra: десктопного
        //       аналога нет; хранилище — фреймворковые `SharedPreferences` (prefs-файл
        //       `nbte_tree_state`, ключ = путь документа), канон записи — `NbtTreeStateLogic`.
        //       Позиция прокрутки НЕ сохраняется (осознанная девиация спеки S14).
        //   поля:
        //     `<docPath>` — АБСОЛЮТНЫЙ ПУТЬ ФАЙЛА документа (тот же, что у `NBTE-TREE`/
        //          `NBTE-SAVE`/`NBTE-CONFIRM`), одновременно КЛЮЧ prefs-записи. Санитайз
        //          обычный (пробел → `_`, перевод строки → `¶`), пустое/null → `-`;
        //     `action=` — `save` (состояние сохранено: `OnPause` или смена документа) либо
        //          `restore` (состояние восстановлено после открытия документа);
        //     `expanded=`/`selected=` — числа путей состояния. Для `save` — сколько путей
        //          СОБРАНО (раскрытые узлы в порядке обхода + пути набора выбора); для
        //          `restore` — сколько путей ПРИМЕНЕНО (пути, которые не разыменовываются,
        //          пропускаются молча — спека S14 решение 2); при `result=fail` — 0;
        //     `result=` — `ok` либо `fail`. `fail` — ТОЛЬКО внутренний сбой чтения/записи
        //          prefs (`error=io`, токен `NbtTreeStateLogic.IoError`) либо разбор
        //          ПОВРЕЖДЁННОЙ записи (`error=corrupt`, токен `NbtTreeStateLogic.CorruptError`:
        //          состояние при этом НЕ восстанавливается, запись НЕ удаляется — повреждение
        //          видно в логе; спека S14 решение 3).
        //     ^NBTE-STATE (\S+) action=(save|restore) expanded=(\d+) selected=(\d+) result=(ok|fail)(?: error=([a-z]+))?$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в
        // настоящем файле; в `MainActivity.cs` — только вызовы печатателя (проверяет зонд
        // `scripts\verify\s14probe`).

        // Эталонный шаблон строки состояния (тот же текст, что в комментарии выше).
        public const string StatePattern = @"^NBTE-STATE (\S+) action=(save|restore) expanded=(\d+) selected=(\d+) result=(ok|fail)(?: error=([a-z]+))?$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука и зонд.
        public static readonly Regex StateRx = new Regex (StatePattern, RegexOptions.CultureInvariant);

        // ----- фаза S15: undo последнего мутационного изменения -----
        //
        //   NBTE-UNDO <docPath> result=ok|fail[ error=<токен>]
        //       РОВНО ОДНА строка на КАЖДУЮ попытку undo (кнопка `Undo` третьего ряда панели
        //       действий, пятая; отказная тоже печатается: иначе «кнопка не сработала»
        //       неотличима от «кнопки нет»). Android-extra: десктопного аналога нет (report.md
        //       §3 «Не реализовано: undo»). Механизм: стек снапшотов документа (сериализованные
        //       байты ДО мутации, файлы `nbte_undo_<seq>.dat` в app-private `Context.CacheDir`,
        //       ёмкость 8, LIFO — канон `NbtUndoLogic`); снапшот ставится в рабочем потоке ДО
        //       мутации (хук в `RunModelAction`, виды — канон `NbtUndoLogic.IsMutatingKind`).
        //       Девиации спеки S15: стек живёт В ПАМЯТИ (между запусками не сохраняется),
        //       состояние раскрытия/выбора после undo НЕ восстанавливается (выбор очищается).
        //   поля:
        //     `<docPath>` — АБСОЛЮТНЫЙ ПУТЬ ФАЙЛА документа, который откатывается (тот же, что
        //          у `NBTE-TREE`/`NBTE-SAVE`/`NBTE-STATE`). Санитайз обычный (пробел → `_`,
        //          перевод строки → `¶`), пустое/null → `-`;
        //     `result=` — `ok` = undo выполнен (документ заменён разобранным снапшотом, файл
        //          снапшота удалён, дерево перестроено — ровно одна `NBTE-TREE` после строки),
        //          `fail` = нет; при `fail` документ НЕ тронут;
        //     `error=` — только при `fail`: короткий токен БЕЗ пробелов из `NbtUndoLogic.
        //          ErrorToken` (`nostack` — стек пуст, откатывать нечего; `parse` — файл
        //          снапшота не разобрался (`NbtFileDataNode.TryCreateFrom` вернул null, файл
        //          удалён); `io` — сбой чтения/записи/удаления каталога снапшотов).
        //          Разделение обязательно: булева подмена «всё одно fail» скрывала причину в
        //          S11b/S12a/S14.
        //     ^NBTE-UNDO (\S+) result=(ok|fail)(?: error=([a-z]+))?$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в
        // настоящем файле; в `MainActivity.cs` / `NbtUndoLogic.cs` — только вызовы печатателя и
        // токены отказа (проверяет зонд `scripts\verify\s15probe`).

        // Эталонный шаблон строки undo (тот же текст, что в комментарии выше).
        public const string UndoPattern = @"^NBTE-UNDO (\S+) result=(ok|fail)(?: error=([a-z]+))?$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука и зонд.
        public static readonly Regex UndoRx = new Regex (UndoPattern, RegexOptions.CultureInvariant);

        // ----- фаза S16: JSON-экспорт открытого документа -----
        //
        //   NBTE-JSON <docPath> bytes=<N> result=ok|fail[ error=<токен>]
        //       РОВНО ОДНА строка на КАЖДУЮ попытку JSON-экспорта (кнопка `JSON` второго ряда
        //       панели действий, пятая; отказная тоже печатается: иначе «кнопка не сработала»
        //       неотличима от «кнопки нет»). Android-extra: десктопный аналог живёт ВНЕ
        //       приложения (утилита NBTUtil, `NBTUtil\Ops\JsonOperation.cs` → канон
        //       `Substrate.Nbt.JSONSerializer.Serialize`; report.md §3 «Не реализовано:
        //       JSON-экспорт из UI»). Канон данных экспорта — ЧИСТЫЙ слой `NbtJsonLogic`
        //       (зеркало NBTUtil, ИЗМЕРЕН: массивы байт/инт — числовые, НЕ base64; short/long
        //       массивы — числовые вместо легаси-дефекта «пустое значение»; форматирование —
        //       STJ; девиации зафиксированы в комментариях слоя и в отчёте S16).
        //   поля:
        //     `<docPath>` — АБСОЛЮТНЫЙ ПУТЬ ФАЙЛА документа (тот же, что у `NBTE-TREE`/
        //          `NBTE-SAVE`/`NBTE-STATE`/`NBTE-UNDO`). Санитайз обычный (пробел → `_`,
        //          перевод строки → `¶`), пустое/null → `-` (ветка «нет документа»);
        //     `bytes=` — число байт ЭКСПОРТИРОВАННОГО файла (длина записанных UTF-8 байтов =
        //          размер файла на диске). При `fail` — 0 (ничего не записано);
        //     `result=` — `ok` = файл записан (существующий файл ПЕРЕЗАПИСАН БЕЗ подтверждения
        //          — девиация, зафиксированная спекой S16), `fail` = нет;
        //     `error=` — только при `fail`: короткий токен БЕЗ пробелов из `NbtJsonLogic`
        //          (`io` — сбой сериализации или записи файла; `none` — нет документа;
        //          защитная ветка, UI-гейт `ActionState.CanJson` её недостижим).
        //          Разделение обязательно: булева подмена «всё одно fail» скрывала причину в
        //          S11b/S12a/S12b/S14/S15.
        //     ^NBTE-JSON (\S+) bytes=(\d+) result=(ok|fail)(?: error=([a-z]+))?$
        //
        // Дисциплина: литерал этой строки формата, как и всех остальных, живёт ТОЛЬКО в
        // настоящем файле; в `MainActivity.cs` / `NbtJsonLogic.cs` — только вызовы печатателя и
        // токены отказа (проверяет зонд `scripts\verify\s16probe`).

        // Эталонный шаблон строки JSON-экспорта (тот же текст, что в комментарии выше).
        public const string JsonPattern = @"^NBTE-JSON (\S+) bytes=(\d+) result=(ok|fail)(?: error=([a-z]+))?$";

        // Регэксп ЭТОГО же шаблона — его же использует координатор для разбора смоука и зонд.
        public static readonly Regex JsonRx = new Regex (JsonPattern, RegexOptions.CultureInvariant);

        // Токены поля `op=` строки NBTE-REPLSET (один источник истины: их же использует MainActivity).
        public const string ReplOpAdd = "add";
        public const string ReplOpDel = "del";
        public const string ReplOpClear = "clear";
        public const string ReplOpDelMatch = "delmatch";

        public static void Rules (string docPath, string expr, int leaves, int groups, int maxDepth, string result, string error)
        {
            string line = "NBTE-RULES " + Safe (Fallback (docPath, "-"))
                          + " expr=" + Safe (expr)
                          + " leaves=" + leaves.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " groups=" + groups.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " maxdepth=" + maxDepth.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + Safe (Fallback (result, "error"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        public static void Search (string docPath, string mode, string query, int matches, string cursorPath, string result, string error)
        {
            string line = "NBTE-SEARCH " + Safe (Fallback (docPath, "-"))
                          + " mode=" + Safe (Fallback (mode, "-"))
                          + " query=" + Safe (query)
                          + " matches=" + matches.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " cursor=" + Safe (Fallback (cursorPath, "-"))
                          + " result=" + Safe (Fallback (result, "error"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        public static void Replaced (string compoundPath, int matched, int deleted, int added, int rejected, string result, string error)
        {
            string line = "NBTE-REPLACE " + Safe (Fallback (compoundPath, "-"))
                          + " matched=" + matched.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " deleted=" + deleted.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " added=" + added.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " rejected=" + rejected.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + Safe (Fallback (result, "error"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        public static void ReplacedAll (string docPath, int compounds, int matched, int deleted, int added, int rejected, string result, string error)
        {
            string line = "NBTE-REPLACEALL " + Safe (Fallback (docPath, "-"))
                          + " compounds=" + compounds.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " matched=" + matched.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " deleted=" + deleted.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " added=" + added.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " rejected=" + rejected.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + Safe (Fallback (result, "error"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // Изменение МНОЖЕСТВА ЗАМЕН (фаза S9b): корень замен — отдельное дерево тегов-источников,
        // а не узел открытого документа. `<docPath>` — тот же путь корня поиска, что у NBTE-RULES/
        // NBTE-SEARCH (см. форматы выше), `count` — число тегов замен ПОСЛЕ операции, а для
        // `op=delmatch` — новое состояние флага удаления (0|1).
        public static void ReplSet (string docPath, string op, string name, string tagType, int count, string result, string error)
        {
            string line = "NBTE-REPLSET " + Safe (Fallback (docPath, "-"))
                          + " op=" + Safe (Fallback (op, "-"))
                          + " name=" + Safe (Fallback (name, "-"))
                          + " tagtype=" + Safe (Fallback (tagType, "-"))
                          + " count=" + count.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + Safe (Fallback (result, "error"));

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // Строка NBTE-HEX — см. форматы фазы S10a/S10b выше (у первого поля ИМЯ узла, а не путь).
        // `caret`/`sel` обязан передавать текущее состояние hex-документа на момент закрытия формы:
        // в интерактивном пути (собственный `View`) это реальные каретка и выделение, в текстовом
        // (авто-режим `nbte-act`) — конец документа и пустое выделение (комментарий в блоке форматов).
        public static void Hex (string nodeName, int bytes, int per, int caret, int sel, string result)
        {
            Info ("NBTE-HEX " + Safe (Fallback (nodeName, "-"))
                  + " bytes=" + bytes.ToString (System.Globalization.CultureInfo.InvariantCulture)
                  + " per=" + per.ToString (System.Globalization.CultureInfo.InvariantCulture)
                  + " caret=" + caret.ToString (System.Globalization.CultureInfo.InvariantCulture)
                  + " sel=" + sel.ToString (System.Globalization.CultureInfo.InvariantCulture)
                  + " result=" + Safe (Fallback (result, "fail")));
        }

        // Строка подтверждения фазы S11a — см. форматы выше (первое поле — путь ФАЙЛА, как у
        // NBTE-SAVE). Печатается РОВНО ОДИН раз на каждое подтверждение; вызов — из `MainActivity`
        // (единая точка печати `ConfirmLoseCore`/`ConfirmAskCore`), поэтому «одна строка на
        // подтверждение» обеспечивается структурой кода, а не соглашением.
        //
        // `action` обязан быть каноническим токеном из `NbtConfirmLogic` (`ConfirmRx` другой не
        // примет): неизвестный токен — это отказ вызывающей стороны и строка `NBTE-FAIL`, а не
        // строка подтверждения. `modified` снимается ДО действия (иначе после перезагрузки открытого
        // файла флаг был бы уже другим), `accepted` — исход диалога либо авто-ответа.
        public static void Confirm (string docPath, string action, bool modified, bool accepted)
        {
            Info ("NBTE-CONFIRM " + Safe (Fallback (docPath, "-"))
                  + " action=" + Safe (Fallback (action, "-"))
                  + " modified=" + (modified ? "true" : "false")
                  + " result=" + (accepted ? "ok" : "cancel"));
        }

        // ----- фаза S11b: печататели трёх новых строк (форматирование — см. блок «фаза S11b» выше) ----
        //
        // Строка СОСТОЯНИЯ выбора. Прежняя одиночная строка выбора (`Selected (DataNode)`) не
        // тронута; эта добавляется рядом и отличается полем `action=`. `paths` — список путей через
        // запятую (`NbtSelection.Describe`), пустой набор → `-`. Значения проходят тот же
        // санитайз, что все строки S8…S11a: пробел → `_`, перевод строки → `¶`.
        public static void SelectionState (string docPath, string action, string nodePath,
                                           int count, string primary, string paths)
        {
            Info ("NBTE-SELECT " + Safe (Fallback (docPath, "-"))
                  + " action=" + Safe (Fallback (action, "-"))
                  + " node=" + Safe (Fallback (nodePath, "-"))
                  + " count=" + count.ToString (System.Globalization.CultureInfo.InvariantCulture)
                  + " primary=" + Safe (Fallback (primary, "-"))
                  + " paths=" + Safe (Fallback (paths, "-")));
        }

        // Строка подтверждения удаления — ПЕРЕД строками удаления, ровно одна на подтверждение
        // (и при `count == 1`, и при пакетном удалении). Печатается из ОДНОЙ точки `MainActivity`,
        // поэтому «одна строка на подтверждение» обеспечивается структурой кода.
        public static void DeleteConfirm (string docPath, int count, bool accepted)
        {
            Info ("NBTE-DELCONFIRM " + Safe (Fallback (docPath, "-"))
                  + " count=" + count.ToString (System.Globalization.CultureInfo.InvariantCulture)
                  + " result=" + (accepted ? "ok" : "cancel"));
        }

        // Сводная строка пакетного удаления — ОДНА на пакет и только когда выбор больше одного тега;
        // печатается ПОСЛЕ строк удаления. `result` — канонический токен
        // (`NbtBatchLogic.ResultToken`); иное значение означает ошибку вызывающей стороны, а не
        // новое допустимое значение формата.
        public static void BatchDelete (string docPath, bool accepted, int requested, int deleted,
                                        int failed, int elided, string result)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;

            Info ("NBTE-BATCHDEL " + Safe (Fallback (docPath, "-"))
                  + " confirm=" + (accepted ? "ok" : "cancel")
                  + " requested=" + requested.ToString (inv)
                  + " deleted=" + deleted.ToString (inv)
                  + " failed=" + failed.ToString (inv)
                  + " elided=" + elided.ToString (inv)
                  + " result=" + Safe (Fallback (result, "fail")));
        }

        // Строка удаления по ЗАДАННОМУ пути (фаза S11b): нужна, чтобы зафиксировать отказ
        // подтверждения (`result=cancel`) по каждому ЗАПРОШЕННОМУ тегу, в том числе там, где узел
        // уже не разыменовывается. Формат — прежний; значение `cancel` добавлено фазой S11b.
        public static void Delete (string nodePath, string result)
        {
            Info ("NBTE-DELETE " + Safe (Fallback (nodePath, "-")) + " result=" + Safe (Fallback (result, "fail")));
        }

        // ----- фаза S12a: печататель строки перемещения (формат — см. блок «фаза S12a» выше) ----
        //
        // Строка ОДИНОЧНОЙ операции: перемещение всегда выполняется над одним узлом (десктоп — так же,
        // `NodeTreeController.cs:529-535`), сводной строки у фазы нет. `nodePath` — путь узла ДО
        // мутации, `oldIndex`/`newIndex` — позиции ДО и ПОСЛЕ (при отказе `newIndex` = запрошенная
        // позиция, `-1` = «индекс снять было нечего»); `error` — короткий токен из
        // `NbtMoveLogic.ErrorToken` (только при `fail`). Значения проходят тот же санитайз, что все
        // строки S8…S11b: пробел → `_`, перевод строки → `¶`, пусто/null → `-`.
        public static void Move (string nodePath, string dir, int oldIndex, int newIndex, bool ok, string error)
        {
            string line = "NBTE-MOVE " + Safe (Fallback (nodePath, "-"))
                          + " dir=" + Safe (Fallback (dir, "-"))
                          + " old=" + oldIndex.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " new=" + newIndex.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + (ok ? "ok" : "fail");

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // ----- фаза S12b: печататель строки очистки списка (формат — см. блок «фаза S12b» выше) ----
        //
        // Строка ОДИНОЧНОЙ операции: сводной строки у фазы нет (очистка работает с одним узлом).
        // `nodePath` — путь узла СПИСКА, снятый ДО мутации; `oldCount`/`newCount` — число элементов
        // ДО и ПОСЛЕ (`-1` = «снять было нечего», при успехе `newCount` = 0); `error` — короткий
        // токен из `NbtClearLogic.ErrorToken` (только при `fail`). Значения проходят тот же санитайз,
        // что все строки S8…S12a: пробел → `_`, перевод строки → `¶`, пусто/null → `-`.
        public static void Clear (string nodePath, int oldCount, int newCount, bool ok, string error)
        {
            string line = "NBTE-CLEAR " + Safe (Fallback (nodePath, "-"))
                          + " old=" + oldCount.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " new=" + newCount.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + (ok ? "ok" : "fail");

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // ----- фаза S13: печататель строки показа меню (формат — см. блок «фаза S13» выше) ----
        //
        // РОВНО ОДНА строка на ПОКАЗ меню; печатается из ОДНОЙ точки (`MainActivity.MenuCore`),
        // поэтому «одна строка на показ» обеспечивается структурой кода. `nodePath` — путь узла,
        // для которого построено меню; `items` — состав меню в каноне
        // (`NbtTreeMenuLogic.MenuItemsText`: токены через запятую, `-` у пустого списка).
        // Значения проходят тот же санитайз, что все строки S8…S12b: пробел → `_`, перевод строки
        // → `¶`, пусто/null → `-`.
        public static void Menu (string nodePath, string items)
        {
            Info ("NBTE-MENU " + Safe (Fallback (nodePath, "-"))
                  + " items=" + Safe (Fallback (items, "-")));
        }

        // ----- фаза S14: печататель строки состояния дерева (формат — см. блок «фаза S14» выше) ----
        //
        // РОВНО ОДНА строка на КАЖДОЕ сохранение (момент `OnPause` и сохранение перед сменой
        // документа) и на КАЖДОЕ восстановление после успешного `OpenDocument`; печатается из
        // ОДНОЙ точки на каждое действие, поэтому «одна строка на действие» обеспечивается
        // структурой кода. `docPath` — путь документа (он же ключ prefs-записи); `action` —
        // `save`/`restore`; `expanded`/`selected` — числа путей состояния (для `save` — собрано,
        // для `restore` — применено; при отказе 0); `error` — токен только при `fail`
        // (`NbtTreeStateLogic.CorruptError`/`IoError`). Значения проходят тот же санитайз, что
        // все строки S8…S13: пробел → `_`, перевод строки → `¶`, пусто/null → `-`.
        public static void State (string docPath, string action, int expanded, int selected, bool ok, string error)
        {
            string line = "NBTE-STATE " + Safe (Fallback (docPath, "-"))
                          + " action=" + Safe (Fallback (action, "-"))
                          + " expanded=" + expanded.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " selected=" + selected.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + (ok ? "ok" : "fail");

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // ----- фаза S15: печататель строки undo (формат — см. блок «фаза S15» выше) ----
        //
        // РОВНО ОДНА строка на КАЖДУЮ попытку undo; печатается из ОДНОЙ точки
        // (`MainActivity.UndoCore`), поэтому «одна строка на попытку» обеспечивается структурой
        // кода. `docPath` — путь документа, который откатывается; `error` — короткий токен
        // из `NbtUndoLogic.ErrorToken` (только при `fail`). Значения проходят тот же санитайз,
        // что все строки S8…S14: пробел → `_`, перевод строки → `¶`, пусто/null → `-`.
        public static void Undo (string docPath, bool ok, string error)
        {
            string line = "NBTE-UNDO " + Safe (Fallback (docPath, "-"))
                          + " result=" + (ok ? "ok" : "fail");

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // ----- фаза S16: печататель строки JSON-экспорта (формат — см. блок «фаза S16» выше) ----
        //
        // РОВНО ОДНА строка на КАЖДУЮ попытку экспорта; печатается из ОДНОЙ точки
        // (`MainActivity.JsonExportCore`), поэтому «одна строка на попытку» обеспечивается
        // структурой кода. `docPath` — путь документа (он же путь экспорта берётся из него с
        // фиксированным суффиксом `.json` — канон `NbtJsonLogic.ExportPathOf`); `bytes` — число
        // байт записанного файла (0 при отказе); `error` — короткий токен из `NbtJsonLogic`
        // (`io`/`none`, только при `fail`). Значения проходят тот же санитайз, что все строки
        // S8…S15: пробел → `_`, перевод строки → `¶`, пусто/null → `-`.
        public static void Json (string docPath, int bytes, bool ok, string error)
        {
            string line = "NBTE-JSON " + Safe (Fallback (docPath, "-"))
                          + " bytes=" + bytes.ToString (System.Globalization.CultureInfo.InvariantCulture)
                          + " result=" + (ok ? "ok" : "fail");

            if (!string.IsNullOrEmpty (error))
                line += " error=" + Safe (error);

            Info (line);
        }

        // Значение для logcat: без переводов строк и без пробелов (см. форматы выше); пусто/null → `-`.
        private static string Safe (string value)
        {
            if (string.IsNullOrEmpty (value))
                return "-";

            char[] chars = value.ToCharArray ();
            bool changed = false;

            for (int i = 0; i < chars.Length; i++) {
                char c = chars[i];

                if (c == '\n' || c == '\r') {
                    chars[i] = '¶';
                    changed = true;
                } else if (char.IsWhiteSpace (c)) {
                    chars[i] = '_';
                    changed = true;
                }
            }

            return changed ? new string (chars) : value;
        }

        private static string Fallback (string value, string fallback)
        {
            return string.IsNullOrEmpty (value) ? fallback : value;
        }
    }
}
