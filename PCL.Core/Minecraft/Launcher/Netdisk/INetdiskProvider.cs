using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.Launcher;

public interface INetdiskProvider
{
    NetdiskProviderKind Kind { get; }
    bool SupportsCloudDelete { get; }

    Task<NetdiskAccountInfo> GetAccountInfoAsync(CancellationToken token);
    Task<NetdiskShareListing> ListShareAsync(NetdiskShareLink link, string? directoryPath, CancellationToken token);
    Task<NetdiskResolvedDownload> ResolveDownloadAsync(NetdiskShareFile file, CancellationToken token);
    Task<NetdiskResolvedDownload> RefreshDownloadAsync(NetdiskResolvedDownload previous, CancellationToken token);
    Task<bool> DeleteOwnedAsync(string cleanupToken, CancellationToken token);
}
