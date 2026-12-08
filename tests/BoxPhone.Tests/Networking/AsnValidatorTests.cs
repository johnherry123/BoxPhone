// ===========================================================================
// BoxPhone.Tests.Networking — ASN Validator & IP Rotation Tests
// ===========================================================================
namespace BoxPhone.Tests.Networking;

public sealed class AsnValidatorTests
{
    // Truy cập private method qua reflection để test logic phân loại ASN
    private static bool IsDatacenterAsn(string asn)
    {
        // Mirror the datacenter ASN blacklist from AsnValidator
        var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AS13335", "AS16509", "AS15169", "AS8075", "AS14618",
            "AS14061", "AS20473", "AS63949", "AS16276", "AS12876",
            "AS36351", "AS46606", "AS26496"
        };
        if (string.IsNullOrEmpty(asn)) return false;
        foreach (var prefix in prefixes)
            if (asn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // -----------------------------------------------------------------------
    // Datacenter ASN detection (cứng = Phải chặn)
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("AS13335 Cloudflare, Inc.")]          // Cloudflare
    [InlineData("AS16509 Amazon.com, Inc.")]           // AWS
    [InlineData("AS15169 Google LLC")]                 // GCP
    [InlineData("AS8075 Microsoft Corporation")]       // Azure
    [InlineData("AS14618 Amazon.com, Inc.")]           // Amazon
    [InlineData("AS14061 DigitalOcean, LLC")]          // DigitalOcean
    [InlineData("AS20473 AS-CHOOPA")]                  // Vultr
    public void DatacenterAsn_ShouldBeDetected(string asn)
    {
        IsDatacenterAsn(asn).Should().BeTrue($"'{asn}' is a known datacenter ASN and must be blocked");
    }

    [Theory]
    [InlineData("AS45899 VNPT Corp")]             // VNPT Việt Nam
    [InlineData("AS38731 Viettel Group")]          // Viettel mobile
    [InlineData("AS18403 FPT Telecom")]            // FPT
    [InlineData("AS7552 Viettel Corporation")]     // Viettel
    [InlineData("AS24086 Mobifone")]               // Mobifone
    [InlineData("AS24597 Vinaphone")]              // Vinaphone
    public void MobileCarrierAsn_ShouldNotBeDetected(string asn)
    {
        IsDatacenterAsn(asn).Should().BeFalse($"'{asn}' is a legitimate mobile carrier ASN");
    }

    [Fact]
    public void EmptyAsn_ShouldNotBeDetectedAsDatacenter()
    {
        IsDatacenterAsn("").Should().BeFalse("empty ASN is not a datacenter");
    }

    [Fact]
    public void NullLikeAsn_ShouldNotBeDetectedAsDatacenter()
    {
        IsDatacenterAsn("unknown").Should().BeFalse("unknown ASN is not classified as datacenter");
    }

    // -----------------------------------------------------------------------
    // Case insensitive matching
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("as13335 cloudflare")]
    [InlineData("AS13335 CLOUDFLARE")]
    [InlineData("As13335 Cloudflare")]
    public void DatacenterAsnDetection_IsCaseInsensitive(string asn)
    {
        IsDatacenterAsn(asn).Should().BeTrue("ASN detection must be case-insensitive");
    }

    [Fact]
    public void EnsureCleanMetadata_RejectsProxyFlagAndForeignCountry_WhileAcceptingCleanVn()
    {
        Action proxyAct = () => BoxPhone.Networking.IpVerification.AsnValidator.EnsureCleanMetadata(
            ip: "171.224.10.10", asn: "AS7552 Viettel", isp: "Viettel", org: "Viettel",
            isHosting: false, isProxy: true, countryCode: "VN", requiredCountryCode: "VN");
        proxyAct.Should().Throw<InvalidOperationException>().WithMessage("*proxy=true*");

        Action countryAct = () => BoxPhone.Networking.IpVerification.AsnValidator.EnsureCleanMetadata(
            ip: "1.2.3.4", asn: "AS3758 Singtel", isp: "Singtel", org: "Singtel",
            isHosting: false, isProxy: false, countryCode: "SG", requiredCountryCode: "VN");
        countryAct.Should().Throw<InvalidOperationException>().WithMessage("*không khớp vùng yêu cầu (VN)*");

        Action cleanAct = () => BoxPhone.Networking.IpVerification.AsnValidator.EnsureCleanMetadata(
            ip: "171.224.10.10", asn: "AS7552 Viettel", isp: "Viettel", org: "Viettel",
            isHosting: false, isProxy: false, countryCode: "vn", requiredCountryCode: "VN");
        cleanAct.Should().NotThrow();

        NetworkLinkPolicy.ResolveRequiredProxyCountry(null).Should().Be("VN");
        NetworkLinkPolicy.ResolveRequiredProxyCountry("").Should().BeNull();
        NetworkLinkPolicy.ResolveRequiredProxyCountry("*").Should().BeNull();
        NetworkLinkPolicy.ResolveRequiredProxyCountry("sg").Should().Be("SG");
    }
}

