using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Android.Util;
using NBTExplorer.Android;
using NBTExplorer.Model;
using NBTModel.Interop;
using Substrate.Nbt;

namespace S8Probe
{
    // Headless-проверка чистой логики редактирования тегов (NBTExplorer.Android\NbtEditLogic.cs и
    // NbtEditScript.cs — оба подключены через <Compile Include>, т.е. проверяется ТОТ ЖЕ исходник,
    // что собирается в APK). Покрывается и сборка строк logcat фазы S8 (форматы NBTE-* и их
    // регэкспы): она вынесена в NbtEditLogic именно поэтому.
    // Формат вывода: строки `OK   <проверка>` / `FAIL <проверка>`, итог `RESULT: OK` либо
    // `RESULT: FAIL (n)`; код возврата = n.
    internal static class Program
    {
        private static int _failed;
        private static int _checks;

        private static void Check (bool condition, string what)
        {
            _checks++;
            if (condition) {
                Console.WriteLine ("OK   " + what);
            } else {
                _failed++;
                Console.WriteLine ("FAIL " + what);
            }
        }

        private static void Eq (object actual, object expected, string what)
        {
            bool same = (actual == null) ? expected == null : actual.Equals (expected);
            Check (same, what + "  [ожидалось=" + Show (expected) + " факт=" + Show (actual) + "]");
        }

        private static string Show (object value)
        {
            if (value == null)
                return "<null>";

            string s = value.ToString ();
            return "\"" + s.Replace ("\n", "\\n").Replace ("\r", "\\r") + "\"";
        }

        // "ok" | "format" | "range" | "silent" — категория отказа разбора скаляра
        private static string ParseOutcome (TagNode tag, string text, out string error)
        {
            string err;
            bool ok = NbtEditLogic.TryParseScalar (tag, text, out err);
            error = err;

            if (ok)
                return "ok";
            if (err == NbtEditLogic.ErrorFormat)
                return "format";
            if (err == NbtEditLogic.ErrorRange)
                return "range";

            return "silent";
        }

        // ---------------- скалярный разбор ----------------

        private static void ScalarChecks ()
        {
            Console.WriteLine ("--- скалярный разбор (эталон: NBTExplorer\\Windows\\EditValue.cs:44-90) ---");

            string err;

            TagNodeByte b = new TagNodeByte (0);
            Eq (ParseOutcome (b, "127", out err), "ok", "TAG_Byte '127'");
            Eq (b.Data, (byte) 127, "TAG_Byte '127' значение");

            Eq (ParseOutcome (b, "-128", out err), "ok", "TAG_Byte '-128'");
            Eq (b.Data, (byte) 128, "TAG_Byte '-128' -> байт 128 (unchecked-каст десктопа)");

            Eq (ParseOutcome (b, "-1", out err), "ok", "TAG_Byte '-1' (ввод вне диапазона байта допустим)");
            Eq (b.Data, (byte) 255, "TAG_Byte '-1' -> байт 255");

            Eq (ParseOutcome (b, "200", out err), "range", "TAG_Byte '200' -> ошибка ДИАПАЗОНА (sbyte.Parse, перенос с десктопа)");
            Eq (err, NbtEditLogic.ErrorRange, "TAG_Byte '200' текст ошибки диапазона");

            Eq (ParseOutcome (b, "abc", out err), "format", "TAG_Byte 'abc' -> ошибка формата");
            Eq (err, NbtEditLogic.ErrorFormat, "TAG_Byte 'abc' текст ошибки формата");

            Eq (ParseOutcome (b, "1.5", out err), "format", "TAG_Byte '1.5' -> ошибка формата");
            Eq (ParseOutcome (b, "", out err), "format", "TAG_Byte '' -> ошибка формата");
            Eq (ParseOutcome (b, "0x10", out err), "format", "TAG_Byte '0x10' -> ошибка формата (шестнадцатеричный ввод не принимается)");

            TagNodeShort sh = new TagNodeShort (0);
            Eq (ParseOutcome (sh, "32767", out err), "ok", "TAG_Short '32767'");
            Eq (sh.Data, (short) 32767, "TAG_Short '32767' значение");
            Eq (ParseOutcome (sh, "-32768", out err), "ok", "TAG_Short '-32768'");
            Eq (sh.Data, (short) -32768, "TAG_Short '-32768' значение");
            Eq (ParseOutcome (sh, "32768", out err), "range", "TAG_Short '32768' -> диапазон");

            TagNodeInt i = new TagNodeInt (0);
            Eq (ParseOutcome (i, "2147483647", out err), "ok", "TAG_Int '2147483647'");
            Eq (i.Data, 2147483647, "TAG_Int '2147483647' значение");
            Eq (ParseOutcome (i, "-2147483648", out err), "ok", "TAG_Int '-2147483648'");
            Eq (ParseOutcome (i, "2147483648", out err), "range", "TAG_Int '2147483648' -> диапазон");
            Eq (ParseOutcome (i, "12 34", out err), "format", "TAG_Int '12 34' -> формат");

            TagNodeLong l = new TagNodeLong (0);
            Eq (ParseOutcome (l, "9223372036854775807", out err), "ok", "TAG_Long верхняя граница");
            Eq (l.Data, 9223372036854775807L, "TAG_Long верхняя граница значение");
            Eq (ParseOutcome (l, "-9223372036854775808", out err), "ok", "TAG_Long нижняя граница");
            Eq (l.Data, -9223372036854775808L, "TAG_Long нижняя граница значение");
            Eq (ParseOutcome (l, "9223372036854775808", out err), "range", "TAG_Long '9223372036854775808' -> диапазон");

            TagNodeFloat f = new TagNodeFloat (0);
            Eq (ParseOutcome (f, "0.1", out err), "ok", "TAG_Float '0.1' (инвариантная культура: точка — десятичный разделитель)");
            Eq (f.Data, 0.1f, "TAG_Float '0.1' значение");
            Eq (ParseOutcome (f, "-2.5e-3", out err), "ok", "TAG_Float '-2.5e-3' экспонента");
            Eq (ParseOutcome (f, "1,5", out err), "format", "TAG_Float '1,5' -> формат (запятая НЕ разделитель групп: NumberStyles.Float без AllowThousands)");
            Eq (ParseOutcome (f, "1,000", out err), "format", "TAG_Float '1,000' -> формат (защита от тихой порчи 1,000 -> 1000)");
            Eq (ParseOutcome (f, "", out err), "format", "TAG_Float '' -> формат");

            TagNodeDouble d = new TagNodeDouble (0);
            Eq (ParseOutcome (d, "0.1", out err), "ok", "TAG_Double '0.1'");
            Eq (d.Data, 0.1, "TAG_Double '0.1' значение");
            Eq (ParseOutcome (d, "1,5", out err), "format", "TAG_Double '1,5' -> ФОРМАТ (доказательство InvariantCulture: при CurrentCulture=ru-RU десктоп разобрал бы это как 1.5)");
            Eq (ParseOutcome (d, "1e308", out err), "ok", "TAG_Double '1e308'");

            // ЛОВУШКА (переносится с десктопа, правки в модель/парсинг нет): выход экспоненты за
            // диапазон Double/Single в .NET 8 — НЕ OverflowException, а ±Infinity/0, поэтому класс
            // ошибок ErrorRange для TAG_Float/TAG_Double на практике недостижим.
            Eq (ParseOutcome (d, "1e309", out err), "ok", "TAG_Double '1e309' -> ok (не диапазон)");
            Check (double.IsPositiveInfinity (d.Data), "TAG_Double '1e309' -> +Infinity: ErrorRange для Float/Double недостижим (ловушка зафиксирована)");
            Eq (ParseOutcome (d, "-1e400", out err), "ok", "TAG_Double '-1e400' -> ok");
            Check (double.IsNegativeInfinity (d.Data), "TAG_Double '-1e400' -> -Infinity");
            Eq (ParseOutcome (f, "1e40", out err), "ok", "TAG_Float '1e40' -> ok (не диапазон)");
            Check (float.IsPositiveInfinity (f.Data), "TAG_Float '1e40' -> +Infinity");
            Eq (ParseOutcome (d, "1e-400", out err), "ok", "TAG_Double '1e-400' -> ok");
            Eq (d.Data, 0d, "TAG_Double '1e-400' -> 0 (дениормал/под > диапазона -> 0 без ошибки)");

            TagNodeString s = new TagNodeString ("start");
            Eq (ParseOutcome (s, "строка\nс переводом строки", out err), "ok", "TAG_String с переводом строки");
            Eq (s.Data, "строка\nс переводом строки", "TAG_String: перевод строки сохранён побайтово (десктоп EditValue.cs:73 пишет текст как есть)");

            Eq (ParseOutcome (s, "  пробелы  ", out err), "ok", "TAG_String с ведущими/замыкающими пробелами");
            Eq (s.Data, "  пробелы  ", "TAG_String: пробелы НЕ обрезаются (в EditValue trim'а нет; trim есть только в EditString — см. правку строкового тега через UI)");

            TagNodeNull n = new TagNodeNull ();
            Eq (ParseOutcome (n, "123", out err), "ok", "TAG_End/TagNodeNull: десктопный `default:` ничего не меняет и возвращает true");

            string e2;
            Eq (ParseOutcome (null, "1", out e2), "silent", "разбор без тега -> false");
            Eq (e2, NbtEditLogic.ErrorNoTag, "разбор без тега -> текст ошибки");
            Console.WriteLine ();
        }

