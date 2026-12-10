using FiscalDataPlatform.Application.Gold;

namespace FiscalDataPlatform.Application.Pipeline;

public sealed class PipelineRequest
{
    private PipelineRequest(string[] ingestionIds, GoldManifest goldManifest)
    {
        IngestionIds = Array.AsReadOnly(ingestionIds);
        GoldManifest = goldManifest;
    }

    public IReadOnlyList<string> IngestionIds { get; }
    internal GoldManifest GoldManifest { get; }

    public static PipelineRequest Create(IReadOnlyList<string?>? ingestionIds)
    {
        var manifest = GoldManifest.Create(GoldManifest.CurrentRulesVersion,
            GoldManifest.SupportedSilverRulesVersion, ingestionIds);
        var orderedIds = ingestionIds!.Select(id => id!).ToArray();
        return new(orderedIds, manifest);
    }
}
