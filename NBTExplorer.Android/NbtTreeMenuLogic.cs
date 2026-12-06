using System;
using System.Collections.Generic;
using System.Text;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика КОНТЕКСТНОГО МЕНЮ узла дерева — фаза S13.
    //
    // Файл, как и остальные чистые слои Android-слоя (`NbtEditLogic.cs`, `NbtEditScript.cs`,
    // `NbtSearchLogic.cs`, `NbtHexModel.cs`, `NbtConfirmLogic.cs`, `NbtBatchLogic.cs`,
    // `NbtMoveLogic.cs`, `NbtClearLogic.cs`), НЕ содержит ни одной зависимости от
    // `Mono.Android`/`Java.*` и от `System.Drawing`: только `System`, `System.Collections.Generic`
    // и платформо-независимая модель `NBTExplorer.Model`. Поэтому его проверяет headless-зонд
    // `scripts\verify\s13probe` ТЕМ ЖЕ исходником, который собирается в APK (ловушка «зонд
    // проверяет копию» — report.md §6).
    //
    // Печати логов здесь НЕТ вовсе: формат `NBTE-MENU` живёт только в `NbtProbeLog.cs`, строку
    // печатает вызывающий код (`MainActivity.MenuCore`, единая точка, как у S11a/S11b/S12a/S12b).
    // Здесь только СОСТАВ меню и тексты отказа.
    //
    // ============================================================
    //  ДЕСКТОПНЫЙ ЭТАЛОН (переносится КАНИБАЛ, с двумя осознанными девиациями)
    // ============================================================
    //
    // `NBTExplorer\Controllers\NodeTreeController.cs:804-851` (`BuildNodeContextMenu`):
    //   • у узла ЕСТЬ дети (`node.HasUnexpandedChildren || node.Nodes.Count > 0`):
    //       раскрыт (`frontNode.IsExpanded`) → `&Collapse` (жирным) + separator +
    //         `Expand C&hildren` + `Expand &Tree`;
    //       свёрнут → `&Expand` (жирным);
    //   • `node.CanReoderNode` (опечатка живёт В МОДЕЛИ, `DataNode.cs:287`) → `Move &Up`
    //     (`Enabled = node.CanMoveNodeUp`) + `Move &Down` (`Enabled = node.CanMoveNodeDown`);
    //   • `node is DirectoryDataNode` → separator + `Open in E&xplorer`;
    //   • пустое меню → `null` (меню нет вовсе).
    //
    // Девиации Android-адаптации (решения координатора, спека S13 п.«Решения» 1-3):
    //   1. `Open in E&xplorer` НЕ переносится: в режиме дерева `DirectoryDataNode` не
    //      встречается (каталоги — только в браузере файлов), переносить нечего;
    //   2. серых состояний во фреймворковом `AlertDialog` нет, поэтому `Move Up`/`Move Down`
    //      входят в меню ВСЕГДА, когда узел `CanReoderNode`; граница ряда и прочие отказы
    //      остаются на ядре перемещения (`NbtMoveLogic.TryMove` → `NBTE-MOVE … error=outrange`);
    //   3. триггер — кнопка `Menu` третьего ряда панели действий, объект — первичный выбранный
    //      узел; одиночный гейт НЕ вводится: десктопное меню работает и при групповом выборе.
    //
    // Тексты пунктов — человеческие тексты десктопа БЕЗ мнемоник (`&`) и с КАПИТАЛИЗАЦИЕЙ
    // десктопа (`Collapse`, `Expand`, `Expand Children`, `Expand Tree`, `Move Up`, `Move Down`):
    // это тексты ДИАЛОГА (не подписи кнопок), поэтому в `strings.xml` их нет — канон живёт здесь.
    //
    // ФАЗА S16: в меню добавлен пункт `SelectChildren` (`Select children`) — Android-дополнение
    // (десктопного аналога нет): выбрать ВСЕХ прямых детей узла. Включение — у узла ЕСТЬ дети
    // (`HasUnexpandedChildren || Nodes.Count > 0`), пункт идёт ПОСЛЕ move-пунктов; лист без
    // детей пункт не получает. Исполнение — `MainActivity.SelectChildrenCore` (рабочий поток):
    // на каждого прямого ребёнка — тот же core, что у скриптового `selectadd:` (строка
    // `NBTE-SELECT … action=add …`), затем одна пересборка `NBTE-TREE`; вид скриптового
    // `nbte-act` НЕ вводился (whitelist `NbtEditScript.AllKinds` = 30 не менялся).
    //
    // ФАЗА S17: в меню добавлен пункт `SelectAll` (`Select all`) — Android-дополнение (десктопного
    // канона «select all» для дерева НЕТ: единственный SelectAll на десктопе — вендорский
    // `Be.Windows.Forms.HexBox`, на Android уже реализован кнопкой `selall`): выбрать ВСЕХ
    // ПОТОМКОВ узла (рекурсивно, DFS в порядке модели, БЕЗ самого узла). Парная семантика с
    // `SelectChildren`: `Select children` = прямые потомки, `Select all` = все потомки.
    // Включение — тот же гейт, что у `SelectChildren` (у узла ЕСТЬ дети), пункт идёт ПОСЛЕ
    // `SelectChildren` (порядок: expand-блок, move-блок, SelectChildren, SelectAll — от узкого
    // к широкому); лист без детей пункт не получает (отказ `no menu items` не меняется).
    // Исполнение — `MainActivity.SelectAllCore` (рабочий поток): collector
    // `NbtBatchLogic.CollectDescendantPaths`, затем на каждый собранный путь тот же core, что у
    // скриптового `selectadd:` (строка `NBTE-SELECT … action=add …`), и одна пересборка
    // `NBTE-TREE`; вид скриптового `nbte-act` НЕ вводился (whitelist `AllKinds` = 30 не менялся).
    //
    // ============================================================
    //  Что читает модель (единственный источник фактов; модель НЕ правится)
    // ============================================================
    //
    //   • `DataNode.HasUnexpandedChildren` (`NBTModel\Data\Nodes\DataNode.cs:208-211`, база = false;
    //     `TagDataNode.cs:68-71` = `!IsExpanded && TagCount > 0`; `NbtFileDataNode.cs:94-97`,
    //     `RegionFileDataNode.cs:57-60`, `RegionChunkDataNode.cs:50-53`, `DirectoryDataNode.cs:48-51`
    //     = `!IsExpanded`) — признак «есть ли у узла дети». У file/region/directory-узлов чтение
    //     может потребовать файловой системы (ленивое чтение в `ExpandCore`), поэтому состав меню
    //     считает ТОЛЬКО рабочий поток (гейт `ActionState.CanMenu` в `CaptureActionState`);
    //   • `DataNode.Nodes.Count` (`DataNode.cs:73-76`) — уже прочитанные дети (после `Expand ()`);
    //   • `DataNode.CanReoderNode` (`DataNode.cs:287-290`, опечатка живёт в модели): истина у
    //     `TagDataNode.Container` только при `TagParent.IsOrderedContainer` (`TagDataNode.cs:63`),
    //     то есть у детей `TAG_List`;
    //   • `DataNode.IsExpanded` (`DataNode.cs:124-128`) — флаг модели, IO не читает.
    //
    internal static class NbtTreeMenuLogic
    {
        // ============================================================
        //  Константы отказов (канон как в соседних слоях: тексты короткие, без пробелов в токенах)
        // ============================================================

        // Узел не даёт меню вовсе: детей нет и перемещать нечего (десктоп в этом случае возвращает
        // `null` — `NodeTreeController.cs:850`, меню не показывается).
        public const string NoMenuItemsError = "no menu items";

        // Узел не задан (`null`): десктопный аналог — `if (node == null) return null;`
        // (`NodeTreeController.cs:806-807`).
        public const string NodeRequiredError = "node required";

        // ============================================================
        //  Пункты меню: канон токенов и текстов
        // ============================================================
        //
        // Порядок объявления = порядок в десктопном меню (сначала ветка раскрытия/сворачивания,
        // затем перемещение); Android-дополнения фаз S16/S17 (`SelectChildren`, `SelectAll`)
        // объявлены последними и входят в меню ПОСЛЕ move-пунктов (порядок: expand-блок,
        // move-блок, SelectChildren, SelectAll — спека S16 часть B п.1 + спека S17 часть A п.1).
        // Токены — для поля `items=` строки `NBTE-MENU` (алфавит зафиксирован регэкспом
        // `NbtProbeLog.MenuRx`), тексты — для пунктов диалога `AlertDialog.SetItems`.
        public enum MenuItem
        {
            Collapse,
            ExpandChildren,
            ExpandTree,
            Expand,
            MoveUp,
            MoveDown,
            SelectChildren,
            SelectAll,
        }

        // Короткий токен пункта для лога (нижний регистр, без пробелов).
        public static string Token (MenuItem item)
        {
            switch (item) {
                case MenuItem.Collapse:
                    return "collapse";
                case MenuItem.ExpandChildren:
                    return "expandchildren";
                case MenuItem.ExpandTree:
                    return "expandtree";
                case MenuItem.Expand:
                    return "expand";
                case MenuItem.MoveUp:
                    return "moveup";
                case MenuItem.MoveDown:
                    return "movedown";
                case MenuItem.SelectChildren:
                    return "selectchildren";
                case MenuItem.SelectAll:
                    return "selectall";
                default:
                    return "-";
            }
        }

        // Человеческий текст пункта для диалога: десктопный текст БЕЗ мнемоник и с КАПИТАЛИЗАЦИЕЙ
        // десктопа (`&Collapse` → `Collapse`, `Expand C&hildren` → `Expand Children`,
        // `Expand &Tree` → `Expand Tree`, `Move &Up` → `Move Up`, `Move &Down` → `Move Down`;
        // `NodeTreeController.cs:813-846`).
        public static string ItemText (MenuItem item)
        {
            switch (item) {
                case MenuItem.Collapse:
                    return "Collapse";
                case MenuItem.ExpandChildren:
                    return "Expand Children";
                case MenuItem.ExpandTree:
                    return "Expand Tree";
                case MenuItem.Expand:
                    return "Expand";
                case MenuItem.MoveUp:
                    return "Move Up";
                case MenuItem.MoveDown:
                    return "Move Down";
                case MenuItem.SelectChildren:
                    return "Select children";
                case MenuItem.SelectAll:
                    return "Select all";
                default:
                    return "-";
            }
        }

        // ============================================================
        //  Состав меню (десктопный канон `BuildNodeContextMenu` без `Open in Explorer`
        //  плюс Android-дополнения фаз S16/S17 — `SelectChildren` и `SelectAll`
        //  после move-блока, от узкого к широкому)
        // ============================================================
        //
        // `refusal` — текст отказа (`NoMenuItemsError`/`NodeRequiredError`) при пустом списке,
        // иначе `null`. Пустой список ВСЕГДА сопровождается отказом: десктопное меню при пустом
        // составе не показывается вовсе (`NodeTreeController.cs:850`), поэтому «пустое меню, но
        // показать его нечего» — это отказ, а не успех.
        public static List<MenuItem> BuildMenu (DataNode node, out string refusal)
        {
            List<MenuItem> items = new List<MenuItem> ();

            if (node == null) {
                refusal = NodeRequiredError;
                return items;
            }

            // Ветка раскрытия/сворачивания: дети есть, если EITHER модель ещё не читала детей
            // (`HasUnexpandedChildren` — ленивое чтение) OR дети уже прочитаны (`Nodes.Count`).
            // Ровно тот же предикат, что у десктопа (`NodeTreeController.cs:811`).
            bool hasChildren = node.HasUnexpandedChildren || node.Nodes.Count > 0;

            if (hasChildren) {
                if (node.IsExpanded) {
                    // Раскрыт: `Collapse` (на десктопе — жирным, в диалоге нет начертаний) +
                    // `Expand Children` + `Expand Tree` (десктопный separator в `AlertDialog`
                    // не переносится — групп нет, порядок пунктов сохранён).
                    items.Add (MenuItem.Collapse);
                    items.Add (MenuItem.ExpandChildren);
                    items.Add (MenuItem.ExpandTree);
                } else {
                    items.Add (MenuItem.Expand);
                }
            }

            // Ветка перемещения: `CanReoderNode` (опечатка — в модели, `DataNode.cs:287`).
            // Границы ряда и `CanMoveNodeUp`/`CanMoveNodeDown` ЗДЕСЬ НЕ проверяются: во
            // фреймворковом `AlertDialog` нет серых состояний, а отказ границы — задача ядра
            // перемещения (`NBTE-MOVE … error=outrange`), решение координатора S13 п.3.
            if (node.CanReoderNode) {
                items.Add (MenuItem.MoveUp);
                items.Add (MenuItem.MoveDown);
            }

            // `DirectoryDataNode` → `Open in Explorer` НЕ переносится (решение 1: в режиме дерева
            // этот узел не встречается).

            // Ветка фазы S16: `Select children` — Android-дополнение (на десктопе такого пункта
            // нет): выбрать ВСЕХ прямых детей узла. Включение — тот же предикат детей, что у
            // ветки раскрытия (`HasUnexpandedChildren || Nodes.Count > 0`, посчитан выше в
            // `hasChildren`); пункт добавляется ПОСЛЕ move-пунктов (порядок: expand-блок,
            // move-блок, SelectChildren — спека S16, часть B п.1). Лист без детей пункт НЕ
            // получает: если пунктов не осталось, отказ `no menu items` не меняется.
            if (hasChildren) {
                items.Add (MenuItem.SelectChildren);

                // Ветка фазы S17: `Select all` — Android-дополнение (десктопного канона «select
                // all» для дерева нет): выбрать ВСЕХ ПОТОМКОВ узла (рекурсивно, DFS в порядке
                // модели, БЕЗ самого узла). Включение — ТОТ ЖЕ гейт, что у `SelectChildren`
                // (тот же `hasChildren`); пункт добавляется ПОСЛЕ `SelectChildren` (порядок:
                // expand-блок, move-блок, SelectChildren, SelectAll — от узкого к широкому —
                // спека S17, часть A п.1). Лист без детей пункт НЕ получает (отказ `no menu
                // items` не меняется).
                items.Add (MenuItem.SelectAll);
            }

            if (items.Count == 0) {
                refusal = NoMenuItemsError;
                return items;
            }

            refusal = null;
            return items;
        }

        // ============================================================
        //  Служебное
        // ============================================================

        // Канонический текст поля `items=` строки `NBTE-MENU`: токены через запятую в порядке
        // списка; пустой/отсутствующий список → `-` (печататель `NbtProbeLog.Menu` печатает `-`
        // и при пустом значении, но канон задаёт здесь — один источник для кода и для эталона).
        public static string MenuItemsText (IList<MenuItem> items)
        {
            if (items == null || items.Count == 0)
                return "-";

            StringBuilder sb = new StringBuilder ();

            for (int i = 0; i < items.Count; i++) {
                if (i > 0)
                    sb.Append (',');

                sb.Append (Token (items[i]));
            }

            return sb.ToString ();
        }
    }
}