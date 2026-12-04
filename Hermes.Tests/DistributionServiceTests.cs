using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Distribution;
using Hermes.Modules.Services;
using Hermes.Modules.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Hermes.Tests;

/// <summary>
/// Covers how a packet becomes messages: recipients grouped by the documents they are
/// configured for, what blocks a send, and how the retry limit counts.
/// </summary>
[TestClass]
public sealed class DistributionServiceTests
{
    private const string Cust = "9023603";
    private const int Seq = 8;
    private const string Site = "BPD";
    private const int PacketId = 1;

    [TestMethod]
    public async Task Plan_GivesARecipientOnlyTheDocumentsTheyAreConfiguredFor()
    {
        // The whole reason distribution fans out: a quality contact set up for the
        // certificate must not receive the commercial invoice.
        Fixture f = await Fixture.CreateAsync();

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(slip, "ap@example.com");
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsTrue(plan.CanSend, plan.Blocked);
        Assert.AreEqual(2, plan.Messages.Count);

        DistributionMessage toAp = plan.Messages.Single(m => m.Recipients.Any(r => r.Email == "ap@example.com"));
        CollectionAssert.AreEqual(new[] { "slip.pdf" }, toAp.Documents.Select(d => d.OriginalFileName).ToArray());

        DistributionMessage toQuality = plan.Messages.Single(m => m.Recipients.Any(r => r.Email == "quality@example.com"));
        CollectionAssert.AreEqual(new[] { "coa.pdf" }, toQuality.Documents.Select(d => d.OriginalFileName).ToArray());
    }

    [TestMethod]
    public async Task Plan_PutsRecipientsWithTheSameDocumentsInOneMessage()
    {
        // Two contacts entitled to the same documents share a mail. Sending them one
        // each would be indistinguishable to them and doubles the relay traffic.
        Fixture f = await Fixture.CreateAsync();

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        f.AddRequirement(slip);
        f.AddContact(slip, "ap@example.com");
        f.AddContact(slip, "jane@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.AreEqual(1, plan.Messages.Count);
        CollectionAssert.AreEqual(
            new[] { "ap@example.com", "jane@example.com" },
            plan.Messages[0].Recipients.Select(r => r.Email).ToArray());
    }

    [TestMethod]
    public async Task Plan_GivesAnAllDocumentsContactEverythingInOneMessage()
    {
        // A NULL DocumentTypeId contact receives every document, and must not be split
        // into one mail per document.
        Fixture f = await Fixture.CreateAsync();

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(null, "shipping@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.AreEqual(1, plan.Messages.Count);
        Assert.AreEqual(2, plan.Messages[0].Documents.Count);
    }

    [TestMethod]
    public async Task Plan_RefusesAnIncompletePacket()
    {
        // Sending half a packet is worse than not sending: the customer believes they
        // have everything.
        Fixture f = await Fixture.CreateAsync();

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(null, "shipping@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsFalse(plan.CanSend);
        StringAssert.Contains(plan.Blocked, "COA");
    }

    [TestMethod]
    public async Task Plan_RefusesWhenNobodyIsConfiguredToReceiveAnything()
    {
        Fixture f = await Fixture.CreateAsync();

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        f.AddRequirement(slip);
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsFalse(plan.CanSend);
        StringAssert.Contains(plan.Blocked, "nobody");
    }

    [TestMethod]
    public void Options_CeilingFitsInOneEmailApiRequestOnceEncoded()
    {
        // EmailAPI answers 413 above 30,000,000 bytes of request, and the files go in it
        // base64-encoded. A ceiling of 30 MB of files let through a 40 MB request; this
        // pins the arithmetic so the default cannot drift back over.
        const long emailApiLimit = 30_000_000;
        const long bodyAndJsonAllowance = 500_000;

        long encoded = 4 * ((DistributionOptions.MaxAcceptedByEmailApi + 2) / 3);
        Assert.IsTrue(encoded + bodyAndJsonAllowance <= emailApiLimit,
            $"{encoded:N0} bytes encoded leaves too little room under {emailApiLimit:N0}.");
        Assert.AreEqual(DistributionOptions.MaxAcceptedByEmailApi, new DistributionOptions().MaxAttachmentBytes);

        var tooHigh = new DistributionOptions { MaxAttachmentBytes = 31_457_280 };
        Assert.IsFalse(
            System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                tooHigh, new(tooHigh), null, validateAllProperties: true),
            "A configured ceiling above what EmailAPI accepts must be refused.");
    }

    [TestMethod]
    public void Options_UploadLimitIsNoLargerThanOneEmailCanCarry()
    {
        // A file over the email ceiling cannot be sent even split, so it must be refused
        // at upload rather than accepted and stranded on the packet.
        Assert.AreEqual(DistributionOptions.MaxAcceptedByEmailApi, new DocumentStoreOptions().MaxFileBytes);

        var tooHigh = new DocumentStoreOptions { Root = "x", MaxFileBytes = 26_214_400 };
        Assert.IsFalse(
            System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                tooHigh, new(tooHigh), null, validateAllProperties: true),
            "An upload limit above what one email can carry must be refused.");
    }

    [TestMethod]
    public async Task Plan_AppliesTheSizeCeilingPerMessageNotPerPacket()
    {
        // Each message is a separate mail, so a packet whose total exceeds the ceiling
        // is still sendable provided no single message does.
        Fixture f = await Fixture.CreateAsync(maxAttachmentBytes: 3000);

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(slip, "ap@example.com");
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf", sizeBytes: 2000);
        f.AddDocument(coa, "coa.pdf", sizeBytes: 2000);
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.AreEqual(4000, plan.TotalBytes, "The packet total is over the ceiling...");
        Assert.IsTrue(plan.CanSend, "...but no single message is, so it must still send.");
    }

    [TestMethod]
    public async Task Plan_SizeBlockNamesTheRecipientAndTheLargestFiles()
    {
        // The block replaces the send button, so it has to tell the technician what to
        // change - which files, and whose email they are on.
        Fixture f = await Fixture.CreateAsync(maxAttachmentBytes: 3 * 1024 * 1024);

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(slip, "ap@example.com");
        f.AddContact(coa, "ap@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf", sizeBytes: 512 * 1024);
        f.AddDocument(coa, "scan.pdf", sizeBytes: 3 * 1024 * 1024);
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsFalse(plan.CanSend);
        StringAssert.Contains(plan.Blocked, "ap@example.com");
        StringAssert.Contains(plan.Blocked, "3.5 MB");
        StringAssert.Contains(plan.Blocked, "smaller copies: scan.pdf (3 MB), slip.pdf (0.5 MB)");
    }

    // ------------------------------------------------------------------ splitting

    /// <summary>
    /// Three documents for one recipient, 14 KB in all under a 10 KB ceiling: too large
    /// for one email, but no file too large on its own.
    /// </summary>
    private static async Task<Fixture> OversizedButSplittableAsync()
    {
        Fixture f = await Fixture.CreateAsync(maxAttachmentBytes: 10_000);

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType invoice = f.AddType("COMMINV", "Commercial Invoice", 20);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 30);

        foreach (DocumentType type in new[] { slip, invoice, coa })
        {
            f.AddRequirement(type);
            f.AddContact(type, "ap@example.com");
        }

        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf", sizeBytes: 6_000);
        f.AddDocument(invoice, "invoice.pdf", sizeBytes: 4_000);
        f.AddDocument(coa, "coa.pdf", sizeBytes: 4_000);
        await f.SaveAsync();

        return f;
    }

