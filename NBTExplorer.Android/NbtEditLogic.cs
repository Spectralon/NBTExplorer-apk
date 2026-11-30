using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NBTExplorer.Model;
using NBTModel.Interop;
using Substrate.Nbt;

namespace NBTExplorer.Android
{
    // ЧИСТАЯ логика редактирования тегов для Android-приложения (фаза S8).
    //
    // СОЗНАТЕЛЬНОЕ ОГРАНИЧЕНИЕ СОСТАВА: файл не содержит ни одной зависимости от Mono.Android
    // (только `System`, `Substrate.Nbt` и платформо-независимые `NBTModel.Interop`/`NBTExplorer.Model`),
    // поэтому он компилируется обычным net8.0-рантайком — на нём же работает headless-зонд
    // `scripts\verify\s8probe` (он включает ЭТОТ файл через <Compile Include>, а не копию логики:
    // в отличие от с7probe, где алгоритмы продублированы — report.md §6).
    //
    // С той же целью здесь живёт ЧИСТАЯ логика выбора значения для поля `display=` строки NBTE-EDIT
    // (блок в конце файла): сами форматы и печать — в `NbtProbeLog.cs`, а зонд компилирует оба файла,
    // поэтому формат и его проверка не разъезжаются.
    //
    // Всю семантику правок задаёт десктопный эталон (`NBTExplorer\Windows\EditValue.cs`,
    // `EditName.cs`, `EditString.cs`, `CreateNode.cs`, `FormHandlers.cs`). Десктоп не правится:
    // его странности переносятся один в один и помечены комментариями; осознанные отступления —
    // только те, что прямо названы ниже (разбор через InvariantCulture и NumberStyles.Float без
    // AllowThousands).
    public static class NbtEditLogic
    {
        // ---- тексты ошибок: дословно десктопные строки (EditValue.cs:78/82, EditName.cs:58/63,
        //      CreateNode.cs:134/139/153). UI на устройстве англоязычный, поэтому строки не переводятся. ----

        public const string ErrorFormat = "The value is formatted incorrectly for the given type.";
        public const string ErrorRange = "The value is outside the acceptable range for the given type.";
        public const string ErrorEmptyName = "You must provide a nonempty name.";
        public const string ErrorDuplicateName = "Duplicate name provided.";
        public const string ErrorSize = "Size must be a valid integer value.";
        public const string ErrorNoTag = "There is no tag value to edit.";

        // ---- скалярный разбор ----

