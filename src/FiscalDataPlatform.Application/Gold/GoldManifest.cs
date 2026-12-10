using System.Security.Cryptography;
using System.Text;
using FiscalDataPlatform.Application.Bronze;

namespace FiscalDataPlatform.Application.Gold;

public sealed class GoldManifest
{
    public const string CurrentRulesVersion = "v1";
    public const string SupportedSilverRulesVersion = "v1";
    public const int MaxSources = 100;
    public const int MaxRequestBytes = 16 * 1024;
    public const int MaxSilverResultBytes = 64 * 1024 * 1024;
    public const int MaxSilverRows = 100_000;

    private GoldManifest(string goldRulesVersion, string silverRulesVersion, string[] ingestionIds)
    {
        GoldRulesVersion = goldRulesVersion;
        SilverRulesVersion = silverRulesVersion;
        IngestionIds = Array.AsReadOnly(ingestionIds);
        var encoding = $"gold-snapshot\n{goldRulesVersion}\n{silverRulesVersion}\n{string.Join('\n', ingestionIds)}\n";
        SnapshotId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(encoding)));
    }

    public string SnapshotId { get; }
    public string GoldRulesVersion { get; }
    public string SilverRulesVersion { get; }
    public IReadOnlyList<string> IngestionIds { get; }

    public static bool IsSupportedSilverVersion(string? version) => version == SupportedSilverRulesVersion;

    public static GoldManifest Create(string? goldRulesVersion, string? silverRulesVersion,
        IReadOnlyList<string?>? ingestionIds)
    {
        if (goldRulesVersion != CurrentRulesVersion || !IsSupportedSilverVersion(silverRulesVersion)
            || ingestionIds is null || ingestionIds.Count == 0)
        {
            throw new ArgumentException("Invalid Gold manifest.");
        }

        if (ingestionIds.Count > MaxSources)
        {
            throw new GoldLimitExceededException();
        }

        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ingestionIds)
        {
            if (id is null || !BronzeIngestion.IsIngestionId(id) || !unique.Add(id))
            {
                throw new ArgumentException("Invalid Gold ingestion selection.");
            }
        }

        return new GoldManifest(goldRulesVersion, silverRulesVersion!, unique.Order(StringComparer.Ordinal).ToArray());
    }
}

public sealed class GoldLimitExceededException : Exception;
