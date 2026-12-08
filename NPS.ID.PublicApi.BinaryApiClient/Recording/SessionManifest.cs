using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>
/// Writes <c>session.json</c> (run metadata, redacted settings) and <c>schema/</c> (the exact protobuf schema compiled
/// into this binary: <c>.proto</c> sources plus a <c>schema.pb</c> FileDescriptorSet usable with
/// <c>protoc --decode</c> / other tooling to decode the <c>raw</c> field of recorded frames).
/// </summary>
public static class SessionManifest
{
    public static void Write(FrameRecorder recorder, BinaryApiSettings settings)
    {
        if (recorder.SessionDirectory is null) return;

        FileDescriptor[] files =
        [
            NPS.Intraday.Edge.PMD.V2.ServerFrame.Descriptor.File,
            NPS.Intraday.Edge.Trading.V2.ServerFrame.Descriptor.File,
        ];

        var set = new FileDescriptorSet();
        foreach (var f in files) set.File.Add(FileDescriptorProto.Parser.ParseFrom(f.SerializedData));
        recorder.WriteSessionFile(Path.Combine("schema", "schema.pb"), set.ToByteArray());

        var assembly = Assembly.GetExecutingAssembly();
        var protoSources = new List<object>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".proto")))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            recorder.WriteSessionFile(Path.Combine("schema", resource), bytes);
            protoSources.Add(new { file = resource, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) });
        }

        var manifest = new
        {
            startedAt = DateTime.UtcNow,
            tool = new
            {
                version = assembly.GetName().Version?.ToString(),
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                protobuf = typeof(IMessage).Assembly.GetName().Version?.ToString(),
            },
            settings = new
            {
                settings.Environment,
                pmd = settings.Pmd,
                trading = settings.Trading,
                settings.SsoUrl,
                username = settings.Recording.Redact ? Redactor.UsernamePlaceholder : settings.Username,
                settings.ClientId,
                password = "<redacted>",
                clientSecret = "<redacted>",
                settings.Recording,
                settings.Control,
                settings.Guards,
                stomp = settings.Stomp,
            },
            schema = new
            {
                packages = files.Select(f => new { file = f.Name, package = f.Package, messages = f.MessageTypes.Count, enums = f.EnumTypes.Count }),
                sources = protoSources,
            },
            files = new
            {
                pattern = settings.Recording.RotateMinutes > 0
                    ? "<conn>-NNNN.ndjson[.gz] per connection (pmd, trd, pmd2, stomp), one segment per rotation"
                    : "<conn>.ndjson per connection (pmd, trd, pmd2, stomp)",
                console = "console.log",
                schema = "schema/",
                exports = "exports/ (export-replay)",
            },
        };

        recorder.WriteSessionFile("session.json",
            JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }
}
