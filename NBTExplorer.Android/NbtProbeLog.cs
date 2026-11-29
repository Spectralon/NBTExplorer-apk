using Android.Util;
using NBTExplorer.Model;

namespace NBTExplorer.Android
{
    // Машинночитаемый лог для смоук-тестов через `adb logcat -s NBTExplorer`.
    // Форматы строк зафиксированы задачей S6 и менять их нельзя:
    //   NBTE-OPEN <путь> node=<тип узла> rootChildren=<N>
    //   NBTE-REGION <путь> chunks=<N>
    //   NBTE-LIST <каталог> dirs=<N> files=<N>   (навигация браузера файлов)
    //   NBTE-FAIL <путь> error=<текст>           (негативные случаи, обязательных форматов не ломают)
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
    }
}
