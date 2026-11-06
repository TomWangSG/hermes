using DevExpress.Blazor;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Distribution;
using Hermes.Modules.Import;
using Hermes.Modules.Piyovi;
using Hermes.Modules.Services;
using Hermes.Modules.Storage;
using Hermes.Modules.Syteline;
using Hermes.Modules.Usage;
using Indium.Common.EFContexts;
using Indium.Common.Modules.Auth;
using Indium.Piyovi;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using MudBlazor.Services;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// "Local" is a developer's own machine under Kestrel. "Development" is a DEPLOYED
// environment - APP-DEV, behind IIS Windows authentication - and the two are not
// interchangeable. Only what genuinely cannot work without IIS may key off isLocal.
//
// These were one flag. A deployed Development environment therefore ran with every
// authorization policy satisfied, options validation skipped, and the whole diagnostics
// block mapped. That is APP-DEV today, and any server whose app pool is set to
// Development by mistake: on 2026-10-07 the APP-TEST pool was found storing
// Development, one recycle away from all three, before it was set back to Testing.
bool isLocal = builder.Environment.IsEnvironment("Local");

// Error detail is a diagnosability choice rather than a gate, so it stays on for the
// deployed Development environment as well. Nothing below may use this flag to decide
// who gets in or what is reachable.
bool isLocalDev = isLocal || builder.Environment.IsDevelopment();

// CreateBuilder only loads user secrets when the environment is literally
// "Development". The house convention uses a "Local" environment as well, so wire them
// up explicitly - otherwise Syteline:Password is set but invisible to the app.
//
// isLocal, not isLocalDev: CreateBuilder already covers Development, and a deployed
// server takes its secrets from app pool environment variables.
if (isLocal)
{
    builder.Configuration.AddUserSecrets(typeof(Program).Assembly, optional: true);
}

builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor()
    .AddCircuitOptions(options => options.DetailedErrors = isLocalDev);
builder.Services.AddHttpClient();
builder.Services.AddHttpContextAccessor();
builder.Services.AddMudServices();
builder.Services.AddDevExpressBlazor();

// The shared Indium chrome (Header, Footer, TrafficCount, IndiumThemeProvider) reads
// application metadata from the Common database, so CommonContext has to be available
// even though Hermes owns no data there. Same registration as SDSFinder.
builder.Services.AddDbContextFactory<CommonContext>(options =>
{
    string? connectionString = builder.Configuration.GetConnectionString("common");
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        options.UseSqlServer(connectionString);
    }

    options.EnableSensitiveDataLogging(false);
}, ServiceLifetime.Transient);

builder.Services.AddScoped<Indium.Common.Models.User>();

// SDSFinder pins GlobalOptions.BootstrapVersion, but that property is obsolete as of
// DevExpress 25.2 and no longer needed â€” Bootstrap 5 is the default.

// Access control is driven by Active Directory group membership. Policies are declared in
// configuration under AuthorizationPolicyGroups so adding or renaming a group is a config
// change, not a code change. Users reach the app from domain-joined personal workstations,
// so Windows authentication is automatic and there is no sign-in screen.
builder.Services.AddScoped<IAuthorizationHandler, ActiveDirectoryAuthorizationHandler>();
builder.Services.AddScoped<IPermissionService, ActiveDirectoryPermissionService>();

builder.Services.AddAuthorization(options =>
{
    IEnumerable<IConfigurationSection> policies =
        builder.Configuration.GetSection("AuthorizationPolicyGroups").GetChildren();

    foreach (IConfigurationSection policy in policies)
    {
        if (policy.Value is null)
        {
            continue;
        }

        if (isLocal)
        {
            // Kestrel supplies no Windows identity, so real group checks would lock a
            // developer out of every screen. ToolMasterBlazor takes the same approach.
            //
            // isLocal, NOT isLocalDev. This bypass satisfies every policy including
            // Admin, and the reason for it - no Windows identity - is true only under
            // Kestrel. Any environment served by IIS authenticates properly and must be
            // authorised properly, Development included.
            options.AddPolicy(policy.Key, x => x.RequireAssertion(_ => true));
        }
        else
        {
            string[] adGroups = policy.Value.Split(",").Select(x => x.Trim()).ToArray();
            options.AddPolicy(policy.Key, x =>
                x.RequireAuthenticatedUser().RequireRole(adGroups)
            );
        }
    }
});

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
if (OperatingSystem.IsWindows())
{
    builder.Logging.AddEventLog();
}

