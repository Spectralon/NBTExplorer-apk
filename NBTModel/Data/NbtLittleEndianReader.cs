using System;
using System.IO;
using System.Text;
using Substrate.Nbt;

namespace NBTExplorer.Model
{
    // ============================================================
    //  S21: reader little-endian NBT — MC PE нового поколения
    //  (пример: `examples/level.dat`, 3037 B)
    // ============================================================
    //
    //  КАНОН ФОРМАТА (ИЗМЕРЕН полным LE-разбором до EOF — прототип фазы S21;
    //  журнал `.tmp\s12b-status.txt`, блок S21 шаг 1):
    //
    //  • файл = 8-байтный заголовок + payload без сжатия:
    //      offset 0..3 — u32 LE, ИЗМЕРЕНО 10 (совпадает с TAG_COMPOUND = 10;
    //                     гейт детекта его НЕ проверяет — зафиксировано как факт);
    //      offset 4..7 — u32 LE, размер payload (в примере 3029);
    //      размер + 8 == длина файла (3029 + 8 = 3037) — условие гейта детекта;
    //  • payload (offset 8) разбирается как NBT с LITTLE-ENDIAN длинами и значениями:
    //      root — TAG_Compound (0x0A), имя — u16 LE (в примере 0 → пустое);
    //      дети — байт типа, имя — u16 LE + UTF-8 байты, значение — LE;
    //      конец root-компаунда — байт 0x00 (TAG_END);
    //      после TAG_END позиция обязана быть ТОЧНО равна концу payload (без хвоста) —
    //      иначе файл отклоняется (детект недвусмыслен: LE-путь срабатывает только при
    //      ПОЛНОМ успехе разбора);
    //  • scalars: TAG_Byte — 1 байт; TAG_Short/Int/Float — 2/4/4 байта LE; TAG_Long/
    //    Double — 8 байт LE; TAG_String — u16 LE длина + UTF-8; TAG_ByteArray —
    //    i32 LE длина + байты; TAG_IntArray/LongArray/ShortArray — i32 LE длина +
    //    элементы LE (4/8/2 байта); TAG_List — байт типа элементов + i32 LE число
    //    элементов + элементы (тип элементов 0 → пустой список TAG_Byte — особый
    //    случай Substrate NbtTree.ReadList);
    //  • отрицательные длины и выход за границы payload — отказ (NBTException);
    //  • в примере: 116 top-level ключей (BYTE 65, INT 33, LONG 5, FLOAT 2, STRING 6,
    //    LIST 2, COMPOUND 3), всего тегов с вложенными = 145; Difficulty = TAG_Int 2;
    //    DataVersion ОТСУТСТВУЕТ (PE-аналог — lastOpenedWithVersion TAG_List[5] INT);
    //    LevelName = «Мой мир» (UTF-8, 13 байт).
    //
    //  МЕСТО РЕАЛИЗАЦИИ (решение спеки S21, часть A п.2): НОВЫЙ файл в NBTModel —
    //  vendored-ядро Substrate (`NbtTree.cs` BE-ридер) НЕ тронуто. Детект формата
    //  («BE невалиден → попытка LE») живёт в `NbtFileDataNode.ReadDocumentTree`
    //  (NBTModel\Data\Nodes\NbtFileDataNode.cs) — единая точка для `TryCreateFrom`
    //  и `ExpandCore`. LE-дерево оборачивается в публичный `NbtTree(TagNodeCompound,
    //  string)`, поэтому весь downstream (ExpandCore/NodeDisplay/поиск/JSON) работает
    //  без изменений. SAVE остаётся standard BE NBT (`NbtTree.WriteTo` — только BE;
    //  девиация зафиксирована в `NbtFileDataNode.SaveCore`).
    //
    //  Класс — БЕЗ Android-зависимостей (только BCL + Substrate.Nbt): собирается в
    //  обоих TFM модели (net8.0 и net8.0-android).
    public static class NbtLittleEndianReader
    {
        // Размер заголовка LE-файла: u32 LE маркер (offset 0) + u32 LE размер payload (offset 4).
        public const int HeaderSize = 8;

