using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>
/// Append blobs in one container, authenticated with <see cref="DefaultAzureCredential"/> (<c>AZURE_CLIENT_ID</c> in Azure,
/// <c>az login</c> on a laptop). Each blob's committed length is tracked and every append carries
/// <c>IfAppendPositionEqual</c>, so a retry after a timed-out append never writes the data twice.
/// </summary>
public sealed class AzureAppendTarget(string accountUrl, string container) : IAppendTarget
{
    private readonly BlobContainerClient _container =
        new(new Uri($"{accountUrl.TrimEnd('/')}/{container}"), new DefaultAzureCredential());
    private readonly Dictionary<string, long> _lengths = new(); // used from the single uploader loop only

    public async Task AppendAsync(string blobName, ReadOnlyMemory<byte> data)
    {
        var blob = _container.GetAppendBlobClient(blobName);
        if (!_lengths.TryGetValue(blobName, out var expected))
        {
            await blob.CreateIfNotExistsAsync();
            _lengths[blobName] = expected = (await blob.GetPropertiesAsync()).Value.ContentLength;
        }
        try
        {
            await blob.AppendBlockAsync(new MemoryStream(data.ToArray()),
                new AppendBlobAppendBlockOptions { Conditions = new AppendBlobRequestConditions { IfAppendPositionEqual = expected } });
            _lengths[blobName] = expected + data.Length;
        }
        catch (RequestFailedException ex) when (ex.Status == 412 && ex.ErrorCode == "AppendPositionConditionNotMet")
        {
            var actual = (await blob.GetPropertiesAsync()).Value.ContentLength;
            _lengths[blobName] = actual;
            if (!AppendPosition.AlreadyAppended(expected, data.Length, actual)) throw;
        }
    }

    public async Task UploadOnceAsync(string blobName, Stream data) =>
        await _container.GetBlobClient(blobName).UploadAsync(data, overwrite: true);
}
