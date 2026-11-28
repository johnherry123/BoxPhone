// ===========================================================================
// BoxPhone.Transport.Adb — ADB Wire Protocol Constants & Types
// RFC: https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/main/OVERVIEW.TXT
// scrcpy protocol: https://github.com/Genymobile/scrcpy/blob/master/server/src/main/java/com/genymobile/scrcpy/
// ===========================================================================
namespace BoxPhone.Transport.Adb;

/// <summary>Static constants for the ADB wire protocol and scrcpy server.</summary>
internal static class AdbConstants
{
    // ---- ADB daemon -----------------------------------------------------------
    public const string AdbServerHost      = "127.0.0.1";
    public const int    AdbServerPort      = 5037;
    public const int    ConnectRetryMs     = 500;
    public const int    ConnectMaxRetries  = 6;
    public const int    AdbHeaderSize      = 24;
    public const int    AdbVersion         = 0x01000000;
    public const int    AdbMaxData         = 1024 * 1024;  // 1 MB

    // ---- scrcpy-server --------------------------------------------------------
    public const string ScrcpyServerPath   = "/data/local/tmp/scrcpy-server.jar";
    public const string ScrcpyServerClass  = "com.genymobile.scrcpy.Server";
    public const string ScrcpyVersion      = "5.0.1";

    // Local abstract socket name that scrcpy-server listens on (per device via scid)
    // PC connects to this via ADB forward or localabstract.
    public const string ScrcpySocketPrefix = "localabstract:scrcpy_";

    // Default port when using tunnel_forward mode (server connects to PC).
    // With tunnel_forward=true (server listens), we use localabstract socket.
    public const int    ScrcpyVideoPort    = 27183;
    public const int    ScrcpyControlPort  = 27184;

    // scrcpy frame meta: 12 bytes = 8 (PTS + flags) + 4 (packet size)
    // scrcpy 3.x uses bit 63 for config; scrcpy 5.x uses bit 62 for config and bit 61 for keyframe.
    public const ulong  ScrcpyConfigPacketFlag   = 1UL << 63;
    public const ulong  ScrcpyConfigPacketMask   = (1UL << 63) | (1UL << 62);
    public const ulong  ScrcpyKeyFramePacketMask = 1UL << 61;
    public const ulong  ScrcpyPtsMask            = 0x1FFF_FFFF_FFFF_FFFFUL;

    // scrcpy server startup args
    public const string ScrcpyLogLevel     = "info";
    public const int    ScrcpyMaxSize      = 720;       // 720p portrait — crisp UI text with minimal tunnel bufferbloat
    public const int    ScrcpyMaxFps       = 35;        // 35 FPS sweet spot over Cloudflare/4G: smooth swipe with 42% fewer packets
    public const int    ScrcpyBitRate      = 1_400_000; // 1.4 Mbps: zero congestion on mobile 4G & Cloudflare QUIC

    // scrcpy 5.x control message types (PC -> Device, binary, big-endian)
    public const byte   MsgInjectKeyEvent  = 0;
    public const byte   MsgInjectText      = 1;
    public const byte   MsgInjectTouch     = 2;
    public const byte   MsgBackOrScreenOn  = 4;
    public const byte   MsgSetClipboard    = 9;
    public const byte   MsgUhidCreate      = 12;
    public const byte   MsgUhidInput       = 13;
    public const byte   MsgResetVideo      = 17;

    // scrcpy device message types (Device -> PC on control socket, binary, big-endian)
    public const byte   DeviceMsgTypeClipboard    = 0;
    public const byte   DeviceMsgTypeAckClipboard = 1;
    public const byte   DeviceMsgTypeUhidOutput   = 2;
    public const int    MaxDeviceClipboardBytes   = 256 * 1024; // 256 KB safety cap

    // Android input device ID injected into UHID (matches scrcpy source)
    public const int    VirtualTouchscreenId = unchecked((int)0xFFFF_FFFF); // -1 signed

