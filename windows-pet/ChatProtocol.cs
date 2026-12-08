// Luci Chat protocol (Windows side). Must match mac-pet/Chat.swift exactly.
//
//   pairing code : 16 chars from ABCDEFGHJKLMNPQRSTUVWXYZ23456789, shown XXXX-XXXX-XXXX-XXXX
//   keys         : PBKDF2-HMAC-SHA1(code, "luci-chat-v1", 50000 rounds, 80 bytes)
//                  [0..32) AES-256 key, [32..64) HMAC-SHA256 key, [64..80) channel = "luci-" + hex
//   packet       : base64( iv[16] | AES-256-CBC-PKCS7(json) | HMAC-SHA256(iv | ciphertext)[32] )
//   relay        : POST https://ntfy.sh/<channel>, listen on GET https://ntfy.sh/<channel>/json
//
// Plain C# 5 / .NET Framework 4.5+, no extra libraries (builds with the csc.exe in Windows).

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Luci
{
    [DataContract]
    public class Packet
    {
        [DataMember(Name = "v", EmitDefaultValue = false)] public int? V;
        [DataMember(Name = "k")] public string K;          // msg | poke | hello | state | bye
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "from")] public string From;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "text", EmitDefaultValue = false)] public string Text;
        [DataMember(Name = "ts")] public double Ts;
        [DataMember(Name = "st", EmitDefaultValue = false)] public string St;   // online | away | offline
    }

#pragma warning disable 649   // filled in by the JSON reader
    [DataContract]
    class RelayEvent
    {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "event")] public string Event;
        [DataMember(Name = "message")] public string Message;
    }
