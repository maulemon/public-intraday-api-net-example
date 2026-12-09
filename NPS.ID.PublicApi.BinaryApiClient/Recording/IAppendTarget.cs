namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>Where <see cref="BlobUploader"/> sends data (an append blob in Azure, a fake in tests).</summary>
public interface IAppendTarget
{
    /// <summary>Appends <paramref name="data"/> (one gzip member) to the blob, creating it if needed. Throws on failure.</summary>
    Task AppendAsync(string blobName, ReadOnlyMemory<byte> data);

    /// <summary>Uploads the whole stream as a plain blob, replacing any existing one. Throws on failure.</summary>
    Task UploadOnceAsync(string blobName, Stream data);
}
