using System.Collections.Generic;
using System.Text;

namespace NBTExplorer.Android
{
    // ============================================================
    //  ФАЗА S14: сохранение состояния дерева между запусками —
    //  КАНОН СЕРИАЛИЗАЦИИ (ЧИСТЫЙ слой, без Android-зависимостей)
    // ============================================================
    //
    // Что сохраняется для каждого документа (Android-extra; десктопного аналога нет):
    //   (a) список раскрытых узлов — канонические `DataNode.NodePath` в порядке обхода
    //       `NbtTreeAdapter.Flatten` (узел → его раскрытые дети; `IsExpanded` — единственный
    //       источник истины модели, дети существуют только после `Expand ()`);
    //   (b) набор выбора — пути `NbtBatchLogic.NbtSelection` в порядке добавления + `Primary`;
    //   (c) позиция прокрутки НЕ сохраняется (осознанная девиация спеки S14: плоский список
    //       пересобирается из модели, а у позиции прокрутки нет канонической идентичности
    //       между запусками).
    //
    // Хранилище — фреймворковые `SharedPreferences` (БЕЗ AndroidX): один prefs-файл
    // `nbte_tree_state`, ключ = путь документа (`DocumentOpenResult.FilePath`). Запись живёт
    // на устройстве до uninstall/очистки данных (зафиксировано в спеке S14 как девиация).
    //
    // Этот слой НЕ делает IO и ничего не знает об Android: он описывает только КАНОН СТРОКИ
    // (решения 3-4 спеки S14, разделитель секций — решение координатора S14b):
    //
    //   <expanded>\u001E<selected>\u001E<primary>
    //
    //   * разделитель секций — `SectionSep` = '\u001E' (ASCII RECORD SEPARATOR), секций
    //     РОВНО ТРИ. УРОК СМОУКА S14b: первоначальный разделитель '\n' (перевод строки)
    //     ЛОМАЕТСЯ платформенным XML-writer'ом `SharedPreferences` — значение, содержащее
    //     перевод строки, кодируется как `&#10;`, и при чтении в текст узла попадают
    //     отступы closing-тега (замер DIAG на устройстве: записано 12 символов
    //     `/r.0.0.mca\n\n`, прочитано 16 — ЧЕТЫРЕ хвостовых пробела перед `</string>`;
    //     значения, кончающиеся не-переводом, не портятся). '\u001E' — не XML-спецсимвол:
    //     writer его не экранирует и quirk'а не триггерит;
    //   * разделитель путей внутри секции — `ItemSep` = '\u001F' (ASCII unit separator):
    //     в `DataNode.NodePath` не встречается (измерено на фикстурах `level.dat` и
    //     `r.0.0.mca` зондом `scripts\verify\s14probe`), поэтому запись однозначна;
    //   * порядок секций: 1 — раскрытые пути (порядок обхода), 2 — пути выбора (порядок
    //     набора), 3 — primary (или пусто);
    //   * пустые списки → пустые секции (между разделителями остаётся пустая строка;
    //     запись ВСЕГДА содержит ровно три секции — round-trip единообразен для любой
    //     комбинации пустых списков, в том числе region-случая «выбор и primary пусты»);
    //   * валидация `TryDeserialize`: ровно три секции, в непустых секциях нет пустых
    //     токенов, `primary` принадлежит набору выбора ИЛИ пуст. Битая запись → `false`:
    //     вызывающий код печатает `NBTE-STATE … result=fail error=corrupt` и состояние НЕ
    //     восстанавливает; запись при этом НЕ удаляется — повреждение видно в логе.
    //
    // Слоёвая дисциплина (как у `NbtTreeMenuLogic`/`NbtClearLogic`): сборку снимка и
    // применение восстановления выполняет рабочий поток `MainActivity` (`SaveTreeStateCore` /
    // `RestoreTreeStateCore` — чтение модели строго в рабочем потоке), печать строки —
    // `NbtProbeLog.State`. Сам слой модель не трогает, не логирует и не читает prefs.
    internal static class NbtTreeStateLogic
    {
        // Разделитель трёх секций записи: ASCII RECORD SEPARATOR (0x1E), а НЕ перевод строки.
        // Урок смоука S14b: платформенный XML-writer `SharedPreferences` ломает значения,
        // СОДЕРЖАЩИЕ переводы строки (`&#10;` + отступы closing-тега внутри текстового узла
        // при чтении — четыре хвостовых пробела); '\u001E' writer не экранирует.
        public const char SectionSep = '\u001E';

