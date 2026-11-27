using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NBTExplorer.Model;
using NBTModel.Interop;
using Substrate.Nbt;

// Хелперы доступа к модели: поиск узла по пути, in-memory реализации делегатов
// NBTModel.Interop.FormRegistry (они обязательны для путей edit/create/rename — модель не знает
// про UI, а без делегатов EditNode/CreateNode/RenameNode просто возвращают false), и проверка
// gzip-обёртки файла.

namespace NBTExplorer.Tests
{
    public static class ModelApi
    {
        /// <summary>Имя последнего сегмента пути тега → ожидаемый тип узла (для диагностических сообщений).</summary>
        public static DataNode Find (DataNode root, params string[] path)
        {
            DataNode cur = root;
            foreach (string name in path) {
                if (!cur.IsExpanded)
                    cur.Expand();
                DataNode next = null;
                foreach (DataNode child in cur.Nodes) {
                    if (string.Equals(child.NodePathName, name, StringComparison.Ordinal)) {
                        next = child;
                        break;
                    }
                }
                if (next == null)
                    throw new TestFailureException("узел не найден: " + PathOf(root, path, name) + " (среди " + cur.Nodes.Count + " детей " +
                        string.Join(",", cur.Nodes.Select(c => c.NodePathName)) + ")");
                cur = next;
            }
            return cur;
        }

        private static string PathOf (DataNode root, string[] path, string upto)
        {
            List<string> parts = new List<string>();
            for (int i = 0; i < path.Length; i++) {
                parts.Add(path[i]);
                if (path[i] == upto)
                    break;
            }
            return root.NodeName + "/" + string.Join("/", parts);
        }

        public static string Display (DataNode root, params string[] path)
        {
            DataNode node = Find(root, path);
            node.Expand();
            return node.NodeDisplay;
        }

        /// <summary>Канонический дамп корневого compound файла (узлы модели + их теги),
        /// совместимый по формату с Canon.Dump(TagNodeCompound).</summary>
        public static string RootDump (DataNode fileNode)
        {
            if (!fileNode.IsExpanded)
                fileNode.Expand();
            List<KeyValuePair<string, string>> parts = new List<KeyValuePair<string, string>>();
            foreach (DataNode child in fileNode.Nodes) {
                TagDataNode t = child as TagDataNode;
                if (t == null)
                    throw new TestFailureException("корневой ребёнок " + child.NodeName + " — не тег");
                parts.Add(new KeyValuePair<string, string>(child.NodeName, Canon.Dump(t.Tag)));
            }
            parts.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));

