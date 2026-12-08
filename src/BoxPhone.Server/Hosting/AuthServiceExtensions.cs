// ===========================================================================
// BoxPhone.Server - JWT + ApiKey authentication registration
// ===========================================================================
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using BoxPhone.Server.Auth;

namespace BoxPhone.Server.Hosting;

public static class AuthServiceExtensions
{
    public static WebApplicationBuilder AddBoxPhoneAuth(this WebApplicationBuilder builder, bool isTestHost)
    {
        var jwtKey = builder.Configuration["Jwt:Key"] ?? "CHANGE_THIS_SECRET_KEY_MIN_32_CHARS!!";
        if (!builder.Environment.IsDevelopment() && !isTestHost)
        {
            SecretGuard.EnsureSafe(
                jwtKey,
                builder.Configuration["Auth:ApiKey"],
                builder.Configuration["T3Integration:WebhookSecret"],
                builder.Configuration["T3Integration:WebhookUrl"],
                builder.Configuration["Auth:OperatorApiKey"],
                builder.Configuration.GetSection("Auth:Operators").GetChildren().Select(s => s["ApiKey"]));
        }
        string? validIssuer   = builder.Configuration["Jwt:ValidIssuer"];
        string? validAudience = builder.Configuration["Jwt:ValidAudience"];
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(opt =>
            {
                opt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey         = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                    RequireSignedTokens      = true,
                    RequireExpirationTime    = true,
                    ValidateLifetime         = true,
                    ValidateIssuer           = !string.IsNullOrWhiteSpace(validIssuer),
                    ValidIssuer              = validIssuer,
                    ValidateAudience         = !string.IsNullOrWhiteSpace(validAudience),
                    ValidAudience            = validAudience,
                    ClockSkew                = TimeSpan.FromMinutes(1),
                    ValidAlgorithms          = [SecurityAlgorithms.HmacSha256],
                    RoleClaimType            = ClaimTypes.Role,
                    NameClaimType            = ClaimTypes.Name
                };
                opt.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ctx =>
                    {
                        // If Authorization: Bearer <val> carries a plain API key (not a 3-part JWS),
                        // skip JwtBearer parsing cleanly so ApiKeyMiddleware authenticates it without IDX14100 log noise.
                        var authHeader = ctx.Request.Headers.Authorization.ToString();
                        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        {
                            var bearerVal = authHeader["Bearer ".Length..].Trim();
                            if (bearerVal.Count(c => c == '.') != 2)
                            {
                                ctx.NoResult();
                                return Task.CompletedTask;
                            }
                        }

                        var token = ctx.Request.Query["access_token"].ToString();
                        // Only pass 3-segment JWTs to JwtBearer; API keys in ?access_token=
                        // are handled by ApiKeyMiddleware so SignalR & WebSocket auth both work.
                        if (!string.IsNullOrEmpty(token) &&
                            token.Count(c => c == '.') == 2 &&
                            (ctx.HttpContext.Request.Path.StartsWithSegments("/hub") ||
                             ctx.HttpContext.Request.Path.StartsWithSegments("/hubs") ||
                             ctx.HttpContext.Request.Path.StartsWithSegments("/ws")))
                        {
                            ctx.Token = token;
                        }
                        return Task.CompletedTask;
                    }
                };
            });

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(BoxPhonePolicies.AdminOnly, policy =>
                policy.RequireAuthenticatedUser()
                      .RequireRole(BoxPhoneRoles.Admin));

            options.AddPolicy(BoxPhonePolicies.OperatorOrAdmin, policy =>
                policy.RequireAuthenticatedUser()
                      .RequireRole(BoxPhoneRoles.Admin, BoxPhoneRoles.Operator));

            options.AddPolicy(BoxPhonePolicies.CustomerScope, policy =>
                policy.RequireAuthenticatedUser()
                      .RequireRole(BoxPhoneRoles.Admin, BoxPhoneRoles.Operator, BoxPhoneRoles.Customer));

            options.AddPolicy(BoxPhonePolicies.T3PartnerScope, policy =>
                policy.RequireAuthenticatedUser()
                      .RequireRole(BoxPhoneRoles.Admin, BoxPhoneRoles.T3));
        });

        return builder;
    }
}
