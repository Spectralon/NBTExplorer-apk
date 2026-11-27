using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;

// Мост к легаси-бинарю Substrate (net2.0, References\Substrate.dll) — эталону ИСПОЛНЕНИЯ
// wire-формата. Бинарь нетекстовый, net2.0 и НЕ МОЖЕТ быть ссылкой net8.0-проекта, поэтому он
// грузится в отдельный AssemblyLoadContext и используется только через рефлексию
// (ловушки:AssemblyLoadContext(name, collectible) — только позиционно; value-свойства тегов
// называются Data; индексаторы Item[string]/Item[int]; тип тега — метод GetTagType()).
// Порт (vendored Substrate net8.0) живёт в AssemblyLoadContext.Default — два ALC обязательны,
// иначе второй LoadFromAssemblyPath той же сборки вернул бы уже загруженную.

namespace NBTExplorer.Tests
{
    public class LegacyLoadException : Exception
    {
        public LegacyLoadException (string message) : base(message) { }
        public LegacyLoadException (string message, Exception inner) : base(message, inner) { }
    }

    public sealed class LegacySubstrate : IDisposable
    {
        private readonly AssemblyLoadContext _alc;
        private readonly Assembly _asm;
        private readonly Type _nbtFile;
        private readonly Type _nbtTree;
        private readonly Type _compressionType;
        private readonly Type _listType;
        private readonly Type _compoundType;

        private LegacySubstrate (AssemblyLoadContext alc, Assembly asm)
        {
            _alc = alc;
            _asm = asm;
            _nbtFile = RequireType("Substrate.Core.NBTFile");
            _nbtTree = RequireType("Substrate.Nbt.NbtTree");
            _compressionType = RequireType("Substrate.Core.CompressionType");
            _listType = RequireType("Substrate.Nbt.TagNodeList");
            _compoundType = RequireType("Substrate.Nbt.TagNodeCompound");
        }

        public Assembly Assembly { get { return _asm; } }

        public static LegacySubstrate Load ()
        {
            string path = TestEnv.LegacyDll;
            if (!File.Exists(path))
                throw new LegacyLoadException("легаси-бинарь не найден: " + path);

            AssemblyLoadContext alc = new AssemblyLoadContext("substrate-legacy", true);
            try {
                Assembly asm = alc.LoadFromAssemblyPath(path);
                if (asm == null)
                    throw new LegacyLoadException("LoadFromAssemblyPath вернул null для " + path);
                return new LegacySubstrate(alc, asm);
            } catch (LegacyLoadException) {
                throw;
            } catch (Exception ex) {
                throw new LegacyLoadException("не удалось загрузить легаси-бинарь " + path + " в ALC 'substrate-legacy': " + ex.Message, ex);
            }
        }

        private Type RequireType (string fullName)
        {
            Type t = _asm.GetType(fullName, false);
            if (t == null)
                throw new LegacyLoadException("в легаси-бинаре нет типа " + fullName + " (" + _asm.FullName + ")");
            return t;
        }

        /// <summary>Чтение дерева легаси-реализацией. Возвращает false, если файл не парсится
        /// выбранным способом сжатия (в этом случае NbtTree.Root остаётся null).</summary>
        public bool TryReadTree (string path, string compression, out object tree, out string rootName)
        {
            tree = null;
            rootName = null;
            try {
                object file = Activator.CreateInstance(_nbtFile, path);
                object mode = Enum.Parse(_compressionType, compression);
                Stream stream = (Stream)_nbtFile.GetMethod("GetDataInputStream", new[] { _compressionType }).Invoke(file, new[] { mode });
                object t = Activator.CreateInstance(_nbtTree);
                _nbtTree.GetMethod("ReadFrom", new[] { typeof(Stream) }).Invoke(t, new object[] { stream });
                object root = _nbtTree.GetProperty("Root").GetValue(t, null);
                if (root == null)
                    return false;
                tree = t;
                rootName = (string)_nbtTree.GetProperty("Name").GetValue(t, null);
                return true;
            } catch (TargetInvocationException) {
                // разбор чужого/битого потока — штатный путь TryCreateFrom у модели; не загрузочная ошибка
                return false;
            } catch (Exception ex) {
                throw new LegacyLoadException("легаси не смог прочитать " + path + ": " + ex.Message, ex);
            }
        }

        public byte[] WriteTree (object tree)
        {
            using (MemoryStream ms = new MemoryStream()) {
                _nbtTree.GetMethod("WriteTo", new[] { typeof(Stream) }).Invoke(tree, new object[] { ms });
                return ms.ToArray();
            }
        }

        public int TagTypeOf (object tag)
        {
            return (int)tag.GetType().GetMethod("GetTagType").Invoke(tag, null);
        }

        public object RootOf (object tree)
        {
            return _nbtTree.GetProperty("Root").GetValue(tree, null);
        }

