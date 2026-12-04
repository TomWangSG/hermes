using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Hermes.FrontendTestHost;

/// <summary>
/// Stands in for IIS Windows authentication. Registered under the IIS scheme name ("Windows") so the real
/// [Authorize(AuthenticationSchemes = "Windows")] attributes are exercised unchanged.
/// A request carrying <see cref="AnonymousHeader"/> is treated as unauthenticated.
/// </summary>
public sealed class FakeWindowsAuthenticationHandler : AuthenticationHandler<FakeWindowsAuthenticationOptions>
{
    public const string SchemeName = "Windows";
    public const string AnonymousHeader = "X-Frontend-Test-Anonymous";

    public FakeWindowsAuthenticationHandler(
        IOptionsMonitor<FakeWindowsAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers.ContainsKey(AnonymousHeader))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        List<Claim> claims = new() { new Claim(ClaimTypes.Name, Options.UserName) };
        claims.AddRange(Options.Roles.Select(role => new Claim(ClaimTypes.Role, role)));

        ClaimsPrincipal principal = new(new ClaimsIdentity(claims, "Negotiate", ClaimTypes.Name, ClaimTypes.Role));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Negotiate";
        return Task.CompletedTask;
    }
}

public sealed class FakeWindowsAuthenticationOptions : AuthenticationSchemeOptions
{
    public string UserName { get; set; } = @"HQ_SECURITY\hermes.frontendtest";

    public IReadOnlyList<string> Roles { get; set; } = Array.Empty<string>();
}

/// <summary>
/// IIS sets HttpContext.User before the app pipeline runs (AutomaticAuthentication); this reproduces that.
/// </summary>
public sealed class AutomaticAuthenticationStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                AuthenticateResult result = await context.AuthenticateAsync(FakeWindowsAuthenticationHandler.SchemeName);
                if (result.Succeeded && result.Principal is not null)
                {
                    context.User = result.Principal;
                }

                await nextMiddleware();
            });

            next(app);
        };
    }
}
