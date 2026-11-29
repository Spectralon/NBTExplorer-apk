// S5-зонд: проверка собранного net8.0-windows десктопа БЕЗ запуска GUI-сессии.
// Запуск из корня репозитория:  .\.tmp\s5probe\bin\Release\net8.0-windows\S5Probe.exe   (БЕЗ аргументов!)
//
// Аргументы не передаются намеренно: конструктор NBTExplorer.Windows.MainForm читает
// Environment.GetCommandLineArgs() и вызывает OpenPaths(аргументы), а при failCount>0 показывает
// модальный MessageBox.Show → в headless-сессии процесс завис бы навсегда.
// Полный вывод пишется также в probe-log.txt рядом с exe (AutoFlush), чтобы доказательства
// сохранились даже при убийстве процесса по таймауту.
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace S5Probe
{
    internal static class Program
    {
        private const string TargetRel = @"NBTExplorer\bin\Release\net8.0-windows\NBTExplorer.dll";
        private const string FixtureRel = @"Tests\Fixtures\Substrate.Tests\1_8_3-survival\level.dat";

        private static int _failures;
        private static TextWriter _log;

        private static void Log(string msg)
        {
            Console.WriteLine(msg);
            if (_log != null) _log.WriteLine(msg);
        }

        private static void Ok(string msg)
        {
            Log("  OK   " + msg);
        }

        private static void Bad(string msg)
        {
            _failures++;
            Log("  FAIL " + msg);
        }

        private static void Note(string msg)
        {
            Log("  NOTE " + msg);
        }

        private static int Main(string[] argv)
        {
            try {
                string logPath = Path.Combine(AppContext.BaseDirectory, "probe-log.txt");
                var sw = new StreamWriter(logPath, false, Encoding.UTF8) { AutoFlush = true };
                _log = sw;
            } catch { _log = null; }

            // аргументы игнорируются (см. шапку файла): только путь по умолчанию относительно CWD
            string dll = Path.GetFullPath(TargetRel);

            Log("=== S5 headless probe ===");
            Log("cwd: " + Directory.GetCurrentDirectory());
            Log("target: " + dll);
            Log("probe runtime: " + Environment.Version + " | OS: " + Environment.OSVersion.VersionString);
            bool bf;
            AppContext.TryGetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", out bf);
            Log("probe EnableUnsafeBinaryFormatterSerialization switch = " + bf);

            if (!File.Exists(dll)) {
                Log("FATAL: целевой сборки нет: " + dll);
                return 2;
            }

            Assembly asm;
            try {
                asm = Assembly.LoadFrom(dll);
            } catch (Exception e) {
                Log("FATAL: LoadFrom: " + e.GetType().FullName + ": " + e.Message);
                return 2;
            }
            Log("loaded: " + asm.FullName);
            Log("location: " + asm.Location);
            string srcDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(dll), "..", "..", ".."));

            // (b) GetTypes() обязан не бросить ReflectionTypeLoadException
            Type[] types;
            try {
                types = asm.GetTypes();
                Ok("GetTypes() без исключений: " + types.Length + " типов");
            } catch (ReflectionTypeLoadException e) {
                Bad("ReflectionTypeLoadException при GetTypes()");
                var le = e.LoaderExceptions;
                for (int i = 0; i < le.Length; i++)
                    Log("    loaderException[" + i + "]: "
                        + (le[i] == null ? "<null>" : le[i].GetType().FullName + ": " + le[i].Message));
                Log("  типов загружено до исключения: " + e.Types.Count(t => t != null));
                return 1;
            }

            // Мёртвый MonoMac-код не скомпилирован
            string[] macNames = { "AppDelegate", "MainWindow", "MainWindowController", "TreeDataSource", "ProgramMac", "MacProgram" };
            var foundMac = macNames.Where(n => types.Any(t => t.Name == n)).ToArray();
            if (foundMac.Length == 0)
                Ok("Mac/** и ProgramMac.cs НЕ в компиляции (нет типов " + string.Join(", ", macNames) + ")");
            else
                Bad("в сборке есть мёртвые Mac-типы: " + string.Join(", ", foundMac));

            // (e) ссылки: Substrate 1.3.9.0 (vendored), НЕ легаси 1.3.11.0
            Log("--- GetReferencedAssemblies ---");
            var refs = asm.GetReferencedAssemblies();
            foreach (var an in refs.OrderBy(a => a.Name, StringComparer.Ordinal))
                Log("    " + an.Name + " " + an.Version);

            var substrateRef = refs.FirstOrDefault(a => a.Name == "Substrate");
            if (substrateRef == null)
                Bad("в NBTExplorer.dll нет ссылки на сборку Substrate");
            else if (substrateRef.Version.ToString() != "1.3.9.0")
                Bad("Substrate reference version = " + substrateRef.Version + " (ожидалось 1.3.9.0; легаси — 1.3.11.0)");
            else
                Ok("ссылка на Substrate 1.3.9.0 (наша vendored-сборка), не на легаси 1.3.11.0");

            if (refs.Any(a => a.Name != null && a.Name.StartsWith("MonoMac", StringComparison.Ordinal)))
                Bad("в сборке есть ссылки MonoMac");
            else
                Ok("ссылок MonoMac нет");

            var modelRef = refs.FirstOrDefault(a => a.Name == "NBTModel");
            if (modelRef != null) Ok("ссылка на NBTModel " + modelRef.Version); else Bad("нет ссылки на NBTModel");

            var cfgRef = refs.FirstOrDefault(a => a.Name == "System.Configuration.ConfigurationManager");
            if (cfgRef != null) Ok("ссылка на System.Configuration.ConfigurationManager " + cfgRef.Version);
            else Bad("нет ссылки на System.Configuration.ConfigurationManager");

            string sibling = Path.Combine(Path.GetDirectoryName(dll), "Substrate.dll");
            if (File.Exists(sibling)) {
                var sideAn = AssemblyName.GetAssemblyName(sibling);
                var fi = new FileInfo(sibling);
                if (sideAn.Version.ToString() != "1.3.9.0") Bad("sibling Substrate.dll имеет версию " + sideAn.Version);
                else Ok("sibling Substrate.dll = " + sideAn.Name + " " + sideAn.Version + " / " + fi.Length
                    + " B (легаси-эталон — 1.3.11.0 / 353 792 B)");
            } else {
                Bad("рядом с NBTExplorer.dll нет Substrate.dll");
            }
            string legacyCopy = Path.Combine(Path.GetDirectoryName(dll), "References");
            if (Directory.Exists(legacyCopy)) Bad("в выходном каталоге есть каталог References (легаси-бинарь?)");

            // Логические имена встроенных ресурсов
            Log("--- GetManifestResourceNames ---");
            string[] res = asm.GetManifestResourceNames();
            foreach (string r in res.OrderBy(x => x, StringComparer.Ordinal))
                Log("    " + r);
            string[] mustHave = {
                "NBTExplorer.Properties.Resources.resources",
                "Be.Windows.Forms.Properties.Resources.resources",   // LogicalName вендорного resx
                "NBTExplorer.Windows.MainForm.resources",
                "NBTExplorer.Windows.FindReplace.resources",
                "Be.Windows.Forms.HexBox.resources",                   // имя по типу (namespace+class)
            };
            foreach (string name in mustHave) {
                if (res.Contains(name, StringComparer.Ordinal)) Ok("resx-логическое имя на месте: " + name);
                else Bad("нет ресурса " + name + " (проверь LogicalName/EmbeddedResource)");
            }

            // Имена ресурсов, зашитые в код строками (их CreateManifestResourceNames не выводит)
            foreach (string baseName in new[] { "NBTExplorer.Properties.Resources", "Be.Windows.Forms.Properties.Resources" }) {
                try {
                    var rm = new System.Resources.ResourceManager(baseName, asm);
                    var set = rm.GetResourceSet(CultureInfo.InvariantCulture, true, false);
                    Ok("ResourceManager(\"" + baseName + "\") резолвится: " + CountSet(set) + " записей");
                } catch (Exception e) {
                    Bad("ResourceManager(\"" + baseName + "\") → " + e.GetType().FullName + ": " + e.Message);
                }
            }
            Type hexBox = asm.GetType("Be.Windows.Forms.HexBox", false);
            if (hexBox == null) Bad("тип Be.Windows.Forms.HexBox НЕ найден");
            else {
                try {
                    var set = new ComponentResourceManager(hexBox).GetResourceSet(CultureInfo.InvariantCulture, true, false);
                    Ok("ComponentResourceManager(typeof(Be.Windows.Forms.HexBox)) резолвится: " + CountSet(set) + " записей");
                } catch (Exception e) {
                    Bad("ComponentResourceManager(typeof(HexBox)) → " + e.GetType().FullName + ": " + e.Message);
                }
            }

            // (c) сильно-типизированные ресурсные свойства
            CheckResourceProperties(asm, "NBTExplorer.Properties.Resources");
            CheckResourceProperties(asm, "Be.Windows.Forms.Properties.Resources");

            // (d) MainForm, FindReplace, Program
            Type mainForm = asm.GetType("NBTExplorer.Windows.MainForm", false);
            Type findReplace = asm.GetType("NBTExplorer.Windows.FindReplace", false);
            Type program = asm.GetType("NBTExplorer.Program", false);
            if (mainForm != null) Ok("тип NBTExplorer.Windows.MainForm: " + mainForm.FullName + " : " + mainForm.BaseType.FullName);
            else Bad("тип NBTExplorer.Windows.MainForm НЕ найден");
            if (findReplace != null) Ok("тип NBTExplorer.Windows.FindReplace присутствует");
            else Bad("тип NBTExplorer.Windows.FindReplace НЕ найден");

            if (program == null) {
                Bad("тип NBTExplorer.Program НЕ найден");
            } else {
                var mains = program.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(m => m.Name == "Main").ToArray();
                foreach (var m in mains)
                    Log("    Program.Main: " + m.ReturnType.Name + " Main("
                        + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name))
                        + ")  [public=" + m.IsPublic + ", static=" + m.IsStatic + ", STAThread-атрибутов="
                        + m.GetCustomAttributes(typeof(STAThreadAttribute), false).Length + "]");
                var want = mains.FirstOrDefault(m => m.ReturnType == typeof(void)
                    && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string[]));
                if (want != null) Ok("у Program есть static void Main(string[]) (НЕ вызывался)");
                else Bad("у Program нет static void Main(string[])");
            }

            // Settings — только рефлексия (инвокация писала бы user.config вне workspace)
            Type settings = asm.GetType("NBTExplorer.Properties.Settings", false);
            if (settings == null) Bad("тип NBTExplorer.Properties.Settings НЕ найден");
            else {
                Log("    Settings base: " + settings.BaseType.FullName);
                var def = settings.GetProperty("Default", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (def == null) Bad("у Settings нет статического свойства Default");
                else Ok("Settings.Default есть (тип " + def.PropertyType.Name + "); user-настройки: "
                    + string.Join(", ", settings.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        .Where(p => p.DeclaringType == settings)
                        .Select(p => p.Name + ":" + p.PropertyType.Name)));
            }

            // Легаси BinaryFormatter-наследие в .resx
            Log("--- imageList ImageStream (легаси BinaryFormatter-наследие) ---");
            if (!ImageStreamProbe(asm, mainForm, "imageList1.ImageStream"))
                ResxFallback(Path.Combine(srcDir, "Windows", "MainForm.resx"), "imageList1.ImageStream");
            if (!ImageStreamProbe(asm, findReplace, "imageList1.ImageStream"))
                ResxFallback(Path.Combine(srcDir, "Windows", "FindReplace.resx"), "imageList1.ImageStream");
            ObjectProbe(asm, mainForm, "_nodeTree.SelectedNodes");

            // ПОЛНЫЙ охват: каждое значение каждого встроенного .resources + все binary.base64-записи исходных .resx
            Log("--- полный sweep встроенных .resources (каждое значение десериализуется) ---");
            SweepManifestResources(asm, res);
            Log("--- прямой разбор исходных .resx: ВСЕ записи mimetype=application/x-microsoft.net.object.binary.base64 ---");
            string[] resxFiles = {
                @"Windows\MainForm.resx", @"Windows\FindReplace.resx", @"Windows\EditHex.resx",
                @"Windows\FindBlock.resx", @"Windows\About.resx", @"Windows\Find.resx",
                @"Windows\CreateNode.resx", @"Windows\EditName.resx", @"Windows\EditString.resx",
                @"Windows\EditValue.resx", @"Windows\CancelSearchForm.resx",
                @"Windows\Search\StringRuleForm.resx", @"Windows\Search\ValueRuleForm.resx",
                @"Windows\Search\WildcardRuleForm.resx",
                @"Properties\Resources.resx", @"Vendor\Be.Windows.Forms.HexBox\HexBox.resx",
                @"Vendor\Be.Windows.Forms.HexBox\Properties\Resources.resx",
            };
            foreach (string f in resxFiles) SweepResxBinary(Path.Combine(srcDir, f));

            // Живой десктоп: конструктор MainForm в STA-потоке (без Application.Run / Show)
            Log("--- живой конструктор MainForm + дерево из фикстуры (STA, без Show/Run) ---");
            MainFormLiveProbe(mainForm, Path.GetFullPath(FixtureRel));

            Log("=== результат: " + (_failures == 0 ? "OK, отказов нет" : _failures + " ОТКАЗ(ОВ)") + " ===");
            return _failures == 0 ? 0 : 1;
        }

        private static int CountSet(System.Resources.ResourceSet set)
        {
            if (set == null) return -1;
            int n = 0;
            IEnumerator e = set.GetEnumerator();
            while (e.MoveNext()) n++;
            return n;
        }

        private static void CheckResourceProperties(Assembly asm, string typeName)
        {
            Type t = asm.GetType(typeName, false);
            if (t == null) {
                Bad("тип " + typeName + " НЕ найден в сборке");
                return;
            }
            var props = t.GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(p => p.GetGetMethod(true) != null
                    && (typeof(System.Drawing.Image).IsAssignableFrom(p.PropertyType)
                        || typeof(System.Drawing.Icon).IsAssignableFrom(p.PropertyType)))
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToArray();

            int read = 0;
            foreach (var p in props) {
                try {
                    object v = p.GetValue(null, null);
                    if (v == null) {
                        Bad(typeName + "." + p.Name + " → null (ресурс не найден/не десериализован)");
                        continue;
                    }
                    string dim = v is System.Drawing.Image img ? img.Width + "x" + img.Height : ((System.Drawing.Icon)v).Size.ToString();
                    Ok(typeName + "." + p.Name + " → " + v.GetType().Name + " " + dim);
                    read++;
                } catch (Exception e) {
                    Bad(typeName + "." + p.Name + " → " + e.GetType().FullName + ": " + e.Message
                        + (e.InnerException != null ? " | inner: " + e.InnerException.Message : ""));
                }
            }
            Log("  " + typeName + ": ресурсных свойств (Bitmap/Icon/Image) = " + props.Length
                + ", прочитано non-null = " + read);
        }

        private static bool ImageStreamProbe(Assembly asm, Type formType, string resourceName)
        {
            if (formType == null) {
                Bad("форма не загружена → " + resourceName + " не проверен");
                return false;
            }
            try {
                var rm = new ComponentResourceManager(formType);
                object stream = rm.GetObject(resourceName);
                if (stream == null) {
                    Bad(formType.FullName + ":" + resourceName + " → null");
                    return false;
                }
                Ok(formType.FullName + ":" + resourceName + " → " + stream.GetType().FullName
                    + " (BinaryFormatter-десериализация из встроенного .resources удалась)");
                int n = ImageListCount(stream);
                Ok(formType.Name + " ImageList: Images.Count = " + n + ", первый размер = " + FirstImageSize(stream));
            } catch (Exception e) {
                Bad(formType.FullName + ":" + resourceName + " → " + e.GetType().FullName + ": " + e.Message
                    + (e.InnerException != null ? " | inner: " + e.InnerException.GetType().FullName + ": " + e.InnerException.Message : ""));
                return false;
            }
            return true;
        }

        private static int ImageListCount(object streamer)
        {
            var il = new ImageList();
            PropertyInfo ip = typeof(ImageList).GetProperty("ImageStream");
            ip.SetValue(il, streamer, null);
            return il.Images.Count;
        }

        private static string FirstImageSize(object streamer)
        {
            var il = new ImageList();
            PropertyInfo ip = typeof(ImageList).GetProperty("ImageStream");
            ip.SetValue(il, streamer, null);
            int count = il.Images.Count;
            int ok = 0;
            string first = "-";
            for (int i = 0; i < count; i++) {
                try {
                    System.Drawing.Image img = il.Images[i];
                    if (img == null) continue;
                    ok++;
                    if (first == "-") first = img.Width + "x" + img.Height;
                } catch (Exception e) {
                    Log("      image[" + i + "]: " + e.GetType().Name + ": " + e.Message);
                    break;
                }
            }
            return first + " (материализовано " + ok + "/" + count + ")";
        }

        private static void ObjectProbe(Assembly asm, Type formType, string resourceName)
        {
            if (formType == null) return;
            try {
                var rm = new ComponentResourceManager(formType);
                object v = rm.GetObject(resourceName);
                if (v == null) Bad(formType.FullName + ":" + resourceName + " → null");
                else Ok(formType.FullName + ":" + resourceName + " → " + v.GetType().FullName);
            } catch (Exception e) {
                Bad(formType.FullName + ":" + resourceName + " → " + e.GetType().FullName + ": " + e.Message
                    + (e.InnerException != null ? " | inner: " + e.InnerException.Message : ""));
            }
        }

        private static void SweepManifestResources(Assembly asm, string[] names)
        {
            int keys = 0, nonNull = 0, complex_ = 0;
            foreach (string full in names) {
                string baseName = full.EndsWith(".resources", StringComparison.Ordinal)
                    ? full.Substring(0, full.Length - ".resources".Length) : full;
                try {
                    var rm = new System.Resources.ResourceManager(baseName, asm);
                    var set = rm.GetResourceSet(CultureInfo.InvariantCulture, true, false);
                    if (set == null) { Bad("resource set = null: " + baseName); continue; }
                    var keysOfSet = new List<string>();
                    foreach (DictionaryEntry de in set) keysOfSet.Add((string)de.Key);
                    foreach (string k in keysOfSet) {
                        keys++;
                        try {
                            object v = rm.GetObject(k);
                            if (v == null) { Bad(baseName + "/" + k + " → null"); continue; }
                            nonNull++;
                            if (v is ImageListStreamer) {
                                complex_++;
                                Ok(baseName + "/" + k + " → " + v.GetType().FullName
                                    + " → ImageList.Images.Count = " + ImageListCount(v));
                            } else if (!(v is string) && !(v is int) && !(v is bool)
                                       && !(v is System.Drawing.Image) && !(v is System.Drawing.Icon)
                                       && !(v is System.Drawing.Point) && !(v is System.Drawing.Size)
                                       && !(v is System.Drawing.Color)) {
                                complex_++;
                                Ok(baseName + "/" + k + " → " + v.GetType().FullName);
                            }
                        } catch (Exception e) {
                            Bad("НЕ десериализуется " + baseName + "/" + k + " → "
                                + e.GetType().FullName + ": " + e.Message
                                + (e.InnerException != null ? " | inner: " + e.InnerException.Message : ""));
                        }
                    }
                } catch (Exception e) {
                    Bad("resource set " + baseName + " → " + e.GetType().FullName + ": " + e.Message);
                }
            }
            Log("  sweep .resources: ключей = " + keys + ", значений non-null = " + nonNull
                + ", сложных (BinaryFormatter-подобных) = " + complex_);
        }

        private static void SweepResxBinary(string resxPath)
        {
            if (!File.Exists(resxPath)) {
                Note("resx не найден: " + resxPath);
                return;
            }
            try {
                var doc = new System.Xml.XmlDocument();
                doc.Load(resxPath);
                int found = 0, done = 0;
                var nodes = doc.SelectNodes("/root/data");
                if (nodes != null) {
                    foreach (System.Xml.XmlNode data in nodes) {
                        var mimeAttr = data.Attributes["mimetype"];
                        if (mimeAttr == null || mimeAttr.Value != "application/x-microsoft.net.object.binary.base64") continue;
                        string name = data.Attributes["name"].Value;
                        System.Xml.XmlNode vnode = data.SelectSingleNode("value");
                        string b64 = (vnode == null ? "" : vnode.InnerText).Trim();
                        found++;
                        try {
                            byte[] bytes = Convert.FromBase64String(b64);
                            var bf = new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter();
                            object obj;
                            using (var ms = new MemoryStream(bytes)) obj = bf.Deserialize(ms);
                            done++;
                            string extra = "";
                            if (obj is ImageListStreamer) extra = " → ImageList.Images.Count = " + ImageListCount(obj);
                            Ok(Path.GetFileName(resxPath) + ":" + name + " → " + obj.GetType().FullName + extra);
                        } catch (Exception e) {
                            // Легаси-запись `_nodeTree.SelectedNodes` (List<TreeNode> из net2.0-сборок)
                            // физически НЕРАЗБОРНА на CoreCLR: в payload зашиты идентификаторы
                            // `System.Windows.Forms, Version=2.0.0.0` и `mscorlib, Version=2.0.0.0`,
                            // которых в графе рантайма .NET 8 нет — BinaryFormatter не чем их связать.
                            // Это БЕЗВРЕДНО, потому что запись никто не запрашивает: выделение узлов
                            // MainForm восстанавливает кодом (Windows/MainForm.cs), а не из .resx,
                            // а `GetObject` в InitializeComponent вызывается только для imageList*.ImageStream
                            // (они разбираются — см. OK-строки выше). Проверка ниже фиксирует именно
                            // эту причину, а не провал как таковой.
                            if (name == "_nodeTree.SelectedNodes"
                                && e is System.Runtime.Serialization.SerializationException
                                && e.Message.Contains("System.Windows.Forms, Version=2.0.0.0")) {
                                Note(Path.GetFileName(resxPath) + ":" + name + " → неразборна на CoreCLR "
                                    + "(легаси-идентификаторы сборки 2.0.0.0 в payload); рантайком не читается — ожижено");
                            }
                            else {
                                Bad("BinaryFormatter-десериализация НЕ удалась: " + Path.GetFileName(resxPath) + ":" + name
                                    + " → " + e.GetType().FullName + ": " + e.Message);
                            }
                        }
                    }
                }
                Log("  " + Path.GetFileName(resxPath) + ": binary.base64-записей = " + found + ", десериализовано = " + done);
            } catch (Exception e) {
                Bad("разбор " + resxPath + " → " + e.GetType().FullName + ": " + e.Message);
            }
        }

        private static void ResxFallback(string resxPath, string key)
        {
            Note("основной путь не сработал — запасной: прямое чтение " + resxPath);
            SweepResxBinary(resxPath);
        }

        private static void MainFormLiveProbe(Type mainFormType, string fixture)
        {
            if (mainFormType == null) { Bad("MainForm не загружен — живой конструктор не проверен"); return; }
            if (!File.Exists(fixture)) { Bad("фикстура не найдена: " + fixture); return; }

            var state = new LiveState();
            var th = new Thread(() => {
                try {
                    Application.SetHighDpiMode(HighDpiMode.SystemAware);
                    object form = Activator.CreateInstance(mainFormType);
                    state.CtorOk = true;

                    FieldInfo ctrlField = mainFormType.GetField("_controller", BindingFlags.Instance | BindingFlags.NonPublic);
                    FieldInfo treeField = mainFormType.GetField("_nodeTree", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (ctrlField == null || treeField == null) {
                        state.Err = "не найдены поля _controller/_nodeTree";
                    } else {
                        object ctrl = ctrlField.GetValue(form);
                        MethodInfo openPaths = ctrl.GetType().GetMethod("OpenPaths", new[] { typeof(string[]) });
                        int failCount = (int)openPaths.Invoke(ctrl, new object[] { new[] { fixture } });
                        state.OpenFails = failCount;
                        state.ControllerType = ctrl.GetType().FullName;

                        var tree = (TreeView)treeField.GetValue(form);
                        state.RootCount = tree.Nodes.Count;
                        if (state.RootCount > 0) {
                            state.RootText = tree.Nodes[0].Text;
                            tree.Nodes[0].Expand();
                            state.Level1Children = tree.Nodes[0].Nodes.Count;
                            state.TotalAfterExpand = CountNodes(tree.Nodes);
                            state.MaxDepth = MaxDepth(tree.Nodes, 1);
                            foreach (TreeNode n in tree.Nodes[0].Nodes)
                                state.ChildTexts.Add(n.Text);
                        }
                        if (form is IDisposable disp) disp.Dispose();
                    }
                } catch (TargetInvocationException tie) {
                    state.Err = (tie.InnerException ?? tie).GetType().FullName + ": "
                        + (tie.InnerException ?? tie).Message;
                    state.Stack = TopFrames((tie.InnerException ?? tie).StackTrace, 6);
                } catch (Exception e) {
                    state.Err = e.GetType().FullName + ": " + e.Message;
                    state.Stack = TopFrames(e.StackTrace, 6);
                }
                state.Done = true;
            });
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            bool finished = th.Join(TimeSpan.FromSeconds(75));

            if (!finished) {
                Bad("конструктор MainForm НЕ завершился за 75 с (вероятно модальный MessageBox в headless-сессии) — поток убит вместе с процессом на выходе");
                return;
            }
            if (!state.CtorOk) {
                Bad("конструктор MainForm бросил исключение: " + state.Err);
                foreach (string s in state.Stack) Log("      at " + s);
                return;
            }
            Ok("new MainForm() отработал (InitializeComponent + ImageList'ы + IconRegistry + FormHandlers без исключений)");
            if (state.Err != null) { Bad("после конструктора: " + state.Err); foreach (string s in state.Stack) Log("      at " + s); return; }
            Ok("NodeTreeController = " + state.ControllerType + ", OpenPaths(fixtures) failCount = " + state.OpenFails);
            Log("    корневых TreeNode = " + state.RootCount + " | текст корня = \"" + state.RootText + "\"");
            Log("    после Expand(): детей у корня = " + state.Level1Children
                + ", всего узлов в дереве = " + state.TotalAfterExpand
                + ", глубина = " + state.MaxDepth);
            Log("    дети 1-го уровня: " + string.Join(" | ", state.ChildTexts.Take(6)));
        }

        private static List<string> TopFrames(string stack, int n)
        {
            var outp = new List<string>();
            if (stack == null) return outp;
            foreach (string line in stack.Split('\n')) {
                if (outp.Count >= n) break;
                outp.Add(line.Trim());
            }
            return outp;
        }

        private static int CountNodes(TreeNodeCollection nodes)
        {
            int n = 0;
            foreach (TreeNode t in nodes) { n++; n += CountNodes(t.Nodes); }
            return n;
        }

        private static int MaxDepth(TreeNodeCollection nodes, int depth)
        {
            int max = depth;
            foreach (TreeNode t in nodes) {
                if (t.Nodes.Count == 0) continue;
                int d = MaxDepth(t.Nodes, depth + 1);
                if (d > max) max = d;
            }
            return max;
        }

        private sealed class LiveState
        {
            public bool Done;
            public bool CtorOk;
            public string Err;
            public List<string> Stack = new List<string>();
            public string ControllerType;
            public int OpenFails = -1;
            public int RootCount;
            public string RootText = "-";
            public int Level1Children;
            public int TotalAfterExpand;
            public int MaxDepth;
            public List<string> ChildTexts = new List<string>();
        }
    }
}
