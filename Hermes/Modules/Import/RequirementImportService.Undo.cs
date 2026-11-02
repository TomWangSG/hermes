using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;

namespace Hermes.Modules.Import;

/// <summary>One applied import, as the Bulk Import tab lists it.</summary>
public sealed record ImportBatchSummary(
    int Id,
    string? FileName,
    DateTime ImportedOn,
    string ImportedBy,
    int Scopes,
    int RequirementChanges,
    int RecipientChanges,
    DateTime? UndoneOn,
    string? UndoneBy)
{
    public bool IsUndone => UndoneOn is not null;
}

/// <summary>A row undo will leave alone, because someone changed it after the import.</summary>
public sealed record UndoSkip(string Description, string? ChangedBy, DateTime? ChangedOn);

/// <summary>What undoing an import would do, worked out without writing anything.</summary>
public sealed record UndoPreview
{
    public required ImportBatchSummary Batch { get; init; }
    public required int Reverted { get; init; }
    public required IReadOnlyList<UndoSkip> Skipped { get; init; }

    /// <summary>Why the undo cannot go ahead at all. Null when it can.</summary>
    public string? Blocked { get; init; }

    public bool CanUndo => Blocked is null && !Batch.IsUndone;
}

/// <summary>What an undo actually put back.</summary>
public sealed record UndoOutcome(int Reverted, IReadOnlyList<UndoSkip> Skipped);

/// <summary>
/// Undo for a bulk import, worked from the journal <see cref="ApplyAsync"/> writes.
/// </summary>
/// <remarks>
/// <para>
/// Undo restores each row to what it held before the import, rather than deleting what
/// the import created: requirements and recipients are deactivated, never removed, like
/// everywhere else in Hermes, because historical packets refer to them.
/// </para>
/// <para>
/// A row someone has changed since the import - on the Customer Requirements tab, by
/// Remove, or by a later import - is left as it is. Their change is newer and was
/// deliberate; putting the import's earlier state back over it would quietly undo work
/// that had nothing to do with the file. Those rows are listed so the administrator can
/// deal with them by hand.
/// </para>
/// </remarks>
public sealed partial class RequirementImportService
{
    public async Task<IReadOnlyList<ImportBatchSummary>> ListImportsAsync(
        int take = 20, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        return await context.ImportBatches
            .AsNoTracking()
            .OrderByDescending(b => b.ImportedOn)
            .ThenByDescending(b => b.Id)
            .Take(take)
            .Select(b => new ImportBatchSummary(
                b.Id, b.FileName, b.ImportedOn, b.ImportedBy, b.Scopes,
                b.Changes.Count(c => c.RequirementId != null),
                b.Changes.Count(c => c.ContactId != null),
                b.UndoneOn, b.UndoneBy))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<UndoPreview> PreviewUndoAsync(int batchId, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ImportBatch batch = await LoadBatchAsync(context, batchId, ct).ConfigureAwait(false);

        // As with the import itself: the same code as the real undo, on a context that is
        // disposed unsaved, so the preview cannot promise something the undo does not do.
        return await PlanUndoAsync(context, batch, "preview", Now(), ct).ConfigureAwait(false);
    }

    public async Task<UndoOutcome> UndoAsync(int batchId, string user, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        ImportBatch batch = await LoadBatchAsync(context, batchId, ct).ConfigureAwait(false);

        if (batch.UndoneOn is not null)
        {
            throw new InvalidOperationException(
                $"This import was already undone by {batch.UndoneBy} on {batch.UndoneOn.Value.ToLocalTime():d MMM yyyy HH:mm}.");
        }

        DateTime now = Now();
        UndoPreview plan = await PlanUndoAsync(context, batch, user, now, ct).ConfigureAwait(false);

        if (plan.Blocked is not null)
        {
            throw new InvalidOperationException(plan.Blocked);
        }

        batch.UndoneOn = now;
        batch.UndoneBy = user;

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        await invalidator.InvalidateCustomersAsync(
            batch.Changes
                .Select(c => c.Requirement?.CustNum ?? c.Contact!.CustNum)
                .Distinct()
                .ToArray(),
            ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} undid import batch {BatchId} ({FileName}): {Reverted} change(s) reverted, "
            + "{Skipped} left alone because they were changed after the import.",
            user, batch.Id, batch.FileName, plan.Reverted, plan.Skipped.Count);

        return new UndoOutcome(plan.Reverted, plan.Skipped);
    }

    private static async Task<ImportBatch> LoadBatchAsync(HermesContext context, int batchId, CancellationToken ct)
    {
        ImportBatch? batch = await context.ImportBatches
            .Include(b => b.Changes).ThenInclude(c => c.Requirement).ThenInclude(r => r!.DocumentType)
            .Include(b => b.Changes).ThenInclude(c => c.Contact).ThenInclude(k => k!.DocumentType)
            .SingleOrDefaultAsync(b => b.Id == batchId, ct)
            .ConfigureAwait(false);

        return batch ?? throw new InvalidOperationException("That import no longer exists.");
    }