            StringBuilder sb = new StringBuilder();
            sb.Append(Canon.KCompound).Append(':').Append(parts.Count).Append(':');
            foreach (KeyValuePair<string, string> p in parts)
                sb.Append(Canon.Esc(p.Key)).Append('=').Append('|').Append(p.Value).Append('|');
            return sb.ToString();
        }

        public static bool HasChild (DataNode root, params string[] path)
        {
            DataNode cur = root;
            for (int i = 0; i < path.Length - 1; i++) {
                if (!cur.IsExpanded)
                    cur.Expand();
                DataNode next = null;
                foreach (DataNode child in cur.Nodes) {
                    if (string.Equals(child.NodePathName, path[i], StringComparison.Ordinal)) {
                        next = child;
                        break;
                    }
                }
                if (next == null)
                    return false;
                cur = next;
            }
            if (!cur.IsExpanded)
                cur.Expand();
            string name = path[path.Length - 1];
            foreach (DataNode child in cur.Nodes)
                if (string.Equals(child.NodePathName, name, StringComparison.Ordinal))
                    return true;
            return false;
        }

        public static string DumpOf (DataNode root, params string[] path)
        {
            DataNode node = Find(root, path);
            node.Expand();
            TagDataNode tag = node as TagDataNode;
            if (tag == null)
                throw new TestFailureException("узел " + string.Join("/", path) + " — не тег (ожидан TagDataNode)");
            return Canon.Dump(tag.Tag);
        }

        public static string NodeNameOf (DataNode root, params string[] path)
        {
            return Find(root, path).NodeName;
        }

        public static IEnumerable<string> ChildNames (DataNode root, params string[] path)
        {
            DataNode node = Find(root, path);
            node.Expand();
            return node.Nodes.Select(n => n.NodePathName).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        public static int ChildCount (DataNode root, params string[] path)
        {
            DataNode node = Find(root, path);
            node.Expand();
            return node.Nodes.Count;
        }

        public static TagType TagTypeOf (DataNode root, params string[] path)
        {
            DataNode node = Find(root, path);
            TagDataNode tag = node as TagDataNode;
            if (tag == null)
                throw new TestFailureException("узел " + string.Join("/", path) + " — не тег");
            return tag.Tag.GetTagType();
        }

        // ---------- мутации через публичный API модели ----------

        public static bool EditScalar (DataNode node, object newValue)
        {
            TagDataNode tag = (TagDataNode)node;
            FormRegistry.EditTagScalar = data => {
                AssignScalar(data.Tag, newValue);
                return true;
            };
            return tag.EditNode();
        }

        public static bool EditStringTag (DataNode node, string newValue)
        {
            TagDataNode tag = (TagDataNode)node;
            FormRegistry.EditString = data => {
                data.Value = newValue;
                return true;
            };
            return tag.EditNode();
        }

        public static bool AddTag (TagDataNode.Container container, TagType type, string name, TagNode tag)
        {
            FormRegistry.CreateNode = data => {
                // как десктопная форма CreateTag: RestrictedNames = уже занятые имена контейнера
                if (data.RestrictedNames.Contains(name))
                    return false;
                data.TagName = name;
                data.TagNode = tag;
                return true;
            };
            return container.CreateNode(type);
        }

        public static bool RenameTo (DataNode node, string newName)
        {
            FormRegistry.EditString = data => {
                data.Value = newName;
                return true;
            };
            FormRegistry.RenameTag = data => {
                // как десктопная форма: пользователь вводит новое имя, оно проверяется по занятым
                data.Value = newName;
                if (data.RestrictedValues.Contains(newName))
                    return false;
                return true;
            };
            return node.RenameNode();
        }

        public static bool Delete (DataNode node)
        {
            return node.DeleteNode();
        }

        private static void AssignScalar (TagNode tag, object value)
        {
            switch (tag.GetTagType()) {
                case TagType.TAG_BYTE: tag.ToTagByte().Data = (byte)Convert.ChangeType(value, typeof(byte)); break;
                case TagType.TAG_SHORT: tag.ToTagShort().Data = (short)Convert.ChangeType(value, typeof(short)); break;
                case TagType.TAG_INT: tag.ToTagInt().Data = (int)value; break;
                case TagType.TAG_LONG: tag.ToTagLong().Data = (long)value; break;
                case TagType.TAG_FLOAT: tag.ToTagFloat().Data = (float)value; break;
                case TagType.TAG_DOUBLE: tag.ToTagDouble().Data = (double)value; break;
                case TagType.TAG_STRING: tag.ToTagString().Data = (string)value; break;
                default: throw new TestFailureException("AssignScalar не поддерживает " + tag.GetTagType());
            }
        }

        // ---------- gzip-обёртка ----------

        public static bool IsGzipFile (string path)
        {
            byte[] head = new byte[2];
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                if (fs.Read(head, 0, 2) != 2)
                    return false;
            }
            return head[0] == 0x1F && head[1] == 0x8B;
        }

        /// <summary>Полная распаковка gzip-потока: валидность всей сжатой части.</summary>
        public static byte[] Gunzip (string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (GZipStream gz = new GZipStream(fs, CompressionMode.Decompress))
            using (MemoryStream ms = new MemoryStream()) {
                byte[] buf = new byte[8192];
                int n;
                while ((n = gz.Read(buf, 0, buf.Length)) > 0)
                    ms.Write(buf, 0, n);
                return ms.ToArray();
            }
        }
    }
}
