using System.Text.RegularExpressions;
using Hermes.EFContexts;
using Hermes.EFModels;
using Hermes.Modules.Piyovi;
using Hermes.Modules.Storage;
using Microsoft.Extensions.Options;

namespace Hermes.Modules.Services;

/// <summary>One catalogue row, with what depends on it.</summary>
public sealed record CatalogEntry
{
    public required int Id { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? TypicalSource { get; init; }
    public string? AcquisitionMethod { get; init; }
    public string? AllowedExtensions { get; init; }
    public string? PiyoviDocumentTypes { get; init; }
    public required int SortOrder { get; init; }
    public required bool IsActive { get; init; }

    /// <summary>Active customer requirements referencing this type.</summary>
    public required int RequirementCount { get; init; }

    /// <summary>Live files filed under this type, across every packet.</summary>
    public required int DocumentCount { get; init; }

    public DateTime? ModifiedOn { get; init; }
    public string? ModifiedBy { get; init; }

    /// <summary>
    /// The code is an identifier used by the CSV import, the template and support
    /// conversations. Once anything references the type, renaming it would invalidate
    /// every workbook that names it.
    /// </summary>
    public bool CanEditCode => RequirementCount == 0 && DocumentCount == 0;
}

/// <summary>The editable fields. Code is ignored on update when it is locked.</summary>
public sealed record CatalogDraft
{
    public required string Code { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? TypicalSource { get; init; }
    public string? AcquisitionMethod { get; init; }
    public string? AllowedExtensions { get; init; }

    /// <summary>Piyovi document types filed as this one, comma separated.</summary>
    public string? PiyoviDocumentTypes { get; init; }

    public int SortOrder { get; init; }
}

public sealed record CatalogResult(bool Ok, string? Error = null)
{
    public static readonly CatalogResult Success = new(true);
    public static CatalogResult Rejected(string error) => new(false, error);
}

public interface IDocumentCatalogService
{
    Task<IReadOnlyList<CatalogEntry>> LoadAsync(
        bool includeInactive = true, CancellationToken ct = default);

    Task<CatalogResult> CreateAsync(CatalogDraft draft, string user, CancellationToken ct = default);

    Task<CatalogResult> UpdateAsync(
        int documentTypeId, CatalogDraft draft, string user, CancellationToken ct = default);

    /// <summary>
    /// Activates or deactivates. Never deletes - historical packets reference the type,
    /// and their history has to stay readable.
    /// </summary>
    Task<CatalogResult> SetActiveAsync(
        int documentTypeId, bool isActive, string user, CancellationToken ct = default);

