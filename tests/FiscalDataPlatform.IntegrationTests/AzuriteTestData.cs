using System.Diagnostics;
using System.Runtime.CompilerServices;
using Azure.Storage.Blobs;
using FiscalDataPlatform.Infrastructure.Blob;
using Xunit;

namespace FiscalDataPlatform.IntegrationTests;

public sealed class AzuriteFactAttribute : FactAttribute
{
    public AzuriteFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (Environment.GetEnvironmentVariable("FISCAL_TEST_AZURITE") != "1")
        {
            Skip = "Set FISCAL_TEST_AZURITE=1 and start Azurite with Docker Compose.";
        }
    }
}

internal sealed class AzuriteTestData : IAsyncDisposable
{
    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private readonly BlobServiceClient _client = AzuriteStorage.CreateClient();
    private bool _available;

    internal BlobContainerClient Bronze => _client.GetBlobContainerClient("bronze-" + _suffix);
    internal BlobContainerClient Silver => _client.GetBlobContainerClient("silver-" + _suffix);
    internal BlobContainerClient Gold => _client.GetBlobContainerClient("gold-" + _suffix);

    internal AzuriteStorage Storage(BlobServiceClient? client = null) =>
        new(Bronze.Name, Silver.Name, Gold.Name, client ?? _client);

    internal Dictionary<string, string> ProcessSettings() => new()
    {
        ["Storage__Provider"] = "AzureBlob",
        ["Storage__AzureBlob__BronzeContainer"] = Bronze.Name,
        ["Storage__AzureBlob__SilverContainer"] = Silver.Name,
        ["Storage__AzureBlob__GoldContainer"] = Gold.Name
    };

    internal async Task CheckAsync(CancellationToken token)
    {
        await _client.GetPropertiesAsync(token);
        _available = true;
    }

    internal async Task RecreateComposeServiceAsync(CancellationToken token)
    {
        var before = await ComposeAsync(token, "ps", "-q", "azurite");
        Assert.False(string.IsNullOrWhiteSpace(before), "Start the repository Azurite Compose service before testing recreation.");
        await ComposeAsync(token, "up", "-d", "--no-deps", "--force-recreate", "azurite");
        var after = await ComposeAsync(token, "ps", "-q", "azurite");
        Assert.False(string.IsNullOrWhiteSpace(after));
        Assert.NotEqual(before, after);
        await CheckAsync(token);
    }

    private static async Task<string> ComposeAsync(CancellationToken token, params string[] arguments)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "compose.yaml")))
        {
            directory = directory.Parent ?? throw new InvalidOperationException("The repository Compose file could not be located.");
        }

        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = directory.FullName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("compose");
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Docker Compose.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }

        Assert.True(process.ExitCode == 0, await errors);
        return (await output).Trim();
    }

    public async ValueTask DisposeAsync()
    {
        if (_available)
        {
            await Bronze.DeleteIfExistsAsync();
            await Silver.DeleteIfExistsAsync();
            await Gold.DeleteIfExistsAsync();
        }
    }
}
