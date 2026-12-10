using FiscalDataPlatform.Application.Bronze;
using FiscalDataPlatform.Application.Gold;
using FiscalDataPlatform.Application.Silver;
using FiscalDataPlatform.Infrastructure.Blob;
using FiscalDataPlatform.Infrastructure.Bronze;
using FiscalDataPlatform.Infrastructure.Gold;
using FiscalDataPlatform.Infrastructure.Silver;

namespace FiscalDataPlatform.Api;

internal static class StorageServices
{
    internal static void Add(IServiceCollection services, IConfiguration configuration)
    {
        switch (configuration["Storage:Provider"])
        {
            case null:
            case "FileSystem":
                services.AddSingleton<IBronzeStore>(_ => new LocalBronzeStore(LocalDevelopment.StorageRoot(configuration, "Bronze")));
                services.AddSingleton(_ => new LocalSilverStore(
                    LocalDevelopment.StorageRoot(configuration, "Silver"), LocalDevelopment.StorageRoot(configuration, "Bronze")));
                services.AddSingleton<ISilverResultStore>(provider => provider.GetRequiredService<LocalSilverStore>());
                services.AddSingleton<IGoldSilverSource>(provider => provider.GetRequiredService<LocalSilverStore>());
                services.AddSingleton<IGoldSnapshotStore>(_ => new LocalGoldStore(
                    LocalDevelopment.StorageRoot(configuration, "Gold"), LocalDevelopment.StorageRoot(configuration, "Bronze"),
                    LocalDevelopment.StorageRoot(configuration, "Silver")));
                break;
            case "AzureBlob":
                var blob = configuration.GetSection("Storage:AzureBlob");
                if (blob.GetChildren().Any(setting => !ContainerSetting(setting.Key) || setting.GetChildren().Any()))
                {
                    throw new InvalidOperationException("Storage:AzureBlob supports only local emulator container settings.");
                }

                services.AddSingleton(new AzuriteStorage(blob["BronzeContainer"] ?? "bronze",
                    blob["SilverContainer"] ?? "silver", blob["GoldContainer"] ?? "gold"));
                services.AddSingleton<IBronzeStore, BlobBronzeStore>();
                services.AddSingleton<BlobSilverStore>();
                services.AddSingleton<ISilverResultStore>(provider => provider.GetRequiredService<BlobSilverStore>());
                services.AddSingleton<IGoldSilverSource>(provider => provider.GetRequiredService<BlobSilverStore>());
                services.AddSingleton<IGoldSnapshotStore, BlobGoldStore>();
                break;
            default:
                throw new InvalidOperationException("Storage:Provider must be FileSystem or AzureBlob.");
        }
    }

    private static bool ContainerSetting(string key) =>
        string.Equals(key, "BronzeContainer", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "SilverContainer", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "GoldContainer", StringComparison.OrdinalIgnoreCase);
}
