using System;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика перемещения тегов ВВЕРХ/ВНИЗ внутри контейнера (фаза S12a-1).
    //
    // Файл, как и остальные чистые слои Android-слоя (`NbtEditLogic.cs`, `NbtEditScript.cs`,
    // `NbtSearchLogic.cs`, `NbtHexModel.cs`, `NbtConfirmLogic.cs`, `NbtBatchLogic.cs`), НЕ содержит
    // ни одной зависимости от `Mono.Android`/`Java.*`: только `System` и платформо-независимая модель
    // `NBTExplorer.Model`. Поэтому его проверяет headless-зонд `scripts\verify\s12probe` ТЕМ ЖЕ
    // исходником, что собирается в APK (ловушка «зонд проверяет копию» — report.md §6).
    //
    // Печати логов здесь НЕТ вовсе: формат `NBTE-MOVE` живёт только в `NbtProbeLog.cs`, строку
    // печатает вызывающий код (в фазе S12a-2 — `MainActivity`, единая точка, как у S11a/S11b).
    // Здесь только ДИАГНОСТИЧЕСКИЕ ТЕКСТЫ отказа (`ErrorText`) и их короткие токены для поля
    // `error=` (`ErrorToken`) — их берёт вызывающий код.
    //
    // ============================================================
    //  Откуда перенесено поведение (десктоп — ТОЛЬКО чтение, десктоп не правится)
    // ============================================================
    //
    //   `NBTExplorer\Controllers\NodeTreeController.cs:499-512`  `MoveNodeUp (TreeNode node)`
    //   `NBTExplorer\Controllers\NodeTreeController.cs:514-527`  `MoveNodeDown (TreeNode node)`
    //       гейт: `if (node == null) return;` и `if (datanode == null || !datanode.CanMoveNodeUp) return;`
    //       далее `if (datanode.ChangeRelativePosition (-1)) { RefreshChildNodes (…); OnSelectionInvalidated (); }`
    //       КЛЮЧЕВОЙ ФАКТ: при `false` — НИКАКИХ побочных эффектов (ни перечитывания узлов дерева,
    //       ни сброса выделения). Тот же порядок сохранён здесь: сначала гейты возможностей, затем
    //       вызов модели, и только успех даёт «что-то изменилось».
    //   `:529-535`  `MoveSelectionUp ()` → `MoveNodeUp (SelectedNode)` — операция ОДИНОЧНАЯ даже на
    //       десктопе с множественным выбором.
    //   `:1002-1012` `Predicates.MoveNodeUpPred` / `MoveNodeDownPred` — предикаты гейта меню
    //       (`NBTExplorer\Windows\MainForm.cs:541-542`: `_menuItemMoveUp.Enabled =
    //       _controller.CanOperateOnSelection (Predicates.MoveNodeUpPred);`). В оригинале поле `caps`
    //       заполняется ЗНАЧЕНИЕМ УЗЛА (`dataNode.ReorderNodeCapabilities`), а НЕ `GroupCapabilities.All`:
    //       `All` — это стартовое значение аккумулятор в `CanOperateOnNodesEx` (:1069). Оба предиката
    //       перенесены как есть (см. ниже).
    //   `:1053-1065` `CanOperateOnSelection` → `:1067-1094` `CanOperateOnNodesEx` — ГРУППОВОЙ гейт
    //       МЕНЮ: пересечение `caps &= dataCaps` (:1081) и обязательная `SufficientCapabilities`
    //       при числе узлов > 1 (:1090-1091). Поскольку `DataNode.ReorderNodeCapabilities` по умолчанию
    //       = `GroupCapabilities.Single` (`NBTModel\Data\Nodes\DataNode.cs:351-354`), а `Single == 0x0`
    //       (`NodeCapabilities.cs:24`), любое пересечение с ним даёт `Single`, и группа из двух узлов
    //       этот гейт ЗАКРЫВАЕТ. Вывод: группового перемещения десктоп НЕ делает — перенесено как есть,
    //       групповой API здесь сознательно нет (в отличие от удаления фазы S11b, где
    //       `DeleteNodeCapabilities` = `MultiMixedType | ElideChildren`).
    //
    // ============================================================
    //  Что делает модель (единственный исполнитель мутации; модель НЕ обходится и НЕ «чинится»)
    // ============================================================
    //
    //   `NBTModel\Data\Nodes\TagDataNode.cs:297-317`  `ChangeRelativePosition (int offset)`:
    //       `if (CanReoderNode && TagParent != null)` → `curIndex = TagParent.OrderedTagContainer.GetTagIndex (Tag)`,
    //       `newIndex = curIndex + offset`; `newIndex < 0 || newIndex >= OrderedTagContainer.TagCount` → `false`;
    //       иначе `OrderedTagContainer.DeleteTag (Tag); InsertTag (Tag, newIndex); parent.Nodes.Remove (this);
    //       parent.Nodes.Insert (newIndex, this); IsParentModified = true; return true;`
    //   Легаси-факты, перенесённые без изменений:
    //     • имя свойства модели — `CanReoderNode` (опечатка в `DataNode.cs:287-290`), оставлено как есть;
    //     • флаг `NodeCapabilities.Reorder` выдаётся ТОЛЬКО когда родитель — упорядоченный контейнер
    //       (`TagDataNode.cs:182` для листа тега и `:63` для контейнера тегов), то есть
    //       `CanReoderNode == true` ⇔ родитель `IMetaTagContainer` c `IsOrderedContainer == true`
    //       (`IsOrderedContainer == true` во всей модели — только у `TagListDataNode.cs:87-90`);
    //     • помечается `IsParentModified` (:312), а НЕ `IsModified` самого узла. `IsParentModified` —
    //       защищённый член модели (`DataNode.cs:103-111`): запись идёт в `Parent.IsDataModified`,
    //       поэтому снаружи это видно как `node.Parent.IsModified == true`, а у самого перемещённого
    //       узла `IsModified` остаётся `false`. Проверка «изменено ли» в Android-слое (кнопка `Save`,
    //       подтверждения S11a) идёт от корня документа, поэтому перемещение всё равно делает
    //       документ «грязным»;
    //     • сам список при этом помечен НЕ бывает: `ListTagContainer` (`NBTModel\Data\ListTagContainer.cs:11-15`)
    //       принимает `_modifyHandler`, но НЕ сохраняет его → `SetModified ()` (:60-64) никогда не зовёт
    //       обработчик. Это легаси-дефект (в автотестах он зафиксирован как `[KnownIssue]
    //       ClipboardRoundTripTests.ListContainerMutationMustMarkNodeModified`), здесь он только
    //       измерен и описан, но не исправлен.
    //   Границу «первый вверх / последний вниз» десктоп отсекает гейтом `CanMoveNodeUp/Down`
    //   (`TagDataNode.cs:186-204`) ДО вызова модели; здесь — та же иерархия проверок, но с РАЗНЫМИ
    //   исходами «нельзя в принципе» и «упёрлось в границу» (см. `MoveOp`).
    internal static class NbtMoveLogic
    {
        // ============================================================
        //  Канон направления и служебные константы
        // ============================================================
        //
        // Направление — внешний токен скриптового входа и поле `dir=` строки лога; смещение —
        // канон модели (`MoveNodeUp` → `-1`, `MoveNodeDown` → `+1`, `NodeTreeController.cs:508`/`:523`).
        public const string DirUp = "up";
        public const string DirDown = "down";

        public const int OffsetUp = -1;
        public const int OffsetDown = 1;

        // «Индекса нет / он не вычислялся». Отличается от реального индекса 0 именно знаком, поэтому
        // в лог-строке поле проходит как `-?\d+` (тот же приём, что `leaves=-?\d+` у S9-строк).
        public const int NoIndex = -1;

        // ============================================================
        //  Исход операции: ОДНА точка истины вместо булева «да/нет»
        // ============================================================
        //
        // Булев возврат здесь запрещён осознанно (урок фазы S11b, где `false` от `TrySetPrimary`
        // смешивал «нет изменения» и «отказ»): у перемещения РАЗНЫЕ отказы надо различать и в логе,
        // и в диагнозе, иначе строка врёт.
        //
        //   Applied          — модель выполнила перемещение (`ChangeRelativePosition` вернул `true`);
        //   NotReorderable   — перемещение узлу НЕДОСТУПНО В ПРИНЦИПЕ: нет флага `NodeCapabilities.Reorder`
        //                      (родитель не упорядоченный контейнер: compound, узел файла `NbtFileDataNode`,
        //                      чанок `RegionChunkDataNode`, каталог) либо узел вообще не тег. Это легаси-гейт
        //                      `CanReoderNode` (`TagDataNode.cs:299`);
        //   OutOfRange       — узел перемещаем, но сдвиг ВЫШЕЛ ЗА ГРАНИЦУ контейнера: индекс 0 вверх или
        //                      последний вниз (легаси-гейт `CanMoveNodeUp`/`CanMoveNodeDown`,
        //                      `TagDataNode.cs:186-204`) либо `newIndex < 0 || newIndex >= TagCount`
        //                      (та же граница, что проверяет сама модель, `:303-304`). Это НЕ отказ узла —
        //                      это положение относительно соседей;
        //   NodeNotFound     — узла нет: `null` либо путь `nbte-act` не разыменовался. Для десктопа этот
        //                      случай — `node == null`/`!(node.Tag is DataNode)` в `MoveNodeUp` (:501-506);
        //   InvalidArgument  — аргумента нет вовсе: направление не `up`/`down` (включая пустое) или
        //                      смещение `0` (перемещать «никуда» — не операция).
        public enum MoveOp
        {
            Applied = 0,
            NotReorderable = 1,
            OutOfRange = 2,
            NodeNotFound = 3,
            InvalidArgument = 4,
        }

        // ============================================================
        //  Нормализация направления
        // ============================================================

        // Строка направления → смещение модели. Регистр и пробелы не значимы (то же правило, что у
        // `NbtEditScript.IsKnownKind`). `false` — направление неизвестно; смещение при этом `0`.
        public static bool TryDirection (string dir, out int offset)
        {
            offset = 0;

            if (string.IsNullOrEmpty (dir))
                return false;

            string name = dir.Trim ().ToLowerInvariant ();

            if (name == DirUp) {
                offset = OffsetUp;
                return true;
            }

            if (name == DirDown) {
                offset = OffsetDown;
                return true;
            }

            return false;
        }

        // Смещение → канонический токен направления (`up`/`down`); `null` у смещения `0`
        // (направления нет — вызывающий код обязан отказать, а не печатать пустое `dir=`).
        public static string DirectionToken (int offset)
        {
            if (offset < 0)
                return DirUp;

            if (offset > 0)
                return DirDown;

            return null;
        }

        public static bool IsDirectionToken (string dir)
        {
            int offset;
            return TryDirection (dir, out offset);
        }

        // ============================================================
        //  Предикаты-обёртки (порт десктопных `Predicates.MoveNodeUpPred`/`MoveNodeDownPred`)
        // ============================================================
        //
        // Копия `NodeTreeController.cs:1002-1012` БЕЗ «улучшений»:
        //     public static bool MoveNodeUpPred (DataNode dataNode, out GroupCapabilities caps)
        //     {
        //         caps = dataNode.ReorderNodeCapabilities;
        //         return (dataNode != null) && dataNode.CanMoveNodeUp;
        //     }
        // Порядок сохранён, кроме одного: в оригинале `caps` снимается ДО проверки на `null` (на `null`
        // это дало бы NRE; десктоп туда `null` не передаёт, потому что `CanOperateOnNodesEx:1073-1074`
        // отсекает `null` раньше). Здесь `null` отсекается первым же, как в порте `DeleteNodePred`
        // фазы S11b (`NbtBatchLogic.cs:307-317`), и в этом случае `caps = GroupCapabilities.Single`.
        //
        // `caps` обязателен, потому что ровно так устроён групповой гейт меню десктопа
        // (`CanOperateOnNodesEx:1067-1094`): флаги узлов Пересекаются. Для перемещения флаг узла —
        // `ReorderNodeCapabilities` = `GroupCapabilities.Single`, поэтому группа из >1 узла гейт
        // закрывает (`:1090-1091`), а одиночный узел проходит. Саму операцию это не меняет:
        // десктоп и на множественном выборе двигает ОДИН `_multiTree.SelectedNode` (:529-535).
        public static bool MoveNodeUpPred (DataNode dataNode, out GroupCapabilities caps)
        {
            caps = GroupCapabilities.Single;

            if (dataNode == null)
                return false;

            caps = dataNode.ReorderNodeCapabilities;

            return dataNode.CanMoveNodeUp;
        }

        // Копия `NodeTreeController.cs:1008-1012` — см. комментарий к `MoveNodeUpPred`.
        public static bool MoveNodeDownPred (DataNode dataNode, out GroupCapabilities caps)
        {
            caps = GroupCapabilities.Single;

            if (dataNode == null)
                return false;

            caps = dataNode.ReorderNodeCapabilities;

            return dataNode.CanMoveNodeDown;
        }

        // «Перемещаем ли узел вообще» — без привязки к положению: ровно флаг `NodeCapabilities.Reorder`
        // (легаси-опечатка `CanReoderNode` в имени свойства модели сохранена как есть).
        public static bool IsReorderable (DataNode node)
        {
            return node != null && node.CanReoderNode;
        }

        // ============================================================
        //  Индекс узла в упорядоченном контейнере (только чтение)
        // ============================================================
        //
        // `TagParent` модели — `protected` (`TagDataNode.cs:153-156`), поэтому снаружи индекс снимается
        // через публичный контракт контейнера: родитель как `IMetaTagContainer` + `TagDataNode.Tag`
        // (`TagDataNode.cs:158-166`) + `OrderedTagContainer.GetTagIndex` (`TagContainerInterface.cs:35-40`).
        // Используется ровно тот же объект контейнера, с которым работает сама
        // `ChangeRelativePosition`, поэтому «что мы посчитали» и «что переставит модель» — одно и то же.
        //
        // Возврат `false` — индекс снять нельзя: узел не тег (чанок, файл, каталог), родителя нет,
        // родитель не упорядоченный контейнер, `OrderedTagContainer == null` или тега в контейнере нет
        // (`GetTagIndex` → `-1`; `ListTagContainer.cs:30-33` сравнивает теги ССЫЛКОЙ, так как у
        // `Substrate.Nbt.TagNode*` `Equals` не переопределён — дубли значений индексы не путают).
        //
        // `orderedCount` — `TagCount` упорядоченного контейнера: та же верхняя граница, которую
        // проверяет модель в `ChangeRelativePosition` (`TagDataNode.cs:303`).
        public static bool TryGetTagIndex (DataNode node, out int index, out int orderedCount)
        {
            index = NoIndex;
            orderedCount = NoIndex;

            if (node == null)
                return false;

            TagDataNode tag = node as TagDataNode;
            if (tag == null || tag.Tag == null)
                return false;

            IMetaTagContainer parent = node.Parent as IMetaTagContainer;
            if (parent == null || !parent.IsOrderedContainer)
                return false;

            IOrderedTagContainer ordered = parent.OrderedTagContainer;
            if (ordered == null)
                return false;

            int found = ordered.GetTagIndex (tag.Tag);
            if (found < 0)
                return false;

            index = found;
            orderedCount = ordered.TagCount;

            return true;
        }

        // Индекс узла, либо `NoIndex` (для статусных строк и диагнозов).
        public static int TagIndexOf (DataNode node)
        {
            int index;
            int count;

            return TryGetTagIndex (node, out index, out count) ? index : NoIndex;
        }

        // ============================================================
        //  Исполнитель
        // ============================================================
        //
        // Порядок проверок — ровно десктопный (`NodeTreeController.cs:499-527`), но с разделением
        // отказов по `MoveOp`:
        //   1. узла нет                        → NodeNotFound  (десктоп: `node == null` → `return`);
        //   2. смещения нет (`offset == 0`)    → InvalidArgument;
        //   3. нет флага Reorder               → NotReorderable (десктоп: `!CanMoveNodeUp`, но причина
        //                                          «нельзя в принципе»; здесь она отделена от границы);
        //   4. узел упёрся в границу           → OutOfRange    (десктоп: та же проверка `CanMoveNodeUp/Down`);
        //   5. индекс/граница не сходятся      → OutOfRange    (та же граница, что в модели: `newIndex < 0
        //                                          || newIndex >= OrderedTagContainer.TagCount`);
        //   6. индекс снять нельзя, хотя флаг есть → InvalidArgument (несогласованность входных данных —
        //                                          узел не привязан к упорядоченному контейнеру);
        //   7. вызов модели `ChangeRelativePosition (offset)`; `false` → исход классифицируется по
        //      гейтам модели (Reorder → NotReorderable, иначе OutOfRange), никаких правок «за модель».
        //
        // Индексы ВСЕГДА снимаются ДО мутации (после неё `NodePath` узла уже другой, а снимок путей
        // нужен и для лога, и для `NBTE-FAIL`-диагноза — тот же приём, что «пре-снимок path/name ДО
        // мутации» в фазе S11b).
        //
        // Значения `oldIndex`/`newIndex`:
        //   Applied        — фактический индекс ДО и индекс, в который узел реально встал;
        //   OutOfRange     — фактический индекс ДО и ЗАПРОШЕННОЕ положение (оно вне границ — по нему и
        //                  видно, о какой границе речь);
        //   остальные      — `NoIndex` (-1): считать было нечего.
        public static bool TryMove (DataNode node, int offset, out MoveOp op, out int oldIndex, out int newIndex)
        {
            op = MoveOp.InvalidArgument;
            oldIndex = NoIndex;
            newIndex = NoIndex;

            if (node == null) {
                op = MoveOp.NodeNotFound;
                return false;
            }

            if (offset == 0) {
                // «сдвиг на 0» — не направление: модель бы вернула true и переставила узел на то же
                // место (с побочной пометкой родителя), поэтому отказ здесь ДО обращения к модели
                op = MoveOp.InvalidArgument;
                return false;
            }

            bool up = offset < 0;

            // 3. «нельзя перемещать в принципе» — легаси-гейт флага Reorder
            if (!node.CanReoderNode) {
                op = MoveOp.NotReorderable;
                return false;
            }

            // 4. граница ряда — тот же гейт десктопа (`CanMoveNodeUp`/`CanMoveNodeDown`)
            bool gate = up ? node.CanMoveNodeUp : node.CanMoveNodeDown;

            int index;
            int count;
            bool indexed = TryGetTagIndex (node, out index, out count);

            if (!gate) {
                if (!indexed) {
                    // гейт отказал, а причину (индекс) снять нельзя — честнее сказать «нет аргумента»,
                    // чем выдумывать границу
                    op = MoveOp.InvalidArgument;
                    return false;
                }

                oldIndex = index;
                newIndex = index + offset;
                op = MoveOp.OutOfRange;

                return false;
            }

            if (!indexed) {
                // флаг Reorder есть, а индекс снять нельзя: узел не привязан к упорядоченному
                // контейнеру так, чтобы модель могла его переставить. Десктоп в такой ситуации просто
                // получил бы `-1` в `GetTagIndex` и ушёл по границе; здесь диагноз явный
                op = MoveOp.InvalidArgument;
                return false;
            }

            // 5. верхняя/нижняя граница — ровно та же формула, что в модели (:303-304)
            int target = index + offset;

            if (target < 0 || target >= count) {
                oldIndex = index;
                newIndex = target;
                op = MoveOp.OutOfRange;

                return false;
            }

            oldIndex = index;
            newIndex = target;

            // 7. единственный исполнитель мутации — модель
            if (!node.ChangeRelativePosition (offset)) {
                // модель отказала, хотя все гейты пройдены: классифицируем по её же условиям
                // (`CanReoderNode && TagParent != null` → иначе граница), ничего не «починяем»
                op = node.CanReoderNode ? MoveOp.OutOfRange : MoveOp.NotReorderable;

                return false;
            }

            // пост-условие: узел реально стоит там, куда перемещён (и `Nodes`, и контейнер тегов)
            int after = TagIndexOf (node);

            if (after >= 0)
                newIndex = after;

            op = MoveOp.Applied;

            return true;
        }

        // То же, что `TryMove`, но направление приходит строкой (`up`/`down`) — форма для скриптового
        // входа `nbte-act moveup:<путь>` / `movedown:<путь>` и для кнопок UI. Неизвестное направление →
        // `InvalidArgument` (диагноз `unknown direction: <x>` даёт `ErrorText`).
        public static bool TryMoveDirection (DataNode node, string dir, out MoveOp op, out int oldIndex, out int newIndex)
        {
            int offset;

            if (!TryDirection (dir, out offset)) {
                op = MoveOp.InvalidArgument;
                oldIndex = NoIndex;
                newIndex = NoIndex;

                return false;
            }

            return TryMove (node, offset, out op, out oldIndex, out newIndex);
        }

        // Разыменование пути + перемещение: форма для скриптового входа. Путь ищется тем же
        // `NbtEditScript.FindByPath`, что и остальные виды `nbte-act` (он обязан раскрыть узлы, иначе
        // дети не видны). Неразыменованный путь → `NodeNotFound` (ровно тот же смысл, что отказ
        // `FindByPath` в S8…S11b), и `resolveError` несёт её диагноз.
        public static bool TryMoveByPath (DataNode root, string path, string dir, out MoveOp op,
                                          out int oldIndex, out int newIndex, out string resolveError)
        {
            op = MoveOp.NodeNotFound;
            oldIndex = NoIndex;
            newIndex = NoIndex;
            resolveError = null;

            if (root == null || string.IsNullOrEmpty (path)) {
                resolveError = "node path is required";

                return false;
            }

            DataNode node = NbtEditScript.FindByPath (root, path, out resolveError);

            if (node == null) {
                op = MoveOp.NodeNotFound;

                return false;
            }

            return TryMoveDirection (node, dir, out op, out oldIndex, out newIndex);
        }

        // Смещения канонических направлений (`up` → `-1`, `down` → `+1`); `0` — направление неизвестно.
        public static int OffsetForDirection (string dir)
        {
            int offset;

            return TryDirection (dir, out offset) ? offset : 0;
        }

        // ============================================================
        //  Тексты отказа и их токены для поля `error=`
        // ============================================================
        //
        // Человекочитаемый текст — для `NBTE-FAIL … error=…` (диагноз вызывающего кода). Печати отсюда
        // нет: строку формирует и печатает вызывающий код.
        public static string ErrorText (MoveOp op, string nodePath, string dir)
        {
            switch (op) {
                case MoveOp.NotReorderable:
                    return NotReorderableError;
                case MoveOp.OutOfRange:
                    return OutOfRangeError;
                case MoveOp.NodeNotFound:
                    return NodeNotFoundError + ": " + (string.IsNullOrEmpty (nodePath) ? "-" : nodePath);
                case MoveOp.InvalidArgument:
                    return UnknownDirectionError + ": " + (string.IsNullOrEmpty (dir) ? "-" : dir);
                default:
                    return "";
            }
        }

        // Канонические тексты отказа (один источник истины: их же проверяет зонд).
        public const string NotReorderableError = "not reorderable";
        public const string OutOfRangeError = "out of range";
        public const string NodeNotFoundError = "node not found";
        public const string UnknownDirectionError = "unknown direction";

        // Короткий токен БЕЗ пробелов для поля `error=` строки `NBTE-MOVE`: пробелы в logcat-значениях
        // и так меняются на `_` санитайзером логера, но формат строки обязан быть разборным сам —
        // поэтому алфавит токена только строчные латинские буквы (его же проверяет `MoveRx`).
        public static string ErrorToken (MoveOp op)
        {
            switch (op) {
                case MoveOp.Applied:
                    return "";
                case MoveOp.NotReorderable:
                    return "notreorderable";
                case MoveOp.OutOfRange:
                    return "outrange";
                case MoveOp.NodeNotFound:
                    return "notfound";
                case MoveOp.InvalidArgument:
                    return "baddirection";
                default:
                    return "fail";
            }
        }

        // Токен самого исхода для диагнозов/смоуков (в строке `NBTE-MOVE` итог — `result=ok|fail`,
        // а это — полная классификация, удобная в `NBTE-FAIL` и в тексте статуса).
        public static string OpToken (MoveOp op)
        {
            switch (op) {
                case MoveOp.Applied:
                    return "applied";
                case MoveOp.NotReorderable:
                    return "notreorderable";
                case MoveOp.OutOfRange:
                    return "outrange";
                case MoveOp.NodeNotFound:
                    return "notfound";
                case MoveOp.InvalidArgument:
                    return "badarg";
                default:
                    return "fail";
            }
        }

        // Направление операции для лога по смещению; `null` — направления нет (см. `DirectionToken`).
        public static string DirectionText (int offset)
        {
            return DirectionToken (offset);
        }

        // Краткое описание узла для диагнозов: путь либо `-` (без санитайза — печать не отсюда).
        public static string NodePathText (DataNode node)
        {
            if (node == null || string.IsNullOrEmpty (node.NodePath))
                return "-";

            return node.NodePath;
        }
    }
}
