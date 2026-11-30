using System.Collections.Generic;

namespace Android.Util
{
    // Заглушка фреймворковой привязки (тот же приём, что у `scripts\verify\s7probe\Stub.cs`):
    // production-код `NBTExplorer.Android\NbtProbeLog.cs` вызывает `Android.Util.Log.Info`, а в
    // net8.0-консоли Mono.Android нет — тип подставляем сами.
    //
    // В отличие от s7probe, здесь вывод ЕЩЁ и перехватывается: зонд вызывает настоящие печататели
    // `NbtProbeLog.Edit/Create/Saved/…` и сверяет перехваченную строку с буквальным форматом и
    // регэкспом. Так проверяется ТОТ ЖЕ код, который печатает logcat на устройстве, а не копия
    // форматов внутри зонда (ловушка «проверяется копия, а не оригинал» — report.md §6).
    public static class Log
    {
        private static readonly List<string> _lines = new List<string> ();
        private static readonly List<string> _tags = new List<string> ();

        public static int Info (string tag, string message)
        {
            _tags.Add (tag);
            _lines.Add (message);

            return 0;
        }

        public static void Clear ()
        {
            _lines.Clear ();
            _tags.Clear ();
        }

        // Последняя напечатанная строка (null, если после Clear ничего не печатали).
        public static string Last ()
        {
            return (_lines.Count == 0) ? null : _lines[_lines.Count - 1];
        }

        public static string LastTag ()
        {
            return (_tags.Count == 0) ? null : _tags[_tags.Count - 1];
        }

        // Снимок ВСЕХ перехваченных строк КОПИЕЙ: последовательности вида `replaceall` печатают по
        // строке на каждый шаг, поэтому проверять надо весь диапазон, а не `Last ()` (и чтобы
        // последующий `Clear ()` не стёр уже снятые данные).
        public static List<string> Snapshot ()
        {
            return new List<string> (_lines);
        }

        public static int Count
        {
            get { return _lines.Count; }
        }
    }
}
