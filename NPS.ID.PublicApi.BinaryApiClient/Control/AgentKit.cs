using System.Reflection;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>Installs the embedded agent guide and its <c>docs/</c> topic files into the control folder.</summary>
public static class AgentKit
{
    /// <summary>Single files at the root of the control folder (embedded resource name = file name).</summary>
    public static readonly string[] RootFiles = ["bapi.sh", "README.md", "session_report.py", "extract_evidence.py"];

    /// <summary>Resource names starting with this are the topic files, installed as <c>docs/&lt;name&gt;</c>.</summary>
    public const string DocsPrefix = "docs/";

    /// <summary>Overwrites the kit in <paramref name="root"/>; a name <paramref name="open"/> cannot find is skipped.</summary>
    public static void Install(string root, IEnumerable<string> resourceNames, Func<string, Stream?> open)
    {
        var names = RootFiles.Concat(resourceNames.Where(n => n.StartsWith(DocsPrefix, StringComparison.Ordinal)));
        foreach (var name in names)
        {
            using var stream = open(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream);
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, reader.ReadToEnd().Replace("\r\n", "\n"));
        }
    }

    /// <summary>Installs from this assembly's embedded resources.</summary>
    public static void Install(string root)
    {
        var asm = Assembly.GetExecutingAssembly();
        Install(root, asm.GetManifestResourceNames(), asm.GetManifestResourceStream);
    }
}
