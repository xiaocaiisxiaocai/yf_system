using ACadSharp.IO;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Server-side conversion for a format the browser cannot render (2026-12-15): AutoCAD .dwg → ASCII .dxf with ACadSharp (MIT)
/// for the drawing viewer, in process; no external program is installed or started. (Legacy .doc is not converted here:
/// IPMS's own preview service makes the PDF, see <see cref="OutsourceFunctionSpecService"/>.)
/// </summary>
internal static class SpecPreviewConverter
{
    internal sealed record Conversion(string Suffix, string Extension, string ContentType, Action<string, string> Convert);

    private static readonly Dictionary<string, Conversion> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        // The number is the conversion's version: 2 writes UTF-8 DXF (version 1 lost Chinese text in R2000/R2004 drawings), so the
        // previews made before that are never served again and are made anew on the next open.
        [".dwg"] = new(".preview2.dxf", ".dxf", "application/dxf", ConvertDwg),
    };

    /// <summary>The derived files that may sit next to a cached original.</summary>
    internal static IEnumerable<string> Suffixes =>
        ByExtension.Values.Select(x => x.Suffix).Append(ModelMeshService.SidecarSuffix).Append(".preview.dxf" /* version 1 */);

    internal static Conversion? For(string fileName) => ByExtension.GetValueOrDefault(Path.GetExtension(fileName));

    static SpecPreviewConverter() =>
        // ACadSharp reads text in the drawing's own legacy code page (Big5, GBK, …).
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

    private static void ConvertDwg(string source, string target)
    {
        ACadSharp.CadDocument drawing;
        using (var reader = new DwgReader(source)) drawing = reader.Read();
        // A DXF of an older release is written in the drawing's own code page, which the viewer reads as UTF-8: Chinese text
        // turned into "?" for R2000/R2004 drawings. R2007+ DXF is UTF-8, so write every drawing as that.
        if (drawing.Header.Version < ACadSharp.ACadVersion.AC1021) drawing.Header.Version = ACadSharp.ACadVersion.AC1032;
        using var writer = new DxfWriter(target, drawing, false);
        writer.Write();
    }
}
