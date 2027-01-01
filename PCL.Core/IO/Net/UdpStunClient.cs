using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.IO.Net;

public enum StunMappingBehavior
{
    Unknown,
    UnsupportedServer,
    Direct,
    EndpointIndependent,
    AddressDependent,
    AddressAndPortDependent,
    Fail
}

public enum StunFilteringBehavior
{
    Unknown,
    UnsupportedServer,
    EndpointIndependent,
    AddressDependent,
    AddressAndPortDependent,
    None
}

public readonly record struct StunProbeResult(
    StunMappingBehavior MappingBehavior,
    StunFilteringBehavior FilteringBehavior);

internal readonly record struct StunBindingResponse(
    IPEndPoint? MappedEndPoint,
    IPEndPoint? OtherEndPoint,
    IPEndPoint? ResponseOrigin);

public static class UdpStunClient
{
    internal const uint MagicCookie = 0x2112A442u;
    internal const int HeaderLength = 20;
    internal const int TransactionIdLength = 12;

    private const ushort BindingRequestType = 0x0001;
    private const ushort BindingSuccessResponseType = 0x0101;

    private const ushort AttrMappedAddress = 0x0001;
    private const ushort AttrChangeRequest = 0x0003;
    private const ushort AttrChangedAddress = 0x0005;
    private const ushort AttrXorMappedAddress = 0x0020;
    private const ushort AttrResponseOrigin = 0x802B;
    private const ushort AttrOtherAddress = 0x802C;

    private const uint ChangeIpFlag = 0x04;
    private const uint ChangePortFlag = 0x02;

    private static readonly TimeSpan DefaultReceiveTimeout = TimeSpan.FromSeconds(3);
    private const int DefaultAttempts = 2;

    public static async Task<StunProbeResult> QueryAsync(
        IPEndPoint server,
        IPEndPoint? localEndPoint = null,
        TimeSpan? receiveTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (cancellationToken.IsCancellationRequested)
            return new StunProbeResult(StunMappingBehavior.Unknown, StunFilteringBehavior.Unknown);

        var timeout = receiveTimeout is { } t && t > TimeSpan.Zero ? t : DefaultReceiveTimeout;
        var bindEndPoint = localEndPoint is not null && localEndPoint.AddressFamily == server.AddressFamily
            ? localEndPoint
            : new IPEndPoint(
                server.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
                0);

        try
        {
            using var socket = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(bindEndPoint);

            var localPort = (socket.LocalEndPoint as IPEndPoint)?.Port ?? 0;
            var localIp = TryGetLocalIpForServer(server);

            var test1 = await SendAndReceiveAsync(socket, server, false, false, timeout, cancellationToken)
                .ConfigureAwait(false);
            if (test1?.MappedEndPoint is null)
                return new StunProbeResult(StunMappingBehavior.Unknown, StunFilteringBehavior.Unknown);

            var other = test1.Value.OtherEndPoint;
            if (other is null || other.Address.Equals(server.Address) || other.Port == server.Port)
                return new StunProbeResult(StunMappingBehavior.UnsupportedServer, StunFilteringBehavior.UnsupportedServer);

            if (localIp is not null && test1.Value.MappedEndPoint.Equals(new IPEndPoint(localIp, localPort)))
                return new StunProbeResult(StunMappingBehavior.Direct, StunFilteringBehavior.None);

            var mapping = await ProbeMappingAsync(socket, server, other, test1.Value.MappedEndPoint, timeout, cancellationToken)
                .ConfigureAwait(false);
            var filtering = await ProbeFilteringAsync(socket, server, timeout, cancellationToken)
                .ConfigureAwait(false);

            return new StunProbeResult(mapping, filtering);
        }
        catch (OperationCanceledException)
        {
            return new StunProbeResult(StunMappingBehavior.Unknown, StunFilteringBehavior.Unknown);
        }
        catch (SocketException)
        {
            return new StunProbeResult(StunMappingBehavior.Unknown, StunFilteringBehavior.Unknown);
        }
        catch (ObjectDisposedException)
        {
            return new StunProbeResult(StunMappingBehavior.Unknown, StunFilteringBehavior.Unknown);
        }
    }

