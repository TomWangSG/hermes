using Hermes.EFContexts;
using Hermes.Modules.Services;
using Hermes.Sync;
using Microsoft.EntityFrameworkCore;

// Hermes.Sync runs as a Windows Service, following the house pattern used by
// CorporateDirectoryUpdater and ToolMasterUpdater.
//
// Its first job is the Syteline shipment mirror. Tracking numbers are written to
// Syteline an average of ~5.8 hours after the shipment row is created, so the web
// app cannot rely on a point-in-time read; it checks the mirror and falls through
// to a live IDO query on a miss. This worker keeps the mirror warm.
//
// It is also where scheduled document retrieval will live once documents are pulled
// from source-system APIs rather than uploaded by hand.

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options => options.ServiceName = "Hermes.Sync");

builder.Services.AddHostedService<ShipmentMirrorWorker>();

// The Hermes application database. A factory rather than a scoped context: the workers
// are long-lived singletons and must not hold one open between cycles.
builder.Services.AddDbContextFactory<HermesContext>(options =>
{
    string? connectionString = builder.Configuration.GetConnectionString("app");

    if (!string.IsNullOrWhiteSpace(connectionString))
    {
        options.UseSqlServer(connectionString);
    }
});

// The sweeper recalculates through exactly the same services the web application uses,
// so a status reached in the background is reached the same way and audited identically.
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<IChecklistService, ChecklistService>();
builder.Services.AddScoped<IPacketStatusService, PacketStatusService>();

builder.Services.AddHostedService<PacketStatusSweeper>();

if (OperatingSystem.IsWindows())
{
    builder.Logging.AddEventLog();
}

IHost host = builder.Build();
host.Run();
