using System.Text;
using Indium.Piyovi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Hermes.Tests;

/// <summary>
/// ZPL labels become PDFs a technician can preview and a customer can open. Rendered
/// for real - the library is the risk, so it is exercised rather than mocked.
/// </summary>
[TestClass]
public sealed class ZplLabelRendererTests
{
    private const string OneLabel =
        "^XA^FO50,50^A0N,40,40^FDINDIUM CORPORATION^FS^FO50,120^BCN,100,Y,N,N^FD1Z2W50450329888905^FS^XZ";

    [TestMethod]
    public void RenderPdf_ProducesAPdf()
    {
        byte[] pdf = new ZplLabelRenderer().RenderPdf(Encoding.UTF8.GetBytes(OneLabel), LabelSize.FourBySix);

        Assert.AreEqual("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.AreEqual(1, PageCount(pdf));
    }

    [TestMethod]
    public void RenderPdf_GivesEachLabelItsOwnPage()
    {
        // A multi-package shipment's label document holds one label per package.
        byte[] pdf = new ZplLabelRenderer().RenderPdf(
            Encoding.UTF8.GetBytes(OneLabel + "\n" + OneLabel.Replace("INDIUM", "SECOND")), LabelSize.FourBySix);

        Assert.AreEqual(2, PageCount(pdf));
    }

    [TestMethod]
    public void RenderPdf_SizesThePageToTheLabel()
    {
        byte[] pdf = new ZplLabelRenderer().RenderPdf(Encoding.UTF8.GetBytes(OneLabel), LabelSize.FourByEight);

        // 4 x 8 inches at 72 points per inch.
        StringAssert.Contains(Encoding.ASCII.GetString(pdf), "/MediaBox [0 0 288 576]");
    }

    [TestMethod]
    public void RenderPdf_RefusesSomethingThatIsNotALabel()
    {
        Assert.ThrowsExactly<PiyoviException>(
            () => new ZplLabelRenderer().RenderPdf(Encoding.UTF8.GetBytes("not zpl at all"), LabelSize.FourBySix));
    }

    [TestMethod]
    [DataRow("carrier_label_46", 4.0, 6.0)]
    [DataRow("carrier_label_48", 4.0, 8.0)]
    [DataRow("generic_label_46", 4.0, 6.0)]
    [DataRow("label", 4.0, 6.0)]
    [DataRow(null, 4.0, 6.0)]
    public void LabelSize_ReadsTheSizeFromPiyovisType(string? type, double width, double height)
    {
        Assert.AreEqual(new LabelSize(width, height), LabelSize.ForPiyoviType(type));
    }

    private static int PageCount(byte[] pdf) =>
        System.Text.RegularExpressions.Regex.Matches(Encoding.ASCII.GetString(pdf), @"/Type\s*/Page\b").Count;
}
