using System.Text;

namespace RemoteDesktop.Host.Services;

/// <summary>
/// Human-readable history of who connected, when and from where (plus failed and blocked logins).
/// Each host instance writes its own file — the SYSTEM login daemon in <c>%ProgramData%\LiteRemote</c>,
/// the tray host in the user's <c>%LocalAppData%\LiteRemote</c> — so neither is ever locked out of a
/// file the other created. The tray's "Riwayat koneksi" shows both merged. Capped at ~1 MB each.
/// </summary>
internal static class ConnectionLog
{
    private static readonly object Lock = new();
    private const long MaxBytes = 1_000_000;

    public static string SystemFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LiteRemote", "connections.log");
    public static string UserFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteRemote", "connections.log");

    private static readonly bool IsSystem = System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem;
    public static string FilePath => IsSystem ? SystemFilePath : UserFilePath;

    /// <summary>Both logs merged by time (the timestamp prefix sorts), newest last.</summary>
    public static List<string> ReadAll()
    {
        var lines = new List<string>();
        foreach (var f in new[] { SystemFilePath + ".old", SystemFilePath, UserFilePath + ".old", UserFilePath }.Distinct())
        {
            try { if (File.Exists(f)) lines.AddRange(File.ReadAllLines(f, Encoding.UTF8).Where(l => l.Length > 0)); } catch { }
        }
        return lines.OrderBy(l => l.Length >= 19 ? l[..19] : l, StringComparer.Ordinal).ToList();
    }

    public static void Write(string what, string remote, string detail = "")
    {
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    try { File.Copy(FilePath, FilePath + ".old", overwrite: true); File.Delete(FilePath); } catch { }
                }
                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {what,-8}  {DescribeRemote(remote),-28}  {detail}".TrimEnd();
                File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch { /* logging must never break a session (e.g. file owned by the other host instance) */ }
    }

    /// <summary>"relay/…" → "lewat relay (ID)"; "1.2.3.4:5678" → "1.2.3.4".</summary>
    private static string DescribeRemote(string remote)
    {
        if (remote.StartsWith("relay/", StringComparison.Ordinal)) return "lewat relay (ID)";
        int i = remote.LastIndexOf(':');
        return i > 0 && !remote.EndsWith(']') ? remote[..i].Trim('[', ']') : remote;
    }

    public static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} j {t.Minutes} mnt" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} mnt {t.Seconds} dtk" : $"{t.Seconds} dtk";
}
