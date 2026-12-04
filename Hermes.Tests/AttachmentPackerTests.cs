using Hermes.Modules.Distribution;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// Covers splitting attachments across the fewest emails that each fit the size ceiling.
/// </summary>
[TestClass]
public sealed class AttachmentPackerTests
{
    [TestMethod]
    public void FindsTheFewestEmailsWhereTheGreedyAnswerDoesNot()
    {
        // First-fit decreasing pairs the two 12s (24), then cannot fit a 9 beside them,
        // and ends up needing three. 12 + 9 + 9 twice is two.
        long[] sizes = [12, 12, 9, 9, 9, 9];

        IReadOnlyList<IReadOnlyList<long>> parts = AttachmentPacker.Pack(sizes, s => s, 30);

        Assert.AreEqual(2, parts.Count);
        AssertValid(sizes, parts, 30);
    }

    [TestMethod]
    public void LeavesEverythingTogetherWhenItAlreadyFits()
    {
        long[] sizes = [10, 10, 10];

        Assert.AreEqual(1, AttachmentPacker.Pack(sizes, s => s, 30).Count);
    }

    [TestMethod]
    public void RefusesAnItemTooLargeToFitAnywhere()
    {
        // Callers check for this first, because the user needs a different answer - but
        // the packer must not quietly return an over-size group if one ever slips past.
        Assert.ThrowsExactly<ArgumentException>(() => AttachmentPacker.Pack([31L, 5L], s => s, 30));
    }

    [TestMethod]
    public void AsksForEachSizeExactlyOnce()
    {
        // The size function is the caller's. Today it reads a property, but nothing stops
        // a later caller passing something that hits the disk.
        long[] sizes = [12, 12, 9, 9, 9, 9];
        int calls = 0;

        AttachmentPacker.Pack(sizes, s => { calls++; return s; }, 30);

        Assert.AreEqual(sizes.Length, calls);
    }

    [TestMethod]
    public void AnEmptyListPacksToNothing()
    {
        Assert.AreEqual(0, AttachmentPacker.Pack(Array.Empty<long>(), s => s, 30).Count);
    }

    [TestMethod]
    public void EveryPackingIsValidAndNeverWorseThanGreedy()
    {
        // Seeded, so a failure reproduces. Sizes skew large relative to the ceiling,
        // which is where packings are hard and the search actually has to work.
        Random random = new(20261106);

        for (int round = 0; round < 300; round++)
        {
            const long capacity = 100;
            long[] sizes = Enumerable.Range(0, random.Next(1, 16))
                .Select(_ => (long)random.Next(5, 71))
                .ToArray();

            IReadOnlyList<IReadOnlyList<long>> parts = AttachmentPacker.Pack(sizes, s => s, capacity);

            AssertValid(sizes, parts, capacity);

            long lowerBound = (sizes.Sum() + capacity - 1) / capacity;
            Assert.IsTrue(parts.Count >= lowerBound, $"Round {round}: fewer parts than the total allows.");
            Assert.IsTrue(parts.Count <= Greedy(sizes, capacity),
                $"Round {round}: worse than first-fit decreasing.");
        }
    }

    /// <summary>Each part fits, and every item is placed exactly once.</summary>
    private static void AssertValid(long[] sizes, IReadOnlyList<IReadOnlyList<long>> parts, long capacity)
    {
        Assert.IsTrue(parts.All(p => p.Count > 0), "An empty part would be an empty email.");
        Assert.IsTrue(parts.All(p => p.Sum() <= capacity), "A part is over the ceiling.");
        CollectionAssert.AreEquivalent(sizes, parts.SelectMany(p => p).ToArray(),
            "Items were lost or duplicated.");
    }

    private static int Greedy(long[] sizes, long capacity)
    {
        List<long> loads = [];

        foreach (long size in sizes.OrderByDescending(s => s))
        {
            int target = loads.FindIndex(l => l + size <= capacity);
            if (target < 0)
            {
                loads.Add(size);
            }
            else
            {
                loads[target] += size;
            }
        }

        return loads.Count;
    }
}
