using Azure;
using Azure.Core.Pipeline;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace FiscalDataPlatform.Infrastructure.Blob;

public sealed class AzuriteStorage
{
    private static readonly HttpClientTransport LocalTransport = new(new HttpClient(new SocketsHttpHandler
    {
        ActivityHeadersPropagator = null,
        AllowAutoRedirect = false,
        UseProxy = false
    }));

    public AzuriteStorage(string bronze, string silver, string gold)
        : this(bronze, silver, gold, CreateClient()) { }

    internal AzuriteStorage(string bronze, string silver, string gold, BlobServiceClient service)
    {
        if (!IsContainerName(bronze) || !IsContainerName(silver) || !IsContainerName(gold)
            || bronze == silver || bronze == gold || silver == gold)
        {
            throw new InvalidOperationException("Storage:AzureBlob requires three distinct valid container names.");
        }

        Bronze = new(service.GetBlobContainerClient(bronze));
        Silver = new(service.GetBlobContainerClient(silver));
        Gold = new(service.GetBlobContainerClient(gold));
    }

    internal PrivateBlobContainer Bronze { get; }
    internal PrivateBlobContainer Silver { get; }
    internal PrivateBlobContainer Gold { get; }

    internal static BlobServiceClient CreateClient(HttpClientTransport? transport = null)
    {
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2025_11_05)
        {
            Transport = transport ?? LocalTransport
        };
        options.Diagnostics.IsLoggingEnabled = false;
        options.Diagnostics.IsLoggingContentEnabled = false;
        options.Diagnostics.IsDistributedTracingEnabled = false;
        options.Retry.MaxRetries = 2;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(15);
        return new BlobServiceClient("UseDevelopmentStorage=true", options);
    }

    private static bool IsContainerName(string name) =>
        name.Length is >= 3 and <= 63
        && name[0] != '-' && name[^1] != '-' && !name.Contains("--", StringComparison.Ordinal)
        && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');
}

internal sealed class PrivateBlobContainer(BlobContainerClient container)
{
    private volatile bool _provisioned;

    internal async Task<BlobClient> GetBlobAsync(string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_provisioned)
        {
            await container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: token);
        }

        var access = await container.GetAccessPolicyAsync(cancellationToken: token);
        if (access.Value.BlobPublicAccess != PublicAccessType.None)
        {
            throw new IOException("The configured Blob container must be private.");
        }

        _provisioned = true;
        return container.GetBlobClient(name);
    }

    internal static bool IsMissing(RequestFailedException exception) =>
        exception.Status == 404 && exception.ErrorCode == BlobErrorCode.BlobNotFound.ToString();

    internal static async Task<BlobDownloadStreamingResult?> DownloadAsync(BlobClient blob, CancellationToken token)
    {
        try
        {
            return (await blob.DownloadStreamingAsync(cancellationToken: token)).Value;
        }
        catch (RequestFailedException exception) when (IsMissing(exception))
        {
            return null;
        }
    }

    internal static async Task<bool> TryPublishAsync(BlobClient blob, Stream content, string contentType,
        IDictionary<string, string>? metadata, CancellationToken token)
    {
        const int blockSize = 4 * 1024 * 1024;
        token.ThrowIfCancellationRequested();
        content.Position = 0;
        try
        {
            await blob.UploadAsync(content, new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
                Metadata = metadata,
                TransferOptions = new StorageTransferOptions
                {
                    InitialTransferSize = blockSize,
                    MaximumTransferSize = blockSize,
                    MaximumConcurrency = 1
                }
            }, token);
            return true;
        }
        catch (RequestFailedException exception) when (
            (exception.Status == 409 && exception.ErrorCode == BlobErrorCode.BlobAlreadyExists.ToString())
            || (exception.Status == 412 && exception.ErrorCode == BlobErrorCode.ConditionNotMet.ToString()))
        {
            return false;
        }
    }
}
