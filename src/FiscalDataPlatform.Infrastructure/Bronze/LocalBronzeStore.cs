using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using static FiscalDataPlatform.Infrastructure.Bronze.BronzeStorageFormat;
using static FiscalDataPlatform.Infrastructure.LocalStoragePaths;

namespace FiscalDataPlatform.Infrastructure.Bronze;

public sealed class LocalBronzeStore
    : IBronzeStore
{
    private const string PayloadFile = "content.bin";
    private const string MetadataFile = "metadata.json";
    private readonly string _root;
    private readonly string _staging;
    private readonly string _committed;

    public LocalBronzeStore(string rootPath)
    {
        _root = NormalizeRoot(rootPath);
        _staging = UnderRoot(_root, "staging");
        _committed = UnderRoot(_root, "committed");
    }

    public async Task<BronzePublication> PublishAsync(string ingestionId,
        Func<Stream, CancellationToken, Task<BronzeEntry>> write, CancellationToken cancellationToken)
    {
        var target = EntryPath(ingestionId);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureDirectory(_committed, create: true);
        EnsureDirectory(_staging, create: true);

        var stage = UnderRoot(_staging, Guid.NewGuid().ToString("N"));
        CreatePrivateDirectory(stage);
        try
        {
            BronzeEntry attempt;
            await using (var payload = OpenFile(UnderRoot(stage, PayloadFile), FileMode.CreateNew, FileAccess.Write))
            {
                attempt = await write(payload, cancellationToken);
                await payload.FlushAsync(cancellationToken);
            }

            await using (var metadata = OpenFile(UnderRoot(stage, MetadataFile), FileMode.CreateNew, FileAccess.Write))
            {
                await JsonSerializer.SerializeAsync(metadata, attempt, MetadataOptions, cancellationToken);
                await metadata.FlushAsync(cancellationToken);
            }

            if (!EnsureDirectory(target, create: false))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.Move(stage, target);
                    return new BronzePublication(attempt, null);
                }
                catch (IOException) when (EnsureDirectory(target, create: false))
                {
                    // A concurrent publication won the destination.
                }
            }

            var winner = await ReadEntryAsync(ingestionId, cancellationToken)
                ?? throw new IOException("The committed Bronze entry disappeared.");
            await winner.Payload.DisposeAsync();
            return new BronzePublication(attempt, winner.Entry);
        }
        finally
        {
            RemoveStagingFiles(stage);
        }
    }

    public async Task<BronzeMetadata?> ReadMetadataAsync(string ingestionId, CancellationToken cancellationToken)
    {
        var result = await ReadEntryAsync(ingestionId, cancellationToken);
        if (result is not { } entry)
        {
            return null;
        }

        await entry.Payload.DisposeAsync();
        return entry.Entry.Metadata;
    }

    public async Task<BronzeContent?> OpenContentAsync(string ingestionId, CancellationToken cancellationToken)
    {
        var result = await ReadEntryAsync(ingestionId, cancellationToken);
        return result is { } entry ? new BronzeContent(entry.Entry.Metadata, entry.Payload) : null;
    }

    private async Task<(BronzeEntry Entry, FileStream Payload)?> ReadEntryAsync(
        string ingestionId, CancellationToken cancellationToken)
    {
        var directory = EntryPath(ingestionId);
        cancellationToken.ThrowIfCancellationRequested();
        if (!EnsureDirectory(directory, create: false))
        {
            return null;
        }

        var metadataPath = UnderRoot(directory, MetadataFile);
        var payloadPath = UnderRoot(directory, PayloadFile);
        if (!IsReadableFile(metadataPath) || !IsReadableFile(payloadPath))
        {
            throw new IOException("The committed Bronze file is missing.");
        }
        await using var metadataStream = OpenFile(metadataPath, FileMode.Open, FileAccess.Read);
        var entry = await JsonSerializer.DeserializeAsync<BronzeEntry>(metadataStream, MetadataOptions, cancellationToken);
        var validated = Validate(entry, ingestionId);
        var payload = OpenFile(payloadPath, FileMode.Open, FileAccess.Read);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerifySize(validated, payload.Length);
            return (validated, payload);
        }
        catch
        {
            await payload.DisposeAsync();
            throw;
        }
    }

    private string EntryPath(string id) =>
        BronzeIngestion.IsIngestionId(id) ? UnderRoot(_committed, id) : throw new ArgumentException("Invalid ingestion ID.", nameof(id));

    private string UnderRoot(string parent, string name) => LocalStoragePaths.UnderRoot(_root, parent, name);

    private void RemoveStagingFiles(string stage)
    {
        try
        {
            if (EnsureDirectory(stage, create: false))
            {
                File.Delete(UnderRoot(stage, PayloadFile));
                File.Delete(UnderRoot(stage, MetadataFile));
                Directory.Delete(stage);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Staging is inaccessible to readers and can be cleaned with the host stopped.
        }
    }
}
