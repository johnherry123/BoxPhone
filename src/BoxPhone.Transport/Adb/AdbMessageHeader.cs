namespace BoxPhone.Transport.Adb;

/// <summary>24-byte binary ADB message header (little-endian).</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct AdbMessageHeader
{
    public uint Command;    // AdbCommand
    public uint Arg0;
    public uint Arg1;
    public uint DataLength;
    public uint DataCrc32;
    public uint Magic;      // Command ^ 0xFFFFFFFF

    public static AdbMessageHeader Create(AdbCommand cmd, uint arg0, uint arg1,
                                           ReadOnlySpan<byte> data)
    {
        uint crc = ComputeCrc32(data);
        return new AdbMessageHeader
        {
            Command    = (uint)cmd,
            Arg0       = arg0,
            Arg1       = arg1,
            DataLength = (uint)data.Length,
            DataCrc32  = crc,
            Magic      = (uint)cmd ^ 0xFFFFFFFF
        };
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (byte b in data) crc += b;
        return crc;
    }

    public readonly bool IsValid() => (Command ^ Magic) == 0xFFFFFFFF;
}
