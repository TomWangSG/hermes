using System.Text;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Services;

namespace Hermes.Modules.Import;

/// <summary>What an import row would do to one piece of configuration.</summary>
public enum ImportChange
{
    /// <summary>The row does not touch this kind of configuration at all.</summary>
    None,

    Created,
    Updated,

    /// <summary>Previously removed, and listed again — the Add recipient dialog does the same.</summary>
    Reactivated,

    Unchanged
}

/// <summary>A problem with one line, reported at preview rather than at apply.</summary>
public sealed record ImportError(int LineNumber, string Message);

/// <summary>One validated row and the effect it would have.</summary>
public sealed record ImportRow
{
    public required int LineNumber { get; init; }
    public required ConfigScope Scope { get; init; }

    /// <summary>Null when the row only adds a recipient of every document.</summary>
    public int? DocumentTypeId { get; init; }

    public string? DocumentCode { get; init; }
    public string? DocumentName { get; init; }
    public bool IsRequired { get; init; } = true;

    /// <summary>Null when the row only configures a requirement.</summary>
    public string? Email { get; init; }

    public string? ContactName { get; init; }
    public string RecipientType { get; init; } = EFModels.RecipientType.To;
}

/// <summary>One planned row, with what it would do.</summary>
public sealed record ImportPlanItem
{
    public required ImportRow Row { get; init; }
    public required ImportChange Requirement { get; init; }
    public required ImportChange Recipient { get; init; }

    public bool ChangesNothing =>
        Requirement is ImportChange.None or ImportChange.Unchanged
        && Recipient is ImportChange.None or ImportChange.Unchanged;
}

/// <summary>
/// The effect of a file, worked out without writing anything.
/// </summary>
/// <remarks>
/// Applying is blocked while any error stands. A half-applied file is worse than a
/// rejected one: the administrator cannot tell which half landed, and re-uploading a
/// corrected file would not undo the wrong half.
/// </remarks>
public sealed record ImportPreview
{
    public required IReadOnlyList<ImportRow> Rows { get; init; }
    public required IReadOnlyList<ImportPlanItem> Items { get; init; }
    public required IReadOnlyList<ImportError> Errors { get; init; }

    /// <summary>Total data lines read, including ones that turned out to be in error.</summary>
    public required int LinesRead { get; init; }

    /// <summary>
    /// Header columns that matched nothing and were skipped. Not an error - workbooks carry
    /// notes - but shown, because a misspelt Email heading would otherwise import every
    /// row as a requirement with no recipient and look like it had worked.
    /// </summary>
    public IReadOnlyList<string> IgnoredColumns { get; init; } = [];

    public bool CanApply => Errors.Count == 0 && Items.Count > 0;

    public int RequirementsCreated => Items.Count(i => i.Requirement == ImportChange.Created);
    public int RequirementsUpdated => Items.Count(i => i.Requirement == ImportChange.Updated);
    public int RecipientsCreated => Items.Count(i => i.Recipient == ImportChange.Created);
    public int RecipientsReactivated => Items.Count(i => i.Recipient == ImportChange.Reactivated);
    public int Unchanged => Items.Count(i => i.ChangesNothing);

    public int Scopes => Items.Select(i => i.Row.Scope).Distinct().Count();

    public bool WouldChangeAnything =>
        RequirementsCreated + RequirementsUpdated + RecipientsCreated + RecipientsReactivated > 0;
}

/// <summary>What an apply actually wrote.</summary>
/// <param name="BatchId">The journal entry undo works from. Null when nothing changed.</param>
public sealed record ImportOutcome(
    int RequirementsCreated,
    int RequirementsUpdated,
    int RecipientsCreated,
    int RecipientsReactivated,
    int Unchanged,
    int Scopes,
    int? BatchId = null);

public interface IRequirementImportService
{
    /// <summary>Reads and validates a file. Writes nothing.</summary>
    Task<ImportPreview> PreviewAsync(Stream csv, CancellationToken ct = default);