        // Разделитель путей внутри секции: ASCII unit separator (0x1F). В `NodePath` модели
        // не встречается (инвариант замерен зондом s14probe на фикстурах), поэтому один и
        // тот же символ не может встретиться дважды в записи.
        public const char ItemSep = '\u001F';

        // Токены ошибки строки `NBTE-STATE … error=<токен>` (решение 3 спеки S14):
        //   `corrupt` — запись в prefs не разобралась (состояние не восстанавливается,
        //               запись НЕ удаляется — повреждение видно в логе);
        //   `io`      — внутренний сбой чтения/записи prefs.
        public const string CorruptError = "corrupt";
        public const string IoError = "io";

        // Каноническая строка записи: три секции через `SectionSep`. `null`-списки и
        // `null` primary трактуются как пустые (пустая секция / пустое значение).
        public static string Serialize (IList<string> expanded, IList<string> selected, string primary)
        {
            StringBuilder sb = new StringBuilder ();

            AppendSection (sb, expanded);
            sb.Append (SectionSep);
            AppendSection (sb, selected);
            sb.Append (SectionSep);
            sb.Append (primary ?? "");

            return sb.ToString ();
        }

        // Секция путей: пути через `ItemSep`, в порядке списка; пустой/`null` список —
        // пустая секция (ничего не добавляется).
        private static void AppendSection (StringBuilder sb, IList<string> paths)
        {
            if (paths == null)
                return;

            for (int i = 0; i < paths.Count; i++) {
                if (i > 0)
                    sb.Append (ItemSep);

                sb.Append (paths[i]);
            }
        }

        // Разбор записи. УСПЕХ — ровно три секции, в непустых секциях нет пустых токенов,
        // непустой `primary` входит в набор выбора. При отказе списки остаются `null`
        // (вызывающий код обязан состояние НЕ применять). Пустой `primary` в записи →
        // `null` в выходе (так хранит `NbtSelection.Primary` пустой набор).
        //
        // ВАЖНО про пустые секции (урок смоука S14a): round-trip ЕДИНООБРАЗЕН для любой
        // комбинации пустых списков — запись всегда содержит РОВНО ТРИ секции, и пустая
        // секция (пустота между разделителями) сохраняется КАК ЕСТЬ и обязана разбираться
        // в пустой список: region-случай «раскрытие есть, выбор и primary пусты»
        // (`/путь\u001E\u001E`) — законная запись, а не битая. Запрет «без пустых токенов»
        // относится к токенам ВНУТРИ непустой секции, а не к пустым секциям; `Split` по
        // `SectionSep` пустые секции НЕ удаляет (пустые хвостовые элементы сохраняются).
        public static bool TryDeserialize (string data, out List<string> expanded, out List<string> selected, out string primary)
        {
            expanded = null;
            selected = null;
            primary = null;

            if (data == null)
                return false;

            string[] sections = data.Split (SectionSep);

            // Ровно три секции: две пустые записи не отличимы от битой, четыре — тоже.
            // Пустые секции (пустые строки) при этом ДОПУСТИМЫ и дают пустые списки —
            // см. комментарий к методу (урок смоука S14a: region с пустым выбором).
            if (sections.Length != 3)
                return false;

            if (!TryReadSection (sections[0], out expanded))
                return false;

            if (!TryReadSection (sections[1], out selected))
                return false;

            // Секция 3 — primary: это ОДИН путь, разделители внутри него невозможны по
            // построению (запись уже разрезана по `ItemSep` на предыдущих шагах, а `Split`
            // по `SectionSep` оставил секцию целиком). Непустое значение обязано входить
            // в набор выбора: иначе набор утверждал бы первичный узел, которого не выбирал.
            primary = sections[2];

            if (primary.Length > 0 && !selected.Contains (primary))
                return false;

            if (primary.Length == 0)
                primary = null;

            return true;
        }

        // Секция путей: пустая секция — легальный пустой список; непустая — токены через
        // `ItemSep` БЕЗ пустых элементов (пустой токен = битая запись: `NodePath` модели
        // пустых имён не даёт, модель заменяет пустое имя на `*`).
        private static bool TryReadSection (string section, out List<string> paths)
        {
            paths = new List<string> ();

            if (section.Length == 0)
                return true;

            string[] tokens = section.Split (ItemSep);

            foreach (string token in tokens) {
                if (token.Length == 0)
                    return false;

                paths.Add (token);
            }

            return true;
        }
    }
}