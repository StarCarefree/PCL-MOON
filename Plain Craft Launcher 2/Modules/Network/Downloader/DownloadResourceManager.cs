using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using PCL.Core.IO.Net;

namespace PCL.Network;

/// <summary>协调所有下载任务共享的连接数、缓冲区和限速额度。</summary>
internal static class DownloadResourceManager
{
    private static readonly DualConnectionQuota ConnectionCoordinator = new();
    private static readonly AsyncQuota BufferQuota = new();
    private static readonly Lock SpeedLock = new();
    private static int _activeConnectionCount;
    private static long _speedBytes;
    private static long _speedSnapshotTick = Stopwatch.GetTimestamp();
    private static long _speed;

    public static int ActiveConnectionCount => Volatile.Read(ref _activeConnectionCount);

    public static long DownloadSpeed
    {
        get
        {
            lock (SpeedLock)
            {
                var now = Stopwatch.GetTimestamp();
                var elapsedTicks = now - _speedSnapshotTick;
                if (elapsedTicks >= Stopwatch.Frequency / 4)
                {
                    var bytes = Interlocked.Exchange(ref _speedBytes, 0);
                    _speed = elapsedTicks > 0
                        ? Math.Max(0L, (long)(bytes * (double)Stopwatch.Frequency / elapsedTicks))
                        : 0L;
                    _speedSnapshotTick = now;
                }

                return _speed;
            }
        }
    }

    internal static void RecordDownloadedBytes(long bytes)
    {
        if (bytes > 0)
            Interlocked.Add(ref _speedBytes, bytes);
    }