    /// <summary>
    /// Applies a previewed file in one transaction. Upsert only: configuration the file
    /// does not mention is left exactly as it was. Journals every change so the file
    /// can be undone.
    /// </summary>
    Task<ImportOutcome> ApplyAsync(
        ImportPreview preview, string user, string? fileName = null, CancellationToken ct = default);

    /// <summary>A template carrying the header row and the live document codes.</summary>
    Task<string> BuildTemplateAsync(CancellationToken ct = default);

    /// <summary>The most recent applied imports, newest first.</summary>
    Task<IReadOnlyList<ImportBatchSummary>> ListImportsAsync(int take = 20, CancellationToken ct = default);

    /// <summary>What undoing an import would do. Writes nothing.</summary>
    Task<UndoPreview> PreviewUndoAsync(int batchId, CancellationToken ct = default);

    /// <summary>
    /// Puts back every row the import changed that nobody has changed since. Rows
    /// changed since are left as they are and reported.
    /// </summary>
    Task<UndoOutcome> UndoAsync(int batchId, string user, CancellationToken ct = default);
}

public sealed partial class RequirementImportService(
    IDbContextFactory<HermesContext> contextFactory,
    IPacketStatusInvalidator invalidator,
    ILogger<RequirementImportService> logger) : IRequirementImportService
{
    /// <summary>
    /// A guard, not a business rule. The workbook is in the low thousands of rows; a file
    /// far past that is a mistake — a whole export pasted into the wrong sheet — and
    /// planning it row by row would tie up the circuit.
    /// </summary>
    private const int MaxRows = 20_000;

    public async Task<ImportPreview> PreviewAsync(Stream csv, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(csv);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Planning mutates the object graph but this context is disposed without ever
        // being saved, so preview cannot write. Apply runs exactly the same code and
        // saves — which is what keeps the two from drifting apart.
        return await PlanAsync(context, csv, user: null, ct).ConfigureAwait(false);
    }

    public async Task<ImportOutcome> ApplyAsync(
        ImportPreview preview, string user, string? fileName = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preview);

        if (!preview.CanApply)
        {
            throw new InvalidOperationException(
                "This file cannot be applied: it has errors, or it has no rows.");
        }

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        DateTime now = Now();

        ImportBatch batch = new()
        {
            FileName = Truncate(fileName, 260),
            ImportedOn = now,
            ImportedBy = user
        };

        // Re-plan against current data rather than trusting the preview's verdict. The
        // database may have moved since the file was uploaded, and the preview is only a
        // forecast.
        ImportPreview plan = await PlanRowsAsync(context, preview.Rows, user, now, batch, ct).ConfigureAwait(false);

        if (plan.Errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"The configuration changed since this file was previewed: {plan.Errors[0].Message}");
        }

        // A file that changed nothing has nothing to undo, and would only clutter the
        // history the administrator picks from.
        if (batch.Changes.Count > 0)
        {
            batch.Scopes = plan.Scopes;
            context.ImportBatches.Add(batch);
        }

        // One SaveChanges for the configuration and its journal: an import that landed
        // without the record needed to undo it is exactly what this is here to prevent.
        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        // Every customer the file touched, in one call. A bulk load is the change most
        // likely to leave a lot of packets stale at once, which is exactly why this
        // marks rather than recalculates - the administrator gets their screen back and
        // Hermes.Sync does the work.
        await invalidator.InvalidateCustomersAsync(
            preview.Rows.Select(r => r.Scope.CustNum).ToArray(), ct).ConfigureAwait(false);

        ImportOutcome outcome = new(
            plan.RequirementsCreated, plan.RequirementsUpdated,
            plan.RecipientsCreated, plan.RecipientsReactivated,
            plan.Unchanged, plan.Scopes,
            batch.Changes.Count > 0 ? batch.Id : null);

        logger.LogInformation(
            "{User} imported customer configuration as batch {BatchId}: {ReqCreated} requirement(s) created, "
            + "{ReqUpdated} updated, {ConCreated} recipient(s) added, {ConReactivated} reactivated, "
            + "across {Scopes} scope(s).",
            user, outcome.BatchId, outcome.RequirementsCreated, outcome.RequirementsUpdated,
            outcome.RecipientsCreated, outcome.RecipientsReactivated, outcome.Scopes);

        return outcome;
    }

    public async Task<string> BuildTemplateAsync(CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        List<DocumentType> types = await context.DocumentTypes
            .Where(d => d.IsActive)
            .OrderBy(d => d.SortOrder).ThenBy(d => d.Name)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        StringBuilder csv = new();

        // Comment lines are skipped by the reader, so this file can be uploaded
        // unedited and will simply do nothing.
        csv.AppendLine("# Hermes - customer requirements import");
        csv.AppendLine("# Lines starting with # are ignored. Delete these and add your own rows.");
        csv.AppendLine("#");
        csv.AppendLine("# CustSeq blank      = every ship-to for the customer.");
        csv.AppendLine("# SiteRef blank      = every site.");
        csv.AppendLine("# DocumentCode set, Email blank = configure the requirement only.");
        csv.AppendLine("# DocumentCode blank, Email set = a recipient of EVERY document.");
        csv.AppendLine("# Required           = Y/N, Yes/No, True/False or 1/0. Blank means required.");
        csv.AppendLine("# RecipientType      = To, CC or BCC. Blank means To.");
        csv.AppendLine("# ContactName        = optional.");
        csv.AppendLine("#");
        csv.AppendLine("# Importing never removes anything. Rows are added or updated; configuration");
        csv.AppendLine("# this file does not mention is left alone. Remove on the Admin screen.");
        csv.AppendLine("#");

        if (types.Count > 0)
        {
            csv.AppendLine("# Document codes currently in the catalogue:");
            foreach (DocumentType type in types)
            {
                csv.AppendLine($"#   {type.Code,-16} {type.Name}");
            }
            csv.AppendLine("#");
        }
        else
        {
            csv.AppendLine("# WARNING: the document catalogue is empty, so no row can be imported yet.");
            csv.AppendLine("#");
        }

        csv.AppendLine("CustNum,CustSeq,SiteRef,DocumentCode,Required,Email,RecipientType,ContactName");

        string example = types.Count > 0 ? types[0].Code : "PACKSLIP";
        csv.AppendLine($"# 9033502,1,ECD,{example},Y,jane@example.com,To,Jane Smith");
        csv.AppendLine($"# 9033502,1,ECD,{example},Y,ap@example.com,CC,");
        csv.AppendLine("# 9033502,1,ECD,,,shipping@example.com,To,Shipping desk");

        return csv.ToString();
    }

    // ---------------------------------------------------------------------------------
    // Reading
    // ---------------------------------------------------------------------------------

    private async Task<ImportPreview> PlanAsync(
        HermesContext context, Stream csv, string? user, CancellationToken ct)
    {
        IReadOnlyList<TextRecord> records = await DelimitedText.ReadAsync(csv, ct).ConfigureAwait(false);

        List<ImportError> errors = [];

        if (records.Count == 0)
        {
            errors.Add(new ImportError(0, "The file is empty."));
            return Empty(errors);
        }

        TextRecord header = records[0];

        if (!HeaderMap.TryBuild(header, out HeaderMap? map, out string? headerProblem))
        {
            errors.Add(new ImportError(header.LineNumber, headerProblem!));
            return Empty(errors);
        }

        List<TextRecord> dataRows = records.Skip(1).Where(r => !r.IsBlank).ToList();

        if (dataRows.Count == 0)
        {
            errors.Add(new ImportError(header.LineNumber, "The file has a header row but no data rows."));
            return Empty(errors);
        }

        if (dataRows.Count > MaxRows)
        {
            errors.Add(new ImportError(0,
                $"The file has {dataRows.Count:N0} rows; the limit is {MaxRows:N0}. Split it and import in parts."));
            return Empty(errors);
        }

        // The catalogue is small and every row needs it, so it is loaded once.
        Dictionary<string, DocumentType> catalogue = (await context.DocumentTypes
                .Where(d => d.IsActive)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(d => d.Code.Trim(), StringComparer.OrdinalIgnoreCase);

        List<ImportRow> rows = [];

        foreach (TextRecord record in dataRows)
        {
            if (TryReadRow(record, map!, catalogue, out ImportRow? row, out string? problem))
            {
                rows.Add(row!);
            }
            else
            {
                errors.Add(new ImportError(record.LineNumber, problem!));
            }
        }

        ImportPreview planned = await PlanRowsAsync(context, rows, user, Now(), journal: null, ct)
            .ConfigureAwait(false);

        return planned with
        {
            // Read errors first: they are the ones that have to be fixed in the file.
            Errors = [.. errors, .. planned.Errors],
            LinesRead = dataRows.Count,
            IgnoredColumns = map!.Ignored
        };

        static ImportPreview Empty(List<ImportError> errors) => new()
        {
            Rows = [],
            Items = [],
            Errors = errors,
            LinesRead = 0
        };
    }

    private static bool TryReadRow(
        TextRecord record,
        HeaderMap map,
        IReadOnlyDictionary<string, DocumentType> catalogue,
        out ImportRow? row,
        out string? problem)
    {
        row = null;
        problem = null;

        string? custNum = map.Value(record, HeaderMap.Column.CustNum);

        if (custNum is null)
        {
            problem = "No customer number.";
            return false;
        }

        int? custSeq = null;
        string? custSeqText = map.Value(record, HeaderMap.Column.CustSeq);

        if (custSeqText is not null)
        {
            // Blank means every ship-to. Zero is a real, different ship-to, so a value
            // that will not parse must be an error rather than quietly becoming zero.
            if (!int.TryParse(custSeqText, out int parsed))
            {
                problem = $"Ship-to '{custSeqText}' is not a number. Leave it blank for every ship-to.";
                return false;
            }

            custSeq = parsed;
        }

        // Upper-cased on the way in, matching the Customer Requirements screen. A
        // workbook typed as "ecd" must not create a second, invisible site.
        string? siteRef = map.Value(record, HeaderMap.Column.SiteRef)?.ToUpperInvariant();

        string? documentCode = map.Value(record, HeaderMap.Column.DocumentCode);
        string? email = map.Value(record, HeaderMap.Column.Email);

        if (documentCode is null && email is null)
        {
            problem = "The row has neither a document code nor an email address, so it asks for nothing.";
            return false;
        }

        DocumentType? type = null;

        if (documentCode is not null && !catalogue.TryGetValue(documentCode, out type))
        {
            problem = $"'{documentCode}' is not a document code in the catalogue. "
                    + "Download the template to see the codes currently available.";
            return false;
        }

        bool isRequired = true;
        string? requiredText = map.Value(record, HeaderMap.Column.Required);

        if (requiredText is not null && !TryReadBoolean(requiredText, out isRequired))
        {
            problem = $"Required value '{requiredText}' is not recognised. Use Y or N.";
            return false;
        }

        string recipientType = EFModels.RecipientType.To;
        string? recipientTypeText = map.Value(record, HeaderMap.Column.RecipientType);

        if (recipientTypeText is not null && !TryReadRecipientType(recipientTypeText, out recipientType))
        {
            problem = $"Recipient type '{recipientTypeText}' is not recognised. Use To, CC or BCC.";
            return false;
        }

        if (email is not null && !LooksLikeEmail(email))
        {
            problem = $"'{email}' does not look like an email address.";
            return false;
        }

        row = new ImportRow
        {
            LineNumber = record.LineNumber,
            Scope = new ConfigScope(custNum, custSeq, siteRef),
            DocumentTypeId = type?.Id,
            DocumentCode = type?.Code,
            DocumentName = type?.Name,
            IsRequired = isRequired,
            Email = email,
            ContactName = map.Value(record, HeaderMap.Column.ContactName),
            RecipientType = recipientType
        };

        return true;
    }

    // ---------------------------------------------------------------------------------
    // Planning — shared by preview and apply
    // ---------------------------------------------------------------------------------

    /// <summary>
    /// Works out and performs the effect of every row on the tracked object graph.
    /// </summary>
    /// <remarks>
    /// Nothing is saved here. Preview disposes the context; apply calls SaveChanges. That
    /// is deliberate: one body of logic means the preview cannot promise something the
    /// apply does not do. Apply passes a <paramref name="journal"/>, which collects each
    /// row's state from before it was touched.
    /// </remarks>
    private static async Task<ImportPreview> PlanRowsAsync(
        HermesContext context, IReadOnlyList<ImportRow> rows, string? user, DateTime now,
        ImportBatch? journal, CancellationToken ct)
    {
        List<ImportPlanItem> items = [];
        List<ImportError> errors = [];

        if (rows.Count == 0)
        {
            return new ImportPreview { Rows = rows, Items = items, Errors = errors, LinesRead = 0 };
        }

        string[] customers = rows.Select(r => r.Scope.CustNum).Distinct().ToArray();

        // Everything for the customers the file touches, loaded once and then worked on
        // in memory. Rows for customers the file does not mention are never read, and so
        // can never be affected.
        Dictionary<RequirementKey, CustomerDocumentRequirement> requirements =
            (await context.CustomerDocumentRequirements
                .Where(r => customers.Contains(r.CustNum))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(r => RequirementKey.For(r.CustNum, r.CustSeq, r.SiteRef, r.DocumentTypeId))
            .ToDictionary(g => g.Key, g => g.First());

        Dictionary<ContactKey, CustomerContact> contacts =
            (await context.CustomerContacts
                .Where(k => customers.Contains(k.CustNum))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(k => ContactKey.For(k.CustNum, k.CustSeq, k.SiteRef, k.DocumentTypeId, k.Email))
            .ToDictionary(g => g.Key, g => g.First());

        // Catches a file that contradicts itself — PACKSLIP required on one line and
        // optional on another for the same scope. Last-one-wins would be silent and
        // order-dependent, so it is an error instead.
        Dictionary<RequirementKey, (int Line, bool IsRequired)> seenInFile = [];

        // Scopes whose requirements this file changes, with the last line that touched
        // each. Only these are checked for the at-least-one-required rule below: a file
        // that merely adds a recipient must not fail because some unrelated scope
        // belonging to the same customer is already misconfigured.
        Dictionary<(string CustNum, int? CustSeq, string? SiteRef), int> touchedScopes = [];

        string actor = user ?? "preview";

        foreach (ImportRow row in rows)
        {
            ImportChange requirementChange = ImportChange.None;
            ImportChange recipientChange = ImportChange.None;

            string custNum = row.Scope.CustNum;
            int? custSeq = row.Scope.CustSeq;
            string? site = row.Scope.SiteRef;

            if (row.DocumentTypeId is int typeId)
            {
                RequirementKey key = RequirementKey.For(custNum, custSeq, site, typeId);

                if (seenInFile.TryGetValue(key, out (int Line, bool IsRequired) earlier)
                    && earlier.IsRequired != row.IsRequired)
                {
                    errors.Add(new ImportError(row.LineNumber,
                        $"{row.DocumentCode} for this customer is {(earlier.IsRequired ? "required" : "optional")} "
                        + $"on line {earlier.Line} and {(row.IsRequired ? "required" : "optional")} here. "
                        + "The file contradicts itself."));
                    continue;
                }

                seenInFile[key] = (row.LineNumber, row.IsRequired);
                touchedScopes[(custNum, custSeq, site)] = row.LineNumber;

                if (requirements.TryGetValue(key, out CustomerDocumentRequirement? requirement))
                {
                    if (requirement.IsActive && requirement.IsRequired == row.IsRequired)
                    {
                        requirementChange = ImportChange.Unchanged;
                    }
                    else
                    {
                        journal?.Changes.Add(new ImportBatchChange
                        {
                            Requirement = requirement,
                            Change = ImportBatchChangeType.Updated,
                            PreviousIsActive = requirement.IsActive,
                            PreviousIsRequired = requirement.IsRequired
                        });

                        // Covers reactivating a requirement someone removed as well as
                        // flipping required/optional; both read as "updated" here.
                        requirement.IsActive = true;
                        requirement.IsRequired = row.IsRequired;
                        requirement.ModifiedOn = now;
                        requirement.ModifiedBy = actor;
                        requirementChange = ImportChange.Updated;
                    }
                }
                else
                {
                    CustomerDocumentRequirement created = new()
                    {
                        CustNum = custNum,
                        CustSeq = custSeq,
                        SiteRef = site,
                        DocumentTypeId = typeId,
                        IsRequired = row.IsRequired,
                        IsActive = true,
                        CreatedOn = now,
                        CreatedBy = actor
                    };

                    context.CustomerDocumentRequirements.Add(created);

                    journal?.Changes.Add(new ImportBatchChange
                    {
                        Requirement = created,
                        Change = ImportBatchChangeType.Created
                    });

                    // Into the dictionary immediately, so a second line for the same
                    // document reports Unchanged rather than trying to create it twice.
                    requirements[key] = created;
                    requirementChange = ImportChange.Created;
                }
            }

            if (row.Email is not null)
            {
                // A null DocumentTypeId is the "receives every document" case, which is
                // exactly what a row with an email and no document code means.
                ContactKey key = ContactKey.For(custNum, custSeq, site, row.DocumentTypeId, row.Email);

                if (contacts.TryGetValue(key, out CustomerContact? contact))
                {
                    bool detailsMatch =
                        string.Equals(contact.RecipientType, row.RecipientType, StringComparison.OrdinalIgnoreCase)
                        && (row.ContactName is null
                            || string.Equals(contact.ContactName, row.ContactName, StringComparison.Ordinal));

                    if (contact.IsActive && detailsMatch)
                    {
                        recipientChange = ImportChange.Unchanged;
                    }
                    else
                    {
                        recipientChange = contact.IsActive ? ImportChange.Updated : ImportChange.Reactivated;

                        journal?.Changes.Add(new ImportBatchChange
                        {
                            Contact = contact,
                            Change = contact.IsActive
                                ? ImportBatchChangeType.Updated
                                : ImportBatchChangeType.Reactivated,
                            PreviousIsActive = contact.IsActive,
                            PreviousRecipientType = contact.RecipientType,
                            PreviousContactName = contact.ContactName
                        });

                        contact.IsActive = true;
                        contact.RecipientType = row.RecipientType;

                        // Only overwrite the name when the file supplies one — a blank
                        // column should not wipe a name someone typed on the screen.
                        if (row.ContactName is not null)
                        {
                            contact.ContactName = row.ContactName;
                        }

                        contact.ModifiedOn = now;
                        contact.ModifiedBy = actor;
                    }
                }
                else
                {
                    CustomerContact created = new()
                    {
                        CustNum = custNum,
                        CustSeq = custSeq,
                        SiteRef = site,
                        DocumentTypeId = row.DocumentTypeId,
                        Email = row.Email,
                        ContactName = row.ContactName,
                        RecipientType = row.RecipientType,
                        IsActive = true,
                        CreatedOn = now,
                        CreatedBy = actor
                    };

                    context.CustomerContacts.Add(created);

                    journal?.Changes.Add(new ImportBatchChange
                    {
                        Contact = created,
                        Change = ImportBatchChangeType.Created
                    });
                    contacts[key] = created;
                    recipientChange = ImportChange.Created;
                }
            }

            items.Add(new ImportPlanItem
            {
                Row = row,
                Requirement = requirementChange,
                Recipient = recipientChange
            });
        }

        // The same rule the Customer Requirements screen enforces, applied once per scope
        // after every row has been folded in. A file can reach this state in ways no
        // single line looks guilty of - marking the only required document optional on
        // line 40 while lines 3 and 12 added optional ones - so it cannot be caught row
        // by row.
        foreach (((string CustNum, int? CustSeq, string? SiteRef) scope, int line) in touchedScopes)
        {
            List<CustomerDocumentRequirement> active = requirements.Values
                .Where(r => r.CustNum == scope.CustNum
                            && r.CustSeq == scope.CustSeq
                            && r.SiteRef == scope.SiteRef
                            && r.IsActive)
                .ToList();

            if (active.Count == 0 || active.Any(r => r.IsRequired))
            {
                continue;
            }

            string where = scope.CustNum
                + (scope.CustSeq is null ? ", all ship-tos" : $", ship-to {scope.CustSeq}")
                + (scope.SiteRef is null ? ", all sites" : $", site {scope.SiteRef}");

            errors.Add(new ImportError(line,
                $"{where} would be left with only optional documents, so its shipments "
                + "could never be completed or sent. At least one document must be required."));
        }

        return new ImportPreview
        {
            Rows = rows,
            Items = items,
            Errors = errors,
            LinesRead = rows.Count
        };
    }

    // ---------------------------------------------------------------------------------
    // Value parsing
    // ---------------------------------------------------------------------------------

    private static bool TryReadBoolean(string value, out bool result)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "y" or "yes" or "true" or "t" or "1" or "required" or "r":
                result = true;
                return true;

            case "n" or "no" or "false" or "f" or "0" or "optional" or "o":
                result = false;
                return true;

            default:
                result = true;
                return false;
        }
    }

    private static bool TryReadRecipientType(string value, out string result)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "to":
                result = EFModels.RecipientType.To;
                return true;

            case "cc" or "c":
                result = EFModels.RecipientType.Cc;
                return true;

            case "bcc" or "b":
                result = EFModels.RecipientType.Bcc;
                return true;

            default:
                result = EFModels.RecipientType.To;
                return false;
        }
    }

    /// <summary>
    /// Deliberately loose. This catches a customer number pasted into the email column,
    /// not every malformed address — rejecting a valid but unusual address would be worse
    /// than letting the mail relay reject it later.
    /// </summary>
    private static bool LooksLikeEmail(string value)
    {
        int at = value.IndexOf('@');
        return at > 0
               && at < value.Length - 1
               && value.IndexOf('@', at + 1) < 0
               && value.IndexOf('.', at) > at + 1
               && !value.Any(char.IsWhiteSpace);
    }

    /// <summary>
    /// Keys are built through these rather than by hand.
    /// </summary>
    /// <remarks>
    /// Syteline space-pads customer numbers and people type addresses in whatever case
    /// they like, so a raw key would miss an existing row and try to insert a duplicate —
    /// which the unique indexes would then reject at SaveChanges, failing the whole
    /// import on a difference that does not matter.
    /// </remarks>
    private readonly record struct RequirementKey(string CustNum, int? CustSeq, string? SiteRef, int DocumentTypeId)
    {
        public static RequirementKey For(string custNum, int? custSeq, string? siteRef, int documentTypeId) =>
            new(custNum.Trim(), custSeq, Blank(siteRef), documentTypeId);
    }

    private readonly record struct ContactKey(string CustNum, int? CustSeq, string? SiteRef, int? DocumentTypeId, string Email)
    {
        public static ContactKey For(string custNum, int? custSeq, string? siteRef, int? documentTypeId, string email) =>
            new(custNum.Trim(), custSeq, Blank(siteRef), documentTypeId, email.Trim().ToLowerInvariant());
    }

    /// <summary>
    /// UTC, cut to the millisecond. The columns are datetime2(3), and undo compares a
    /// row's stamp with the batch's for equality - a value SQL Server rounded on the way
    /// in would never match the one held here.
    /// </summary>
    private static DateTime Now()
    {
        DateTime now = DateTime.UtcNow;
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    private static string? Truncate(string? value, int length) =>
        value is null || value.Length <= length ? value : value[..length];

    /// <summary>Blank and whitespace both mean "all sites"; null so lookups match.</summary>
    private static string? Blank(string? siteRef) =>
        string.IsNullOrWhiteSpace(siteRef) ? null : siteRef.Trim();
}
