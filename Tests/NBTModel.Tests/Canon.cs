using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Substrate.Nbt;

// Канонический дамп дерева тегов: единый текстовый формат для порта (Substrate net8.0) и для
// легаси-бинаря (References\Substrate.dll, рефлексия). Формат не зависит от культуры и от
// ToString() float/double (net2.0 и net8.0 форматируют их по-разному) — вещественные значения
// выводятся побитово. Ключи compound сортируются ordinal, поэтому дамп не зависит от порядка
// вставки в словарь.

namespace NBTExplorer.Tests
{
    public static class Canon
    {
        public const char KByte = 'b';
        public const char KShort = 's';
        public const char KInt = 'i';
        public const char KLong = 'l';
        public const char KFloat = 'f';
        public const char KDouble = 'd';
        public const char KString = 'T';
        public const char KByteArray = 'B';
        public const char KIntArray = 'I';
        public const char KShortArray = 'H';
        public const char KLongArray = 'Q';
        public const char KList = 'L';
        public const char KCompound = 'C';

        // Числовые коды TagType у Substrate (= стандарт NBT + нестандартные расширения):
        // 0 END, 1 BYTE, 2 SHORT, 3 INT, 4 LONG, 5 FLOAT, 6 DOUBLE, 7 BYTE_ARRAY,
        // 8 STRING, 9 LIST, 10 COMPOUND, 11 INT_ARRAY, 12 LONG_ARRAY, 13 SHORT_ARRAY.
        public const int TByte = 1;
        public const int TShort = 2;
        public const int TInt = 3;
        public const int TLong = 4;
        public const int TFloat = 5;
        public const int TDouble = 6;
        public const int TByteArray = 7;
        public const int TString = 8;
        public const int TList = 9;
        public const int TCompound = 10;
        public const int TIntArray = 11;
        public const int TLongArray = 12;
        public const int TShortArray = 13;

        public static void Scalar (StringBuilder sb, char kind, string value)
        {
            sb.Append(kind).Append(':').Append(value);
        }

        public static void Array (StringBuilder sb, char kind, int length, string values)
        {
            sb.Append(kind).Append(':').Append(length).Append(':').Append(values);
        }

        public static string FloatBits (float v)
        {
            return BitConverter.SingleToInt32Bits(v).ToString(CultureInfo.InvariantCulture);
        }

        public static string DoubleBits (double v)
        {
            return BitConverter.DoubleToInt64Bits(v).ToString(CultureInfo.InvariantCulture);
        }

        public static string Hex (byte[] data)
        {
            StringBuilder sb = new StringBuilder(data.Length * 3);
            foreach (byte b in data)
                sb.Append(b.ToString("x2")).Append(',');
            return sb.ToString();
        }

        public static string Join<T> (T[] values)
        {
            return string.Join(",", values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)));
        }

        public static string Esc (string s)
        {
            StringBuilder sb = new StringBuilder(s.Length + 8);
            foreach (char c in s) {
                if (c == '\\' || c == '|' || c == '=' || c == ':') {
                    sb.Append('\\').Append(c);
                } else if (c < 32 || c > 126) {
                    sb.Append('\\').Append((int)c).Append(';');
                } else {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        public static string Dump (TagNode tag)
        {
            StringBuilder sb = new StringBuilder();
            DumpInto(tag, sb);
            return sb.ToString();
        }

        private static void DumpInto (TagNode tag, StringBuilder sb)
        {
            switch (tag.GetTagType()) {
                case TagType.TAG_BYTE: Scalar(sb, KByte, Convert.ToString(tag.ToTagByte().Data, CultureInfo.InvariantCulture)); break;
                case TagType.TAG_SHORT: Scalar(sb, KShort, Convert.ToString(tag.ToTagShort().Data, CultureInfo.InvariantCulture)); break;
                case TagType.TAG_INT: Scalar(sb, KInt, Convert.ToString(tag.ToTagInt().Data, CultureInfo.InvariantCulture)); break;
                case TagType.TAG_LONG: Scalar(sb, KLong, Convert.ToString(tag.ToTagLong().Data, CultureInfo.InvariantCulture)); break;
                case TagType.TAG_FLOAT: Scalar(sb, KFloat, FloatBits(tag.ToTagFloat().Data)); break;
                case TagType.TAG_DOUBLE: Scalar(sb, KDouble, DoubleBits(tag.ToTagDouble().Data)); break;
                case TagType.TAG_STRING: Scalar(sb, KString, Esc(tag.ToTagString().Data)); break;
                case TagType.TAG_BYTE_ARRAY: {
                    byte[] d = tag.ToTagByteArray().Data;
                    Array(sb, KByteArray, d.Length, Hex(d));
                    break;
                }
                case TagType.TAG_INT_ARRAY: {
                    int[] d = tag.ToTagIntArray().Data;
                    Array(sb, KIntArray, d.Length, Join(d));
                    break;
                }
                case TagType.TAG_SHORT_ARRAY: {
                    // TagNode не имеет ToTagShortArray()/ToTagLongArray() — только прямой каст.
                    short[] d = ((TagNodeShortArray)tag).Data;
                    Array(sb, KShortArray, d.Length, Join(d));
                    break;
                }
                case TagType.TAG_LONG_ARRAY: {
                    long[] d = ((TagNodeLongArray)tag).Data;
                    Array(sb, KLongArray, d.Length, Join(d));
                    break;
                }
                case TagType.TAG_LIST: {
                    TagNodeList l = tag.ToTagList();
                    sb.Append(KList).Append(':').Append((int)l.ValueType).Append(':').Append(l.Count).Append(':');
                    foreach (TagNode item in l) {
                        DumpInto(item, sb);
                        sb.Append('|');
                    }
                    break;
                }
                case TagType.TAG_COMPOUND: {
                    TagNodeCompound c = tag.ToTagCompound();
                    sb.Append(KCompound).Append(':').Append(c.Count).Append(':');
                    foreach (string key in c.Keys.OrderBy(x => x, StringComparer.Ordinal)) {
                        sb.Append(Esc(key)).Append('=').Append('|');
                        DumpInto(c[key], sb);
                        sb.Append('|');
                    }
                    break;
                }
                default: sb.Append('?'); break;
            }
        }
    }
}
