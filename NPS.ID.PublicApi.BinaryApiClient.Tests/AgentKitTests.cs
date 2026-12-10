using System.Text;
using NPS.ID.PublicApi.BinaryApiClient.Control;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

/// <summary>D1: the agent kit installs README.md plus every embedded docs/ file. No assembly, no sockets.</summary>
public class AgentKitTests
{
    [Fact]
    public void Installs_root_files_and_docs_with_lf_endings()
    {
        var root = Path.Combine(Path.GetTempPath(), "agentkit-" + Guid.NewGuid().ToString("N"));
        try
        {
            string[] names = [.. AgentKit.RootFiles, "docs/commands.md", "docs/azure.md", "schema.proto"];
            AgentKit.Install(root, names, n => new MemoryStream(Encoding.UTF8.GetBytes($"{n}\r\nline")));
            foreach (var f in new[] { "README.md", "bapi.sh", "docs/commands.md", "docs/azure.md" })
                Assert.Equal($"{f}\nline", File.ReadAllText(Path.Combine(root, f)));
            Assert.False(File.Exists(Path.Combine(root, "schema.proto")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
