using System.Data.Common;
using Dapper;
using Hermes.EFContexts;
using Hermes.EFModels;

namespace Hermes.Modules.Services;

/// <summary>
/// The customer, ship-to and site a configuration row applies to.
/// </summary>
/// <remarks>
/// A null <see cref="CustSeq"/> means every ship-to for the customer; a null
/// <see cref="SiteRef"/> means every site. That is what makes a broad default and a
/// narrow override expressible in the same table.
/// </remarks>
public sealed record ConfigScope(string CustNum, int? CustSeq, string? SiteRef)
{
    public string Describe()
    {
        string shipTo = CustSeq is null ? "all ship-tos" : $"ship-to {CustSeq}";
        string site = string.IsNullOrWhiteSpace(SiteRef) ? "all sites" : $"site {SiteRef}";
        return $"{CustNum} · {shipTo} · {site}";
    }
}

/// <summary>
/// A scope that already has configuration, with enough detail to judge it at a glance.
/// </summary>
/// <remarks>
/// The counts are the point: a scope with requirements but no recipients cannot be
/// distributed, and that is invisible from the scope alone.
/// </remarks>
public sealed record ConfigScopeSummary(
    ConfigScope Scope,
    int RequiredDocuments,
    int OptionalDocuments,
    int Recipients)
{
    /// <summary>
    /// Everything in this scope has been deactivated. The rows still exist — historical
    /// packets reference them — so the scope can be reopened and re-enabled.
    /// </summary>
    public bool IsRemoved => RequiredDocuments == 0 && OptionalDocuments == 0 && Recipients == 0;
}

/// <summary>A recipient of one document, or of everything when the type is null.</summary>
public sealed record ConfigContact(
    int Id,
    int? DocumentTypeId,
    string Email,
    string? ContactName,
    string RecipientType,
    bool IsActive);

/// <summary>One document type, with whether this scope requires it and who receives it.</summary>
public sealed record ConfigRow
{
    public required int DocumentTypeId { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string? TypicalSource { get; init; }
    public int SortOrder { get; init; }

    /// <summary>Null when this scope has no requirement row for the document type.</summary>
    public int? RequirementId { get; init; }

    public bool IsConfigured => RequirementId is not null;
    public bool IsRequired { get; init; }
    public bool IsActive { get; init; }

    public required IReadOnlyList<ConfigContact> Contacts { get; init; }
}

/// <summary>
/// Why a configuration change was refused. Returned, never thrown - the same shape
/// upload validation uses, because a rejected change is an ordinary outcome rather than
/// a fault.
/// </summary>
public sealed record ConfigChangeResult(bool Ok, string? Error = null)
{
    public static readonly ConfigChangeResult Success = new(true);
    public static ConfigChangeResult Rejected(string error) => new(false, error);
}

public interface ICustomerConfigService
{
    Task<IReadOnlyList<ConfigRow>> LoadAsync(ConfigScope scope, CancellationToken ct = default);

    /// <summary>Contacts with no document type — they receive every document.</summary>
    Task<IReadOnlyList<ConfigContact>> LoadCatchAllContactsAsync(ConfigScope scope, CancellationToken ct = default);

    /// <summary>
    /// Adds, removes or re-flags one document requirement.
    /// </summary>
    /// <remarks>
    /// Refuses any change that would leave the scope configured but with nothing
    /// required. See <see cref="CustomerConfigService"/> for why that state is invalid.
    /// </remarks>
    Task<ConfigChangeResult> SetRequirementAsync(
        ConfigScope scope, int documentTypeId, bool configured, bool isRequired, string user,
        CancellationToken ct = default);

    Task AddContactAsync(
        ConfigScope scope, int? documentTypeId, string email, string? contactName,
        string recipientType, string user, CancellationToken ct = default);

    /// <summary>Deactivates rather than deletes — historical packets reference contacts.</summary>
    Task DeactivateContactAsync(int contactId, string user, CancellationToken ct = default);

    /// <summary>
    /// Deactivates every requirement and recipient in a scope, and returns how many rows
    /// were affected. Nothing is deleted, so the scope can be reopened and re-enabled.
    /// </summary>
    Task<int> RemoveScopeAsync(ConfigScope scope, string user, CancellationToken ct = default);