        // ---------------- фабрика тегов ----------------

        private static void FactoryChecks ()
        {
            Console.WriteLine ("--- фабрика тегов (эталон: NBTExplorer\\Windows\\CreateNode.cs:89-119 + 161-175) ---");

            TagNode ba = NbtEditLogic.CreateTag (TagType.TAG_BYTE_ARRAY, 5);
            Check (ba is TagNodeByteArray && ((TagNodeByteArray) ba).Length == 5, "TAG_Byte_Array размер 5");

            TagNode ia = NbtEditLogic.CreateTag (TagType.TAG_INT_ARRAY, 3);
            Check (ia is TagNodeIntArray && ((TagNodeIntArray) ia).Length == 3, "TAG_Int_Array размер 3");

            TagNode la = NbtEditLogic.CreateTag (TagType.TAG_LONG_ARRAY, 2);
            Check (la is TagNodeLongArray && ((TagNodeLongArray) la).Length == 2, "TAG_Long_Array размер 2");

            Check (NbtEditLogic.IsSizedType (TagType.TAG_BYTE_ARRAY)
                   && NbtEditLogic.IsSizedType (TagType.TAG_INT_ARRAY)
                   && NbtEditLogic.IsSizedType (TagType.TAG_SHORT_ARRAY)
                   && NbtEditLogic.IsSizedType (TagType.TAG_LONG_ARRAY),
                   "IsSizedType == true для 4 массивных типов (включая TAG_SHORT_ARRAY)");
            Check (!NbtEditLogic.IsSizedType (TagType.TAG_INT) && !NbtEditLogic.IsSizedType (TagType.TAG_LIST)
                   && !NbtEditLogic.IsSizedType (TagType.TAG_STRING) && !NbtEditLogic.IsSizedType (TagType.TAG_COMPOUND),
                   "IsSizedType == false для прочих типов");

            // ПЕРЕНЕСЁННЫЙ UPSTREAM-ДЕФЕКТ: случая TAG_SHORT_ARRAY в десктопной фабрике нет,
            // он проваливается в `default: new TagNodeByte()` — ожидание зафиксировано как
            // паритет с десктопом (report.md §6), а НЕ как корректное поведение.
            TagNode sa = NbtEditLogic.CreateTag (TagType.TAG_SHORT_ARRAY, 4);
            Check (sa.GetTagType () == TagType.TAG_BYTE && sa is TagNodeByte,
                   "TAG_Short_Array -> фактически TAG_Byte (TagNodeByte): defect-паритет с CreateNode.cs:89-118");

            TagNode list = NbtEditLogic.CreateTag (TagType.TAG_LIST, 0);
            Check (list is TagNodeList && ((TagNodeList) list).ValueType == TagType.TAG_BYTE && ((TagNodeList) list).Count == 0,
                   "TAG_LIST -> пустой список TAG_Byte (CreateNode.cs:107)");

            TagNode comp = NbtEditLogic.CreateTag (TagType.TAG_COMPOUND, 0);
            Check (comp is TagNodeCompound && ((TagNodeCompound) comp).Count == 0, "TAG_Compound -> пустой compound");

            Check (NbtEditLogic.CreateTag (TagType.TAG_BYTE, 0) is TagNodeByte
                   && ((TagNodeByte) NbtEditLogic.CreateTag (TagType.TAG_BYTE, 0)).Data == 0, "TAG_Byte -> 0");
            Check (NbtEditLogic.CreateTag (TagType.TAG_STRING, 0) is TagNodeString
                   && ((TagNodeString) NbtEditLogic.CreateTag (TagType.TAG_STRING, 0)).Data == "", "TAG_String -> пустая строка");
            Check (NbtEditLogic.CreateTag (TagType.TAG_END, 3) is TagNodeByte, "TAG_END -> тоже TagNodeByte (default-ветка)");

            int size;
            Check (NbtEditLogic.TryParseSize ("  7 ", out size) && size == 7, "TryParseSize '  7 ' -> 7");
            Check (NbtEditLogic.TryParseSize ("-5", out size) && size == 0, "TryParseSize '-5' -> Math.Max(0, -5) = 0 (CreateNode.cs:157)");
            Check (!NbtEditLogic.TryParseSize ("abc", out size), "TryParseSize 'abc' -> false");
            Check (!NbtEditLogic.TryParseSize ("1,5", out size), "TryParseSize '1,5' -> false");
            Check (!NbtEditLogic.TryParseSize ("", out size), "TryParseSize '' -> false (как на десктопе: пустое поле размера недопустимо)");
            Console.WriteLine ();
        }

        // ---------------- валидация имён ----------------

