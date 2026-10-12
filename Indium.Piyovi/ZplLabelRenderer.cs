using System.Text;
using System.Text.RegularExpressions;
using BinaryKits.Zpl.Viewer;
using BinaryKits.Zpl.Viewer.Models;
using SkiaSharp;

namespace Indium.Piyovi;

public interface IZplLabelRenderer
{
    /// <summary>
    /// Renders ZPL as a PDF with one page per label, so it can be previewed, emailed and
    /// printed on an ordinary printer.
    /// </summary>
    /// <exception cref="PiyoviException">The ZPL contained no label that could be drawn.</exception>
    byte[] RenderPdf(byte[] zpl, LabelSize size);
}

/// <summary>A label's physical size.</summary>
public readonly record struct LabelSize(double WidthInches, double HeightInches)
{
    public static readonly LabelSize FourBySix = new(4, 6);
    public static readonly LabelSize FourByEight = new(4, 8);

    /// <summary>
    /// The size Piyovi encodes in a label's document type: <c>carrier_label_46</c> is
    /// 4x6 inches, <c>carrier_label_48</c> 4x8. Anything else is taken as 4x6, the
    /// commonest shipping label.
    /// </summary>
    public static LabelSize ForPiyoviType(string? documentType)
    {
        Match match = Regex.Match(documentType ?? "", @"_(\d)(\d)$");

        return match.Success
            ? new LabelSize(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value))
            : FourBySix;
    }
}

/// <summary>
/// ZPL to PDF, entirely in process.
/// </summary>
/// <remarks>
/// Deliberately not the Labelary web service, the usual answer to this: a shipping
/// label carries a customer's name and address, and sending it to a third party to be
/// drawn is not something to do by default.
/// <para>
/// Each label is rasterised at 8 dots per millimetre - 203 dpi, the density the ZPL
/// was written for - so every barcode bar lands where the label printer would put it,
/// then placed on a page of the label's physical size.
/// </para>
/// </remarks>
public sealed class ZplLabelRenderer : IZplLabelRenderer
{
    private const int DotsPerMm = 8;
    private const double MmPerInch = 25.4;
    private const float PointsPerInch = 72f;

    public byte[] RenderPdf(byte[] zpl, LabelSize size)
    {
        ArgumentNullException.ThrowIfNull(zpl);

        string text = Encoding.UTF8.GetString(zpl);

        PrinterStorage storage = new();
        AnalyzeInfo analysis = new ZplAnalyzer(storage).Analyze(text);
        ZplElementDrawer drawer = new(storage);

        double widthMm = size.WidthInches * MmPerInch;
        double heightMm = size.HeightInches * MmPerInch;

        LabelInfo[] labels = analysis.LabelInfos
            .Where(l => l.ZplElements is { Length: > 0 })
            .ToArray();

        if (labels.Length == 0)
        {
            throw new PiyoviException(
                "The label contained nothing that could be drawn"
                + (analysis.Errors is { Length: > 0 } errors ? $": {string.Join("; ", errors)}" : "."));
        }

        using MemoryStream output = new();

        using (SKDocument pdf = SKDocument.CreatePdf(output))
        {
            float pageWidth = (float)size.WidthInches * PointsPerInch;
            float pageHeight = (float)size.HeightInches * PointsPerInch;

            foreach (LabelInfo label in labels)
            {
                byte[] png = drawer.Draw(label.ZplElements, widthMm, heightMm, DotsPerMm);

                using SKBitmap bitmap = SKBitmap.Decode(png)
                    ?? throw new PiyoviException("A label rendered to an image that could not be read.");

                SKCanvas page = pdf.BeginPage(pageWidth, pageHeight);
                page.Clear(SKColors.White);

                using SKImage image = SKImage.FromBitmap(bitmap);
                page.DrawImage(image, new SKRect(0, 0, pageWidth, pageHeight),
                    new SKSamplingOptions(SKFilterMode.Nearest));

                pdf.EndPage();
            }

            pdf.Close();
        }

        return output.ToArray();
    }
}
