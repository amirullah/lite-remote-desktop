using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RemoteDesktop.Host.Capture;
using RemoteDesktop.Host.Services;
using RemoteDesktop.Shared;

namespace RemoteDesktop.Host.Service;

/// <summary>
/// The two headless roles that give LiteRemote login-screen support (like Avica/TeamViewer):
///   • <b>daemon</b> — runs as LocalSystem (started by a boot scheduled task). It keeps one
///     <b>agent</b> alive in the active physical console session, relaunching it when the console
///     session changes (logout / fast-user-switch).
///   • <b>agent</b> — the actual host server, launched by the daemon as SYSTEM on WinSta0. With
///     <see cref="DesktopFollow"/> enabled it re-attaches to the current input desktop each frame, so
///     it can capture the Winlogon/UAC secure desktop that a normal user-session host cannot.
/// </summary>
internal static class AgentHost
{
    /// <summary>Allow services (this SYSTEM agent) to raise Ctrl+Alt+Del via SendSAS. Policy value
    /// SoftwareSASGeneration: 1 = services, 3 = services + ease-of-access apps. Leaves 1/3 untouched.</summary>
    private static void EnableSoftwareSas()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
            if (k.GetValue("SoftwareSASGeneration") is int v && (v & 1) != 0) return;
            k.SetValue("SoftwareSASGeneration", 1, Microsoft.Win32.RegistryValueKind.DWord);
            AgentDiag.Log("SoftwareSASGeneration=1 (Ctrl+Alt+Del dari remote diizinkan)");
        }
        catch (Exception ex) { AgentDiag.Log("SoftwareSASGeneration gagal: " + ex.Message); }
    }

    public static void RunAgent()
    {
        DesktopFollow.Enabled = true;
        AgentDiag.Enabled = true;
        AgentDiag.Log($"=== agent start, user={Environment.UserName}, session={Process.GetCurrentProcess().SessionId} ===");
        AppPaths.EnsureRoot();
        EnableSoftwareSas();
        using var lf = LoggerFactory.Create(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Information));
        var log = lf.CreateLogger("Agent");
        log.LogInformation("Agent starting as {User} in session {Session}",
            Environment.UserName, Process.GetCurrentProcess().SessionId);

        var config = HostConfig.Load();
        var server = new HostServer(config, log);
        try { _ = server.StartAsync(); }
        catch (Exception ex) { log.LogError(ex, "Agent server failed to start."); return; }

        // Live until the daemon kills us (session change) or the machine shuts down.
        new ManualResetEvent(false).WaitOne();
    }

    public static void RunDaemon()
    {
        AppPaths.EnsureRoot();
        using var lf = LoggerFactory.Create(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Information));
        var log = lf.CreateLogger("Daemon");
        log.LogInformation("Daemon starting as {User}", Environment.UserName);
        AgentDiag.Enabled = true;   // self-update decisions go to agent.log

        int agentPid = 0;
        uint lastSession = 0xFFFFFFFF;
        while (true)
        {
            try
            {
                uint session = SessionLauncher.ActiveConsoleSession();
                bool needLaunch = session != 0xFFFFFFFF &&
                                  (session != lastSession || !SessionLauncher.IsAlive(agentPid));
                if (needLaunch)
                {
                    if (SessionLauncher.IsAlive(agentPid))
                    {
                        try { using var p = Process.GetProcessById(agentPid); p.Kill(); } catch { }
                    }
                    agentPid = SessionLauncher.LaunchInConsoleSession("--agent");
                    lastSession = session;
                    log.LogInformation("Launched agent pid {Pid} in console session {Session}", agentPid, session);
                }
            }
            catch (Exception ex) { log.LogWarning(ex, "Daemon loop error; retrying."); }
            DaemonUpdater.Tick();   // self-update so a locked/unattended PC still receives fixes
            Thread.Sleep(3000);
        }
    }
}
