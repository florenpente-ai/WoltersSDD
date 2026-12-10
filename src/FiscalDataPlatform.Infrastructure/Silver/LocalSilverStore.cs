using static FiscalDataPlatform.Infrastructure.Silver.SilverStorageFormat;
using System.Text.Json;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using static FiscalDataPlatform.Infrastructure.LocalStoragePaths;

namespace FiscalDataPlatform.Infrastructure.Silver;

public sealed class LocalSilverStore : ISilverResultStore, IGoldSilverSource
{
    private readonly string _root;

    public LocalSilverStore(string silverRoot, string bronzeRoot)
    {
        _root = NormalizeRoot(silverRoot);
        if (RootsOverlap(_root, NormalizeRoot(bronzeRoot)))
        {
            throw new ArgumentException("Silver and Bronze storage roots must be separate.", nameof(silverRoot));
        }
    }

    public async Task<SilverResult?> ReadAsync(string ingestionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (directory, target) = Paths(ingestionId, SilverResult.CurrentRulesVersion);
        if (!EnsureDirectory(directory, create: false) || !IsReadableFile(target))
        {
            return null;
        }

        await using var stream = OpenFile(target, FileMode.Open, FileAccess.Read);
        return await SilverStorageFormat.ReadAsync(stream, ingestionId, cancellationToken);
    }

    public async Task<GoldSource?> ReadCommittedAsync(string ingestionId, string rulesVersion, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!GoldManifest.IsSupportedSilverVersion(rulesVersion))
        {
            throw new ArgumentException("Unsupported Silver result version.", nameof(rulesVersion));
        }

        var (directory, target) = Paths(ingestionId, rulesVersion);
        if (!EnsureDirectory(directory, create: false) || !IsReadableFile(target))
        {
            return null;
        }

        await using var stream = OpenFile(target, FileMode.Open, FileAccess.Read);
        return await ReadForGoldAsync(stream, stream.Length, ingestionId, rulesVersion, cancellationToken);
    }

    public async Task<SilverPublication> PublishAsync(SilverResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Validate(result, result.IngestionId, SilverResult.CurrentRulesVersion);
        var (directory, target) = Paths(result.IngestionId, SilverResult.CurrentRulesVersion);
        EnsureDirectory(directory, create: true);
        var temporary = UnderRoot(_root, directory, $".{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            await using (var stream = OpenFile(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                ownsTemporary = true;
                await JsonSerializer.SerializeAsync(stream, result, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (AtomicFilePublication.TryPublish(temporary, target))
            {
                return new(result, true);
            }

            var existing = await ReadAsync(result.IngestionId, cancellationToken)
                ?? throw new IOException("The published Silver result disappeared.");
            return new(existing, false);
        }
        finally
        {
            try
            {
                if (ownsTemporary)
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Temporary files are inaccessible to readers and can be cleaned with the host stopped.
            }
        }
    }

    private (string Directory, string Target) Paths(string ingestionId, string rulesVersion)
    {
        if (!BronzeIngestion.IsIngestionId(ingestionId))
        {
            throw new ArgumentException("Invalid ingestion ID.", nameof(ingestionId));
        }

        var directory = UnderRoot(_root, _root, ingestionId);
        return (directory, UnderRoot(_root, directory, $"{rulesVersion}.json"));
    }

}
