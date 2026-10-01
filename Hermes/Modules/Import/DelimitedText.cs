using System.Text;

namespace Hermes.Modules.Import;

/// <summary>One record from a delimited file, with the line it started on.</summary>
/// <remarks>
/// <see cref="LineNumber"/> is the line the record <b>starts</b> on, not its index. A
/// quoted field may contain newlines, so the two diverge — and the line number is the one
/// worth reporting, because it is what the administrator sees in Excel.
/// </remarks>
public sealed record TextRecord(int LineNumber, IReadOnlyList<string> Fields)
{
    /// <summary>The field at <paramref name="index"/>, trimmed, or null when absent or blank.</summary>
    public string? Field(int index)
    {
        if (index < 0 || index >= Fields.Count)
        {
            return null;
        }

        string value = Fields[index].Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>True when every field is blank — a spacer row, not a data row.</summary>
    public bool IsBlank => Fields.All(f => string.IsNullOrWhiteSpace(f));
}

/// <summary>
/// A small RFC 4180 reader.
/// </summary>
/// <remarks>
/// <para>
/// Hand-written rather than a package: the import takes seven columns from a file an
/// administrator exported from Excel, and adding a dependency to the deployed web
/// application needs more justification than that. What it does handle is what Excel
/// actually emits — quoted fields, commas and newlines inside quotes, doubled quotes as
/// an escape, a UTF-8 BOM, and any of CRLF, LF or CR as a terminator.
/// </para>
/// <para>
/// What it deliberately does not do: alternative delimiters, comment syntax beyond a
/// leading <c>#</c>, or streaming. Files are administrator-sized, so the whole thing is
/// read into memory.
/// </para>
/// </remarks>
public static class DelimitedText
{
    /// <summary>
    /// Lines whose first character is <c>#</c> are skipped, so the downloadable template
    /// can carry its own instructions and still be uploaded unedited.
    /// </summary>
    private const char CommentMarker = '#';

    public static async Task<IReadOnlyList<TextRecord>> ReadAsync(
        Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        // detectEncodingFromByteOrderMarks strips the BOM Excel writes; without it the
        // first header cell arrives as "﻿CustNum" and never matches.
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        return Parse(await reader.ReadToEndAsync(ct).ConfigureAwait(false));
    }

    public static IReadOnlyList<TextRecord> Parse(string text)
    {
        List<TextRecord> records = [];

        if (string.IsNullOrEmpty(text))
        {
            return records;
        }

        List<string> fields = [];
        StringBuilder field = new();
        bool inQuotes = false;
        int line = 1;
        int recordStartLine = 1;
        int i = 0;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
        }

        void EndRecord()
        {
            EndField();

            // A comment or a spacer contributes nothing, but it still consumed lines —
            // which is why the line counter is independent of the record list.
            bool isComment = fields.Count > 0 && fields[0].TrimStart().StartsWith(CommentMarker);

            if (!isComment && fields.Any(f => !string.IsNullOrWhiteSpace(f)))
            {
                records.Add(new TextRecord(recordStartLine, [.. fields]));
            }

            fields.Clear();
        }

        while (i < text.Length)
        {
            char c = text[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    // A doubled quote inside a quoted field is a literal quote.
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                    i++;
                    continue;
                }

                if (c == '\n')
                {
                    line++;
                }

                field.Append(c);
                i++;
                continue;
            }

            switch (c)
            {
                case '"' when field.Length == 0:
                    inQuotes = true;
                    i++;
                    continue;

                case ',':
                    EndField();
                    i++;
                    continue;

                case '\r':
                case '\n':
                    EndRecord();

                    // Treat CRLF as one terminator, not two empty records.
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    line++;
                    recordStartLine = line;
                    i++;
                    continue;

                default:
                    field.Append(c);
                    i++;
                    continue;
            }
        }

        // Whatever is buffered when the text runs out is a final record with no
        // terminator, which is how most files end.
        if (field.Length > 0 || fields.Count > 0)
        {
            EndRecord();
        }

        return records;
    }
}
