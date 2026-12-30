using System.Text.Json;
using Microsoft.Extensions.Logging;
using RemoteDesktop.Host.Capture;
using RemoteDesktop.Host.Service;
using RemoteDesktop.Host.Services;
using RemoteDesktop.Shared.Protocol;

namespace RemoteDesktop.Host.Printing;

/// <summary>
/// Host-side printing policy for one session.
///
/// <b>User context (why a helper process).</b> Printers, drivers and per-user network printer connections
/// belong to the signed-in user. The tray host already runs as that user, so it prints in-process
/// (<see cref="LocalPrinter"/>). The login-support agent runs as SYSTEM, where <c>EnumPrinters</c> would
/// miss the user's own printer connections and drivers would run in the wrong profile — so in agent mode
/// both the printer list and the job are delegated to a short-lived <c>LiteRemoteHost --list-printers /
/// --print-job</c> started as the console user (<see cref="SessionLauncher.RunAsConsoleUser"/>; nobody
/// signed in → "Masuk ke Windows dulu"). Results travel back through small JSON files in the private
/// print folder, because a CreateProcessAsUser child has no convenient stdout.
///
/// <b>Print folder.</b> <c>&lt;profile&gt;\AppData\Local\LiteRemote\print</c> of the console user (readable
/// by both the user helper and the SYSTEM agent, invisible in Downloads). Documents are deleted after the
/// job; leftovers older than a day are swept before each job.
/// </summary>
public sealed class HostPrintService
{
    public const string NoUserMessage = "Belum ada pengguna yang masuk di PC host — masuk ke Windows dulu.";
    private static readonly TimeSpan HelperTimeout = TimeSpan.FromMinutes(10);

    private readonly ILogger _log;
    private readonly HostFileService _files;

    public HostPrintService(ILogger log, HostFileService files) { _log = log; _files = files; }

    private static bool AgentMode => DesktopFollow.Enabled;

    /// <summary>Private folder for print documents, or null when nobody is signed in.</summary>
    public string? PrintDirectory()
    {
        var u = _files.ResolveUser();
        if (u is null) return null;
        string dir = Path.Combine(u.Profile, "AppData", "Local", "LiteRemote", "print");
        if (!HostFileService.IsSafeWriteDir(dir)) { _log.LogWarning("Print folder {Dir} is redirected; refusing.", dir); return null; }
        try { Directory.CreateDirectory(dir); } catch (Exception ex) { _log.LogWarning(ex, "Cannot create print folder."); return null; }
        if (!HostFileService.IsSafeWriteDir(dir)) return null;   // re-check after create (race)
        Sweep(dir);
        return dir;
    }

