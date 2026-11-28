using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace IconExtract
{
    /// <summary>
    /// Извлекает слоты легаси `imageList1` в PNG-файлы Android-ресурсов, сохраняя номер слота
    /// в имени файла. Источник изображений — СКОМПИЛИРОВАННЫЕ ресурсы собранной десктопной
    /// сборки (`NBTExplorer\bin\&lt;cfg&gt;\net8.0-windows\NBTExplorer.dll`): легаси `.resx` хранит
    /// `imageList1.ImageStream` как BinaryFormatter-объект с типом
    /// `System.Windows.Forms, Version=2.0.0.0`, поэтому чтение исходного `.resx` на .NET 8
    /// требовало бы переназначения версии сборки, а скомпилированный `.resources` резолвится
    /// на WinForms 8 — тот же путь, что у рабочего десктопа (report.md §6).
    /// Имена слотов берутся из `*.Designer.cs` форм: у `ImageList.ImageCollection` публичного
    /// геттера имени нет, только сеттер `SetKeyName(int, string)` (в исходниках дизайнера
    /// буквально `Images.SetKeyName(0, "document-attribute-b.png")`; регэксп терпим к обоим написаниям).
    /// Карта слотов десктопа — report.md §3; счётчики подтверждены зондом S5 (§4): tree=18, rule=22.
    /// </summary>
    internal static class Program
    {
        private const string TreeTypeName = "NBTExplorer.Windows.MainForm";
        private const string RuleTypeName = "NBTExplorer.Windows.FindReplace";

        private static int Main (string[] args)
        {
            string repo = FindRepoRoot();
            if (repo == null) {
                Console.Error.WriteLine("НЕ НАЙДЕН корень репозитория (нет *.sln выше текущего каталога): " + Directory.GetCurrentDirectory());
                return 2;
            }

            string configuration = args.Length > 0 ? args[0] : "Release";
            string dstDir = args.Length > 1
                ? Path.GetFullPath(args[1])
                : Path.Combine(repo, @"NBTExplorer.Android\Resources\drawable");

            string desktopDir = Path.Combine(repo, string.Format(CultureInfo.InvariantCulture, @"NBTExplorer\bin\{0}\net8.0-windows", configuration));
            string desktopDll = Path.Combine(desktopDir, "NBTExplorer.dll");
            string designerDir = Path.Combine(repo, @"NBTExplorer\Windows");

            Console.WriteLine("repo        = " + repo);
            Console.WriteLine("config      = " + configuration);
            Console.WriteLine("desktop dll = " + desktopDll);
            Console.WriteLine("dst         = " + dstDir);

            if (!File.Exists(desktopDll)) {
                Console.Error.WriteLine("Десктоп не собран. Сначала: dotnet build NBTExplorer.sln -c " + configuration + " -m:1 -nr:false");
                return 2;
            }

            Directory.CreateDirectory(dstDir);

            Assembly assembly;
            try {
                assembly = Assembly.LoadFrom(desktopDll);
            } catch (Exception e) {
                Console.Error.WriteLine("Не удалось загрузить " + desktopDll + ": " + e.GetType().FullName + ": " + e.Message);
                return 2;
            }
            Console.WriteLine("assembly    = " + assembly.FullName);

            var manifest = new StringBuilder();
            int saved = 0;
            int failures = 0;

            saved += ExtractFrom(assembly, TreeTypeName, "tree", dstDir, manifest, ref failures, 18,
                LoadNamesFromDesigner(Path.Combine(designerDir, "MainForm.Designer.cs")));
            saved += ExtractFrom(assembly, RuleTypeName, "rule", dstDir, manifest, ref failures, 22,
                LoadNamesFromDesigner(Path.Combine(designerDir, "FindReplace.Designer.cs")));

            string manifestPath = Path.Combine(repo, @"dist\icons\manifest.tsv");
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(manifestPath));
                File.WriteAllText(manifestPath, "prefix\tslot\tresx_image_name\tgeometry\tbytes\tandroid_resource\n" + manifest, new UTF8Encoding(false));
                Console.WriteLine();
                Console.WriteLine("манифест: " + manifestPath);
            } catch (Exception e) {
                Console.Error.WriteLine("манифест не записан: " + e.GetType().Name + ": " + e.Message);
            }

            Console.WriteLine();
            Console.WriteLine("ИТОГО сохранено PNG: " + saved + "; отказов: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static Dictionary<int, string> LoadNamesFromDesigner (string designerPath)
        {
            var map = new Dictionary<int, string>();
            if (!File.Exists(designerPath)) {
                Console.Error.WriteLine("  нет Designer.cs для имён слотов: " + designerPath);
                return map;
            }
            foreach (Match match in Regex.Matches(File.ReadAllText(designerPath), "Set(?:KeyName|Name)\\((\\d+), \"([^\"]+)\"\\)")) {
                map[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)] = match.Groups[2].Value;
            }
            Console.WriteLine("  имена слотов из " + Path.GetFileName(designerPath) + ": " + map.Count);
            return map;
        }

        private static int ExtractFrom (Assembly assembly, string typeName, string prefix, string dstDir,
            StringBuilder manifest, ref int failures, int expectedCount, Dictionary<int, string> names)
        {
            Console.WriteLine();
            Console.WriteLine("== " + prefix + ": " + typeName);

            Type formType = assembly.GetType(typeName, throwOnError: false);
            if (formType == null) {
                Console.Error.WriteLine("  тип не найден в сборке: " + typeName);
                failures++;
                return 0;
            }

            var manager = new System.ComponentModel.ComponentResourceManager(formType);
            object streamerObject;
            try {
                streamerObject = manager.GetObject("imageList1.ImageStream");
            } catch (Exception e) {
                Console.Error.WriteLine("  imageList1.ImageStream не десериализуется: " + e.GetType().FullName + ": " + e.Message);
                Console.Error.WriteLine("  (проверь EnableUnsafeBinaryFormatterSerialization=true и в этом проекте, и в десктопе — report.md §6)");
                failures++;
                return 0;
            }

            var streamer = streamerObject as System.Windows.Forms.ImageListStreamer;
            if (streamer == null) {
                Console.Error.WriteLine("  тип значения: " + (streamerObject == null ? "null" : streamerObject.GetType().FullName) + ", ожидался ImageListStreamer");
                failures++;
                return 0;
            }
            Console.WriteLine("  " + streamer.GetType().FullName + "  (ресурс формы " + formType.FullName + ")");

            int saved = 0;
            using (var images = new System.Windows.Forms.ImageList()) {
                images.ImageStream = streamer;
                Console.WriteLine("  TransparentColor=" + images.TransparentColor + "  ColorDepth=" + images.ColorDepth + "  Images.Count=" + images.Images.Count);
                if (images.Images.Count != expectedCount)
                    Console.Error.WriteLine("  ВНИМАНИЕ: ожидалось " + expectedCount + " (данные зонда S5, report.md §4), факт " + images.Images.Count);

                for (int i = 0; i < images.Images.Count; i++) {
                    Image image = images.Images[i];

                    string originalName;
                    names.TryGetValue(i, out originalName);
                    if (string.IsNullOrEmpty(originalName))
                        originalName = "image" + i.ToString(CultureInfo.InvariantCulture);

                    string fileName = prefix + "_" + i.ToString("00", CultureInfo.InvariantCulture) + "_" + Sanitize(Path.GetFileNameWithoutExtension(originalName)) + ".png";
                    string target = Path.Combine(dstDir, fileName);

                    try {
                        using (var bitmap = new Bitmap(image)) {
                            bitmap.Save(target, ImageFormat.Png);
                        }
                        long size = new FileInfo(target).Length;
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  [{0:00}] {1,-34} {2}x{3}  {4,7} B  -> {5}", i, originalName, image.Width, image.Height, size, fileName));
                        manifest.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0}\t{1}\t{2}\t{3}x{4}\t{5}\t{6}", prefix, i, originalName, image.Width, image.Height, size, fileName));
                        saved++;
                    } catch (Exception e) {
                        Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture, "  [{0:00}] не сохранился {1}: {2}: {3}", i, originalName, e.GetType().Name, e.Message));
                        failures++;
                    }
                }
            }
            return saved;
        }

        /// <summary>Имя ресурса Android: только [a-z0-9_], начинается с буквы.</summary>
        private static string Sanitize (string name)
        {
            var builder = new StringBuilder(name.Length + 4);
            foreach (char c in name.ToLowerInvariant()) {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')
                    builder.Append(c);
                else
                    builder.Append('_');
            }
            string result = builder.ToString().Trim('_');
            if (result.Length == 0)
                return "image";
            if (result[0] >= '0' && result[0] <= '9')
                result = "i" + result;
            return result;
        }

        private static string FindRepoRoot ()
        {
            DirectoryInfo dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (dir != null) {
                foreach (FileInfo file in dir.GetFiles("*.sln"))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