    Task<IReadOnlyList<ConfigScopeSummary>> ListConfiguredScopesAsync(CancellationToken ct = default);
}

public sealed class CustomerConfigService(
    IDbContextFactory<HermesContext> contextFactory,
    IPacketStatusInvalidator invalidator,
    ILogger<CustomerConfigService> logger) : ICustomerConfigService
{
    public async Task<IReadOnlyList<ConfigRow>> LoadAsync(ConfigScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        string custNum = scope.CustNum.Trim();
        string? site = Normalise(scope.SiteRef);

        // Every document type is listed, configured or not, so an administrator can see
        // what is available rather than only what has already been chosen.
        List<DocumentType> types = await context.DocumentTypes
            .Where(d => d.IsActive)
            .OrderBy(d => d.SortOrder).ThenBy(d => d.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Exact scope only. This screen edits one scope at a time; showing inherited
        // rows here would make it unclear which row a change would write to.
        List<CustomerDocumentRequirement> requirements = await context.CustomerDocumentRequirements
            .Where(r => r.CustNum == custNum && r.CustSeq == scope.CustSeq && r.SiteRef == site)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        List<CustomerContact> contacts = await context.CustomerContacts
            .Where(k => k.CustNum == custNum && k.CustSeq == scope.CustSeq && k.SiteRef == site)
            .Where(k => k.DocumentTypeId != null)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return types.Select(type =>
        {
            CustomerDocumentRequirement? requirement =
                requirements.FirstOrDefault(r => r.DocumentTypeId == type.Id);

            return new ConfigRow
            {
                DocumentTypeId = type.Id,
                Code = type.Code,
                Name = type.Name,
                TypicalSource = type.TypicalSource,
                SortOrder = type.SortOrder,
                RequirementId = requirement?.Id,
                IsRequired = requirement?.IsRequired ?? true,
                IsActive = requirement?.IsActive ?? true,
                Contacts = contacts
                    .Where(k => k.DocumentTypeId == type.Id)
                    .OrderBy(k => k.Email, StringComparer.OrdinalIgnoreCase)
                    .Select(Map)
                    .ToList()
            };
        }).ToList();
    }

    public async Task<IReadOnlyList<ConfigContact>> LoadCatchAllContactsAsync(
        ConfigScope scope, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        string custNum = scope.CustNum.Trim();
        string? site = Normalise(scope.SiteRef);

        return await context.CustomerContacts
            .Where(k => k.CustNum == custNum && k.CustSeq == scope.CustSeq && k.SiteRef == site)
            .Where(k => k.DocumentTypeId == null)
            .OrderBy(k => k.Email)
            .Select(k => new ConfigContact(k.Id, k.DocumentTypeId, k.Email, k.ContactName, k.RecipientType, k.IsActive))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<ConfigChangeResult> SetRequirementAsync(
        ConfigScope scope, int documentTypeId, bool configured, bool isRequired, string user,
        CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        string custNum = scope.CustNum.Trim();
        string? site = Normalise(scope.SiteRef);

        // The whole scope, not just the row being changed: whether this change is legal
        // depends on what else the customer has configured.
        List<CustomerDocumentRequirement> inScope = await context.CustomerDocumentRequirements
            .Include(r => r.DocumentType)
            .Where(r => r.CustNum == custNum && r.CustSeq == scope.CustSeq && r.SiteRef == site)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        CustomerDocumentRequirement? existing =
            inScope.FirstOrDefault(r => r.DocumentTypeId == documentTypeId);

        if (existing is null)
        {
            if (!configured)
            {
                return ConfigChangeResult.Success;
            }

            CustomerDocumentRequirement added = new()
            {
                CustNum = custNum,
                CustSeq = scope.CustSeq,
                SiteRef = site,
                DocumentTypeId = documentTypeId,
                IsRequired = isRequired,
                IsActive = true,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = user
            };

            context.CustomerDocumentRequirements.Add(added);
            inScope.Add(added);
        }
        else
        {
            // Unchecking deactivates rather than deleting: historical packets and their
            // completeness history reference this row.
            existing.IsActive = configured;
            existing.IsRequired = isRequired;
            existing.ModifiedOn = DateTime.UtcNow;
            existing.ModifiedBy = user;
        }

        // Evaluated after the change is applied in memory but before it is saved, so a
        // refusal costs nothing - the context is discarded and no row moves.
        if (WouldLeaveNothingRequired(inScope, out string? reason))
        {
            logger.LogInformation(
                "{User} was refused a change to requirement {DocumentTypeId} for {Scope}: {Reason}",
                user, documentTypeId, scope.Describe(), reason);

            return ConfigChangeResult.Rejected(reason);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        // What this customer's packets require has changed, so their stored status may
        // now be wrong. Marked rather than recalculated here - see the invalidator.
        await invalidator.InvalidateCustomerAsync(custNum, ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} set requirement {DocumentTypeId} for {Scope} to configured={Configured}, required={Required}.",
            user, documentTypeId, scope.Describe(), configured, isRequired);

        return ConfigChangeResult.Success;
    }

    /// <summary>
    /// A configured scope must keep at least one required document.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Completeness counts required documents, so a scope with none can never be
    /// complete: distribution refuses the packet, the checklist shows nothing to do, and
    /// the technician has no way to move it on. The packet screen already reports this
    /// as Blocked, but that is a detector - by then a real shipment is stuck and the
    /// person who can fix it has moved on.
    /// </para>
    /// <para>
    /// A scope with NO active requirements at all is a different, legitimate state: it
    /// means the customer is not configured, which the checklist reports as an
    /// actionable condition rather than a broken one.
    /// </para>
    /// </remarks>
    private static bool WouldLeaveNothingRequired(
        IReadOnlyList<CustomerDocumentRequirement> inScope, out string reason)
    {
        List<CustomerDocumentRequirement> active = inScope.Where(r => r.IsActive).ToList();

        if (active.Count == 0 || active.Any(r => r.IsRequired))
        {
            reason = string.Empty;
            return false;
        }

        string remaining = string.Join(", ", active
            .Select(r => r.DocumentType?.Code ?? r.DocumentTypeId.ToString())
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase));

        reason =
            "This customer would be left with only optional documents "
            + $"({remaining}), so its shipments could never be completed or sent. "
            + "Mark at least one document as required, or remove the customer's "
            + "configuration entirely.";

        return true;
    }

    public async Task AddContactAsync(
        ConfigScope scope, int? documentTypeId, string email, string? contactName,
        string recipientType, string user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException("An email address is required.", nameof(email));
        }

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        string custNum = scope.CustNum.Trim();
        string? site = Normalise(scope.SiteRef);
        string address = email.Trim();

        CustomerContact? existing = await context.CustomerContacts
            .FirstOrDefaultAsync(
                k => k.CustNum == custNum && k.CustSeq == scope.CustSeq && k.SiteRef == site
                     && k.DocumentTypeId == documentTypeId && k.Email == address, ct)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            // Re-adding a previously removed address reactivates it, which is why the
            // uniqueness index is filtered on IsActive.
            existing.IsActive = true;
            existing.ContactName = contactName;
            existing.RecipientType = recipientType;
            existing.ModifiedOn = DateTime.UtcNow;
            existing.ModifiedBy = user;
        }
        else
        {
            context.CustomerContacts.Add(new CustomerContact
            {
                CustNum = custNum,
                CustSeq = scope.CustSeq,
                SiteRef = site,
                DocumentTypeId = documentTypeId,
                Email = address,
                ContactName = contactName,
                RecipientType = recipientType,
                IsActive = true,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = user
            });
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        await invalidator.InvalidateCustomerAsync(custNum, ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} added recipient {Email} for document {DocumentTypeId} on {Scope}.",
            user, address, documentTypeId, scope.Describe());
    }

