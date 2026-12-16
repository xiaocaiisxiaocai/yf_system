using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Tests;

/// <summary>Chinese text in drawings of every AutoCAD generation must survive the conversion to the DXF the viewer draws.</summary>
public sealed class DwgTextEncodingTests
{
    [Theory]
    [InlineData(ACadVersion.AC1015, "ANSI_936")]
    [InlineData(ACadVersion.AC1018, "ANSI_936")]
    [InlineData(ACadVersion.AC1018, "ANSI_950")]
    [InlineData(ACadVersion.AC1021, "ANSI_1252")]
    [InlineData(ACadVersion.AC1024, "ANSI_936")]
    [InlineData(ACadVersion.AC1027, "ANSI_950")]
    [InlineData(ACadVersion.AC1032, "ANSI_1252")]
    public void ChineseTextIsKept(ACadVersion version, string codePage)
    {
        var directory = Path.Combine(Path.GetTempPath(), "yf-dwg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var drawing = new CadDocument(version);
            drawing.Header.CodePage = codePage;
            drawing.Entities.Add(new TextEntity { Value = "AGV平板總圖", Height = 5 });
            drawing.Entities.Add(new MText { Value = "载具名称：放板机", Height = 3 });
            var dwg = Path.Combine(directory, "a.dwg");
            using (var stream = File.Create(dwg))
            using (var writer = new DwgWriter(stream, drawing)) writer.Write();
            var dxf = Path.Combine(directory, "a.dxf");
            SpecPreviewConverter.For("a.dwg")!.Convert(dwg, dxf);
            var text = File.ReadAllText(dxf, System.Text.Encoding.UTF8);
            Assert.Contains("平板", text, StringComparison.Ordinal);
            Assert.Contains("放板机", text, StringComparison.Ordinal);
        }
        finally { Directory.Delete(directory, true); }
    }
}
