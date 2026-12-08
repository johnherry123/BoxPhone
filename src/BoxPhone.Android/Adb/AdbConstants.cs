// ===========================================================================
// BoxPhone.Android.Adb — ADB Wire Protocol Constants & Types
// RFC: https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/main/OVERVIEW.TXT
// scrcpy protocol: https://github.com/Genymobile/scrcpy/blob/master/server/src/main/java/com/genymobile/scrcpy/
// ===========================================================================
namespace BoxPhone.Android.Adb;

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
    // Patched in tools/scrcpy-server.jar from "scrcpy" -> "scrdsp" so /proc/net/unix never exposes @scrcpy_*
    public const string ScrcpySocketPrefix = "localabstract:scrdsp_";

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
    public const int    ScrcpyMaxSize      = 1080;      // ~526x1080 crisp portrait UI text tuned for Cloudflare tunnel
    public const int    ScrcpyMaxFps       = 24;        // 24 FPS smooth over Cloudflare/4G
    public const int    ScrcpyBitRate      = 2_200_000; // 2.2 Mbps with 1s IDR interval to prevent tunnel congestion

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

    // UHID bus type & realistic physical device metadata (BUS_I2C = 0x18 replaces BUS_VIRTUAL = 0x06)
    public const ushort UhidBusI2c                   = 0x0018;
    public const string DefaultUhidTouchName         = "synaptics_dsx";
    public const ushort DefaultUhidTouchVendorId     = 0x06CB;
    public const ushort DefaultUhidTouchProductId    = 0x7E7E;
    public const string DefaultUhidKeyboardName      = "gpio-keys";
    public const ushort DefaultUhidKeyboardVendorId  = 0x0001;
    public const ushort DefaultUhidKeyboardProductId = 0x0001;
    // HID Multi-Touch report descriptor (Usage Page 0x0D Digitizer, Usage 0x04 Touch Screen).
    // Including Contact Identifier (0x51) + Contact Count (0x54) assigns HID_GROUP_MULTITOUCH
    // so the Linux kernel binds hid-multitouch, sets INPUT_PROP_DIRECT (TOUCH_SCREEN / mode - DIRECT),
    // and emits standard ABS_MT_* events without needing any device-specific .idc file.
    // Report layout (8 bytes, no Report ID):
    //   [0]    bit 0 = Tip Switch (1=down/move, 0=up), bits 1..7 = 0
    //   [1]    Contact Identifier (0..9 -> ABS_MT_TRACKING_ID / slot)
    //   [2]    Tip Pressure (0..255 -> ABS_MT_PRESSURE)
    //   [3..4] X (0..32767 uint16 LE -> ABS_MT_POSITION_X)
    //   [5..6] Y (0..32767 uint16 LE -> ABS_MT_POSITION_Y)
    //   [7]    Contact Count (1)
    public static readonly byte[] UhidTouchscreenDescriptor = [
        0x05, 0x0d,        // Usage Page (Digitizer)
        0x09, 0x04,        // Usage (Touch Screen) -> hid-multitouch sets INPUT_PROP_DIRECT
        0xa1, 0x01,        // Collection (Application)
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
        0x25, 0x09,        //     Logical Maximum (9)
        0x75, 0x08,        //     Report Size (8)
        0x95, 0x01,        //     Report Count (1)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x09, 0x30,        //     Usage (Tip Pressure)
        0x26, 0xff, 0x00,  //     Logical Maximum (255)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0x05, 0x01,        //     Usage Page (Generic Desktop)
        0x09, 0x30,        //     Usage (X)
        0x09, 0x31,        //     Usage (Y)
        0x26, 0xff, 0x7f,  //     Logical Maximum (32767)
        0x75, 0x10,        //     Report Size (16)
        0x95, 0x02,        //     Report Count (2)
        0x81, 0x02,        //     Input (Data,Var,Abs)
        0xc0,              //   End Collection
        0x05, 0x0d,        //   Usage Page (Digitizer)
        0x09, 0x54,        //   Usage (Contact Count)
        0x15, 0x00,        //   Logical Minimum (0)
        0x25, 0x0a,        //   Logical Maximum (10)
        0x75, 0x08,        //   Report Size (8)
        0x95, 0x01,        //   Report Count (1)
        0x81, 0x02,        //   Input (Data,Var,Abs)
        0xc0               // End Collection
    ];

    // Standard 8-byte Boot Keyboard HID Report Descriptor (Usage Page 0x01 Generic Desktop, Usage 0x06 Keyboard).
    // Report layout (8 bytes):
    //   [0]    Modifier bits (bit 1 = 0x02 Left Shift)
    //   [1]    Reserved (0x00)
    //   [2..7] Up to 6 simultaneous HID Usage IDs (0x04..0x65)
    public static readonly byte[] UhidKeyboardDescriptor = [
        0x05, 0x01,        // Usage Page (Generic Desktop)
        0x09, 0x06,        // Usage (Keyboard)
        0xa1, 0x01,        // Collection (Application)
        0x05, 0x07,        //   Usage Page (Key Codes)
        0x19, 0xe0,        //   Usage Minimum (224 - Left Control)
        0x29, 0xe7,        //   Usage Maximum (231 - Right GUI)
        0x15, 0x00,        //   Logical Minimum (0)
        0x25, 0x01,        //   Logical Maximum (1)
        0x75, 0x01,        //   Report Size (1)
        0x95, 0x08,        //   Report Count (8)
        0x81, 0x02,        //   Input (Data,Var,Abs) - Modifier byte
        0x95, 0x01,        //   Report Count (1)
        0x75, 0x08,        //   Report Size (8)
        0x81, 0x01,        //   Input (Const) - Reserved byte
        0x95, 0x06,        //   Report Count (6)
        0x75, 0x08,        //   Report Size (8)
        0x15, 0x00,        //   Logical Minimum (0)
        0x25, 0x65,        //   Logical Maximum (101)
        0x05, 0x07,        //   Usage Page (Key Codes)
        0x19, 0x00,        //   Usage Minimum (0)
        0x29, 0x65,        //   Usage Maximum (101)
        0x81, 0x00,        //   Input (Data,Ary,Abs) - Key array (6 bytes)
        0xc0               // End Collection
    ];
}
