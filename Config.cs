using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace InputRouter
{
    /// <summary>Plain key=value settings file.</summary>
    sealed class Config
    {
        public const int DefaultPort = 24850;

        public string Host = "";
        public string User = Environment.UserName;
        public int Port = DefaultPort;
        public bool Autostart = true;
        public bool Clipboard = true;
        public int ClipboardMaxGb = 10;
        public byte[] Key;

        public static string UserPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "InputRouter", "config.ini");

        public static Config Load(string path)
        {
            var c = new Config();
            if (!File.Exists(path)) return c;
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadAllLines(path))
            {
                int i = line.IndexOf('=');
                if (i > 0) d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
            }
            if (d.TryGetValue("host", out var s)) c.Host = s;
            if (d.TryGetValue("user", out s)) c.User = s;
            if (d.TryGetValue("port", out s) && int.TryParse(s, out var p) && p > 0 && p < 65536) c.Port = p;
            if (d.TryGetValue("autostart", out s)) c.Autostart = s != "0";
            if (d.TryGetValue("clipboard", out s)) c.Clipboard = s != "0";
            if (d.TryGetValue("clipboardMaxGb", out s) && int.TryParse(s, out p) && p > 0 && p <= 1000) c.ClipboardMaxGb = p;
            if (d.TryGetValue("key", out s))
                try { var k = Convert.FromBase64String(s); if (k.Length == 32) c.Key = k; } catch (FormatException) { }
            return c;
        }

        public static Config LoadUser()
        {
            var c = Load(UserPath);
            if (c.Key == null)
            {
                c.Key = new byte[32];
                using (var r = RandomNumberGenerator.Create()) r.GetBytes(c.Key);
                c.Save(UserPath);
            }
            return c;
        }

        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllLines(path, new[]
            {
                "host=" + Host, "user=" + User, "port=" + Port,
                "autostart=" + (Autostart ? "1" : "0"),
                "clipboard=" + (Clipboard ? "1" : "0"), "clipboardMaxGb=" + ClipboardMaxGb, "key=" + Convert.ToBase64String(Key)
            });
        }
    }
}
