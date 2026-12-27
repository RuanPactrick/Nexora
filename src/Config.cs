using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Nexora
{
    public static class Json
    {
        static JavaScriptSerializer New() { return new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 }; }
        public static string To(object o) { return New().Serialize(o); }
        public static T From<T>(string s) { return New().Deserialize<T>(s); }
    }

    public class PeerInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Address { get; set; }
        public int Port { get; set; }
        public string Mac { get; set; }
        /// Outros endereços onde este PC já esteve ou disse estar; o mais recente que funcionou vem primeiro.
        public List<string> Known { get; set; }
        public void Remember(string a, bool first)
        {
            var k = new List<string>(Known ?? new List<string>());
            if (!first && k.Contains(a)) return;
            k.Remove(a);
            if (first) k.Insert(0, a); else k.Add(a);
            while (k.Count > 12) k.RemoveAt(first ? k.Count - 1 : k.Count - 2);
            Known = k;
        }
    }

    /// Posição de cada PC numa grade. É replicada em todos; vence a de maior Stamp (empate: Author).
    public class LayoutState
    {
        public long Stamp { get; set; }
        public string Author { get; set; }
        public Dictionary<string, int[]> Cells { get; set; }
        public LayoutState() { Cells = new Dictionary<string, int[]>(); Author = ""; }

        public bool NewerThan(LayoutState o)
        {
            if (Stamp != o.Stamp) return Stamp > o.Stamp;
            return string.CompareOrdinal(Author ?? "", o.Author ?? "") > 0;
        }
        public LayoutState Clone()
        {
            var c = new LayoutState { Stamp = Stamp, Author = Author };
            foreach (var kv in Cells) c.Cells[kv.Key] = new[] { kv.Value[0], kv.Value[1] };
            return c;
        }
        public bool Valid()
        {
            return Cells != null && Cells.Count <= 64 && Cells.All(k => k.Value != null && k.Value.Length == 2
                && Math.Abs((long)k.Value[0]) < 1000 && Math.Abs((long)k.Value[1]) < 1000);
        }
        public bool Place(string id)
        {
            if (Cells.ContainsKey(id)) return false;
            int row = 0, col = 0;
            if (Cells.Count > 0)
            {
                row = Cells.Values.First()[1];
                col = Cells.Values.Where(c => c[1] == row).Max(c => c[0]) + 1;
            }
            Cells[id] = new[] { col, row };
            return true;
        }
        /// Ordem de leitura: usada para numerar os PCs (Ctrl+Alt+F1, F2...).
        public List<string> Order()
        {
            return Cells.OrderBy(k => k.Value[1]).ThenBy(k => k.Value[0]).Select(k => k.Key).ToList();
        }
    }

    public class Config
    {
        public string MachineId { get; set; }
        public string Name { get; set; }
        public string ProtectedCode { get; set; }
        public int Port { get; set; }
        public List<PeerInfo> Peers { get; set; }
        public LayoutState Layout { get; set; }
        public bool ShareClipboard { get; set; }
        public bool ShareClipboardFiles { get; set; }
        public int ClipboardFilesLimitMB { get; set; }
        public bool BlockCorners { get; set; }
        public bool Wrap { get; set; }
        public bool SkipFullscreen { get; set; }
        public int EdgeDelayMs { get; set; }
        public bool CheckUpdates { get; set; }
        public string Theme { get; set; } // "escuro", "claro" ou null (acompanha o Windows)

        [ScriptIgnore] public string Code;
        [ScriptIgnore] public string Dir;
        readonly object saveGate = new object();

        public Config()
        {
            Port = 15200; Peers = new List<PeerInfo>(); Layout = new LayoutState();
            ShareClipboard = true; ShareClipboardFiles = true; ClipboardFilesLimitMB = 200; BlockCorners = true; CheckUpdates = true;
        }

        public static Config Load(string dir)
        {
            Directory.CreateDirectory(dir);
            string f = Path.Combine(dir, "config.json");
            Config c = null;
            if (File.Exists(f))
            {
                try { c = Json.From<Config>(File.ReadAllText(f, Encoding.UTF8)); }
                catch { try { File.Copy(f, f + ".invalido", true); } catch { } }
            }
            if (c == null) c = new Config();
            c.Dir = dir;
            if (string.IsNullOrEmpty(c.MachineId)) c.MachineId = Guid.NewGuid().ToString("N");
            if (string.IsNullOrEmpty(c.Name)) c.Name = Environment.MachineName;
            if (c.Peers == null) c.Peers = new List<PeerInfo>();
            if (c.Layout == null || !c.Layout.Valid()) c.Layout = new LayoutState();
            try
            {
                c.Code = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(c.ProtectedCode ?? ""), null, DataProtectionScope.CurrentUser));
            }
            catch { c.Code = null; }
            if (PairCode.Normalize(c.Code) == null) c.Code = PairCode.New();
            c.Layout.Place(c.MachineId);
            c.Save();
            return c;
        }

        public void Save()
        {
            lock (saveGate)
            {
                ProtectedCode = Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(Code), null, DataProtectionScope.CurrentUser));
                string f = Path.Combine(Dir, "config.json"), tmp = f + ".tmp";
                File.WriteAllText(tmp, Json.To(this), Encoding.UTF8);
                if (File.Exists(f)) File.Replace(tmp, f, null); else File.Move(tmp, f);
            }
        }
    }

    /// Código de 16 caracteres (80 bits), sem letras ambíguas (I, L, O, U).
    public static class PairCode
    {
        const string Abc = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        public static string New()
        {
            var b = new byte[16];
            using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
            return Format(new string(b.Select(x => Abc[x & 31]).ToArray()));
        }
        static string Format(string s)
        {
            return s.Substring(0, 4) + "-" + s.Substring(4, 4) + "-" + s.Substring(8, 4) + "-" + s.Substring(12, 4);
        }
        public static string Normalize(string s)
        {
            if (s == null) return null;
            var sb = new StringBuilder();
            foreach (char ch in s.ToUpperInvariant())
            {
                char c = ch == 'O' ? '0' : (ch == 'I' || ch == 'L') ? '1' : ch;
                if (c == '-' || char.IsWhiteSpace(c)) continue;
                if (Abc.IndexOf(c) < 0) return null;
                sb.Append(c);
            }
            return sb.Length == 16 ? Format(sb.ToString()) : null;
        }
        public static byte[] Key(string code)
        {
            using (var k = new Rfc2898DeriveBytes(Encoding.ASCII.GetBytes(Normalize(code)),
                Encoding.ASCII.GetBytes("Nexora/v1/grupo"), 100000, HashAlgorithmName.SHA256)) return k.GetBytes(32);
        }
        /// Permite reconhecer na rede quem usa o mesmo código, sem revelá-lo.
        public static string Tag(byte[] key, string id)
        {
            using (var h = new HMACSHA256(key))
                return Convert.ToBase64String(h.ComputeHash(Encoding.ASCII.GetBytes("tag/" + id)), 0, 12);
        }
    }
}
