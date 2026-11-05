namespace Hermes.Modules.Import;

/// <summary>
/// Matches a file's header row to the columns the import understands.
/// </summary>
/// <remarks>
/// <para>
/// By name rather than by position, and case- and punctuation-insensitively. The file
/// comes out of Excel via whatever the administrator had open; insisting on an exact
/// column order would fail on a spreadsheet that is otherwise perfectly good, and the
/// failure would look like a Hermes defect rather than a formatting one.
/// </para>
/// <para>
/// Unrecognised columns are ignored, not rejected. The workbook carries notes and working
/// columns that are none of Hermes' business. They are listed in <see cref="Ignored"/>,
/// though, so a heading Hermes failed to recognise shows on the preview rather than
/// quietly dropping a column of data.
/// </para>
/// </remarks>
public sealed class HeaderMap
{
    public enum Column
    {
        CustNum,
        CustSeq,
        SiteRef,
        DocumentCode,
        Required,
        Email,
        RecipientType,
        ContactName
    }

    /// <summary>
    /// Accepted spellings, normalised. First entry of each list is the canonical name and
    /// is what the template writes.
    /// </summary>
    private static readonly Dictionary<Column, string[]> Aliases = new()
    {
        [Column.CustNum] = ["custnum", "customer", "customernumber", "customerno", "custno", "cust"],
        [Column.CustSeq] = ["custseq", "shipto", "shiptoseq", "shiptonumber", "seq", "sequence"],
        [Column.SiteRef] = ["siteref", "site", "siteid", "shippingsite"],
        [Column.DocumentCode] = ["documentcode", "doccode", "document", "doc", "code", "documenttype"],
        // "Required(active)" and "Receipient Email" are the headings of the Document_Email
        // export the configuration is maintained in, misspelling included.
        [Column.Required] = ["required", "isrequired", "mandatory", "req", "requiredoptional", "requiredactive"],
        [Column.Email] = ["email", "emailaddress", "recipient", "recipientemail", "receipientemail",
                          "recepientemail", "address", "sendto"],
        [Column.RecipientType] = ["recipienttype", "type", "sendas", "tocbcc", "tocccbcc"],
        [Column.ContactName] = ["contactname", "contact", "name", "recipientname"]
    };

    private readonly Dictionary<Column, int> _positions;

    private HeaderMap(Dictionary<Column, int> positions, IReadOnlyList<string> ignored)
    {
        _positions = positions;
        Ignored = ignored;
    }

    /// <summary>Headings that matched no column, as written in the file.</summary>
    public IReadOnlyList<string> Ignored { get; }

    /// <summary>The field this column points at, trimmed, or null when absent or blank.</summary>
    public string? Value(TextRecord record, Column column) =>
        _positions.TryGetValue(column, out int index) ? record.Field(index) : null;

    public bool Has(Column column) => _positions.ContainsKey(column);

    public static bool TryBuild(TextRecord header, out HeaderMap? map, out string? problem)
    {
        map = null;
        problem = null;

        Dictionary<Column, int> positions = [];
        List<string> ignored = [];

        for (int i = 0; i < header.Fields.Count; i++)
        {
            string normalised = Normalise(header.Fields[i]);

            if (normalised.Length == 0)
            {
                continue;
            }

            bool matched = false;

            foreach ((Column column, string[] aliases) in Aliases)
            {
                // First match wins, so a file with both "Email" and "Recipient Email"
                // uses the leftmost rather than silently preferring one of them.
                if (!positions.ContainsKey(column) && aliases.Contains(normalised))
                {
                    positions[column] = i;
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                ignored.Add(header.Fields[i].Trim());
            }
        }

        if (!positions.ContainsKey(Column.CustNum))
        {
            problem = "No customer number column. The first row must be a header row — expected "
                    + "CustNum, CustSeq, SiteRef, DocumentCode, Required, Email, RecipientType.";
            return false;
        }

        if (!positions.ContainsKey(Column.DocumentCode) && !positions.ContainsKey(Column.Email))
        {
            // With neither, no row could ask for anything, so this is a header problem
            // rather than thousands of identical row errors.
            problem = "The header has neither a DocumentCode column nor an Email column, "
                    + "so there is nothing to import.";
            return false;
        }

        map = new HeaderMap(positions, ignored);
        return true;
    }

    /// <summary>
    /// Lower-cases and strips everything that is not a letter or digit, so
    /// <c>"Ship-To #"</c>, <c>"ship to"</c> and <c>"ShipTo"</c> all land on the same key.
    /// </summary>
    private static string Normalise(string header) =>
        new([.. header.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit)]);
}