    [TestMethod]
    public async Task Plan_OffersASplitWhenOnlyTheTotalIsTooLarge()
    {
        Fixture f = await OversizedButSplittableAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsFalse(plan.CanSend, "Splitting is the technician's choice, never automatic.");
        Assert.IsTrue(plan.CanSplit);
        Assert.AreEqual(2, plan.SplitInto);
    }

    [TestMethod]
    public async Task Plan_SplitsIntoTheFewestEmailsEachUnderTheCeiling()
    {
        Fixture f = await OversizedButSplittableAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId, splitOversized: true);

        Assert.IsTrue(plan.CanSend);
        Assert.IsTrue(plan.IsSplit);
        Assert.AreEqual(2, plan.Messages.Count);
        Assert.IsTrue(plan.Messages.All(m => m.TotalBytes <= 10_000));

        CollectionAssert.AreEquivalent(
            new[] { "slip.pdf", "invoice.pdf", "coa.pdf" },
            plan.Messages.SelectMany(m => m.Documents).Select(d => d.OriginalFileName).ToArray(),
            "Every file goes exactly once.");

        Assert.IsTrue(plan.Messages.All(m => m.Recipients.Single().Email == "ap@example.com"),
            "Splitting changes how many emails, never who receives them.");

        CollectionAssert.AreEqual(new[] { 1, 2 }, plan.Messages.Select(m => m.Part).ToArray());
        Assert.IsTrue(plan.Messages.All(m => m.PartCount == 2));

