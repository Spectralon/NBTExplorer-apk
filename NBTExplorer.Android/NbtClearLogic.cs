using System;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика ОЧИСТКИ ТЕГА-СПИСКА (TAG_List) — фаза S12b-1.
    //
    // Файл, как и остальные чистые слои Android-слоя (`NbtEditLogic.cs`, `NbtEditScript.cs`,
    // `NbtSearchLogic.cs`, `NbtHexModel.cs`, `NbtConfirmLogic.cs`, `NbtBatchLogic.cs`,
    // `NbtMoveLogic.cs`), НЕ содержит ни одной зависимости от `Mono.Android`/`Java.*` и от
    // `System.Drawing`: только `System` и платформо-независимая модель `NBTExplorer.Model`.
    // Поэтому его проверяет headless-зонд `scripts\verify\s12bprobe` ТЕМ ЖЕ исходником, который
    // собирается в APK (ловушка «зонд проверяет копию» — report.md §6).
    //
    // Печати логов здесь НЕТ вовсе: формат `NBTE-CLEAR` живёт только в `NbtProbeLog.cs`, строку
    // печатает вызывающий код (в фазе S12b-2 — `MainActivity`, единая точка, как у S11a/S11b/S12a).
    // Здесь только ДИАГНОСТИЧЕСКИЕ ТЕКСТЫ отказа (`ErrorText`) и их короткие токены для поля
    // `error=` (`ErrorToken`) — их берёт вызывающий код.
    //
    // ============================================================
    //  ЧЕМ ЭТО ОТЛИЧАЕТСЯ ОТ ДЕСКТОПА (фича НЕ переносится — её там нет)
    // ============================================================
    //
    // В десктопном UI НЕТ НИ ОДНОГО вызова `DataNode.Clear()`: операция очистки списка —
    // Android-дополнение (тот же мотив, что у undo, report.md §3). Проверяется текстом: в
    // `NBTExplorer\Controllers\NodeTreeController.cs` `Clear()` встречается только как
    // `node.Nodes.Clear()`/`_nodeTree.Nodes.Clear()` (:218, :555, :586, :685, :699, :721) — это
    // чистка ВИДНЫХ узлов WinForms-`TreeNode`, а не модели. Единственный способ удалить содержимое
    // списка на десктопе — удалять теги по одному (`DeleteNode`).
    //
    // Поэтому здесь нет «десктопного эталона поведения»: эталон — ИСКЛЮЧИТЕЛЬНО модель
    // (`NBTModel/**`, которая не правится ни строкой) и её фактическое поведение, замеренное
    // зондом `scripts\verify\s12bprobe` на реальных фикстурах.
    //
    // ============================================================
    //  Что делает модель (единственный исполнитель мутации; модель НЕ обходится и НЕ «чинится»)
    // ============================================================
    //
    //   `NBTModel\Data\Nodes\TagDataNode.cs:48-49` — базовое объявление:
    //         public virtual void Clear () { }
    //       ПУСТОЙ no-op. Объявлен он ВНУТРИ `TagDataNode.Container` (:10), то есть метода `Clear`
    //       у листового `TagDataNode` НЕТ ВОВСЕ, и он НЕ входит ни в один публичный интерфейс модели
    //       (`ITagContainer`/`IMetaTagContainer` — `NBTModel\Data\TagContainerInterface.cs:6-20`,
    //       там только `TagCount`, `DeleteTag`, `IsOrderedContainer`, контейнеры тегов).
    //   `NBTModel\Data\Nodes\TagListDataNode.cs:107-116` — ЕДИНСТВЕННОЕ переопределение во всей
    //       модели (проверено поиском по `NBTModel/**`):
    //         public override void Clear ()
    //         {
    //             if (TagCount == 0) return;      // :109-110 — ранний выход: флаг НЕ выставляется
    //             Nodes.Clear();                  // :112
    //             Tag.Clear();                    // :113
    //             IsDataModified = true;          // :115 — флаг на САМОМ узле списка
    //         }
    //   Замеренные факты модели (доказаны зондом `s12bprobe`, секции 2–3):
    //     • очистка реальна ТОЛЬКО для `TagListDataNode`; `TagCompoundDataNode` (тоже
    //       `TagDataNode.Container`, `NBTModel\Data\Nodes\TagCompoundDataNode.cs:8`) получает
    //       базовый no-op, а узлы файла/чанка (`NbtFileDataNode.cs:11`, `RegionChunkDataNode.cs:7`)
    //       — это `DataNode, IMetaTagContainer`, метода `Clear` у них нет вовсе;
    //     • `IsDataModified = true` (:115) наружу виден как `IsModified == true` САМОГО узла списка
    //       (`NBTModel\Data\Nodes\DataNode.cs:78-91`). Это РАЗЛИЧАЕТ очистку с перемещением фазы
    //       S12a, где модель помечает `IsParentModified` (`TagDataNode.cs:297-317`, report.md §6);
    //       признак «документ изменён» идёт от корня, поэтому и там, и здесь документ становится
    //       «грязным», но сам узел — только здесь;
    //     • ранний выход при пустом списке (:109-110) НЕ трогает модель и НЕ выставляет флаг:
    //       повторная очистка уже пустого списка оставляет `IsModified == false`, если узел не был
    //       изменен ничем иным (замерено на пустом `TAG_List` фикстуры);
    //     • сам узел НЕ ОТКРЕПЛЯЕТСЯ: `Nodes.Clear()` (:112) чистит только ДЕТЕЙ узла, и
    //       `NBTModel\Data\DataNodeCollection.cs:91-98` обнуляет `Parent` ИМЕННО у детей. Родительский
    //       список остаётся в `Nodes` своего родителя, поэтому `NodePath` очищенного узла
    //       (`DataNode.cs:182-191`) ПОСЛЕ очистки НЕ меняется — в отличие от `DeleteNode`, где у
    //       детей `TAG_List` путь строится по индексу (`TagDataNode.cs:217-229`) и сдвигается;
    //     • ссылки на детей, полученные ДО очистки, после неё «висячие»: у них `Parent == null` и
    //       разыменоваться по старому пути они уже не могут — это обязанность вызывающего кода
    //       (в S12b-2 — чистка набора выбора `NbtSelection`), а не слоя;
    //     • `Tag.Clear()` (:113) — `Substrate.Nbt.TagNodeList.Clear()`
    //       (`Substrate\Source\Nbt\TagNodeList.cs:245-248`): снимает элементы, НО НЕ меняет
    //       `ValueType` списка (:48-51). Пустой `TAG_List` корректно проходит запись и перечитывание
    //       (замерено на копиях `level.dat` и `r.0.0.mca`), то есть очистка — НЕ «сломанный тег».
    //
    internal static class NbtClearLogic
    {
        // ============================================================
        //  Служебные константы
        // ============================================================

        // «Числа элементов нет / оно не вычислялось». Отличается от реального 0 знаком, поэтому в
        // лог-строке поля `old=`/`new=` проходят как `-?\d+` (тот же приём, что `NoIndex` у S12a и
        // `leaves=-?\d+` у S9-строк).
        public const int NoCount = -1;

        // ============================================================
        //  Исход операции: ОДНА точка истины вместо булева «да/нет»
        // ============================================================
        //
        // Булев возврат здесь запрещён осознанно (урок фаз S11b и S12a: `false` смешивал «нет
        // изменения» и «отказ»): у очистки РАЗНЫЕ отказы надо различать и в логе, и в диагнозе.
        //
        //   Applied        — модель очистила список (`TagListDataNode.Clear` отработал, элементы
        //                    сняты, флаг `IsDataModified` выставлен моделью);
        //   AlreadyEmpty   — узел очищаем, но `TagCount == 0`: модель вышла по раннему возврату
        //                    (`TagListDataNode.cs:109-110`), НИЧЕГО не изменено и флаг НЕ выставлен.
        //                    Это НЕ отказ — это «нечего удалять», и он обязан быть отделён от
        //                    `NotClearable`, иначе лог врёт про неподдерживаемый узел;
        //   NotClearable   — очистка узлу НЕДОСТУПНА В ПРИНЦИПЕ: у узла нет переопределённого
        //                    `Clear()` (compound, листовой тег, узел файла, чанок, каталог, корень
        //                    region). Легаси-причина: базовый no-op `TagDataNode.cs:48-49`;
        //   NodeNotFound   — узла нет: путь `nbte-act` не разыменовался через `NbtEditScript.FindByPath`
        //                    (для десктопной терминологии это `node == null`/`!(node.Tag is DataNode)`);
        //   InvalidArgument— аргумента нет вовсе: сам узел `null` (текст отказа `node required`) либо
        //                    путь/корень не заданы. Отличается от `NodeNotFound`: искать было негде.
        public enum ClearOp
        {
            Applied = 0,
            AlreadyEmpty = 1,
            NotClearable = 2,
            NodeNotFound = 3,
            InvalidArgument = 4,
        }

        // ============================================================
        //  Признак «узел очищаем»
        // ============================================================
        //
        // ИСТИНА ровно тогда, когда `Clear()` узла РЕАЛЬНО что-то делает. Критерий здесь честный и
        // состоит из двух независимых фактов модели (оба измерены на фикстурах, см. таблицу
        // `IsClearable` в `scripts\verify\s12bprobe`):
        //
        //   1. узел — экземпляр `TagDataNode.Container`, потому что `Clear()` объявлен ТОЛЬКО в этом
        //      кластере (`TagDataNode.cs:48-49`) и НЕ входит ни в один интерфейс модели; у
        //      `NbtFileDataNode`/`RegionChunkDataNode` (тоже `IMetaTagContainer`) метода `Clear` нет;
        //   2. у контейнера `IsOrderedContainer == true`, потому что ЕДИНСТВЕННОЕ переопределение
        //      `Clear()` — `TagListDataNode.cs:107-116`, а `IsOrderedContainer == true` во всей модели
        //      тоже только у `TagListDataNode` (`:87-90`; `TagCompoundDataNode` его не переопределяет
        //      и получает `false` из `TagDataNode.cs:28-31`, `NbtFileDataNode.cs:228-231` и
        //      `RegionChunkDataNode.cs:124` — тоже `false`).
        //
        // В текущей модели условие 2 уже влечёт условие 1, но первое условие НЕ убирается: именно оно
        // отвечает за смысл «у узла есть переопределение `Clear`», а второе — за смысл «это список».
        // Привязка к ИМЕНИ класса (`is TagListDataNode`) здесь сознательно НЕ используется: критерии —
        // публичные признаки модели (`TagDataNode.Container` + `IsOrderedContainer`), поэтому новый
        // упорядоченный контейнер с реальным `Clear()` станет очищаемым без правок этого слоя.
        //
        // ВАЖНО: признак отвечает за ТИП/МЕХАНИЗМ, а не за текущее содержимое. Пустой `TAG_List`
        // остаётся очищаемым (`IsClearable == true`), но `TryClear` на нём даст `AlreadyEmpty`.
        public static bool IsClearable (DataNode node)
        {
            TagDataNode.Container container = node as TagDataNode.Container;

            if (container == null)
                return false;

            return container.IsOrderedContainer;
        }

        // ============================================================
        //  Число элементов списка (только чтение)
        // ============================================================
        //
        // Снимается ЧЕРЕЗ ПУБЛИЧНЫЙ признак модели `IMetaTagContainer.TagCount`
        // (`TagContainerInterface.cs:8`, реализация — `TagListDataNode.cs:97-100`, которая читает
        // `ListTagContainer.TagCount` из того же объекта `TagNodeList`, который чистит модель).
        // Возврат `false` — считать нечего: узел не контейнер тегов (листовой тег, каталог, корень
        // region), `TagCount` недоступен.
        public static bool TryGetTagCount (DataNode node, out int count)
        {
            count = NoCount;

            if (node == null)
                return false;

            IMetaTagContainer container = node as IMetaTagContainer;
            if (container == null)
                return false;

            count = container.TagCount;

            return count >= 0;
        }

        // Число элементов списка либо `NoCount` (-1) — «считать нечего» (для статусных строк и логов).
        public static int TagCountOf (DataNode node)
        {
            int count;

            return TryGetTagCount (node, out count) ? count : NoCount;
        }

        // ============================================================
        //  Исполнитель
        // ============================================================
        //
        // Порядок проверок (зеркало дисциплины `NbtMoveLogic.TryMove`, но без «границы ряда»):
        //   1. узла нет (`null`)        → InvalidArgument (десктопного аналога нет; в `MainActivity`
        //                                  это снялось бы раньше — узел берётся из выделения);
        //   2. очистка недоступна типу  → NotClearable (модель бы молча выполнила no-op из
        //                                  `TagDataNode.cs:48-49` и ничего не изменила; честнее
        //                                  отказать ДО вызова, чем печатать `result=ok` впустую);
        //   3. `TagCount == 0`          → AlreadyEmpty, модель НЕ трогается (само `Clear()` тоже
        //                                  вышла бы по :109-110, но `removed` при этом обязан быть
        //                                  равен 0, а не `-1`: снимать было ЧТО измерить);
        //   4. единственный исполнитель мутации — `node.Clear()`.
        //
        // ВСЕ числа снимаются ДО мутации: `removed` — это `TagCount` ДО (`TagCount` ПОСЛЕ всегда 0, и
        // по нему вызывающий код печатает `new=`). Пост-условие проверяется ФАКТИЧЕСКИМ замером
        // после вызова модели, а не догадкой: при `Applied` `removed` обязан равняться числу снятых
        // элементов, а остаток — нулю.
        //
        // Возврат `true` — только `Applied`. `false` — модель НЕ тронута (никаких побочных
        // эффектов: ни флагов, ни изменения детей), ровно как десктопная дисциплина отказа.
        public static bool TryClear (DataNode node, out ClearOp op, out int removed)
        {
            int remaining;

            return TryClear (node, out op, out removed, out remaining);
        }

        // Тот же исполнитель, но с замером остатка: `removed` — число элементов ДО, `remaining` —
        // число элементов ПОСЛЕ. Именно эту пару берёт вызывающий код для полей `old=`/`new=` строки
        // `NBTE-CLEAR`, поэтому в логе нет ни одного выдуманного числа:
        //   Applied        — `removed` = `TagCount` ДО ( > 0 ), `remaining` = 0;
        //   AlreadyEmpty   — `removed` = 0, `remaining` = 0 (нечего снимать, но измерить есть что);
        //   NotClearable / NodeNotFound / InvalidArgument — оба `NoCount` (-1): снять было нечего.
        public static bool TryClear (DataNode node, out ClearOp op, out int removed, out int remaining)
        {
            op = ClearOp.InvalidArgument;
            removed = NoCount;
            remaining = NoCount;

            if (node == null) {
                op = ClearOp.InvalidArgument;

                return false;
            }

            // 2. «нельзя очистить в принципе» — нет реального переопределения `Clear()`
            TagDataNode.Container container = node as TagDataNode.Container;

            if (container == null || !container.IsOrderedContainer) {
                op = ClearOp.NotClearable;

                return false;
            }

            // 3. пустой список — отказ-без-изменения, ОТДЕЛЬНЫЙ от NotClearable
            int before = container.TagCount;

            if (before < 0) {
                // TagCount не снялся, хотя контейнер на месте: несогласованность входных данных —
                // выдумывать число здесь нельзя (модель не тронута)
                op = ClearOp.InvalidArgument;

                return false;
            }

            removed = before;

            if (before == 0) {
                op = ClearOp.AlreadyEmpty;
                remaining = 0;

                return false;
            }

            // 4. единственный исполнитель — модель (ничего не «доделываем» за неё)
            container.Clear();

            int after = TagCountOf (node);
            remaining = after < 0 ? 0 : after;

            op = ClearOp.Applied;

            return true;
        }

        // Разыменование пути + очистка: форма для скриптового входа `nbte-act clearlist:<путь>`.
        // Путь ищется тем же `NbtEditScript.FindByPath`, что и остальные виды `nbte-act` (он обязан
        // раскрыть КАЖДЫЙ проходимый узел, иначе дети не видны — report.md §6). Неразыменованный
        // путь → `NodeNotFound` (тот же смысл, что отказ `FindByPath` в S8…S12a).
        public static bool TryClearByPath (DataNode docRoot, string path, out ClearOp op, out int removed)
        {
            int remaining;
            string resolveError;

            return TryClearByPath (docRoot, path, out op, out removed, out remaining, out resolveError);
        }

        // Расширенная форма того же входа: плюс `remaining` (для `new=`) и `resolveError` — диагноз
        // разыменования (`node path is required` при пустом пути/корне, иначе диагноз `Expand()` из
        // `FindByPath`). Печати отсюда нет: `NBTE-FAIL` формирует и печатает вызывающий код.
        public static bool TryClearByPath (DataNode docRoot, string path, out ClearOp op, out int removed,
                                           out int remaining, out string resolveError)
        {
            op = ClearOp.NodeNotFound;
            removed = NoCount;
            remaining = NoCount;
            resolveError = null;

            if (docRoot == null || string.IsNullOrEmpty (path)) {
                op = ClearOp.InvalidArgument;
                resolveError = NodePathRequiredError;

                return false;
            }

            DataNode node = NbtEditScript.FindByPath (docRoot, path, out resolveError);

            if (node == null) {
                op = ClearOp.NodeNotFound;

                return false;
            }

            return TryClear (node, out op, out removed, out remaining);
        }

        // ============================================================
        //  Тексты отказа и их токены для поля `error=`
        // ============================================================
        //
        // Человекочитаемый текст — для диагноза вызывающего кода (`NBTE-FAIL clear <текст>`, как
        // `NBTE-FAIL move <текст>` фазы S12a). Печати отсюда нет.
        public static string ErrorText (ClearOp op, string nodePath)
        {
            switch (op) {
                case ClearOp.NotClearable:
                    return NotClearableError;
                case ClearOp.AlreadyEmpty:
                    return AlreadyEmptyError;
                case ClearOp.NodeNotFound:
                    return NodeNotFoundError + ": " + (string.IsNullOrEmpty (nodePath) ? "-" : nodePath);
                case ClearOp.InvalidArgument:
                    return NodeRequiredError;
                default:
                    return "";
            }
        }

        // Канонические тексты отказа (один источник истины: их же проверяет зонд).
        public const string NotClearableError = "not clearable";
        public const string AlreadyEmptyError = "already empty";
        public const string NodeNotFoundError = "node not found";
        public const string NodeRequiredError = "node required";

        // Текст для входа по пути, когда искать было негде (пустой путь или пустой корень) — та же
        // формулировка, что у исполнителей `nbte-act` фаз S11a/S11b/S12a.
        public const string NodePathRequiredError = "node path is required";

        // Короткий токен БЕЗ пробелов для поля `error=` строки `NBTE-CLEAR`: алфавит токена — только
        // строчные латинские буквы (его же проверяет `NbtProbeLog.ClearRx`).
        public static string ErrorToken (ClearOp op)
        {
            switch (op) {
                case ClearOp.Applied:
                    return "";
                case ClearOp.AlreadyEmpty:
                    return "alreadyempty";
                case ClearOp.NotClearable:
                    return "notclearable";
                case ClearOp.NodeNotFound:
                    return "notfound";
                case ClearOp.InvalidArgument:
                    return "badarg";
                default:
                    return "fail";
            }
        }

        // Токен самого исхода для диагнозов/смоуков (в строке `NBTE-CLEAR` итог — `result=ok|fail`,
        // а это — полная классификация, удобная в `NBTE-FAIL` и в тексте статуса).
        public static string OpToken (ClearOp op)
        {
            switch (op) {
                case ClearOp.Applied:
                    return "applied";
                case ClearOp.AlreadyEmpty:
                    return "alreadyempty";
                case ClearOp.NotClearable:
                    return "notclearable";
                case ClearOp.NodeNotFound:
                    return "notfound";
                case ClearOp.InvalidArgument:
                    return "badarg";
                default:
                    return "fail";
            }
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
