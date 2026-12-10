using System.Net;

namespace FiscalDataPlatform.Api;

internal static class LocalDevelopment
{
    internal static bool IsLoopback(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } peer
        && IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer);

    internal static string StorageRoot(IConfiguration configuration, string layer)
    {
        var root = configuration[$"{layer}:RootPath"];
        if (!string.IsNullOrEmpty(root))
        {
            return root;
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return localData.Length == 0
            ? throw new InvalidOperationException($"Configure {layer}:RootPath for this host.")
            : Path.Combine(localData, "FiscalDataPlatform", layer.ToLowerInvariant());
    }
}