// Syteline read path. Authentication is a SYTELINE application username and password,
// not HQ_Security\svc_hermes - that account covers SQL, the document store and the
// Windows service. The password comes from user-secrets locally and from environment or
// IIS configuration when deployed; it is never committed.
OptionsBuilder<SytelineOptions> sytelineOptions = builder.Services.AddOptions<SytelineOptions>()
    .Bind(builder.Configuration.GetSection(SytelineOptions.SectionName))
    .ValidateDataAnnotations();

if (!isLocal)
{
    // Fail fast on a deployed environment: a missing Syteline password should stop the
    // deployment, not surface as a broken lookup later. Locally the credentials may not
    // exist yet, and the shell has to remain runnable - the client throws a clear error
    // if a lookup is actually attempted.
    //
    // Deployed Development is a deployed environment and gets the same fail-fast. It had
    // been exempt, so a server missing Syteline__Password started and failed later.
    sytelineOptions.ValidateOnStart();
}

builder.Services.AddSingleton<IIdoAllowlist, IdoAllowlist>();

builder.Services.AddHttpClient<ISytelineIdoClient, SytelineIdoClient>((provider, http) =>
{
    SytelineOptions syteline = provider.GetRequiredService<IOptions<SytelineOptions>>().Value;
    http.Timeout = TimeSpan.FromSeconds(syteline.TimeoutSeconds);
});

builder.Services.AddScoped<ISytelineShipmentReader, SytelineShipmentReader>();

// The Hermes application database. Schema is owned by SQL\v1.0\Hermes - Create Tables.sql,
// not by EF migrations, so there is no migration step here and no Migrations folder.
// A factory rather than a scoped context: in Blazor Server a scoped context lives for the
// whole circuit and overlapping component operations on one context throw.
builder.Services.AddDbContextFactory<HermesContext>(options =>
{
    string? connectionString = builder.Configuration.GetConnectionString("app");
    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        options.UseSqlServer(connectionString);
    }

    options.EnableSensitiveDataLogging(false);
});

// Audit first: everything below records through it. It writes into the caller's unit of
// work rather than owning one, so an event commits with the change it describes.
builder.Services.AddScoped<IAuditService, AuditService>();

// Derives Red/Yellow/Green from the checklist and keeps the stored value in step.
// Registered before the services that depend on it for readability only.
builder.Services.AddScoped<IPacketStatusService, PacketStatusService>();

builder.Services.AddScoped<IPacketService, PacketService>();
builder.Services.AddScoped<IChecklistService, ChecklistService>();
// Marks open packets for recalculation when customer configuration changes. The work
// itself happens in Hermes.Sync; this only writes the mark, so an admin screen never
// waits on it.
builder.Services.AddScoped<IPacketStatusInvalidator, PacketStatusInvalidator>();

builder.Services.AddScoped<ICustomerConfigService, CustomerConfigService>();

// The master list of document types, maintained by administrators rather than by a
// seed script. Nothing here deletes - retiring a type deactivates it.
builder.Services.AddScoped<IDocumentCatalogService, DocumentCatalogService>();

// Operator-editable settings. Scoped and read per call rather than cached: a scope in
// Blazor Server is the whole circuit, so caching would hold a value an administrator had
// already changed.
builder.Services.AddScoped<IAppSettingService, AppSettingService>();

// "Not required for this shipment" - per packet, never per customer.
builder.Services.AddScoped<IRequirementWaiverService, RequirementWaiverService>();

// Singleton so the ship-code cache is shared. The table is seeded from Syteline and
// changes perhaps twice a year; a code added while the app runs appears after a restart.
builder.Services.AddSingleton<IShipCarrierLookup, ShipCarrierLookup>();

// Reads only Hermes, so a transaction stays findable when Syteline is unavailable.
builder.Services.AddScoped<ITransactionSearchService, TransactionSearchService>();

// Bulk load of customer configuration from the Hermes_Email_Doc workbook. Reads and
// writes only the customers a file mentions, so it can never disturb the rest.
builder.Services.AddScoped<IRequirementImportService, RequirementImportService>();

