namespace FiscalDataPlatform.Infrastructure.Blob;

internal sealed class BlobStaging : IAsyncDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("FiscalDataPlatform-blob-");

    internal BlobStaging()
    {
        try
        {
            Content = new FileStream(Path.Combine(_directory.FullName, "upload.tmp"), new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
            });
        }
        catch
        {
            RemoveDirectory();
            throw;
        }
    }

    internal FileStream Content { get; }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Content.DisposeAsync();
        }
        finally
        {
            RemoveDirectory();
        }
    }

    private void RemoveDirectory()
    {
        try
        {
            _directory.Delete();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Abandoned staging directories are private and can be removed with the application stopped.
        }
    }
}
