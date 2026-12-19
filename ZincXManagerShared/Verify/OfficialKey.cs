using System;
using System.Collections.Generic;
using System.Text;

namespace ZincXManagerShared.Verify;

internal static class OfficialKey
{
    private const byte Seed = 0x5B;
    private static string? _cached;

    private static readonly string[] Parts =
    [
        "Fh0wLB4sAhMQNAESITFrGBoKAhIQNAESITFrHxoKOB8=",
        "CjwaHhkpcBgLAzZoLj4JMB43NGszIxo/AWgpMCIzNms=",
        "MCt0MC0BGCM/HBcDOQsJInAUDi82MxJvLhguaDotaS8=",
        "FioxbWMyHGpjCgoIPBApGAgQEQgIOCkrIQpmZg==",
    ];

    public static string Create()
    {
        if (_cached is not null) { return _cached; }

        var bytes = new List<byte>();
        foreach (var part in Parts)
        {
            foreach (var b in Convert.FromBase64String(part)) { bytes.Add((byte)(b ^ Seed)); }
        }

        _cached = Encoding.UTF8.GetString(bytes.ToArray());
        return _cached;
    }
}
