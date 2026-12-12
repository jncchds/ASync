using System.Security.Claims;
using ASync.Api.Options;
using ASync.Core.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace ASync.Api.Auth;

public static class AuthRegistration
{
    /// <summary>
    /// People: a short-lived JWT access token in page memory, refreshed with an httpOnly cookie sent only to /api/auth
    /// (see <see cref="JwtTokenService"/>). Devices: the same kind of access token, obtained by signing a challenge with the
    /// device's key (see <see cref="Services.DeviceProvisioningService"/>). Single sign-on (OIDC) when configured.
    /// </summary>
    public static IServiceCollection AddAsyncAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<JwtKeyService>();
        services.AddSingleton<JwtOptions>();
        services.AddScoped<JwtTokenService>();
        var oidc = OidcSettings.FromConfiguration(configuration);
        services.AddSingleton(oidc);

        var auth = services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = JwtTokenService.ValidationParameters();
            o.Events = new JwtBearerEvents { OnMessageReceived = TokenFromQuery, OnTokenValidated = RejectRevokedAsync };
        });
        // The signing key is resolved per request: it is only known once the database is migrated (JwtKeyService may make it).
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<JwtKeyService>((o, keys) => o.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, _, _) => [keys.SigningKey]);

        if (oidc.Enabled)
        {
            auth.AddCookie(OidcSettings.ExternalScheme, o =>
                {
                    o.Cookie.Name = "async_external";
                    o.Cookie.Path = "/api/auth/oidc";
                    o.ExpireTimeSpan = TimeSpan.FromMinutes(5);
                })
                .AddOpenIdConnect(OidcSettings.Scheme, o =>
                {
                    o.Authority = oidc.Authority;
                    o.ClientId = oidc.ClientId;
                    o.ClientSecret = oidc.ClientSecret;
                    o.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
                    o.ResponseType = "code";
                    o.UsePkce = true;
                    o.CallbackPath = OidcSettings.CallbackPath;
                    o.SignInScheme = OidcSettings.ExternalScheme;
                    o.MapInboundClaims = false;
                    o.GetClaimsFromUserInfoEndpoint = true;
                    o.SaveTokens = false;
                    o.Scope.Add("profile");
                    o.Scope.Add("email");
                });
        }
        return services.AddAuthorization();
    }

    /// <summary>Browsers cannot set headers on WebSocket/SSE requests, so SignalR passes the token in the query string.</summary>
    private static Task TokenFromQuery(MessageReceivedContext ctx)
    {
        if (ctx.HttpContext.Request.Path.StartsWithSegments("/hubs") && ctx.Request.Query["access_token"] is { Count: > 0 } token)
            ctx.Token = token;
        return Task.CompletedTask;
    }

    /// <summary>A revoked device's access token, and a deleted person's, stop working at once, not when they expire.</summary>
    private static async Task RejectRevokedAsync(TokenValidatedContext ctx)
    {
        var services = ctx.HttpContext.RequestServices;
        if (ctx.Principal?.DeviceId() is Guid deviceId)
        {
            if (!await services.GetRequiredService<IDeviceRepository>().IsActiveAsync(deviceId)) ctx.Fail("This device has been revoked.");
        }
        else if (ctx.Principal is { } person && int.TryParse(person.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
                 && !await services.GetRequiredService<IUserRepository>().ExistsAsync(userId))
        {
            ctx.Fail("This account has been deleted.");
        }
    }
}
