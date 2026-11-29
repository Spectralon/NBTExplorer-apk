// Проверка предпроцессорной семантики на рантайме: CanEditNode у Tag*ArrayDataNode
// должен быть true и в net8.0-flavor (WINDOWS), и в net8.0-android-flavor (ANDROID).
// Аргументы: <путь к NBTModel.dll flavor> <путь к Substrate.dll>
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

class Probe
{
    static int Main(string[] args)
    {
        string modelPath = Path.GetFullPath(args[0]);
        string substratePath = Path.GetFullPath(args[1]);

        var ctx = new AssemblyLoadContext("probe", true);
        ctx.Resolving += (c, an) =>
        {
            if (an.Name == "Substrate") return c.LoadFromAssemblyPath(substratePath);
            if (an.Name == "NBTModel") return c.LoadFromAssemblyPath(modelPath);
            return null;
        };

        var model = ctx.LoadFromAssemblyPath(modelPath);
        var subst = ctx.LoadFromAssemblyPath(substratePath);
        Console.WriteLine($"  file: {Path.GetFileName(Path.GetDirectoryName(modelPath))} -> {model.FullName}");

        var pairs = new (string Node, string Tag, Func<object> TagFactory)[]
        {
            ("NBTExplorer.Model.TagByteArrayDataNode",  "Substrate.Nbt.TagNodeByteArray",  () => new byte[0]),
            ("NBTExplorer.Model.TagIntArrayDataNode",    "Substrate.Nbt.TagNodeIntArray",   () => new int[0]),
            ("NBTExplorer.Model.TagShortArrayDataNode",  "Substrate.Nbt.TagNodeShortArray", () => new short[0]),
            ("NBTExplorer.Model.TagLongArrayDataNode",   "Substrate.Nbt.TagNodeLongArray",  () => new long[0]),
            ("NBTExplorer.Model.TagIntDataNode",         "Substrate.Nbt.TagNodeInt",        () => 0),
            ("NBTExplorer.Model.TagStringDataNode",      "Substrate.Nbt.TagNodeString",     () => "x"),
        };

        int fail = 0;
        foreach (var p in pairs)
        {
            var nodeType = model.GetType(p.Node, true);
            var tagType = subst.GetType(p.Tag, true);
            var ctor = nodeType.GetConstructors().First(c => c.GetParameters().Length == 1);
            var paramType = ctor.GetParameters()[0].ParameterType;
            object payload = p.TagFactory();
            object tag;
            if (paramType == tagType)
            {
                tag = Activator.CreateInstance(tagType, payload);
            }
            else
            {
                tag = payload; // уже готовый TagNode нужного типа
            }
            var node = ctor.Invoke(new[] { tag });
            bool canEdit = (bool)nodeType.GetProperty("CanEditNode").GetValue(node);
            Console.WriteLine($"  {p.Node.Replace("NBTExplorer.Model.", ""),-22} CanEditNode={canEdit}");
            if (!canEdit) fail++;
        }

        Console.WriteLine(fail == 0 ? "RESULT: OK (все CanEditNode == true)" : $"RESULT: FAIL, false-узлов: {fail}");
        return fail == 0 ? 0 : 1;
    }
}