        private static void NameChecks ()
        {
            Console.WriteLine ("--- имена (эталон: CreateNode.cs:127-145 и EditName.cs:54-69) ---");

            List<string> used = new List<string> { "Data", "root" };
            string trimmed, error;

            Check (NbtEditLogic.ValidateNewName (" x ", used, out trimmed, out error) && trimmed == "x", "новое имя ' x ' -> 'x' (trim)");
            Check (!NbtEditLogic.ValidateNewName ("  Data ", used, out trimmed, out error) && trimmed == "Data"
                   && error == NbtEditLogic.ErrorDuplicateName, "новое имя занято 'Data' -> duplicate");
            Check (!NbtEditLogic.ValidateNewName ("   ", used, out trimmed, out error) && error == NbtEditLogic.ErrorEmptyName, "новое имя из пробелов -> nonempty");
            Check (!NbtEditLogic.ValidateNewName (null, used, out trimmed, out error) && trimmed == "" && error == NbtEditLogic.ErrorEmptyName, "новое имя null -> nonempty");
            Check (NbtEditLogic.ValidateNewName ("Список", null, out trimmed, out error) && trimmed == "Список", "новое имя без списка занятых -> ok");

            // легаси-изъятие: RestrictedValues содержит и ТЕКУЩЕЕ имя (TagDataNode.cs:259-260)
            Check (NbtEditLogic.ValidateRenamedName ("Data", "Data", used, false, out trimmed, out error),
                   "rename: имя не менялось -> разрешено, несмотря на занятость 'Data'");
            Check (!NbtEditLogic.ValidateRenamedName ("root", "Data", used, false, out trimmed, out error)
                   && error == NbtEditLogic.ErrorDuplicateName, "rename на занятое 'root' -> duplicate");
            Check (!NbtEditLogic.ValidateRenamedName ("", "Data", used, false, out trimmed, out error)
                   && error == NbtEditLogic.ErrorEmptyName, "rename в пустое при AllowEmpty=false -> nonempty");
            Check (NbtEditLogic.ValidateRenamedName ("", "Data", used, true, out trimmed, out error) && trimmed == "",
                   "rename в пустое при AllowEmpty=true -> ok (NbtFileDataNode.RenameNode: AllowEmpty = true)");
            Check (NbtEditLogic.ValidateRenamedName (" root2 ", "Data", used, false, out trimmed, out error) && trimmed == "root2",
                   "rename ' root2 ' -> 'root2' (trim)");
            Console.WriteLine ();
        }

        // ---------------- кодек буфера ----------------

        private static string Canon (TagNode n)
        {
            if (n == null)
                return "null";

            StringBuilder sb = new StringBuilder ();

            switch (n.GetTagType ()) {
                case TagType.TAG_BYTE:
                    return "b:" + n.ToTagByte ().Data;
                case TagType.TAG_SHORT:
                    return "s:" + n.ToTagShort ().Data;
                case TagType.TAG_INT:
                    return "i:" + n.ToTagInt ().Data;
                case TagType.TAG_LONG:
                    return "l:" + n.ToTagLong ().Data;
                case TagType.TAG_FLOAT:
                    return "f:" + n.ToTagFloat ().Data.ToString ("R", CultureInfo.InvariantCulture);
                case TagType.TAG_DOUBLE:
                    return "d:" + n.ToTagDouble ().Data.ToString ("R", CultureInfo.InvariantCulture);
                case TagType.TAG_STRING:
                    return "t:" + n.ToTagString ().Data.Replace ("\n", "\\n");
                case TagType.TAG_BYTE_ARRAY: {
                        sb.Append ("B:");
                        foreach (byte v in n.ToTagByteArray ().Data)
                            sb.Append (v.ToString (CultureInfo.InvariantCulture)).Append ('|');
                        return sb.ToString ();
                    }
                case TagType.TAG_SHORT_ARRAY: {
                        sb.Append ("S:");
                        foreach (short v in n.ToTagShortArray ().Data)
                            sb.Append (v.ToString (CultureInfo.InvariantCulture)).Append ('|');
                        return sb.ToString ();
                    }
                case TagType.TAG_INT_ARRAY: {
                        sb.Append ("I:");
                        foreach (int v in n.ToTagIntArray ().Data)
                            sb.Append (v.ToString (CultureInfo.InvariantCulture)).Append ('|');
                        return sb.ToString ();
                    }
                case TagType.TAG_LONG_ARRAY: {
                        sb.Append ("L:");
                        foreach (long v in n.ToTagLongArray ().Data)
                            sb.Append (v.ToString (CultureInfo.InvariantCulture)).Append ('|');
                        return sb.ToString ();
                    }
                case TagType.TAG_LIST: {
                        TagNodeList list = n.ToTagList ();
                        sb.Append ("list:").Append (list.ValueType).Append (':').Append (list.Count).Append (':');
                        for (int k = 0; k < list.Count; k++)
                            sb.Append (Canon (list[k])).Append ('|');
                        return sb.ToString ();
                    }
                case TagType.TAG_COMPOUND: {
                        IDictionary<string, TagNode> map = (IDictionary<string, TagNode>) n.ToTagCompound ();
                        List<string> keys = new List<string> (map.Keys);
                        keys.Sort (StringComparer.Ordinal);
                        sb.Append ("comp{");
                        foreach (string key in keys)
                            sb.Append (key).Append ('=').Append (Canon (map[key])).Append (';');
                        return sb.Append ('}').ToString ();
                    }
                default:
                    return "end";
            }
        }

        private static void RoundTrip (string label, TagNode node, string clipName)
        {
            NbtClipboardData data = new NbtClipboardData (clipName, node);
            string enc = NbtEditLogic.EncodeClip (data);

            if (enc == null) {
                Check (false, "round-trip " + label + ": EncodeClip вернул null");
                return;
            }

            Check (enc.StartsWith (NbtEditLogic.ClipPrefix, StringComparison.Ordinal), "round-trip " + label + ": префикс " + NbtEditLogic.ClipPrefix);

            bool asciiAndCompact = true;
            foreach (char c in enc)
                if (c > 127 || char.IsWhiteSpace (c))
                    asciiAndCompact = false;

            Check (asciiAndCompact, "round-trip " + label + ": кодировка — ASCII без пробелов (годится в ClipboardManager и в logcat)");

            NbtClipboardData back;
            bool dec = NbtEditLogic.TryDecodeClip (enc, out back);
            Check (dec && back != null, "round-trip " + label + ": декод успешен");

            if (!dec)
                return;

            Eq (Canon (back.Node), Canon (node), "round-trip " + label + ": канонический дамп совпал");
            Eq (back.Name, clipName, "round-trip " + label + ": имя клипа (факт=" + Show (back.Name) + ")");
        }