    /// <summary>
    /// Works out and performs the undo on the tracked object graph. Nothing is saved here.
    /// </summary>
    private static async Task<UndoPreview> PlanUndoAsync(
        HermesContext context, ImportBatch batch, string user, DateTime now, CancellationToken ct)
    {
        int reverted = 0;
        List<UndoSkip> skipped = [];
        HashSet<ConfigScope> scopes = [];

        foreach (ImportBatchChange change in batch.Changes)
        {
            if (change.Requirement is CustomerDocumentRequirement requirement)
            {
                if (!UntouchedSince(batch, requirement.CreatedOn, requirement.ModifiedOn))
                {
                    skipped.Add(new UndoSkip(
                        Describe(requirement), requirement.ModifiedBy, requirement.ModifiedOn));
                    continue;
                }

                if (change.Change == ImportBatchChangeType.Created)
                {
                    requirement.IsActive = false;
                }
                else
                {
                    requirement.IsActive = change.PreviousIsActive ?? requirement.IsActive;
                    requirement.IsRequired = change.PreviousIsRequired ?? requirement.IsRequired;
                }

                requirement.ModifiedOn = now;
                requirement.ModifiedBy = user;
                scopes.Add(ScopeOf(requirement));
                reverted++;
            }
            else if (change.Contact is CustomerContact contact)
            {
                if (!UntouchedSince(batch, contact.CreatedOn, contact.ModifiedOn))
                {
                    skipped.Add(new UndoSkip(Describe(contact), contact.ModifiedBy, contact.ModifiedOn));
                    continue;
                }

                if (change.Change == ImportBatchChangeType.Created)
                {
                    contact.IsActive = false;
                }
                else
                {
                    // Reactivated goes back to inactive; Updated was active and stays so.
                    contact.IsActive = change.PreviousIsActive ?? contact.IsActive;
                    contact.RecipientType = change.PreviousRecipientType ?? contact.RecipientType;
                    contact.ContactName = change.PreviousContactName;
                }

                contact.ModifiedOn = now;
                contact.ModifiedBy = user;
                reverted++;
            }
        }

        string? blocked = batch.UndoneOn is not null
            ? "This import has already been undone."
            : reverted == 0 && skipped.Count > 0
                ? "Every row this import changed has been changed again since, so there is nothing left to undo."
                : await OnlyOptionalScopeAsync(context, scopes, ct).ConfigureAwait(false);

        return new UndoPreview
        {
            Batch = Summarise(batch),
            Reverted = reverted,
            Skipped = skipped,
            Blocked = blocked
        };
    }

    /// <summary>
    /// The same rule the import and the Customer Requirements screen enforce. Restoring
    /// what the import found is normally safe, but a skipped row can leave a scope in a
    /// mix nobody chose, so it is checked rather than assumed. Only scopes this undo
    /// changes are checked, as the import does: an unrelated scope that is already
    /// misconfigured must not block it.
    /// </summary>
    private static async Task<string?> OnlyOptionalScopeAsync(
        HermesContext context, HashSet<ConfigScope> scopes, CancellationToken ct)
    {
        if (scopes.Count == 0)
        {
            return null;
        }

        string[] custNums = scopes.Select(s => s.CustNum).Distinct().ToArray();

        // Tracked, so the rows changed above come back with their unsaved values.
        List<CustomerDocumentRequirement> requirements = await context.CustomerDocumentRequirements
            .Where(r => custNums.Contains(r.CustNum))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var stranded = requirements
            .Where(r => r.IsActive)
            .GroupBy(ScopeOf)
            .FirstOrDefault(g => scopes.Contains(g.Key) && !g.Any(r => r.IsRequired));

        return stranded is null
            ? null
            : $"Undoing this import would leave {stranded.Key.Describe()} with only optional documents, "
              + "so its shipments could never be completed or sent. Fix that scope on the "
              + "Customer Requirements tab first.";
    }

    /// <summary>
    /// The import stamped every row it wrote with the batch's own time, so a row still
    /// carrying exactly that stamp has not been touched since.
    /// </summary>
    private static bool UntouchedSince(ImportBatch batch, DateTime createdOn, DateTime? modifiedOn) =>
        (modifiedOn ?? createdOn) == batch.ImportedOn;

    private static ImportBatchSummary Summarise(ImportBatch batch) => new(
        batch.Id, batch.FileName, batch.ImportedOn, batch.ImportedBy, batch.Scopes,
        batch.Changes.Count(c => c.RequirementId != null),
        batch.Changes.Count(c => c.ContactId != null),
        batch.UndoneOn, batch.UndoneBy);

    /// <summary>Normalised as the import's keys are, so scopes compare equal.</summary>
    private static ConfigScope ScopeOf(CustomerDocumentRequirement requirement) =>
        new(requirement.CustNum.Trim(), requirement.CustSeq, Blank(requirement.SiteRef));

    private static string Describe(CustomerDocumentRequirement requirement) =>
        $"{requirement.DocumentType?.Code ?? "document"} for {ScopeOf(requirement).Describe()}";

    private static string Describe(CustomerContact contact) =>
        $"{contact.Email} ({contact.DocumentType?.Code ?? "every document"}) for "
        + new ConfigScope(contact.CustNum.Trim(), contact.CustSeq, Blank(contact.SiteRef)).Describe();
}
