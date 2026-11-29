using System;
using System.Collections.Generic;
using System.IO;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // Результат открытия документа платформо-независимой моделью NBTModel.
    public sealed class DocumentOpenResult
    {
        public string FilePath;

        // Узел документа, созданный моделью: NbtFileDataNode / RegionFileDataNode / CubicRegionDataNode / DirectoryDataNode.
        public DataNode Node;

        // Compound, дети которого считаются как `rootChildren` (см. ResolveTagsRoot).
        public DataNode TagsRoot;

        public int ChildCount = -1;   // rootChildren
        public int ChunkCount = -1;   // только для region-узлов
        public string Error;

        public bool IsSuccess { get { return Error == null && Node != null; } }
        public bool IsRegion { get { return ChunkCount >= 0; } }

        public string NodeType { get { return Node == null ? "<none>" : Node.GetType ().Name; } }

        // Строка-сводка для UI (имя файла, тип узла, число дочерних тегов).
        public string Summary ()
        {
            if (!IsSuccess)
                return "FAILED: " + FilePath + " — " + Error;

            string name = Path.GetFileName (FilePath.TrimEnd ('/', '\\'));
            if (string.IsNullOrEmpty (name))
                name = FilePath;

            if (IsRegion)
                return name + " [" + NodeType + "] chunks: " + ChunkCount;

            return name + " [" + NodeType + "] root children: " + ChildCount;
        }
    }

    // Точки входа модели, через которые Android-приложение работает с реальными NBT-файлами:
    //   1) FileTypeRegistry.RegisteredTypes — пары NamePatternTest / NodeCreate (NbtFile, RegionFile, CubicRegion);
    //   2) резервный NbtFileDataNode.TryCreateFrom(path) — если ни один паттерн не сработал;
    //   3) DirectoryDataNode(path) — для пути-каталога.
    // Реализация совпадает с тем, как это делает десктоп (NBTExplorer/Controllers/NodeTreeController.cs,
    // DirectoryDataNode.ExpandCore), но без UI-зависимостей.
    public static class NbtDocumentOpener
    {
        public static DocumentOpenResult Open (string path)
        {
            DocumentOpenResult result = new DocumentOpenResult () { FilePath = path ?? "" };

            if (string.IsNullOrEmpty (path)) {
                result.Error = "empty path";
                return result;
            }

            try {
                if (Directory.Exists (path)) {
                    result.Node = new DirectoryDataNode (path);
                } else if (File.Exists (path)) {
                    result.Node = CreateFromRegistry (path);

                    // Резервный путь: модель умеет читать NBT-файлы и без сопоставления по имени
                    // (например файл с нестандартным расширением).
                    if (result.Node == null)
                        result.Node = NbtFileDataNode.TryCreateFrom (path);
                } else {
                    result.Error = "path not found";
                    return result;
                }

                if (result.Node == null) {
                    result.Error = "no NBT reader for this file";
                    return result;
                }

                // Ленивое чтение: список детей появляется только после Expand() (report.md §6,
                // NbtFileDataNode.NodeDisplay до Expand() = только имя файла).
                result.Node.Expand ();

                if (result.Node is RegionFileDataNode || result.Node is CubicRegionDataNode)
                    result.ChunkCount = result.Node.Nodes.Count;

                result.TagsRoot = ResolveTagsRoot (result.Node);
                result.ChildCount = result.TagsRoot.Nodes.Count;
            } catch (Exception e) {
                result.Error = e.GetType ().Name + ": " + e.Message;
            }

            if (!result.IsSuccess)
                NbtProbeLog.Failure (path, result.Error);

            return result;
        }

        // Recognition-only проверка: относится ли файл к типу, который понимает модель
        // (по тем же паттернам имён, что и FileTypeRegistry). Создание узла НЕ выполняется —
        // это дешёвая проверка для иконки строки браузера.
        public static bool IsNbtFile (string path)
        {
            if (string.IsNullOrEmpty (path))
                return false;

            foreach (KeyValuePair<Type, FileTypeRecord> item in FileTypeRegistry.RegisteredTypes) {
                FileTypeRecord record = item.Value;
                if (record == null || record.NamePatternTest == null)
                    continue;

                try {
                    if (record.NamePatternTest (path))
                        return true;
                } catch (Exception) {
                    // паттерн не должен бросать; на случай легаси-исключения считаем, что не распознан
                }
            }

            return false;
        }

        // Обход реестра типов файлов модели: имя → узел. Первый создавший узел паттерн выигрывает
        // (в DirectoryDataNode.ExpandCore легаси берёт последний совпавший — паттерны не пересекаются).
        private static DataNode CreateFromRegistry (string path)
        {
            foreach (KeyValuePair<Type, FileTypeRecord> item in FileTypeRegistry.RegisteredTypes) {
                FileTypeRecord record = item.Value;
                if (record == null || record.NamePatternTest == null || record.NodeCreate == null)
                    continue;

                if (!record.NamePatternTest (path))
                    continue;

                DataNode node = record.NodeCreate (path);
                if (node != null)
                    return node;
            }

            return null;
        }

        // Что считать «корневым compound» документа.
        // У level.dat файл-узел (NbtFileDataNode) после Expand() имеет РОВНО ОДНОГО ребёнка —
        // anonymous-корень файла содержит единственный тег `Data` (компаунд с 36 тегами; `NBTUtil
        // --printtree` по level.dat 1.8.3: `level.dat [1 entries]` → `Data: 36 entries`).
        // Пользовательский «корень» сохранения — именно `Data`, поэтому для одиночного compound-ребра
        // спускаемся на уровень ниже и считаем его детей. Это фиксированное решение, а не хак под
        // число 36: оно повторяет поведение дерева десктопа (report.md §6).
        private static DataNode ResolveTagsRoot (DataNode node)
        {
            if (node is NbtFileDataNode && node.Nodes.Count == 1) {
                // Индексатор DataNodeCollection реализован явно (IList<DataNode>.this[int]),
                // поэтому первого ребёнка получаем перечислением.
                DataNode child = null;
                foreach (DataNode n in node.Nodes) {
                    child = n;
                    break;
                }

                if (child is TagCompoundDataNode) {
                    child.Expand ();
                    return child;
                }
            }

            return node;
        }
    }
}
