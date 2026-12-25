using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Nexora
{
    public class Update { public Version Version; public string Url, HashUrl; }

    /// Procura versões novas no GitHub, confere o arquivo baixado e troca o executável.
    /// A soma SHA-256 vem do mesmo lugar que o programa: detecta download corrompido, não uma conta invadida.
    public static class Updater
    {
        const string Repo = "RuanPactrick/Nexora";
        const string Files = "https://github.com/" + Repo + "/releases/download/";
        const int MaxSize = 50 * 1024 * 1024;
        public static Func<string, Action<double>, byte[]> Fetch = Download;

        public class Release { public string tag_name { get; set; } public bool draft { get; set; } public bool prerelease { get; set; } public List<Asset> assets { get; set; } }
        public class Asset { public string name { get; set; } public string browser_download_url { get; set; } }

        /// Devolve null se não há nada mais novo.
        public static Update Check(Version current)
        {
            var r = Json.From<Release>(Encoding.UTF8.GetString(Fetch("https://api.github.com/repos/" + Repo + "/releases/latest", null)));
            Version v;
            if (r == null || r.draft || r.prerelease || r.assets == null || !Version.TryParse((r.tag_name ?? "").TrimStart('v'), out v)) return null;
            v = Norm(v);
            if (v <= Norm(current)) return null;
            var exe = r.assets.FirstOrDefault(a => a.name == "Nexora.exe");
            var sum = r.assets.FirstOrDefault(a => a.name == "Nexora.exe.sha256");
            if (exe == null || sum == null || !Ours(exe) || !Ours(sum)) return null;
            return new Update { Version = v, Url = exe.browser_download_url, HashUrl = sum.browser_download_url };
        }
        static bool Ours(Asset a) { return (a.browser_download_url ?? "").StartsWith(Files, StringComparison.Ordinal); }
        public static Version Norm(Version v) { return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }

        /// Baixa para o lado do programa atual e só devolve o caminho se tudo conferir.
        public static string Prepare(Update u, string exe, Action<double> progress)
        {
            string want = Encoding.ASCII.GetString(Fetch(u.HashUrl, null)).Trim().Split(' ')[0].ToLowerInvariant();
            byte[] data = Fetch(u.Url, progress);
            string got;
            using (var sha = SHA256.Create()) got = string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
            if (want.Length != 64 || want != got) throw new IOException("o arquivo baixado não confere com o publicado");
            string novo = exe + ".novo";
            try { File.WriteAllBytes(novo, data); }
            catch (UnauthorizedAccessException) { throw new IOException("sem permissão para gravar em " + Path.GetDirectoryName(exe) + ". Mova o Nexora para outra pasta"); }
            var info = FileVersionInfo.GetVersionInfo(novo);
            Version v;
            if (info.ProductName != "Nexora" || !Version.TryParse(info.FileVersion, out v) || Norm(v) != u.Version)
            {
                File.Delete(novo);
                throw new IOException("o arquivo baixado não é o Nexora " + u.Version);
            }
            return novo;
        }

        /// O Windows deixa renomear um programa aberto, mas não apagar. O antigo sai na próxima abertura.
        public static void Swap(string exe, string novo)
        {
            string old = exe + ".antigo";
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(novo, exe); }
            catch { File.Move(old, exe); throw; }
        }
        public static void Undo(string exe)
        {
            string old = exe + ".antigo";
            if (!File.Exists(old)) return;
            File.Delete(exe);
            File.Move(old, exe);
        }
        public static void Clean(string exe)
        {
            foreach (var f in new[] { exe + ".antigo", exe + ".novo" }) try { File.Delete(f); } catch { }
        }

        static byte[] Download(string url, Action<double> progress)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var q = (HttpWebRequest)WebRequest.Create(url);
            q.UserAgent = "Nexora";
            q.Timeout = q.ReadWriteTimeout = 15000;
            using (var r = q.GetResponse())
            using (var s = r.GetResponseStream())
            {
                var ms = new MemoryStream();
                var b = new byte[32768];
                int n;
                while ((n = s.Read(b, 0, b.Length)) > 0)
                {
                    ms.Write(b, 0, n);
                    if (ms.Length > MaxSize) throw new IOException("arquivo grande demais");
                    if (progress != null && r.ContentLength > 0) progress((double)ms.Length / r.ContentLength);
                }
                if (r.ContentLength > 0 && ms.Length != r.ContentLength) throw new IOException("download incompleto");
                return ms.ToArray();
            }
        }
    }
}
