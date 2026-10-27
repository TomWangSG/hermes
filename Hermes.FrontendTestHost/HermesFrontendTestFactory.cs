using Hermes.EFContexts;
using Indium.Common.EFContexts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Hermes.FrontendTestHost;

/// <summary>
/// Boots the real Hermes Program (same Program.cs pipeline, pages and services) with every database swapped for an
/// in-memory store and a fake Windows user. Modelled on SDSFinder's SdsFinderFrontendTestFactory.
/// </summary>
/// <remarks>
/// The environment is deliberately not "Local": Local satisfies every authorization policy, and the suite exists
/// partly to prove the policies hold. So the options Program.cs validates on start outside Local are supplied
/// here, pointing at nothing - no test reaches Syteline or EmailAPI.
/// </remarks>
public class HermesFrontendTestFactory : WebApplicationFactory<Program>
{
    public const string EnvironmentName = "FrontendTest";

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString("N");

    public HermesFrontendTestFactory(IReadOnlyList<string>? roles = null, string? userName = null)
    {
        Roles = roles ?? new[] { "Hermes Shipping" };
        UserName = userName ?? @"HQ_SECURITY\hermes.frontendtest";
    }

    public FrontendTestData Data { get; } = new();

    public IReadOnlyList<string> Roles { get; }

    public string UserName { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // No appsettings.FrontendTest.json exists, and appsettings.json holds no connection strings, so Program.cs
        // never calls UseSqlServer. The in-memory providers below are then the only providers configured.
        builder.UseEnvironment(EnvironmentName);
        builder.UseSetting("Syteline:BaseUrl", "http://localhost/frontend-test-syteline/");
        // Dummy credentials, not secrets: Program.cs refuses to start without them, and no test calls Syteline.
        builder.UseSetting("Syteline:Username", "frontend-test");
        builder.UseSetting("Syteline:Password", "frontend-test");
        builder.UseSetting("DocumentStore:Root", Data.DocumentRoot);
        builder.UseSetting("Email:BaseUrl", "http://localhost/frontend-test-email/");

        builder.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<HermesContext>(options =>
                options.UseInMemoryDatabase($"hermes-{_databaseName}", _databaseRoot, o => o.EnableNullChecks(false)));
            services.ConfigureDbContext<CommonContext>(options =>
                options.UseInMemoryDatabase($"common-{_databaseName}", _databaseRoot, o => o.EnableNullChecks(false)));

            services
                .AddAuthentication(FakeWindowsAuthenticationHandler.SchemeName)
                .AddScheme<FakeWindowsAuthenticationOptions, FakeWindowsAuthenticationHandler>(
                    FakeWindowsAuthenticationHandler.SchemeName,
                    options =>
                    {
                        options.UserName = UserName;
                        options.Roles = Roles;
                    });
            services.AddTransient<IStartupFilter, AutomaticAuthenticationStartupFilter>();
        });
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        IHost host = base.CreateHost(builder);
        SeedAndVerify(host.Services);
        return host;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            Data.Dispose();
        }
    }

    private void SeedAndVerify(IServiceProvider services)
    {
        using HermesContext hermes = services.GetRequiredService<IDbContextFactory<HermesContext>>().CreateDbContext();
        using CommonContext common = services.GetRequiredService<IDbContextFactory<CommonContext>>().CreateDbContext();

        // Refuse to run unless every context really is in-memory: the suite must never write to a real database.
        foreach (DbContext context in new DbContext[] { hermes, common })
        {
            if (context.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory")
            {
                throw new InvalidOperationException(
                    $"{context.GetType().Name} is using {context.Database.ProviderName}; the frontend test host only runs against in-memory databases.");
            }
        }

        if (!hermes.ShipmentPackets.Any())
        {
            Data.Seed(hermes, common, UserName);
        }
    }
}
