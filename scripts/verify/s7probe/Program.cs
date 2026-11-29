using System;
using System.Collections.Generic;
using System.IO;
using NBTExplorer.Android;
using NBTExplorer.Model;

namespace S7Probe
{
    // Временный headless-зонд фазы S7: прогоняет ПРОИЗВОДЯЩИЙ код открытия документа
    // (NBTExplorer.Android\NbtDocumentOpener.cs, NbtProbeLog.cs) и дословные копии алгоритмов
    // плоского списка из NBTExplorer.Android\NbtTreeAdapter.cs / MainActivity.cs, чтобы получить
    // точные ожидаемые logcat-числа без устройства и доказать NBTE-FAIL на всех путях ошибки.
    internal static class Program
    {
        private const int AutoExpandDepth = 2;   // как в MainActivity

        // ---- дословная копия NbtTreeRow / NbtTreeAdapter.Flatten / CountExpanded / MaxDepth ----

        private sealed class Row
        {
            public DataNode Node;
            public int Depth;

            public Row (DataNode node, int depth)
            {
                Node = node;
                Depth = depth;
            }
        }

        private static List<Row> Flatten (DataNode root)
        {
            List<Row> rows = new List<Row> ();
            if (root != null)
                AppendSubtree (rows, root, 0);

            return rows;
        }

        private static void AppendSubtree (List<Row> rows, DataNode node, int depth)
        {
            rows.Add (new Row (node, depth));

            if (!node.IsExpanded)
                return;

            foreach (DataNode child in node.Nodes) {
                if (child != null)
                    AppendSubtree (rows, child, depth + 1);
            }
        }

        private static int CountExpanded (List<Row> rows)
        {
            int n = 0;
            foreach (Row row in rows)
                if (row != null && row.Node != null && row.Node.IsExpanded)
                    n++;

            return n;
        }

        private static int MaxDepth (List<Row> rows)
        {
            int max = -1;
            foreach (Row row in rows)
                if (row != null && row.Depth > max)
                    max = row.Depth;

            return max;
        }

        // ---- дословная копия MainActivity.AutoExpandToDepth / ToggleTreeNode ----

        private static void AutoExpandToDepth (DataNode node, int depth, int maxDepth)
        {
            if (node == null || depth >= maxDepth)
                return;

            try {
                node.Expand ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
                return;
            }

            foreach (DataNode child in node.Nodes)
                AutoExpandToDepth (child, depth + 1, maxDepth);
        }

        // Возвращает true, если тап что-то менял (и напечатан NBTE-EXPAND/COLLAPSE).
        private static bool Tap (Row row)
        {
            DataNode node = row.Node;

            if (!node.IsExpanded && !node.HasUnexpandedChildren)
                return false;

            if (node.IsExpanded) {
                node.Collapse ();

                if (!node.IsExpanded) {
                    NbtProbeLog.Collapsed (node);
                    return true;
                }

                return false;
            }

            try {
                node.Expand ();
            } catch (Exception e) {
                NbtProbeLog.Failure (node.NodePath, e.GetType ().Name + ": " + e.Message);
            }

            if (node.IsExpanded) {
                NbtProbeLog.Expanded (node, node.Nodes.Count);
                return true;
            }

            return false;
        }

        private static void Rebuild (DocumentOpenResult doc, DataNode root, string note)
        {
            List<Row> rows = Flatten (root);
            int expanded = CountExpanded (rows);
            int maxDepth = MaxDepth (rows);

            // ровно одна строка NBTE-TREE на пересборку — как в MainActivity.RebuildTree
            NbtProbeLog.Tree (doc != null ? doc.FilePath : root.NodePath, rows.Count, expanded, maxDepth);

            SortedDictionary<int, int> hist = new SortedDictionary<int, int> ();
            foreach (Row row in rows) {
                int c;
                hist.TryGetValue (row.Depth, out c);
                hist[row.Depth] = c + 1;
            }

            string parts = "";
            foreach (KeyValuePair<int, int> kv in hist)
                parts += " d" + kv.Key + "=" + kv.Value;

            Console.WriteLine ("PROBE   ^ " + note + ": rows=" + rows.Count + " expanded=" + expanded + " maxDepth=" + maxDepth + " по глубинам:" + parts);
        }

        private static void OpenAndShow (string path, int autoExpandDepth, string note)
        {
            Console.WriteLine ("--- " + note + " : " + path);
            DocumentOpenResult result = NbtDocumentOpener.Open (path);

            if (!result.IsSuccess) {
                Console.WriteLine ("PROBE   открытие НЕ удалось: " + result.Error);
                return;
            }

            NbtProbeLog.Opened (path, result.Node, result.ChildCount);

            if (result.IsRegion)
                NbtProbeLog.Region (path, result.Node, result.ChunkCount);

            if (autoExpandDepth > 0)
                AutoExpandToDepth (result.Node, 0, autoExpandDepth);

            Rebuild (result, result.Node, note);
        }