        /// <summary>
        /// Пытается прочитать LE-файл (MC PE нового поколения): заголовок 8 байт,
        /// u32 LE размер payload по offset 4, payload LE-разбором до EOF.
        /// Возвращает дерево (<see cref="NbtTree"/> с root-компаундом и именем root)
        /// или <c>null</c> при ЛЮБОМ несоответствии (гейт заголовка, невалидный тип,
        /// отрицательная длина, выход за границы, хвост после root) — недвусмысленный
        /// детект: успех только при ПОЛНОМ разборе.
        /// </summary>
        public static NbtTree TryReadFile (string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;

            byte[] file;
            try {
                file = File.ReadAllBytes(path);
            }
            catch {
                return null;
            }

            // Гейт заголовка: размер payload (u32 LE по offset 4) + 8 == длина файла.
            // Арифметика — long: u32 max + 8 не помещается в int.
            if (file.Length < HeaderSize)
                return null;

            long size = (long)(file[4]
                | (file[5] << 8)
                | (file[6] << 16)
                | (file[7] << 24));

            if (size + HeaderSize != file.Length)
                return null;

            try {
                LePayloadParser parser = new LePayloadParser(file, HeaderSize, (int)size);
                TagNodeCompound root = parser.ReadRoot();

                // Полный разбор до EOF: хвост после root-компаунда — отклонение.
                if (parser.Position != parser.End)
                    return null;

                return new NbtTree(root, parser.RootName);
            }
            catch {
                return null;
            }
        }

        // LE-парсер payload: строгие границы, little-endian длины и значения.
        // Зеркалит грамматику Substrate NbtTree.ReadRoot/ReadTag/ReadValue (BE-вариант)
        // с LE-порядком байт; любое переполнение/отрицательная длина/хвост — исключение.
        private sealed class LePayloadParser
        {
            private readonly byte[] _data;   // payload-срез исходного файла (копия)
            private int _pos;

            public LePayloadParser (byte[] data, int offset, int length)
            {
                _data = new byte[length];
                Array.Copy(data, offset, _data, 0, length);
                _pos = 0;
            }

            public int Position { get { return _pos; } }
            public int End { get { return _data.Length; } }
            public string RootName { get; private set; }

            // root: байт типа (обязан быть TAG_COMPOUND), имя (u16 LE), тело компаунда.
            public TagNodeCompound ReadRoot ()
            {
                int type = ReadByte();
                if (type != (int)TagType.TAG_COMPOUND)
                    throw new NBTException(NBTException.MSG_READ_TYPE);

                RootName = ReadString();
                return ReadCompound();
            }

            // тело компаунда: дети до TAG_END (зеркало NbtTree.ReadCompound/ReadTag).
            private TagNodeCompound ReadCompound ()
            {
                TagNodeCompound val = new TagNodeCompound();

                while (true) {
                    int type = ReadByte();
                    if (type == (int)TagType.TAG_END)
                        return val;

                    string name = ReadString();
                    val[name] = ReadValue(type);
                }
            }

            private TagNode ReadValue (int type)
            {
                switch (type) {
                    case (int)TagType.TAG_BYTE:
                        return new TagNodeByte(ReadByte());

                    case (int)TagType.TAG_SHORT:
                        return new TagNodeShort(ReadShort());

                    case (int)TagType.TAG_INT:
                        return new TagNodeInt(ReadInt());

                    case (int)TagType.TAG_LONG:
                        return new TagNodeLong(ReadLong());

                    case (int)TagType.TAG_FLOAT:
                        return new TagNodeFloat(ReadFloat());

                    case (int)TagType.TAG_DOUBLE:
                        return new TagNodeDouble(ReadDouble());

                    case (int)TagType.TAG_BYTE_ARRAY:
                        return ReadByteArray();

                    case (int)TagType.TAG_STRING:
                        return new TagNodeString(ReadString());

                    case (int)TagType.TAG_LIST:
                        return ReadList();

                    case (int)TagType.TAG_COMPOUND:
                        return ReadCompound();

                    case (int)TagType.TAG_INT_ARRAY:
                        return ReadIntArray();

                    case (int)TagType.TAG_LONG_ARRAY:
                        return ReadLongArray();

                    case (int)TagType.TAG_SHORT_ARRAY:
                        return ReadShortArray();
                }

                throw new NBTException(NBTException.MSG_READ_TYPE);
            }

            private TagNodeByteArray ReadByteArray ()
            {
                int length = ReadInt();
                if (length < 0)
                    throw new NBTException(NBTException.MSG_READ_NEG);

                Ensure(length);
                byte[] data = new byte[length];
                Array.Copy(_data, _pos, data, 0, length);
                _pos += length;

                return new TagNodeByteArray(data);
            }

            // TAG_List: байт типа элементов + i32 LE число; тип элементов 0 → пустой
            // список TAG_Byte (особый случай — зеркало NbtTree.ReadList).
            private TagNode ReadList ()
            {
                int valueType = ReadByte();
                if (valueType < 0 || valueType > (int)TagType.TAG_SHORT_ARRAY)
                    throw new NBTException(NBTException.MSG_READ_TYPE);

                int length = ReadInt();
                if (length < 0)
                    throw new NBTException(NBTException.MSG_READ_NEG);

                if (valueType == (int)TagType.TAG_END)
                    return new TagNodeList(TagType.TAG_BYTE);

                TagNodeList val = new TagNodeList((TagType)valueType);
                for (int i = 0; i < length; i++)
                    val.Add(ReadValue(valueType));

                return val;
            }

