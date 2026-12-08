using BoxPhone.Android.Commands;

namespace BoxPhone.Tests.Transport;

public sealed class AndroidCommandsTests
{
    [Fact]
    public void RadioCommands_DisableAll_TurnsOffWifiAndData()
    {
        RadioCommands.DisableAll.Should().Contain("svc wifi disable").And.Contain("svc data disable");
        RadioCommands.Apply(keepUnderlyingNetwork: false).Should().Be(RadioCommands.DisableAll);
    }

    [Fact]
    public void RadioCommands_KeepUnderlying_NeverDisablesRadios()
    {
        string cmd = RadioCommands.Apply(keepUnderlyingNetwork: true);
        cmd.Should().Contain("svc wifi enable").And.NotContain("disable");
    }

    [Fact]
    public void RadioCommands_RestoreAll_EnablesWifiAndMobileData()
    {
        RadioCommands.RestoreAll.Should()
            .Contain("svc wifi enable")
            .And.Contain("svc data enable")
            .And.NotContain("disable");
    }

    [Fact]
    public void ClockCommands_SetTime_UsesUnixMilliseconds()
    {
        var t = new DateTimeOffset(2026, 11, 30, 4, 0, 0, TimeSpan.Zero);
        ClockCommands.SetTime(t).Should().Be($"cmd alarm set-time {t.ToUnixTimeMilliseconds()}");
    }

    [Theory]
    [InlineData("shopee")]
    [InlineData("browser")]
    [InlineData("playstore")]
    [InlineData("clear-apps")]
    public void QuickActions_CustomerSubset_IsAlsoAvailableToAdmin(string action)
    {
        QuickActionCommands.ForCustomer(action).Should().NotBeEmpty();
        QuickActionCommands.ForCustomer(action).Should().Be(QuickActionCommands.ForAdmin(action));
    }

    [Theory]
    [InlineData("reboot")]
    [InlineData("settings")]
    [InlineData("wifi-settings")]
    [InlineData("tiktok")]
    [InlineData("rm -rf /")]
    public void QuickActions_CustomerCannotRunAdminOnlyOrUnknownActions(string action)
    {
        QuickActionCommands.ForCustomer(action).Should().BeEmpty();
    }

    [Fact]
    public void QuickActions_AdminActionsAreCaseInsensitive_AndUnknownIsEmpty()
    {
        QuickActionCommands.ForAdmin(" Reboot ").Should().Be("svc power reboot");
        QuickActionCommands.ForAdmin(null).Should().BeEmpty();
        QuickActionCommands.ForAdmin("format-data").Should().BeEmpty();
    }

    [Fact]
    public void ProxyCommands_ClearProxy_ResetsGlobalHttpProxy()
    {
        ProxyCommands.ClearSystemHttpProxy.Should().Contain("settings put global http_proxy :0");
        ProxyCommands.CleanupLegacyVpnPackages.Should().Contain("hev.sockstun");
    }

    [Fact]
    public void RadioCommands_RecoverDnsIfBroken_ChecksBrokenAndBouncesWifiUnderRoot()
    {
        RadioCommands.RecoverDnsIfBroken.Should().StartWith("su -c '");
        RadioCommands.RecoverDnsIfBroken.Should().Contain("dumpsys dnsresolver");
        RadioCommands.RecoverDnsIfBroken.Should().Contain("grep -q BROKEN");
        RadioCommands.RecoverDnsIfBroken.Should().Contain("svc wifi disable");
        RadioCommands.RecoverDnsIfBroken.Should().Contain("svc wifi enable");
        RadioCommands.RecoverDnsIfBroken.Should().Contain("BP_WIFI_DNS_RECOVERED");
        RadioCommands.RecoverDnsIfBroken.Count(c => c == '\'').Should().Be(2);
    }
}
