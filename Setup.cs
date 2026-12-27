using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace InputRouter
{
    static class Setup
    {
        public const string ServiceName = "InputRouterAgent";
        const string TaskName = "InputRouter";
        const string RemoteExe = "InputRouter-setup.exe", RemoteIni = "InputRouter-setup.ini";

        public static string SelfPath => Assembly.GetExecutingAssembly().Location;
        // Admin-only folder: this exe runs elevated, so ordinary programs must not be able to replace it.
        public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "InputRouter");
        public static string InstalledExe => Path.Combine(InstallDir, "InputRouter.exe");
        public static string AgentIni => Path.Combine(InstallDir, "agent.ini");
        static string Sys(string exe) => Path.Combine(Environment.SystemDirectory, exe);

        public static bool IsAdmin
        {
            get { using (var id = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); }
        }

        static int Run(string exe, string args, out string output)
        {
            using (var p = Process.Start(new ProcessStartInfo(Sys(exe), args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
            {
                var err = p.StandardError.ReadToEndAsync();
                output = p.StandardOutput.ReadToEnd() + err.Result;
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        static void Must(string exe, string args)
        {
            if (Run(exe, args, out var o) != 0) throw new Exception(exe + ": " + o.Trim());
        }

        static void CopySelf()
        {
            if (string.Equals(SelfPath, InstalledExe, StringComparison.OrdinalIgnoreCase)) return;
            Directory.CreateDirectory(InstallDir);
            for (int i = 0; ; i++)
                try { File.Copy(SelfPath, InstalledExe, true); return; }
                catch (IOException) when (i < 20) { Thread.Sleep(250); }
        }

        // ---------- This computer: start at logon ----------

        public static bool AutostartEnabled => Run("schtasks.exe", "/query /tn " + TaskName, out _) == 0;

        public static void SetAutostart(bool on)
        {
            if (!on)
            {
                if (AutostartEnabled) Must("schtasks.exe", "/delete /f /tn " + TaskName);
                return;
            }
            CopySelf();
            // A scheduled task starts elevated without a UAC prompt. Without elevation, Scroll Lock
            // would be missed whenever an administrator window is in front.
            string user = SecurityElement.Escape(WindowsIdentity.GetCurrent().User.Value);
            string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId></LogonTrigger></Triggers>
  <Principals><Principal id=""Author""><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context=""Author""><Exec><Command>{SecurityElement.Escape(InstalledExe)}</Command></Exec></Actions>
</Task>";
            var tmp = Path.Combine(InstallDir, "task.xml");
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            try { Must("schtasks.exe", "/create /f /tn " + TaskName + " /xml \"" + tmp + "\""); }
            finally { File.Delete(tmp); }
        }

        // ---------- Sending the agent to the other computer over SSH ----------

        public static bool ValidTarget(string host, string user) =>
            Regex.IsMatch(host, @"^[A-Za-z0-9][A-Za-z0-9.\-]*$") && Regex.IsMatch(user, @"^[A-Za-z0-9_][A-Za-z0-9_.\-]*$");

        /// <summary>Opens a console window in which the user types the SSH password.</summary>
        public static Process InstallOnOther(Config cfg)
        {
            var dir = Path.Combine(Path.GetDirectoryName(Config.UserPath), "send");
            Directory.CreateDirectory(dir);
            File.Copy(SelfPath, Path.Combine(dir, RemoteExe), true);
            cfg.Save(Path.Combine(dir, RemoteIni));
            string to = cfg.User + "@" + cfg.Host;
            string ssh = "\"" + Sys(@"OpenSSH\ssh.exe") + "\"", scp = "\"" + Sys(@"OpenSSH\scp.exe") + "\"";
            string opt = " -o ClearAllForwardings=yes ";
            string cmd = "chcp 65001 >nul & echo Instalacja na " + to + " - haslo SSH bedzie potrzebne dwa razy. & echo. & "
                + scp + opt + RemoteExe + " " + RemoteIni + " " + to + ":"
                + " && " + ssh + opt + to + " \"cmd /c start /b /wait .\\" + RemoteExe + " --install-agent\""
                + " & echo. & pause";
            return Process.Start(new ProcessStartInfo(Sys("cmd.exe"), "/s /c \"" + cmd + "\"") { UseShellExecute = false, WorkingDirectory = dir });
        }

        // ---------- Runs on the other computer ----------

        public static int InstallAgent()
        {
            try
            {
                if (!IsAdmin) throw new Exception("to konto nie jest administratorem na tym komputerze");
                var dir = Path.GetDirectoryName(SelfPath);
                var ini = Path.Combine(dir, RemoteIni);
                var cfg = Config.Load(ini);
                if (cfg.Key == null) throw new Exception("brak pliku " + RemoteIni);

                Console.WriteLine("Kopiowanie do " + InstallDir + "...");
                StopService();
                CopySelf();
                File.WriteAllText(AgentIni, "");
                Must("icacls.exe", "\"" + AgentIni + "\" /inheritance:r /grant:r *S-1-5-18:F *S-1-5-32-544:F");
                File.WriteAllLines(AgentIni, new[] { "port=" + cfg.Port, "key=" + Convert.ToBase64String(cfg.Key) });

                Console.WriteLine("Usluga i zapora...");
                string bin = "\"\\\"" + InstalledExe + "\\\" --service\"";
                if (Run("sc.exe", "query " + ServiceName, out _) != 0)
                    Must("sc.exe", "create " + ServiceName + " binPath= " + bin + " start= auto DisplayName= InputRouter");
                else Must("sc.exe", "config " + ServiceName + " binPath= " + bin + " start= auto");
                Must("sc.exe", "failure " + ServiceName + " reset= 60 actions= restart/2000/restart/5000/restart/10000");
                Run("netsh.exe", "advfirewall firewall delete rule name=InputRouter", out _);
                Must("netsh.exe", "advfirewall firewall add rule name=InputRouter dir=in action=allow protocol=TCP localport=" + cfg.Port
                    + " remoteip=localsubnet profile=any program=\"" + InstalledExe + "\"");
                Must("sc.exe", "start " + ServiceName);
                File.Delete(ini);
                Console.WriteLine("GOTOWE. Usluga dziala i bedzie startowac z systemem.");
                return 0;
            }
            catch (Exception e) { Console.WriteLine("BLAD: " + e.Message); return 1; }
        }

        static void StopService()
        {
            if (Run("sc.exe", "stop " + ServiceName, out _) != 0) return;
            for (int i = 0; i < 40; i++)
            {
                Run("sc.exe", "query " + ServiceName, out var o);
                if (Regex.IsMatch(o, @":\s+1\s")) return;
                Thread.Sleep(250);
            }
        }

        public static int UninstallAgent()
        {
            if (!IsAdmin) { Console.WriteLine("BLAD: wymagany administrator"); return 1; }
            StopService();
            Run("sc.exe", "delete " + ServiceName, out var o);
            Run("netsh.exe", "advfirewall firewall delete rule name=InputRouter", out _);
            try { File.Delete(AgentIni); } catch (IOException) { }
            Console.WriteLine(o.Trim());
            return 0;
        }
    }
}