#pragma warning restore 649

    public static class LuciCrypto
    {
        const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();

        public static byte[] RandomBytes(int n) { var b = new byte[n]; lock (Rng) Rng.GetBytes(b); return b; }

        public static string RandomHex(int n)
        {
            var sb = new StringBuilder();
            foreach (byte b in RandomBytes(n)) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public static string NewCode()
        {
            var sb = new StringBuilder();
            foreach (byte b in RandomBytes(16)) sb.Append(Alphabet[b % 32]);
            return Pretty(sb.ToString());
        }

        public static string Normalize(string code)
        {
            var sb = new StringBuilder();
            foreach (char c in (code ?? "").ToUpperInvariant())
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) sb.Append(c);
            return sb.ToString();
        }

        public static string Pretty(string code)
        {
            string n = Normalize(code);
            var parts = new List<string>();
            for (int i = 0; i < n.Length; i += 4) parts.Add(n.Substring(i, Math.Min(4, n.Length - i)));
            return string.Join("-", parts.ToArray());
        }

        public class Keys { public byte[] Enc, Mac; public string Topic; }

        public static Keys Derive(string code)
        {
            byte[] pwd = Encoding.UTF8.GetBytes(Normalize(code));
            byte[] salt = Encoding.UTF8.GetBytes("luci-chat-v1");
            byte[] all;
            using (var kdf = new Rfc2898DeriveBytes(pwd, salt, 50000)) all = kdf.GetBytes(80);   // HMAC-SHA1
            var k = new Keys { Enc = new byte[32], Mac = new byte[32] };
            Buffer.BlockCopy(all, 0, k.Enc, 0, 32);
            Buffer.BlockCopy(all, 32, k.Mac, 0, 32);
            var sb = new StringBuilder("luci-");
            for (int i = 64; i < 80; i++) sb.Append(all[i].ToString("x2"));
            k.Topic = sb.ToString();
            return k;
        }

        public static string Seal(byte[] plain, Keys k)
        {
            byte[] iv = RandomBytes(16), ct;
            using (var aes = Aes.Create())
            {
                aes.Key = k.Enc; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                using (var enc = aes.CreateEncryptor()) ct = enc.TransformFinalBlock(plain, 0, plain.Length);
            }
            var body = new byte[16 + ct.Length];
            Buffer.BlockCopy(iv, 0, body, 0, 16);
            Buffer.BlockCopy(ct, 0, body, 16, ct.Length);
            byte[] tag;
            using (var h = new HMACSHA256(k.Mac)) tag = h.ComputeHash(body);
            var all = new byte[body.Length + 32];
            Buffer.BlockCopy(body, 0, all, 0, body.Length);
            Buffer.BlockCopy(tag, 0, all, body.Length, 32);
            return Convert.ToBase64String(all);
        }

        public static byte[] Open(string b64, Keys k)
        {
            byte[] raw;
            try { raw = Convert.FromBase64String(b64.Trim()); } catch { return null; }
            if (raw.Length < 16 + 16 + 32) return null;
            int bodyLen = raw.Length - 32;
            byte[] want;
            using (var h = new HMACSHA256(k.Mac)) want = h.ComputeHash(raw, 0, bodyLen);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= want[i] ^ raw[bodyLen + i];
            if (diff != 0) return null;           // not ours, or tampered with
            var iv = new byte[16];
            Buffer.BlockCopy(raw, 0, iv, 0, 16);
            try
            {
                using (var aes = Aes.Create())
                {
                    aes.Key = k.Enc; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                    using (var dec = aes.CreateDecryptor()) return dec.TransformFinalBlock(raw, 16, bodyLen - 16);
                }
            }
            catch (CryptographicException) { return null; }
        }

        public static byte[] ToJson<T>(T obj)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(ms, obj);
                return ms.ToArray();
            }
        }

        public static T FromJson<T>(byte[] data) where T : class
        {
            try { using (var ms = new MemoryStream(data)) return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms); }
            catch { return null; }
        }
    }

    /// Connection to the relay. Listens on a background thread; every callback is handed to
    /// `post`, so the UI can run it on its own thread.
    public class ChatLink
    {
        public const string Host = "ntfy.sh";
        public readonly LuciCrypto.Keys Keys;
        public readonly string DeviceId;
        public event Action<Packet> PacketReceived;
        public event Action<bool> ConnectionChanged;
        public bool Connected { get; private set; }
        /// where the listener picked up from (relay message id); saved by the owner
        public string LastId;
        public event Action<string> LastIdChanged;

        readonly Action<Action> post;
        readonly object gate = new object();
        readonly List<string> recent = new List<string>();
        volatile bool stopped = true;
        volatile HttpWebRequest current;
        Thread thread;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        static ChatLink()
        {
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2
            ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 8);
            ServicePointManager.Expect100Continue = false;   // send notes in one go
        }

        public ChatLink(string code, string deviceId, string lastId, Action<Action> post)
        {
            Keys = LuciCrypto.Derive(code);
            DeviceId = deviceId;
            LastId = lastId;
            this.post = post;
        }

        public void Start()
        {
            if (!stopped) return;
            stopped = false;
            thread = new Thread(Listen) { IsBackground = true, Name = "Luci chat" };
            thread.Start();
        }

        public void Stop()
        {
            stopped = true;
            Abort();
            wake.Set();
        }

        /// after the PC wakes from sleep, don't wait for the dead connection to time out
        public void ReconnectNow() { Abort(); wake.Set(); }

        void Abort()
        {
            var r = current;
            if (r != null) try { r.Abort(); } catch { }
        }

        void SetConnected(bool up)
        {
            if (Connected == up) return;
            Connected = up;
            var h = ConnectionChanged;
            if (h != null) post(delegate { h(up); });
        }

        void Listen()
        {
            int retry = 2;
            while (!stopped)
            {
                try
                {
                    string since = string.IsNullOrEmpty(LastId) ? "12h" : LastId;
                    var req = (HttpWebRequest)WebRequest.Create("https://" + Host + "/" + Keys.Topic + "/json?since=" + Uri.EscapeDataString(since));
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 100000;     // ntfy sends a keepalive every 45 s
                    req.UserAgent = "Luci";
                    current = req;
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string line;
                        while (!stopped && (line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0) continue;
                            var ev = LuciCrypto.FromJson<RelayEvent>(Encoding.UTF8.GetBytes(line));
                            if (ev == null) continue;
                            if (ev.Event == "open") { retry = 2; SetConnected(true); continue; }
                            if (ev.Event != "message" || ev.Id == null || ev.Message == null) continue;
                            Handle(ev);
                        }
                    }
                }
                catch (Exception) { }
                current = null;
                SetConnected(false);
                if (stopped) break;
                wake.WaitOne(TimeSpan.FromSeconds(retry));
                retry = Math.Min(retry * 2, 60);
            }
        }

        void Handle(RelayEvent ev)
        {
            LastId = ev.Id;
            var idh = LastIdChanged;
            string id = ev.Id;
            if (idh != null) post(delegate { idh(id); });
            if (Remember(ev.Id)) return;
            byte[] plain = LuciCrypto.Open(ev.Message, Keys);
            if (plain == null) return;
            var p = LuciCrypto.FromJson<Packet>(plain);
            if (p == null || p.From == DeviceId || p.Id == null || Remember(p.Id)) return;
            var h = PacketReceived;
            if (h != null) post(delegate { h(p); });
        }

        /// true if this id was seen before
        bool Remember(string id)
        {
            lock (gate)
            {
                if (recent.Contains(id)) return true;
                recent.Add(id);
                if (recent.Count > 400) recent.RemoveRange(0, 100);
                return false;
            }
        }

        HttpWebRequest MakeRequest(Packet p, out byte[] body)
        {
            body = Encoding.UTF8.GetBytes(LuciCrypto.Seal(LuciCrypto.ToJson(p), Keys));
            var req = (HttpWebRequest)WebRequest.Create("https://" + Host + "/" + Keys.Topic);
            req.Method = "POST";
            req.Timeout = 20000;
            req.UserAgent = "Luci";
            req.ContentType = "text/plain";
            req.Headers["Firebase"] = "no";      // don't forward to phone push services
            req.ContentLength = body.Length;
            return req;
        }

        bool SendNow(Packet p)
        {
            try
            {
                byte[] body;
                var req = MakeRequest(p, out body);
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var reader = new StreamReader(resp.GetResponseStream()))
                {
                    var ev = LuciCrypto.FromJson<RelayEvent>(Encoding.UTF8.GetBytes(reader.ReadToEnd()));
                    if (ev != null && ev.Id != null) Remember(ev.Id);
                    return resp.StatusCode == HttpStatusCode.OK;
                }
            }
            catch (Exception) { return false; }
        }

        /// sends in the background; done(ok) runs through `post`
        public void Send(Packet p, Action<bool> done)
        {
            Remember(p.Id);
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = SendNow(p);
                if (done != null) post(delegate { done(ok); });
            });
        }

        /// used while quitting
        public void SendBlocking(Packet p, int timeoutMs)
        {
            Remember(p.Id);
            var t = new Thread(delegate () { SendNow(p); }) { IsBackground = true };
            t.Start();
            t.Join(timeoutMs);
        }
    }
}
