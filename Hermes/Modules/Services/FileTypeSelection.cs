namespace Hermes.Modules.Services;

/// <summary>
/// The "Accepted file types" picker: what is ticked, and what that stores.
/// </summary>
/// <remarks>
/// <para>
/// Its own type rather than a method on the component, because it is a small state
/// machine and the component is where it could not be tested. Getting it wrong is quiet:
/// the screen looks reasonable and the wrong restriction is saved.
/// </para>
/// <para>
/// The rule the whole thing serves: an empty restriction means any file type, and "All
/// file types" has to mean the same thing rather than "today's menu".
/// </para>
/// </remarks>
public static class FileTypeSelection
{
    /// <summary>
    /// The entry standing for "no restriction at all".
    /// </summary>
    /// <remarks>
    /// Not an extension, which is why it cannot collide with one. Ticking every box in
    /// the menu is NOT the same thing: the menu is a fixed list and an upload may be any
    /// type at all, so a document restricted to the whole menu would still refuse a
    /// <c>.dwg</c>.
    /// </remarks>
    public const string AllTypes = "*";

    /// <summary>The ticked extensions, without the sentinel.</summary>
    public static IEnumerable<string> Extensions(IEnumerable<string> selection) =>
        selection.Where(e => e != AllTypes);

    /// <summary>Whether this selection means "any file type".</summary>
    public static bool AcceptsAnything(IReadOnlyCollection<string> selection) =>
        selection.Contains(AllTypes) || !Extensions(selection).Any();

    /// <summary>
    /// What the dialog opens with for a stored value.
    /// </summary>
    /// <remarks>
    /// Nothing stored means no restriction, so the picker opens with All ticked and every
    /// box under it ticked with it. Opening on an empty control would read as a setting
    /// nobody had got round to rather than the deliberate default it is.
    /// </remarks>
    public static HashSet<string> FromStored(string? stored, IEnumerable<string> options)
    {
        HashSet<string> parsed = string.IsNullOrWhiteSpace(stored)
            ? []
            : stored
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.ToLowerInvariant())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (parsed.Count > 0)
        {
            return parsed;
        }

        HashSet<string> everything = new(options, StringComparer.OrdinalIgnoreCase) { AllTypes };

        return everything;
    }

    /// <summary>
    /// Keeps "All file types" and the boxes below it telling the same story.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ticking All ticks everything, and unticking it clears everything - otherwise the
    /// control would claim All was off while every box under it stayed on.
    /// </para>
    /// <para>
    /// The other direction matters just as much, and is what review caught: unticking ONE
    /// box while All is on has to turn All off. Leaving it on looked like a cosmetic
    /// mismatch and was not - All means no restriction, so an administrator who opened an
    /// unrestricted type and unticked <c>.pdf</c> to reject PDFs would have saved "accept
    /// anything", the exact opposite of what they had just asked for, with the screen
    /// showing their tick box cleared the whole time.
    /// </para>
    /// <para>
    /// Ticking the last individual box turns All on for the same reason, in reverse: a
    /// document with every box ticked has to save as unrestricted rather than as a list
    /// that happens to be today's menu.
    /// </para>
    /// </remarks>
    public static HashSet<string> Reconcile(
        IEnumerable<string> ticked,
        IEnumerable<string> options,
        IReadOnlyCollection<string> previous)
    {
        HashSet<string> chosen = new(ticked, StringComparer.OrdinalIgnoreCase);
        List<string> everyOption = options.Where(o => o != AllTypes).ToList();

        bool wasOn = previous.Contains(AllTypes);
        bool isOn = chosen.Contains(AllTypes);

        if (isOn && !wasOn)
        {
            return new HashSet<string>(everyOption, StringComparer.OrdinalIgnoreCase) { AllTypes };
        }

        if (!isOn && wasOn)
        {
            return [];
        }

        // All must agree with what is ticked below it, in BOTH directions.
        if (everyOption.Count > 0 && everyOption.All(chosen.Contains))
        {
            chosen.Add(AllTypes);
        }
        else
        {
            chosen.Remove(AllTypes);
        }

        return chosen;
    }

    /// <summary>
    /// What gets stored: null for no restriction, otherwise the comma-separated list.
    /// </summary>
    /// <remarks>
    /// Null rather than the whole menu when everything is ticked. Storing today's list
    /// would quietly refuse tomorrow's addition to it.
    /// </remarks>
    public static string? ToStored(IReadOnlyCollection<string> selection) =>
        AcceptsAnything(selection) ? null : string.Join(",", Extensions(selection));
}
