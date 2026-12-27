using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace InputRouter
{
    /// <summary>
    /// Encrypted, mutually authenticated framing over TCP using a pre-shared key.
    /// Frame: int32 length | IV(16) | AES-CBC ciphertext | HMAC-SHA256(sequence | IV | ciphertext).
    /// </summary>
    sealed class SecureChannel : IDisposable
    {
        const int MaxFrame = 256 * 1024;
        readonly TcpClient _tcp;
        readonly NetworkStream _s;
        readonly byte[] _encOut, _macOut, _encIn, _macIn;
        readonly object _sendLock = new object();
        long _seqOut, _seqIn;

        public SecureChannel(TcpClient tcp, byte[] psk, bool server, int timeoutMs = 4000)
        {
            _tcp = tcp;
            tcp.NoDelay = true;
            _s = tcp.GetStream();
            _s.ReadTimeout = _s.WriteTimeout = timeoutMs;

            var mine = new byte[16];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(mine);
            _s.Write(mine, 0, 16);
            var theirs = ReadExact(16);
            var nonces = server ? theirs.Concat(mine).ToArray() : mine.Concat(theirs).ToArray();
            byte[] K(string label)
            {
                using (var h = new HMACSHA256(psk)) return h.ComputeHash(Encoding.ASCII.GetBytes(label).Concat(nonces).ToArray());
            }
            string o = server ? "s2c" : "c2s", i = server ? "c2s" : "s2c";
            _encOut = K("enc-" + o); _macOut = K("mac-" + o);
            _encIn = K("enc-" + i); _macIn = K("mac-" + i);

            // Each side proves it knows the key before anything else is accepted.
            if (server) { Receive(); Send(Msg.Ping()); }
            else { Send(Msg.Ping()); Receive(); }
        }

        public void SetTimeout(int ms) => _s.ReadTimeout = _s.WriteTimeout = ms;

        public void Send(byte[] data)
        {
            lock (_sendLock)
                using (var aes = Aes.Create())
                {
                    aes.Key = _encOut;
                    aes.GenerateIV();
                    byte[] ct;
                    using (var e = aes.CreateEncryptor()) ct = e.TransformFinalBlock(data, 0, data.Length);
                    var frame = new byte[4 + 16 + ct.Length + 32];
                    BitConverter.GetBytes(frame.Length - 4).CopyTo(frame, 0);
                    aes.IV.CopyTo(frame, 4);
                    ct.CopyTo(frame, 20);
                    Mac(_macOut, _seqOut++, frame, 4, 16 + ct.Length).CopyTo(frame, 20 + ct.Length);
                    _s.Write(frame, 0, frame.Length);
                }
        }

        public byte[] Receive()
        {
            int len = BitConverter.ToInt32(ReadExact(4), 0);
            if (len < 64 || len > MaxFrame) throw new InvalidDataException("bad frame");
            var f = ReadExact(len);
            var mac = Mac(_macIn, _seqIn++, f, 0, len - 32);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= mac[i] ^ f[len - 32 + i];
            if (diff != 0) throw new CryptographicException("authentication failed");
            using (var aes = Aes.Create())
            {
                aes.Key = _encIn;
                aes.IV = f.Take(16).ToArray();
                using (var d = aes.CreateDecryptor()) return d.TransformFinalBlock(f, 16, len - 48);
            }
        }

        static byte[] Mac(byte[] key, long seq, byte[] buf, int off, int count)
        {
            using (var h = new HMACSHA256(key))
            {
                h.TransformBlock(BitConverter.GetBytes(seq), 0, 8, null, 0);
                h.TransformFinalBlock(buf, off, count);
                return h.Hash;
            }
        }

        byte[] ReadExact(int n)
        {
            var b = new byte[n];
            for (int got = 0; got < n;)
            {
                int r = _s.Read(b, got, n - got);
                if (r == 0) throw new EndOfStreamException();
                got += r;
            }
            return b;
        }

        public void Dispose() => _tcp.Close();
    }

    /// <summary>Messages: 10 bytes each - type, a(int32), b(int32), flags.</summary>
    static class Msg
    {
        public const int Size = 10;
        public const byte TPing = 0, TKey = 1, TMove = 2, TButton = 3, TWheel = 4, TReleaseAll = 5;
        // TCaps: "do you share the clipboard?", answered in kind. TClipboard: this connection is for a ClipPeer.
        public const byte TCaps = 6, TClipboard = 7;
        public const byte Extended = 1, Up = 2, Horizontal = 4;

        public static byte[] Make(byte type, int a = 0, int b = 0, byte flags = 0)
        {
            var m = new byte[Size];
            m[0] = type;
            BitConverter.GetBytes(a).CopyTo(m, 1);
            BitConverter.GetBytes(b).CopyTo(m, 5);
            m[9] = flags;
            return m;
        }
        public static byte[] Ping() => Make(TPing);

        /// <summary>Identifies a physical key; vk alone changes with Shift/NumLock on the numpad.</summary>
        public static int KeyId(int vk, int scan, bool ext) =>
            scan == 0 || vk == Native.VK_PACKET ? 0x10000 | vk : (scan & 0xFF) | (ext ? 0x100 : 0);
    }
}
