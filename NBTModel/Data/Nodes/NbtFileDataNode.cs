using System.IO;
using System.Text.RegularExpressions;
using Substrate.Core;
using Substrate.Nbt;
using System.Collections.Generic;
using System;
using NBTModel.Interop;

namespace NBTExplorer.Model
{
    public class NbtFileDataNode : DataNode, IMetaTagContainer
    {
        private NbtTree _tree;
        private string _path;
        private CompressionType _compressionType;

        private CompoundTagContainer _container;

        private static Regex _namePattern = new Regex(@"\.(dat|nbt|schematic|dat_mcr|dat_old|bpt|rc)$");

        private NbtFileDataNode (string path, CompressionType compressionType)
        {
            _path = path;
            _compressionType = compressionType;
            _container = new CompoundTagContainer(new TagNodeCompound());
        }

        public static NbtFileDataNode TryCreateFrom (string path)
        {
            CompressionType compressionType;
            if (ReadDocumentTree(path, out compressionType) == null)
                return null;

            return new NbtFileDataNode(path, compressionType);
        }

        // S21: детект формата документа при открытии — ЕДИНАЯ точка для `TryCreateFrom`
        // и `ExpandCore` (перечитывание после `Release`):
        //   (а) standard BE NBT (Substrate `NbtTree`): ветка gzip, затем ветка none
        //       (как до S21);
        //   (б) если BE НЕВАЛИДЕН — исключение, null-root ИЛИ ПУСТОЙ root (MC PE нового
        //       поколения `level.dat` разбирается BE как пустой компаунд: type@0 = 0x0A,
        //       nameLen = 0, байт@3 = 0x00 = TAG_END → «0 entries») — попытка
        //       little-endian: `NbtLittleEndianReader.TryReadFile` (u32 LE размер по
        //       offset 4, size + 8 == длина файла, LE-разбор payload до EOF; срабатывает
        //       ТОЛЬКО при полном успехе — недвусмысленный детект);
        //   иначе — результат BE как прежде (пустой root) либо null.
        // Возвращает дерево (root гарантированно non-null) и сжатие для `SaveCore`
        // (BE-документ — его сжатие; LE-документ — None: LE-запись в фазе S21 НЕ
        // поддерживается, save пишет standard BE NBT — см. `SaveCore`).
        private static NbtTree ReadDocumentTree (string path, out CompressionType compressionType)
        {
            compressionType = CompressionType.None;

            // резерв «как прежде»: BE-дерево с пустым root (открытые файлы до S21 не
            // меняются: до пустого root доходит только не-LE содержимое)
            NbtTree emptyBeTree = null;
            CompressionType emptyBeCompression = CompressionType.None;

            foreach (CompressionType candidate in new[] { CompressionType.GZip, CompressionType.None }) {
                try {
                    NBTFile file = new NBTFile(path);
                    NbtTree tree = new NbtTree();
                    tree.ReadFrom(file.GetDataInputStream(candidate));

                    if (tree.Root == null)
                        continue;                       // BE-ветка невалидна (null root)

                    if (tree.Root.Count > 0) {
                        compressionType = candidate;
                        return tree;                    // канонический BE — LE-попытка не нужна
                    }

                    // BE вернул пустой root: запоминаем резерв и пробуем LE
                    if (emptyBeTree == null) {
                        emptyBeTree = tree;
                        emptyBeCompression = candidate;
                    }
                }
                catch {
                    // BE-ветка с исключением — невалидна (как до S21)
                }
            }

            // (б) LE-попытка: только если BE не дал непустой root.
            NbtTree littleEndian = NbtLittleEndianReader.TryReadFile(path);
            if (littleEndian != null) {
                // LE-файл не сжат; None → SaveCore пишет standard BE NBT без gzip
                // (девиация S21: LE-запись не поддерживается)
                compressionType = CompressionType.None;
                return littleEndian;
            }

            // LE тоже отказал — результат BE как прежде (пустой root) либо null
            if (emptyBeTree != null) {
                compressionType = emptyBeCompression;
                return emptyBeTree;
            }

            return null;
        }

        public static bool SupportedNamePattern (string path)
        {
            path = Path.GetFileName(path);
            return _namePattern.IsMatch(path);
        }

        protected override NodeCapabilities Capabilities
        {
            get
            {
                return NodeCapabilities.CreateTag
                    | NodeCapabilities.PasteInto
                    | NodeCapabilities.Search
                    | NodeCapabilities.Refresh
                    | NodeCapabilities.Rename;
            }
        }

        public override string NodeName
        {
            get { return Path.GetFileName(_path); }
        }

        public override string NodePathName
        {
            get { return Path.GetFileName(_path); }
        }

        public override string NodeDisplay
        {
            get
            {
                if (_tree != null && _tree.Root != null) {
                    if (!string.IsNullOrEmpty(_tree.Name))
                        return NodeName + " [" + _tree.Name + ": " + _tree.Root.Count + " entries]";
                    else
                        return NodeName + " [" + _tree.Root.Count + " entries]";
                }
                else
                    return NodeName;
            }
        }

        public override bool HasUnexpandedChildren
        {
            get { return !IsExpanded; }
        }

        public override bool IsContainerType
        {
            get { return true; }
        }