        private static void TapWalk (string path, string note)
        {
            Console.WriteLine ("--- " + note + " : " + path);
            DocumentOpenResult result = NbtDocumentOpener.Open (path);
            if (!result.IsSuccess) {
                Console.WriteLine ("PROBE   открытие НЕ удалось: " + result.Error);
                return;
            }

            NbtProbeLog.Opened (path, result.Node, result.ChildCount);
            AutoExpandToDepth (result.Node, 0, AutoExpandDepth);

            List<Row> rows = Flatten (result.Node);
            NbtProbeLog.Tree (result.FilePath, rows.Count, CountExpanded (rows), MaxDepth (rows));
            Console.WriteLine ("PROBE   стартовое дерево: rows=" + rows.Count);

            int tapIndex = -1;
            for (int i = 0; i < rows.Count; i++) {
                if (rows[i].Node.HasUnexpandedChildren) {
                    tapIndex = i;
                    break;
                }
            }

            if (tapIndex < 0) {
                Console.WriteLine ("PROBE   нет свёрнутых узлов с детьми — тапать нечего");
                return;
            }

            Row row = rows[tapIndex];
            Console.WriteLine ("PROBE   тап #" + tapIndex + " depth=" + row.Depth + " path=" + row.Node.NodePath +
                               " display=" + row.Node.NodeDisplay);
            Tap (row);
            Rebuild (result, result.Node, "после EXPAND");

            rows = Flatten (result.Node);
            Row same = rows[tapIndex];
            Console.WriteLine ("PROBE   тап #" + tapIndex + " повторно (свернуть) path=" + same.Node.NodePath);
            Tap (same);
            Rebuild (result, result.Node, "после COLLAPSE");
        }

        private static void Negatives (string levelPath, string bogusPath)
        {
            Console.WriteLine ("--- негативные случаи NBTE-FAIL (production-код NbtDocumentOpener.Open)");
            DocumentOpenResult r1 = NbtDocumentOpener.Open (null);
            Console.WriteLine ("PROBE   open(null) -> error=" + r1.Error + " success=" + r1.IsSuccess);

            DocumentOpenResult r2 = NbtDocumentOpener.Open (levelPath + ".не-существует");
            Console.WriteLine ("PROBE   open(нет такого пути) -> error=" + r2.Error);

            DocumentOpenResult r3 = NbtDocumentOpener.Open (bogusPath);
            Console.WriteLine ("PROBE   open(bogus.dat) -> error=" + r3.Error);
        }

        private static int Main (string[] args)
        {
            string root = FindRepoRoot ();
            string level = Path.Combine (root, @"Tests\Fixtures\Substrate.Tests\1_8_3-survival\level.dat");
            string level17 = Path.Combine (root, @"Tests\Fixtures\Substrate.Tests\1_7_10-survival\level.dat");
            string region = Path.Combine (root, @"Tests\Fixtures\Substrate.Tests\1_7_10-survival\region\r.0.0.mca");

            string temp = Path.Combine (root, @".tmp\s7probe\work");
            Directory.CreateDirectory (temp);
            string bogus = Path.Combine (temp, "bogus.dat");
            byte[] junk = new byte[512];
            for (int i = 0; i < junk.Length; i++)
                junk[i] = (byte) (i * 7 + 3);
            File.WriteAllBytes (bogus, junk);

            Negatives (level, bogus);

            Console.WriteLine ();
            OpenAndShow (level, AutoExpandDepth, "nbte-tree level.dat (autoExpand 2)");
            Console.WriteLine ();
            OpenAndShow (level, 0, "nbte-open level.dat (autoExpand 0)");
            Console.WriteLine ();
            OpenAndShow (level, 99, "level.dat ПОЛНОЕ раскрытие");

            Console.WriteLine ();
            OpenAndShow (region, AutoExpandDepth, "nbte-tree r.0.0.mca (autoExpand 2)");
            Console.WriteLine ();
            OpenAndShow (region, 0, "nbte-open r.0.0.mca (autoExpand 0)");
            Console.WriteLine ();
            OpenAndShow (region, 99, "r.0.0.mca ПОЛНОЕ раскрытие");

            if (File.Exists (level17)) {
                Console.WriteLine ();
                OpenAndShow (level17, AutoExpandDepth, "nbte-tree 1_7_10 level.dat (autoExpand 2)");
                Console.WriteLine ();
                OpenAndShow (level17, 99, "1_7_10 level.dat ПОЛНОЕ раскрытие");
            }

            Console.WriteLine ();
            TapWalk (level, "тап по первому свёрнутому узлу — level.dat");

            Console.WriteLine ();
            TapWalk (region, "тап по первому свёрнутому узлу — r.0.0.mca");

            Console.WriteLine ();
            Console.WriteLine ("PROBE   итог: зонд завершён без исключений");
            return 0;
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
    }
}