    public static ValueTask<DownloadConnectionLease> AcquireConnectionAsync(string url,
        CancellationToken cancellationToken)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
        return ConnectionCoordinator.AcquireAsync(host, cancellationToken);
    }

    public static async ValueTask<DownloadBufferLease> RentBufferAsync(int minBytes, CancellationToken cancellationToken)
    {
        var lease = await BufferQuota.AcquireAsync(minBytes, () => ModNet.NetTaskBufferBudgetBytes, cancellationToken).ConfigureAwait(false);
        return new DownloadBufferLease(lease, ArrayPool<byte>.Shared.Rent(minBytes));
    }

    internal static void IncrementActiveConnection()
    {
        Interlocked.Increment(ref _activeConnectionCount);
    }

    internal static void ReleaseConnection()
    {
        Interlocked.Decrement(ref _activeConnectionCount);
    }

    public static void OnConnectionLimitChanged()
    {
        ConnectionCoordinator.NotifyCapacityChanged();
    }

    #region Throttle

    // use token bucket

    private const long ThrottleBurstBytes = 128L * 1024;
    private const int MaxThrottleDelayMilliseconds = 2_000;

    private static readonly Lock ThrottleScheduleLock = new();

    private static double _throttleTokens;

    // the last Stopwatch timestamp of refill tokens
    // 0 means not be initialized
    private static long _throttleLastRefillTikck;

    public static async Task ThrottleAsync(int bytes, CancellationToken ct)
    {
        var limitHigh = ModNet.NetTaskSpeedLimitHigh;
        if (limitHigh <= 0 || bytes <= 0)
        {
            return;
        }

        long waitTicks;
        lock (ThrottleScheduleLock)
        {
            var now = Stopwatch.GetTimestamp();

            // will be initialize at first calling
            if (_throttleLastRefillTikck == 0)
            {
                _throttleLastRefillTikck = now;
                _throttleTokens = ThrottleBurstBytes;
            }
            else
            {
                var elaspedTicks = now - _throttleLastRefillTikck;
                if (elaspedTicks > 0)
                {
                    var refill = elaspedTicks * (double)limitHigh / Stopwatch.Frequency;
                    _throttleTokens = Math.Min(ThrottleBurstBytes, _throttleTokens + refill);
                    _throttleLastRefillTikck = now;
                }
            }

            // use tokens
            // alow be negative
            _throttleTokens -= bytes;

            if (_throttleTokens >= 0)
            {
                return;
            }

            waitTicks = (long)Math.Ceiling(-_throttleTokens * Stopwatch.Frequency / limitHigh);
        }

        if (waitTicks <= 0)
        {
            return;
        }

        var deadlineTick = Stopwatch.GetTimestamp() + waitTicks;
        var maxChunkTicks = MaxThrottleDelayMilliseconds > 0
            ? (long)Math.Ceiling(MaxThrottleDelayMilliseconds * (double)Stopwatch.Frequency / 1000.0)
            : long.MaxValue;

        try
        {
            while (true)
            {
                var currentLimit = ModNet.NetTaskSpeedLimitHigh;
                if (currentLimit <= 0)
                {
                    break;
                }

                if (currentLimit != limitHigh)
                {
                    lock (ThrottleScheduleLock)
                    {
                        limitHigh = ModNet.NetTaskSpeedLimitHigh;
                        if (limitHigh <= 0)
                            break;

                        if (_throttleTokens < 0)
                        {
                            var now = Stopwatch.GetTimestamp();
                            var newWaitTicks = (long)Math.Ceiling(-_throttleTokens * Stopwatch.Frequency / limitHigh);
                            deadlineTick = now + newWaitTicks;
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                var remainingTicks = deadlineTick - Stopwatch.GetTimestamp();
                if (remainingTicks <= 0)
                {
                    break;
                }

                var chunkTicks = Math.Min(remainingTicks, maxChunkTicks);
                var chunkMs = (long)Math.Ceiling(chunkTicks * 1000d / Stopwatch.Frequency);

                if (chunkMs <= 0)
                {
                    chunkMs = 1;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(chunkMs), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            lock (ThrottleScheduleLock)
            {
                _throttleTokens = Math.Min(ThrottleBurstBytes, _throttleTokens + bytes);
            }

            throw;
        }
    }

    #endregion
}

// 单锁原子检查全局与主机配额，按最少已用连接主机优先唤醒（同用量按等待顺序），避免双锁活锁与单主机饥饿。
internal sealed class DualConnectionQuota
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HostSlot> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HostSlot> _waitingHosts = [];
    private long _enqueueSeq;
    private int _globalUsed;

    public async ValueTask<DownloadConnectionLease> AcquireAsync(string host, CancellationToken cancellationToken)
    {
        ConnectionWaiter waiter;
        HostSlot slot;
        List<ConnectionWaiter>? waitersToWake = null;
        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            slot = GetOrCreateSlotLocked(host);
            var globalCap = GetGlobalCapacity();
            var hostCap = GetHostCapacity(host, globalCap);
            if (_globalUsed < globalCap && slot.Used < hostCap && !HasHigherPriorityWaiterLocked(slot, globalCap))
            {
                _globalUsed++;
                slot.Used++;
                slot.Refs++;
                DownloadResourceManager.IncrementActiveConnection();
                return new DownloadConnectionLease(this, slot);
            }

            slot.Refs++;
            waiter = new ConnectionWaiter(slot, ++_enqueueSeq);
            waiter.Node = slot.Waiters.AddLast(waiter);
            if (!slot.IsWaiting)
            {
                slot.IsWaiting = true;
                _waitingHosts.Add(slot);
            }
            if (_globalUsed < globalCap)
                PromoteWaitersLocked(out waitersToWake);
        }

        WakeWaiters(waitersToWake);

        try
        {
            await waiter.Tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new DownloadConnectionLease(this, slot);
        }
        catch
        {
            List<ConnectionWaiter>? cancelWake = null;
            lock (_lock)
            {
                if (waiter.Node?.List is not null)
                {
                    slot.Waiters.Remove(waiter.Node);
                    if (slot.Waiters.Count == 0 && slot.IsWaiting)
                    {
                        slot.IsWaiting = false;
                        _waitingHosts.Remove(slot);
                    }
                    slot.Refs--;
                    CleanupSlotIfUnusedLocked(slot);
                }
                else if (waiter.Assigned)
                {
                    ReleaseSlotLocked(slot, out cancelWake);
                }
            }
            WakeWaiters(cancelWake);
            throw;
        }
    }

    public void Release(HostSlot slot)
    {
        List<ConnectionWaiter>? waitersToWake;
        lock (_lock)
        {
            ReleaseSlotLocked(slot, out waitersToWake);
        }
        WakeWaiters(waitersToWake);
    }

    public void NotifyCapacityChanged()
    {
        List<ConnectionWaiter>? waitersToWake;
        lock (_lock)
        {
            PromoteWaitersLocked(out waitersToWake);
        }
        WakeWaiters(waitersToWake);
    }

    private void ReleaseSlotLocked(HostSlot slot, out List<ConnectionWaiter>? waitersToWake)
    {
        _globalUsed = Math.Max(0, _globalUsed - 1);
        slot.Used = Math.Max(0, slot.Used - 1);
        slot.Refs = Math.Max(0, slot.Refs - 1);
        DownloadResourceManager.ReleaseConnection();
        CleanupSlotIfUnusedLocked(slot);
        PromoteWaitersLocked(out waitersToWake);
    }

    // 按主机分组并挑最少已用连接主机唤醒（同用量按 FIFO），锁内复杂度仅与等待主机数相关。
    private void PromoteWaitersLocked(out List<ConnectionWaiter>? waitersToWake)
    {
        waitersToWake = null;
        var globalCap = GetGlobalCapacity();
        while (_globalUsed < globalCap && _waitingHosts.Count > 0)
        {
            var bestIndex = -1;
            var bestUsed = int.MaxValue;
            var bestSeq = long.MaxValue;
            for (var i = 0; i < _waitingHosts.Count; i++)
            {
                var candidate = _waitingHosts[i];
                var first = candidate.Waiters.First;
                if (first is null) continue;
                var hostCap = GetHostCapacity(candidate.Host, globalCap);
                if (candidate.Used >= hostCap) continue;
                if (candidate.Used < bestUsed || (candidate.Used == bestUsed && first.Value.Sequence < bestSeq))
                {
                    bestIndex = i;
                    bestUsed = candidate.Used;
                    bestSeq = first.Value.Sequence;
                }
            }
            if (bestIndex < 0) break;

            var chosenSlot = _waitingHosts[bestIndex];
            var chosenNode = chosenSlot.Waiters.First!;
            var chosen = chosenNode.Value;
            chosenSlot.Waiters.RemoveFirst();
            if (chosenSlot.Waiters.Count == 0)
            {
                chosenSlot.IsWaiting = false;
                _waitingHosts.RemoveAt(bestIndex);
            }
            _globalUsed++;
            chosenSlot.Used++;
            chosen.Assigned = true;
            DownloadResourceManager.IncrementActiveConnection();
            waitersToWake ??= [];
            waitersToWake.Add(chosen);
        }
    }

    private bool HasHigherPriorityWaiterLocked(HostSlot slot, int globalCap)
    {
        if (_waitingHosts.Count == 0 || _globalUsed >= globalCap) return false;
        if (slot.Waiters.Count > 0) return true;
        foreach (var candidate in _waitingHosts)
        {
            if (candidate.Used >= slot.Used) continue;
            var hostCap = GetHostCapacity(candidate.Host, globalCap);
            if (candidate.Used < hostCap)
                return true;
        }
        return false;
    }

    private HostSlot GetOrCreateSlotLocked(string host)
    {
        if (_hosts.TryGetValue(host, out var existing))
            return existing;
        var created = new HostSlot(host);
        _hosts[host] = created;
        return created;
    }

    private void CleanupSlotIfUnusedLocked(HostSlot slot)
    {
        if (slot.Refs == 0 && slot.Used == 0)
            _hosts.Remove(slot.Host);
    }

    private static void WakeWaiters(List<ConnectionWaiter>? waitersToWake)
    {
        if (waitersToWake is null) return;
        foreach (var waiter in waitersToWake)
            waiter.Tcs.TrySetResult();
    }

    private static int GetGlobalCapacity() => Math.Clamp(ModNet.NetTaskConnectionLimit, 1, ModNet.NetTaskConnectionLimitMax);
    private static int GetHostCapacity(string host, int globalCap) =>
        Math.Max(1, Math.Min(ModNet.NetTaskConnectionsPerHostLimit, DownloadSourcePolicy.GetHostConnectionLimit(host, globalCap)));

    internal sealed class HostSlot(string host)
    {
        public string Host { get; } = host;
        public int Used { get; set; }
        public int Refs { get; set; }
        public bool IsWaiting { get; set; }
        public LinkedList<ConnectionWaiter> Waiters { get; } = new();
    }

    internal sealed class ConnectionWaiter(HostSlot slot, long sequence)
    {
        public HostSlot Slot { get; } = slot;
        public long Sequence { get; } = sequence;
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<ConnectionWaiter>? Node { get; set; }
        public bool Assigned { get; set; }
    }
}

internal sealed class DownloadConnectionLease(DualConnectionQuota quota, DualConnectionQuota.HostSlot slot) : IDisposable
{
    private DualConnectionQuota? _quota = quota;

    public void Dispose()
    {
        Interlocked.Exchange(ref _quota, null)?.Release(slot);
    }
}

internal sealed class DownloadBufferLease(DownloadQuotaLease lase, byte[] buffer) : IDisposable
{
    public byte[] Buffer { get; } = buffer;
    public int Length => Buffer.Length;


    /// <inheritdoc />
    public void Dispose()
    {
        ArrayPool<byte>.Shared.Return(Buffer);
        lase.Dispose();
    }
}

internal sealed class DownloadQuotaLease : IDisposable
{
    private AsyncQuota? _quota;
    private readonly long _amount;

    internal DownloadQuotaLease(AsyncQuota quota, long amount)
    {
        _quota = quota;
        _amount = amount;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _quota, null)?.Release(_amount);
    }
}

internal sealed class AsyncQuota
{
    private readonly Lock _lock = new();
    private readonly LinkedList<QuotaWaiter> _waiters = new();
    private long _used;

    public async ValueTask<DownloadQuotaLease> AcquireAsync(long amount, Func<long> getCapacity,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        QuotaWaiter waiter;
        lock (_lock)
        {
            var capacity = Math.Max(amount, getCapacity());
            if (_waiters.Count == 0 && _used + amount <= capacity)
            {
                _used += amount;
                return new DownloadQuotaLease(this, amount);
            }

            waiter = new QuotaWaiter(amount, getCapacity);
            waiter.Node = _waiters.AddLast(waiter);
        }

        try
        {
            await waiter.Tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new DownloadQuotaLease(this, amount);
        }
        catch
        {
            lock (_lock)
            {
                if (waiter.Node?.List is not null)
                {
                    _waiters.Remove(waiter.Node);
                }
                else if (waiter.Assigned)
                {
                    _used = Math.Max(0, _used - amount);
                    PromoteWaitersLocked();
                }
            }
            throw;
        }
    }

    public void Release(long amount)
    {
        List<QuotaWaiter> waitersToWake = [];
        lock (_lock)
        {
            _used = Math.Max(0, _used - amount);
            PromoteWaitersLocked(waitersToWake);
        }

        foreach (var waiter in waitersToWake)
            waiter.Tcs.TrySetResult();
    }

    public void NotifyCapacityChanged()
    {
        List<QuotaWaiter> waitersToWake = [];
        lock (_lock)
        {
            PromoteWaitersLocked(waitersToWake);
        }

        foreach (var waiter in waitersToWake)
            waiter.Tcs.TrySetResult();
    }

    private void PromoteWaitersLocked(List<QuotaWaiter>? waitersToWake = null)
    {
        var current = _waiters.First;
        while (current is not null)
        {
            var waiter = current.Value;
            var capacity = Math.Max(waiter.Amount, waiter.GetCapacity());
            if (_used + waiter.Amount <= capacity)
            {
                _used += waiter.Amount;
                waiter.Assigned = true;
                var next = current.Next;
                _waiters.Remove(current);
                if (waitersToWake is not null)
                    waitersToWake.Add(waiter);
                else
                    waiter.Tcs.TrySetResult();
                current = next;
            }
            else
            {
                break;
            }
        }
    }

    private sealed class QuotaWaiter(long amount, Func<long> getCapacity)
    {
        public long Amount { get; } = amount;
        public Func<long> GetCapacity { get; } = getCapacity;
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<QuotaWaiter>? Node { get; set; }
        public bool Assigned { get; set; }
    }
}
