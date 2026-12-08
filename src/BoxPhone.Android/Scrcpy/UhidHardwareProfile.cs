// ===========================================================================
// BoxPhone.Android.Scrcpy — Hardware-realistic UHID Input Profile Resolver
//
// Eliminates virtual/emulator fingerprints ("qwerty2", "scrcpy-kbd", VID/PID 0x0000,
// BUS_VIRTUAL=0x0006) by assigning physical I2C touch controller names and Linux
// hardware keyboard descriptors configurable per device model.
// ===========================================================================
using BoxPhone.Android.Adb;

namespace BoxPhone.Android.Scrcpy;

/// <summary>
/// Describes physical UHID input metadata registered via <c>/dev/uhid</c>.
/// </summary>
public sealed record UhidHardwareProfile(
    string TouchName         = AdbConstants.DefaultUhidTouchName,
    ushort TouchVendorId     = AdbConstants.DefaultUhidTouchVendorId,
    ushort TouchProductId    = AdbConstants.DefaultUhidTouchProductId,
    string KeyboardName      = AdbConstants.DefaultUhidKeyboardName,
    ushort KeyboardVendorId  = AdbConstants.DefaultUhidKeyboardVendorId,
    ushort KeyboardProductId = AdbConstants.DefaultUhidKeyboardProductId,
    ushort BusType           = AdbConstants.UhidBusI2c)
{
    public static UhidHardwareProfile Default { get; } = new();

    private static readonly (string Pattern, string TouchName, ushort VendorId, ushort ProductId)[] ModelRules =
    [
        ("crosshatch", "synaptics_dsx",   0x06CB, 0x7E7E),
        ("blueline",   "synaptics_dsx",   0x06CB, 0x7E7E),
        ("bonito",     "synaptics_dsx",   0x06CB, 0x7E7E),
        ("sargo",      "synaptics_dsx",   0x06CB, 0x7E7E),
        ("coral",      "synaptics_dsx",   0x06CB, 0x7E7E),
        ("flame",      "synaptics_dsx",   0x06CB, 0x7E7E),
        ("sunfish",    "synaptics_dsx",   0x06CB, 0x7E7E),
        ("redfin",     "synaptics_dsx",   0x06CB, 0x7E7E),
        ("barbet",     "synaptics_dsx",   0x06CB, 0x7E7E),
        ("pixel",      "synaptics_dsx",   0x06CB, 0x7E7E),
        ("google",     "synaptics_dsx",   0x06CB, 0x7E7E),
        ("sm-",        "sec_touchscreen", 0x04E8, 0x0201),
        ("galaxy",     "sec_touchscreen", 0x04E8, 0x0201),
        ("samsung",    "sec_touchscreen", 0x04E8, 0x0201),
        ("redmi",      "fts_ts",          0x0483, 0x9001),
        ("xiaomi",     "fts_ts",          0x0483, 0x9001),
        ("poco",       "fts_ts",          0x0483, 0x9001),
        ("ginkgo",     "fts_ts",          0x0483, 0x9001),
    ];

    private static readonly IReadOnlyDictionary<string, (ushort VendorId, ushort ProductId)> KnownControllers =
        new Dictionary<string, (ushort VendorId, ushort ProductId)>(StringComparer.OrdinalIgnoreCase)
        {
            ["synaptics_dsx"]   = (0x06CB, 0x7E7E),
            ["sec_touchscreen"] = (0x04E8, 0x0201),
            ["fts_ts"]          = (0x0483, 0x9001),
            ["goodix_ts"]       = (0x27C6, 0x0111),
            ["atmel_mxt_ts"]    = (0x03EB, 0x214E),
            ["novatek_ts"]      = (0x0603, 0x00F2),
        };

    private static readonly IReadOnlyDictionary<string, (ushort VendorId, ushort ProductId)> KnownKeyboards =
        new Dictionary<string, (ushort VendorId, ushort ProductId)>(StringComparer.OrdinalIgnoreCase)
        {
            ["gpio-keys"] = (0x0001, 0x0001),
            ["qpnp_pon"]  = (0x0001, 0x0002),
        };

    /// <summary>
    /// Resolves UHID touch controller &amp; hardware keyboard metadata for a physical Android device model.
    /// Defaults to <c>synaptics_dsx</c> (VID <c>0x06CB</c>, PID <c>0x7E7E</c>), <c>gpio-keys</c> (<c>0x0001</c>/<c>0x0001</c>),
    /// and <c>BUS_I2C</c> (<c>0x0018</c>).
    /// </summary>
    public static UhidHardwareProfile Resolve(
        string?                               model,
        string?                               manufacturer         = null,
        string?                               touchNameOverride    = null,
        IReadOnlyDictionary<string, string>?  modelTouchOverrides  = null,
        string?                               keyboardNameOverride = null)
    {
        string touchName = AdbConstants.DefaultUhidTouchName;
        ushort touchVid  = AdbConstants.DefaultUhidTouchVendorId;
        ushort touchPid  = AdbConstants.DefaultUhidTouchProductId;

        string? configuredName = FindOverrideByModel(model, manufacturer, modelTouchOverrides);
        if (!string.IsNullOrWhiteSpace(configuredName))
        {
            touchName = configuredName.Trim();
            if (KnownControllers.TryGetValue(touchName, out var ids))
            {
                touchVid = ids.VendorId;
                touchPid = ids.ProductId;
            }
        }
        else if (!string.IsNullOrWhiteSpace(touchNameOverride))
        {
            touchName = touchNameOverride.Trim();
            if (KnownControllers.TryGetValue(touchName, out var ids))
            {
                touchVid = ids.VendorId;
                touchPid = ids.ProductId;
            }
        }
        else
        {
            string probe = $"{model} {manufacturer}".Trim();
            foreach (var rule in ModelRules)
            {
                if (probe.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase))
                {
                    touchName = rule.TouchName;
                    touchVid  = rule.VendorId;
                    touchPid  = rule.ProductId;
                    break;
                }
            }
        }

        string kbName = string.IsNullOrWhiteSpace(keyboardNameOverride)
            ? AdbConstants.DefaultUhidKeyboardName
            : keyboardNameOverride.Trim();
        (ushort kbVid, ushort kbPid) = KnownKeyboards.TryGetValue(kbName, out var kbIds)
            ? kbIds
            : (AdbConstants.DefaultUhidKeyboardVendorId, AdbConstants.DefaultUhidKeyboardProductId);

        return new UhidHardwareProfile(
            TouchName:         touchName,
            TouchVendorId:     touchVid,
            TouchProductId:    touchPid,
            KeyboardName:      kbName,
            KeyboardVendorId:  kbVid,
            KeyboardProductId: kbPid,
            BusType:           AdbConstants.UhidBusI2c);
    }

    private static string? FindOverrideByModel(
        string? model,
        string? manufacturer,
        IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(model) && overrides.TryGetValue(model.Trim(), out string? exact))
            return exact;

        string probe = $"{model} {manufacturer}".Trim();
        foreach (var kv in overrides)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) &&
                probe.Contains(kv.Key.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }

        return null;
    }
}
