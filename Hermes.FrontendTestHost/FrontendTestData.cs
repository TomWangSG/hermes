using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Piyovi;
using Indium.Common.EFContexts;
using Indium.Common.EFModels;

namespace Hermes.FrontendTestHost;

/// <summary>
/// What the Playwright suite runs against: a handful of shipments opened, documented and sent over the last few
/// days, so every figure on Admin &gt; Metrics has something to count.
/// COUNTERPART: front-end-tests/playwright/fixtures.mjs holds the figures this seed should produce. Change one,
/// change the other. If they drift, admin/metrics.spec.mjs ("shows the shipment figures") fails; it doesn't pass
/// quietly.
/// </summary>
/// <remarks>
/// Dated relative to today rather than fixed, so it always falls inside the Metrics tab's default "Last 30 days".
/// No UsageEvent rows are seeded: the suite produces those itself by using the app, which is the point.
/// </remarks>
public sealed class FrontendTestData : IDisposable
{
    public const string SiteCode = "ECD";

    public FrontendTestData()
    {
        DocumentRoot = Path.Combine(Path.GetTempPath(), "hermes-frontend-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DocumentRoot);
    }

    /// <summary>The document store root. Nothing in the suite uploads, but the option is validated on start.</summary>
    public string DocumentRoot { get; }

    /// <summary>
    /// Indium.Common.Models.User finds the employee by SamaccountName = the part of Identity.Name after the backslash.
    /// </summary>
    public static string SamAccountName(string userName) => userName.Split('\\').Last();

    public void Seed(HermesContext hermes, CommonContext common, string userName)
    {
        common.CmSiteMasters.Add(new CmSiteMaster { Id = 1, Gkey = Guid.NewGuid(), SiteCode = SiteCode, SiteName = "Clinton", TimeZone = "Eastern Standard Time", IsActive = true });
        common.CmEmployeeMasters.Add(new CmEmployeeMaster
        {
            Id = 1,
            Gkey = Guid.NewGuid(),
            FullName = "Hermes Frontend Test",
            FirstName = "Hermes",
            LastName = "Frontend Test",
            SiteId = 1,
            SamaccountName = SamAccountName(userName),
            ActiveForDisplay = true,
            LastUpdated = DateTime.Now
        });
        common.SaveChanges();

        DateTime today = DateTime.Today;

        hermes.DocumentTypes.AddRange(
            DocumentType(1, "PACKSLIP", "Packing Slip"),
            DocumentType(2, "COA", "Certificate of Analysis"),
            DocumentType(3, "COMMINV", "Commercial Invoice"));

        // Four shipments opened: three at ECD, one at BPD; two customers named, one known only by number.
        hermes.ShipmentPackets.AddRange(
            Packet(1, "ECD", "MS00000001", "9033502", "Acme Electronics", today.AddDays(-6).AddHours(8)),
            Packet(2, "ECD", "MS00000002", "9033502", "Acme Electronics", today.AddDays(-5).AddHours(9)),
            Packet(3, "ECD", "MS00000003", "147814", "Vertex Assembly", today.AddDays(-3).AddHours(10)),
            Packet(4, "BPD", "MS00000004", "155001", null, today.AddDays(-2).AddHours(11)));

        // Four documents attached, one of them pulled from Piyovi.
        hermes.ShipmentDocuments.AddRange(
            Document(1, 1, 1, today.AddDays(-6).AddHours(9), null),
            Document(2, 1, 2, today.AddDays(-6).AddHours(9), null),
            Document(3, 2, 1, today.AddDays(-5).AddHours(10), PiyoviRetrievalService.SourceSystem),
            Document(4, 3, 2, today.AddDays(-3).AddHours(11), null));

        // Packet 1 sent first time; packet 2 failed, then went as two emails. Two shipments sent, 3 of 4 emails delivered.
        hermes.EmailSends.AddRange(
            Send(1, 1, today.AddDays(-6).AddHours(12), SendStatus.Sent),
            Send(2, 2, today.AddDays(-5).AddHours(12), SendStatus.Failed),
            Send(3, 2, today.AddDays(-5).AddHours(13), SendStatus.Sent),
            Send(4, 2, today.AddDays(-5).AddHours(13), SendStatus.Sent));

        hermes.PacketRequirementWaivers.Add(new PacketRequirementWaiver
        {
            Id = 1,
            PacketId = 3,
            DocumentTypeId = 3,
            Reason = "NotApplicable",
            WaivedOn = today.AddDays(-3).AddHours(12),
            WaivedBy = userName
        });

        hermes.SaveChanges();

        DocumentType DocumentType(int id, string code, string name) => new()
        {
            Id = id, Code = code, Name = name, CreatedBy = "seed"
        };

        ShipmentPacket Packet(int id, string site, string order, string custNum, string? custName, DateTime opened) => new()
        {
            Id = id,
            SiteRef = site,
            OrderNumber = order,
            ShipDate = DateOnly.FromDateTime(opened),
            CustNumSnapshot = custNum,
            CustSeqSnapshot = 1,
            CustNameSnapshot = custName,
            CreatedOn = opened,
            CreatedBy = userName
        };

        ShipmentDocument Document(int id, int packetId, int typeId, DateTime on, string? source) => new()
        {
            Id = id,
            PacketId = packetId,
            DocumentTypeId = typeId,
            OriginalFileName = $"document-{id}.pdf",
            StoredFileName = $"document-{id}.pdf",
            StoredPath = Path.Combine(DocumentRoot, $"document-{id}.pdf"),
            FileExtension = ".pdf",
            ContentType = "application/pdf",
            FileSizeBytes = 1024,
            UploadedOn = on,
            UploadedBy = userName,
            SourceSystem = source
        };

        EmailSend Send(int id, int packetId, DateTime on, string status) => new()
        {
            Id = id, PacketId = packetId, SentOn = on, SentBy = userName, Status = status, AttemptNumber = 1, SendBatch = 1
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(DocumentRoot, recursive: true); } catch { /* best effort */ }
    }
}
