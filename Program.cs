using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;

namespace InputRouter
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            switch (args.FirstOrDefault())
            {
                case "--service":
                    Log.File = Path.Combine(Setup.InstallDir, "agent.log");
                    ServiceBase.Run(new AgentService());
                    return 0;
                case "--agent": return RunAgent(int.Parse(args[1]));
                case UserClipboard.Argument: return UserClipboard.Answer(args[1]);
                case "--install-agent": return Setup.InstallAgent();
                case "--uninstall-agent": return Setup.UninstallAgent();
            }

            if (!Setup.IsAdmin && !args.Contains("--no-elevate"))
            {
                try { Process.Start(new ProcessStartInfo(Setup.SelfPath) { UseShellExecute = true, Verb = "runas" }); return 0; }
                catch (System.ComponentModel.Win32Exception) { } // declined: carry on with reduced abilities
            }
            using (var mutex = new Mutex(true, @"Local\InputRouter.Controller", out bool first))
            {
                if (!first) { MessageBox.Show("InputRouter już działa – ikona jest koło zegara.", "InputRouter"); return 0; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
                return 0;
            }
        }

        static int RunAgent(int parentPid)
        {
            Log.File = Path.Combine(Setup.InstallDir, "agent.log");
            try
            {
                var parent = Process.GetProcessById(parentPid);
                new Thread(() => { parent.WaitForExit(); Environment.Exit(0); }) { IsBackground = true }.Start();
                var cfg = Config.Load(Setup.AgentIni);
                if (cfg.Key == null) throw new Exception("no key in agent.ini");
                ClipPeer clip = null;
                try { clip = new ClipPeer(new WinClipboard(), agent: true); }
                catch (Exception e) { Log.Write("no clipboard: " + e.Message); }
                new AgentServer(IPAddress.Any, cfg.Port, cfg.Key, () => new Injector(), clip).Run();
                return 0;
            }
            catch (Exception e) { Log.Write("agent: " + e); Thread.Sleep(2000); return 1; }
        }
    }
}