// Document storage. Root must be set per environment; validated on start outside local
// dev so a misconfigured deployment fails immediately rather than at first upload.
OptionsBuilder<DocumentStoreOptions> documentStoreOptions = builder.Services
    .AddOptions<DocumentStoreOptions>()
    .Bind(builder.Configuration.GetSection(DocumentStoreOptions.SectionName))
    .ValidateDataAnnotations();

if (!isLocal)
{
    documentStoreOptions.ValidateOnStart();
}

builder.Services.AddSingleton<IDocumentStore, FileSystemDocumentStore>();
builder.Services.AddScoped<IDocumentService, DocumentService>();

// Distribution. Mail goes through the house EmailAPI rather than an SMTP client of our
// own, so the From address, the disclaimer and the relay host stay owned in one place.
OptionsBuilder<EmailOptions> emailOptions = builder.Services.AddOptions<EmailOptions>()
    .Bind(builder.Configuration.GetSection(EmailOptions.SectionName))
    .ValidateDataAnnotations();

if (!isLocal)
{
    // Same reasoning as Syteline: a deployed environment with no email endpoint should
    // fail the deployment rather than surface as a packet that will not send.
    emailOptions.ValidateOnStart();
}

builder.Services.AddOptions<DistributionOptions>()
    .Bind(builder.Configuration.GetSection(DistributionOptions.SectionName))
    .ValidateDataAnnotations();

builder.Services.AddHttpClient<IEmailApiClient, EmailApiClient>((provider, http) =>
{
    EmailOptions email = provider.GetRequiredService<IOptions<EmailOptions>>().Value;

    if (!string.IsNullOrWhiteSpace(email.BaseUrl))
    {
        // Trailing slash matters: without it BaseAddress resolution drops the last path
        // segment and the POST lands on /SendEmail/singleEmail instead of
        // /EmailAPI/SendEmail/singleEmail.
        http.BaseAddress = new Uri(email.BaseUrl.TrimEnd('/') + "/");
    }

    http.Timeout = TimeSpan.FromSeconds(email.TimeoutSeconds);
})
.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    // EmailAPI authenticates the caller with Windows integrated auth, the same way
    // DraftManagerAPI reaches it. Under IIS this is the application pool identity
    // (svc_hermes); under Kestrel locally it is the developer's own account.
    UseDefaultCredentials = true
});

builder.Services.AddScoped<IDistributionService, DistributionService>();

// Carrier paperwork from Piyovi. Not validated on start beyond its shape: a server with
// no Piyovi key yet starts normally and the packet screen simply offers no pull. Live
// and UAT keys are not interchangeable - BaseUrl must name the key's environment.
builder.Services.AddPiyovi(builder.Configuration);
builder.Services.AddScoped<IPiyoviRetrievalService, PiyoviRetrievalService>();

// Admin > Metrics. The tracker is scoped so each circuit - one open tab - is one visit;
// it records page views from MainLayout and never throws into the page.
builder.Services.AddScoped<IUsageTracker, UsageTracker>();
builder.Services.AddScoped<IMetricsService, MetricsService>();

builder.WebHost.UseWebRoot("wwwroot");
builder.WebHost.UseStaticWebAssets();

WebApplication app = builder.Build();

if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Local"))
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

// SDSFinder omits these because every screen is authorised inside the Blazor circuit.
// The document endpoint is a plain HTTP endpoint with authorization metadata, and
// without this middleware ASP.NET Core refuses to serve it at all. Under IIS the scheme
// comes from Windows authentication; under Kestrel there is none, and the Local policies
// pass regardless.
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();

// Serves a stored document for preview or download. Not local-only: this is how the
// packet screen shows a PDF, using the browser's own viewer rather than adding a
// component dependency.
app.MapGet("/documents/{id:int}", async (
    int id,
    bool? download,
    HttpContext http,
    IDocumentService documents,
    CancellationToken ct) =>
{
    (ShipmentDocument Document, Stream Content)? found = await documents.OpenAsync(id, ct);

    if (found is null)
    {
        // Either the row is gone or the file is missing from disk. The service logs
        // which; the caller only needs to know it cannot be shown.
        return Results.NotFound();
    }

    (ShipmentDocument document, Stream content) = found.Value;

    // Inline for preview, attachment when explicitly downloading or when the type is not
    // one a browser renders without running something in it. Either way the header
    // carries the document's own name - see DocumentDisposition, which owns both halves
    // of that decision so they can be tested.
    //
    // Set here rather than through Results.File(fileDownloadName:), which only ever emits
    // "attachment" and so cannot name a file it is also showing in place.
    http.Response.Headers.ContentDisposition = DocumentDisposition.HeaderFor(
        document.OriginalFileName, document.FileExtension, forceDownload: download == true);

    return Results.File(content, document.ContentType, enableRangeProcessing: true);
})
.RequireAuthorization("User");

