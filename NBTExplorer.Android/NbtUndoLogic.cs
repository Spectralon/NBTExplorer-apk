using System;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика UNDO последнего мутационного изменения — фаза S15.
    //
    // Файл, как и остальные чистые слои Android-слоя (`NbtEditLogic.cs`, `NbtEditScript.cs`,
    // `NbtSearchLogic.cs`, `NbtHexModel.cs`, `NbtConfirmLogic.cs`, `NbtBatchLogic.cs`,
    // `NbtMoveLogic.cs`, `NbtClearLogic.cs`, `NbtTreeMenuLogic.cs`, `NbtTreeStateLogic.cs`),
    // НЕ содержит ни одной зависимости от `Mono.Android`/`Java.*` и от `System.Drawing`:
    // только `System`. Поэтому его проверяет headless-зонд `scripts\verify\s15probe` ТЕМ ЖЕ
    // исходником, который собирается в APK (ловушка «зонд проверяет копию» — report.md §6).
    //
    // Печати логов здесь НЕТ вовсе: формат `NBTE-UNDO` живёт только в `NbtProbeLog.cs`
    // (печататель `Undo` + эталонный регэксп `UndoPattern`/`UndoRx`), строку печатает
    // вызывающий код — единая точка `MainActivity.UndoCore` (та же дисциплина, что у
    // S11a/S11b/S12a/S12b/S13/S14). Здесь только КАНОН ВИДОВ-мутаций и ТОКЕНЫ/ТЕКСТЫ отказов.
    //
    // ============================================================
    //  ЧЕМ ЭТО ОТЛИЧАЕТСЯ ОТ ДЕСКТОПА (фича НЕ переносится — её там нет)
    // ============================================================
    //
    // В десктопном NBTExplorer команды undo НЕТ вовсе (report.md §3: «Не реализовано: undo
    // (на десктопе аналога нет — это Android-extra)»). Поэтому здесь нет «десктопного эталона
    // поведения»: канон kinds закреплён РЕШЕНИЕМ координатора S15 (спека п.«Решения» 2), а
    // механизм снапшотов — решением 1/3/4 той же спеки.
    //
    // ============================================================
    //  Что здесь закреплено (решения координатора S15)
    // ============================================================
    //
    //  1. КАНОН ВИДОВ-МУТАЦИЙ (`MutatingKinds` + `IsMutatingKind`): снапшот документа ставится
    //     ТОЛЬКО перед мутационным видом. Мутационные: `edit`, `rename`, `new`, `create`,
    //     `paste`, `cut`, `delete`, `touch`, `moveup`, `movedown`, `clearlist`, `replace`,
    //     `replaceall`, `deleteselected`. Немутационные (без снапшота): `save`, выбор
    //     (`selectadd`/`selectdel`/`selecttoggle`/`selectprimary`/`selectclear`), `ruleset`,
    //     `search`, `searchall`, `findnext`, `repladd`, `repldel`, `replclear`, `delmatch`,
    //     `confirm`, `setmodified`, а также `copy` (читает тег в буфер, модель не меняет),
    //     раскрытие/сворачивание и показ меню.
    //     УТОЧНЕНИЯ (зафиксированы в отчёте S15, спека п.«Решения» 2 их не называет явно):
    //       • `create` — СКРИПТОВЫЙ вид той же операции, что и `new` (кнопка `New`): в
    //         whitelist `nbte-act` (`NbtEditScript.AllKinds`) вид создания называется
    //         `create`, а интерактивный `what` кнопки в `RunModelAction` — `new`. Правка одна
    //         и та же, поэтому в каноне ОБА имени;
    //       • вид меню `menu:<токен>` (`RunModelAction ("menu:" + Token (item), …)` в
    //         `ShowNodeMenuDialog`): префикс `menu:` ОТРЕЗАЕТСЯ, и вид проверяется как базовый
    //         — `menu:moveup`/`menu:movedown` МУТАЦИОННЫ (перемещение через меню), остальные
    //         пункты меню (`menu:collapse`/`menu:expand`/`menu:expandchildren`/
    //         `menu:expandtree`) — нет.
    //  2. ЁМКОСТЬ СТЕКА — `Capacity = 8` (LIFO; переполнение вытесняет самый СТАРЫЙ снапшот
    //     вместе с файлом). Стек живёт В ПАМЯТИ: между запусками не сохраняется (осознанная
    //     девиация спеки S15 п.3).
    //  3. ИМЯ ФАЙЛА СНАПШОТА — `nbte_undo_<seq>.dat` (`SnapshotName`), seq монотонный; каталог
    //     — фреймворковый app-private `Context.CacheDir` (вызывающий код, не этот слой).
    //  4. ТОКЕНЫ/ТЕКСТЫ ОТКАЗОВ `UndoCore` — `nostack|parse|io` с текстами `no snapshot to
    //     undo` / `snapshot unreadable` / `io error` (алфавит токена — только строчные латинские
    //     буквы, его же проверяет `NbtProbeLog.UndoRx`).
    //  Девиации (спека S15 пп.3-4): стек живёт В ПАМЯТИ (между запусками не сохраняется);
    //  состояние раскрытия/выбора после undo НЕ восстанавливается (выбор очищается, раскрытие —
    //  как при обычном открытии).
    internal static class NbtUndoLogic
    {
        // ============================================================
        //  Ёмкость стека снапшотов
        // ============================================================

        // Максимум снапшотов в стеке (решение 3 спеки S15): переполнение удаляет самый старый
        // снапшот С ДИСКА (файл вытесняется вместе с записью стека).
        public const int Capacity = 8;

        // ============================================================
        //  Канон видов-мутаций
        // ============================================================

        // Префикс вида контекстного меню (фаза S13): `menu:<токен>` — действие пункта меню,
        // запущенное тем же `RunModelAction`. Для решения «мутационный ли вид» префикс
        // отрезается и вид проверяется как базовый (см. `IsMutatingKind`).
        public const string MenuPrefix = "menu:";

        // КАНОНИЧЕСКИЙ массив мутационных видов (решение 2 спеки S15 + уточнения `create` и
        // `menu:`-префикса выше). Имена — в нижнем регистре, без пробелов: нормализация делает
        // `IsMutatingKind`. Массив ЗАКРЕПЛЁН: зонд `s15probe` сверяет по нему полную булеву
        // таблицу по всему whitelist `NbtEditScript.AllKinds` (30 видов).
        public static readonly string[] MutatingKinds = new string[] {
            "edit", "rename", "new", "create", "paste", "cut", "delete", "touch",
            "moveup", "movedown", "clearlist", "replace", "replaceall", "deleteselected",
        };

        // Мутационный ли вид (то есть требует снапшота ДО мутации). Нормализация та же, что у
        // соседних предикатов `NbtEditScript.IsKnownKind`/`IsMoveKind`/…: trim + нижний регистр.
        // Пустой/null → false (вид не задан — снапшот не ставится). Вид меню `menu:<токен>`
        // проверяется как базовый (префикс отрезается).
        public static bool IsMutatingKind (string kind)
        {
            if (string.IsNullOrEmpty (kind))
                return false;

            string name = kind.Trim ().ToLowerInvariant ();

            if (name.StartsWith (MenuPrefix, StringComparison.Ordinal))
                name = name.Substring (MenuPrefix.Length);

            foreach (string known in MutatingKinds) {
                if (known == name)
                    return true;
            }

            return false;
        }

        // ============================================================
        //  Имя файла снапшота
        // ============================================================

        // Префикс и расширение имени файла снапшота (решение 1/3 спеки S15):
        // `nbte_undo_<seq>.dat`, где seq — монотонный счётчик вызывающего кода.
        public const string SnapshotPrefix = "nbte_undo_";
        public const string SnapshotExtension = ".dat";

        // Каноническое имя файла снапшота для seq (инвариант культуры — как у всех чисел
        // в log-строках проекта).
        public static string SnapshotName (long seq)
        {
            return SnapshotPrefix
                 + seq.ToString (System.Globalization.CultureInfo.InvariantCulture)
                 + SnapshotExtension;
        }

        // ============================================================
        //  Исход undo: ОДНА точка истины вместо булева «да/нет»
        // ============================================================
        //
        // Дисциплина соседних слоёв (урок S11b/S12a): разные отказы надо различать и в логе, и
        // в диагнозе, поэтому — enum, а не bool.
        //
        //   Applied  — undo выполнен: снапшот разобран, документ заменён, файл удалён;
        //   NoStack  — стек пуст: откатывать нечего (`nostack`);
        //   Parse    — файл снапшота не разобрался (`NbtFileDataNode.TryCreateFrom` вернул
        //              null): `parse`; файл удаляется;
        //   Io       — сбой чтения/записи/удаления каталога снапшотов: `io`.
        public enum UndoOp
        {
            Applied = 0,
            NoStack = 1,
            Parse = 2,
            Io = 3,
        }

        // Канонические тексты отказа (один источник истины: их же проверяет зонд).
        public const string NoStackError = "no snapshot to undo";
        public const string ParseError = "snapshot unreadable";
        public const string IoError = "io error";

        // Короткий токен БЕЗ пробелов для поля `error=` строки `NBTE-UNDO`: алфавит токена —
        // только строчные латинские буквы (его же проверяет `NbtProbeLog.UndoRx`). Пустая
        // строка — только у `Applied` (при успехе `error=` в строке нет вовсе).
        public static string ErrorToken (UndoOp op)
        {
            switch (op) {
                case UndoOp.Applied:
                    return "";
                case UndoOp.NoStack:
                    return "nostack";
                case UndoOp.Parse:
                    return "parse";
                case UndoOp.Io:
                    return "io";
                default:
                    return "fail";
            }
        }

        // Человекочитаемый текст отказа (для диагноза вызывающего кода; печать — не отсюда).
        public static string ErrorText (UndoOp op)
        {
            switch (op) {
                case UndoOp.Applied:
                    return "";
                case UndoOp.NoStack:
                    return NoStackError;
                case UndoOp.Parse:
                    return ParseError;
                case UndoOp.Io:
                    return IoError;
                default:
                    return "";
            }
        }

        // Токен самого исхода для диагнозов/смоуков (полная классификация, по образцу
        // `NbtClearLogic.OpToken`).
        public static string OpToken (UndoOp op)
        {
            switch (op) {
                case UndoOp.Applied:
                    return "applied";
                case UndoOp.NoStack:
                    return "nostack";
                case UndoOp.Parse:
                    return "parse";
                case UndoOp.Io:
                    return "io";
                default:
                    return "fail";
            }
        }
    }
}