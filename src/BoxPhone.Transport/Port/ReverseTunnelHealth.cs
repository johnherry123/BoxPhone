// ===========================================================================
// BoxPhone.Transport.Port — ReverseTunnelHealth (pure logic, unit-tested)
//
// `adb reverse` mappings live inside adbd on the phone. A USB glitch of a few
// milliseconds makes adbd restart and silently drop every mapping without any
// error on the PC side. The heartbeat compares `reverse:list-forward` with the
// mappings we expect and reports what is missing.
// ===========================================================================
using System.Text.RegularExpressions;

namespace BoxPhone.Transport.Port;

public static partial class ReverseTunnelHealth
{
    /// <summary>Phone-side ports that must always forward to the per-device PC bridge port.</summary>
    public static readonly int[] RequiredPhonePorts = [10800, 1080];

    [GeneratedRegex(@"tcp:(\d+)\s+tcp:(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex MappingRegex();

    /// <summary>Parses output such as "(reverse) tcp:10800 tcp:10801\n" into (phone, pc) pairs.</summary>
    public static IReadOnlyList<(int PhonePort, int PcPort)> ParseReverseList(string? payload)
    {
        var list = new List<(int, int)>();
        if (string.IsNullOrWhiteSpace(payload)) return list;

        foreach (Match m in MappingRegex().Matches(payload))
        {
            if (int.TryParse(m.Groups[1].Value, out int phone) &&
                int.TryParse(m.Groups[2].Value, out int pc))
                list.Add((phone, pc));
        }
        return list;
    }

    /// <summary>Returns the phone ports whose mapping to <paramref name="pcPort"/> is missing or points elsewhere.</summary>
    public static IReadOnlyList<int> FindMissing(
        IReadOnlyList<(int PhonePort, int PcPort)> actual, int pcPort)
    {
        var missing = new List<int>();
        foreach (int phonePort in RequiredPhonePorts)
        {
            bool ok = false;
            foreach (var (p, pc) in actual)
                if (p == phonePort && pc == pcPort) { ok = true; break; }
            if (!ok) missing.Add(phonePort);
        }
        return missing;
    }
}
