using System.Buffers.Binary;  // 大端读写(BinaryPrimitives)

using ZincXManagerShared.Security.NetGuard;  // NetGuardLimits

namespace ZincXManagerShared.Network;

/// <summary>
/// 网络包:16 字节包头(大端)+ 负载。
///
/// <code>
///  偏移 长度 字段    作用
///   0    8   Id     消息 id,回包时原样带回,用来配对请求与响应
///   8    2   Type   消息类型,由业务约定(如 1000/1001 握手、2000 身份包、3000/3001 客户端上线)
///  10    2   Flags  标志位,留给压缩/加密
///  12    4   Length 负载长度
///  16    N   Data   负载
/// </code>
///
/// 发送用 <see cref="ToBytes"/>，接收用 <see cref="ReadAsync(Stream, CancellationToken)"/>。
/// </summary>
public class Packet
{
    /// <summary>包头固定长度。</summary>
    public const int HeaderSize = 16;

    /// <summary>负载上限为 10 MiB；在分配缓冲前拒绝超限包。</summary>
    public const int MaxPayloadLength = (int)NetGuardLimits.NormalPayloadLimit;

    /// <summary>读到首字节后的默认读包总时限。</summary>
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(30);

    private const int InitialPayloadCapacity = 64 * 1024;

    private readonly ulong _id;      // 64-bit message id
    private readonly ushort _type;   // 16-bit message type
    private readonly ushort _flags;  // 16-bit message flags, default = 0
    private readonly uint _length;   // 32-bit data length
    private readonly byte[] _data;   // n-bit data (n = _length)

    /// <summary>消息 id;回包时原样带回,用于配对请求与响应。</summary>
    public ulong Id => _id;

    /// <summary>消息类型,handler 里靠它分派。</summary>
    public ushort Type => _type;

    /// <summary>标志位,默认 0。</summary>
    public ushort Flags => _flags;

    /// <summary>负载长度(等于 <see cref="Data"/>.Length)。</summary>
    public uint Length => _length;

    /// <summary>负载数据;没有负载时是空数组,不会是 null。</summary>
    public byte[] Data => _data;

    /// <summary>构造一个不带标志位的包。</summary>
    public Packet(ulong id, ushort type, byte[] data)
    {
        _id = id;
        _type = type;
        _flags = 0;
        _length = (uint) data.Length;
        _data = data;
    }

    /// <summary>构造一个带标志位的包。</summary>
    public Packet(ulong id, ushort type, byte[] data, ushort flags)
    {
        _id = id;
        _type = type;
        _flags = flags;
        _length = (uint) data.Length;
        _data = data;
    }

    /// <summary>打包:拼成"16 字节包头 + 负载"的字节数组,直接写进网络流。</summary>
    public byte[] ToBytes()
    {
        var combined = new byte[HeaderSize + _length];
        BinaryPrimitives.WriteUInt64BigEndian(combined.AsSpan(0, 8), _id);
        BinaryPrimitives.WriteUInt16BigEndian(combined.AsSpan(8, 2), _type);
        BinaryPrimitives.WriteUInt16BigEndian(combined.AsSpan(10, 2), _flags);
        BinaryPrimitives.WriteUInt32BigEndian(combined.AsSpan(12, 4), _length);
        _data.AsSpan().CopyTo(combined.AsSpan(HeaderSize));
        return combined;
    }

    /// <summary>读取完整网络包；首字节到达后使用默认总时限。</summary>
    /// <exception cref="EndOfStreamException">读取完整包前流已结束。</exception>
    /// <exception cref="PacketPayloadTooLargeException">负载长度超过 <see cref="MaxPayloadLength"/>。</exception>
    /// <exception cref="PacketReadTimeoutException">首字节到达后未在总时限内读满。</exception>
    public static Task<Packet> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
        => ReadAsync(stream, DefaultReadTimeout, cancellationToken);

    /// <summary>读取完整网络包；剩余包头与负载共用首字节到达后的时限。</summary>
    internal static async Task<Packet> ReadAsync(Stream stream, TimeSpan readTimeout, CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header.AsMemory(0, 1), cancellationToken);

        using var timeout = new CancellationTokenSource(readTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await stream.ReadExactlyAsync(header.AsMemory(1), linked.Token);
            linked.Token.ThrowIfCancellationRequested();

            var id = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(0, 8));
            var type = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(8, 2));
            var flags = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(10, 2));
            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12, 4));
            if (length > MaxPayloadLength)
                throw new PacketPayloadTooLargeException(length);

            var data = await ReadPayloadAsync(stream, (int)length, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return new Packet(id, type, data, flags);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PacketReadTimeoutException(ex);
        }
    }

    private static async Task<byte[]> ReadPayloadAsync(Stream stream, int length, CancellationToken cancellationToken)
    {
        if (length == 0) return [];

        var data = new byte[Math.Min(length, InitialPayloadCapacity)];
        var received = 0;
        while (received < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (received == data.Length)
                Array.Resize(ref data, Math.Min(length, data.Length * 2));

            var count = data.Length - received;
            await stream.ReadExactlyAsync(data.AsMemory(received, count), cancellationToken);
            received += count;
        }
        return data;
    }
}

/// <summary>网络包首字节到达后未在总时限内读满。</summary>
public sealed class PacketReadTimeoutException : TimeoutException
{
    /// <summary>保留读包取消的原始异常。</summary>
    internal PacketReadTimeoutException(OperationCanceledException innerException)
        : base("网络包读取超时。", innerException) { }
}
