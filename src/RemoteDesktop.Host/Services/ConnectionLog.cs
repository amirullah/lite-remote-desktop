using System.Text;

namespace RemoteDesktop.Host.Services;

/// <summary>
/// Human-readable history of who connected, when and from where (plus failed and blocked logins), in
/// <c>%ProgramData%\LiteRemote\connections.log</c> — shared by the tray host and the SYSTEM login
/// daemon, readable from the tray ("Riwayat koneksi"). Capped at ~1 MB (older half kept in .old).
/// </summary>
internal static class ConnectionLog
{
    private static readonly object Lock = new();
    private const long MaxBytes = 1_000_000;

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LiteRemote", "connections.log");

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