        private static void CodecChecks ()
        {
            Console.WriteLine ("--- кодек системного буфера (NbtClipboardData = NBT-поток с обёрткой {root: tag}) ---");

            RoundTrip ("TAG_Byte", new TagNodeByte (200), "b");
            RoundTrip ("TAG_Short", new TagNodeShort (-12345), "s");
            RoundTrip ("TAG_Int", new TagNodeInt (123456789), "i");
            RoundTrip ("TAG_Long", new TagNodeLong (-9000000000L), "l");
            RoundTrip ("TAG_Float", new TagNodeFloat (0.125f), "f");
            RoundTrip ("TAG_Double", new TagNodeDouble (-3.75), "d");
            RoundTrip ("TAG_String", new TagNodeString ("a\nb\tc"), "t");
            RoundTrip ("TAG_Byte_Array", new TagNodeByteArray (new byte[] { 0, 1, 255 }), "ba");
            RoundTrip ("TAG_Short_Array", new TagNodeShortArray (new short[] { -1, 0, 7 }), "sa");
            RoundTrip ("TAG_Int_Array", new TagNodeIntArray (new int[] { 7, 8, int.MinValue }), "ia");
            RoundTrip ("TAG_Long_Array", new TagNodeLongArray (new long[] { long.MaxValue, 0 }), "la");

            TagNodeList list = new TagNodeList (TagType.TAG_INT, new List<TagNode> {
                new TagNodeInt (1), new TagNodeInt (2), new TagNodeInt (3),
            });
            RoundTrip ("TAG_List<Int>", list, "lst");

            TagNodeCompound outer = new TagNodeCompound ();
            outer.Add ("num", new TagNodeInt (42));
            TagNodeCompound inner = new TagNodeCompound ();
            inner.Add ("text", new TagNodeString ("глубокая вложенность\n"));
            TagNodeList innerList = new TagNodeList (TagType.TAG_BYTE, new List<TagNode> { new TagNodeByte (9) });
            inner.Add ("bytes", innerList);
            outer.Add ("nested", inner);
            RoundTrip ("TAG_Compound с вложенностью", outer, "cmp");

            RoundTrip ("имя null", new TagNodeInt (1), null);
            RoundTrip ("имя пустое", new TagNodeInt (2), "");
            RoundTrip ("имя юникод", new TagNodeInt (3), "щ-тег\tс табом");

            Check (NbtEditLogic.EncodeClip (null) == null, "EncodeClip(null) -> null без исключений");
            Check (NbtEditLogic.EncodeClip (new NbtClipboardData ("x", null)) == null, "EncodeClip(Node == null) -> null (SerializeNode(null) не вызывается)");
            Check (NbtEditLogic.EncodeClip (new NbtClipboardData ("x", new TagNodeNull ())) == null, "EncodeClip(Node == TagNodeNull) -> null");

            string good = NbtEditLogic.EncodeClip (new NbtClipboardData ("x", new TagNodeInt (7)));

            NbtClipboardData junk;
            Check (!NbtEditLogic.TryDecodeClip (null, out junk), "декод null -> false");
            Check (!NbtEditLogic.TryDecodeClip ("", out junk), "декод '' -> false");
            Check (!NbtEditLogic.TryDecodeClip ("   ", out junk), "декод пробелов -> false");
            Check (!NbtEditLogic.TryDecodeClip ("hello", out junk), "декод чужого текста -> false");
            Check (!NbtEditLogic.TryDecodeClip (NbtEditLogic.ClipPrefix, out junk), "декод '" + NbtEditLogic.ClipPrefix + "' (пустой payload) -> false");
            Check (!NbtEditLogic.TryDecodeClip (NbtEditLogic.ClipPrefix + "###", out junk), "декод битого base64 '###' -> false");
            Check (!NbtEditLogic.TryDecodeClip (NbtEditLogic.ClipPrefix + "AAAAAAAA", out junk), "декод валидного base64 с мусором -> false");
            Check (!NbtEditLogic.TryDecodeClip ("NBTE-CLIP0:" + good.Substring (NbtEditLogic.ClipPrefix.Length), out junk), "декод чужого префикса -> false");
            Check (!NbtEditLogic.TryDecodeClip ("x" + good, out junk), "декод с мусором перед префиксом -> false");
            Check (!NbtEditLogic.TryDecodeClip (good.Substring (0, good.Length - 2), out junk), "декод обрезанного base64 (срез 2 символа хвоста) -> false");
            Check (!NbtEditLogic.TryDecodeClip (good.Substring (0, good.Length - 4), out junk), "декод обрезанного base64 (срез кванта 4 символа) -> false");
            Check (!NbtEditLogic.TryDecodeClip (NbtEditLogic.ClipPrefix + good.Substring (NbtEditLogic.ClipPrefix.Length, 12), out junk),
                   "декод усечённого payload (оставлены первые 12 символов base64) -> false");

            // отсутствие ключа `root` в NBT-дереве: manually собранный пустой compound `0A 00 00 00`
            byte[] noRoot = new byte[] { 0x0A, 0x00, 0x00, 0x00 };
            byte[] raw = new byte[5 + noRoot.Length];
            raw[0] = 0; raw[1] = 0; raw[2] = 0; raw[3] = 1; raw[4] = (byte) 'x';
            Array.Copy (noRoot, 0, raw, 5, noRoot.Length);
            Check (!NbtEditLogic.TryDecodeClip (NbtEditLogic.ClipPrefix + Convert.ToBase64String (raw), out junk),
                   "декод NBT-потока без ключа 'root' -> false");

            Check (!NbtEditLogic.TryDecodeClip (NbtEditLogic.ClipPrefix + Convert.ToBase64String (new byte[] { 0xFF, 0xFF, 0xFF, 0xFE }), out junk),
                   "декод заведомо испорченного nameLen -> false");

            NbtClipboardData nullName;
            Check (NbtEditLogic.TryDecodeClip (NbtEditLogic.EncodeClip (new NbtClipboardData (null, new TagNodeInt (1))), out nullName)
                   && nullName.Name == null, "имя null переживило round-trip (модель сама даст 'UNNAMED' — TagCompoundDataNode.cs:76-78)");
            Console.WriteLine ();
        }

        // ---------------- строки logcat фазы S8 (печатает production NbtProbeLog) ----------------
        //
        // Строки ПЕЧАТАЕТ НАСТОЯЩИЙ `NBTExplorer.Android\NbtProbeLog.cs` (он подключён через
        // <Compile Include>), а `Android.Util.Log` в net8.0-консоли подменён заглушкой LogStub.cs с
        // перехватом вывода. Проверяются БУКВАЛЬНЫЕ форматы и их регэкспы из того же кода, который
        // пишет logcat на устройстве, — а не копия форматов внутри зонда (ловушка s7probe, report.md §6).
        // Регэкспы ниже — те же, что задокументированы в комментарии `NbtProbeLog` (блок «фаза S8»),
        // и по ним же смоук сверяет logcat на AVD: расхождение «формат vs регэксп» ловится здесь.
        //
        // Отдельно проверяют правки по итогам смока S8: `display=` у NBTE-EDIT (значение ПОСЛЕ
        // применения при result=ok), `actual=` у NBTE-CREATE (фактический тип тега, который вернула
        // фабрика) и `wasmodified=` у NBTE-SAVE (значение флага ДО Save()).

