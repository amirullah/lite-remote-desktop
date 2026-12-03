using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace RemoteDesktop.Shared.Protocol;

/// <summary>
/// Wire constants for two-way file transfer (message types 50..59). All messages are binary,
/// little-endian, strings are <c>u16 byteLength + UTF-8</c>.
///
/// Flow (sender → receiver, either direction):
/// <code>
///   FileOffer(id,size,name)  →
///                            ←  FileAnswer(id,accept,reason)
///   FileChunk(id,offset,data) …  (bulk lane, ≤ Window un-acked bytes in flight)
///                            ←  FileAck(id,received)       (every AckEvery bytes + at the end)
///   FileDone(id,sha256)      →
///                            ←  FileResult(id,ok,message)  (after SHA-256 verify + rename)
///   FileCancel(id,reason)    ↔  either side, any time
/// </code>
/// Download (host → viewer) is initiated by the viewer: <c>FileDownloadRequest(id,path)</c>; the host
/// then runs the flow above as the sender with the viewer-chosen id. All ids are allocated by the
/// viewer, so the two directions never collide. Browsing: <c>FileListRequest(reqId,path)</c> →
/// <c>FileListResponse</c>.
/// </summary>
public static class FileTransferProtocol
{
    /// <summary>Bytes per <see cref="MessageType.FileChunk"/> payload (data part).</summary>
    public const int ChunkSize = 128 * 1024;
    /// <summary>Max un-acknowledged bytes a sender keeps in flight.</summary>
    public const long WindowBytes = 4L * 1024 * 1024;
    /// <summary>Receiver acknowledges at least this often.</summary>
    public const long AckEvery = 512L * 1024;
    /// <summary>Largest file accepted in either direction.</summary>
    public const long MaxFileSize = 4L * 1024 * 1024 * 1024;
    /// <summary>Concurrent incoming transfers per session.</summary>
    public const int MaxConcurrentIncoming = 8;
    /// <summary>Directory listing cap (entries) so a huge folder can't produce a giant frame.</summary>
    public const int MaxListEntries = 5000;
    public const int MaxStringBytes = 4096;
}

public sealed record FileOffer(uint Id, long Size, string Name);
public sealed record FileAnswer(uint Id, bool Accept, string Reason);
public sealed record FileAck(uint Id, long Received);
public sealed record FileDone(uint Id, byte[] Sha256);
public sealed record FileCancel(uint Id, string Reason);
public sealed record FileResult(uint Id, bool Ok, string Message);
public sealed record FileListRequest(uint RequestId, string Path);
public sealed record FileDownloadRequest(uint Id, string Path);
public sealed record FileListEntry(string Name, string Path, bool IsDirectory, long Size, long ModifiedUnixSeconds);
public sealed record FileListResponse(uint RequestId, bool Ok, string Error, string Path, string Parent,
    IReadOnlyList<FileListEntry> Entries);

public static class FileTransferCodec
{
    // ---------------- encode ----------------

    public static Message Offer(FileOffer o) => Build(MessageType.FileOffer, w => { w.U32(o.Id); w.I64(o.Size); w.Str(o.Name); });
    public static Message Answer(FileAnswer a) => Build(MessageType.FileAnswer, w => { w.U32(a.Id); w.Bool(a.Accept); w.Str(a.Reason); });
    public static Message Ack(FileAck a) => Build(MessageType.FileAck, w => { w.U32(a.Id); w.I64(a.Received); });
    public static Message Done(FileDone d) => Build(MessageType.FileDone, w => { w.U32(d.Id); w.Bytes(d.Sha256); });
    public static Message Cancel(FileCancel c) => Build(MessageType.FileCancel, w => { w.U32(c.Id); w.Str(c.Reason); });
    public static Message Result(FileResult r) => Build(MessageType.FileResult, w => { w.U32(r.Id); w.Bool(r.Ok); w.Str(r.Message); });
    public static Message ListRequest(FileListRequest r) => Build(MessageType.FileListRequest, w => { w.U32(r.RequestId); w.Str(r.Path); });
    public static Message DownloadRequest(FileDownloadRequest r) => Build(MessageType.FileDownloadRequest, w => { w.U32(r.Id); w.Str(r.Path); });

    public static Message ListResponse(FileListResponse r) => Build(MessageType.FileListResponse, w =>
    {
        w.U32(r.RequestId); w.Bool(r.Ok); w.Str(r.Error); w.Str(r.Path); w.Str(r.Parent);
        int n = Math.Min(r.Entries.Count, FileTransferProtocol.MaxListEntries);
        w.I32(n);
        for (int i = 0; i < n; i++)
        {
            var e = r.Entries[i];
            w.Str(e.Name); w.Str(e.Path); w.Bool(e.IsDirectory); w.I64(e.Size); w.I64(e.ModifiedUnixSeconds);
        }
    });