    public async Task DeactivateContactAsync(int contactId, string user, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        CustomerContact? contact = await context.CustomerContacts
            .FirstOrDefaultAsync(k => k.Id == contactId, ct)
            .ConfigureAwait(false);

        if (contact is null)
        {
            return;
        }

        contact.IsActive = false;
        contact.ModifiedOn = DateTime.UtcNow;
        contact.ModifiedBy = user;

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        await invalidator.InvalidateCustomerAsync(contact.CustNum, ct).ConfigureAwait(false);

        logger.LogInformation("{User} removed recipient {Email} ({ContactId}).", user, contact.Email, contactId);
    }

    public async Task<int> RemoveScopeAsync(
        ConfigScope scope, string user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        string custNum = scope.CustNum.Trim();
        string? site = Normalise(scope.SiteRef);

        List<CustomerDocumentRequirement> requirements = await context.CustomerDocumentRequirements
            .Where(r => r.CustNum == custNum && r.CustSeq == scope.CustSeq && r.SiteRef == site && r.IsActive)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        List<CustomerContact> contacts = await context.CustomerContacts
            .Where(k => k.CustNum == custNum && k.CustSeq == scope.CustSeq && k.SiteRef == site && k.IsActive)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        DateTime now = DateTime.UtcNow;

        foreach (CustomerDocumentRequirement requirement in requirements)
        {
            requirement.IsActive = false;
            requirement.ModifiedOn = now;
            requirement.ModifiedBy = user;
        }

        foreach (CustomerContact contact in contacts)
        {
            contact.IsActive = false;
            contact.ModifiedOn = now;
            contact.ModifiedBy = user;
        }

        int affected = requirements.Count + contacts.Count;

        if (affected > 0)
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);