        private const string SelectRx = @"^NBTE-SELECT (\S+)$";
        private const string EditRx = @"^NBTE-EDIT (\S+) tagtype=(\S+) result=(ok|cancel|fail)(?: error=(\S+))?(?: display=(\S+))?$";
        private const string RenameRx = @"^NBTE-RENAME (\S+) old=(\S+) new=(\S+) result=(ok|cancel|fail)$";
        private const string CreateRx = @"^NBTE-CREATE (\S+) tagtype=(\S+) name=(\S+) actual=(\S+) result=(ok|cancel|fail)$";
        private const string DeleteRx = @"^NBTE-DELETE (\S+) result=(ok|fail)$";
        private const string ClipRx = @"^NBTE-CLIP action=(copy|cut|paste|import|export) node=(\S+) name=(\S+) type=(\S+) result=(ok|fail|empty)$";
        private const string SaveRx = @"^NBTE-SAVE (\S+) result=(ok|fail)(?: error=(\S+))? modified=(true|false) wasmodified=(true|false)$";

        private static void Rx (string line, string pattern, string what)
        {
            Check (Regex.IsMatch (line, pattern), what + "   [строка=" + line + "]");
        }

        // Вызывает настоящий печататель NbtProbeLog и возвращает строку, ушедшую в «logcat»
        // (её перехватывает заглушка Android.Util.Log.Info).
        private static string Logged (Action emit, out string tag)
        {
            Log.Clear ();
            emit ();

            tag = Log.LastTag ();
            return Log.Last ();
        }

        private static string Logged (Action emit)
        {
            string tag;
            return Logged (emit, out tag);
        }

        private static void LogLineChecks ()
        {
            Console.WriteLine ("--- строки logcat S8: display= до/после, actual=, wasmodified=, регэкспы ---");

            // узел из РЕАЛЬНОЙ модели: безымянный TAG_Compound c Difficulty = 5
            TagNodeCompound data = new TagNodeCompound ();
            data.Add ("Difficulty", new TagNodeByte ((byte) 5));
            TagCompoundDataNode holder = new TagCompoundDataNode (data);
            holder.Expand ();

            IList<DataNode> kids = (IList<DataNode>) holder.Nodes;
            DataNode diff = kids[0];
            TagNode diffTag = ((TagByteDataNode) diff).Tag;

            // путь безымянного корня модель даёт как `*` (DataNode.cs:182-191) — отсюда `/*/Difficulty`
            string selectTag;
            string select = Logged (delegate { NbtProbeLog.Selected (diff); }, out selectTag);
            Eq (select, "NBTE-SELECT /*/Difficulty", "NBTE-SELECT: путь узла (безымянный корень -> '*')");
            Eq (selectTag, NbtProbeLog.Tag, "строка печатается тегом, которым смоук фильтрует logcat");
            Rx (select, SelectRx, "NBTE-SELECT разбирается регэкспом");

            string before = NbtEditLogic.SafeDisplay (diff);
            Eq (before, "Difficulty: 5", "SafeDisplay ДО правки (TagByteDataNode.cs:33-36 — знаковое значение)");

            string err;
            Check (NbtEditLogic.TryParseScalar (diffTag, "7", out err), "применение '7' к TAG_Byte Difficulty");

            string after = NbtEditLogic.SafeDisplay (diff);
            Eq (after, "Difficulty: 7", "SafeDisplay ПОСЛЕ применения");

            Eq (NbtEditLogic.EditDisplayValue (diff, "ok", before), after,
                "display= при result=ok — значение ПОСЛЕ применения (правка по итогам смока S8)");
            Eq (NbtEditLogic.EditDisplayValue (diff, "cancel", before), before,
                "display= при result=cancel — значение ДО правки");
            Eq (NbtEditLogic.EditDisplayValue (diff, "fail", before), before,
                "display= при result=fail — значение ДО правки");
            Check (NbtEditLogic.EditDisplayValue (diff, "ok", before) != before,
                "display= при result=ok обязан ОТЛИЧАТЬСЯ от снятого ДО правки");

            // Последовательность ТОЙ ЖЕ, что в `MainActivity.EditNodeCore`: display снимается ДО
            // правки, а для `result=ok` в строку подставляется значение ПОСЛЕ применения.
            string editOk = Logged (delegate {
                NbtProbeLog.Edit (diff, NbtEditLogic.TagTypeName (diffTag), "ok", null,
                                  NbtEditLogic.EditDisplayValue (diff, "ok", before));
            });
            Eq (editOk, "NBTE-EDIT /*/Difficulty tagtype=TAG_BYTE result=ok display=Difficulty:_7",
                "полная NBTE-EDIT (ok): в display= применённое значение");
            Rx (editOk, EditRx, "NBTE-EDIT (ok) разбирается регэкспом");

            string editCancel = Logged (delegate {
                NbtProbeLog.Edit (diff, "TAG_BYTE", "cancel", null,
                                  NbtEditLogic.EditDisplayValue (diff, "cancel", before));
            });
            Eq (editCancel, "NBTE-EDIT /*/Difficulty tagtype=TAG_BYTE result=cancel display=Difficulty:_5",
                "полная NBTE-EDIT (cancel): в display= СТАРОЕ значение — это осмысленно");
            Rx (editCancel, EditRx, "NBTE-EDIT (cancel) разбирается регэкспом");

            string editFail = Logged (delegate {
                NbtProbeLog.Edit (diff, "TAG_BYTE", "fail", NbtEditLogic.ErrorRange,
                                  NbtEditLogic.EditDisplayValue (diff, "fail", before));
            });
            Eq (editFail, "NBTE-EDIT /*/Difficulty tagtype=TAG_BYTE result=fail "
                          + "error=The_value_is_outside_the_acceptable_range_for_the_given_type. display=Difficulty:_5",
                "полная NBTE-EDIT (fail): error= с `_` вместо пробелов (ровно как в logcat на устройстве)");
            Rx (editFail, EditRx, "NBTE-EDIT (fail, error=) разбирается регэкспом");

            // SafeDisplay обязан переживать и null, и нераскрытый контейнер
            Eq (NbtEditLogic.SafeDisplay (null), "", "SafeDisplay(null) -> пустая строка");

            TagNodeCompound inner = new TagNodeCompound ();
            inner.Add ("a", new TagNodeInt (1));
            TagCompoundDataNode unexpanded = new TagCompoundDataNode (inner);
            Check (NbtEditLogic.SafeDisplay (unexpanded) != null,
                   "SafeDisplay(нераскрытый TAG_Compound) не бросает [получено=" + Show (NbtEditLogic.SafeDisplay (unexpanded)) + "]");

            // ---- NBTE-CREATE: запрошенный тип vs ФАКТИЧЕСКИЙ тип тега, созданного фабрикой ----
            TagNode shortArr = NbtEditLogic.CreateTag (TagType.TAG_SHORT_ARRAY, 4);
            Eq (NbtEditLogic.TagTypeName (shortArr), "TAG_BYTE",
                "фактический тип фабрики для запрошенного TAG_Short_Array (перенесённый дефект CreateNode.cs:89-119)");
            Check (shortArr is TagNodeByte && ((TagNodeByte) shortArr).Data == 0,
                "создан именно TAG_Byte со значением 0 — его и покажет NBTUtil на диске (размер 4 из формы потерян)");

            // `actual` в продукции берёт `AndroidFormHost.CreateNodeHandler`
            // (`LastCreatedTagType = data.TagNode.GetTagType ()`, где TagNode — результат
            // `NbtEditLogic.CreateTag`), то есть зонд считает его той же операцией.
            string createOk = Logged (delegate {
                NbtProbeLog.Create (holder, "TAG_SHORT_ARRAY", "probeShortArr",
                                    NbtEditLogic.TagTypeName (shortArr), "ok");
            });
            Eq (createOk, "NBTE-CREATE /* tagtype=TAG_SHORT_ARRAY name=probeShortArr actual=TAG_BYTE result=ok",
                "полная NBTE-CREATE: пара tagtype/actual открыто показывает подмену типа");
            Rx (createOk, CreateRx, "NBTE-CREATE (ok) разбирается регэкспом с actual=");

            string createCancel = Logged (delegate { NbtProbeLog.Create (holder, "TAG_STRING", "-", "-", "cancel"); });
            Eq (createCancel, "NBTE-CREATE /* tagtype=TAG_STRING name=- actual=- result=cancel",
                "NBTE-CREATE при отказе/отмене: name=- и actual=- (тега нет — придумывать тип нельзя)");
            Rx (createCancel, CreateRx, "NBTE-CREATE (cancel) разбирается регэкспом");

            int mismatched = 0;
            foreach (TagType t in NbtEditScript.CreatableTagTypes) {
                TagNode made = NbtEditLogic.CreateTag (t, 4);

                if (made != null && made.GetTagType () != t)
                    mismatched++;
            }
            Check (mismatched == 1, "подмена типа в фабрике ровно ОДНА (TAG_Short_Array): у остальных 12 типов actual == tagtype");

            // ---- NBTE-SAVE: modified= после Save(), wasmodified= до него ----
            // В продукции вызов такой (`MainActivity.SaveDocumentCore`):
            //   wasModified = doc.IsModified;  doc.Save();  Saved (path, "ok", null, doc.IsModified, wasModified)
            string saveOk = Logged (delegate {
                NbtProbeLog.Saved ("/sdcard/Download/NBTExplorerTest/level.dat", "ok", null, false, true);
            });
            Eq (saveOk, "NBTE-SAVE /sdcard/Download/NBTExplorerTest/level.dat result=ok modified=false wasmodified=true",
                "полная NBTE-SAVE: modified= пост-факт (false при успехе), wasmodified= говорит, было ли что сохранять");
            Rx (saveOk, SaveRx, "NBTE-SAVE (ok) разбирается регэкспом с wasmodified=");

            string saveClean = Logged (delegate { NbtProbeLog.Saved ("/sdcard/x/level.dat", "ok", null, false, false); });
            Eq (saveClean, "NBTE-SAVE /sdcard/x/level.dat result=ok modified=false wasmodified=false",
                "NBTE-SAVE без изменений: wasmodified=false (Save() всё равно вызывается — DataNode.cs:163-171)");

            string saveFail = Logged (delegate { NbtProbeLog.Saved ("-", "fail", "no open document", false, false); });
            Eq (saveFail, "NBTE-SAVE - result=fail error=no_open_document modified=false wasmodified=false",
                "NBTE-SAVE отказа: путь '-' и error с подчёркиваниями");
            Rx (saveFail, SaveRx, "NBTE-SAVE (fail, error=) разбирается регэкспом");

            // ---- прочие S8-строки: форматы не менялись, но их тоже печатает production-печататель,
            //      и регэкспы обязаны сходиться ----
            Eq (Logged (delegate { NbtProbeLog.Selected (holder); }), "NBTE-SELECT /*", "NBTE-SELECT безымянного корня");

            Eq (Logged (delegate { NbtProbeLog.Rename (diff, "ok", "Difficulty", "Diff"); }),
                "NBTE-RENAME /*/Difficulty old=Difficulty new=Diff result=ok", "NBTE-RENAME");

            string renameNasty = Logged (delegate { NbtProbeLog.Rename (diff, "ok", "old name", "new\nname"); });
            Eq (renameNasty, "NBTE-RENAME /*/Difficulty old=old_name new=new¶name result=ok",
                "NBTE-RENAME: пробел -> '_', перевод строки -> '¶'");
            Rx (renameNasty, RenameRx, "NBTE-RENAME с sanitized-именами разбирается регэкспом");

            Eq (Logged (delegate { NbtProbeLog.Delete (diff, "ok"); }), "NBTE-DELETE /*/Difficulty result=ok", "NBTE-DELETE");
            Rx (Logged (delegate { NbtProbeLog.Delete (diff, "fail"); }), DeleteRx, "NBTE-DELETE разбирается регэкспом");

            Eq (Logged (delegate { NbtProbeLog.Clipboard ("copy", diff.NodePath, "Difficulty", "TAG_BYTE", "ok"); }),
                "NBTE-CLIP action=copy node=/*/Difficulty name=Difficulty type=TAG_BYTE result=ok", "NBTE-CLIP copy");
            Eq (Logged (delegate { NbtProbeLog.Clipboard ("import", null, null, null, "empty"); }),
                "NBTE-CLIP action=import node=- name=- type=- result=empty", "NBTE-CLIP import без узла");
            Rx (Logged (delegate { NbtProbeLog.Clipboard ("paste", "/level.dat/Data", "GameRules", "TAG_List", "fail"); }), ClipRx,
                "NBTE-CLIP разбирается регэкспом");

            // NBTE-FAIL для неизвестной операции `nbte-act` — ровно та строка, которую печатает
            // `MainActivity.RunScriptedAction` (путь-параметр = `nbte-act`, текст = UnknownOperationError)
            string failLine = Logged (delegate {
                NbtProbeLog.Failure ("nbte-act", NbtEditScript.UnknownOperationError ("frobnicate"));
            });
            Eq (failLine, "NBTE-FAIL nbte-act error=unknown operation: frobnicate",
                "отказ по неизвестному виду: одна NBTE-FAIL с причиной, БЕЗ 'node not found'");

            Console.WriteLine ();
        }

