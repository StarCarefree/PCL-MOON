using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.IO.Net.Dns;
using PCL.Core.Logging;
using PCL.Core.Utils.Exts;

namespace PCL.Core.IO.Net.Http;

public class HostConnectionHandler
{
    public static HostConnectionHandler Instance { get; } = new();
    private const string ModuleName = "HostConnectionHandler";

    private readonly DnsQuery _dnsQuery = DnsQuery.Instance;
    private static readonly TimeSpan _CacheDuration = TimeSpan.FromMinutes(10); // 10 分钟缓存(RFC 建议值)
    private static readonly TimeSpan _TunHitTtl = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan _TunMissTtl = TimeSpan.FromMinutes(3);
    private const int MaxTunCacheEntries = 512;
    private const int WaitTasks = 4;

    // 缓存结构: (host, port) -> (IPAddress -> LastSuccessUtc)
    private readonly ConcurrentDictionary<(string host, int port), ConcurrentDictionary<IPAddress, DateTime>>
        _connectionCache = new();
    private readonly ConcurrentDictionary<string, (bool IsTunFakeIp, IPAddress? FakeIp, DateTime CheckedUtc)> _tunBypassCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<IPAddress?>> _tunProbes =
        new(StringComparer.OrdinalIgnoreCase);

    internal static bool IsTunFakeIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out var written) && written == 4
            && bytes[0] == 198 && (bytes[1] & 0xFE) == 18;
    }

    public async ValueTask<Stream> GetConnectionAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        var now = DateTime.UtcNow;

        // 代理地址或者直连 IP 直接返回结果
        if (IPAddress.TryParse(host, out var directIp))
        {
            return await _ConnectToAddressAsync(directIp, port, cancellationToken).ConfigureAwait(false);
        }

        // TUN Fake-IP 模式下跳过外部 DoH，避免绕过本地代理路由导致 RTT 翻倍。
        var fakeIp = await _ResolveTunFakeIpAsync(host, now, cancellationToken).ConfigureAwait(false);
        if (fakeIp is not null)
        {
            // Fake-IP 建连必须在探测 try/catch 外执行，避免真实故障被吞掉或污染缓存。
            return await _ConnectToAddressAsync(fakeIp, port, cancellationToken).ConfigureAwait(false);
        }

        var addresses = await _dnsQuery.QueryForIpAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses is null || addresses.Length == 0)
        {
            throw new HttpRequestException($"DNS resolution failed for {host}");
        }

        // 对待连接地址进行排序 (缓存成功+IPv6优先)
        var sortedAddresses = _SortAddresses(host, port, addresses, now);

        // Happy Eyeballs 连接逻辑，优先 IPv6 稍后
        var connectionTasks = new List<Task<NetworkStream>>(WaitTasks);
        var cancellationSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectCancellationToken = cancellationSource.Token;

        try
        {
            for (int i = 0; i < sortedAddresses.Length; i++)
            {
                var address = sortedAddresses[i];
                var delayMs = i * (address.AddressFamily.Equals(AddressFamily.InterNetwork) ? 150 : 80); // 偏向使用 v6

                connectionTasks.Add(_DelayedConnectAsync(address, port, delayMs, connectCancellationToken));
            }

            // 等待首个成功连接
            var winner = await connectionTasks
                .ToArray()
                .WhenAnySuccessAsync()
                .ConfigureAwait(false);
            var stream = await winner.ConfigureAwait(false);

            // 更新缓存 + 记录成功
            var remoteIp = ((IPEndPoint)stream.Socket.RemoteEndPoint!).Address;
            _UpdateConnectionCache(host, port, remoteIp, now);
            LogWrapper.Debug(ModuleName, $"Connected to {host} via {remoteIp}");

            // 取消其他连接
            // ReSharper disable once MethodHasAsyncOverload
            cancellationSource.Cancel();
            _ = _CleanupUnusedConnectionsAsync(connectionTasks, winner).ConfigureAwait(false);

            return stream;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 清理所有连接
            // ReSharper disable once MethodHasAsyncOverload
            cancellationSource.Cancel();
            _ = _CleanupUnusedConnectionsAsync(connectionTasks, null).ConfigureAwait(false);

            LogWrapper.Error(ex, ModuleName, $"All connection attempts failed for {host}");
            throw new HttpRequestException($"Connection failed for {host}", ex);
        }
        finally
        {
            cancellationSource.Dispose();
        }
    }

    private async Task<IPAddress?> _ResolveTunFakeIpAsync(string host, DateTime now, CancellationToken cancellationToken)
    {
        var hasCached = _tunBypassCache.TryGetValue(host, out var tunState);
        if (hasCached)
        {
            var ttl = tunState.IsTunFakeIp ? _TunHitTtl : _TunMissTtl;
            if (now - tunState.CheckedUtc <= ttl)
                return tunState.IsTunFakeIp ? tunState.FakeIp : null;
        }

        var probeTask = _tunProbes.GetOrAdd(host, h => _ProbeSystemDnsForFakeIpAsync(h, hasCached && tunState.IsTunFakeIp ? tunState.FakeIp : null));
        try
        {
            return await probeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (probeTask.IsCompleted)
                _tunProbes.TryRemove(new KeyValuePair<string, Task<IPAddress?>>(host, probeTask));
        }
    }

    private async Task<IPAddress?> _ProbeSystemDnsForFakeIpAsync(string host, IPAddress? previousFakeIp)
    {
        var now = DateTime.UtcNow;
        try
        {
            using var probeCts = new CancellationTokenSource(300);
            var systemAddresses = await System.Net.Dns.GetHostAddressesAsync(host, probeCts.Token).ConfigureAwait(false);
            var fakeIp = systemAddresses.FirstOrDefault(IsTunFakeIp);
            if (fakeIp is not null)
            {
                // 解映射 IPv4-mapped IPv6，避免在默认 DualMode=false 的 Socket 上建连必败。
                if (fakeIp.IsIPv4MappedToIPv6)
                    fakeIp = fakeIp.MapToIPv4();
                _SetTunCache(host, (true, fakeIp, now));
                return fakeIp;
            }
            _SetTunCache(host, (false, null, now));
            return null;
        }
        catch (Exception)
        {
            // 已确认 TUN 模式下单次探测超时不得覆写为非 TUN 而绕过代理。
            if (previousFakeIp is not null)
            {
                _SetTunCache(host, (true, previousFakeIp, now));
                return previousFakeIp;
            }
            _SetTunCache(host, (false, null, now));
            return null;
        }
    }

    private void _SetTunCache(string host, (bool IsTunFakeIp, IPAddress? FakeIp, DateTime CheckedUtc) entry)
    {
        if (_tunBypassCache.Count >= MaxTunCacheEntries && !_tunBypassCache.ContainsKey(host))
        {
            var now = entry.CheckedUtc;
            foreach (var pair in _tunBypassCache)
            {
                var ttl = pair.Value.IsTunFakeIp ? _TunHitTtl : _TunMissTtl;
                if (now - pair.Value.CheckedUtc > ttl)
                    _tunBypassCache.TryRemove(pair.Key, out _);
            }
            if (_tunBypassCache.Count >= MaxTunCacheEntries)
                _tunBypassCache.Clear();
        }
        _tunBypassCache[host] = entry;
    }

    private IPAddress[] _SortAddresses(string host, int port, IPAddress[] addresses, DateTime now)
    {
        var cacheKey = (host, port);
        var addressCache = _connectionCache.GetValueOrDefault(cacheKey);

        var cachedAddresses = new List<IPAddress>();
        var uncachedAddresses = new List<IPAddress>();

        foreach (var ip in addresses)
        {
            if (addressCache is not null &&
                addressCache.TryGetValue(ip, out var successTime) &&
                now - successTime <= _CacheDuration)
            {
                cachedAddresses.Add(ip);
            }
            else
            {
                uncachedAddresses.Add(ip);
            }
        }

        // 缓存地址: 按成功时间倒序 (最近成功的优先)
        cachedAddresses.Sort((a, b) =>
            addressCache![b].CompareTo(addressCache[a]));

        // 非缓存地址: IPv6 优先 + 保持原始顺序
        var ipv6List = uncachedAddresses
            .Where(static ip => ip.AddressFamily == AddressFamily.InterNetworkV6)
            .OrderBy(ip => Array.IndexOf(addresses, ip))
            .ToList();

        var ipv4List = uncachedAddresses
            .Where(static ip => ip.AddressFamily == AddressFamily.InterNetwork)
            .OrderBy(ip => Array.IndexOf(addresses, ip))
            .ToList();

        // 交错合并，确保有一个 v6 和一个 v4
        var sortedUncached = new List<IPAddress>();
        int i = 0, j = 0;
        while (i < ipv6List.Count || j < ipv4List.Count)
        {
            if (i < ipv6List.Count)
                sortedUncached.Add(ipv6List[i++]);
            if (j < ipv4List.Count)
                sortedUncached.Add(ipv4List[j++]);
        }

        return cachedAddresses
            .Concat(sortedUncached)
            .Take(WaitTasks)
            .ToArray();
    }

    private void _UpdateConnectionCache(string host, int port, IPAddress ip, DateTime now)
    {
        var cacheKey = (host, port);
        var addressCache = _connectionCache.GetOrAdd(cacheKey, static _ =>
            new ConcurrentDictionary<IPAddress, DateTime>());

        // 移除过期条目 (懒清理)
        foreach (var entry in addressCache)
        {
            if (now - entry.Value > _CacheDuration)
            {
                addressCache.TryRemove(entry.Key, out _);
            }
        }

        // 更新当前IP
        addressCache[ip] = now;
    }

    private static async Task<NetworkStream> _DelayedConnectAsync(IPAddress ip, int port, int delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        return await _ConnectToAddressAsync(ip, port, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<NetworkStream> _ConnectToAddressAsync(IPAddress ip, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };

        try
        {
            await socket.ConnectAsync(ip, port, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            socket.Dispose();
            throw new HttpRequestException($"Connection to {ip}:{port} failed", ex);
        }
    }

    private static async Task _CleanupUnusedConnectionsAsync(
        List<Task<NetworkStream>> allTasks,
        Task<NetworkStream>? winnerTask)
    {
        foreach (var task in allTasks.Where(t => t != winnerTask))
        {
            try
            {
                if (task.IsCompletedSuccessfully)
                {
                    var stream = await task.ConfigureAwait(false);
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                else if (task.IsCompleted)
                {
                    _ = task.Exception;
                }
                else
                {
                    _ = task.ContinueWith(static t =>
                    {
                        if (t.IsCompletedSuccessfully)
                        {
                            t.Result.Dispose();
                        }
                        else
                        {
                            _ = t.Exception;
                        }
                    }, TaskScheduler.Default);
                }
            }
            catch (Exception ex)
            {
                LogWrapper.Warn(ex, ModuleName, "Dispose connection with an error");
            }
        }
    }
}