    /// <summary>
    /// The file types the editor offers when restricting a document type.
    /// </summary>
    /// <remarks>
    /// A menu, not a ceiling. Nothing refuses a type whose list is empty - that is the
    /// default, and it means the document accepts any file.
    /// </remarks>
    IReadOnlyList<string> OfferedExtensions { get; }
}

/// <summary>
/// Maintains the master list of document types.
/// </summary>
/// <remarks>
/// Nothing here deletes. A document type is referenced by customer configuration, by
/// every file filed under it, and by the audit trail, so removing one would strand
/// history. Deactivating is the way out, and it is refused while customers still
/// require the type - see <see cref="SetActiveAsync"/>.
/// </remarks>
public sealed partial class DocumentCatalogService(
    IDbContextFactory<HermesContext> contextFactory,
    IOptions<DocumentStoreOptions> storeOptions,
    ILogger<DocumentCatalogService> logger) : IDocumentCatalogService
{
    private readonly DocumentStoreOptions _store = storeOptions.Value;

    public IReadOnlyList<string> OfferedExtensions => _store.OfferedExtensionList();

    public async Task<IReadOnlyList<CatalogEntry>> LoadAsync(
        bool includeInactive = true, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        IQueryable<DocumentType> types = context.DocumentTypes.AsNoTracking();

        if (!includeInactive)
        {
            types = types.Where(t => t.IsActive);
        }

        return await types
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Name)
            .Select(t => new CatalogEntry
            {
                Id = t.Id,
                Code = t.Code,
                Name = t.Name,
                Description = t.Description,
                TypicalSource = t.TypicalSource,
                AcquisitionMethod = t.AcquisitionMethod,
                AllowedExtensions = t.AllowedExtensions,
                PiyoviDocumentTypes = t.PiyoviDocumentTypes,
                SortOrder = t.SortOrder,
                IsActive = t.IsActive,
                ModifiedOn = t.ModifiedOn,
                ModifiedBy = t.ModifiedBy,

                RequirementCount = context.CustomerDocumentRequirements
                    .Count(r => r.DocumentTypeId == t.Id && r.IsActive),
                DocumentCount = context.ShipmentDocuments
                    .Count(d => d.DocumentTypeId == t.Id && !d.IsDeleted)
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<CatalogResult> CreateAsync(
        CatalogDraft draft, string user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        if (Validate(draft, out string? problem, out string code, out string? extensions, out string? piyoviTypes) is false)
        {
            return CatalogResult.Rejected(problem!);
        }

        bool taken = await context.DocumentTypes
            .AnyAsync(t => t.Code == code, ct)
            .ConfigureAwait(false);

        if (taken)
        {
            // Including inactive ones. Reusing a retired code would make old workbooks
            // and old file names mean something new.
            return CatalogResult.Rejected(
                $"'{code}' is already a document code. Codes are never reused, even after "
                + "a type is deactivated - reactivate the existing one instead.");
        }

        context.DocumentTypes.Add(new DocumentType
        {
            Code = code,
            Name = draft.Name.Trim(),
            Description = Blank(draft.Description),
            TypicalSource = Blank(draft.TypicalSource),
            AcquisitionMethod = Blank(draft.AcquisitionMethod),
            AllowedExtensions = extensions,
            PiyoviDocumentTypes = piyoviTypes,
            SortOrder = draft.SortOrder,
            IsActive = true,
            CreatedOn = DateTime.UtcNow,
            CreatedBy = user
        });

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation("{User} added document type {Code}.", user, code);

        return CatalogResult.Success;
    }

    public async Task<CatalogResult> UpdateAsync(
        int documentTypeId, CatalogDraft draft, string user, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);

        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        DocumentType? type = await context.DocumentTypes
            .FirstOrDefaultAsync(t => t.Id == documentTypeId, ct)
            .ConfigureAwait(false);

        if (type is null)
        {
            return CatalogResult.Rejected("That document type no longer exists.");
        }

        if (Validate(draft, out string? problem, out string code, out string? extensions, out string? piyoviTypes) is false)
        {
            return CatalogResult.Rejected(problem!);
        }

        if (!string.Equals(code, type.Code, StringComparison.OrdinalIgnoreCase))
        {
            bool inUse = await context.CustomerDocumentRequirements
                             .AnyAsync(r => r.DocumentTypeId == documentTypeId, ct).ConfigureAwait(false)
                         || await context.ShipmentDocuments
                             .AnyAsync(d => d.DocumentTypeId == documentTypeId, ct).ConfigureAwait(false);

            if (inUse)
            {
                return CatalogResult.Rejected(
                    $"'{type.Code}' is already used by customer configuration or by uploaded "
                    + "documents, so its code cannot be changed. Every other field can be edited.");
            }

            bool taken = await context.DocumentTypes
                .AnyAsync(t => t.Code == code && t.Id != documentTypeId, ct)
                .ConfigureAwait(false);

            if (taken)
            {
                return CatalogResult.Rejected($"'{code}' is already a document code.");
            }

            type.Code = code;
        }

        type.Name = draft.Name.Trim();
        type.Description = Blank(draft.Description);
        type.TypicalSource = Blank(draft.TypicalSource);
        type.AcquisitionMethod = Blank(draft.AcquisitionMethod);
        type.AllowedExtensions = extensions;
        type.PiyoviDocumentTypes = piyoviTypes;
        type.SortOrder = draft.SortOrder;
        type.ModifiedOn = DateTime.UtcNow;
        type.ModifiedBy = user;

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation("{User} updated document type {Code}.", user, type.Code);

        return CatalogResult.Success;
    }

    public async Task<CatalogResult> SetActiveAsync(
        int documentTypeId, bool isActive, string user, CancellationToken ct = default)
    {
        await using HermesContext context = await contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        DocumentType? type = await context.DocumentTypes
            .FirstOrDefaultAsync(t => t.Id == documentTypeId, ct)
            .ConfigureAwait(false);

        if (type is null)
        {
            return CatalogResult.Rejected("That document type no longer exists.");
        }

        if (!isActive)
        {
            // The checklist selects requirements by the REQUIREMENT's active flag, not
            // the type's, so deactivating a type that customers still require would
            // change nothing they can see while making the catalogue claim otherwise.
            // Refusing and naming the count is honest; silently doing nothing is not.
            int stillRequired = await context.CustomerDocumentRequirements
                .CountAsync(r => r.DocumentTypeId == documentTypeId && r.IsActive, ct)
                .ConfigureAwait(false);

            if (stillRequired > 0)
            {
                return CatalogResult.Rejected(
                    $"{stillRequired} customer configuration{(stillRequired == 1 ? "" : "s")} "
                    + $"still {(stillRequired == 1 ? "asks" : "ask")} for {type.Code}. "
                    + "Remove it from those customers first, or it would stay required "
                    + "while the catalogue showed it retired.");
            }
        }

        type.IsActive = isActive;
        type.ModifiedOn = DateTime.UtcNow;
        type.ModifiedBy = user;

        await context.SaveChangesAsync(ct).ConfigureAwait(false);

        logger.LogInformation(
            "{User} {Action} document type {Code}.",
            user, isActive ? "reactivated" : "deactivated", type.Code);

        return CatalogResult.Success;
    }

    /// <summary>
    /// Normalises and checks a draft. Returns false with a message rather than throwing,
    /// matching how the rest of the administration screens report a refusal.
    /// </summary>
    private bool Validate(
        CatalogDraft draft, out string? problem, out string code, out string? extensions,
        out string? piyoviTypes)
    {
        code = (draft.Code ?? string.Empty).Trim().ToUpperInvariant();
        extensions = null;
        piyoviTypes = null;

        if (code.Length == 0)
        {
            problem = "A document code is required.";
            return false;
        }

        if (code.Length > 20)
        {
            problem = "A document code can be at most 20 characters.";
            return false;
        }

        // The CSV import splits on commas and quotes nothing in the template, and the
        // code becomes part of every stored file name. Keeping it to letters, digits,
        // hyphen and underscore avoids both problems at once.
        if (!code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            problem = "A document code can contain only letters, numbers, hyphens and "
                    + "underscores - it is used in the import file and in stored file names.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            problem = "A name is required.";
            return false;
        }

        if (draft.Name.Trim().Length > 100)
        {
            problem = "A name can be at most 100 characters.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(draft.AllowedExtensions))
        {
            // Any file type may be named. There is no application-wide whitelist to stay
            // inside any more: uploads accept whatever arrives unless the type restricts
            // it, so this list is the restriction rather than a subset of one.
            List<string> parsed = draft.AllowedExtensions
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : $".{e.ToLowerInvariant()}")
                .Distinct()
                .ToList();

            // A dot and then letters or digits, which is what Path.GetExtension produces
            // and therefore the only shape an upload can ever match. "." and ".." survive
            // normalisation otherwise and store happily, leaving a document type that
            // silently refuses every file with no hint as to why.
            string[] malformed = parsed
                .Where(e => !ExtensionShape().IsMatch(e))
                .ToArray();

            if (malformed.Length > 0)
            {
                problem = $"{string.Join(", ", malformed)} {(malformed.Length == 1 ? "is not a" : "are not")} "
                        + "file type" + (malformed.Length == 1 ? "" : "s") + ". "
                        + "A file type is a dot followed by letters or digits, like .pdf or .7z.";
                return false;
            }

            extensions = string.Join(",", parsed);

            // The column holds 200 characters. Truncation would silently widen the list
            // by dropping its tail, so it is refused rather than trimmed.
            if (extensions.Length > 200)
            {
                problem = "That is too many file types to store against one document type. "
                        + "Keep the list under 200 characters, or leave it empty to accept anything.";
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(draft.PiyoviDocumentTypes))
        {
            // Piyovi's own vocabulary - carrier_label_46, generic_bol - which it sends in
            // lower case. Normalised the same way so a match never depends on how an
            // administrator happened to type it.
            List<string> parsed = PiyoviTypeList.Parse(draft.PiyoviDocumentTypes).ToList();

            string[] malformed = parsed
                .Where(t => !PiyoviTypeShape().IsMatch(t))
                .ToArray();

            if (malformed.Length > 0)
            {
                problem = $"{string.Join(", ", malformed)} {(malformed.Length == 1 ? "is not a" : "are not")} "
                        + "Piyovi document type" + (malformed.Length == 1 ? "" : "s") + ". "
                        + "Piyovi names them in letters, digits and underscores, like generic_bol.";
                return false;
            }

            piyoviTypes = string.Join(",", parsed);

            if (piyoviTypes.Length > 200)
            {
                problem = "That is too many Piyovi document types for one document type. "
                        + "Keep the list under 200 characters.";
                return false;
            }
        }

        problem = null;
        return true;
    }

    /// <summary>Letters, digits and underscores - carrier_label_46, doc_air_dg.</summary>
    [GeneratedRegex(@"^[a-z0-9_]{1,50}$")]
    private static partial Regex PiyoviTypeShape();

    /// <summary>A dot and then letters or digits - .pdf, .7z, .docx.</summary>
    [GeneratedRegex(@"^\.[a-z0-9]{1,10}$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionShape();

    private static string? Blank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
