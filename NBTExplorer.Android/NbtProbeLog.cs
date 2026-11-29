using Android.Util;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // Машинночитаемый лог для смоук-тестов через `adb logcat -s NBTExplorer`.
    //
    // Форматы строк зафиксированы задачей S6 и менять их нельзя:
    //   NBTE-OPEN <путь> node=<тип узла> rootChildren=<N>
    //   NBTE-REGION <путь> chunks=<N>
    //   NBTE-LIST <каталог> dirs=<N> files=<N>   (навигация браузера файлов)
    //   NBTE-FAIL <путь> error=<текст>           (негативные случаи, обязательных форматов не ломают)
    //
    // Новые строки фазы S7 (дерево тегов) — добавлены БЕЗ изменения перечисленных выше:
    //   NBTE-EXPAND <nodePath> children=<N>
    //       тап по свёрнутому узлу дерева: `Expand()` выполнен, N = DataNode.Nodes.Count после
    //       раскрытия. `<nodePath>` = DataNode.NodePath (путь узла ВНУТРИ документа, например
    //       `/level.dat/Data/GameType`; у anonymous-узлов — `*`; у детей TAG_List это индекс).
    //       NBTE-EXPAND печатается ТОЛЬКО по действию пользователя (тап); автоматическое раскрытие
    //       из `nbte-tree` фиксируется единственной NBTE-TREE (пересборка списка).
    //   NBTE-COLLAPSE <nodePath>
    //       тап по раскрытому узлу: `Collapse()` реально сработал. Легаси `Collapse()` молча
    //       отказывает на изменённом узле (`IsModified`) — тогда строка НЕ печатается.
    //   NBTE-TREE <docPath> visible=<N> expanded=<M> maxDepth=<D>
    //       после КАЖДОЙ пересборки плоского списка видимых узлов (первичное раскрытие, тап,
    //       возврат из браузера в дерево) — ровно одна строка на пересборку, дублей нет.
    //       visible = число строк в списке (строки глубины <= maxDepth),
    //       expanded = сколько из видимых узлов сейчас раскрыто (IsExpanded),
    //       maxDepth = максимальная глубина строки (корень документа = 0); -1 если список пуст.
    //       `<docPath>` — путь файла-документа, тот же, что в NBTE-OPEN.
    //
    // Парсинг: `<путь>`, `<nodePath>` и `<docPath>` могут содержать пробелы, поэтому поля «путь»
    // берут жадной группой до следующего ключевого маркера, например:
    //   ^NBTE-TREE (.+) visible=(\d+) expanded=(\d+) maxDepth=(-?\d+)$
    //   ^NBTE-EXPAND (.+) children=(\d+)$
    //   ^NBTE-COLLAPSE (.+)$
    internal static class NbtProbeLog
    {
        public const string Tag = "NBTExplorer";

        public static void Info (string message)
        {
            Log.Info (Tag, message);
        }

        public static void Opened (string path, DataNode node, int rootChildren)
        {
            Info ("NBTE-OPEN " + path + " node=" + node.GetType ().Name + " rootChildren=" + rootChildren);
        }

        public static void Region (string path, DataNode node, int chunks)
        {
            Info ("NBTE-REGION " + path + " chunks=" + chunks);
        }

        public static void Listing (string path, int dirs, int files)
        {
            Info ("NBTE-LIST " + path + " dirs=" + dirs + " files=" + files);
        }

        public static void Failure (string path, string error)
        {
            Info ("NBTE-FAIL " + path + " error=" + (error ?? ""));
        }

        // ----- фаза S7: дерево тегов -----

        public static void Expanded (DataNode node, int children)
        {
            Info ("NBTE-EXPAND " + NodePathOf (node) + " children=" + children);
        }

        public static void Collapsed (DataNode node)
        {
            Info ("NBTE-COLLAPSE " + NodePathOf (node));
        }

        public static void Tree (string docPath, int visible, int expanded, int maxDepth)
        {
            Info ("NBTE-TREE " + docPath + " visible=" + visible + " expanded=" + expanded + " maxDepth=" + maxDepth);
        }

        // DataNode.NodePath пустых/корневых имён не даёт: пустое имя узла модель заменяет на `*`.
        private static string NodePathOf (DataNode node)
        {
            return (node != null) ? node.NodePath : "*";
        }
    }
}
