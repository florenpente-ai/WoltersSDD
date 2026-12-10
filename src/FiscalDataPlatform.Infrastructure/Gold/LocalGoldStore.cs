using System.Text.Json;
using static FiscalDataPlatform.Infrastructure.Gold.GoldStorageFormat;
using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using static FiscalDataPlatform.Infrastructure.LocalStoragePaths;

namespace FiscalDataPlatform.Infrastructure.Gold;

public sealed class LocalGoldStore : IGoldSnapshotStore
{
    private readonly string _root;

    public LocalGoldStore(string goldRoot, string bronzeRoot, string silverRoot)
    {
        _root = NormalizeRoot(goldRoot);
        if (RootsOverlap(_root, NormalizeRoot(bronzeRoot)) || RootsOverlap(_root, NormalizeRoot(silverRoot)))
        {
            throw new ArgumentException("Gold storage must be separate from Bronze and Silver.", nameof(goldRoot));
        }
    }

    public async Task<GoldSnapshot?> ReadAsync(string snapshotId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (directory, target) = Paths(snapshotId);
        if (!EnsureDirectory(directory, create: false) || !IsReadableFile(target))
        {
            return null;
        }

        await using var stream = OpenFile(target, FileMode.Open, FileAccess.Read);
        return await GoldStorageFormat.ReadAsync(stream, snapshotId, cancellationToken);
    }

    public Task<GoldPublication> PublishAsync(GoldSnapshot snapshot, CancellationToken cancellationToken) =>
        PublishAsync(snapshot, (stream, token) => JsonSerializer.SerializeAsync(stream, snapshot, JsonOptions, token), cancellationToken);

    internal async Task<GoldPublication> PublishAsync(GoldSnapshot snapshot,
        Func<FileStream, CancellationToken, Task> writeSnapshotAsync, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshotId = snapshot.Summary.SnapshotId;
        Validate(snapshot, snapshotId);
        var (directory, target) = Paths(snapshotId);
        EnsureDirectory(directory, create: true);
        var temporary = UnderRoot(_root, directory, $".{Guid.NewGuid():N}.tmp");
        var ownsTemporary = false;
        try
        {
            await using (var stream = OpenFile(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                ownsTemporary = true;
                await writeSnapshotAsync(stream, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (AtomicFilePublication.TryPublish(temporary, target))
            {
                return new(snapshot, true);
            }

            var winner = await ReadAsync(snapshotId, cancellationToken)
                ?? throw new IOException("The committed Gold snapshot disappeared.");
            return new(winner, false);
        }
        finally
        {
            if (ownsTemporary)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Private staging files remain invisible and can be removed with the application stopped.
                }
            }
        }
    }

    private (string Directory, string Target) Paths(string snapshotId)
    {
        if (!BronzeIngestion.IsIngestionId(snapshotId))
        {
            throw new ArgumentException("Invalid snapshot ID.", nameof(snapshotId));
        }

        var directory = UnderRoot(_root, _root, GoldManifest.CurrentRulesVersion);
        return (directory, UnderRoot(_root, directory, $"{snapshotId}.json"));
    }

}
