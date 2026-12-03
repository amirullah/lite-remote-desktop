using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace RemoteDesktop.Shared.Protocol;

/// <summary>
/// Print on the host (message types 60..63, feature bit <see cref="ProtocolInfo.FeaturePrint"/>). Binary,
/// little-endian, strings <c>u16 byteLength + UTF-8</c> — same conventions as <see cref="FileTransferCodec"/>.
///
/// Flow (always viewer-initiated; ids are allocated by the viewer from the file-transfer id space):
/// <code>
///   PrinterListRequest(reqId)                 →
///                                             ←  PrinterListResponse(reqId, ok, error, printers…)
///   PrintRequest(jobId, printer, copies, …)   →     host validates (printer enumerated, copies 1..99…)
///                                             ←  PrintResult(jobId, Ready)   — or Final(ok=false, reason)
///   FileOffer/Chunk/Done with id = jobId      →     (normal file-transfer flow, file lands in a private
///                                                    print folder instead of Downloads)
///                                             ←  PrintResult(jobId, Final, ok, message)
/// </code>
/// </summary>
public static class PrintProtocol
{
    public const int MinCopies = 1;
    public const int MaxCopies = 99;
    public const int MaxPrinters = 256;
    public const int MaxStringBytes = 1024;
    /// <summary>Largest document accepted for printing.</summary>
    public const long MaxPrintFileSize = 512L * 1024 * 1024;

    /// <summary>Paper sizes a viewer may request ("" = printer default).</summary>
    public static readonly IReadOnlyList<string> Papers = new[] { "", "A4", "Letter", "Legal", "A5", "A3" };

    public static bool IsPrintMessage(MessageType t) => (byte)t >= 60 && (byte)t <= 63;

    /// <summary>Strict validation of an inbound request against the host's enumerated printers.
    /// Returns an Indonesian error, or null when the request is acceptable.</summary>
    public static string? Validate(PrintJobRequest r, IEnumerable<PrinterEntry> printers)
    {
        if (r.Copies < MinCopies || r.Copies > MaxCopies) return $"Jumlah salinan harus {MinCopies}–{MaxCopies}.";
        if (!Papers.Contains(r.Paper)) return "Ukuran kertas tidak dikenal.";
        if (string.IsNullOrWhiteSpace(r.Printer)) return "Printer belum dipilih.";
        if (!printers.Any(p => string.Equals(p.Name, r.Printer, StringComparison.Ordinal)))
            return $"Printer \"{r.Printer}\" tidak ditemukan di PC.";
        if (string.IsNullOrWhiteSpace(r.FileName)) return "Nama file kosong.";
        return null;
    }
}

public sealed record PrinterEntry(string Name, bool IsDefault, bool SupportsColor, bool SupportsDuplex);
public sealed record PrinterListRequest(uint RequestId);
public sealed record PrinterListResponse(uint RequestId, bool Ok, string Error, IReadOnlyList<PrinterEntry> Printers);

/// <param name="JobId">Also the file-transfer id the viewer will upload the document with.</param>
/// <param name="Paper">One of <see cref="PrintProtocol.Papers"/>; "" = printer default.</param>
public sealed record PrintJobRequest(uint JobId, string Printer, int Copies, bool Color, bool Duplex, string Paper, string FileName);

public enum PrintStage : byte { Ready = 0, Final = 1 }
public sealed record PrintJobResult(uint JobId, PrintStage Stage, bool Ok, string Message);

public static class PrintCodec
{
    public static Message ListRequest(PrinterListRequest r) => Build(MessageType.PrinterListRequest, w => w.U32(r.RequestId));

    public static Message ListResponse(PrinterListResponse r) => Build(MessageType.PrinterListResponse, w =>
    {
        w.U32(r.RequestId); w.Bool(r.Ok); w.Str(r.Error);
        int n = Math.Min(r.Printers.Count, PrintProtocol.MaxPrinters);
        w.U16((ushort)n);
        for (int i = 0; i < n; i++)
        {
            var p = r.Printers[i];
            w.Str(p.Name); w.Bool(p.IsDefault); w.Bool(p.SupportsColor); w.Bool(p.SupportsDuplex);
        }
    });