        protected override void ExpandCore ()
        {
            if (_tree == null) {
                // S21: тот же детект формата, что у `TryCreateFrom` (детерминирован:
                // один и тот же файл → один и тот же результат); сжатие синхронизируется
                // для `SaveCore` (BE-документ — его сжатие; LE-документ — None)
                CompressionType detected;
                _tree = ReadDocumentTree(_path, out detected);
                if (_tree != null) {
                    _compressionType = detected;
                    if (_tree.Root != null) {
                        _container = new CompoundTagContainer(_tree.Root);
                    }
                }
            }

            // S21: файл стал нечитаем при повторном раскрытии (удалён/подменён после
            // открытия) — дерево остаётся пустым. Ветка недостижима в штатном потоке:
            // `TryCreateFrom` гарантирует читаемость при создании узла.
            if (_tree == null || _tree.Root == null)
                return;

            var list = new SortedList<TagKey, TagNode>();
            foreach (var item in _tree.Root) {
                list.Add(new TagKey(item.Key, item.Value.GetTagType()), item.Value);
            }

            foreach (TagNode tag in list.Values) {
                TagDataNode node = TagDataNode.CreateFromTag(tag);
                if (node != null)
                    Nodes.Add(node);
            }
        }

        protected override void ReleaseCore ()
        {
            _tree = null;
            Nodes.Clear();
        }

        protected override void SaveCore ()
        {
            // ДЕВИАЦИЯ S21: LE-документы (MC PE нового поколения, `NbtLittleEndianReader`)
            // сохраняются как standard BE NBT — LE-запись в фазе S21 НЕ поддерживается:
            // `NbtTree.WriteTo` (vendored Substrate) пишет только BE. У LE-документа
            // `_compressionType = None` → выход — несжатый BE NBT без 8-байтного LE-
            // заголовка. Смоук-сценарии правки на LE-файлах намеренно НЕ выполняются
            // (спека S21, часть A п.3).
            NBTFile file = new NBTFile(_path);
            using (Stream str = file.GetDataOutputStream(_compressionType)) {
                _tree.WriteTo(str);
            }
        }

        public override bool RefreshNode ()
        {
            Dictionary<string, object> expandSet = BuildExpandSet(this);
            Release();
            RestoreExpandSet(this, expandSet);

            return expandSet != null;
        }

        public override bool CanRenameNode
        {
            get { return _tree != null; }
        }

        public override bool RenameNode ()
        {
            if (CanRenameNode && FormRegistry.EditString != null) {
                RestrictedStringFormData data = new RestrictedStringFormData(_tree.Name ?? "") {
                    AllowEmpty = true,
                };

                if (FormRegistry.RenameTag(data)) {
                    if (_tree.Name != data.Value) {
                        _tree.Name = data.Value;
                        IsDataModified = true;
                        return true;
                    }
                }
            }

            return false;
        }

        public override bool CanCreateTag (TagType type)
        {
            return _tree != null && _tree.Root != null && Enum.IsDefined(typeof(TagType), type) && type != TagType.TAG_END;
        }

        public override bool CanPasteIntoNode
        {
            get { return _tree != null && _tree.Root != null && NbtClipboardController.ContainsData; }
        }

        public override bool CreateNode (TagType type)
        {
            if (!CanCreateTag(type))
                return false;

            if (FormRegistry.CreateNode != null) {
                CreateTagFormData data = new CreateTagFormData() {
                    TagType = type,
                    HasName = true,
                };
                data.RestrictedNames.AddRange(_container.TagNamesInUse);

                if (FormRegistry.CreateNode(data)) {
                    AddTag(data.TagNode, data.TagName);
                    return true;
                }
            }

            return false;
        }

        public override bool PasteNode ()
        {
            if (!CanPasteIntoNode)
                return false;

            NbtClipboardData clipboard = NbtClipboardController.CopyFromClipboard();
            if (clipboard == null || clipboard.Node == null)
                return false;

            string name = clipboard.Name;
            if (String.IsNullOrEmpty(name))
                name = "UNNAMED";

            AddTag(clipboard.Node, MakeUniqueName(name));
            return true;
        }

        public bool IsNamedContainer
        {
            get { return true; }
        }

        public bool IsOrderedContainer
        {
            get { return false; }
        }

        public INamedTagContainer NamedTagContainer
        {
            get { return _container; }
        }

        public IOrderedTagContainer OrderedTagContainer
        {
            get { return null; }
        }

        public int TagCount
        {
            get { return _container.TagCount; }
        }

        public bool DeleteTag (TagNode tag)
        {
            return _container.DeleteTag(tag);
        }

        private void AddTag (TagNode tag, string name)
        {
            _container.AddTag(tag, name);
            IsDataModified = true;

            if (IsExpanded) {
                TagDataNode node = TagDataNode.CreateFromTag(tag);
                if (node != null)
                    Nodes.Add(node);
            }
        }

        private string MakeUniqueName (string name)
        {
            List<string> names = new List<string>(_container.TagNamesInUse);
            if (!names.Contains(name))
                return name;

            int index = 1;
            while (names.Contains(MakeCandidateName(name, index)))
                index++;

            return MakeCandidateName(name, index);
        }

        private string MakeCandidateName (string name, int index)
        {
            return name + " (Copy " + index + ")";
        }
    }
}