        private object DataOf (object tag, string typeName)
        {
            Type t = _asm.GetType(typeName, false);
            if (t == null)
                throw new LegacyLoadException("в легаси-бинаре нет типа " + typeName);
            PropertyInfo p = t.GetProperty("Data");
            if (p == null)
                throw new LegacyLoadException("у " + typeName + " нет свойства Data (ожидалось имя value-свойства легаси)");
            return p.GetValue(tag, null);
        }

        /// <summary>Канонический дамп легаси-дерева — тот же формат, что Canon.Dump у порта.</summary>
        public string Dump (object tag)
        {
            StringBuilder sb = new StringBuilder();
            DumpInto(tag, sb);
            return sb.ToString();
        }

        private void DumpInto (object tag, StringBuilder sb)
        {
            switch (TagTypeOf(tag)) {
                case Canon.TByte: Canon.Scalar(sb, Canon.KByte, Convert.ToString((byte)DataOf(tag, "Substrate.Nbt.TagNodeByte"), System.Globalization.CultureInfo.InvariantCulture)); break;
                case Canon.TShort: Canon.Scalar(sb, Canon.KShort, Convert.ToString((short)DataOf(tag, "Substrate.Nbt.TagNodeShort"), System.Globalization.CultureInfo.InvariantCulture)); break;
                case Canon.TInt: Canon.Scalar(sb, Canon.KInt, Convert.ToString((int)DataOf(tag, "Substrate.Nbt.TagNodeInt"), System.Globalization.CultureInfo.InvariantCulture)); break;
                case Canon.TLong: Canon.Scalar(sb, Canon.KLong, Convert.ToString((long)DataOf(tag, "Substrate.Nbt.TagNodeLong"), System.Globalization.CultureInfo.InvariantCulture)); break;
                case Canon.TFloat: Canon.Scalar(sb, Canon.KFloat, Canon.FloatBits((float)DataOf(tag, "Substrate.Nbt.TagNodeFloat"))); break;
                case Canon.TDouble: Canon.Scalar(sb, Canon.KDouble, Canon.DoubleBits((double)DataOf(tag, "Substrate.Nbt.TagNodeDouble"))); break;
                case Canon.TString: Canon.Scalar(sb, Canon.KString, Canon.Esc((string)DataOf(tag, "Substrate.Nbt.TagNodeString"))); break;
                case Canon.TByteArray: {
                    byte[] d = (byte[])DataOf(tag, "Substrate.Nbt.TagNodeByteArray");
                    Canon.Array(sb, Canon.KByteArray, d.Length, Canon.Hex(d));
                    break;
                }
                case Canon.TIntArray: {
                    int[] d = (int[])DataOf(tag, "Substrate.Nbt.TagNodeIntArray");
                    Canon.Array(sb, Canon.KIntArray, d.Length, Canon.Join(d));
                    break;
                }
                case Canon.TShortArray: {
                    short[] d = (short[])DataOf(tag, "Substrate.Nbt.TagNodeShortArray");
                    Canon.Array(sb, Canon.KShortArray, d.Length, Canon.Join(d));
                    break;
                }
                case Canon.TLongArray: {
                    long[] d = (long[])DataOf(tag, "Substrate.Nbt.TagNodeLongArray");
                    Canon.Array(sb, Canon.KLongArray, d.Length, Canon.Join(d));
                    break;
                }
                case Canon.TList: {
                    int count = (int)_listType.GetProperty("Count").GetValue(tag, null);
                    int valueType = (int)_listType.GetProperty("ValueType").GetValue(tag, null);
                    PropertyInfo indexer = _listType.GetProperty("Item");
                    sb.Append(Canon.KList).Append(':').Append(valueType).Append(':').Append(count).Append(':');
                    for (int i = 0; i < count; i++) {
                        DumpInto(indexer.GetValue(tag, new object[] { i }), sb);
                        sb.Append('|');
                    }
                    break;
                }
                case Canon.TCompound: {
                    int count = (int)_compoundType.GetProperty("Count").GetValue(tag, null);
                    System.Collections.Generic.IEnumerable<string> keys =
                        (System.Collections.Generic.IEnumerable<string>)_compoundType.GetProperty("Keys").GetValue(tag, null);
                    PropertyInfo indexer = _compoundType.GetProperty("Item");
                    sb.Append(Canon.KCompound).Append(':').Append(count).Append(':');
                    foreach (string key in keys.OrderBy(x => x, StringComparer.Ordinal)) {
                        sb.Append(Canon.Esc(key)).Append('=').Append('|');
                        DumpInto(indexer.GetValue(tag, new object[] { key }), sb);
                        sb.Append('|');
                    }
                    break;
                }
                default: sb.Append('?'); break;
            }
        }

        public void Dispose ()
        {
            _alc.Unload();
        }
    }
}
