using Hermes.EFModels;

namespace Hermes.EFContexts;

/// <summary>
/// The Hermes application database.
/// </summary>
/// <remarks>
/// <para>
/// Mapped to tables created by <c>SQL\Hermes - 1 - App Database.sql</c>. The schema is
/// owned by that script, so this context must follow the DDL and there are no
/// migrations. If the two ever disagree, the script wins.
/// </para>
/// <para>
/// The filtered unique indexes are enforced in the database and intentionally not
/// modelled here: EF has no notion of them, and duplicating the rule in code would give
/// two places to get it wrong. A violation surfaces as a
/// <see cref="DbUpdateException"/> and is handled at the call site.
/// </para>
/// </remarks>
public class HermesContext(DbContextOptions<HermesContext> options) : DbContext(options)
{
    public DbSet<DocumentType> DocumentTypes => Set<DocumentType>();
    public DbSet<ShipmentPacket> ShipmentPackets => Set<ShipmentPacket>();
    public DbSet<PacketTrackingNumber> PacketTrackingNumbers => Set<PacketTrackingNumber>();
    public DbSet<CustomerDocumentRequirement> CustomerDocumentRequirements => Set<CustomerDocumentRequirement>();
    public DbSet<CustomerContact> CustomerContacts => Set<CustomerContact>();
    public DbSet<ShipmentDocument> ShipmentDocuments => Set<ShipmentDocument>();
    public DbSet<EmailSend> EmailSends => Set<EmailSend>();
    public DbSet<EmailRecipient> EmailRecipients => Set<EmailRecipient>();
    public DbSet<EmailSendDocument> EmailSendDocuments => Set<EmailSendDocument>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<PacketRequirementWaiver> PacketRequirementWaivers => Set<PacketRequirementWaiver>();
    public DbSet<ShipCarrier> ShipCarriers => Set<ShipCarrier>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<UsageEvent> UsageEvents => Set<UsageEvent>();
    public DbSet<ImportBatch> ImportBatches => Set<ImportBatch>();
    public DbSet<ImportBatchChange> ImportBatchChanges => Set<ImportBatchChange>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DocumentType>(entity =>
        {
            entity.ToTable("DocumentType");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Code).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(500);
            entity.Property(e => e.TypicalSource).HasMaxLength(50);
            entity.Property(e => e.AcquisitionMethod).HasMaxLength(30);
            entity.Property(e => e.AllowedExtensions).HasMaxLength(200);
            entity.Property(e => e.PiyoviDocumentTypes).HasMaxLength(200);
            entity.Property(e => e.CreatedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ModifiedBy).HasMaxLength(100);
            entity.HasIndex(e => e.Code).IsUnique();
        });

        modelBuilder.Entity<ShipmentPacket>(entity =>
        {
            entity.ToTable("ShipmentPacket");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SiteRef).HasMaxLength(16).IsRequired();
            entity.Property(e => e.OrderNumber).HasMaxLength(40).IsRequired();

            // date, not datetime2 - this is what keeps the packet grain to one day.
            entity.Property(e => e.ShipDate).HasColumnType("date");

            entity.Property(e => e.CustNumSnapshot).HasMaxLength(20).IsRequired();
            entity.Property(e => e.CustNameSnapshot).HasMaxLength(200);
            entity.Property(e => e.ShipToAddressSnapshot).HasMaxLength(500);
            entity.Property(e => e.CustPoSnapshot).HasMaxLength(50);
            entity.Property(e => e.OrderStatusSnapshot).HasMaxLength(10);
            entity.Property(e => e.DocumentStatus).HasMaxLength(10).IsRequired();
            entity.Property(e => e.TransmissionStatus).HasMaxLength(20).IsRequired();
            entity.Property(e => e.CreatedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ModifiedBy).HasMaxLength(100);

            entity.HasIndex(e => new { e.SiteRef, e.OrderNumber, e.ShipDate }).IsUnique();

            // Filtered independently by the dashboard, so one index each rather than a
            // composite that would serve neither.
            entity.HasIndex(e => new { e.DocumentStatus, e.CreatedOn });
            entity.HasIndex(e => new { e.TransmissionStatus, e.CreatedOn });

            // The sweeper's query. Filtered in SQL Server; the in-memory provider used
            // by the tests ignores the filter, which changes nothing about correctness.
            entity.HasIndex(e => e.StatusStaleOn);
        });

        modelBuilder.Entity<PacketTrackingNumber>(entity =>
        {
            entity.ToTable("PacketTrackingNumber");
            entity.HasKey(e => e.Id);

            // Matches Syteline's TrackingNumberType exactly.
            entity.Property(e => e.TrackingNumber).HasMaxLength(34).IsRequired();

            entity.Property(e => e.ShipCode).HasMaxLength(8);
            entity.Property(e => e.ShipDate).HasColumnType("date");
            entity.Property(e => e.ShipmentNumber);

            entity.HasIndex(e => new { e.PacketId, e.TrackingNumber }).IsUnique();

            // Deliberately NOT unique on TrackingNumber alone: one number can cover
            // several orders, so it can legitimately point at several packets.
            entity.HasIndex(e => e.TrackingNumber);

            entity.HasOne(e => e.Packet)
                  .WithMany(p => p.TrackingNumbers)
                  .HasForeignKey(e => e.PacketId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CustomerDocumentRequirement>(entity =>
        {
            entity.ToTable("CustomerDocumentRequirement");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CustNum).HasMaxLength(20).IsRequired();
            entity.Property(e => e.SiteRef).HasMaxLength(16);
            entity.Property(e => e.Notes).HasMaxLength(500);
            entity.Property(e => e.CreatedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ModifiedBy).HasMaxLength(100);

            entity.HasIndex(e => new { e.CustNum, e.CustSeq, e.SiteRef, e.DocumentTypeId }).IsUnique();

            entity.HasOne(e => e.DocumentType)
                  .WithMany()
                  .HasForeignKey(e => e.DocumentTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CustomerContact>(entity =>
        {
            entity.ToTable("CustomerContact");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CustNum).HasMaxLength(20).IsRequired();
            entity.Property(e => e.SiteRef).HasMaxLength(16);
            entity.Property(e => e.ContactName).HasMaxLength(150);
            entity.Property(e => e.Email).HasMaxLength(255).IsRequired();
            entity.Property(e => e.RecipientType).HasMaxLength(10).IsRequired();
            entity.Property(e => e.CreatedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ModifiedBy).HasMaxLength(100);

            // Nullable FK: a null DocumentTypeId means this contact receives everything.
            entity.HasOne(e => e.DocumentType)
                  .WithMany()
                  .HasForeignKey(e => e.DocumentTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ShipmentDocument>(entity =>
        {
            entity.ToTable("ShipmentDocument");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.OriginalFileName).HasMaxLength(260).IsRequired();
            entity.Property(e => e.StoredFileName).HasMaxLength(260).IsRequired();
            entity.Property(e => e.StoredPath).HasMaxLength(500).IsRequired();
            entity.Property(e => e.FileExtension).HasMaxLength(10).IsRequired();
            entity.Property(e => e.ContentType).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ContentHash).HasMaxLength(64);
            entity.Property(e => e.Source).HasMaxLength(20).IsRequired();
            entity.Property(e => e.SourceSystem).HasMaxLength(50);
            entity.Property(e => e.UploadedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.DeletedBy).HasMaxLength(100);

            entity.HasOne(e => e.Packet)
                  .WithMany(p => p.Documents)
                  .HasForeignKey(e => e.PacketId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.DocumentType)
                  .WithMany()
                  .HasForeignKey(e => e.DocumentTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<EmailSend>(entity =>
        {
            entity.ToTable("EmailSend");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SentBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Status).HasMaxLength(20).IsRequired();
            entity.Property(e => e.SubjectSnapshot).HasMaxLength(500);

            entity.HasIndex(e => new { e.PacketId, e.AttemptNumber }).IsUnique();
            entity.HasIndex(e => new { e.PacketId, e.SendBatch });

            entity.HasOne(e => e.Packet)
                  .WithMany(p => p.Sends)
                  .HasForeignKey(e => e.PacketId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<EmailRecipient>(entity =>
        {
            entity.ToTable("EmailRecipient");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EmailAddress).HasMaxLength(255).IsRequired();
            entity.Property(e => e.ContactNameSnapshot).HasMaxLength(150);
            entity.Property(e => e.RecipientType).HasMaxLength(10).IsRequired();

            entity.HasOne(e => e.Send)
                  .WithMany(s => s.Recipients)
                  .HasForeignKey(e => e.EmailSendId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<EmailSendDocument>(entity =>
        {
            entity.ToTable("EmailSendDocument");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.EmailSendId, e.ShipmentDocumentId }).IsUnique();

            entity.HasOne(e => e.Send)
                  .WithMany(s => s.Documents)
                  .HasForeignKey(e => e.EmailSendId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Document)
                  .WithMany()
                  .HasForeignKey(e => e.ShipmentDocumentId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AuditEvent>(entity =>
        {
            entity.ToTable("AuditEvent");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).HasMaxLength(40).IsRequired();
            entity.Property(e => e.Result).HasMaxLength(20);
            entity.Property(e => e.Detail).HasMaxLength(1000);
            entity.Property(e => e.ActedBy).HasMaxLength(100).IsRequired();

            entity.HasIndex(e => new { e.PacketId, e.OccurredOn });
            entity.HasIndex(e => e.OccurredOn);

            // Restrict throughout: an audit row must outlive anything it refers to.
            // Nothing in Hermes hard-deletes, so this only ever guards a mistake.
            entity.HasOne(e => e.Packet)
                  .WithMany()
                  .HasForeignKey(e => e.PacketId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.DocumentType)
                  .WithMany()
                  .HasForeignKey(e => e.DocumentTypeId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Document)
                  .WithMany()
                  .HasForeignKey(e => e.ShipmentDocumentId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Send)
                  .WithMany()
                  .HasForeignKey(e => e.EmailSendId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        // Created by SQL\Hermes - 1 - App Database.sql, section 5a. No foreign keys: a visit is not
        // about any one shipment, and the table must keep working if one is ever removed.
        modelBuilder.Entity<UsageEvent>(entity =>
        {
            entity.ToTable("UsageEvent");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.UserName).HasMaxLength(100).IsRequired();
            entity.Property(e => e.EventType).HasMaxLength(20).IsRequired();
            entity.Property(e => e.Name).HasMaxLength(200).IsRequired();
            entity.HasIndex(e => e.OccurredOn);
        });

        // Created by SQL\Hermes - 1 - App Database.sql, section 5a.
        modelBuilder.Entity<ImportBatch>(entity =>
        {
            entity.ToTable("ImportBatch");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.FileName).HasMaxLength(260);
            entity.Property(e => e.ImportedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.UndoneBy).HasMaxLength(100);
            entity.HasIndex(e => e.ImportedOn);

            entity.HasMany(e => e.Changes)
                  .WithOne()
                  .HasForeignKey(e => e.ImportBatchId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ImportBatchChange>(entity =>
        {
            entity.ToTable("ImportBatchChange");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Change).HasMaxLength(20).IsRequired();
            entity.Property(e => e.PreviousRecipientType).HasMaxLength(10);
            entity.Property(e => e.PreviousContactName).HasMaxLength(150);

            // Navigations rather than bare ids: a created row has no id until it is
            // saved, and this lets the row and its journal entry go in one SaveChanges.
            entity.HasOne(e => e.Requirement)
                  .WithMany()
                  .HasForeignKey(e => e.RequirementId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Contact)
                  .WithMany()
                  .HasForeignKey(e => e.ContactId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ShipCarrier>(entity =>
        {
            entity.ToTable("ShipCarrier");

            // Keyed on the code itself: it is what a shipment carries, and there is no
            // second identity worth inventing.
            entity.HasKey(e => e.ShipCode);
            entity.Property(e => e.ShipCode).HasMaxLength(8);
            entity.Property(e => e.Description).HasMaxLength(100).IsRequired();
            entity.Property(e => e.CarrierCode).HasMaxLength(10);
            entity.Property(e => e.CreatedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.ModifiedBy).HasMaxLength(100);
        });

        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.ToTable("AppSetting");

            // Keyed on the key, like ShipCarrier on its code: the name IS the identity and
            // there is no second one worth inventing.
            entity.HasKey(e => e.SettingKey);
            entity.Property(e => e.SettingKey).HasMaxLength(100);
            entity.Property(e => e.SettingValue).HasMaxLength(400);
            entity.Property(e => e.ModifiedBy).HasMaxLength(100).IsRequired();
        });

        modelBuilder.Entity<PacketRequirementWaiver>(entity =>
        {
            entity.ToTable("PacketRequirementWaiver");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Reason).HasMaxLength(40).IsRequired();
            entity.Property(e => e.Note).HasMaxLength(500);
            entity.Property(e => e.WaivedBy).HasMaxLength(100).IsRequired();
            entity.Property(e => e.RevokedBy).HasMaxLength(100);

            // Filtered so a requirement can be waived, restored and waived again
            // without the earlier rows colliding with the new one.
            entity.HasIndex(e => new { e.PacketId, e.DocumentTypeId })
                  .IsUnique()
                  .HasFilter("[IsActive] = 1");

            entity.HasIndex(e => e.PacketId);

            entity.HasOne(e => e.Packet)
                  .WithMany()
                  .HasForeignKey(e => e.PacketId)
                  .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.DocumentType)
                  .WithMany()
                  .HasForeignKey(e => e.DocumentTypeId)
                  .OnDelete(DeleteBehavior.Restrict);
        });

        base.OnModelCreating(modelBuilder);
    }
}