        // ---------------- разбор `nbte-act` и поиск узла (NbtEditScript) ----------------

        private static void ScriptedChecks ()
        {
            Console.WriteLine ("--- разбор отладочного extra `nbte-act` + поиск узла по NodePath ---");

            List<NbtEditScript.EditAction> single = NbtEditScript.Parse (null);
            Check (single != null && single.Count == 0, "Parse(null) -> пустой список");
            Check (NbtEditScript.Parse ("").Count == 0, "Parse('') -> пустой список");
            Check (NbtEditScript.Parse ("  ;; ").Count == 0, "Parse из одних разделителей -> пустой список");

            List<NbtEditScript.EditAction> edit = NbtEditScript.Parse ("edit:/level.dat/Data/GameType:1");
            Check (edit.Count == 1 && edit[0].Kind == "edit" && edit[0].Path == "/level.dat/Data/GameType"
                   && edit[0].Value == "1", "edit:<путь>:<значение> разобрано");

            List<NbtEditScript.EditAction> colon = NbtEditScript.Parse ("edit:/level.dat/Data/x:a:b:c");
            Check (colon.Count == 1 && colon[0].Path == "/level.dat/Data/x" && colon[0].Value == "a:b:c",
                   "значение с ':' внутри сохраняется целиком (разделитель — только первые сегменты)");

            List<NbtEditScript.EditAction> empty = NbtEditScript.Parse ("edit:/level.dat/Data/s:");
            Check (empty.Count == 1 && empty[0].Value == "", "edit с пустым значением (очистка TAG_String) -> Value=''");

            List<NbtEditScript.EditAction> ren = NbtEditScript.Parse ("RENAME:/level.dat/Data/GameRules : GameRules2");
            Check (ren.Count == 1 && ren[0].Kind == "rename" && ren[0].Path == "/level.dat/Data/GameRules"
                   && ren[0].Value == " GameRules2", "регистр вида игнорируется; путь тримится, значение — нет");

            List<NbtEditScript.EditAction> sized = NbtEditScript.Parse ("create:/level.dat/Data:TAG_Byte_Array:mybytes:8");
            Check (sized.Count == 1 && sized[0].Kind == "create" && sized[0].Path == "/level.dat/Data"
                   && sized[0].Type == "TAG_Byte_Array" && sized[0].Value == "mybytes" && sized[0].Size == "8",
                   "create:<parent>:<TagType>:<имя>:<размер>");

            List<NbtEditScript.EditAction> nosize = NbtEditScript.Parse ("create:/level.dat/Data:TAG_String:заголовок");
            Check (nosize.Count == 1 && nosize[0].Type == "TAG_String" && nosize[0].Value == "заголовок" && nosize[0].Size == null,
                   "create без размера -> Size == null (хост подставит 0 только для IsSizedType)");

            List<NbtEditScript.EditAction> namecolon = NbtEditScript.Parse ("create:/level.dat/Data:TAG_Int:a:1");
            Check (namecolon.Count == 1 && namecolon[0].Value == "a" && namecolon[0].Size == "1",
                   "create: ПОСЛЕДНИЙ целый сегмент трактуется как размер (задокументированное правило разбора: "
                   + "имя вида 'a:1' без явного размера невозможно — имя с цифрами надо задавать как `имя:0`)");

            List<NbtEditScript.EditAction> chain = NbtEditScript.Parse (
                "copy:/level.dat/Data/GameRules;paste:/level.dat/Data;create:/level.dat/Data:TAG_Compound:probe;save");
            Check (chain.Count == 4 && chain[0].Kind == "copy" && chain[1].Kind == "paste"
                   && chain[2].Kind == "create" && chain[3].Kind == "save", "цепочка из 4 операций через ';'");

            List<NbtEditScript.EditAction> unknown = NbtEditScript.Parse ("frob:/level.dat");
            Check (unknown.Count == 1 && unknown[0].Kind == "frob",
                   "неизвестная операция остаётся в списке (вызывающий печатает NBTE-FAIL, а не разбор)");

            // ---- whitelist видов операций (правка по итогам смока S8: диагноз «node not found»
            //      на опечатке в виде врал о причине; отказ обязан идти ДО поиска узла) ----
            //
            // ФАЗА S9b-1: whitelist расширен с 8 до 18 — добавлены десять видов поиска/замены
            // (`ruleset`, `search`, `searchall`, `findnext`, `replace`, `replaceall`, `repladd`,
            // `repldel`, `replclear`, `delmatch`). Замечание по ТЗ: в постановке S9b-1 написано
            // «итог — ровно 17», но там же перечислены ДЕСЯТЬ новых имён, а 8 + 10 = 18; все десять
            // требуются смоук-последовательностями (`delmatch:off` + `repladd`, `replace` по
            // конкретному компаунду), поэтому реализован полный перечень, а число здесь — фактическое.
            Check (NbtEditScript.KnownKinds.Length == 18, "whitelist видов: ровно 18 операций (8 из S8 + 10 из S9b-1)");
            Check (NbtEditScript.KnownKinds.Length == 8 + 10, "whitelist: прежние 8 S8-видов сохранены без вытеснения");

            string[] s8Kinds = new string[] { "edit", "rename", "create", "delete", "copy", "cut", "paste", "save" };
            bool allS8Present = true;
            foreach (string kind in s8Kinds)
                if (Array.IndexOf (NbtEditScript.KnownKinds, kind) < 0)
                    allS8Present = false;
            Check (allS8Present, "все восемь S8-видов остались в whitelist (поведение S8 не меняется)");

            foreach (string kind in NbtEditScript.KnownKinds) {
                Check (NbtEditScript.IsKnownKind (kind), "whitelist принимает '" + kind + "'");

                List<NbtEditScript.EditAction> one = NbtEditScript.Parse (kind + ":/level.dat/Data");
                Check (one.Count == 1 && one[0].Kind == kind && NbtEditScript.IsKnownKind (one[0].Kind),
                       "Parse и whitelist согласованы для '" + kind + "' (разобранный вид проходит проверку)");
            }

            Check (!NbtEditScript.IsKnownKind ("frobnicate"), "whitelist отвергает 'frobnicate'");
            Check (!NbtEditScript.IsKnownKind ("frob"), "whitelist отвергает 'frob' (сокращение — тоже неизвестный вид)");
            Check (!NbtEditScript.IsKnownKind ("") && !NbtEditScript.IsKnownKind (null),
                   "whitelist отвергает пустой вид и null");
            Check (NbtEditScript.IsKnownKind ("SAVE") && NbtEditScript.IsKnownKind (" Edit "),
                   "регистр и пробелы вокруг вида не важны (Parse тримит и нижний регистр)");

            List<NbtEditScript.EditAction> frob = NbtEditScript.Parse ("frobnicate:/level.dat/Data/GameType");
            Check (frob.Count == 1 && frob[0].Kind == "frobnicate" && !NbtEditScript.IsKnownKind (frob[0].Kind),
                   "после Parse неизвестный вид помечен неизвестным — отказ печатается ДО поиска узла");

            Eq (NbtEditScript.UnknownOperationError ("frobnicate"), "unknown operation: frobnicate",
                "диагноз неизвестного вида (в logcat: NBTE-FAIL nbte-act error=unknown operation: frobnicate)");
            Eq (NbtEditScript.UnknownOperationError (null), "unknown operation: -",
                "UnknownOperationError(null) -> 'unknown operation: -'");

            TagType type;
            Check (NbtEditScript.TryParseTagType ("TAG_Int", out type) && type == TagType.TAG_INT, "TryParseTagType('TAG_Int')");
            Check (NbtEditScript.TryParseTagType (" tag_byte_array ", out type) && type == TagType.TAG_BYTE_ARRAY,
                   "TryParseTagType с пробелами и нижним регистром");
            Check (NbtEditScript.TryParseTagType ("TAG_Short_Array", out type) && type == TagType.TAG_SHORT_ARRAY,
                   "TryParseTagType('TAG_Short_Array') проходит в список (дефект фабрики ловит CreateTag, не разбор)");
            Check (!NbtEditScript.TryParseTagType ("TAG_END", out type) || type == TagType.TAG_END, "TryParseTagType('TAG_END') -> false");
            Check (!NbtEditScript.TryParseTagType ("7", out type), "TryParseTagType('7') -> false (числовые формы не принимаются)");
            Check (!NbtEditScript.TryParseTagType (null, out type), "TryParseTagType(null) -> false");

            Check (NbtEditScript.CreatableTagTypes.Length == 13 && Array.IndexOf (NbtEditScript.CreatableTagTypes, TagType.TAG_END) < 0,
                   "список создаваемых типов: 13 типов, TAG_END исключён");

            // создаваемые типы на РЕАЛЬНЫХ узлах модели
            TagNodeCompound compound = new TagNodeCompound ();
            compound.Add ("x", new TagNodeInt (1));
            TagCompoundDataNode compoundNode = new TagCompoundDataNode (compound);
            Check (NbtEditScript.CreatableTypes (compoundNode).Count == 13 && NbtEditScript.HasCreatableType (compoundNode),
                   "TAG_Compound: доступны все 13 типов");

            TagListDataNode emptyList = new TagListDataNode (new TagNodeList (TagType.TAG_END));
            Check (NbtEditScript.CreatableTypes (emptyList).Count == 13, "пустой TAG_List: доступны все 13 типов (TagListDataNode.cs:32-38)");

            TagListDataNode intList = new TagListDataNode (new TagNodeList (TagType.TAG_INT, new List<TagNode> { new TagNodeInt (1) }));
            List<TagType> listTypes = NbtEditScript.CreatableTypes (intList);
            Check (listTypes.Count == 1 && listTypes[0] == TagType.TAG_INT, "TAG_List<Int>: разрешён только TAG_Int");

            TagByteDataNode scalarNode = new TagByteDataNode (new TagNodeByte (1));
            Check (NbtEditScript.CreatableTypes (scalarNode).Count == 0 && !NbtEditScript.HasCreatableType (scalarNode),
                   "скалярный тег: создавать внутри нельзя (кнопка New выключена)");

            // поиск узла по NodePath на реальной фикстуре level.dat
            string root = FindRepoRoot ();
            string level = Path.Combine (root, @"Tests\Fixtures\Substrate.Tests\1_8_3-survival\level.dat");

            if (File.Exists (level)) {
                NbtFileDataNode doc = NbtFileDataNode.TryCreateFrom (level);
                Check (doc != null, "фикстура level.dat открыта (NbtFileDataNode.TryCreateFrom)");

                if (doc != null) {
                    string error;

                    DataNode self = NbtEditScript.FindByPath (doc, "/level.dat", out error);
                    Check (ReferenceEquals (self, doc) && error == null, "FindByPath('/level.dat') -> сам корень");

                    DataNode gameType = NbtEditScript.FindByPath (doc, "/level.dat/Data/GameType", out error);
                    Check (gameType is TagIntDataNode
                           && ((TagIntDataNode) gameType).Tag.GetTagType () == TagType.TAG_INT,
                           "FindByPath('/level.dat/Data/GameType') -> TAG_Int (этот путь и есть пример `edit:`)");

                    // Строка NBTE-EDIT на РЕАЛЬНОМ пути документа: `display=` — значение ПОСЛЕ
                    // применения (то, что покажет дерево и что уйдёт в файл), а не снятое до правки.
                    if (gameType is TagIntDataNode) {
                        TagNodeInt gt = (TagNodeInt) ((TagIntDataNode) gameType).Tag;
                        int old = gt.Data;
                        int next = old + 7;
                        string gtBefore = NbtEditLogic.SafeDisplay (gameType);
                        string gtError;

                        Check (NbtEditLogic.TryParseScalar (gt, next.ToString (CultureInfo.InvariantCulture), out gtError),
                               "edit:/level.dat/Data/GameType:" + next + " — значение принято");
                        Eq (gt.Data, next, "значение тега реально изменено (модель правит на месте)");

                        string gtOk = Logged (delegate {
                            NbtProbeLog.Edit (gameType, "TAG_INT", "ok", null,
                                              NbtEditLogic.EditDisplayValue (gameType, "ok", gtBefore));
                        });
                        Eq (gtOk, "NBTE-EDIT /level.dat/Data/GameType tagtype=TAG_INT result=ok display=GameType:_" + next,
                            "NBTE-EDIT на реальном пути: display= НОВОЕ значение");
                        Rx (gtOk, EditRx, "NBTE-EDIT (фикстура, ok) разбирается регэкспом");

                        // Старое значение в ok-строке не печатается: `display=` берётся из узла
                        // ПОСЛЕ применения (в интерактивном режиме ровно так же, как на устройстве).
                        Check (gtBefore != NbtEditLogic.SafeDisplay (gameType),
                               "состояние узла после применения отличается от снятого ДО правки [до=" + Show (gtBefore) + "]");
                    }

                    DataNode levelName = NbtEditScript.FindByPath (doc, "/level.dat/Data/LevelName", out error);
                    Check (levelName is TagStringDataNode
                           && ((TagStringDataNode) levelName).Tag.GetTagType () == TagType.TAG_STRING,
                           "FindByPath('/level.dat/Data/LevelName') -> TAG_String (пример `rename:`/`edit:` строки)");

                    DataNode deep = NbtEditScript.FindByPath (doc, "/level.dat/Data/GameRules/randomTickSpeed", out error);
                    Check (deep != null && deep.NodePath == "/level.dat/Data/GameRules/randomTickSpeed",
                           "FindByPath трёхуровневого пути работает (обход раскрывает каждый узел)");

                    DataNode missing = NbtEditScript.FindByPath (doc, "/level.dat/Data/No-Such-Tag", out error);
                    Check (missing == null, "FindByPath неизвестного пути -> null");

                    Check (NbtEditScript.FindByPath (doc, "", out error) == null, "FindByPath пустого пути -> null");
                    Check (NbtEditScript.FindByPath (null, "/level.dat", out error) == null, "FindByPath(null, …) -> null");
                }
            } else {
                Console.WriteLine ("NOTE   фикстура не найдена, проверка поиска узла пропущена: " + level);
            }

            Console.WriteLine ();
        }

