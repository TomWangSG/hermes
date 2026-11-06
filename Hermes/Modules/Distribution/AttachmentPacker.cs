namespace Hermes.Modules.Distribution;

/// <summary>
/// Divides attachments across as few emails as possible, none over the size ceiling.
/// </summary>
/// <remarks>
/// <para>
/// This is bin packing. The technician asked for the smallest number of emails, and the
/// usual greedy answer (first-fit decreasing) is not always that - two 12 MB files and
/// four 9 MB files under a 30 MB ceiling fit in two emails (12 + 9 + 9 twice), while
/// greedy pairs the 12s and needs three.
/// </para>
/// <para>
/// A packet carries a handful of files, so this searches for the true minimum: start at
/// the fewest emails the total could possibly fit in and work up. The search is capped,
/// and if it runs out the greedy answer is used. That answer is always valid, just
/// possibly one email more than necessary.
/// </para>
/// </remarks>
public static class AttachmentPacker
{
    /// <summary>
    /// Enough for any realistic packet; it only binds on dozens of near-equal files.
    /// </summary>
    private const int SearchBudget = 200_000;

    /// <summary>
    /// The items grouped into the fewest groups, each totalling no more than
    /// <paramref name="capacity"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// An item is larger than <paramref name="capacity"/> on its own, so no grouping fits.
    /// Callers check for that first, since it needs a different answer for the user.
    /// </exception>
    public static IReadOnlyList<IReadOnlyList<T>> Pack<T>(
        IReadOnlyList<T> items, Func<T, long> size, long capacity)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(size);

        if (items.Count == 0)
        {
            return [];
        }

        // Each size read exactly once, so a caller's size function is never asked twice
        // for the same item, however it is implemented.
        //
        // Largest first: the big files are the hard ones to place, and placing them early
        // is what lets the search rule out a dead end quickly.
        var measured = items
            .Select(item => (Item: item, Size: size(item)))
            .OrderByDescending(m => m.Size)
            .ToList();

        if (measured[0].Size > capacity)
        {
            throw new ArgumentException("An item is larger than the capacity on its own.", nameof(items));
        }

        List<T> sorted = measured.Select(m => m.Item).ToList();
        long[] sizes = measured.Select(m => m.Size).ToArray();

        List<List<T>> greedy = FirstFitDecreasing(sorted, sizes, capacity);

        long total = sizes.Sum();
        int lowerBound = (int)Math.Max(1, (total + capacity - 1) / capacity);

        for (int bins = lowerBound; bins < greedy.Count; bins++)
        {
            List<List<T>>? exact = TryPack(sorted, sizes, capacity, bins);

            if (exact is not null)
            {
                return exact;
            }
        }

        return greedy;
    }

    private static List<List<T>> FirstFitDecreasing<T>(List<T> sorted, long[] sizes, long capacity)
    {
        List<List<T>> bins = [];
        List<long> loads = [];

        for (int i = 0; i < sorted.Count; i++)
        {
            int target = loads.FindIndex(load => load + sizes[i] <= capacity);

            if (target < 0)
            {
                bins.Add([]);
                loads.Add(0);
                target = bins.Count - 1;
            }

            bins[target].Add(sorted[i]);
            loads[target] += sizes[i];
        }

        return bins;
    }

    /// <summary>A packing into exactly <paramref name="binCount"/> groups, or null.</summary>
    /// <remarks>
    /// Null also when the budget runs out, which the caller reads the same way: try one
    /// more group. That is safe because the greedy answer bounds the loop.
    /// </remarks>
    private static List<List<T>>? TryPack<T>(List<T> sorted, long[] sizes, long capacity, int binCount)
    {
        long[] loads = new long[binCount];
        List<T>[] bins = Enumerable.Range(0, binCount).Select(_ => new List<T>()).ToArray();

        // What is still to place after index i, for the "cannot possibly fit" cut-off.
        long[] remaining = new long[sizes.Length + 1];
        for (int i = sizes.Length - 1; i >= 0; i--)
        {
            remaining[i] = remaining[i + 1] + sizes[i];
        }

        int visited = 0;

        bool Place(int index)
        {
            if (index == sorted.Count)
            {
                return true;
            }

            if (++visited > SearchBudget)
            {
                return false;
            }

            long free = binCount * capacity - loads.Sum();
            if (remaining[index] > free)
            {
                return false;
            }

            // Two groups holding the same total are interchangeable for what is left to
            // place, so only the first of them is tried. Without this, every permutation
            // of identical groups is explored, including all the empty ones.
            HashSet<long> triedLoads = [];

            for (int b = 0; b < binCount; b++)
            {
                if (loads[b] + sizes[index] > capacity || !triedLoads.Add(loads[b]))
                {
                    continue;
                }

                loads[b] += sizes[index];
                bins[b].Add(sorted[index]);

                if (Place(index + 1))
                {
                    return true;
                }

                loads[b] -= sizes[index];
                bins[b].RemoveAt(bins[b].Count - 1);
            }

            return false;
        }

        return Place(0) ? bins.Where(b => b.Count > 0).ToList() : null;
    }
}
