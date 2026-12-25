using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Transborda
{
    /// Canal cifrado: ECDH P-256 efêmero + chave do grupo; cada quadro é AES-256-CBC com HMAC-SHA256
    /// (cifra e depois autentica) e número de sequência, para impedir alteração ou repetição.
    public class SecureChannel
    {
        public const int MaxFrame = 16 * 1024 * 1024;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("TRBDA1");
        readonly Stream s;
        byte[] encOut, encIn;
        HMACSHA256 macOut, macIn;
        long seqOut, seqIn;
        readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();
        public string PeerId;

        SecureChannel(Stream s) { this.s = s; }

        public static SecureChannel Handshake(Stream s, bool client, string myId, byte[] psk)
        {
            var ch = new SecureChannel(s);
            using (var dh = new ECDiffieHellmanCng(256))
            {
                dh.KeyDerivationFunction = ECDiffieHellmanKeyDerivationFunction.Hash;
                dh.HashAlgorithm = CngAlgorithm.Sha256;
                byte[] mine = Magic.Concat(Encoding.ASCII.GetBytes(myId)).Concat(dh.PublicKey.ToByteArray()).ToArray();
                byte[] theirs;
                if (client) { s.Write(mine, 0, mine.Length); s.Flush(); theirs = ReadExact(s, mine.Length); }
                else
                {
                    theirs = ReadExact(s, mine.Length);
                    if (!theirs.Take(Magic.Length).SequenceEqual(Magic)) throw new IOException("protocolo");
                    s.Write(mine, 0, mine.Length); s.Flush();
                }
                if (!theirs.Take(Magic.Length).SequenceEqual(Magic)) throw new IOException("protocolo");
                ch.PeerId = Encoding.ASCII.GetString(theirs, Magic.Length, 32);
                Guid g;
                if (!Guid.TryParseExact(ch.PeerId, "N", out g) || ch.PeerId == myId) throw new IOException("identidade");
                byte[] secret;
                using (var pub = CngKey.Import(theirs.Skip(Magic.Length + 32).ToArray(), CngKeyBlobFormat.EccPublicBlob))
                    secret = dh.DeriveKeyMaterial(pub);
                byte[] transcript;
                using (var sha = SHA256.Create())
                    transcript = sha.ComputeHash((client ? mine.Concat(theirs) : theirs.Concat(mine)).ToArray());
                byte[] master;
                using (var h = new HMACSHA256(psk)) master = h.ComputeHash(secret.Concat(transcript).ToArray());
                byte[] cs = Expand(master, "c2s-enc"), cm = Expand(master, "c2s-mac");
                byte[] ss = Expand(master, "s2c-enc"), sm = Expand(master, "s2c-mac");
                ch.encOut = client ? cs : ss; ch.encIn = client ? ss : cs;
                ch.macOut = new HMACSHA256(client ? cm : sm); ch.macIn = new HMACSHA256(client ? sm : cm);
            }
            return ch;
        }

        static byte[] Expand(byte[] master, string label)
        {
            using (var h = new HMACSHA256(master)) return h.ComputeHash(Encoding.ASCII.GetBytes(label));
        }

        public void Write(byte[] msg)
        {
            var iv = new byte[16];
            rng.GetBytes(iv);
            byte[] ct;
            using (var aes = new AesCryptoServiceProvider())
            using (var e = aes.CreateEncryptor(encOut, iv)) ct = e.TransformFinalBlock(msg, 0, msg.Length);
            int body = 16 + ct.Length;
            var frame = new byte[4 + body + 32];
            BitConverter.GetBytes(body).CopyTo(frame, 0);
            iv.CopyTo(frame, 4);
            ct.CopyTo(frame, 20);
            Mac(macOut, seqOut++, frame, 4 + body).CopyTo(frame, 4 + body);
            s.Write(frame, 0, frame.Length);
        }

        public byte[] Read(int max = MaxFrame)
        {
            byte[] head = ReadExact(s, 4);
            int body = BitConverter.ToInt32(head, 0);
            if (body < 32 || body > max + 64 || body % 16 != 0) throw new CryptographicException("quadro inválido");
            byte[] rest = ReadExact(s, body + 32);
            var all = new byte[4 + body];
            head.CopyTo(all, 0);
            Buffer.BlockCopy(rest, 0, all, 4, body);
            byte[] mac = Mac(macIn, seqIn++, all, all.Length);
            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= mac[i] ^ rest[body + i];
            if (diff != 0) throw new CryptographicException("autenticação falhou");
            var iv = new byte[16];
            Buffer.BlockCopy(rest, 0, iv, 0, 16);
            using (var aes = new AesCryptoServiceProvider())
            using (var d = aes.CreateDecryptor(encIn, iv)) return d.TransformFinalBlock(rest, 16, body - 16);
        }

        static byte[] Mac(HMACSHA256 h, long seq, byte[] data, int len)
        {
            h.Initialize();
            h.TransformBlock(BitConverter.GetBytes(seq), 0, 8, null, 0);
            h.TransformFinalBlock(data, 0, len);
            return h.Hash;
        }

        static byte[] ReadExact(Stream s, int n)
        {
            var b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) throw new EndOfStreamException();
                got += r;
            }
            return b;
        }
    }
}