    private static void Sweep(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                try { if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) == 0 && File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-1)) File.Delete(f); } catch { }
        }
        catch { }
    }

    public async Task<(bool Ok, string Error, List<PrinterEntry> Printers)> ListAsync()
    {
        if (!AgentMode)
        {
            try { return (true, "", await Task.Run(LocalPrinter.ListPrinters).ConfigureAwait(false)); }
            catch (Exception ex) { return (false, ex.Message, new()); }
        }
        return await Task.Run(() =>
        {
            string? dir = PrintDirectory();
            if (dir is null) return (false, NoUserMessage, new List<PrinterEntry>());
            string outFile = Path.Combine(dir, $"printers-{Guid.NewGuid():N}.json");
            try
            {
                int? code = SessionLauncher.RunAsConsoleUser($"--list-printers \"{outFile}\"", TimeSpan.FromSeconds(60), out var err);
                if (code is null)
                    return (false, err == "no-user" ? NoUserMessage : "Gagal menjalankan pembantu cetak: " + err, new List<PrinterEntry>());
                if (code != 0 || !File.Exists(outFile)) return (false, "Daftar printer tidak bisa dibaca.", new List<PrinterEntry>());
                var list = JsonSerializer.Deserialize<List<PrinterEntry>>(File.ReadAllText(outFile)) ?? new();
                return (true, "", list.Take(PrintProtocol.MaxPrinters).ToList());
            }
            catch (Exception ex) { return (false, ex.Message, new List<PrinterEntry>()); }
            finally { try { File.Delete(outFile); } catch { } }
        }).ConfigureAwait(false);
    }

    /// <summary>Print a received document, then delete it. Never throws.</summary>
    public async Task<(bool Ok, string Message)> PrintAsync(PrintOptions o)
    {
        try
        {
            if (!AgentMode) return await Task.Run(() => LocalPrinter.Print(o)).ConfigureAwait(false);
            return await Task.Run(() => PrintViaHelper(o)).ConfigureAwait(false);
        }
        finally
        {
            // Shell-verb handlers may still hold the file for a moment.
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 10; i++)
                {
                    try { if (!File.Exists(o.File)) return; File.Delete(o.File); return; } catch { }
                    await Task.Delay(30_000).ConfigureAwait(false);
                }
            });
        }
    }

    private (bool, string) PrintViaHelper(PrintOptions o)
    {
        string dir = Path.GetDirectoryName(o.File)!;
        string job = Path.Combine(dir, $"job-{Guid.NewGuid():N}.json");
        string result = job + ".result.json";
        try
        {
            File.WriteAllText(job, JsonSerializer.Serialize(o));
            int? code = SessionLauncher.RunAsConsoleUser($"--print-job \"{job}\"", HelperTimeout, out var err);
            if (code is null)
                return (false, err == "no-user" ? NoUserMessage : "Gagal menjalankan pembantu cetak: " + err);
            if (File.Exists(result))
            {
                var r = JsonSerializer.Deserialize<HelperResult>(File.ReadAllText(result));
                if (r != null) return (r.Ok, r.Message);
            }
            return (code == 0, code == 0 ? $"Terkirim ke printer {o.Printer}." : $"Pembantu cetak gagal (kode {code}).");
        }
        catch (Exception ex) { return (false, ex.Message); }
        finally
        {
            try { File.Delete(job); } catch { }
            try { File.Delete(result); } catch { }
        }
    }

    public sealed record HelperResult(bool Ok, string Message);
}

/// <summary>
/// Command-line entry points of the print helper (also handy for manual tests):
/// <code>
///   LiteRemoteHost --list-printers [out.json]                         printers as JSON (stdout or file)
///   LiteRemoteHost --print-job job.json                               job written by HostPrintService; result → job.json.result.json
///   LiteRemoteHost --print &lt;file&gt; &lt;printer&gt; [copies] [color] [duplex] [paper] [outfile]
/// </code>
/// Exit code 0 = success.
/// </summary>
public static class PrintHelperCli
{
    public static int ListPrinters(string? outFile)
    {
        try
        {
            string json = JsonSerializer.Serialize(LocalPrinter.ListPrinters(), new JsonSerializerOptions { WriteIndented = outFile is null });
            if (outFile is null) Console.WriteLine(json);
            else File.WriteAllText(outFile, json);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    public static int PrintJob(string jobFile)
    {
        string resultFile = jobFile + ".result.json";
        (bool Ok, string Message) r;
        try
        {
            var o = JsonSerializer.Deserialize<PrintOptions>(File.ReadAllText(jobFile)) ?? throw new InvalidDataException("Job kosong.");
            r = LocalPrinter.Print(o);
        }
        catch (Exception ex) { r = (false, ex.Message); }
        try { File.WriteAllText(resultFile, JsonSerializer.Serialize(new HostPrintService.HelperResult(r.Ok, r.Message))); } catch { }
        return r.Ok ? 0 : 1;
    }

    public static int Print(string[] a)
    {
        // a = file printer [copies] [color] [duplex] [paper] [outfile]
        if (a.Length < 2) { Console.Error.WriteLine("usage: --print <file> <printer> [copies] [color] [duplex] [paper] [outfile]"); return 2; }
        int copies = a.Length > 2 && int.TryParse(a[2], out var c) ? c : 1;
        bool color = a.Length > 3 && ParseBool(a[3]);
        bool duplex = a.Length > 4 && ParseBool(a[4]);
        string paper = a.Length > 5 ? a[5] : "";
        string? outFile = a.Length > 6 ? Path.GetFullPath(a[6]) : null;
        var r = LocalPrinter.Print(new PrintOptions(Path.GetFullPath(a[0]), a[1], copies, color, duplex, paper, outFile));
        Console.WriteLine((r.Ok ? "OK: " : "ERROR: ") + r.Message);
        return r.Ok ? 0 : 1;
    }

    private static bool ParseBool(string s) => s is "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase)
        || s.Equals("color", StringComparison.OrdinalIgnoreCase) || s.Equals("duplex", StringComparison.OrdinalIgnoreCase);
}
