using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Hermes.Modules.Syteline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers packet creation and tracking-number reconciliation.
/// </summary>
/// <remarks>
/// Uses the in-memory provider, which does <b>not</b> enforce unique indexes. So these
/// cover the service's own logic — idempotent open, no duplicate tracking numbers — and
/// deliberately not the concurrent-insert path, which depends on the real database's
/// unique index and is only meaningful against SQL Server.
/// </remarks>
[TestClass]
public sealed class PacketServiceTests
{
    private static ShipmentEvent Shipment(
        string site = "ECD",
        string order = "MS01380272",
        string? custNum = "9033502",
        params string[] trackingNumbers) => new()
    {
        SiteRef = site,
        OrderNumber = order,
        ShipDate = new DateOnly(2024, 6, 13),
        CustNum = custNum,

        // Customer number and ship-to come from the same SLCoAlls row, so when the order
        // does not resolve both are null. Modelling that faithfully matters here.
        CustSeq = custNum is null ? null : 1,
        CustPo = custNum is null ? null : "J20P82023",
        OrderStatus = custNum is null ? null : "O",
        Packages = trackingNumbers
            .Select(t => new ShipmentPackage(t, "FXIP", new DateOnly(2024, 6, 13)))
            .ToList()
    };

    private static PacketService NewService(out IDbContextFactory<HermesContext> factory)
    {
        factory = new InMemoryContextFactory(Guid.NewGuid().ToString());
        return new PacketService(
            factory,
            new PacketStatusService(
                new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
                new AuditService(factory, NullLogger<AuditService>.Instance),
                NullLogger<PacketStatusService>.Instance),
            new AuditService(factory, NullLogger<AuditService>.Instance),
            NullLogger<PacketService>.Instance);
    }

    [TestMethod]
    public async Task OpenAsync_CreatesThePacketAndSnapshotsTheCustomer()
    {
        PacketService service = NewService(out _);

        ShipmentPacket packet = await service.OpenAsync(
            Shipment(trackingNumbers: "733876820170"), "tester");

        Assert.IsTrue(packet.Id > 0);
        Assert.AreEqual("ECD", packet.SiteRef);
        Assert.AreEqual("MS01380272", packet.OrderNumber);
        Assert.AreEqual(new DateOnly(2024, 6, 13), packet.ShipDate);
        Assert.AreEqual("9033502", packet.CustNumSnapshot);
        Assert.AreEqual(1, packet.CustSeqSnapshot);
        // Red, not Yellow: this shipment's customer has no configuration seeded, which
        // is precisely the condition a technician cannot clear by uploading. OpenAsync
        // recalculates before returning, so the blocked state is visible immediately.
        Assert.AreEqual(DocumentStatus.Red, packet.DocumentStatus);
        Assert.AreEqual(TransmissionStatus.NotSent, packet.TransmissionStatus);
        Assert.AreEqual("tester", packet.CreatedBy);

        // No configuration, so nothing is required. The counts are written on open
        // whether or not the status moved - gating the save on a status change used to
        // discard them, which showed up as a packet reading "Complete" and "0 of 0".
        Assert.AreEqual(0, packet.RequiredDocumentCount);
        Assert.AreEqual(0, packet.SuppliedDocumentCount);
    }

    [TestMethod]
    public async Task OpenAsync_RecordsEachTrackingNumberExactlyOnce()
    {
        // Guards a real defect: assigning the FK and also adding to the navigation
        // collection produced a phantom duplicate in memory while the database held one
        // row, so the screen showed the same tracking number twice.
        PacketService service = NewService(out _);

        ShipmentPacket packet = await service.OpenAsync(
            Shipment(trackingNumbers: "733876820170"), "tester");

        Assert.AreEqual(1, packet.TrackingNumbers.Count);
        Assert.AreEqual("733876820170", packet.TrackingNumbers[0].TrackingNumber);
    }

    [TestMethod]
    public async Task OpenAsync_IsIdempotent_ReopeningReturnsTheSamePacket()
    {
        PacketService service = NewService(out _);
        ShipmentEvent shipment = Shipment(trackingNumbers: "733876820170");

        ShipmentPacket first = await service.OpenAsync(shipment, "tester");
        ShipmentPacket second = await service.OpenAsync(shipment, "someone-else");

        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual("tester", second.CreatedBy, "CreatedBy must not be overwritten on reopen.");
        Assert.AreEqual(1, second.TrackingNumbers.Count, "Reopening must not duplicate tracking numbers.");
    }

    [TestMethod]
    public async Task OpenAsync_KeepsSeveralTrackingNumbersForOneShipmentEvent()
    {
        // Same-day multi-package: one packet, several tracking numbers.
        PacketService service = NewService(out _);

        ShipmentPacket packet = await service.OpenAsync(
            Shipment(trackingNumbers: ["525465302544", "525465302603"]), "tester");

        Assert.AreEqual(2, packet.TrackingNumbers.Count);
    }

    [TestMethod]
    public async Task OpenAsync_AddsATrackingNumberThatAppearsLater()
    {
        // A tracking number reaches Syteline ~5.8 hours after the shipment row, so a
        // packet opened early must pick it up on a later open.
        PacketService service = NewService(out IDbContextFactory<HermesContext> factory);

        await service.OpenAsync(Shipment(trackingNumbers: []), "tester");
        ShipmentPacket reopened = await service.OpenAsync(
            Shipment(trackingNumbers: "733876820170"), "tester");

        Assert.AreEqual(1, reopened.TrackingNumbers.Count);

        await using HermesContext verify = await factory.CreateDbContextAsync();
        Assert.AreEqual(1, await verify.PacketTrackingNumbers.CountAsync());
        Assert.AreEqual(1, await verify.ShipmentPackets.CountAsync());
    }

    [TestMethod]
    public async Task OpenAsync_TreatsADifferentShipDateAsASeparatePacket()
    {
        // The partial-shipment case: the same order shipping again weeks later is a
        // different packet, not the same one.
        PacketService service = NewService(out IDbContextFactory<HermesContext> factory);

        ShipmentPacket january = await service.OpenAsync(
            Shipment(trackingNumbers: "111111111111"), "tester");

        ShipmentEvent later = Shipment(trackingNumbers: "222222222222") with
        {
            ShipDate = new DateOnly(2024, 9, 2)
        };
        ShipmentPacket september = await service.OpenAsync(later, "tester");

        Assert.AreNotEqual(january.Id, september.Id);

        await using HermesContext verify = await factory.CreateDbContextAsync();
        Assert.AreEqual(2, await verify.ShipmentPackets.CountAsync());
    }

    [TestMethod]
    public async Task OpenAsync_StoresAnEmptyCustomerWhenTheOrderDidNotResolve()
    {
        // CustNumSnapshot is NOT NULL, so an unresolved order must still persist. The
        // condition is surfaced in the UI rather than blocking packet creation.
        PacketService service = NewService(out _);

        ShipmentPacket packet = await service.OpenAsync(
            Shipment(custNum: null, trackingNumbers: "733876820170"), "tester");

        Assert.AreEqual(string.Empty, packet.CustNumSnapshot);
        Assert.AreEqual(0, packet.CustSeqSnapshot);
    }

    private sealed class InMemoryContextFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .ConfigureWarnings(w => w.Ignore(
                    Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
                .Options);
    }
}
