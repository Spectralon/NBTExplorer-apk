using System;
using System.IO;
using System.Linq;
using NBTExplorer.Model;

// Точка входа мини-раннера. Код возврата: 0 — проваленных тестов нет; 1 — есть провалы или
// расхождение фикстур с манифестом; 2 — не удалось инициализировать окружение.
// Аргументы: --list, --filter=<подстрока>, --workdir=<каталог>, --fixtures=<Tests\Fixtures>,
// --legacy=<путь к References\Substrate.dll>.

namespace NBTExplorer.Tests
{
    internal static class Program
    {
        private static int Main (string[] args)
        {
            try {
                return Execute(args);
            } catch (Exception ex) {
                // крах окружения/ожидаемого API — не «зелёный» прогон: отдельный код 2
                Console.Error.WriteLine("RUNNER ERROR: " + ex.GetType().FullName + ": " + ex.Message);
                if (ex.StackTrace != null)
                    Console.Error.WriteLine("   " + ex.StackTrace.Replace("\n", "\n   "));
                Console.WriteLine("TOTAL: passed=0 failed=1 skipped=0");
                return 2;
            }
        }

        private static int Execute (string[] args)
        {
            string filter = null;
            string work = null;
            string fixtures = null;
            string legacy = null;
            bool list = false;

            foreach (string a in args) {
                if (a == "--list")
                    list = true;
                else if (a.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase))
                    filter = a.Substring("--filter=".Length);
                else if (a.StartsWith("--workdir=", StringComparison.OrdinalIgnoreCase))
                    work = a.Substring("--workdir=".Length);
                else if (a.StartsWith("--fixtures=", StringComparison.OrdinalIgnoreCase))
                    fixtures = a.Substring("--fixtures=".Length);
                else if (a.StartsWith("--legacy=", StringComparison.OrdinalIgnoreCase))
                    legacy = a.Substring("--legacy=".Length);
                else {
                    Console.Error.WriteLine("неизвестный аргумент: " + a);
                    Console.Error.WriteLine("использование: NBTModelTests [--list] [--filter=<sub>] [--workdir=<dir>] [--fixtures=<Tests\\Fixtures>] [--legacy=<dll>]");
                    return 2;
                }
            }

            try {
                TestEnv.Init(fixtures, work, legacy);
            } catch (Exception ex) {
                Console.Error.WriteLine("SETUP FAIL: " + ex.Message);
                return 2;
            }

            if (list) {
                foreach (TestEntry e in TestRunner.Discover())
                    Console.WriteLine(e.Name + (e.KnownIssue ? "  [KnownIssue: " + e.KnownReason + "]" : ""));
                return 0;
            }

            Console.WriteLine("REPO:     " + TestEnv.RepoRoot);
            Console.WriteLine("FIXTURES: " + TestEnv.FixturesRoot);
            Console.WriteLine("LEGACY:   " + TestEnv.LegacyDll);
            Console.WriteLine("WORKDIR:  " + TestEnv.WorkDir);

            int checkedFiles;
            System.Collections.Generic.List<string> problems = TestEnv.VerifyFixtures(out checkedFiles);
            Console.WriteLine("FIXTURES: проверено " + checkedFiles + " файлов по манифесту FIXTURES.md (размер + sha256), расхождений: " + problems.Count);
            if (problems.Count > 0) {
                foreach (string p in problems)
                    Console.WriteLine("  MISMATCH " + p);
                Console.WriteLine("TOTAL: passed=0 failed=1 skipped=0");
                return 1;
            }

            int passed, failed, skipped;
            int code = TestRunner.Run(filter, out passed, out failed, out skipped);
            return code;
        }
    }
}