    /// <summary>Chunk header: id(4) + offset(8) + data. The payload buffer is owned by the message.</summary>
    public static Message Chunk(uint id, long offset, ReadOnlySpan<byte> data)
    {
        var buf = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, id);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(4), offset);
        data.CopyTo(buf.AsSpan(12));
        return new Message(MessageType.FileChunk, buf);
    }

    // ---------------- decode (untrusted input: every read is bounds-checked) ----------------

    public static FileOffer ReadOffer(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileOffer(r.U32(), r.I64(), r.Str()); }
    public static FileAnswer ReadAnswer(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileAnswer(r.U32(), r.Bool(), r.Str()); }
    public static FileAck ReadAck(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileAck(r.U32(), r.I64()); }
    public static FileDone ReadDone(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileDone(r.U32(), r.Bytes(32)); }
    public static FileCancel ReadCancel(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileCancel(r.U32(), r.Str()); }
    public static FileResult ReadResult(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileResult(r.U32(), r.Bool(), r.Str()); }
    public static FileListRequest ReadListRequest(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileListRequest(r.U32(), r.Str()); }
    public static FileDownloadRequest ReadDownloadRequest(ReadOnlySpan<byte> p) { var r = new Reader(p); return new FileDownloadRequest(r.U32(), r.Str()); }

    public static FileListResponse ReadListResponse(ReadOnlySpan<byte> p)
    {
        var r = new Reader(p);
        uint id = r.U32(); bool ok = r.Bool(); string err = r.Str(), path = r.Str(), parent = r.Str();
        int n = r.I32();
        if (n < 0 || n > FileTransferProtocol.MaxListEntries) throw new InvalidDataException($"Bad entry count {n}.");
        var list = new List<FileListEntry>(n);
        for (int i = 0; i < n; i++)
            list.Add(new FileListEntry(r.Str(), r.Str(), r.Bool(), r.I64(), r.I64()));
        return new FileListResponse(id, ok, err, path, parent, list);
    }

    public static (uint Id, long Offset, ReadOnlyMemory<byte> Data) ReadChunk(ReadOnlyMemory<byte> p)
    {
        if (p.Length < 12) throw new InvalidDataException("File chunk too short.");
        var s = p.Span;
        return (BinaryPrimitives.ReadUInt32LittleEndian(s), BinaryPrimitives.ReadInt64LittleEndian(s[4..]), p[12..]);
    }

    // ---------------- helpers ----------------

    private sealed class Writer
    {
        public readonly MemoryStream Ms = new();
        private readonly byte[] _tmp = new byte[8];
        public void U32(uint v) { BinaryPrimitives.WriteUInt32LittleEndian(_tmp, v); Ms.Write(_tmp, 0, 4); }
        public void I32(int v) { BinaryPrimitives.WriteInt32LittleEndian(_tmp, v); Ms.Write(_tmp, 0, 4); }
        public void I64(long v) { BinaryPrimitives.WriteInt64LittleEndian(_tmp, v); Ms.Write(_tmp, 0, 8); }
        public void Bool(bool v) => Ms.WriteByte(v ? (byte)1 : (byte)0);
        public void Bytes(byte[] b) => Ms.Write(b, 0, b.Length);
        public void Str(string? s)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            int len = Math.Min(b.Length, FileTransferProtocol.MaxStringBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(_tmp, (ushort)len); Ms.Write(_tmp, 0, 2);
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
            if (n < 0 || n > _p.Length - _pos) throw new InvalidDataException("File-transfer payload truncated.");
            var s = _p.Slice(_pos, n);
            _pos += n;
            return s;
        }
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        public bool Bool() => Take(1)[0] != 0;
        public byte[] Bytes(int n) => Take(n).ToArray();
        public string Str()
        {
            int len = BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
            if (len > FileTransferProtocol.MaxStringBytes) throw new InvalidDataException("String too long.");
            return Encoding.UTF8.GetString(Take(len));
        }
    }
}

/// <summary>
/// Turns a peer-supplied file name into a safe leaf name: strips any directory part (both separators),
/// removes control/invalid characters, trailing dots/spaces, defuses Windows reserved device names and
/// "."/"..", and caps the length while keeping the extension. Never returns an empty string.
/// </summary>
public static class FileNameSanitizer
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };
    private const string Invalid = "<>:\"/\\|?*";
    public const int MaxLength = 180;

    public static string Sanitize(string? name)
    {
        string s = name ?? "";
        int cut = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        if (cut >= 0) s = s[(cut + 1)..];

        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c < 32 || c == 127 || Invalid.IndexOf(c) >= 0) sb.Append('_');
            else sb.Append(c);
        }
        s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length == 0 || s.All(ch => ch == '.' || ch == '_')) return "file";

        string stem = s.Split('.')[0].TrimEnd(' ');
        if (Reserved.Contains(stem)) s = "_" + s;

        if (s.Length > MaxLength)
        {
            string ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            s = s[..(MaxLength - ext.Length)].TrimEnd('.', ' ') + ext;
        }
        return s;
    }

    /// <summary>"name.ext" → first free of "name.ext", "name (1).ext", "name (2).ext", … in <paramref name="dir"/>.</summary>
    public static string UniquePath(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int i = 1; i < 10_000; i++)
        {
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
        return Path.Combine(dir, $"{stem} ({Guid.NewGuid():N}){ext}");
    }
}
