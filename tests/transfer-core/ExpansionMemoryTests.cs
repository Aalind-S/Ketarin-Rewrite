using System.Xml.Linq;

internal static class ExpansionMemoryTests
{
    internal static async Task Run()
    {
        var definitions = new XElement("Variables");
        void Define(string name, string text) => definitions.Add(new XElement("item",
            new XElement("key", new XElement("string", name)),
            new XElement("value", new XElement("UrlVariable", new XElement("VariableType", "Textual"),
                new XElement("TextualContent", text)))));
        Define("v0", "x");
        for (int i = 1; i <= 17; i++) Define($"v{i}", $"{{v{i-1}}}{{v{i-1}}}");
        Define("alias", "{v17}");
        Define("cycle", "{cycle}");
        var resolver = JobVariables.Cached(new XElement("ApplicationJob", definitions));
        await resolver.ExpandAsync("{v0}", default);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var result = await resolver.ExpandAsync("{alias}", default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        var saved = resolver.ResolvedValues();
        Console.WriteLine($"Expansion allocated {allocated} bytes for {result.Length} characters.");
        if (result != new string('x', 1 << 17) || saved["v16"] != new string('x', 1 << 16))
            throw new Exception("Nested expansion or cached intermediate changed.");
        resolver.FileDate = new DateTime(2024, 1, 2);
        if (await resolver.ExpandAsync("{v0}{unknown}{v1}", default, keepUnknown: true) != "x{unknown}xx"
            || await resolver.ExpandAsync("{v0}-{f:yyyy}-{v1}!", default) != "x-2024-xx!"
            || await resolver.ExpandAsync("{v0}{v1}{v0}", default) != "xxxx"
            || await resolver.ExpandAsync("{v0}{v1}", default, onlyVariable: "v0") != "x{v1}"
            || await resolver.ExpandAsync("a{v0:toupper}b", default) != "aXb")
            throw new Exception("Expansion lost literals, functions or skipped placeholders.");
        try { await resolver.ExpandAsync("{cycle}", default); throw new Exception("Cycle accepted."); }
        catch (InvalidDataException e) when (e.Message.Contains("Circular dependency")) { }
        if (allocated > 850000) throw new Exception("Nested expansion allocated extra full-size buffers.");
        if (!ReferenceEquals(result, saved["alias"]) || !ReferenceEquals(result, saved["v17"]))
            throw new Exception("Single-placeholder expansion copied its immutable value.");
    }
}
