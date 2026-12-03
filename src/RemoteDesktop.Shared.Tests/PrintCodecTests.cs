using System.IO;
using RemoteDesktop.Shared.Protocol;
using Xunit;

namespace RemoteDesktop.Shared.Tests;

public class PrintCodecTests
{
    private static readonly PrinterEntry[] Printers =
    {
        new("EPSON L3110 Series", true, true, false),
        new("Microsoft Print to PDF", false, true, false),
    };

    [Fact]
    public void ListRequest_RoundTrips()
    {
        var m = PrintCodec.ListRequest(new PrinterListRequest(42));
        Assert.Equal(MessageType.PrinterListRequest, m.Type);
        Assert.Equal(42u, PrintCodec.ReadListRequest(m.Span).RequestId);
    }

    [Fact]
    public void ListResponse_RoundTrips()
    {
        var m = PrintCodec.ListResponse(new PrinterListResponse(7, true, "", Printers));
        var r = PrintCodec.ReadListResponse(m.Span);
        Assert.Equal(7u, r.RequestId);
        Assert.True(r.Ok);
        Assert.Equal(Printers, r.Printers);
    }

    [Fact]
    public void Request_RoundTrips()
    {
        var req = new PrintJobRequest(99, "Microsoft Print to PDF", 3, true, true, "A4", "laporan ü.pdf");
        var m = PrintCodec.Request(req);
        Assert.Equal(MessageType.PrintRequest, m.Type);
        Assert.Equal(req, PrintCodec.ReadRequest(m.Span));
    }

    [Theory]
    [InlineData(PrintStage.Ready, true, "")]
    [InlineData(PrintStage.Final, false, "Printer tidak ditemukan")]
    public void Result_RoundTrips(PrintStage stage, bool ok, string msg)
    {
        var r = PrintCodec.ReadResult(PrintCodec.Result(new PrintJobResult(5, stage, ok, msg)).Span);
        Assert.Equal(new PrintJobResult(5, stage, ok, msg), r);
    }

    [Fact]
    public void Truncated_Or_Trailing_Payload_Is_Rejected()
    {
        var bytes = PrintCodec.Request(new PrintJobRequest(1, "P", 1, false, false, "", "a.pdf")).Span.ToArray();
        Assert.Throws<InvalidDataException>(() => PrintCodec.ReadRequest(bytes.AsSpan(0, bytes.Length - 1)));
        var longer = bytes.Concat(new byte[] { 0 }).ToArray();
        Assert.Throws<InvalidDataException>(() => PrintCodec.ReadRequest(longer));
    }

    [Fact]
    public void Bad_Stage_And_Bad_Bool_Are_Rejected()
    {
        var bytes = PrintCodec.Result(new PrintJobResult(1, PrintStage.Final, true, "")).Span.ToArray();
        var badStage = (byte[])bytes.Clone(); badStage[4] = 7;
        Assert.Throws<InvalidDataException>(() => PrintCodec.ReadResult(badStage));
        var badBool = (byte[])bytes.Clone(); badBool[5] = 2;
        Assert.Throws<InvalidDataException>(() => PrintCodec.ReadResult(badBool));
    }

    [Fact]
    public void Oversized_Printer_Count_Is_Rejected()
    {
        // id(4) ok(1) err(u16 0) count(u16 = 1000)
        var p = new byte[] { 1, 0, 0, 0, 1, 0, 0, 0xE8, 0x03 };
        Assert.Throws<InvalidDataException>(() => PrintCodec.ReadListResponse(p));
    }

    [Fact]
    public void Long_Strings_Are_Capped_On_Encode()
    {
        var req = new PrintJobRequest(1, new string('é', 2000), 1, false, false, "", "x.pdf");
        var r = PrintCodec.ReadRequest(PrintCodec.Request(req).Span);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(r.Printer) <= PrintProtocol.MaxStringBytes);
        Assert.DoesNotContain('�', r.Printer);
    }

    [Theory]
    [InlineData("Microsoft Print to PDF", 1, "A4", true)]
    [InlineData("Microsoft Print to PDF", 99, "", true)]
    [InlineData("Microsoft Print to PDF", 0, "A4", false)]
    [InlineData("Microsoft Print to PDF", 100, "A4", false)]
    [InlineData("microsoft print to pdf", 1, "A4", false)]   // must match an enumerated name exactly
    [InlineData("\\\\server\\evil", 1, "A4", false)]
    [InlineData("", 1, "A4", false)]
    [InlineData("Microsoft Print to PDF", 1, "B0", false)]
    public void Validate_Is_Strict(string printer, int copies, string paper, bool valid)
    {
        var err = PrintProtocol.Validate(new PrintJobRequest(1, printer, copies, false, false, paper, "a.pdf"), Printers);
        Assert.Equal(valid, err is null);
    }

    [Fact]
    public void Feature_Bit_Is_Advertised_And_Range_Is_Recognised()
    {
        Assert.NotEqual(0, ProtocolInfo.LocalFeatures & ProtocolInfo.FeaturePrint);
        Assert.True(PrintProtocol.IsPrintMessage(MessageType.PrintResult));
        Assert.False(PrintProtocol.IsPrintMessage(MessageType.FileResult));
        Assert.False(PrintProtocol.IsPrintMessage(MessageType.Ping));
    }
}
