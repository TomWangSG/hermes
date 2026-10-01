using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers the rule that a sent packet is finished, and the marking that keeps open
/// packets in step when customer configuration changes underneath them.
/// </summary>
[TestClass]
public sealed class PacketStatusInvalidationTests
{
    private const string Cust = "9033502";
    private const string Site = "ECD";

    private string database = null!;

    [TestInitialize]
    public void Setup() => database = Guid.NewGuid().ToString();

    // ------------------------------------------------------------------ the freeze

    [TestMethod]
    public async Task ASentPacketKeepsItsStatusWhateverTheConfigurationNowSays()
    {
        // The paperwork went out complete by the rules that applied that day. Restating
        // it later says something untrue about a closed transaction - and it is what put
        // a dispatched packet on the dashboard reading Blocked.
        await using HermesContext seed = Context();

        ShipmentPacket packet = Packet(seed, TransmissionStatus.Sent, DocumentStatus.Green);
        await seed.SaveChangesAsync();

        // No configuration at all now, which would otherwise derive Red.
        string derived = await Statuses().RefreshAsync(seed, packet, "tester");

        Assert.AreEqual(DocumentStatus.Green, derived);
        Assert.AreEqual(DocumentStatus.Green, packet.DocumentStatus);
    }

    [TestMethod]
    public async Task AFailedSendDoesNotFreezeThePacket()
    {
        // Nothing reached anyone, so the packet still needs work and still tracks
        // configuration.
        await using HermesContext seed = Context();

        ShipmentPacket packet = Packet(seed, TransmissionStatus.Failed, DocumentStatus.Green);
        await seed.SaveChangesAsync();

        Assert.AreEqual(DocumentStatus.Red, await Statuses().RefreshAsync(seed, packet, "tester"),
            "No configuration means Red, and a failed send must not hide that.");
    }

    [TestMethod]
    public async Task APartiallySentPacketDoesNotFreezeEither()
    {
        // Somebody is still owed their documents.
        await using HermesContext seed = Context();

        ShipmentPacket packet = Packet(seed, TransmissionStatus.PartiallySent, DocumentStatus.Green);
        await seed.SaveChangesAsync();

        Assert.AreEqual(DocumentStatus.Red, await Statuses().RefreshAsync(seed, packet, "tester"));
    }

    [TestMethod]
    public async Task AFrozenPacketRecordsNoStatusChangeEvent()
    {
        // Silence, not a spurious audit entry claiming the packet moved.
        await using HermesContext seed = Context();

        ShipmentPacket packet = Packet(seed, TransmissionStatus.Sent, DocumentStatus.Green);
        await seed.SaveChangesAsync();

        await Statuses().RefreshAsync(seed, packet, "tester");
        await seed.SaveChangesAsync();

        await using HermesContext check = Context();
        Assert.AreEqual(0, await check.AuditEvents
            .CountAsync(e => e.EventType == AuditEventType.DocumentStatusChanged));
    }

    // ------------------------------------------------------------------ the marking

    [TestMethod]
    public async Task ChangingConfigurationMarksOpenPacketsAndSpareTheSentOnes()
    {
        await using HermesContext seed = Context();

        ShipmentPacket open = Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow);
        ShipmentPacket failed = Packet(seed, TransmissionStatus.Failed, DocumentStatus.Green);
        ShipmentPacket sent = Packet(seed, TransmissionStatus.Sent, DocumentStatus.Green);
        await seed.SaveChangesAsync();

        int marked = await Invalidator().InvalidateCustomerAsync(Cust);

        Assert.AreEqual(2, marked, "The open and failed packets; not the sent one.");

        await using HermesContext check = Context();
        Assert.IsNotNull((await check.ShipmentPackets.FindAsync(open.Id))!.StatusStaleOn);
        Assert.IsNotNull((await check.ShipmentPackets.FindAsync(failed.Id))!.StatusStaleOn);
        Assert.IsNull((await check.ShipmentPackets.FindAsync(sent.Id))!.StatusStaleOn,
            "A sent packet is finished and must never be marked.");
    }

    [TestMethod]
    public async Task AnotherCustomersPacketsAreLeftAlone()
    {
        await using HermesContext seed = Context();

        ShipmentPacket mine = Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow);
        ShipmentPacket theirs = Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow, cust: "9023603");
        await seed.SaveChangesAsync();

        await Invalidator().InvalidateCustomerAsync(Cust);

        await using HermesContext check = Context();
        Assert.IsNotNull((await check.ShipmentPackets.FindAsync(mine.Id))!.StatusStaleOn);
        Assert.IsNull((await check.ShipmentPackets.FindAsync(theirs.Id))!.StatusStaleOn);
    }

    [TestMethod]
    public async Task AnAlreadyMarkedPacketKeepsItsOriginalMark()
    {
        // Otherwise a customer whose configuration is edited repeatedly would keep
        // pushing its own packets to the back of the sweeper's queue.
        await using HermesContext seed = Context();

        ShipmentPacket packet = Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow);
        await seed.SaveChangesAsync();

        await Invalidator().InvalidateCustomerAsync(Cust);

        await using HermesContext read = Context();
        DateTime? first = (await read.ShipmentPackets.FindAsync(packet.Id))!.StatusStaleOn;

        int second = await Invalidator().InvalidateCustomerAsync(Cust);

        Assert.AreEqual(0, second, "Nothing new to mark.");

        await using HermesContext check = Context();
        Assert.AreEqual(first, (await check.ShipmentPackets.FindAsync(packet.Id))!.StatusStaleOn);
    }

    [TestMethod]
    public async Task SeveralCustomersAreMarkedInOneCall()
    {
        // What a bulk CSV import needs.
        await using HermesContext seed = Context();

        Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow);
        Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow, cust: "9023603");
        Packet(seed, TransmissionStatus.NotSent, DocumentStatus.Yellow, cust: "9027010");
        await seed.SaveChangesAsync();

        Assert.AreEqual(2, await Invalidator().InvalidateCustomersAsync([Cust, "9023603"]));
    }

    [TestMethod]
    public async Task MarkingNothingIsHarmless()
    {
        Assert.AreEqual(0, await Invalidator().InvalidateCustomersAsync([]));
        Assert.AreEqual(0, await Invalidator().InvalidateCustomersAsync(["   "]));
    }

    // ------------------------------------------------------------------ helpers

    private IPacketStatusInvalidator Invalidator() =>
        new PacketStatusInvalidator(
            new InMemoryFactory(database), NullLogger<PacketStatusInvalidator>.Instance);

    private IPacketStatusService Statuses()
    {
        InMemoryFactory factory = new(database);

        return new PacketStatusService(
            new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
            new AuditService(factory, NullLogger<AuditService>.Instance),
            NullLogger<PacketStatusService>.Instance);
    }

    private HermesContext Context() => new InMemoryFactory(database).CreateDbContext();

    private static ShipmentPacket Packet(
        HermesContext context, string transmission, string documents, string cust = Cust)
    {
        ShipmentPacket packet = new()
        {
            SiteRef = Site,
            OrderNumber = $"MS{Guid.NewGuid().ToString("N")[..8]}",
            ShipDate = new DateOnly(2024, 6, 13),
            CustNumSnapshot = cust,
            CustSeqSnapshot = 1,
            DocumentStatus = documents,
            TransmissionStatus = transmission,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = "seed"
        };

        context.ShipmentPackets.Add(packet);
        return packet;
    }

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
