namespace ZincXManagerShared.Network;

/// <summary>包头声明的负载超出读取上限。</summary>
public sealed class PacketPayloadTooLargeException : IOException
{
    /// <summary>包头中声明的负载字节数。</summary>
    public uint DeclaredLength { get; }

    /// <summary>记录未读取的声明负载长度。</summary>
    public PacketPayloadTooLargeException(uint declaredLength)
        : base($"包负载长度非法：{declaredLength} 字节（上限 {Packet.MaxPayloadLength} 字节）")
    {
        DeclaredLength = declaredLength;
    }
}
