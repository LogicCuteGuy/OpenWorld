using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDKBase;

namespace LogicCuteGuy.OpenWorld.Udon
{
    /// <summary>
    /// Sends small messages from the world to your own server through the VRChat log (see Documentation~/IPC.md).
    /// Each message is one log line "[OWL1] session seq type payload mac": payload is base64url JSON, mac the first
    /// 16 hex digits of HMAC-SHA256(key, "session seq type payload"). The openworld-link app on the player's PC reads
    /// the lines and posts them to <see cref="serverUrl"/>ipc; openworld-host checks the mac with keys/&lt;world&gt;.txt.
    /// The first line of a session is "hello" with the world, server and display name, so the app needs no setup.
    /// The key ships inside the world and can be dug out by decompiling it: the mac stops edited or copied log lines,
    /// not a determined cheater, so validate values on the server. Udon has no crypto API; SHA-256 is written here.
    /// Other behaviours call <see cref="_Send"/>("score", json). Local only, nothing is synced.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class OpenWorldLink : UdonSharpBehaviour
    {
        public const string Marker = "[OWL1] ";
        private const string Base62 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

        [Tooltip("Your openworld-host, ending in / (https://, or http://127.0.0.1:port/ for testing).")]
        public string serverUrl;
        [Tooltip("World name on the server: it checks lines with keys/<world>.txt. Letters, digits, - _ . only.")]
        public string worldName;
        [Tooltip("Secret shared with the server's keys/<world>.txt. Use a long random string.")]
        public string key;

        private string _session;
        private int _seq;
        private uint[] _innerState;
        private uint[] _outerState;
        private uint[] _w = new uint[64];
        private uint[] _k =
        {
            0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
            0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
            0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
            0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
            0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
            0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
            0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
            0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
        };

        private void Start()
        {
            if (_session == null) _Hello();
        }

        /// <summary>Logs one message. type: one short word (no spaces); json: the payload, e.g. from VRCJson.</summary>
        public void _Send(string type, string json)
        {
            if (_session == null) _Hello();
            _Log(type, json);
        }

        private void _Hello()
        {
            _session = "";
            for (int i = 0; i < 8; i++) _session += Base62.Substring(Random.Range(0, 62), 1);
            _seq = 0;
            var d = new DataDictionary();
            d["world"] = worldName;
            d["server"] = serverUrl;
            VRCPlayerApi me = Networking.LocalPlayer;
            d["name"] = me != null ? me.displayName : "";
            _Log("hello", VRCJson.TrySerializeToJson(d, JsonExportType.Minify, out DataToken json) ? json.String : "{}");
        }

        private void _Log(string type, string json)
        {
            string payload = System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
                .Replace("+", "-").Replace("/", "_").Replace("=", "");
            string msg = _session + " " + _seq + " " + type + " " + payload;
            _seq++;
            Debug.Log(Marker + msg + " " + _Mac(msg));
        }

        /// <summary>First 16 hex digits of HMAC-SHA256(key, msg), both UTF-8.</summary>
        public string _Mac(string msg)
        {
            if (_innerState == null) _KeyStates();
            byte[] inner = _Hash(_innerState, System.Text.Encoding.UTF8.GetBytes(msg), 64);
            return _Hex(_Hash(_outerState, inner, 64), 8);
        }

        /// <summary>Plain SHA-256 as 64 hex digits (for tests).</summary>
        public string _Sha256Hex(byte[] data) => _Hex(_Hash(_Initial(), data, 0), 32);

        // HMAC's two keyed blocks are the same for every message: hash them once.
        private void _KeyStates()
        {
            byte[] k = System.Text.Encoding.UTF8.GetBytes(key == null ? "" : key);
            if (k.Length > 64) k = _Hash(_Initial(), k, 0);
            var ipad = new byte[64];
            var opad = new byte[64];
            for (int i = 0; i < 64; i++)
            {
                int b = i < k.Length ? k[i] : 0;
                ipad[i] = (byte)(b ^ 0x36);
                opad[i] = (byte)(b ^ 0x5c);
            }
            _innerState = _Initial();
            _Compress(_innerState, ipad, 0);
            _outerState = _Initial();
            _Compress(_outerState, opad, 0);
        }

        private uint[] _Initial()
        {
            return new uint[] { 0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19 };
        }

        /// <summary>SHA-256 of data, continuing from state after `prefix` bytes already hashed (64 for HMAC).</summary>
        private byte[] _Hash(uint[] start, byte[] data, int prefix)
        {
            var h = new uint[8];
            System.Array.Copy(start, h, 8);
            int n = data.Length;
            var block = new byte[((n + 9 + 63) / 64) * 64];
            System.Array.Copy(data, block, n);
            block[n] = 0x80;
            long bits = (long)(prefix + n) * 8;
            for (int i = 0; i < 8; i++) block[block.Length - 1 - i] = (byte)((bits >> (8 * i)) & 0xFF);
            for (int off = 0; off < block.Length; off += 64) _Compress(h, block, off);
            var result = new byte[32];
            for (int i = 0; i < 32; i++) result[i] = (byte)((h[i / 4] >> (24 - 8 * (i % 4))) & 0xFF);
            return result;
        }

        private void _Compress(uint[] h, byte[] block, int off)
        {
            uint[] w = _w;
            for (int i = 0; i < 16; i++)
            {
                int p = off + 4 * i;
                w[i] = ((uint)block[p] << 24) | ((uint)block[p + 1] << 16) | ((uint)block[p + 2] << 8) | block[p + 3];
            }
            for (int i = 16; i < 64; i++)
            {
                uint x = w[i - 15], y = w[i - 2];
                uint s0 = ((x >> 7) | (x << 25)) ^ ((x >> 18) | (x << 14)) ^ (x >> 3);
                uint s1 = ((y >> 17) | (y << 15)) ^ ((y >> 19) | (y << 13)) ^ (y >> 10);
                w[i] = w[i - 16] + s0 + w[i - 7] + s1;
            }
            uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
            for (int i = 0; i < 64; i++)
            {
                uint S1 = ((e >> 6) | (e << 26)) ^ ((e >> 11) | (e << 21)) ^ ((e >> 25) | (e << 7));
                uint ch = (e & f) ^ ((e ^ 0xFFFFFFFF) & g); // Udon has no ~ for uint
                uint t1 = hh + S1 + ch + _k[i] + w[i];
                uint S0 = ((a >> 2) | (a << 30)) ^ ((a >> 13) | (a << 19)) ^ ((a >> 22) | (a << 10));
                uint t2 = S0 + ((a & b) ^ (a & c) ^ (b & c));
                hh = g; g = f; f = e; e = d + t1;
                d = c; c = b; b = a; a = t1 + t2;
            }
            h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
        }

        private string _Hex(byte[] bytes, int count)
        {
            string s = "";
            for (int i = 0; i < count; i++) s += bytes[i].ToString("x2");
            return s;
        }
    }
}
