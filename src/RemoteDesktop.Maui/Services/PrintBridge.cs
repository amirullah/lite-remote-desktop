using RemoteDesktop.Shared.Client;
using RemoteDesktop.Shared.Files;

namespace RemoteDesktop.Maui.Services;

/// <summary>
/// Gives the Android print service (and anything else headless) a <see cref="ViewerPrintClient"/>:
/// <list type="number">
///   <item>the live session of an open <c>SessionPage</c>, if any (never opens a second connection
///   to a PC the user is already controlling);</item>
///   <item>otherwise a background, video-less <see cref="ViewerAuxSession"/> to the most recently used
///   saved session that has a remembered password and does NOT need the campus VPN (bringing a VPN up
///   from a print dialog would need the VPN consent UI) — the first one that answers wins.</item>
/// </list>
/// The background connection is closed after <see cref="IdleTimeout"/> without use.
/// Note: the host allows one controller at a time, so a background print connection takes over from a
/// viewer that is controlling that PC from another device.
/// </summary>
public static class PrintBridge
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static ViewerPrintClient? _active;
    private static string _activeName = "";
    private static ViewerAuxSession? _bg;
    private static string _bgName = "";
    private static CancellationTokenSource? _idle;
    private static int _users;

    public static void SetActive(ViewerPrintClient client, string name) { _active = client; _activeName = name; }

    public static void ClearActive(ViewerPrintClient client)
    {
        if (ReferenceEquals(_active, client)) { _active = null; _activeName = ""; }
    }

    public sealed record Lease(ViewerPrintClient Client, string HostName);

    /// <summary>Get a print client. Call <see cref="Release"/> when done. Returns an Indonesian error when none.</summary>
    public static async Task<(Lease? Lease, string Error)> AcquireAsync(CancellationToken ct)
    {
        if (_active is { } a) return (new Lease(a, _activeName), "");

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _idle?.Cancel();
            if (_bg is { IsAlive: true } live) { _users++; return (new Lease(live.Print, _bgName), ""); }
            if (_bg is not null) { await _bg.DisposeAsync().ConfigureAwait(false); _bg = null; }
            _users = 0;   // leases on the dead link are void; their Release is ignored

            var candidates = SessionStore.Load().Where(s => s.RememberPassword && !s.HasVpn).ToList();
            if (candidates.Count == 0)
                return (null, "Belum ada sesi tersimpan dengan password diingat (sesi lewat VPN kampus tidak didukung untuk cetak latar belakang).");

            string lastError = "";
            foreach (var s in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var pw = await SessionStore.GetPasswordAsync(s.Id).ConfigureAwait(false) ?? "";
                var buildError = SessionStore.TryBuildConnect(s, pw, out var connect, out var title, aux: true);
                if (buildError is not null || connect is null)
                {
                    lastError = buildError ?? "";
                    continue;
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                ConnectOutcome outcome;
                try { outcome = await connect(timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) { lastError = $"{s.DisplayName}: {ex.Message}"; continue; }
                if (!outcome.Ok || outcome.Channel is null) { lastError = $"{s.DisplayName}: {outcome.Message}"; continue; }

                _bg = new ViewerAuxSession(outcome.Channel);
                _bgName = title;
                _users++;
                return (new Lease(_bg.Print, title), "");
            }
            return (null, "Tidak ada PC yang bisa dihubungi. " + lastError);
        }
        finally { Gate.Release(); }
    }

    /// <summary>Done with a lease from <see cref="AcquireAsync"/>; the background link closes after the idle timeout.</summary>
    public static void Release(Lease lease)
    {
        if (_bg is null || !ReferenceEquals(lease.Client, _bg.Print)) return;
        Gate.Wait();
        try
        {
            if (--_users > 0) return;
            _users = 0;
            _idle?.Cancel();
            var cts = _idle = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(IdleTimeout, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                await Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (cts.IsCancellationRequested || _users > 0 || _bg is null) return;
                    await _bg.DisposeAsync().ConfigureAwait(false);
                    _bg = null;
                }
                finally { Gate.Release(); }
            });
        }
        finally { Gate.Release(); }
    }
}