        // Part 1 carries the first document on the checklist, so the parts read in order.
        Assert.AreEqual("slip.pdf", plan.Messages[0].Documents[0].OriginalFileName);
    }

    [TestMethod]
    public async Task Plan_DoesNotOfferASplitWhenOneFileIsTooLargeOnItsOwn()
    {
        // No split can help: every email that file could go in is over the ceiling.
        Fixture f = await Fixture.CreateAsync(maxAttachmentBytes: 10_000);
        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        f.AddRequirement(slip);
        f.AddContact(slip, "ap@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "huge-scan.pdf", sizeBytes: 12_000);
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId, splitOversized: true);

        Assert.IsFalse(plan.CanSend);
        Assert.IsFalse(plan.CanSplit);
        StringAssert.Contains(plan.Blocked, "huge-scan.pdf");
        StringAssert.Contains(plan.Blocked, "on its own");
    }

    [TestMethod]
    public async Task Send_WithoutSplittingStillRefusesAnOversizedPacket()
    {
        Fixture f = await OversizedButSplittableAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");

        Assert.IsFalse(result.Ok);
        Assert.AreEqual(0, f.Sent.Count);
    }

    [TestMethod]
    public async Task Send_SplitSendsEachPartNumberedInOneBatch()
    {
        Fixture f = await OversizedButSplittableAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester", splitOversized: true);

        Assert.IsTrue(result.Ok);
        Assert.AreEqual(2, f.Sent.Count);
        StringAssert.EndsWith(f.Sent[0].Subject, "- part 1 of 2");
        StringAssert.EndsWith(f.Sent[1].Subject, "- part 2 of 2");

        // In the body too, so a recipient who opens one part knows to look for the rest.
        StringAssert.Contains(f.Sent[0].PlainTextBody, "This is email 1 of 2.");
        StringAssert.Contains(f.Sent[1].HtmlBody, "This is email 2 of 2.");

        // One send, however many emails: the retry limit counts batches.
        await using HermesContext check = f.Context();
        Assert.AreEqual(1, await check.EmailSends.Select(s => s.SendBatch).Distinct().CountAsync());
    }

    [TestMethod]
    public async Task Send_AnEmailThatWasNotSplitCarriesNoPartNumber()
    {
        Fixture f = await Fixture.CreateAsync();
        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        f.AddRequirement(slip);
        f.AddContact(slip, "ap@example.com");
        await f.SaveAsync();
        f.AddDocument(slip, "slip.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester", splitOversized: true);

        Assert.IsFalse(f.Sent.Single().Subject.Contains("part"));
        Assert.IsFalse(f.Sent.Single().PlainTextBody.Contains("This is email"));
    }

    [TestMethod]
    public async Task Send_CountsTheRetryLimitInBatchesNotMessages()
    {
        // One send produces one row per recipient group. Counting rows would exhaust a
        // limit of two on the first send of a packet that fans out to two groups.
        Fixture f = await Fixture.CreateAsync(maxSendAttempts: 2);

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(slip, "ap@example.com");
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionResult first = await f.Service.SendAsync(PacketId, "tester");
        Assert.IsTrue(first.Ok, first.Error);
        Assert.AreEqual(2, first.SendIds.Count, "Two recipient groups means two messages.");

        DistributionResult second = await f.Service.SendAsync(PacketId, "tester");
        Assert.IsTrue(second.Ok, "The second SEND must be allowed - the limit counts sends, not mails.");

        DistributionResult third = await f.Service.SendAsync(PacketId, "tester");
        Assert.IsFalse(third.Ok);
        StringAssert.Contains(third.Error, "limit");

        await using HermesContext check = f.Context();

        Assert.AreEqual(4, await check.EmailSends.CountAsync(), "Two sends of two messages each.");
        Assert.AreEqual(2, await check.EmailSends.Select(s => s.SendBatch).Distinct().CountAsync());
    }

    [TestMethod]
    public async Task Send_SnapshotsRecipientsAndDocumentsAgainstEachMessage()
    {
        // The send history has to stay readable after the configuration changes, so
        // addresses and names are copied rather than looked up later.
        Fixture f = await Fixture.CreateAsync();

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com", contactName: "Quality");
        await f.SaveAsync();

        f.AddDocument(coa, "page1.pdf");
        f.AddDocument(coa, "page2.pdf");
        await f.SaveAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");
        Assert.IsTrue(result.Ok, result.Error);

        await using HermesContext check = f.Context();

        EmailSend send = await check.EmailSends
            .Include(s => s.Recipients)
            .Include(s => s.Documents)
            .SingleAsync();

        Assert.AreEqual(SendStatus.Sent, send.Status);
        Assert.AreEqual("tester", send.SentBy);
        Assert.AreEqual(1, send.Recipients.Count);
        Assert.AreEqual("quality@example.com", send.Recipients[0].EmailAddress);
        Assert.AreEqual("Quality", send.Recipients[0].ContactNameSnapshot);
        Assert.AreEqual(2, send.Documents.Count, "Both pages travelled with the message.");
        ShipmentPacket after = await check.ShipmentPackets.SingleAsync();
        Assert.AreEqual(TransmissionStatus.Sent, after.TransmissionStatus);
        Assert.AreEqual(DocumentStatus.Green, after.DocumentStatus,
            "Sending must not disturb the document status - that is the point of the split.");
    }

    [TestMethod]
    public async Task Send_RecordsAFailedAttemptRatherThanLosingIt()
    {
        // A relay rejection must leave a row saying so. Silently dropping the attempt
        // would let a technician believe the customer has their documents.
        Fixture f = await Fixture.CreateAsync(sendSucceeds: false);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");

        Assert.IsFalse(result.Ok);
        Assert.AreEqual(1, result.SendIds.Count, "The attempt is still recorded.");

        await using HermesContext check = f.Context();

        EmailSend send = await check.EmailSends.SingleAsync();
        Assert.AreEqual(SendStatus.Failed, send.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(send.ErrorMessage));
        ShipmentPacket after = await check.ShipmentPackets.SingleAsync();
        Assert.AreEqual(TransmissionStatus.Failed, after.TransmissionStatus);
        Assert.AreEqual(DocumentStatus.Green, after.DocumentStatus,
            "A failed send does not make the documents incomplete.");
    }

    [TestMethod]
    public async Task Send_RedirectsAwayFromCustomersLocallyButStillSnapshotsTheRealAddress()
    {
        // The safety net for a developer running against real customer configuration.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: "dev@indium.com", environment: "Local");

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        Assert.AreEqual(1, f.Sent.Count);
        Assert.AreEqual("dev@indium.com", f.Sent[0].Recipients.Single().Address);
        StringAssert.Contains(f.Sent[0].Subject, "[TEST]");
        StringAssert.Contains(f.Sent[0].HtmlBody, "quality@example.com");

        await using HermesContext check = f.Context();

        Assert.AreEqual(
            "quality@example.com",
            (await check.EmailRecipients.SingleAsync()).EmailAddress,
            "The history records who the documents were MEANT for.");
    }

    // ---------------------------------------------------------- the stored override
    //
    // The redirect address can be changed from the Admin screen, which writes an
    // AppSetting. These cover the precedence between that and configuration, and that the
    // environment still has the final say over both.

    [TestMethod]
    public async Task TheStoredAddressBeatsTheConfiguredOne()
    {
        // The point of the Admin screen: a tester points mail at themselves without a
        // deployment and without editing appsettings.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: "configured@indium.com", environment: "Development");

        await new AppSettingService(f.Factory, NullLogger<AppSettingService>.Instance)
            .SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "austin");

        Assert.AreEqual("tester@indium.com", await f.Service.RedirectingToAsync());
    }

    [TestMethod]
    public async Task ClearingTheStoredAddressFallsBackToConfiguration()
    {
        // Clearing the field must restore the configured default, not switch redirection
        // off - otherwise emptying a box on an Admin screen starts mailing real customers.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: "configured@indium.com", environment: "Development");

        AppSettingService settings = new(f.Factory, NullLogger<AppSettingService>.Instance);

        await settings.SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "austin");
        await settings.SetAsync(AppSettingKey.EmailRedirectAllTo, null, "austin");

        Assert.AreEqual("configured@indium.com", await f.Service.RedirectingToAsync());
    }

    [TestMethod]
    public async Task AStoredAddressIsStillIgnoredOnADeployedEnvironment()
    {
        // The guard lives on the send path, not on the Admin screen that sets the value.
        // A row written any other way - a restored database, a copied environment, a hand
        // written INSERT - must not be able to divert a customer's documents.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null, environment: "Production");

        await new AppSettingService(f.Factory, NullLogger<AppSettingService>.Instance)
            .SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "austin");

        Assert.IsNull(await f.Service.RedirectingToAsync(),
            "A stored redirect reached a deployed environment.");
    }

    [TestMethod]
    public async Task Send_OnTestingGoesToTheAddressSetOnTheAdminTab()
    {
        // Testing runs against pilot Syteline, whose contacts are real customers'. The
        // address a tester enters on the Test Email tab is where everything must go.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null, environment: "Testing");

        await new AppSettingService(f.Factory, NullLogger<AppSettingService>.Instance)
            .SetAsync(AppSettingKey.EmailRedirectAllTo, "tester@indium.com", "austin");

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");

        Assert.IsTrue(result.Ok, result.Error);
        Assert.AreEqual("tester@indium.com", f.Sent.Single().Recipients.Single().Address);
        Assert.AreEqual(0, f.Sent[0].Cc.Count + f.Sent[0].Bcc.Count, "Nobody else may be copied.");
        StringAssert.Contains(f.Sent[0].Subject, "[TEST]");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public async Task Send_OnTestingWithNoAddressIsRefusedAndMailsNobody(string? configured)
    {
        // Fail closed. On Development an empty redirect mails the real contacts; on
        // Testing that would mail a customer, so the send must be refused instead.
        //
        // "" is what appsettings.json actually ships, so it must count as no address -
        // ResolveRedirectAsync is what turns it into null for the guard to see.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: configured, environment: "Testing");

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");

        Assert.IsFalse(result.Ok);
        Assert.AreEqual(0, f.Sent.Count, "A customer was mailed from Testing.");
        StringAssert.Contains(result.Error, "Test Email");
    }

    [TestMethod]
    public async Task Send_IgnoresTheRedirectOnADeployedEnvironment()
    {
        // A redirect left in configuration on Production would divert every customer's
        // documents to one mailbox, so the environment decides, not the setting.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: "dev@indium.com", environment: "Production");

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        Assert.AreEqual("quality@example.com", f.Sent.Single().Recipients.Single().Address);
        Assert.IsFalse(f.Sent[0].Subject.Contains("[TEST]"));
    }

    [TestMethod]
    public async Task Send_ReportsADocumentMissingFromDiskWithoutLosingTheAttempt()
    {
        // The row survives forever, the file may not. The send has to fail clearly
        // rather than mail a customer an empty attachment.
        Fixture f = await Fixture.CreateAsync(fileOnDisk: false);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "gone.pdf");
        await f.SaveAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");

        Assert.IsFalse(result.Ok);
        StringAssert.Contains(result.Error, "gone.pdf");
        Assert.AreEqual(0, f.Sent.Count, "Nothing may leave when a file is missing.");

        await using HermesContext check = f.Context();
        Assert.AreEqual(SendStatus.Failed, (await check.EmailSends.SingleAsync()).Status);
    }

    [TestMethod]
    public async Task History_ReadsNewestSendFirstButKeepsEachSendInOrder()
    {
        // The panel shows this list as-is. A batch has to read as one event, so the
        // batches descend while the messages inside one ascend.
        Fixture f = await Fixture.CreateAsync();

        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(slip);
        f.AddRequirement(coa);
        f.AddContact(slip, "ap@example.com");
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(slip, "slip.pdf");
        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");
        await f.Service.SendAsync(PacketId, "tester");

        IReadOnlyList<EmailSend> history = await f.Service.HistoryAsync(PacketId);

        Assert.AreEqual(4, history.Count);
        CollectionAssert.AreEqual(
            new[] { 2, 2, 1, 1 },
            history.Select(s => s.SendBatch).ToArray(),
            "Newest send first.");
        CollectionAssert.AreEqual(
            new[] { 3, 4, 1, 2 },
            history.Select(s => s.AttemptNumber).ToArray(),
            "Messages within one send stay in the order they went out.");

        Assert.IsTrue(history.All(s => s.Recipients.Count > 0), "Recipients must be loaded for the panel.");
        Assert.IsTrue(history.All(s => s.Documents.Count > 0), "Attachments must be loaded for the panel.");
    }

    [TestMethod]
    public async Task Send_OpensTheBodyWithTheCustomersOwnPurchaseOrder()
    {
        // The recipient filed the order under their PO, not an Indium order number.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        EmailRequest request = f.Sent.Single();

        StringAssert.Contains(
            request.PlainTextBody,
            "Attached are the documents requested for order: 2716010913");
        StringAssert.Contains(
            request.HtmlBody,
            "Attached are the documents requested for order: 2716010913");
    }

    [TestMethod]
    public async Task Send_CarriesBothOrderNumbersAndTheDocumentCodesInTheSubject()
    {
        // The customer files under their PO, Indium under the MS number. A subject with
        // only one of them makes somebody look the other up.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        string subject = f.Sent.Single().Subject;

        StringAssert.Contains(subject, "PO 2716010913", "The customer's own number.");
        StringAssert.Contains(subject, "order MS00014703", "Indium's number.");
        StringAssert.Contains(subject, "(COA)", "Which documents, so sibling mails differ.");

        await using HermesContext check = f.Context();
        Assert.AreEqual(subject, (await check.EmailSends.SingleAsync()).SubjectSnapshot,
            "The history has to show what was actually sent.");
    }

    [TestMethod]
    public async Task Send_FallsBackToTheIndiumOrderNumberWhenNoPurchaseOrderWasRecorded()
    {
        // Not every order carries a customer PO. Labelling it as Indium's is honest;
        // presenting it as theirs would send them looking for a number they never used.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null, custPo: null);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        StringAssert.Contains(
            f.Sent.Single().PlainTextBody,
            "Attached are the documents requested for Indium order: MS00014703");

        // Without a PO the subject says "order MS00014703" once, not an empty "PO /".
        string subject = f.Sent.Single().Subject;
        StringAssert.Contains(subject, "order MS00014703");
        Assert.IsFalse(subject.Contains("PO "), "There is no PO to quote.");
    }

    [TestMethod]
    public async Task Send_PlacesEachContactInTheHeaderTheyAreConfiguredFor()
    {
        // The defect this test exists for: every recipient used to go into To
        // regardless of configuration, so a blind-copied address was visible to
        // everyone else on the message.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com", "Quality");
        f.AddContact(coa, "watcher@example.com", recipientType: RecipientType.Cc);
        f.AddContact(coa, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionResult result = await f.Service.SendAsync(PacketId, "tester");
        Assert.IsTrue(result.Ok, result.Error);

        EmailRequest sent = f.Sent.Single();

        CollectionAssert.AreEqual(new[] { "quality@example.com" },
            sent.Recipients.Select(r => r.Address).ToArray());
        CollectionAssert.AreEqual(new[] { "watcher@example.com" },
            sent.Cc.Select(r => r.Address).ToArray());
        CollectionAssert.AreEqual(new[] { "archive@example.com" },
            sent.Bcc.Select(r => r.Address).ToArray());
    }

    [TestMethod]
    public async Task Send_NeverLeaksABlindCopiedAddressIntoTheMessageBody()
    {
        // The body lists intended recipients only when redirecting. On a real send it
        // must not, or BCC would be defeated by the very text that documents it.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        f.AddContact(coa, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        EmailRequest sent = f.Sent.Single();

        Assert.IsFalse(sent.PlainTextBody.Contains("archive@example.com"),
            "A blind-copied address must not appear in the plain-text body.");
        Assert.IsFalse(sent.HtmlBody.Contains("archive@example.com"),
            "A blind-copied address must not appear in the HTML body.");
    }

    [TestMethod]
    public async Task Send_SnapshotsTheHeaderEachRecipientWasPlacedIn()
    {
        Fixture f = await Fixture.CreateAsync(redirectAllTo: null);

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        f.AddContact(coa, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        await using HermesContext check = f.Context();

        Dictionary<string, string> byAddress = await check.EmailRecipients
            .ToDictionaryAsync(r => r.EmailAddress, r => r.RecipientType);

        Assert.AreEqual(RecipientType.To, byAddress["quality@example.com"]);
        Assert.AreEqual(RecipientType.Bcc, byAddress["archive@example.com"],
            "History has to show the address was blind-copied, not openly addressed.");
    }

    [TestMethod]
    public async Task Plan_RefusesWhenEveryRecipientForADocumentIsCcOrBcc()
    {
        // EmailAPI rejects a request with no To recipients outright, so this would fail
        // at the relay. Refusing up front names the fix instead.
        Fixture f = await Fixture.CreateAsync();

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsFalse(plan.CanSend);
        StringAssert.Contains(plan.Blocked, "COA");
        StringAssert.Contains(plan.Blocked, "archive@example.com");
        StringAssert.Contains(plan.Blocked, "To");
    }

    [TestMethod]
    public async Task Plan_CopiesACatchAllBlindRecipientOntoTheMessagesThatAreGoingOutAnyway()
    {
        // An archive mailbox configured for EVERY document is entitled to a set no
        // addressed recipient shares, so it can never share their message and always
        // lands in one of its own. Refusing the packet for that would make "copy the
        // archive on everything" impossible to configure - so it is copied onto the real
        // messages instead.
        Fixture f = await Fixture.CreateAsync();

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        f.AddRequirement(coa);
        f.AddRequirement(slip);

        f.AddContact(coa, "quality@example.com");
        f.AddContact(slip, "receiving@example.com");
        f.AddContact(null, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        f.AddDocument(slip, "slip.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsTrue(plan.CanSend, plan.Blocked);
        Assert.AreEqual(2, plan.Messages.Count, "The archive must not add a message of its own.");

        foreach (DistributionMessage message in plan.Messages)
        {
            CollectionAssert.AreEqual(new[] { "archive@example.com" },
                message.Bcc.Select(r => r.Email).ToArray(),
                "The archive is blind-copied on every message, not addressed.");
            Assert.AreEqual(1, message.To.Count, "The configured To recipient is unchanged.");
        }

        CollectionAssert.AreEquivalent(
            new[] { "quality@example.com", "receiving@example.com" },
            plan.Messages.SelectMany(m => m.To).Select(r => r.Email).ToArray());
    }

    [TestMethod]
    public async Task Plan_WillNotCopyABlindRecipientOntoAMessageCarryingDocumentsTheyAreNotConfiguredFor()
    {
        // The reason messages group by document set at all: a contact set up for the
        // certificate must not receive the invoice. Folding a BCC recipient in must not
        // become a way round that, so a message carrying anything beyond their
        // entitlement is left alone and the packet blocks instead.
        Fixture f = await Fixture.CreateAsync();

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        f.AddRequirement(coa);
        f.AddRequirement(slip);

        // One addressed recipient receives both documents in one message.
        f.AddContact(coa, "quality@example.com");
        f.AddContact(slip, "quality@example.com");

        // The archive is configured for the certificate only.
        f.AddContact(coa, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        f.AddDocument(slip, "slip.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsFalse(plan.CanSend, "Copying the archive here would hand it the packing slip.");
        StringAssert.Contains(plan.Blocked, "COA");
        StringAssert.Contains(plan.Blocked, "archive@example.com");

        // COA does have a To recipient here - quality@ - so saying everyone configured for
        // it is CC or BCC would be false, and would send someone looking for a
        // misconfiguration that is not there.
        Assert.IsFalse(plan.Blocked!.Contains("nobody to address the email to"),
            $"The reason must not claim COA has no addressed recipient: {plan.Blocked}");
        StringAssert.Contains(plan.Blocked, "not configured to receive");

        Assert.IsFalse(
            plan.Messages.Any(m => m.Recipients.Any(r => r.Email == "archive@example.com")),
            "The archive must not appear on a message carrying the packing slip.");
    }

    [TestMethod]
    public async Task Plan_CopiesABlindRecipientOntoEveryMessageItFits_EvenWhereTheyOverlap()
    {
        // Three addressed messages, two of which both carry COA: quality@ is configured
        // for COA alone, receiving@ for COA and the packing slip, shipping@ for the BOL.
        // A catch-all archive fits all three, so it is copied on all three and sees COA
        // twice.
        //
        // That is the intended answer, not an oversight. These recipients are copies on
        // correspondence, so what they want is a record of the mail that actually went
        // out - and COA genuinely went out twice, in two emails to two different people.
        // Copying the archive onto only one of those would leave it with no record of the
        // other, which is a worse failure for an archive than a duplicate attachment.
        Fixture f = await Fixture.CreateAsync();

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        DocumentType slip = f.AddType("PACKSLIP", "Packing Slip", 10);
        DocumentType bol = f.AddType("BOL", "Bill of Lading", 30);
        f.AddRequirement(coa);
        f.AddRequirement(slip);
        f.AddRequirement(bol);

        f.AddContact(coa, "quality@example.com");
        f.AddContact(coa, "receiving@example.com");
        f.AddContact(slip, "receiving@example.com");
        f.AddContact(bol, "shipping@example.com");
        f.AddContact(null, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        f.AddDocument(slip, "slip.pdf");
        f.AddDocument(bol, "bol.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsTrue(plan.CanSend, plan.Blocked);
        Assert.AreEqual(3, plan.Messages.Count, "The archive must not add a message of its own.");

        foreach (DistributionMessage message in plan.Messages)
        {
            Assert.AreEqual(1, message.Bcc.Count(r => r.Email == "archive@example.com"),
                "The archive is on each message exactly once, never twice on one.");
        }

        Assert.AreEqual(2, plan.Messages.Count(m => m.DocumentCodes.Contains("COA")),
            "COA really is sent twice, which is why the archive is copied on both.");
    }

    [TestMethod]
    public async Task Plan_TreatsAnAddressConfiguredTwiceAsTheMoreVisibleOfTheTwo()
    {
        // Someone listed as both To and BCC is expected to be seen. Demoting them to
        // BCC would hide a recipient the customer believes is on the message.
        Fixture f = await Fixture.CreateAsync();

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "both@example.com", recipientType: RecipientType.Bcc);
        f.AddContact(coa, "both@example.com", recipientType: RecipientType.To);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        DistributionPlan plan = await f.Service.PlanAsync(PacketId);

        Assert.IsTrue(plan.CanSend, plan.Blocked);
        ChecklistRecipient only = plan.Messages.Single().Recipients.Single();
        Assert.AreEqual(RecipientType.To, only.RecipientType);
    }

    [TestMethod]
    public async Task Send_CollapsesEveryHeaderIntoOneAddressWhenRedirecting()
    {
        // Preserving CC and BCC under redirect would send the developer three copies
        // and prove nothing.
        Fixture f = await Fixture.CreateAsync(redirectAllTo: "dev@indium.com");

        DocumentType coa = f.AddType("COA", "Certificate of Analysis", 20);
        f.AddRequirement(coa);
        f.AddContact(coa, "quality@example.com");
        f.AddContact(coa, "watcher@example.com", recipientType: RecipientType.Cc);
        f.AddContact(coa, "archive@example.com", recipientType: RecipientType.Bcc);
        await f.SaveAsync();

        f.AddDocument(coa, "coa.pdf");
        await f.SaveAsync();

        await f.Service.SendAsync(PacketId, "tester");

        EmailRequest sent = f.Sent.Single();

        Assert.AreEqual("dev@indium.com", sent.Recipients.Single().Address);
        Assert.AreEqual(0, sent.Cc.Count);
        Assert.AreEqual(0, sent.Bcc.Count);

        // The test banner still has to say where each would have gone, by header.
        StringAssert.Contains(sent.PlainTextBody, "To: quality@example.com");
        StringAssert.Contains(sent.PlainTextBody, "CC: watcher@example.com");
        StringAssert.Contains(sent.PlainTextBody, "BCC: archive@example.com");
    }

    // ------------------------------------------------------------------ fixture

    private sealed class Fixture
    {
        public required DistributionService Service { get; init; }
        public required List<EmailRequest> Sent { get; init; }
        public required InMemoryFactory Factory { get; init; }
        public required HermesContext Seed { get; init; }

        public HermesContext Context() => Factory.CreateDbContext();

        public static async Task<Fixture> CreateAsync(
            long maxAttachmentBytes = DistributionOptions.MaxAcceptedByEmailApi,
            int maxSendAttempts = 3,
            bool sendSucceeds = true,
            bool fileOnDisk = true,
            string? redirectAllTo = null,
            string environment = "Local",
            string? custPo = "2716010913")
        {
            InMemoryFactory factory = new(Guid.NewGuid().ToString());
            HermesContext seed = factory.CreateDbContext();

            seed.ShipmentPackets.Add(new ShipmentPacket
            {
                Id = PacketId,
                SiteRef = Site,
                OrderNumber = "MS00014703",
                ShipDate = new DateOnly(2021, 5, 10),
                CustNumSnapshot = Cust,
                CustSeqSnapshot = Seq,
                CustPoSnapshot = custPo,
                DocumentStatus = DocumentStatus.Yellow,
                TransmissionStatus = TransmissionStatus.NotSent,
                CreatedBy = "tester"
            });
            await seed.SaveChangesAsync();

            List<EmailRequest> sent = [];

            Mock<IEmailApiClient> email = new();
            email.Setup(c => c.SendAsync(It.IsAny<EmailRequest>(), It.IsAny<CancellationToken>()))
                 .Callback<EmailRequest, CancellationToken>((r, _) => sent.Add(r))
                 .ReturnsAsync(sendSucceeds
                     ? EmailSendOutcome.Sent
                     : EmailSendOutcome.Failed("The relay rejected every recipient address."));

            Mock<IDocumentStore> store = new();
            store.Setup(s => s.OpenRead(It.IsAny<string>()))
                 .Returns(() => fileOnDisk ? new MemoryStream([1, 2, 3, 4]) : null);

            Mock<IWebHostEnvironment> host = new();
            host.SetupGet(h => h.EnvironmentName).Returns(environment);

            return new Fixture
            {
                Factory = factory,
                Seed = seed,
                Sent = sent,
                Service = new DistributionService(
                    factory,
                    new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
                    store.Object,
                    email.Object,
                    new PacketStatusService(
                        new ChecklistService(factory, NullLogger<ChecklistService>.Instance),
                        new AuditService(factory, NullLogger<AuditService>.Instance),
                NullLogger<PacketStatusService>.Instance),
                    new AuditService(factory, NullLogger<AuditService>.Instance),
                    Options.Create(new DistributionOptions
                    {
                        MaxAttachmentBytes = maxAttachmentBytes,
                        MaxSendAttempts = maxSendAttempts
                    }),
                    Options.Create(new EmailOptions
                    {
                        BaseUrl = "https://apis-dev.ica.com/EmailAPI/",
                        RedirectAllTo = redirectAllTo
                    }),
                    // The real service, on the same in-memory database. These tests cover
                    // the CONFIGURED redirect, so no setting is stored and it falls through
                    // to EmailOptions - which is the behaviour that has to keep working now
                    // that a stored value can override it.
                    new AppSettingService(factory, NullLogger<AppSettingService>.Instance),
                    host.Object,
                    NullLogger<DistributionService>.Instance)
            };
        }

        public Task SaveAsync() => Seed.SaveChangesAsync();

        public DocumentType AddType(string code, string name, int sort)
        {
            DocumentType type = new()
            {
                Code = code,
                Name = name,
                SortOrder = sort,
                IsActive = true,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = "tester"
            };
            Seed.DocumentTypes.Add(type);
            Seed.SaveChanges();
            return type;
        }

        public void AddRequirement(DocumentType type, bool isRequired = true) =>
            Seed.CustomerDocumentRequirements.Add(new CustomerDocumentRequirement
            {
                CustNum = Cust,
                CustSeq = Seq,
                SiteRef = Site,
                DocumentTypeId = type.Id,
                IsRequired = isRequired,
                IsActive = true,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = "tester"
            });

        public void AddContact(DocumentType? type, string email, string? contactName = null,
                               string recipientType = RecipientType.To) =>
            Seed.CustomerContacts.Add(new CustomerContact
            {
                CustNum = Cust,
                CustSeq = Seq,
                SiteRef = Site,
                DocumentTypeId = type?.Id,
                ContactName = contactName,
                Email = email,
                RecipientType = recipientType,
                IsActive = true,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = "tester"
            });

        public void AddDocument(DocumentType type, string fileName, long sizeBytes = 1024) =>
            Seed.ShipmentDocuments.Add(new ShipmentDocument
            {
                PacketId = PacketId,
                DocumentTypeId = type.Id,
                OriginalFileName = fileName,
                StoredFileName = $"doc_{fileName}",
                StoredPath = $@"{Cust}\{Site}-MS00014703-20210510\doc_{fileName}",
                FileExtension = ".pdf",
                ContentType = "application/pdf",
                FileSizeBytes = sizeBytes,
                Source = DocumentSource.Uploaded,
                UploadedOn = DateTime.UtcNow,
                UploadedBy = "tester"
            });
    }

    private sealed class InMemoryFactory(string databaseName) : IDbContextFactory<HermesContext>
    {
        public HermesContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<HermesContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
    }
}
