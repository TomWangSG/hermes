using Hermes.Modules.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// The "Accepted file types" picker: what ticking does, and what it stores.
/// </summary>
/// <remarks>
/// A small state machine, and the one place in the catalogue editor where being wrong is
/// silent - the screen looks reasonable and the opposite restriction is saved.
/// </remarks>
[TestClass]
public sealed class FileTypeSelectionTests
{
    private static readonly string[] Menu = [".pdf", ".docx", ".jpg"];

    [TestMethod]
    public void UntickingOneTypeWhileAllIsOnTurnsAllOffAndKeepsTheRest()
    {
        // The case review caught, and it was not cosmetic. An administrator opens an
        // unrestricted type - All on, every box ticked - and unticks .pdf to reject PDFs.
        // All stayed on, so the save stored null: accept anything, including the PDFs
        // they had just excluded, with their cleared tick box still on the screen.
        HashSet<string> before = FileTypeSelection.FromStored(null, Menu);
        Assert.IsTrue(before.Contains(FileTypeSelection.AllTypes), "Precondition: All is on.");

        HashSet<string> after = FileTypeSelection.Reconcile(
            before.Where(e => e != ".pdf"), Menu, before);

        Assert.IsFalse(after.Contains(FileTypeSelection.AllTypes), "All must switch off.");
        CollectionAssert.AreEquivalent(new[] { ".docx", ".jpg" }, after.ToArray());
        Assert.AreEqual(".docx,.jpg", FileTypeSelection.ToStored(after),
            "The restriction saved must be the one left on the screen.");
    }

    [TestMethod]
    public void TickingAllTicksEverything()
    {
        HashSet<string> after = FileTypeSelection.Reconcile(
            [".pdf", FileTypeSelection.AllTypes], Menu, [".pdf"]);

        CollectionAssert.AreEquivalent(
            new[] { ".pdf", ".docx", ".jpg", FileTypeSelection.AllTypes }, after.ToArray());
        Assert.IsNull(FileTypeSelection.ToStored(after), "All means no restriction at all.");
    }

    [TestMethod]
    public void UntickingAllClearsEverything()
    {
        // Unticking All leaves every individual box ticked behind it. Keeping them would
        // claim All was off while showing everything under it on.
        HashSet<string> before = FileTypeSelection.FromStored(null, Menu);

        HashSet<string> after = FileTypeSelection.Reconcile(
            before.Where(e => e != FileTypeSelection.AllTypes), Menu, before);

        Assert.AreEqual(0, after.Count);
        Assert.IsNull(FileTypeSelection.ToStored(after));
    }

    [TestMethod]
    public void TickingTheLastTypeTurnsAllOn()
    {
        // Not cosmetic either: a document with every box ticked has to save as
        // unrestricted rather than as a list that happens to be today's menu, or the
        // twentieth file type added to the menu would be refused by it.
        HashSet<string> after = FileTypeSelection.Reconcile(
            [".pdf", ".docx", ".jpg"], Menu, [".pdf", ".docx"]);

        Assert.IsTrue(after.Contains(FileTypeSelection.AllTypes));
        Assert.IsNull(FileTypeSelection.ToStored(after));
    }

    [TestMethod]
    public void AStoredRestrictionOpensAsItself()
    {
        HashSet<string> opened = FileTypeSelection.FromStored(".pdf,.docx", Menu);

        CollectionAssert.AreEquivalent(new[] { ".pdf", ".docx" }, opened.ToArray());
        Assert.IsFalse(opened.Contains(FileTypeSelection.AllTypes));
        Assert.AreEqual(".pdf,.docx", FileTypeSelection.ToStored(opened),
            "Opening and saving without touching anything must not change the restriction.");
    }

    [TestMethod]
    public void NothingStoredOpensWithAllTicked()
    {
        // An empty control reads as a setting nobody got round to rather than the
        // deliberate default it is.
        HashSet<string> opened = FileTypeSelection.FromStored(null, Menu);

        Assert.IsTrue(opened.Contains(FileTypeSelection.AllTypes));
        CollectionAssert.IsSubsetOf(Menu, opened.ToArray());
        Assert.IsNull(FileTypeSelection.ToStored(opened));
    }

    [TestMethod]
    public void AStoredTypeTheMenuDoesNotOfferIsKept()
    {
        // A list configured before the picker existed. Losing it on open would mean
        // losing it on the next save, without anyone choosing to.
        HashSet<string> opened = FileTypeSelection.FromStored(".dwg", Menu);

        CollectionAssert.AreEquivalent(new[] { ".dwg" }, opened.ToArray());
        Assert.AreEqual(".dwg", FileTypeSelection.ToStored(opened));
    }

    [TestMethod]
    public void UntickingEveryTypeMeansAnyTypeRatherThanNone()
    {
        // An empty restriction has exactly one meaning in the database, and a document
        // that accepted nothing at all could never be completed.
        HashSet<string> after = FileTypeSelection.Reconcile([], Menu, [".pdf"]);

        Assert.AreEqual(0, after.Count);
        Assert.IsTrue(FileTypeSelection.AcceptsAnything(after));
        Assert.IsNull(FileTypeSelection.ToStored(after));
    }
}