// The import template. A plain endpoint rather than a static file because it lists the
// document codes actually in the catalogue â€” a template naming codes that do not exist
// would send an administrator round a loop of rejected files.
app.MapGet("/admin/requirements-template.csv", async (
    IRequirementImportService import,
    CancellationToken ct) =>
{
    string csv = await import.BuildTemplateAsync(ct);

    return Results.File(
        System.Text.Encoding.UTF8.GetBytes(csv),
        "text/csv",
        fileDownloadName: "hermes-customer-requirements-template.csv");
})
.RequireAuthorization("Admin");

// isLocal, NOT isLocalDev - the comments below always claimed these were unreachable on a
// deployed environment, and the condition did not match. Every endpoint in this block is
// unauthenticated by policy, and two of them act: /diagnostics/distribution/send performs
// a real send, and /diagnostics/syteline/filter runs a caller-supplied IDO filter. If one
// is ever wanted on a server, map it with .RequireAuthorization("Admin") rather than
// widening this condition.
if (isLocal)
{
    // Local-only diagnostic: proves the Syteline token exchange works without needing
    // any UI. Mapped only in Local so it is never reachable on a deployed environment,
    // and it never echoes the password.
    app.MapGet("/diagnostics/syteline", async (
        IConfiguration configuration,
        IServiceProvider services,
        CancellationToken ct) =>
    {
        // Read raw configuration rather than IOptions<SytelineOptions>. Resolving the
        // options (or anything that depends on them, including the client) runs
        // ValidateDataAnnotations and throws when Password is missing - which is the
        // very case this endpoint exists to report clearly.
        IConfigurationSection section = configuration.GetSection(SytelineOptions.SectionName);
        string? baseUrl = section["BaseUrl"];
        string? username = section["Username"];
        string? password = section["Password"];

        if (string.IsNullOrWhiteSpace(password))
        {
            return Results.Json(new
            {
                ok = false,
                reason = "No Syteline password configured.",
                fix = "dotnet user-secrets set \"Syteline:Password\" \"<password>\" --project Hermes",
                baseUrl,
                username
            });
        }

        ISytelineIdoClient client = services.GetRequiredService<ISytelineIdoClient>();
        SytelineOptions settings = services.GetRequiredService<IOptions<SytelineOptions>>().Value;

        bool ok = await client.TestConnectionAsync(ct);

        return Results.Json(new
        {
            ok,
            reason = ok ? "Token obtained." : "Token request failed - see the application log.",
            baseUrl = settings.BaseUrl,
            username = settings.Username,
            config = settings.Config,
            idos = settings.Idos.All().ToArray()
        });
    });

    // Local-only: probes each configured IDO with a minimal load, so a licensing or
    // authorization gap is reported per IDO rather than as one opaque failure.
    app.MapGet("/diagnostics/syteline/idos", async (
        ISytelineIdoClient client,
        IOptions<SytelineOptions> sytelineOptions,
        CancellationToken ct) =>
    {
        SytelineOptions settings = sytelineOptions.Value;

        Dictionary<string, string[]> probes = new()
        {
            [settings.Idos.ShipmentHeader] = ["site_ref"],
            [settings.Idos.CustomerOrder] = ["CoNum"],
            [settings.Idos.CustomerAddress] = ["CustNum"]
        };

        List<object> report = [];

        foreach ((string ido, string[] properties) in probes)
        {
            try
            {
                IdoCollection<Dictionary<string, object?>> rows =
                    await client.LoadAsync<Dictionary<string, object?>>(
                        ido, new IdoLoadRequest { Properties = properties, RecordCap = 1 }, ct);

                report.Add(new { ido, ok = true, rowsReturned = rows.Items.Count });
            }
            catch (Exception ex)
            {
                report.Add(new { ido, ok = false, error = ex.Message });
            }
        }

        return Results.Json(new { config = settings.Config, username = settings.Username, idos = report });
    });

    // Local-only: resolves a shipment, opens its packet, and returns the document
    // checklist - the whole path in one call.
    app.MapGet("/diagnostics/checklist", async (
        string q,
        ISytelineShipmentReader reader,
        IPacketService packets,
        IChecklistService checklists,
        CancellationToken ct) =>
    {
        try
        {
            IReadOnlyList<ShipmentEvent> found = ShipmentHeaderRow.IsUsableTrackingNumber(q)
                ? await reader.FindByTrackingNumberAsync(q, ct)
                : [];

            if (found.Count == 0)
            {
                found = await reader.FindByOrderNumberAsync(q, ct);
            }

            if (found.Count != 1)
            {
                return Results.Json(new { query = q, ok = false, matches = found.Count });
            }

            ShipmentPacket packet = await packets.OpenAsync(found[0], "diagnostics", ct);
            Checklist checklist = await checklists.BuildAsync(packet, ct);

            return Results.Json(new
            {
                query = q,
                ok = true,
                packetId = packet.Id,
                customer = $"{packet.CustNumSnapshot}/{packet.CustSeqSnapshot} @ {packet.SiteRef}",
                checklist.ConfigurationMissing,
                checklist.ResolvedScope,
                checklist.RequiredCount,
                checklist.SuppliedRequiredCount,
                checklist.IsComplete,
                items = checklist.Items.Select(i => new
                {
                    i.Code,
                    i.Name,
                    i.TypicalSource,
                    i.IsRequired,
                    i.IsSupplied,
                    i.Recipients
                })
            });
        }
        catch (Exception ex)
        {
            return Results.Json(new { query = q, ok = false, error = ex.Message }, statusCode: 500);
        }
    });

    // Local-only: resolves a shipment out of Syteline and persists the packet, so the
    // whole read-then-write path can be proven without the UI.
    app.MapGet("/diagnostics/packet", async (
        string q,
        ISytelineShipmentReader reader,
        IPacketService packets,
        CancellationToken ct) =>
    {
        try
        {
            IReadOnlyList<ShipmentEvent> found = ShipmentHeaderRow.IsUsableTrackingNumber(q)
                ? await reader.FindByTrackingNumberAsync(q, ct)
                : [];

            if (found.Count == 0)
            {
                found = await reader.FindByOrderNumberAsync(q, ct);
            }

            if (found.Count == 0)
            {
                return Results.Json(new { query = q, ok = false, reason = "No shipment matched." });
            }

            if (found.Count > 1)
            {
                return Results.Json(new
                {
                    query = q,
                    ok = false,
                    reason = $"{found.Count} shipments matched; the user must choose.",
                    matches = found.Select(f => new { f.SiteRef, f.OrderNumber, shipDate = f.ShipDate.ToString("yyyy-MM-dd") })
                });
            }

            ShipmentPacket packet = await packets.OpenAsync(found[0], "diagnostics", ct);

            return Results.Json(new
            {
                query = q,
                ok = true,
                packetId = packet.Id,
                packet.SiteRef,
                packet.OrderNumber,
                shipDate = packet.ShipDate.ToString("yyyy-MM-dd"),
                packet.CustNumSnapshot,
                packet.CustSeqSnapshot,
                packet.CustPoSnapshot,
                packet.OrderStatusSnapshot,
                packet.DocumentStatus,
                packet.TransmissionStatus,
                packet.CreatedOn,
                packet.CreatedBy,
                trackingNumbers = packet.TrackingNumbers
                    .Select(t => new { t.TrackingNumber, t.ShipCode })
            });
        }
        catch (Exception ex)
        {
            return Results.Json(new { query = q, ok = false, error = ex.Message }, statusCode: 500);
        }
    });

    // Local-only: what a send would do, without sending or writing anything. The fastest
    // way to see how per-document recipients group into messages.
    app.MapGet("/diagnostics/distribution/plan", async (
        int packetId,
        bool? split,
        IDistributionService distribution,
        CancellationToken ct) =>
    {
        DistributionPlan plan = await distribution.PlanAsync(packetId, split ?? false, ct);

        return Results.Json(new
        {
            packetId,
            plan.CanSend,
            plan.Blocked,
            plan.SplitInto,
            plan.IsSplit,
            plan.IsOversizedWarning,
            totalBytes = plan.TotalBytes,
            plan.UnroutedDocumentCodes,
            messages = plan.Messages.Select(m => new
            {
                to = m.Recipients.Select(r => r.Email),
                documents = m.DocumentCodes,
                files = m.Documents.Select(d => d.OriginalFileName),
                bytes = m.TotalBytes,
                part = $"{m.Part} of {m.PartCount}"
            })
        });
    });

    // Local-only: actually posts to EmailAPI. Safe by default because Local configures
    // Email:RedirectAllTo, so the mail lands in the developer's own inbox rather than a
    // customer's - but it is a real send, and it writes real EmailSend rows.
    app.MapGet("/diagnostics/distribution/send", async (
        int packetId,
        bool? split,
        IDistributionService distribution,
        CancellationToken ct) =>
    {
        DistributionResult result = await distribution.SendAsync(packetId, "diagnostics", split ?? false, ct);

        return Results.Json(new { packetId, result.Ok, result.SendIds, result.Error });
    });

    // Local-only: proves the EmailAPI leg on its own, with no packet and no database
    // write. Use it to separate "the relay is unreachable" from "the packet is wrong".
    app.MapGet("/diagnostics/email", async (
        string to,
        IEmailApiClient client,
        IOptions<EmailOptions> emailOptions,
        CancellationToken ct) =>
    {
        EmailOptions settings = emailOptions.Value;

        EmailSendOutcome outcome = await client.SendAsync(new EmailRequest
        {
            Subject = "Hermes connectivity test",
            PlainTextBody = "Hermes reached the EmailAPI. No shipment is attached to this message.",
            HtmlBody = "<p>Hermes reached the EmailAPI. No shipment is attached to this message.</p>",
            Recipients = [new EmailAddress(null, to)]
        }, ct);

        return Results.Json(new
        {
            to,
            outcome.Ok,
            outcome.Error,
            endpoint = $"{settings.BaseUrl.TrimEnd('/')}/{settings.SendPath}"
        });
    });

    // Local-only: sends a raw filter so IDO filter syntax can be probed. Mongoose does
    // not accept full SQL in a filter and answers anything it dislikes with a blanket
    // IllegalFilterException, so the only practical way to learn the grammar is to try.
    app.MapGet("/diagnostics/syteline/filter", async (
        string ido,
        string filter,
        string? properties,
        ISytelineIdoClient client,
        CancellationToken ct) =>
    {
        try
        {
            IdoCollection<Dictionary<string, object?>> rows =
                await client.LoadAsync<Dictionary<string, object?>>(
                    ido,
                    new IdoLoadRequest
                    {
                        Properties = (properties ?? "site_ref").Split(',', StringSplitOptions.RemoveEmptyEntries),
                        Filter = filter,
                        RecordCap = 3
                    },
                    ct);

            return Results.Json(new { ido, filter, ok = true, rows = rows.Items.Count, sample = rows.Items });
        }
        catch (Exception ex)
        {
            return Results.Json(new { ido, filter, ok = false, error = ex.Message });
        }
    });

    // Local-only: exercises the whole read path - IDO load, scope filters, grouping to
    // shipment-event grain, and customer resolution - without needing the UI.
    app.MapGet("/diagnostics/syteline/lookup", async (
        string q,
        ISytelineShipmentReader reader,
        CancellationToken ct) =>
    {
        try
        {
            IReadOnlyList<ShipmentEvent> byTracking = ShipmentHeaderRow.IsUsableTrackingNumber(q)
                ? await reader.FindByTrackingNumberAsync(q, ct)
                : [];

            IReadOnlyList<ShipmentEvent> results = byTracking.Count > 0
                ? byTracking
                : await reader.FindByOrderNumberAsync(q, ct);

            return Results.Json(new
            {
                query = q,
                matchedBy = byTracking.Count > 0 ? "trackingNumber" : "orderNumber",
                count = results.Count,
                results = results.Select(r => new
                {
                    r.SiteRef,
                    r.OrderNumber,
                    shipDate = r.ShipDate.ToString("yyyy-MM-dd"),
                    r.CustNum,
                    r.CustSeq,
                    r.CustPo,
                    r.OrderStatus,
                    r.ShipToName,
                    r.ShipToAddress,
                    r.CustomerUnresolved,
                    packages = r.Packages.Select(p => new { p.TrackingNumber, p.ShipCode, p.ShipmentNumber })
                })
            });
        }
        catch (Exception ex)
        {
            return Results.Json(new { query = q, ok = false, error = ex.Message }, statusCode: 500);
        }
    });
}

app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.Run();
