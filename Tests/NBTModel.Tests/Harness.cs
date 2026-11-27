using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;

// Мини-раннер автотестов модели: без NuGet (среда офлайн), только рефлексия.
// Соглашения: публичный класс => публичные методы с [Test]; порядок прогонов детерминированный
// (имя типа ordinal, затем имя метода ordinal, затем MetadataToken); [KnownIssue] — ожидаемый
// легаси-баг: падение печатает KNOWN и не валит прогон. Итог — строка TOTAL и код возврата
// (0 только при 0 провалов). Финальные факты — report.md §4.

namespace NBTExplorer.Tests
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class TestAttribute : Attribute
    {
        public TestAttribute () { }
        public TestAttribute (string description) { Description = description; }

        public string Description { get; private set; }
    }

    /// <summary>Тест фиксирует известный легаси-баг (не регресс порта): провал не считается ошибкой прогона.</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
    public sealed class KnownIssueAttribute : Attribute
    {
        public KnownIssueAttribute (string reason) { Reason = reason; }

        public string Reason { get; private set; }
    }

    public class TestFailureException : Exception
    {
        public TestFailureException (string message) : base(message) { }
    }

    public class SkipRequestException : Exception
    {
        public SkipRequestException (string reason) : base(reason) { }
    }

    public static class Assert
    {
        public static void True (bool condition, string what)
        {
            if (!condition)
                throw new TestFailureException("expected true: " + what);
        }

        public static void False (bool condition, string what)
        {
            if (condition)
                throw new TestFailureException("expected false: " + what);
        }

        public static void AreEqual (string expected, string actual, string what)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
                throw new TestFailureException(what + "\n    expected: " + Truncate(expected) + "\n    actual:   " + Truncate(actual));
        }

        public static void AreEqual<T> (T expected, T actual, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new TestFailureException(what + " — expected <" + expected + "> actual <" + actual + ">");
        }

        public static void AreNear (double expected, double actual, double tolerance, string what)
        {
            if (Math.Abs(expected - actual) > tolerance)
                throw new TestFailureException(what + " — expected <" + expected + ">±" + tolerance + " actual <" + actual + ">");
        }

        public static void AreNotEqual<T> (T notExpected, T actual, string what)
        {
            if (EqualityComparer<T>.Default.Equals(notExpected, actual))
                throw new TestFailureException(what + " — value must differ from <" + notExpected + ">");
        }

        public static void NotNull (object value, string what)
        {
            if (value == null)
                throw new TestFailureException(what + " — expected non-null");
        }

        public static void IsNull (object value, string what)
        {
            if (value != null)
                throw new TestFailureException(what + " — expected null, actual <" + value + ">");
        }

        public static void Sequence<T> (IEnumerable<T> expected, IEnumerable<T> actual, string what)
        {
            List<T> e = expected.ToList();
            List<T> a = actual.ToList();
            if (e.Count != a.Count)
                throw new TestFailureException(what + " — count expected " + e.Count + " actual " + a.Count +
                    (a.Count <= e.Count ? "" : " (extra: " + string.Join(",", a.Skip(e.Count)) + ")") +
                    (e.Count <= a.Count ? "" : " (missing: " + string.Join(",", e.Skip(a.Count)) + ")"));
            for (int i = 0; i < e.Count; i++)
                if (!EqualityComparer<T>.Default.Equals(e[i], a[i]))
                    throw new TestFailureException(what + " — item #" + i + " expected <" + e[i] + "> actual <" + a[i] + ">");
        }

        public static void Fail (string what)
        {
            throw new TestFailureException(what);
        }

        public static void Skip (string reason)
        {
            throw new SkipRequestException(reason);
        }

        private static string Truncate (string s)
        {
            if (s == null)
                return "<null>";
            s = s.Replace("\r", "");
            return s.Length <= 4000 ? s : s.Substring(0, 4000) + "…";
        }
    }

    public enum TestStatus { Pass, Fail, Known, Skip }

    public class TestEntry
    {
        public Type Type;
        public MethodInfo Method;
        public bool KnownIssue;
        public string KnownReason;
        public string Name;
    }

    public static class TestRunner
    {
        public static List<TestEntry> Discover ()
        {
            List<TestEntry> list = new List<TestEntry>();
            foreach (Type type in typeof(TestRunner).Assembly.GetTypes()) {
                if (!type.IsPublic || type.IsAbstract)
                    continue;
                foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)) {
                    if (m.GetParameters().Length != 0 || m.ReturnType != typeof(void))
                        continue;
                    TestAttribute t = m.GetCustomAttribute<TestAttribute>();
                    if (t == null)
                        continue;
                    KnownIssueAttribute k = m.GetCustomAttribute<KnownIssueAttribute>();
                    list.Add(new TestEntry {
                        Type = type,
                        Method = m,
                        KnownIssue = k != null,
                        KnownReason = k != null ? k.Reason : null,
                        Name = type.Name + "." + m.Name,
                    });
                }
            }

            // Детерминированный порядок: тип → метод → MetadataToken.
            list.Sort((a, b) => {
                int c = string.CompareOrdinal(a.Type.FullName, b.Type.FullName);
                if (c != 0)
                    return c;
                c = string.CompareOrdinal(a.Method.Name, b.Method.Name);
                if (c != 0)
                    return c;
                return a.Method.MetadataToken.CompareTo(b.Method.MetadataToken);
            });
            return list;
        }

        public static int Run (string filter, out int passed, out int failed, out int skipped)
        {
            passed = failed = skipped = 0;
            List<TestEntry> all = Discover();
            List<TestEntry> selected = string.IsNullOrEmpty(filter)
                ? all
                : all.Where(e => e.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            Console.WriteLine("RUN: " + selected.Count + " of " + all.Count + " tests" +
                (string.IsNullOrEmpty(filter) ? "" : " (filter=" + filter + ")"));

            foreach (TestEntry e in selected) {
                try {
                    object instance = Activator.CreateInstance(e.Type);
                    e.Method.Invoke(instance, null);
                    if (e.KnownIssue) {
                        skipped++;
                        Console.WriteLine("KNOWN-UNEXPECTED-PASS: " + e.Name + " — легаси-баг больше не воспроизводится: " + e.KnownReason);
                    } else {
                        passed++;
                        Console.WriteLine("PASS " + e.Name);
                    }
                } catch (Exception ex) {
                    Exception real = (ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException : ex;
                    if (real is SkipRequestException) {
                        skipped++;
                        Console.WriteLine("SKIP " + e.Name + " — " + real.Message);
                    } else if (e.KnownIssue) {
                        skipped++;
                        Console.WriteLine("KNOWN " + e.Name + " — " + e.KnownReason + " | " + FirstLine(real.Message));
                    } else {
                        failed++;
                        Console.WriteLine("FAIL " + e.Name + ": " + real.Message);
                        if (!(real is TestFailureException))
                            Console.WriteLine("      " + real.GetType().FullName + " @ " + FirstLine(real.StackTrace));
                    }
                }
            }

            Console.WriteLine("TOTAL: passed=" + passed + " failed=" + failed + " skipped=" + skipped);
            return failed == 0 ? 0 : 1;
        }

        private static string FirstLine (string s)
        {
            if (string.IsNullOrEmpty(s))
                return "<no message>";
            int i = s.IndexOf('\n');
            return i < 0 ? s : s.Substring(0, i);
        }
    }
}
