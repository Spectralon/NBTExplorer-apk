using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NBTExplorer.Model;
using Substrate.Nbt;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика JSON-экспорта документа — фаза S16.
    //
    // Файл, как и остальные чистые слои Android-слоя (`NbtEditLogic.cs`, `NbtEditScript.cs`,
    // `NbtSearchLogic.cs`, `NbtHexModel.cs`, `NbtConfirmLogic.cs`, `NbtBatchLogic.cs`,
    // `NbtMoveLogic.cs`, `NbtClearLogic.cs`, `NbtTreeMenuLogic.cs`, `NbtTreeStateLogic.cs`,
    // `NbtUndoLogic.cs`), НЕ содержит ни одной зависимости от `Mono.Android`/`Java.*` и от
    // `System.Drawing`, логгера и прямого файлового доступа: только BCL (`System`,
    // `System.Collections.Generic`, `System.IO` — `MemoryStream` для сериализации В ПАМЯТИ,
    // `System.Text`, `System.Text.Json`, `System.Text.Encodings.Web`) и платформо-независимые
    // модель `NBTExplorer.Model` + `Substrate.Nbt`. Поэтому его проверяет headless-зонд
    // `scripts\verify\s16probe` ТЕМ ЖЕ исходником, который собирается в APK (ловушка «зонд
    // проверяет копию» — report.md §6): сам факт, что ЭТОТ исходник собирает net8.0-консоль,
    // доказывает чистоту слоя. `System.Text.Json` — BCL, доступен и в net8.0, и в
    // net8.0-android (S16 спека, часть A п.1); `PackageReference` НЕ нужен — Android-проект
    // офлайновый (report.md §3).
    //
    // ============================================================
    //  КАНОН ФОРМАТА: зеркало `NBTUtil --json` (ИЗМЕРЕН)
    // ============================================================
    //
    // Writer-экспорта — `NBTUtil\Ops\JsonOperation.cs` → `Substrate.Nbt.JSONSerializer.
    // Serialize` (`Substrate\Source\Nbt\JSONSerializer.cs`). Замер канона выполнен на копиях
    // фикстуры `Tests\Fixtures\Substrate.Tests\1_8_3-survival\level.dat` и на синтетическом
    // файле со ВСЕМИ типами тегов (временный генератор в `.tmp`, вне репозитория):
    //   • TAG_Compound → объект; TAG_List → массив (порядок элементов сохраняется); пустые —
    //     `{ }`/`[ ]` у NBTUtil (здесь `{}`/`[]` — форматирование STJ; пустой контейнер
    //     семантически то же значение);
    //   • скаляры по типу: TAG_Byte — БЕЗЗНАКОВЫЙ 0..255 (замер: байт 254 → `254`),
    //     TAG_Short/TAG_Int/TAG_Long — целые, TAG_Float/TAG_Double — формат InvariantCulture
    //     (замер: в .NET 8 это кратчайшая обратимая форма, и `Utf8JsonWriter.WriteNumberValue`
    //     СОВПАДАЕТ с `ToString (InvariantCulture)` побайтово на всех тестовых значениях —
    //     0.1f, -3.5f, (double)0.1f = 0.10000000149011612, float.MinValue/MaxValue,
    //     double.MinValue/MaxValue, 5e-324, 1e-40); TAG_String — строка с экранированием `"`
    //     и символов <0x20 (канон NBTUtil — `\uXXXX` строчными; здесь — экранирование STJ,
    //    PARSE-ЭКВИВАЛЕНТНО, см. девиацию 3);
    //   • TAG_ByteArray/TAG_IntArray — ЧИСЛОВЫЕ массивы `[ n, n, … ]` инлайн, пустые `[ ]`.
    //     ЗАМЕР: НЕ base64! Ветка `Convert.ToBase64String` в `JSONSerializer.SerializeScaler` —
    //     МЁРТВЫЙ код (недостижима: `Serialize`/`SerializeCompound`/`SerializeList` маршрутизируют
    //     массивные типы через `SerializeByteArray`/`SerializeIntArray`);
    //   • имена — КАК ЕСТЬ (`WritePropertyName`); порядок ключей — итерация `TagNodeCompound`
    //     (Dictionary — тот же порядок, что у NBTUtil; insertion order в каноне нет).
    //
    // Девиации от NBTUtil (все ИЗМЕРЕНЫ и зафиксированы в отчёте фазы S16, раздел «Отклонения»):
    //   1. TAG_ShortArray/TAG_LongArray: NBTUtil печатает ПУСТО (в `JSONSerializer.
    //      SerializeScaler` нет кейсов `TAG_Short_Array`/`TAG_Long_Array` — замер синтетики:
    //      `"key": ,` — НЕВАЛИДНЫЙ JSON). Здесь — ЧИСЛОВЫЕ массивы (та же трактовка, что у
    //      TAG_ByteArray/TAG_IntArray): пустое значение делает файл неразбираемым, а таблица
    //      канона S16 требует для этих типов JSON-значений;
    //   2. Текстовое форматирование: STJ (`Indented = true`, два пробела) вместо табов NBTUtil
    //      и хвостовых пробелов после `"key": `. Канон — НА УРОВНЕ РАЗБОРА (зонд парсит
    //      `System.Text.Json` и сверяет значения — методология S16 спеки); в .NET 8 у
    //      `JsonWriterOptions` НЕТ свойства `IndentCharacter` (замер reflection-ом), табы
    //      недостижимы средствами STJ;
    //   3. Экранирование строк: STJ (`JavaScriptEncoder.UnsafeRelaxedJsonEscaping`) экранирует
    //     `\` (NBTUtil НЕ экранирует — легаси-дефект: строка с backslash даёт невалидный JSON)
    //     и часть символов ≥0x20 (0x7F..0xA0); обе разницы parse-эквивалентны. Канон NBTUtil
    //     экранирует только `"` и <0x20.
    //
    // Печати логов здесь НЕТ вовсе: формат `NBTE-JSON` живёт только в `NbtProbeLog.cs`, строку
    // печатает вызывающий код (`MainActivity.JsonExportCore`, единая точка, как у
    // S11a/S11b/S12a/S12b/S15). Здесь только канон и композиция документа.
    //
    // ============================================================
    //  Что читает модель (единственный источник фактов; модель НЕ правится)
    // ============================================================
    //
    //   • канон file-экспорта — ветка `NbtFileDataNode` метода `JsonOperation.Process`:
    //     `Expand ()` (ленивое чтение — ТОЛЬКО рабочий поток; гейт вызова — `ActionState.
    //     CanJson`/`RunModelAction`), затем КАЖДЫЙ прямой ребёнок, который является
    //     `TagDataNode` с непустым `Tag`, входит в корневой компаунд под `NodeName` (для
    //     `level.dat` это единственный тег `Data` → `{"Data": …}` — замер NBTUtil подтвердил);
    //   • region-документы: дети — `RegionChunkDataNode` (НЕ `TagDataNode`) → все пропускаются,
    //     корень пуст (`{}`). NBTUtil region-документы ОТВЕРГАЕТ вовсе (`JsonOperation.
    //     CanProcess`); Android-гейт — только «документ открыт» (как `CanSave`) — ограничение
    //     зафиксировано в отчёте S16.
    internal static class NbtJsonLogic
    {
        // Фиксированный суффикс файла экспорта: `<FilePath документа>.json` (S16 спека,
        // часть A п.3). Суффикс ПРИЛЕПЛЯЕТСЯ к полному пути (не заменяет расширение файла):
        // `level.dat` → `level.dat.json`. Перезапись существующего файла — БЕЗ подтверждения
        // (девиация, зафиксирована спекой и в отчёте).
        public const string JsonExtension = ".json";

        // Токены ошибки `NBTE-JSON … error=<токен>` (канон соседних слоёв: короткие токены
        // без пробелов): `io` — сбой сериализации или записи файла; `none` — нет документа
        // (защитная ветка: UI-гейт `ActionState.CanJson` её недостижим, как у `SaveDocumentCore`).
        public const string IoError = "io";
        public const string NoneError = "none";

        // Путь экспорта: к пути документа прилепляется фиксированный суффикс `.json`.
        public static string ExportPathOf (string docPath)
        {
            return (docPath ?? "") + JsonExtension;
        }

        // Экспорт документа НА УРОВНЕ ФАЙЛА — канон ветки `NbtFileDataNode` метода
        // `JsonOperation.Process`: после `Expand ()` все прямые дети, которые являются
        // `TagDataNode` с непустым `Tag`, входят в корневой компаунд под `NodeName`.
        // Рабочий поток (ленивое чтение `Expand ()` может читать файл). `null`-узел и
        // документ без tag-детей (region/каталог) → пустой корень (`{}`).
        public static string SerializeDocument (DataNode documentNode)
        {
            TagNodeCompound root = new TagNodeCompound ();

            if (documentNode != null) {
                documentNode.Expand ();

                foreach (DataNode child in documentNode.Nodes) {
                    TagDataNode childTagNode = child as TagDataNode;

                    if (childTagNode == null || childTagNode.Tag == null)
                        continue;

                    root.Add (childTagNode.NodeName, childTagNode.Tag);
                }
            }

            return Serialize (root);
        }

        // Сериализация ОДНОГО тега в JSON-текст (канон — `JSONSerializer.Serialize`).
        // `null` → пустая строка (канон `JsonOperation.WriteNbtTag`: null-тег не пишется;
        // в продуктовом потоке недостижимо — `SerializeDocument` всегда передаёт корневой
        // компаунд).
        public static string Serialize (TagNode tag)
        {
            using (MemoryStream stream = new MemoryStream ()) {
                using (Utf8JsonWriter writer = new Utf8JsonWriter (stream, new JsonWriterOptions {
                    Indented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                })) {
                    WriteTag (writer, tag);
                }

                return Encoding.UTF8.GetString (stream.ToArray ());
            }
        }

        // Диспетчер типов — та же if-цепочка, что у `JSONSerializer.Serialize`, плюс кейсы
        // `TAG_Short_Array`/`TAG_Long_Array` (девиация 1: числовой массив вместо легаси-дефекта
        // «пустое значение»).
        private static void WriteTag (Utf8JsonWriter writer, TagNode tag)
        {
            if (tag == null)
                return;

            switch (tag.GetTagType ()) {
                case TagType.TAG_COMPOUND:
                    WriteCompound (writer, tag as TagNodeCompound);
                    break;

                case TagType.TAG_LIST:
                    WriteList (writer, tag as TagNodeList);
                    break;

                case TagType.TAG_BYTE_ARRAY:
                    WriteByteArray (writer, (tag as TagNodeByteArray).Data);
                    break;

                case TagType.TAG_INT_ARRAY:
                    WriteIntArray (writer, (tag as TagNodeIntArray).Data);
                    break;

                case TagType.TAG_SHORT_ARRAY:
                    WriteShortArray (writer, (tag as TagNodeShortArray).Data);
                    break;

                case TagType.TAG_LONG_ARRAY:
                    WriteLongArray (writer, (tag as TagNodeLongArray).Data);
                    break;

                case TagType.TAG_STRING:
                    writer.WriteStringValue (tag.ToTagString ().Data);
                    break;

                case TagType.TAG_BYTE:
                    writer.WriteNumberValue (tag.ToTagByte ().Data);
                    break;

                case TagType.TAG_SHORT:
                    writer.WriteNumberValue (tag.ToTagShort ().Data);
                    break;

                case TagType.TAG_INT:
                    writer.WriteNumberValue (tag.ToTagInt ().Data);
                    break;

                case TagType.TAG_LONG:
                    writer.WriteNumberValue (tag.ToTagLong ().Data);
                    break;

                case TagType.TAG_FLOAT:
                    writer.WriteNumberValue (tag.ToTagFloat ().Data);
                    break;

                case TagType.TAG_DOUBLE:
                    writer.WriteNumberValue (tag.ToTagDouble ().Data);
                    break;

                default:
                    // TAG_Null и неизвестные типы: канон NBTUtil (`JSONSerializer.
                    // SerializeScaler`) для них не печатает НИЧЕГО — зеркало: значение не
                    // записывается (в документах продукта NULL-тегов нет).
                    break;
            }
        }

        // Композитный тег → объект (имена — как есть; порядок — итерация Dictionary).
        private static void WriteCompound (Utf8JsonWriter writer, TagNodeCompound tag)
        {
            writer.WriteStartObject ();

            if (tag != null) {
                foreach (KeyValuePair<string, TagNode> item in tag)
                    WriteMember (writer, item.Key, item.Value);
            }

            writer.WriteEndObject ();
        }

        private static void WriteMember (Utf8JsonWriter writer, string name, TagNode value)
        {
            writer.WritePropertyName (name);
            WriteTag (writer, value);
        }

        // Упорядоченный контейнер (TAG_List) → массив: порядок элементов сохраняется.
        private static void WriteList (Utf8JsonWriter writer, TagNodeList tag)
        {
            writer.WriteStartArray ();

            if (tag != null) {
                foreach (TagNode item in tag)
                    WriteTag (writer, item);
            }

            writer.WriteEndArray ();
        }

        // Массивные тег → числовой массив (канон NBTUtil для TAG_ByteArray/TAG_IntArray —
        // замер; для TAG_ShortArray/TAG_LongArray — девиация 1). Пустой массив → `[]`.
        private static void WriteByteArray (Utf8JsonWriter writer, byte[] data)
        {
            writer.WriteStartArray ();

            if (data != null) {
                for (int i = 0; i < data.Length; i++)
                    writer.WriteNumberValue (data[i]);
            }

            writer.WriteEndArray ();
        }

        private static void WriteIntArray (Utf8JsonWriter writer, int[] data)
        {
            writer.WriteStartArray ();

            if (data != null) {
                for (int i = 0; i < data.Length; i++)
                    writer.WriteNumberValue (data[i]);
            }

            writer.WriteEndArray ();
        }

        private static void WriteShortArray (Utf8JsonWriter writer, short[] data)
        {
            writer.WriteStartArray ();

            if (data != null) {
                for (int i = 0; i < data.Length; i++)
                    writer.WriteNumberValue (data[i]);
            }

            writer.WriteEndArray ();
        }

        private static void WriteLongArray (Utf8JsonWriter writer, long[] data)
        {
            writer.WriteStartArray ();

            if (data != null) {
                for (int i = 0; i < data.Length; i++)
                    writer.WriteNumberValue (data[i]);
            }

            writer.WriteEndArray ();
        }
    }
}