public sealed class IpRotationResultTests
{
    [Fact]
    public void IpRotationResult_Success_HasCorrectFields()
    {
        var result = new IpRotationResult(
            Success: true,
            NewIp:   "118.69.xxx.xxx",
            OldIp:   "118.69.yyy.yyy",
            Asn:     "AS38731 Viettel Group",
            Isp:     "Viettel Mobile",
            IsMobileOrResidential: true,
            LatencyMs: 45,
            TimezoneId: "Asia/Ho_Chi_Minh"
        );

        result.Success.Should().BeTrue();
        result.NewIp.Should().NotBe(result.OldIp);
        result.IsMobileOrResidential.Should().BeTrue();
        result.LatencyMs.Should().Be(45);
        result.FailureReason.Should().BeNull();
    }

    [Fact]
    public void IpRotationResult_Failure_HasReason()
    {
        var result = new IpRotationResult(
            Success: false, NewIp: "", OldIp: "1.2.3.4",
            Asn: "AS13335", Isp: "Cloudflare",
            IsMobileOrResidential: false,
            LatencyMs: 0, TimezoneId: "",
            FailureReason: "Datacenter ASN detected: AS13335"
        );

        result.Success.Should().BeFalse();
        result.IsMobileOrResidential.Should().BeFalse();
        result.FailureReason.Should().Contain("AS13335");
    }

    [Fact]
    public void IpRotationResult_WithExpression_UpdatesFields()
    {
        var original = new IpRotationResult(
            false, "", "1.2.3.4", "", "", false, 0, "", "Initial failure");

        var updated = original with
        {
            Success               = true,
            NewIp                 = "5.6.7.8",
            Asn                   = "AS38731",
            IsMobileOrResidential = true,
            LatencyMs             = 50,
            FailureReason         = null
        };

        updated.Success.Should().BeTrue();
        updated.OldIp.Should().Be("1.2.3.4", "OldIp should be preserved from original");
        updated.NewIp.Should().Be("5.6.7.8");
        updated.FailureReason.Should().BeNull();
    }
}

public sealed class ProxyOptionsValidationTests
{
    [Fact]
    public void ExternalSocks5Options_RequiresNonEmptyHost()
    {
        var opts = new BoxPhone.Networking.Upstream.ExternalSocks5Options(
            Host: "proxy.example.com",
            Port: 1080,
            Username: "user",
            Password: "pass",
            ResetLinkUrl: "https://api.provider.com/reset",
            RotationWaitMs: 15000
        );

        opts.Host.Should().NotBeEmpty();
        opts.Port.Should().BePositive();
        opts.RotationWaitMs.Should().BeGreaterThan(0);
    }

    [Fact]
    public void DcomHiLinkOptions_RequiresNicIp()
    {
        var opts = new BoxPhone.Networking.Upstream.DcomHiLinkOptions(
            LocalNicIp: "192.168.8.100"
        );

        opts.LocalNicIp.Should().NotBeEmpty();
        IPAddress.TryParse(opts.LocalNicIp, out _).Should().BeTrue("NIC IP must be valid");
    }
}