        // Правка значения тега НА МЕСТЕ (та же схема, что у десктопа: `EditValue.cs:44-90` пишет
        // результат прямо в TagNode, а модель после `true` лишь поднимает IsDataModified —
        // NBTModel\Data\Nodes\TagDataNode.cs:319-328).
        //
        // ОСОЗНАННОЕ ОТСТУПЛЕНИЕ ОТ ДЕСКТОПА №1 (по ТЗ фазы S8): разбор идёт через
        // CultureInfo.InvariantCulture, а не через CurrentCulture, как в `EditValue.cs`
        // (`sbyte.Parse(text)`, `float.Parse(text)` без культуры). На устройстве с ru-RU
        // десктопная схема ТИХО портит данные: «0.1» для TAG_Double даёт FormatException, а
        // «1,5» — законное 1.5, то есть вид значения зависит от языка системы.
        //
        // ОСОЗНАННОЕ ОТСТУПЛЕНИЕ №2 (следствие первого): для TAG_Float/TAG_Double стиль разбора —
        // NumberStyles.Float БЕЗ NumberStyles.AllowThousands. Десктопный `float.Parse(string)`
        // неявно включает AllowThousands, и в инвариантной культуре «1,5» с этим стилем разбирается
        // как 15 (проверено: «1,5» → 15, «1,000» → 1000), то есть запятая молча превращается в
        // разделитель групп и значение портится в 10 раз. Без AllowThousands «1,5» = FormatException.
        //
        // TAG_Byte перенесён с десктопа СОЗНАТЕЛЬНО КАК ЕСТЬ: `sbyte.Parse` + `unchecked((byte)…)`
        // (EditValue.cs:49), поэтому законный для NBT-байта ввод «200» — ошибка ДИАПАЗОНА
        // (OverflowException), а «-1» проходит и даёт байт 255 (десктопный `TagByteDataNode.NodeDisplay`
        // тоже показывает байт как знаковое: report.md §6).
        //
        // Возвращает false, если значение не принято; `error` — сообщение для показанного диалога
        // (пустые строки ошибок, как в десктопном `catch { return false; }` — EditValue.cs:85-87).
        public static bool TryParseScalar (TagNode tag, string text, out string error)
        {
            error = null;

            if (tag == null) {
                error = ErrorNoTag;
                return false;
            }

            try {
                switch (tag.GetTagType ()) {
                    case TagType.TAG_BYTE:
                        // перенесено один в один: sbyte + unchecked((byte)…) — см. комментарий выше
                        tag.ToTagByte ().Data = unchecked ((byte) sbyte.Parse (text, NumberStyles.Integer, CultureInfo.InvariantCulture));
                        break;

                    case TagType.TAG_SHORT:
                        tag.ToTagShort ().Data = short.Parse (text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                        break;

                    case TagType.TAG_INT:
                        tag.ToTagInt ().Data = int.Parse (text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                        break;

                    case TagType.TAG_LONG:
                        tag.ToTagLong ().Data = long.Parse (text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                        break;

                    case TagType.TAG_FLOAT:
                        tag.ToTagFloat ().Data = float.Parse (text, NumberStyles.Float, CultureInfo.InvariantCulture);
                        break;

                    case TagType.TAG_DOUBLE:
                        tag.ToTagDouble ().Data = double.Parse (text, NumberStyles.Float, CultureInfo.InvariantCulture);
                        break;

                    case TagType.TAG_STRING:
                        // десктоп пишет текст БЕЗ trim и без экранирований (EditValue.cs:73) —
                        // перевод строки остаётся переводом строки.
                        tag.ToTagString ().Data = (text ?? "");
                        break;

                    default:
                        // десктоп (EditValue.cs:44-90) для прочих типов ничего не делает и
                        // возвращает true — переносим как есть.
                        return true;
                }
            } catch (FormatException) {
                error = ErrorFormat;
                return false;
            } catch (OverflowException) {
                error = ErrorRange;
                return false;
            } catch (Exception) {
                // легаси-`catch { return false; }` без текста — так же и здесь
                return false;
            }

            return true;
        }

        // ---- фабрика тегов ----

        // КОПИЯ десктопной фабрики `CreateNode.cs:89-119` вместе с её дефектом: случая
        // `TAG_SHORT_ARRAY` в switch НЕТ, поэтому создание TAG_Short_Array проваливается в
        // `default: new TagNodeByte()` — то есть вместо массива коротких значений появляется
        // скалярный TAG_Byte (размер из формы при этом провалидирован и проигнорирован, потому что
        // `IsTagSizedType` (CreateNode.cs:161-175) для TAG_SHORT_ARRAY возвращает true).
        // Перенесено СОЗНАТЕЛЬНО, паритет с десктопом; дефект описан в report.md §6.
        public static TagNode CreateTag (TagType type, int size)
        {
            if (size < 0)
                size = 0;

            switch (type) {
                case TagType.TAG_BYTE:
                    return new TagNodeByte ();
                case TagType.TAG_BYTE_ARRAY:
                    return new TagNodeByteArray (new byte[size]);
                case TagType.TAG_COMPOUND:
                    return new TagNodeCompound ();
                case TagType.TAG_DOUBLE:
                    return new TagNodeDouble ();
                case TagType.TAG_FLOAT:
                    return new TagNodeFloat ();
                case TagType.TAG_INT:
                    return new TagNodeInt ();
                case TagType.TAG_INT_ARRAY:
                    return new TagNodeIntArray (new int[size]);
                case TagType.TAG_LIST:
                    return new TagNodeList (TagType.TAG_BYTE);
                case TagType.TAG_LONG:
                    return new TagNodeLong ();
                case TagType.TAG_LONG_ARRAY:
                    return new TagNodeLongArray (new long[size]);
                case TagType.TAG_SHORT:
                    return new TagNodeShort ();
                case TagType.TAG_STRING:
                    return new TagNodeString ();
                default:
                    // ВНИМАНИЕ: сюда же попадает TAG_SHORT_ARRAY (дефект upstream) и TAG_END.
                    return new TagNodeByte ();
            }
        }

        // Копия `CreateNode.cs:161-175` (IsTagSizedType): поле размера активно для 4 массивных типов,
        // включая TAG_SHORT_ARRAY — см. комментарий к CreateTag.
        public static bool IsSizedType (TagType type)
        {
            switch (type) {
                case TagType.TAG_BYTE_ARRAY:
                case TagType.TAG_INT_ARRAY:
                case TagType.TAG_SHORT_ARRAY:
                case TagType.TAG_LONG_ARRAY:
                    return true;
                default:
                    return false;
            }
        }

        // ---- имена ----

        // Копия `CreateNode.cs:127-145` (ValidateNameInput): trim, непустое, дубликат без изъятий.
        public static bool ValidateNewName (string text, IList<string> restricted, out string trimmed, out string error)
        {
            error = null;
            trimmed = (text == null) ? "" : text.Trim ();

            if (string.IsNullOrEmpty (trimmed)) {
                error = ErrorEmptyName;
                return false;
            }

            if (restricted != null && restricted.Contains (trimmed)) {
                error = ErrorDuplicateName;
                return false;
            }

            return true;
        }

        // Копия `EditName.cs:54-69` (ValidateNameInput): trim; пустое имя запрещено, только если
        // `!AllowEmpty` (у `NbtFileDataNode.RenameNode` AllowEmpty = true — NbtFileDataNode.cs:159-161);
        // дубликат отвергается, КРОМЕ случая «имя не менялось» (`text != _originalName` в EditName.cs:62) —
        // иначе легаси-проверка отбила бы сам rename, потому что `TagDataNode.RenameNode` кладёт в
        // `RestrictedValues` и ТЕКУЩЕЕ имя тега (TagDataNode.cs:259-260, report.md §6).
        public static bool ValidateRenamedName (string text, string original, IList<string> restricted, bool allowEmpty, out string trimmed, out string error)
        {
            error = null;
            trimmed = (text == null) ? "" : text.Trim ();

            if (string.IsNullOrEmpty (trimmed) && !allowEmpty) {
                error = ErrorEmptyName;
                return false;
            }

            if (trimmed != original && restricted != null && restricted.Contains (trimmed)) {
                error = ErrorDuplicateName;
                return false;
            }

            return true;
        }

        // Копия `CreateNode.cs:147-159` (ValidateSizeInput): TryParse + `Math.Max(0, …)`.
        // Культура — инвариантная (см. отступление №1 выше).
        public static bool TryParseSize (string text, out int size)
        {
            string trimmed = (text == null) ? "" : text.Trim ();

            if (!int.TryParse (trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out size))
                return false;

            size = Math.Max (0, size);
            return true;
        }

        // ---- кодек системного буфера обмена ----
        //
        // Android `ClipboardManager` умеет хранить только текст/HTML/URI-наборы, поэтому NBT-поток
        // (`NbtClipboardData.SerializeNode` — это полноценный NBT-файл с обёрткой `{root: <tag>}`,
        // report.md §6) переносится в base64 с собственным маркером формата.
        //
        // Формат строки:   NBTE-CLIP1:<base64 payload>
        // payload:         [int32 big-endian nameLen][UTF-8 имя (nameLen байт)][байты SerializeNode(Node)]
        //                  nameLen == -1 означает Name == null (пустая строка — nameLen == 0).
        //
        // Хвост NBT-payload'а — всегда тег TAG_End (0x00): сериализуется compound-корень
        // (`0A 00 04 root … 00 00`), поэтому декодер дополнительно требует 0x00 в конце — иначе
        // обрезанный base64 молча дал бы «урезанное, но валидное» дерево. Полная потеря целого тега
        // на границе среза остаётся принципиально неразличимой (в payload нет поля длины) —
        // ограничение формата, зафиксировано в отчёте.
        public const string ClipPrefix = "NBTE-CLIP1:";

        public static string EncodeClip (NbtClipboardData data)
        {
            if (data == null)
                return null;

            // TagNodeNull (GetTagType() == TAG_END) в кодирование не попадает: десериализация
            // такого узла всё равно дала бы null.
            if (data.Node == null || data.Node is TagNodeNull)
                return null;

            byte[] nbt;
            try {
                nbt = NbtClipboardData.SerializeNode (data.Node);
            } catch (Exception) {
                return null;
            }

            if (nbt == null || nbt.Length == 0)
                return null;

            byte[] name = (data.Name == null) ? null : Encoding.UTF8.GetBytes (data.Name);
            int nameLen = (name == null) ? -1 : name.Length;

            byte[] buf = new byte[4 + (name == null ? 0 : name.Length) + nbt.Length];
            buf[0] = (byte) (nameLen >> 24);
            buf[1] = (byte) (nameLen >> 16);
            buf[2] = (byte) (nameLen >> 8);
            buf[3] = (byte) nameLen;

            int offset = 4;
            if (name != null) {
                Array.Copy (name, 0, buf, offset, name.Length);
                offset += name.Length;
            }

            Array.Copy (nbt, 0, buf, offset, nbt.Length);

            return ClipPrefix + Convert.ToBase64String (buf);
        }

        // Декод молча возвращает false на: null/пусто, чужой текст без префикса, битый base64,
        // обрезанный payload, отсутствие ключа `root` в NBT-дереве, прочую порчу. Исключений наружу.
        public static bool TryDecodeClip (string text, out NbtClipboardData data)
        {
            data = null;

            if (string.IsNullOrEmpty (text))
                return false;

            string body = text.Trim ();
            if (!body.StartsWith (ClipPrefix, StringComparison.Ordinal))
                return false;

            try {
                string b64 = body.Substring (ClipPrefix.Length).Trim ();
                if (b64.Length == 0)
                    return false;

                byte[] raw = Convert.FromBase64String (b64);
                if (raw.Length < 4)
                    return false;

                int nameLen = (raw[0] << 24) | (raw[1] << 16) | (raw[2] << 8) | raw[3];
                if (nameLen < -1)
                    return false;

                int offset = 4;
                string name = null;

                if (nameLen >= 0) {
                    if (nameLen > raw.Length - offset)
                        return false;

                    name = Encoding.UTF8.GetString (raw, offset, nameLen);
                    offset += nameLen;
                }

                int payloadLen = raw.Length - offset;
                if (payloadLen <= 0)
                    return false;

                // хвост корректного payload'а — TAG_End (0x00), см. комментарий к формату
                if (raw[raw.Length - 1] != 0)
                    return false;

                byte[] payload = new byte[payloadLen];
                Array.Copy (raw, offset, payload, 0, payloadLen);

                TagNode node = NbtClipboardData.DeserializeNode (payload);
                if (node == null || node is TagNodeNull)
                    return false;

                data = new NbtClipboardData (name, node);
                return true;
            } catch (Exception) {
                data = null;
                return false;
            }
        }

        // Короткое имя типа для logcat-полей (`tagtype=TAG_Int`, `type=-`).
        public static string TagTypeName (TagNode node)
        {
            if (node == null)
                return "-";

            return node.GetTagType ().ToString ();
        }

        // ============================================================
        //  Какое значение показывать в поле `display=` строки NBTE-EDIT
        // ============================================================
        //
        // ФОРМАТЫ S8-СТРОК (таблица форматов и регэкспов) живут в `NbtProbeLog.cs` — там же, где и
        // печать, чтобы они не разъезжались. Зонд `scripts\verify\s8probe` компилирует и ЭТОТ файл,
        // и `NbtProbeLog.cs` (с заглушкой `Android.Util.Log`), поэтому форматы проверяются без
        // устройства. Здесь остаётся только чистая логика выбора значения, которую вызывает
        // `MainActivity.EditNodeCore`.

        // Безопасный `NodeDisplay`: легаси-свойство зависит от типа узла и от его раскрытия
        // (нераскрытый контейнер может бросить исключение), а для лога оно опционально, поэтому
        // исключение не должно ронять операцию (report.md §6).
        public static string SafeDisplay (DataNode node)
        {
            try {
                return (node == null) ? "" : (node.NodeDisplay ?? "");
            } catch (Exception) {
                return "";
            }
        }

        // Какое значение идёт в `display=` строки NBTE-EDIT.
        //
        // При `result=ok` — ОБЯЗАТЕЛЬНО состояние ПОСЛЕ применения: `NodeDisplay`, снятый ДО правки,
        // показывает старое значение, и строка вида `NBTE-EDIT /level.dat/Data/Difficulty
        // tagtype=TAG_BYTE result=ok display=Difficulty:_2` при фактически применённом 7 прямо
        // противоречит и дереву на экране, и файлу на диске (так было в первой версии S8 —
        // поймано смоуком на устройстве, report.md §6).
        public static string EditDisplayValue (DataNode node, string result, string displayBeforeEdit)
        {
            if (result == "ok")
                return SafeDisplay (node);

            return displayBeforeEdit ?? "";
        }
    }
}
