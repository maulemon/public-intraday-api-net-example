namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>Ends every call of <paramref name="inner"/> within <paramref name="timeout"/> (TimeoutException), so a hung endpoint becomes an upload error.</summary>
public sealed class BoundedTarget(IAppendTarget inner, TimeSpan timeout) : IAppendTarget
{
    public Task AppendAsync(string blobName, ReadOnlyMemory<byte> data) => inner.AppendAsync(blobName, data).WaitAsync(timeout);

    public Task UploadOnceAsync(string blobName, Stream data) => inner.UploadOnceAsync(blobName, data).WaitAsync(timeout);
}
