using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика множественного выбора и пакетного удаления (фаза S11b).
    //
    // Файл, как и остальные чистые слои Android-слоя (`NbtEditLogic.cs`, `NbtEditScript.cs`,
    // `NbtSearchLogic.cs`, `NbtHexModel.cs`, `NbtConfirmLogic.cs`), НЕ содержит ни одной зависимости
    // от `Mono.Android`/`Java.*`: только `System`, `System.Collections.Generic`,
    // `System.Globalization`, `System.Text` и платформо-независимая модель `NBTExplorer.Model`.
    // Поэтому его проверяет headless-зонд `scripts\verify\s11bprobe` ТЕМ ЖЕ исходником, что
    // собирается в APK (ловушка «зонд проверяет копию» зафиксирована в report.md §6).
    //
    // Печати логов здесь НЕТ вовсе: формат `NBTE-*` живёт только в `NbtProbeLog.cs`, а строки
    // печатает активность в одной точке (то же правило, что у строки подтверждения фазы S11a).
    //
    // ============================================================
    //  Откуда перенесена групповая семантика (десктоп, референс)
    // ============================================================
    //
    // Десктопная цепочка удаления выделенного (ТОЛЬКО чтение, десктоп не правится):
    //   `NBTExplorer\Controllers\NodeTreeController.cs:350-356`  `DeleteSelection ()` →
    //       `DeleteNode(_multiTree.SelectedNodes)`
    //   `:299-324`  `private bool DeleteNode (IList<TreeNode> nodes)` — гейт `CanOperateOnNodesEx`
    //       с флагом `elideChildren`; если `elideChildren == true` → `nodes = ElideChildren (nodes)`;
    //       далее цикл `dataNode.DeleteNode()` + `UpdateNodeText(node.Parent)`
    //   `:996-1000`  `Predicates.DeleteNodePred (DataNode, out GroupCapabilities)`
    //   `:1053-1065` `CanOperateOnSelection` / `CanOperateOnNodes`
    //   `:1067-1094` `CanOperateOnNodesEx` — пересечение `caps &=`, смешивание флага
    //       `ElideChildren` → отказ, `nodes.Count > 1 && !SufficientCapabilities (nodes, caps)` → отказ
    //   `:1096-1117` `ElideChildren` — узел выпадает из списка, если ЛЮБОЙ его предок тоже в списке
    //   `:1119-1132` `CommonContainer` — сравнение `DataNode.Parent` (ссылкой)
    //   `:1134-1147` `CommonType` — сравнение точного `GetType()`
    //   `:1149-1165` `SufficientCapabilities` — четыре ветки (общий контейнер / общий тип)
    // Все эти куски перенесены СЮДА один-в-один, без «улучшений»; в комментариях — номера строк
    // оригинала. Саму модель `NBTModel/**` эти правила не касаются: единственная точка, откуда
    // берутся флаги, — `DataNode.DeleteNodeCapabilities` (`NBTModel\Data\Nodes\DataNode.cs:326-329`)
    // и `DataNode.CanDeleteNode` (`:262-265`); перечень флагов —
    // `NBTModel\Data\Nodes\NodeCapabilities.cs:20-30`.
    //
    // ЧЕМ ЭТО ОТЛИЧАЕТСЯ ОТ ДЕСКТОПА (осознанно, см. раздел «Тексты» ниже):
    //   1. подтверждений удаления на десктопе НЕТ ВОВСЕ — окно `Confirm Delete` и строки
    //      `NBTE-DELCONFIRM`/`NBTE-BATCHDEL` это Android-дополнение, а не паритет;
    //   2. множественный выбор на десктопе делает вендорский `Vendor\MultiSelectTreeView\`
    //      (WinForms), здесь — `NbtSelection` над каноническими путями модели, а роль
    //      «Ctrl+клик» играет долгий тап по строке дерева.
    internal static class NbtBatchLogic
    {
        // ============================================================
        //  Тексты подтверждения удаления (Android-дополнение)
        // ============================================================
        //
        // Собственного десктопного канона у этих строк нет: десктоп (`NodeTreeController.cs:350-356`
        // → `:299-324`) удаляет выделенное БЕЗ вопроса. Константы живут ЗДЕСЬ, `AndroidFormHost`
        // только берёт их в окно (`ConfirmDelete`), текст нигде больше не дублируется.
        public const string DeleteTitle = "Confirm Delete";

        // Один тег — вопрос в единственном числе (без счётчика).
        public const string DeleteSingleMessage = "Delete the selected tag?";

        // Несколько тегов — вопрос с числом удаляемых. `{0}` — число запрошенных тегов.
        public const string DeletePluralFormat = "Delete the {0} selected tags?";

        // Канон вопроса по числу выбранных тегов. `count <= 0` — `null`: спрашивать не о чем,
        // окна показывать нельзя (диагноз в этом случае печатает вызывающий код).
        public static string DeleteMessage (int count)
        {
            if (count <= 0)
                return null;

            if (count == 1)
                return DeleteSingleMessage;

            return string.Format (CultureInfo.InvariantCulture, DeletePluralFormat, count);
        }

        // ============================================================
        //  Множественный выбор: `NbtSelection`
        // ============================================================
        //
        // Выбор хранит НЕ ссылки на узлы, а канонические пути `DataNode.NodePath` — ровно ту форму,
        // которую печатает `NBTE-SELECT` и которую разбирает `NbtEditScript.FindByPath`
        // (`/level.dat/Data/GameRules`). Это единственный путь, который выживает после мутации
        // модели: удалённый узел теряет `Parent` и `NodePath`, а ссылка из списка строков уже нет.
        //
        // Порядок `Paths` детерминирован: порядок ДОБАВЛЕНИЯ (старые первыми), первичный узел его
        // НЕ переставляет. `Primary` — аналог «основного» выбранного узла десктопа (то, что
        // десктопный `_multiTree.SelectedNode` возвращает при множественном выборе): от него
        // считаются одиночные операции `Edit`/`Rename`/`Copy`/`Cut`/`Paste`.
        public sealed class NbtSelection
        {
            private readonly List<string> _paths = new List<string> ();
            private string _primary;
            private long _version;

            // Счётчик ИЗМЕНЕНИЙ набора (не количества): растёт при каждой реально изменившей набор
            // операции. Нужен, чтобы не пересчитывать возможности и подсветку при пустом изменении,
            // и чтобы зонд мог проверить идемпотентность `Add`/`Remove`.
            public long Version {
                get { return _version; }
            }

            public int Count {
                get { return _paths.Count; }
            }

            public bool IsEmpty {
                get { return _paths.Count == 0; }
            }

            // Путь первичного узла, либо `null` (набор пуст).
            public string Primary {
                get { return _primary; }
            }

            // Снимок путей в порядке добавления. Возвращается КОПИЯ: внешний код не может испортить
            // набор через индексатор.
            public List<string> Paths ()
            {
                return new List<string> (_paths);
            }

            public bool Contains (string path)
            {
                if (string.IsNullOrEmpty (path))
                    return false;

                return _paths.IndexOf (path) >= 0;
            }

            // ---- исход мутации набора: ОДНА точка истины вместо булева «да/нет» ----
            //
            // Булев возврат здесь запрещён осознанно: у операции выбора ровно РАЗНЫЕ исходы,
            // которые вызывающая сторона обязана различать, иначе лог врёт (проверено смоуком
            // фазы S11b на устройстве: `selectprimary` по уже первичному пути давал `false` и
            // активность печатала `NBTE-FAIL … not in selection`, хотя набор и состояние were
            // корректны). Поэтому API возвращает `SelectionOp`:
            //
            //   Applied          — состояние ИЗМЕНИЛОСЬ (добавлен путь, снят путь, сменился
            //                      первичный узел, набор очищен);
            //   NoChange         — запрос корректен, но менять нечего (путь уже в наборе и уже
            //                      первичный; очистка уже пустого набора). Это НЕ отказ: текущее
            //                      состояние и есть запрошенное;
            //   NotInSelection   — путь не входит в набор (снять или сделать первичным то, чего
            //                      не выбирали, нельзя). Это отказ;
            //   InvalidArgument  — аргумента нет вовсе (пустой/null путь). Отказ на уровне вызова.
            //
            // Счётчик `Version` поднимается ТОЛЬКО при `Applied`: «изменений не было» — значит,
            // счётчик не двигается (по нему активность решает, надо ли пересчитывать подсветку).
            public enum SelectionOp
            {
                Applied = 0,
                NoChange = 1,
                NotInSelection = 2,
                InvalidArgument = 3,
            }

            // Добавление пути в набор (первичным становится он же — «клик по строке» всегда
            // продвигает узел в первичные, иначе одиночные `Edit`/`Copy` работали бы над другим
            // тегом). Исходы: `InvalidArgument` (пустой путь), `NoChange` (путь уже в наборе И уже
            // первичный), иначе `Applied`.
            public SelectionOp Add (string path)
            {
                if (string.IsNullOrEmpty (path))
                    return SelectionOp.InvalidArgument;

                bool added = _paths.IndexOf (path) < 0;

                if (added)
                    _paths.Add (path);

                bool primaryChanged = _primary != path;

                if (primaryChanged)
                    _primary = path;

                if (!added && !primaryChanged)
                    return SelectionOp.NoChange;

                _version++;

                return SelectionOp.Applied;
            }

            // Снятие пути с набора. Первичным становится ПОСЛЕДНИЙ оставшийся в порядке
            // добавления (иначе первичный остаётся прежним). Исходы: `InvalidArgument`,
            // `NotInSelection` (пути в наборе нет — это отказ, а не «ничего не изменилось»),
            // `Applied`.
            public SelectionOp Remove (string path)
            {
                if (string.IsNullOrEmpty (path))
                    return SelectionOp.InvalidArgument;

                int index = _paths.IndexOf (path);

                if (index < 0)
                    return SelectionOp.NotInSelection;

                _paths.RemoveAt (index);
                _version++;

                if (_primary == path)
                    _primary = (_paths.Count > 0) ? _paths[_paths.Count - 1] : null;

                return SelectionOp.Applied;
            }

            // Переключение (роль Ctrl+клик на десктопе / долгий тап на дереве). Исход всегда
            // `Applied` (добавили либо сняли — это изменение), либо `InvalidArgument`.
            // Активность различает «добавили» и «сняли» сама, через `Contains` ДО вызова:
            // ей это нужно только для того, чтобы не печатать прежнюю строку выбора S8 там, где
            // выбор СНЯТ (та строка означает «узел выбран»).
            public SelectionOp Toggle (string path)
            {
                if (string.IsNullOrEmpty (path))
                    return SelectionOp.InvalidArgument;

                if (_paths.IndexOf (path) >= 0) {
                    _paths.RemoveAt (_paths.IndexOf (path));
                    _version++;

                    if (_primary == path)
                        _primary = (_paths.Count > 0) ? _paths[_paths.Count - 1] : null;

                    return SelectionOp.Applied;
                }

                _paths.Add (path);
                _primary = path;
                _version++;

                return SelectionOp.Applied;
            }

            // Сменить первичный узел, НЕ трогая состав набора. Название с `Try` — потому что
            // исход здесь ОТКАЗОМ возможен: сделать первичным невыбранный узел нельзя (иначе
            // `Edit`/`Copy`/`Paste` работали бы над тем, что не подсвечено).
            // Исходы: `InvalidArgument`, `NotInSelection` (отказ), `NoChange` (уже первичный —
            // состояние и есть запрошенное), `Applied`.
            public SelectionOp TrySetPrimary (string path)
            {
                if (string.IsNullOrEmpty (path))
                    return SelectionOp.InvalidArgument;

                if (_paths.IndexOf (path) < 0)
                    return SelectionOp.NotInSelection;

                if (_primary == path)
                    return SelectionOp.NoChange;

                _primary = path;
                _version++;

                return SelectionOp.Applied;
            }

            // ФАЗА S12a-2: ЗАМЕНА ОДНОГО ПУТИ В НАБОРЕ без изменения его состава.
            //
            // Зачем нужен именно этот шов: набор хранит КАНОНИЧЕСКИЕ СТРОКИ путей, а у детей
            // `TAG_List` сегмент пути — ТЕКУЩИЙ ИНДЕКС (`TagDataNode.cs:217-229`, замерено s12probe:
            // `/…/Pos/1` ПОСЛЕ перемещения вверх становится `/…/Pos/0`). После `TryMove` строка
            // `Pos/1` в наборе начинает описывать ДРУГОЙ узел (тот, что сдвинулся на позицию 1),
            // то есть подсветка и групповые гейты начали бы работать над чужим тегом. Десктоп эту
            // проблему не видит: его `SelectedNodes` держат ССЫЛКИ на `TreeNode`, а роль «пересборки
            // путей» выполняют `RefreshChildNodes` + `OnSelectionInvalidated`
            // (`NodeTreeController.cs:509-510`). Здесь ссылки запрещены контрактом набора (путь
            // обязан переживать мутацию), поэтому путь корректируется ЯВНО — одной заменой в
            // `MoveNodeCore` после успеха.
            //
            // Возврат — булев, а НЕ `SelectionOp`: исходов у замены ровно два («заменили» /
            // «отказали»), и ни один из них не является пользовательским событием выбора — строки
            // `NBTE-SELECT` при этом не печатается (состав набора НЕ менялся, правило «одна строка
            // на изменение» соблюдает сама замена без отчёта).
            //
            // Отказ и его причины (изменение НЕ выполняется):
            //   • пустой/`null` любой аргумент          — аргумента нет;
            //   • `oldPath` нет в наборе                — менять нечего (например, узел не был
            //     выбран: это НЕ ошибка вызова, коррекция обязана быть тихой);
            //   • `oldPath == newPath`                  — путь не изменился (перемещение вне
            //     `TAG_List` меняет путь только у детей списка), изменения и роста `Version` нет;
            //   • `newPath` УЖЕ в наборе                — дубликант: набор не может хранить одну
            //     и ту же строку дважды (иначе `Contains`/`Paths` соврали бы о размере), замена
            //     запрещена.
            // При успехе меняется запись в её ЖИВОЙ позиции (порядок добавления сохранён), за
            //одно — `Primary`, если первичным был именно `oldPath`, и растёт `Version`
            // (набор реально изменился — подсветку и возможности надо пересчитать).
            public bool TryReplacePath (string oldPath, string newPath)
            {
                if (string.IsNullOrEmpty (oldPath) || string.IsNullOrEmpty (newPath))
                    return false;

                int index = _paths.IndexOf (oldPath);

                if (index < 0)
                    return false;

                if (oldPath == newPath)
                    return false;

                if (_paths.IndexOf (newPath) >= 0)
                    return false;

                _paths[index] = newPath;

                if (_primary == oldPath)
                    _primary = newPath;

                _version++;

                return true;
            }

            // Полный сброс набора (смена документа, выход из дерева, `Done`, `selectclear`).
            // Исходы: `Applied` (набор был непустым) | `NoChange` (уже пуст). Отказа у сброса нет.
            public SelectionOp Clear ()
            {
                if (_paths.Count == 0 && _primary == null)
                    return SelectionOp.NoChange;

                _paths.Clear ();
                _primary = null;
                _version++;

                return SelectionOp.Applied;
            }

            // Строка для диагнозов и статусной строки: пути через запятую, `-` для пустого набора.
            public string Describe ()
            {
                if (_paths.Count == 0)
                    return "-";

                StringBuilder sb = new StringBuilder ();

                for (int i = 0; i < _paths.Count; i++) {
                    if (i > 0)
                        sb.Append (',');

                    sb.Append (_paths[i]);
                }

                return sb.ToString ();
            }
        }

        // ============================================================
        //  Групповая семантика: порт десктопных предикатов
        // ============================================================

        // Копия `Predicates.DeleteNodePred` (`NodeTreeController.cs:996-1000`) БЕЗ «улучшений»:
        //     GroupCapabilities DeleteNodePred (DataNode dataNode, out GroupCapabilities caps)
        //     {
        //         caps = dataNode.DeleteNodeCapabilities;
        //         return (dataNode != null) && dataNode.CanDeleteNode;
        //     }
        // Порядок обращений сохранён: `caps` снимается ДО проверки на `null` (в оригинале ровно так;
        // на `null` это дало бы NRE — в нашем цикле `null` отсекается раньше, как и в оригинале:
        // `:1073-1074`).
        public static bool DeleteNodePred (DataNode dataNode, out GroupCapabilities caps)
        {
            caps = GroupCapabilities.Single;

            if (dataNode == null)
                return false;

            caps = dataNode.DeleteNodeCapabilities;

            return dataNode.CanDeleteNode;
        }

        // Копия `CanOperateOnNodesEx` (`NodeTreeController.cs:1067-1094`) для списка узлов модели
        // (вместо `IList<TreeNode>` десктопа). Логика один-в-один:
        //   • старт с `GroupCapabilities.All` и `elideChildren = null` (:1069-1070);
        //   • предикат на каждом узле, отказ при первом же `false` (:1078-1079);
        //   • ПЕРЕСЕЧЕНИЕ флагов `caps &= dataCaps` (:1081);
        //   • флаг «схлопывать детей» берётся из `DeleteNodeCapabilities` НЕЗАВИСИМО от переданного
        //     предиката (:1083 — десктопный нюанс, сохранён как есть); первое снятие задаёт эталон,
        //     любое расхождение → отказ (:1084-1087);
        //   • `nodes.Count > 1` → обязательная проверка `SufficientCapabilities` (:1090-1091).
        // Возврат: `true` — группа допустима. `reason` — диагноз для logcat-строки (Android-часть;
        // десктоп диагностикой не озабочен, он просто возвращает `false`).
        public static bool CanOperateOnNodesEx (IList<DataNode> nodes, out bool? elideChildren, out string reason)
        {
            reason = null;
            GroupCapabilities caps = GroupCapabilities.All;
            elideChildren = null;

            if (nodes == null || nodes.Count == 0) {
                // у десктопа пустой список — это «нет выделенных узлов» (`:350-356` проверяет
                // `_multiTree.SelectedNodes` до вызова); здесь тот же смысл фиксируется явно
                reason = "no nodes selected";
                return false;
            }

            for (int i = 0; i < nodes.Count; i++) {
                DataNode dataNode = nodes[i];

                if (dataNode == null) {
                    // десктоп отсекает это проверкой `!(node.Tag is DataNode)` (:1073-1074), до
                    // предиката; диагноз здесь тот же по смыслу
                    reason = "node is not a data node";
                    return false;
                }

                GroupCapabilities dataCaps;

                if (!DeleteNodePred (dataNode, out dataCaps)) {
                    reason = "delete refused (not deletable): " + NodePathText (dataNode);
                    return false;
                }

                caps &= dataCaps;

                // десктопный нюанс (:1083): флаг берётся из `DeleteNodeCapabilities`, каким бы
                // предикат ни передали в `CanOperateOnNodesEx`
                bool elideChildrenFlag = (dataNode.DeleteNodeCapabilities & GroupCapabilities.ElideChildren) == GroupCapabilities.ElideChildren;

                if (elideChildren == null)
                    elideChildren = elideChildrenFlag;

                if (elideChildren != elideChildrenFlag) {
                    reason = "mixed ElideChildren capability at " + NodePathText (dataNode);
                    return false;
                }
            }

            if (nodes.Count > 1 && !SufficientCapabilities (nodes, caps)) {
                reason = "insufficient group capabilities: common=" + CapsText (caps) +
                         " container=" + CommonContainer (nodes) + " type=" + CommonType (nodes);
                return false;
            }

            return true;
        }

        // Копия `ElideChildren` (`NodeTreeController.cs:1096-1117`): узел выпадает из списка, если
        // ЛЮБОЙ его предок присутствует в том же списке. Десктоп идёт вверх по `TreeNode.Parent`
        // (:1101-1110) — дереву представления; здесь тот же обход по `DataNode.Parent` — дереву
        // модели, потому что представления-дерева в Android-слое нет (плоский `ListView`).
        // Порядок результата — порядок исходного списка (детерминизм сохранён).
        public static IList<DataNode> ElideChildren (IList<DataNode> nodes)
        {
            List<DataNode> filtered = new List<DataNode> ();

            if (nodes == null)
                return filtered;

            foreach (DataNode node in nodes) {
                DataNode parent = (node != null) ? node.Parent : null;
                bool foundParent = false;

                while (parent != null) {
                    if (ContainsReference (nodes, parent)) {
                        foundParent = true;
                        break;
                    }

                    parent = parent.Parent;
                }

                if (!foundParent)
                    filtered.Add (node);
            }

            return filtered;
        }

        // Копия `CommonContainer` (`NodeTreeController.cs:1119-1132`): сравнение `DataNode.Parent`
        // ССЫЛКОЙ (не путём), включая первый узел, задающий эталон.
        public static bool CommonContainer (IEnumerable<DataNode> nodes)
        {
            DataNode container = null;

            foreach (DataNode node in nodes) {
                if (node == null)
                    return false;

                if (container == null)
                    container = node.Parent;

                if (!ReferenceEquals (container, node.Parent))
                    return false;
            }

            return true;
        }

        // Копия `CommonType` (`NodeTreeController.cs:1134-1147`): сравнение ТОЧНОГО `GetType()`.
        public static bool CommonType (IEnumerable<DataNode> nodes)
        {
            Type datatype = null;

            foreach (DataNode node in nodes) {
                if (node == null)
                    return false;

                Type current = node.GetType ();

                if (datatype == null)
                    datatype = current;

                if (datatype != current)
                    return false;
            }

            return true;
        }

        // Копия `SufficientCapabilities` (`NodeTreeController.cs:1149-1165`): четыре ветки
        // «общий контейнер / общий тип», каждая требует наличия СВОИХ битов в пересечении флагов.
        public static bool SufficientCapabilities (IEnumerable<DataNode> nodes, GroupCapabilities commonCaps)
        {
            bool commonContainer = CommonContainer (nodes);
            bool commonType = CommonType (nodes);

            bool pass = true;

            if (commonContainer && commonType)
                pass &= ((commonCaps & GroupCapabilities.SiblingSameType) == GroupCapabilities.SiblingSameType);
            else if (commonContainer && !commonType)
                pass &= ((commonCaps & GroupCapabilities.SiblingMixedType) == GroupCapabilities.SiblingMixedType);
            else if (!commonContainer && commonType)
                pass &= ((commonCaps & GroupCapabilities.MultiSameType) == GroupCapabilities.MultiSameType);
            else if (!commonContainer && !commonType)
                pass &= ((commonCaps & GroupCapabilities.MultiMixedType) == GroupCapabilities.MultiMixedType);

            return pass;
        }

        // ============================================================
        //  План удаления
        // ============================================================

        public sealed class DeletePlan
        {
            // Сколько тегов ЗАПРОШЕНО (размер набора выбора, ДО схлопывания детей).
            public int Requested;

            // Сколько из запрошенных удалось разыменовать в узлы модели.
            public int Resolved;

            // Сколько выпасть из списка из-за схлопывания детей (узел внутри уже удаляемого узла).
            public int Elided;

            // Счётчики исполнения — их заполняет вызывающий код (`MainActivity`), чтобы сводная
            // строка `NBTE-BATCHDEL` считалась по фактическим исходам удаления, а не по плану.
            public int Deleted;
            public int Failed;

            // Итог гейта: удалена ли группа целиком (без схлопывания детей) и вообще допустима ли она.
            public bool GatePassed;

            // Применено ли схлопывание детей (значение флага `elideChildren` из гейта).
            public bool ElideChildrenApplied;

            // Разыменованные узлы в порядке набора выбора (нужно для строк `NBTE-DELETE result=cancel`).
            public List<DataNode> SelectedNodes = new List<DataNode> ();

            // НЕ найденные пути (в порядке набора) — по ним печатается диагноз.
            public List<string> Missing = new List<string> ();

            // Узлы, которые реально будут удалены, в порядке удаления (после схлопывания детей).
            public List<DataNode> Targets = new List<DataNode> ();

            // Причины отказа (одна строка на причину; текст готов к полям лога).
            public List<string> Blocked = new List<string> ();

            // Короткий токен отказа: `""` (отказа нет), `empty`, `notfound`, `notdeletable`,
            // `elidemix`, `caps`. Нужен, чтобы зонд сверял причину, а не только факт.
            public string Refusal = "";

            // Сколько узлов реально будет удалено.
            public int TargetCount {
                get { return Targets.Count; }
            }

            public bool IsExecutable {
                get { return GatePassed && Targets.Count > 0; }
            }
        }

        // Собственно копия `DeleteNode (IList<TreeNode>)` (`NodeTreeController.cs:299-324`) БЕЗ
        // удаления: разыменование путей → гейт `CanOperateOnNodesEx` → `ElideChildren` при
        // `elideChildren == true` → список целей. Модель здесь ТОЛЬКО читается (`Expand()` внутри
        // `NbtEditScript.FindByPath` — обязательное раскрытие посещённых узлов), мутаций нет.
        public static DeletePlan BuildDeletePlan (DataNode docRoot, NbtSelection selection)
        {
            return BuildDeletePlan (docRoot, (selection != null) ? selection.Paths () : null);
        }

        public static DeletePlan BuildDeletePlan (DataNode docRoot, IEnumerable<string> paths)
        {
            DeletePlan plan = new DeletePlan ();

            List<string> wanted = new List<string> ();

            if (paths != null) {
                foreach (string path in paths) {
                    if (!string.IsNullOrEmpty (path))
                        wanted.Add (path);
                }
            }

            plan.Requested = wanted.Count;

            if (wanted.Count == 0) {
                plan.Refusal = "empty";
                plan.Blocked.Add ("no nodes selected");
                return plan;
            }

            if (docRoot == null) {
                plan.Refusal = "notfound";
                plan.Blocked.Add ("document is not open");

                foreach (string path in wanted)
                    plan.Missing.Add (path);

                return plan;
            }

            // Разыменование КАЖДОГО запрошенного пути от корня документа. `NbtEditScript.FindByPath`
            // вызывает обязательный `Expand()` на посещённых узлах (ленивое чтение модели), поэтому
            // список детей появляется там, где десктоп его уже видит в дереве представления.
            for (int i = 0; i < wanted.Count; i++) {
                string path = wanted[i];
                string error;
                DataNode found = NbtEditScript.FindByPath (docRoot, path, out error);

                if (found == null) {
                    plan.Missing.Add (path);
                    plan.Blocked.Add ("node not found: " + path);
                    continue;
                }

                plan.SelectedNodes.Add (found);
                plan.Resolved++;
            }

            if (plan.Missing.Count > 0) {
                // Десктоп такой ветки не имеет: его список узлов приходит из представления и заведомо
                // существует. Здесь путь мог стать недействительным между выбором и удалением, и
                // «удалить что-то одно из набора молча» — тихая потеря данных, поэтому отказ всего
                // запроса (семантика десктопного `return false` при первом же отказе предиката).
                plan.Refusal = "notfound";
                return plan;
            }

            bool? elideChildren;
            string reason;

            plan.GatePassed = CanOperateOnNodesEx (plan.SelectedNodes, out elideChildren, out reason);

            if (!plan.GatePassed) {
                plan.Refusal = RefusalToken (reason);

                if (!string.IsNullOrEmpty (reason))
                    plan.Blocked.Add (reason);

                return plan;
            }

            // `:305-306` — схлопывание детей применяется ТОЛЬКО при `elideChildren == true`
            // (`bool?`, а не `bool`: значение `null` для пустого списка тоже означает «не применять»)
            if (elideChildren == true) {
                plan.ElideChildrenApplied = true;
                plan.Targets = new List<DataNode> (ElideChildren (plan.SelectedNodes));
                plan.Elided = plan.SelectedNodes.Count - plan.Targets.Count;
            } else {
                plan.Targets = new List<DataNode> (plan.SelectedNodes);
                plan.Elided = 0;
            }

            return plan;
        }

        // Токен сводной строки `NBTE-BATCHDEL result=…`. Чистая функция, чтобы зонд проверял её
        // отдельно от потоковой обвязки:
        //   cancel  — подтверждения нет (пользователь отказал);
        //   fail    — группа не допущена гейтом либо не удалён ни один узел;
        //   partial — есть и успешные, и проваленные удаления;
        //   ok      — всё, что должно было удалиться, удалено (схлопнутые дети не считаются провалом).
        public static string ResultToken (bool accepted, bool gatePassed, int requested, int deleted, int failed, int elided)
        {
            if (!accepted)
                return "cancel";

            if (!gatePassed)
                return "fail";

            if (failed > 0)
                return (deleted > 0) ? "partial" : "fail";

            if (deleted == 0)
                return "fail";

            return ((deleted + elided) >= requested) ? "ok" : "partial";
        }

        // ============================================================
        //  ФАЗА S17: collector всех потомков узла (для пункта меню «Select all»)
        // ============================================================
        //
        // Collector НЕ мутирует набор выбора — только собирает канонические пути `NodePath`
        // всех ПОТОМКОВ узла (ВСЕХ, рекурсивно, в порядке DFS pre-order в порядке модели),
        // БЕЗ самого узла. Парная семантика с `SelectChildren` (S16): прямые потомки против
        // всех потомков; набор выбора продвигает вызывающий код (`MainActivity.SelectAllCore`
        // — на каждый собранный путь тот же core, что у скриптового `selectadd:`).
        //
        // Ленивое чтение: у свёрнутого ребёнка дети могли ещё не быть прочитаны, поэтому на
        // каждом ребёнке вызывается `Expand ()` (тот же приём, что у `SelectChildrenCore` в
        // `MainActivity`; исключение ленивого чтения на битом поддереве диагностирует
        // вызывающий код — здесь печати нет вовсе, правило файла).
        //
        // Возвращает число ДОБАВЛЕННЫХ путей; сам узел в список НЕ включается.
        public static int CollectDescendantPaths (DataNode node, List<string> paths)
        {
            if (node == null || paths == null)
                return 0;

            int added = 0;

            foreach (DataNode child in node.Nodes) {
                // Ленивое чтение ребёнка (рабочий поток вызывающего кода).
                child.Expand ();

                paths.Add (child.NodePath);
                added++;

                // Рекурсия в детей ребёнка: DFS pre-order (ребёнок раньше своих потомков).
                added += CollectDescendantPaths (child, paths);
            }

            return added;
        }

        // ---- служебные мелочи ----

        // Ссылочное «в списке» — ровно как `nodes.Contains (parent)` у десктопа (:1105): `Contains`
        // по `IList<TreeNode>` сравнивает ссылки (у `TreeNode` нет переопределённого `Equals`).
        private static bool ContainsReference (IList<DataNode> nodes, DataNode node)
        {
            for (int i = 0; i < nodes.Count; i++) {
                if (ReferenceEquals (nodes[i], node))
                    return true;
            }

            return false;
        }

        // Диагнозы: путь узла модели, `-` вместо пустого (то же, что делает `Safe (Fallback (…))`
        // в логере, — здесь без санитайза, потому что печать не отсюда).
        private static string NodePathText (DataNode node)
        {
            if (node == null || string.IsNullOrEmpty (node.NodePath))
                return "-";

            return node.NodePath;
        }

        // Флаги в диагнозе — в шестнадцатеричной форме без культуры (`0x1c`), чтобы текст строки
        // не зависел от локали гостя.
        private static string CapsText (GroupCapabilities caps)
        {
            return "0x" + ((int)caps).ToString ("X", CultureInfo.InvariantCulture);
        }

        // Причина отказа → короткий токен для поля `Refusal` плана удаления.
        private static string RefusalToken (string reason)
        {
            if (string.IsNullOrEmpty (reason))
                return "";

            if (reason.StartsWith ("no nodes selected", StringComparison.Ordinal))
                return "empty";

            if (reason.StartsWith ("delete refused", StringComparison.Ordinal))
                return "notdeletable";

            if (reason.StartsWith ("node is not a data node", StringComparison.Ordinal))
                return "notdeletable";

            if (reason.StartsWith ("mixed ElideChildren", StringComparison.Ordinal))
                return "elidemix";

            if (reason.StartsWith ("insufficient group capabilities", StringComparison.Ordinal))
                return "caps";

            return "";
        }
    }
}
