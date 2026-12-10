using Google.Protobuf;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>Which frames <c>Recording:CompactDeltas</c> drops the <c>frame</c> JSON from on disk.</summary>
public static class CompactRule
{
    /// <summary>
    /// Only incoming PMD / PMD2 deltas (payload with <c>is_snapshot</c> false). TRD frames are always recorded in full:
    /// order execution reports and private trades also have <c>is_snapshot</c>, and the id filters read their <c>frame</c>.
    /// </summary>
    public static bool Applies(string conn, string dir, IMessage frame) =>
        dir == "in" && conn is "PMD" or "PMD2" && IsDelta(frame);

    private static bool IsDelta(IMessage frame)
    {
        var oneof = frame.Descriptor.Oneofs.FirstOrDefault(o => o.Name == "payload");
        var field = oneof?.Accessor.GetCaseFieldDescriptor(frame);
        if (field?.Accessor.GetValue(frame) is not IMessage payload) return false;
        var snapshot = payload.Descriptor.FindFieldByName("is_snapshot");
        return snapshot is not null && !(bool)snapshot.Accessor.GetValue(payload);
    }
}
