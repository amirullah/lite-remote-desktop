using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RemoteDesktop.Host.Capture;
using RemoteDesktop.Shared.Files;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Host.Services;

/// <summary>
/// Host-side policy for file transfer: where uploads land, and which host paths a viewer may browse and
/// download.
///
/// <b>Allowed roots (security choice).</b>
/// <list type="bullet">
///   <item>Always: the signed-in console user's profile folder tree, plus that user's Desktop / Documents /
///   Downloads known folders (in case they are redirected outside the profile, e.g. OneDrive or D:\).</item>
///   <item>Only when the host runs as the user (tray mode): every fixed drive root. The process then has
///   exactly the user's own rights, so Windows ACLs already limit it to what the user could read.</item>
///   <item>Never in SYSTEM agent mode (login-screen service): other drives are NOT offered, because a SYSTEM
///   process could otherwise read files the user has no access to. Only the user's profile tree is served.</item>
/// </list>
/// Every request is canonicalised (<see cref="Path.GetFullPath(string)"/>), must lie under a root, UNC /
/// device paths / alternate data streams are refused, and any symlink/junction on the way whose target
/// escapes the roots is rejected. Hidden and system entries are not listed.
/// </summary>
public sealed class HostFileService
{
    /// <summary>Raised when an upload completed (file name, full saved path). The tray shows a balloon.</summary>
    public static event Action<string, string>? FileReceived;

    public static void RaiseReceived(string name, string path)
    {
        try { FileReceived?.Invoke(name, path); } catch { }
    }

    private readonly ILogger _log;
    public HostFileService(ILogger log) => _log = log;

    public const string NoUserMessage = "Belum ada pengguna yang masuk di PC host — masuk ke Windows dulu.";

    public sealed record UserFolders(string Profile, string Desktop, string Documents, string Downloads, IReadOnlyList<string> Roots);

    // ---------------- user folder resolution ----------------

