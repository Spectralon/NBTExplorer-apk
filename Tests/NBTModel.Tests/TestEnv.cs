using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NBTExplorer.Model;

// Окружение прогона: путь к репозиторию, фикстурам, легаси-бинарю и рабочей директории;
// манифест фикстур (Tests/Fixtures/FIXTURES.md) и его сверка; копии фикстур для мутаций.
// Исходные фикстуры read-only — все мутации только под --workdir (по умолчанию .tmp\tests-work).

namespace NBTExplorer.Tests
{
    public class FixtureRow
    {
        public string RelPath;
        public long Size;
        public string Sha256;
    }

    public static class TestEnv
    {
        public static string RepoRoot { get; private set; }
        public static string FixturesDir { get; private set; }      // …\Tests\Fixtures
        public static string FixturesRoot { get; private set; }     // …\Tests\Fixtures\Substrate.Tests
        public static string FixturesDoc { get; private set; }      // …\Tests\Fixtures\FIXTURES.md
        public static string LegacyDll { get; private set; }        // …\References\Substrate.dll
        public static string WorkDir { get; private set; }

        private const string FixtureSubDir = "Substrate.Tests";

        public static void Init (string fixturesArg, string workArg, string legacyArg)
        {
            string start = AppContext.BaseDirectory;
            RepoRoot = FindRepoRoot(start);

            FixturesDir = fixturesArg != null ? Path.GetFullPath(fixturesArg) : Path.Combine(RepoRoot, "Tests", "Fixtures");
            FixturesRoot = Path.Combine(FixturesDir, FixtureSubDir);
            FixturesDoc = Path.Combine(FixturesDir, "FIXTURES.md");
            LegacyDll = legacyArg != null ? Path.GetFullPath(legacyArg) : Path.Combine(RepoRoot, "References", "Substrate.dll");
            WorkDir = workArg != null ? Path.GetFullPath(workArg) : Path.Combine(RepoRoot, ".tmp", "tests-work");

            if (!Directory.Exists(FixturesRoot))
                throw new DirectoryNotFoundException("фикстуры не найдены: " + FixturesRoot);
            if (!File.Exists(FixturesDoc))
                throw new FileNotFoundException("манифест фикстур не найден: " + FixturesDoc);

            if (Directory.Exists(WorkDir))
                Directory.Delete(WorkDir, true);
            Directory.CreateDirectory(WorkDir);

            // Модель обращается к UI-делегатам вместо исключений; в headless-прогоне диалогов нет.
            NBTModel.Interop.FormRegistry.MessageBox = msg => { };
        }

        /// <summary>sha256 фикстуры из манифеста (для контроля, что тест не тронул исходник).</summary>
        public static string ManifestSha (string rel)
        {
            FixtureRow row = Manifest().FirstOrDefault(r => string.Equals(r.RelPath, rel, StringComparison.Ordinal));
            if (row == null)
                throw new FileNotFoundException("фикстура не описана в манифесте: " + rel);
            return row.Sha256;
        }

        private static string FindRepoRoot (string start)
        {
            DirectoryInfo dir = new DirectoryInfo(start);
            while (dir != null) {
                if (File.Exists(Path.Combine(dir.FullName, "NBTExplorer.sln")) && Directory.Exists(Path.Combine(dir.FullName, "NBTModel")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("корень репозитория не найден от " + start + " — передайте --fixtures/--workdir явно");
        }

        public static List<FixtureRow> Manifest ()
        {
            List<FixtureRow> rows = new List<FixtureRow>();
            foreach (string line in File.ReadAllLines(FixturesDoc)) {
                string t = line.Trim();
                if (!t.StartsWith("|", StringComparison.Ordinal))
                    continue;
                string[] cells = t.Split('|');
                if (cells.Length < 4)
                    continue;
                string path = Clean(cells[1]);
                string size = Clean(cells[2]);
                string hash = Clean(cells[3]);
                if (path.Length == 0 || path.StartsWith("Путь", StringComparison.Ordinal) || path.StartsWith("---", StringComparison.Ordinal))
                    continue;
                long len;
                if (!long.TryParse(size, out len))
                    continue;
                if (hash.Length != 64 || hash.IndexOfAny("0123456789abcdefABCDEF".ToCharArray()) < 0)
                    continue;
                rows.Add(new FixtureRow { RelPath = path.Replace('\\', '/'), Size = len, Sha256 = hash.ToUpperInvariant() });
            }
            return rows;
        }

        private static string Clean (string s)
        {
            return s == null ? "" : s.Trim().Trim('`').Trim();
        }

        /// <summary>Сверка каждого файла манифеста (размер + sha256) и полноты каталога фикстур.
        /// Возвращает список расхождений; пустой список = фикстуры целы.</summary>
        public static List<string> VerifyFixtures (out int checkedFiles)
        {
            List<string> problems = new List<string>();
            List<FixtureRow> rows = Manifest();
            checkedFiles = 0;

            if (rows.Count == 0) {
                problems.Add("манифест пуст или не разбирается: " + FixturesDoc);
                return problems;
            }

            HashSet<string> declared = new HashSet<string>(rows.Select(r => r.RelPath), StringComparer.Ordinal);
            foreach (string rel in DiskFixtures()) {
                if (!declared.Contains(rel))
                    problems.Add("файл фикстуры отсутствует в манифесте: " + rel);
            }

            foreach (FixtureRow r in rows) {
                string full = Path.Combine(FixturesRoot, r.RelPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) {
                    problems.Add("файл не найден: " + r.RelPath);
                    continue;
                }
                checkedFiles++;
                long size = new FileInfo(full).Length;
                if (size != r.Size)
                    problems.Add(r.RelPath + " — размер " + size + ", ожидалось " + r.Size);
                string hash = Sha256(full);
                if (!string.Equals(hash, r.Sha256, StringComparison.OrdinalIgnoreCase))
                    problems.Add(r.RelPath + " — sha256 " + hash + ", ожидалось " + r.Sha256);
            }
            return problems;
        }

        public static List<string> DiskFixtures ()
        {
            return Directory.GetFiles(FixturesRoot, "*", SearchOption.AllDirectories)
                .Select(Rel)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }

        public static string Rel (string fullPath)
        {
            return fullPath.Substring(FixturesRoot.Length + 1).Replace(Path.DirectorySeparatorChar, '/');
        }

        public static string FixturePath (string rel)
        {
            return Path.Combine(FixturesRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>Копия фикстуры в рабочей директории (изолированно по имени теста).</summary>
        public static string WorkCopy (string owner, string rel)
        {
            string dst = Path.Combine(WorkDir, owner, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            File.Copy(FixturePath(rel), dst, true);
            return dst;
        }

        public static string WorkPath (string owner, string name)
        {
            string dst = Path.Combine(WorkDir, owner, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst));
            return dst;
        }

        /// <summary>Корпус NBT-фикстур (те, что открываются моделью как NbtFileDataNode): 20 файлов.</summary>
        public static List<string> NbtCorpus ()
        {
            return DiskFixtures().Where(p => NbtFileDataNode.SupportedNamePattern(p)).ToList();
        }

        public static List<string> CorpusIn (string versionDir)
        {
            return NbtCorpus().Where(p => p.StartsWith(versionDir + "/", StringComparison.Ordinal)).ToList();
        }

        public static string Sha256 (string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (SHA256 sha = SHA256.Create()) {
                byte[] hash = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append(b.ToString("X2"));
                return sb.ToString();
            }
        }
    }
}
