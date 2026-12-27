using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace InputRouter
{
    /// <summary>Keeps the connection to the other computer alive and sends queued input.</summary>
    sealed class Link : IDisposable
    {
        readonly object _lock = new object();
        List<byte> _out = new List<byte>();
        Config _cfg;
        SecureChannel _ch;
        volatile bool _connected, _peerHasClipboard, _stop;
        int _generation;

        public bool Connected => _connected;
        public bool PeerHasClipboard => _connected && _peerHasClipboard;
        public string Status { get; private set; } = "Łączenie…";
        public event Action Changed;

        public Link(Config cfg)
        {
            _cfg = cfg;
            new Thread(Run) { IsBackground = true, Name = "link", Priority = ThreadPriority.AboveNormal }.Start();
        }

        public void Reconfigure(Config cfg)
        {
            lock (_lock) { _cfg = cfg; _generation++; _ch?.Dispose(); Monitor.PulseAll(_lock); }
        }

        public void Post(byte[] m)
        {
            if (!_connected) return;
            lock (_lock)
            {
                int last = _out.Count - Msg.Size;
                if (m[0] == Msg.TMove && last >= 0 && _out[last] == Msg.TMove)
                {
                    // Merge moves that are still waiting, so the pointer never lags behind.
                    var prev = _out.GetRange(last, Msg.Size).ToArray();
                    _out.RemoveRange(last, Msg.Size);
                    m = Msg.Make(Msg.TMove, BitConverter.ToInt32(prev, 1) + BitConverter.ToInt32(m, 1),
                                            BitConverter.ToInt32(prev, 5) + BitConverter.ToInt32(m, 5));
                }
                if (_out.Count < 100000) _out.AddRange(m);
                Monitor.PulseAll(_lock);
            }
        }

        void SetState(bool connected, string status)
        {
            if (_connected == connected && Status == status) return;
            _connected = connected;
            Status = status;
            Changed?.Invoke();
        }

        void Run()
        {
            while (!_stop)
            {
                Config cfg; int gen;
                lock (_lock) { cfg = _cfg; gen = _generation; }
                if (cfg.Host == "") SetState(false, "Nie ustawiono adresu drugiego komputera");
                else
                {
                    string error;
                    try { Session(cfg, gen); error = "Rozłączono"; }
                    catch (CryptographicException) { error = "Zły klucz – zainstaluj ponownie na drugim komputerze"; }
                    catch (Exception e) { error = _connected ? "Utracono połączenie" : "Brak połączenia (" + Short(e) + ")"; }
                    SetState(false, error);
                }
                lock (_lock) if (!_stop && gen == _generation) Monitor.Wait(_lock, 2000);
            }
        }

        static string Short(Exception e)
        {
            if (e.InnerException != null && e is AggregateException) e = e.InnerException;
            if (e is SocketException s)
                return s.SocketErrorCode == SocketError.ConnectionRefused ? "usługa tam nie działa"
                     : s.SocketErrorCode == SocketError.TimedOut ? "nie odpowiada" : s.SocketErrorCode.ToString();
            if (e is System.IO.EndOfStreamException) return "odrzucono klucz – zainstaluj tam ponownie";
            return e is TimeoutException ? "nie odpowiada" : "druga strona zerwała połączenie";
        }

        void Session(Config cfg, int gen)
        {
            using (var tcp = new TcpClient())
            {
                if (!tcp.ConnectAsync(cfg.Host, cfg.Port).Wait(3000)) throw new TimeoutException();
                using (var ch = new SecureChannel(tcp, cfg.Key, server: false))
                {
                    lock (_lock)
                    {
                        if (gen != _generation) return;
                        _ch = ch;
                        _out.Clear();
                        _out.AddRange(Msg.Make(Msg.TCaps));
                    }
                    _peerHasClipboard = false;
                    bool dead = false;
                    // The agent answers every ping; silence for 4 s means the link is gone.
                    new Thread(() =>
                    {
                        try
                        {
                            while (true)
                                if (ch.Receive()[0] == Msg.TCaps) { _peerHasClipboard = true; Changed?.Invoke(); }
                        }
                        catch { lock (_lock) { dead = true; Monitor.PulseAll(_lock); } }
                    }) { IsBackground = true, Name = "link-read" }.Start();

                    SetState(true, "Połączono z " + cfg.Host);
                    var ping = Stopwatch.StartNew();
                    try
                    {
                        while (true)
                        {
                            byte[] data;
                            lock (_lock)
                            {
                                while (_out.Count == 0 && !dead && !_stop && ping.ElapsedMilliseconds < 1000)
                                    Monitor.Wait(_lock, Math.Max(1, 1000 - (int)ping.ElapsedMilliseconds));
                                if (dead) throw new TimeoutException();
                                if (_stop && _out.Count == 0) return;
                                if (ping.ElapsedMilliseconds >= 1000) { _out.AddRange(Msg.Ping()); ping.Restart(); }
                                data = _out.ToArray();
                                _out.Clear();
                            }
                            ch.Send(data);
                        }
                    }
                    finally { lock (_lock) _ch = null; }
                }
            }
        }

        public void Dispose() { lock (_lock) { _stop = true; Monitor.PulseAll(_lock); } }
    }
}