    private static async Task<StunMappingBehavior> ProbeMappingAsync(
        Socket socket,
        IPEndPoint server,
        IPEndPoint other,
        IPEndPoint mapped1,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var altAddressSamePort = new IPEndPoint(other.Address, server.Port);
        var test2 = await SendAndReceiveAsync(socket, altAddressSamePort, false, false, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (test2?.MappedEndPoint is null)
            return StunMappingBehavior.Fail;

        if (test2.Value.MappedEndPoint.Equals(mapped1))
            return StunMappingBehavior.EndpointIndependent;

        var test3 = await SendAndReceiveAsync(socket, other, false, false, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (test3?.MappedEndPoint is null)
            return StunMappingBehavior.Fail;

        return test3.Value.MappedEndPoint.Equals(test2.Value.MappedEndPoint)
            ? StunMappingBehavior.AddressDependent
            : StunMappingBehavior.AddressAndPortDependent;
    }

    private static async Task<StunFilteringBehavior> ProbeFilteringAsync(
        Socket socket,
        IPEndPoint server,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var test2 = await SendAndReceiveAsync(socket, server, true, true, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (test2 is not null)
        {
            if (test2.Value.ResponseOrigin is not null &&
                (test2.Value.ResponseOrigin.Address.Equals(server.Address) ||
                 test2.Value.ResponseOrigin.Port == server.Port))
            {
                return StunFilteringBehavior.UnsupportedServer;
            }
            return StunFilteringBehavior.EndpointIndependent;
        }

        if (cancellationToken.IsCancellationRequested)
            return StunFilteringBehavior.Unknown;

        var test3 = await SendAndReceiveAsync(socket, server, false, true, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (test3 is not null)
        {
            if (test3.Value.ResponseOrigin is not null && test3.Value.ResponseOrigin.Port == server.Port)
                return StunFilteringBehavior.UnsupportedServer;
            return StunFilteringBehavior.AddressDependent;
        }

        return cancellationToken.IsCancellationRequested
            ? StunFilteringBehavior.Unknown
            : StunFilteringBehavior.AddressAndPortDependent;
    }

    private static async Task<StunBindingResponse?> SendAndReceiveAsync(
        Socket socket,
        IPEndPoint target,
        bool changeIp,
        bool changePort,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var transactionId = new byte[TransactionIdLength];
        RandomNumberGenerator.Fill(transactionId);
        var request = BuildBindingRequest(transactionId, changeIp, changePort);
        var receiveBuffer = new byte[1500];
        var anyRemote = new IPEndPoint(
            target.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any,
            0);

        for (var attempt = 0; attempt < DefaultAttempts; attempt++)
        {
            if (cancellationToken.IsCancellationRequested)
                return null;

            await socket.SendToAsync(request, SocketFlags.None, target, cancellationToken).ConfigureAwait(false);

            var start = Stopwatch.GetTimestamp();
            while (true)
            {
                var remaining = timeout - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero)
                    break;

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(remaining);
                try
                {
                    var received = await socket.ReceiveFromAsync(receiveBuffer, SocketFlags.None, anyRemote, cts.Token)
                        .ConfigureAwait(false);
                    if (TryParseBindingResponse(receiveBuffer.AsSpan(0, received.ReceivedBytes), transactionId, out var parsed))
                        return parsed;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    internal static byte[] BuildBindingRequest(
        ReadOnlySpan<byte> transactionId,
        bool changeIp = false,
        bool changePort = false)
    {
        if (transactionId.Length != TransactionIdLength)
            throw new ArgumentException($"Transaction ID must be {TransactionIdLength} bytes.", nameof(transactionId));

        var includeChangeRequest = changeIp || changePort;
        var attrLength = includeChangeRequest ? 8 : 0;
        var packet = new byte[HeaderLength + attrLength];

        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequestType);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)attrLength);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, TransactionIdLength));

        if (includeChangeRequest)
        {
            var flags = (changeIp ? ChangeIpFlag : 0u) | (changePort ? ChangePortFlag : 0u);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(HeaderLength, 2), AttrChangeRequest);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(HeaderLength + 2, 2), 4);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderLength + 4, 4), flags);
        }

        return packet;
    }

    internal static bool TryParseBindingResponse(
        ReadOnlySpan<byte> response,
        ReadOnlySpan<byte> expectedTransactionId,
        out StunBindingResponse result)
    {
        result = default;
        if (response.Length < HeaderLength || expectedTransactionId.Length != TransactionIdLength)
            return false;

        var msgType = BinaryPrimitives.ReadUInt16BigEndian(response[..2]);
        var msgLength = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(2, 2));
        var cookie = BinaryPrimitives.ReadUInt32BigEndian(response.Slice(4, 4));
        if (msgType != BindingSuccessResponseType || cookie != MagicCookie)
            return false;

        if (!response.Slice(8, TransactionIdLength).SequenceEqual(expectedTransactionId))
            return false;

        if (HeaderLength + msgLength > response.Length)
            return false;

        IPEndPoint? xorMapped = null;
        IPEndPoint? mapped = null;
        IPEndPoint? other = null;
        IPEndPoint? changed = null;
        IPEndPoint? responseOrigin = null;

        var offset = HeaderLength;
        var end = HeaderLength + msgLength;
        while (offset + 4 <= end)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(offset + 2, 2));
            offset += 4;

            if (offset + attrLen > end)
                break;

            var value = response.Slice(offset, attrLen);
            switch (attrType)
            {
                case AttrXorMappedAddress:
                    if (TryParseAddress(value, expectedTransactionId, xor: true, out var xep))
                        xorMapped = xep;
                    break;
                case AttrMappedAddress:
                    if (TryParseAddress(value, expectedTransactionId, xor: false, out var mep))
                        mapped = mep;
                    break;
                case AttrOtherAddress:
                    if (TryParseAddress(value, expectedTransactionId, xor: false, out var oep))
                        other = oep;
                    break;
                case AttrChangedAddress:
                    if (TryParseAddress(value, expectedTransactionId, xor: false, out var cep))
                        changed = cep;
                    break;
                case AttrResponseOrigin:
                    if (TryParseAddress(value, expectedTransactionId, xor: false, out var rep))
                        responseOrigin = rep;
                    break;
            }

            offset += (attrLen + 3) & ~3;
        }

        result = new StunBindingResponse(xorMapped ?? mapped, other ?? changed, responseOrigin);
        return true;
    }

    private static bool TryParseAddress(
        ReadOnlySpan<byte> value,
        ReadOnlySpan<byte> transactionId,
        bool xor,
        out IPEndPoint? endPoint)
    {
        endPoint = null;
        if (value.Length < 4)
            return false;

        var family = value[1];
        var port = BinaryPrimitives.ReadUInt16BigEndian(value.Slice(2, 2));
        if (xor)
            port ^= (ushort)(MagicCookie >> 16);

        if (family == 0x01)
        {
            if (value.Length != 8)
                return false;

            Span<byte> addr = stackalloc byte[4];
            value.Slice(4, 4).CopyTo(addr);
            if (xor)
            {
                Span<byte> cookieBytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(cookieBytes, MagicCookie);
                for (var i = 0; i < 4; i++)
                    addr[i] ^= cookieBytes[i];
            }

            endPoint = new IPEndPoint(new IPAddress(addr), port);
            return true;
        }

        if (family == 0x02)
        {
            if (value.Length != 20)
                return false;

            Span<byte> addr = stackalloc byte[16];
            value.Slice(4, 16).CopyTo(addr);
            if (xor)
            {
                Span<byte> mask = stackalloc byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(mask[..4], MagicCookie);
                transactionId.CopyTo(mask[4..]);
                for (var i = 0; i < 16; i++)
                    addr[i] ^= mask[i];
            }

            endPoint = new IPEndPoint(new IPAddress(addr), port);
            return true;
        }

        return false;
    }

    private static IPAddress? TryGetLocalIpForServer(IPEndPoint server)
    {
        try
        {
            using var probe = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(server);
            return (probe.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return null;
        }
    }
}