    public static Message Request(PrintJobRequest r) => Build(MessageType.PrintRequest, w =>
    {
        w.U32(r.JobId); w.Str(r.Printer); w.U16((ushort)Math.Clamp(r.Copies, 0, ushort.MaxValue));
        w.Bool(r.Color); w.Bool(r.Duplex); w.Str(r.Paper); w.Str(r.FileName);
    });

    public static Message Result(PrintJobResult r) => Build(MessageType.PrintResult, w =>
    {
        w.U32(r.JobId); w.U8((byte)r.Stage); w.Bool(r.Ok); w.Str(r.Message);
    });

    public static PrinterListRequest ReadListRequest(ReadOnlySpan<byte> p) { var r = new Reader(p); var x = new PrinterListRequest(r.U32()); r.End(); return x; }

    public static PrinterListResponse ReadListResponse(ReadOnlySpan<byte> p)
    {
        var r = new Reader(p);
        uint id = r.U32(); bool ok = r.Bool(); string err = r.Str();
        int n = r.U16();
        if (n > PrintProtocol.MaxPrinters) throw new InvalidDataException($"Bad printer count {n}.");
        var list = new List<PrinterEntry>(n);
        for (int i = 0; i < n; i++) list.Add(new PrinterEntry(r.Str(), r.Bool(), r.Bool(), r.Bool()));
        r.End();
        return new PrinterListResponse(id, ok, err, list);
    }

    public static PrintJobRequest ReadRequest(ReadOnlySpan<byte> p)
    {
        var r = new Reader(p);
        var x = new PrintJobRequest(r.U32(), r.Str(), r.U16(), r.Bool(), r.Bool(), r.Str(), r.Str());
        r.End();
        return x;
    }

    public static PrintJobResult ReadResult(ReadOnlySpan<byte> p)
    {
        var r = new Reader(p);
        uint id = r.U32();
        byte stage = r.U8();
        if (stage > (byte)PrintStage.Final) throw new InvalidDataException("Bad print stage.");
        var x = new PrintJobResult(id, (PrintStage)stage, r.Bool(), r.Str());
        r.End();
        return x;
    }

    // ---------------- helpers ----------------

    private sealed class Writer
    {
        public readonly MemoryStream Ms = new();
        private readonly byte[] _tmp = new byte[8];
        public void U8(byte v) => Ms.WriteByte(v);
        public void U16(ushort v) { BinaryPrimitives.WriteUInt16LittleEndian(_tmp, v); Ms.Write(_tmp, 0, 2); }
        public void U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(_tmp, v); Ms.Write(_tmp, 0, 4); }
        public void Bool(bool v) => Ms.WriteByte(v ? (byte)1 : (byte)0);
        public void Str(string? s)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            int len = b.Length;
            if (len > PrintProtocol.MaxStringBytes)
            {
                // Cut on a UTF-8 boundary so the receiver never sees a broken character.
                len = PrintProtocol.MaxStringBytes;
                while (len > 0 && (b[len] & 0xC0) == 0x80) len--;
            }
            U16((ushort)len);
            Ms.Write(b, 0, len);
        }
    }

    private static Message Build(MessageType type, Action<Writer> body)
    {
        var w = new Writer();
        body(w);
        return new Message(type, w.Ms.ToArray());
    }

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _p;
        private int _pos;
        public Reader(ReadOnlySpan<byte> p) { _p = p; _pos = 0; }

        private ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0 || n > _p.Length - _pos) throw new InvalidDataException("Print payload truncated.");
            var s = _p.Slice(_pos, n);
            _pos += n;
            return s;
        }
        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public bool Bool()
        {
            byte b = Take(1)[0];
            if (b > 1) throw new InvalidDataException("Bad boolean.");
            return b == 1;
        }
        public string Str()
        {
            int len = U16();
            if (len > PrintProtocol.MaxStringBytes) throw new InvalidDataException("String too long.");
            var s = Encoding.UTF8.GetString(Take(len));
            if (s.IndexOf('\0') >= 0) throw new InvalidDataException("NUL in string.");
            return s;
        }
        /// <summary>Trailing garbage = malformed (strict).</summary>
        public void End() { if (_pos != _p.Length) throw new InvalidDataException("Trailing bytes in print payload."); }
    }
}
