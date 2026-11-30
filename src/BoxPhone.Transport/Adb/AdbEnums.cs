namespace BoxPhone.Transport.Adb;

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