            // The largest change this screen can make: every packet for the customer
            // may now resolve to a different scope, or to none at all.
            await invalidator.InvalidateCustomerAsync(scope.CustNum, ct).ConfigureAwait(false);
        }

        logger.LogInformation(
            "{User} removed configuration for {Scope}: {Requirements} requirement(s) and {Contacts} recipient(s) deactivated.",
            user, scope.Describe(), requirements.Count, contacts.Count);

        return affected;
    }

    public async Task<IReadOnlyList<ConfigScopeSummary>> ListConfiguredScopesAsync(
        CancellationToken ct = default)
    {
        // Dapper, not EF: a read-only summary whose shape is not an entity - the house
        // split. The connection comes off the DbContext as in TransactionSearchService, so
        // the EF in-memory provider cannot run this; it is tested against a real server.
        //
        // Counted in the database, one row per scope. This runs after every edit on the
        // admin screen, and the version that loaded both tables and counted in memory was
        // scopes x rows - ~10 seconds per click once a bulk import had filled them.
        //
        // UNION ALL then GROUP BY, rather than a join: a scope with contacts but no
        // requirements yet must still be listed, or half-finished configuration becomes
        // invisible, and GROUP BY treats the NULL "all ship-tos" / "all sites" values as
        // equal where a join condition would not.
        //
        // Only active rows are counted, but a scope whose rows are all deactivated still
        // appears - it exists and someone may want to re-enable it.
        const string sql = """
            SELECT   CustNum, CustSeq, SiteRef,
                     SUM(Required)   AS RequiredDocuments,
                     SUM(Optional)   AS OptionalDocuments,
                     SUM(Recipients) AS Recipients
            FROM (
                SELECT CustNum, CustSeq, SiteRef,
                       CASE WHEN IsActive = 1 AND IsRequired = 1 THEN 1 ELSE 0 END AS Required,
                       CASE WHEN IsActive = 1 AND IsRequired = 0 THEN 1 ELSE 0 END AS Optional,
                       0                                                          AS Recipients
                FROM   dbo.CustomerDocumentRequirement
                UNION ALL
                SELECT CustNum, CustSeq, SiteRef,
                       0, 0,
                       CASE WHEN IsActive = 1 THEN 1 ELSE 0 END
                FROM   dbo.CustomerContact
            ) AS configured
            GROUP BY CustNum, CustSeq, SiteRef
            ORDER BY CustNum, SiteRef, CustSeq;
            """;

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        DbConnection connection = context.Database.GetDbConnection();

        IEnumerable<ScopeCountRow> rows = await connection
            .QueryAsync<ScopeCountRow>(new CommandDefinition(sql, cancellationToken: ct))
            .ConfigureAwait(false);

        return rows
            .Select(r => new ConfigScopeSummary(
                new ConfigScope(r.CustNum, r.CustSeq, r.SiteRef),
                r.RequiredDocuments, r.OptionalDocuments, r.Recipients))
            .ToList();
    }

    /// <summary>
    /// Blank and whitespace both mean "all sites"; store null so lookups match.
    /// </summary>
    /// <remarks>
    /// Upper-cased because a site reference is an identifier, not prose. SQL Server's
    /// collation here is case-insensitive, so mixed casing has been comparing equal and
    /// hiding itself - but any comparison evaluated in memory rather than in the
    /// database is case-SENSITIVE, and "ecd" would silently stop matching "ECD". One
    /// stored form removes the question. Invariant, because site codes are ASCII and a
    /// Turkish locale would otherwise map i to a dotless upper-case I.
    /// </remarks>
    private static string? Normalise(string? siteRef) =>
        string.IsNullOrWhiteSpace(siteRef) ? null : siteRef.Trim().ToUpperInvariant();

    /// <summary>One row of <see cref="ListConfiguredScopesAsync"/>, as Dapper reads it.</summary>
    private sealed record ScopeCountRow(
        string CustNum, int? CustSeq, string? SiteRef,
        int RequiredDocuments, int OptionalDocuments, int Recipients);

    private static ConfigContact Map(CustomerContact contact) =>
        new(contact.Id, contact.DocumentTypeId, contact.Email, contact.ContactName,
            contact.RecipientType, contact.IsActive);
}