            private TagNodeIntArray ReadIntArray ()
            {
                int length = ReadArrayLength(4);
                int[] data = new int[length];
                for (int i = 0; i < length; i++)
                    data[i] = ReadInt();

                return new TagNodeIntArray(data);
            }

            private TagNodeLongArray ReadLongArray ()
            {
                int length = ReadArrayLength(8);
                long[] data = new long[length];
                for (int i = 0; i < length; i++)
                    data[i] = ReadLong();

                return new TagNodeLongArray(data);
            }

            private TagNodeShortArray ReadShortArray ()
            {
                int length = ReadArrayLength(2);
                short[] data = new short[length];
                for (int i = 0; i < length; i++)
                    data[i] = ReadShort();

                return new TagNodeShortArray(data);
            }

            // длина массива: i32 LE, >= 0, и длина*размерЭлемента не выходит за payload
            // (умножение — в long: переполнение int исключено).
            private int ReadArrayLength (int elementSize)
            {
                int length = ReadInt();
                if (length < 0)
                    throw new NBTException(NBTException.MSG_READ_NEG);

                if ((long)length * elementSize > End - _pos)
                    throw new NBTException(NBTException.MSG_READ_NEG);

                return length;
            }

            // ---------- примитивы LE со строгими границами ----------

            private byte ReadByte ()
            {
                Ensure(1);
                return _data[_pos++];
            }

            private short ReadShort ()
            {
                Ensure(2);
                short val = ReadLeInt16(_pos);
                _pos += 2;
                return val;
            }

            private int ReadInt ()
            {
                Ensure(4);
                int val = ReadLeInt32(_pos);
                _pos += 4;
                return val;
            }

            private long ReadLong ()
            {
                Ensure(8);
                long val = ReadLeInt64(_pos);
                _pos += 8;
                return val;
            }

            private float ReadFloat ()
            {
                Ensure(4);
                float val = ReadLeSingle(_pos);
                _pos += 4;
                return val;
            }

            private double ReadDouble ()
            {
                Ensure(8);
                double val = ReadLeDouble(_pos);
                _pos += 8;
                return val;
            }

            // u16 LE длина + UTF-8 байты (зеркало NbtTree.ReadString; UTF-8 — канон модели).
            private string ReadString ()
            {
                int length = ReadUShort();
                Ensure(length);
                string val = Encoding.UTF8.GetString(_data, _pos, length);
                _pos += length;
                return val;
            }

            private int ReadUShort ()
            {
                Ensure(2);
                int val = _data[_pos] | (_data[_pos + 1] << 8);
                _pos += 2;
                return val;
            }

            // явный LE-порядок байт (независим от машинной endianness): на BE-машине —
            // зеркальный разворот перед конвертацией. Целевые платформы (x64/ARM LE) —
            // прямая ветка; ветка BE — для полноты детерминизма.
            private short ReadLeInt16 (int pos)
            {
                if (BitConverter.IsLittleEndian)
                    return BitConverter.ToInt16(BufferAt(pos, 2), 0);
                return BitConverter.ToInt16(ReversedBuffer(pos, 2), 0);
            }

            private int ReadLeInt32 (int pos)
            {
                if (BitConverter.IsLittleEndian)
                    return BitConverter.ToInt32(BufferAt(pos, 4), 0);
                return BitConverter.ToInt32(ReversedBuffer(pos, 4), 0);
            }

            private long ReadLeInt64 (int pos)
            {
                if (BitConverter.IsLittleEndian)
                    return BitConverter.ToInt64(BufferAt(pos, 8), 0);
                return BitConverter.ToInt64(ReversedBuffer(pos, 8), 0);
            }

            private float ReadLeSingle (int pos)
            {
                if (BitConverter.IsLittleEndian)
                    return BitConverter.ToSingle(BufferAt(pos, 4), 0);
                return BitConverter.ToSingle(ReversedBuffer(pos, 4), 0);
            }

            private double ReadLeDouble (int pos)
            {
                if (BitConverter.IsLittleEndian)
                    return BitConverter.ToDouble(BufferAt(pos, 8), 0);
                return BitConverter.ToDouble(ReversedBuffer(pos, 8), 0);
            }

            private byte[] BufferAt (int pos, int count)
            {
                byte[] buf = new byte[count];
                Array.Copy(_data, pos, buf, 0, count);
                return buf;
            }

            private byte[] ReversedBuffer (int pos, int count)
            {
                byte[] buf = BufferAt(pos, count);
                Array.Reverse(buf);
                return buf;
            }

            private void Ensure (int count)
            {
                // count < 0 — отказ; переполнение int в _pos + count — отказ.
                if (count < 0 || _pos + count < _pos || _pos + count > _data.Length)
                    throw new NBTException(NBTException.MSG_READ_NEG);
            }
        }
    }
}