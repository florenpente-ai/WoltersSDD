namespace FiscalDataPlatform.IntegrationTests;

internal sealed class BronzeTestDirectory : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fiscal-bronze-");

    internal string Root => Path.Combine(_directory.FullName, "bronze");

    public void Dispose() => _directory.Delete(recursive: true);
}