    // UHID bus type: BUS_VIRTUAL = 0x06
    public const ushort UhidBusVirtual    = 0x0006;
    // HID report descriptor for a generic single-touch touchscreen
    // (matches scrcpy's built-in descriptor for UHID path)
    // We embed it verbatim rather than constructing it at runtime.
    public static readonly byte[] UhidTouchscreenDescriptor = [
        0x05, 0x0d,        // Usage Page (Digitizer)
        0x09, 0x04,        // Usage (Touch Screen)
        0xa1, 0x01,        // Collection (Application)
        0x85, 0x01,        //   Report ID (1)
        0x09, 0x22,        //   Usage (Finger)
        0xa1, 0x02,        //   Collection (Logical)
        0x09, 0x42,        //     Usage (Tip Switch)
        0x15, 0x00,        //     Logical Minimum (0)
        0x25, 0x01,        //     Logical Maximum (1)
        0x75, 0x01,        //     Report Size (1)
        0x95, 0x01,        //     Report Count (1)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x95, 0x07,        //     Report Count (7)
        0x81, 0x03,        //     Input (Const,Var,Abs)
        0x09, 0x51,        //     Usage (Contact Identifier)
        0x25, 0x0f,        //     Logical Maximum (15)
        0x75, 0x08,        //     Report Size (8)
        0x95, 0x01,        //     Report Count (1)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x09, 0x30,        //     Usage (Tip Pressure)
        0x25, 0xff,        //     Logical Maximum (255)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x35, 0x00,        //     Physical Minimum (0)
        0x45, 0x00,        //     Physical Maximum (0)
        0x09, 0x32,        //     Usage (In Range)
        0x25, 0x01,        //     Logical Maximum (1)
        0x75, 0x01,        //     Report Size (1)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x95, 0x07,        //     Report Count (7)
        0x81, 0x03,        //     Input (Const,Var,Abs)
        0x05, 0x01,        //     Usage Page (Generic Desktop)
        0x09, 0x30,        //     Usage (X)
        0x75, 0x10,        //     Report Size (16)
        0x95, 0x01,        //     Report Count (1)
        0x26, 0xff, 0x7f,  //     Logical Maximum (32767)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x09, 0x31,        //     Usage (Y)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0xc0,              //   End Collection
        0x09, 0x54,        //   Usage (Contact Count)
        0x25, 0x05,        //   Logical Maximum (5)
        0x75, 0x08,        //   Report Size (8)
        0x95, 0x01,        //   Report Count (1)
        0x81, 0x02,        //   Input (Data,Var,Abs)
        0x85, 0x02,        //   Report ID (2)
        0x09, 0x55,        //   Usage (Contact Count Maximum)
        0x25, 0x05,        //   Logical Maximum (5)
        0x81, 0x02,        //   Input (Data,Var,Abs)
        0xc0               // End Collection
    ];
}

/// <summary>Command codes of the ADB wire protocol (binary transport).</summary>
public enum AdbCommand : uint
{
    Sync = 0x434e5953, // 'SYNC'
    Cnxn = 0x4e584e43, // 'CNXN'
    Auth = 0x48545541, // 'AUTH'
    Open = 0x4e45504f, // 'OPEN'
    Okay = 0x59414b4f, // 'OKAY'
    Clse = 0x45534c43, // 'CLSE'
    Wrte = 0x45545257, // 'WRTE'
}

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

/// <summary>ADB SYNC protocol opcodes (little-endian 4-byte ASCII).</summary>
public enum SyncOpcode : uint
{
    Stat = 0x54415453, // 'STAT'
    List = 0x5453494c, // 'LIST'
    Send = 0x444e4553, // 'SEND'
    Recv = 0x56434552, // 'RECV'
    Data = 0x41544144, // 'DATA'
    Done = 0x454e4f44, // 'DONE'
    Fail = 0x4c494146, // 'FAIL'
    Okay = 0x59414b4f, // 'OKAY'
}
