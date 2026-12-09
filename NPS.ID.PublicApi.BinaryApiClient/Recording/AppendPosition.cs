namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>Pure rule for an append that failed with "append position condition not met".</summary>
public static class AppendPosition
{
    /// <summary>
    /// After an append timed out, the server may still have committed it. With the blob now at
    /// <paramref name="actualLength"/>: true = our data is already there (treat as success), false = a real mismatch.
    /// </summary>
    public static bool AlreadyAppended(long expectedLength, int dataLength, long actualLength) =>
        actualLength == expectedLength + dataLength;
}