    private static readonly Guid FolderProfile = new("5E6C858F-0E22-4760-9AFE-EA3317B67173");
    private static readonly Guid FolderDesktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    private static readonly Guid FolderDocuments = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7");
    private static readonly Guid FolderDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>The console user's folders, or null when nobody is signed in (agent mode at the login screen).</summary>
    public UserFolders? ResolveUser()
    {
        IntPtr token = IntPtr.Zero;
        bool agent = DesktopFollow.Enabled;
        try
        {
            if (agent)
            {
                uint session = WTSGetActiveConsoleSessionId();
                if (session == 0xFFFFFFFF || !WTSQueryUserToken(session, out token) || token == IntPtr.Zero)
                    return null;
            }
            string? profile = KnownFolder(FolderProfile, token);
            if (string.IsNullOrEmpty(profile) || !Directory.Exists(profile)) return null;
            string desktop = KnownFolder(FolderDesktop, token) ?? Path.Combine(profile, "Desktop");
            string documents = KnownFolder(FolderDocuments, token) ?? Path.Combine(profile, "Documents");
            string downloads = KnownFolder(FolderDownloads, token) ?? Path.Combine(profile, "Downloads");

            var roots = new List<string> { profile, desktop, documents, downloads };
            if (!agent)
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    try { if (d.DriveType == DriveType.Fixed && d.IsReady) roots.Add(d.RootDirectory.FullName); } catch { }
                }
            }
            return new UserFolders(profile, desktop, documents, downloads,
                roots.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not resolve the signed-in user's folders.");
            return null;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private static string? KnownFolder(Guid id, IntPtr token)
    {
        if (SHGetKnownFolderPath(id, 0, token, out var p) != 0 || p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    // ---------------- uploads ----------------

    /// <summary>Uploads land in &lt;user Downloads&gt;\LiteRemote.</summary>
    public IncomingDecision ResolveUpload(FileOffer offer)
    {
        var u = ResolveUser();
        if (u is null) return IncomingDecision.Reject(NoUserMessage);
        var dir = Path.Combine(u.Downloads, "LiteRemote");
        if (!IsSafeWriteDir(dir)) return IncomingDecision.Reject("Folder unduhan tidak aman (tautan/junction atau folder sistem).");
        return IncomingDecision.Accept(dir);
    }

    /// <summary>
    /// The SYSTEM agent writes into folders the signed-in user controls. Refuse any folder whose path
    /// passes through a junction/symlink, or that lands in a protected system location, so a user can't
    /// redirect a SYSTEM write/delete into e.g. System32 (privilege escalation).
    /// </summary>
    public static bool IsSafeWriteDir(string dir)
    {
        try
        {
            string full = Path.GetFullPath(dir);
            foreach (var bad in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            })
            {
                if (bad.Length == 0) continue;
                var b = bad.TrimEnd('\\') + "\\";
                if (full.StartsWith(b, StringComparison.OrdinalIgnoreCase) || string.Equals(full.TrimEnd('\\'), bad.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            // Every existing component from the drive root down must be a real directory.
            for (var d = new DirectoryInfo(full); d != null; d = d.Parent)
                if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch { return false; }
    }

    // ---------------- browsing ----------------

    public FileListResponse List(FileListRequest req)
    {
        FileListResponse Error(string msg) => new(req.RequestId, false, msg, req.Path, "", Array.Empty<FileListEntry>());

        var u = ResolveUser();
        if (u is null) return Error(NoUserMessage);

        if (string.IsNullOrEmpty(req.Path))
        {
            var start = new List<FileListEntry>();
            void Add(string label, string path)
            {
                if (Directory.Exists(path) && !start.Any(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)))
                    start.Add(new FileListEntry(label, path, true, 0, 0));
            }
            Add("Desktop", u.Desktop);
            Add("Dokumen", u.Documents);
            Add("Unduhan", u.Downloads);
            Add("Folder pengguna", u.Profile);
            foreach (var r in u.Roots.Where(r => r.Length <= 3)) Add("Drive " + r, r);
            return new FileListResponse(req.RequestId, true, "", "", "", start);
        }

        if (!TryResolveSafe(req.Path, u, out var full, out var why)) return Error(why);
        if (!Directory.Exists(full)) return Error("Folder tidak ditemukan.");

        var entries = new List<FileListEntry>();
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                RecurseSubdirectories = false,
            };
            foreach (var fsi in new DirectoryInfo(full).EnumerateFileSystemInfos("*", opts))
            {
                if (entries.Count >= FileTransferProtocol.MaxListEntries) break;
                try
                {
                    if (fsi.LinkTarget != null && !LinkStaysInside(fsi, u)) continue;
                    bool dir = (fsi.Attributes & FileAttributes.Directory) != 0;
                    long size = dir ? 0 : ((FileInfo)fsi).Length;
                    long mtime = new DateTimeOffset(fsi.LastWriteTimeUtc).ToUnixTimeSeconds();
                    entries.Add(new FileListEntry(fsi.Name, fsi.FullName, dir, size, mtime));
                }
                catch { /* vanished / unreadable entry */ }
            }
        }
        catch (UnauthorizedAccessException) { return Error("Akses ke folder ini ditolak."); }
        catch (Exception ex) { return Error(ex.Message); }

        entries.Sort((a, b) => a.IsDirectory != b.IsDirectory
            ? (a.IsDirectory ? -1 : 1)
            : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));

        // Parent: the containing folder while still inside a root; "" (start list) at a root.
        string parent = "";
        if (!u.Roots.Any(r => string.Equals(r, full, StringComparison.OrdinalIgnoreCase)))
        {
            var p = Path.GetDirectoryName(full);
            if (p != null && UnderAnyRoot(Normalize(p), u)) parent = Normalize(p);
        }
        return new FileListResponse(req.RequestId, true, "", full, parent, entries);
    }

    // ---------------- downloads ----------------

    public FileStream? OpenForDownload(string path, out string error)
    {
        error = "";
        var u = ResolveUser();
        if (u is null) { error = NoUserMessage; return null; }
        if (!TryResolveSafe(path, u, out var full, out error)) return null;
        try
        {
            var fi = new FileInfo(full);
            if (!fi.Exists) { error = "File tidak ditemukan."; return null; }
            if ((fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) { error = "File sistem/tersembunyi tidak bisa diambil."; return null; }
            if (fi.Length > FileTransferProtocol.MaxFileSize) { error = "File terlalu besar (maks 4 GB)."; return null; }
            return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        }
        catch (UnauthorizedAccessException) { error = "Akses ke file ini ditolak."; return null; }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    // ---------------- path policy ----------------

    internal static string Normalize(string p)
    {
        var full = Path.GetFullPath(p);
        return full.Length > 3 ? Path.TrimEndingDirectorySeparator(full) : full;   // keep "C:\"
    }

    private static bool IsUnder(string full, string root)
    {
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = root.EndsWith('\\') ? root : root + "\\";
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool UnderAnyRoot(string full, UserFolders u) => u.Roots.Any(r => IsUnder(full, r));

    private static bool LinkStaysInside(FileSystemInfo fsi, UserFolders u)
    {
        try
        {
            var target = fsi.ResolveLinkTarget(returnFinalTarget: true);
            return target != null && UnderAnyRoot(Normalize(target.FullName), u);
        }
        catch { return false; }
    }

    /// <summary>Canonicalise a viewer-supplied path and prove it stays inside the allowed roots.</summary>
    private static bool TryResolveSafe(string path, UserFolders u, out string full, out string error)
    {
        full = ""; error = "Lokasi tidak diizinkan.";
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.IndexOf('\0') >= 0) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return false; // UNC / \\?\ device
        if (!Path.IsPathFullyQualified(path)) return false;
        if (path.IndexOf(':', 2) >= 0) return false;   // alternate data stream "file:stream"
        string f;
        try { f = Normalize(path); } catch { return false; }

        if (!UnderAnyRoot(f, u)) return false;
        full = f;

        // Walk from the target up to its root: any link on the way must resolve inside the roots.
        var root = u.Roots.Where(r => IsUnder(f, r)).OrderByDescending(r => r.Length).First();
        for (string? cur = f; cur != null && cur.Length > root.Length; cur = Path.GetDirectoryName(cur))
        {
            FileSystemInfo fsi = Directory.Exists(cur) ? new DirectoryInfo(cur) : new FileInfo(cur);
            if (!fsi.Exists) continue;
            if (fsi.LinkTarget != null && !LinkStaysInside(fsi, u)) return false;
        }
        return true;
    }

    // ---------------- interop ----------------

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