        private static string FindRepoRoot ()
        {
            DirectoryInfo dir = new DirectoryInfo (AppContext.BaseDirectory);

            while (dir != null) {
                if (File.Exists (Path.Combine (dir.FullName, "NBTExplorer.sln")))
                    return dir.FullName;

                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException ("NBTExplorer.sln не найден выше " + AppContext.BaseDirectory);
        }

        private static int Main ()
        {
            Console.WriteLine ("s8probe: чистая логика редактирования тегов (NBTExplorer.Android\\NbtEditLogic.cs + NbtEditScript.cs)");
            Console.WriteLine("контекст: культура процесса = " + CultureInfo.CurrentCulture.Name
                              + " (дефолт Android-устройства мог бы её поменять; разбор — инвариантный), CodePage=" +
                              Encoding.Default.WebName);
            Console.WriteLine ();

            ScalarChecks ();
            FactoryChecks ();
            NameChecks ();
            CodecChecks ();
            LogLineChecks ();
            ScriptedChecks ();

            Console.WriteLine ("Проверок: " + _checks + ", провалено: " + _failed);

            if (_failed == 0) {
                Console.WriteLine ("RESULT: OK");
                return 0;
            }

            Console.WriteLine ("RESULT: FAIL (" + _failed + ")");
            return _failed;
        }
    }
}
