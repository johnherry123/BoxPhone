// ===========================================================================
// BoxPhone.Shared.Security — BoxPhoneAuthorization
//
// Canonical role names, authorization policy names, and device-scope claim
// types shared across server policies, middleware, SignalR hubs, and tests.
// ===========================================================================
namespace BoxPhone.Shared.Security;

public static class BoxPhoneRoles
{
    public const string Admin    = "admin";
    public const string Operator = "operator";
    public const string Customer = "customer";
    public const string T3       = "t3";
}

public static class BoxPhonePolicies
{
    public const string AdminOnly       = "AdminOnly";
    public const string OperatorOrAdmin = "OperatorOrAdmin";
    public const string CustomerScope   = "CustomerScope";
    public const string T3PartnerScope  = "T3PartnerScope";
}

public static class BoxPhoneClaimTypes
{
    public const string AllowedSerials = "allowed_serials";
    public const string Device         = "device";
    public const string ShareId        = "share_id";
    public const string T3TokenId      = "t3_token_id";
    public const string T3DateFilter   = "t3_date_filter";
}
