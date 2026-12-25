using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Transborda
{
    public class FileEntry { public string Path { get; set; } public long Size { get; set; } public bool Dir { get; set; } }
    public class StreamHead
    {
        public string Kind { get; set; } // "clip", "clipfiles" ou "files"
        public long Total { get; set; }
        public List<FileEntry> Files { get; set; }
    }

    public class Progress { public string Text; public double Fraction; public int Seen; }

    /// Envia e recebe conteúdo grande em blocos, com confirmação de gravação (no máximo 4 MB em trânsito).
    public class Transfers
    {
        const int Chunk = 64 * 1024, Window = 4 * 1024 * 1024;
        const long ClipMax = 128L * 1024 * 1024;
        readonly Node node;
        readonly object gate = new object();
        readonly Dictionary<int, Out> outs = new Dictionary<int, Out>();
        readonly Dictionary<string, In> ins = new Dictionary<string, In>();
        readonly ConcurrentDictionary<object, Progress> active = new ConcurrentDictionary<object, Progress>();
        int nextId;
        int clipGen;
        public string DownloadDir, ClipDir;
        public event Action<byte[]> ClipReceived = delegate { };
        public event Action<List<string>> ClipFilesReceived = delegate { };
        public event Action<string, List<string>> FilesReceived = delegate { };

        class Out { public Link L; public long Acked; public bool Done, Failed; public string Error; }
        class In { public Link L; public StreamHead H; public BlockingCollection<byte[]> Q = new BlockingCollection<byte[]>(); }

        public Transfers(Node n)
        {
            node = n;
            DownloadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Transborda");
            ClipDir = Path.Combine(Path.GetTempPath(), "Transborda");
        }
        public List<Progress> Active() { return active.Values.Where(p => p.Text != null).ToList(); }
        static void Spawn(ThreadStart f) { new Thread(f) { IsBackground = true, Name = "transferencia", Priority = ThreadPriority.BelowNormal }.Start(); }

        // ---------- envio ----------
        public void SendClip(byte[] blob)
        {
            int gen = Interlocked.Increment(ref clipGen);
            foreach (var l in node.Links())
            {
                var link = l;
                Spawn(delegate { Run(link, new StreamHead { Kind = "clip", Total = blob.Length }, () => new MemoryStream(blob), null, () => gen != clipGen); });
            }
        }
        /// Arquivos copiados com Ctrl+C: só vão automaticamente até o limite escolhido.
        public void SendClipFiles(string[] paths, long limit)
        {
            int gen = Interlocked.Increment(ref clipGen);
            var links = node.Links();
            if (links.Count == 0) return;
            Spawn(delegate
            {
                List<string> src;
                StreamHead h;
                try { h = Scan(paths, "clipfiles", limit, out src); }
                catch (Exception e) { node.Say("Não consegui ler os arquivos copiados: " + e.Message); return; }
                if (h == null)
                {
                    node.Say("Os arquivos copiados passam de " + limit / 1048576 + " MB. Para enviar, arraste-os até o PC na janela do Transborda.");
                    return;
                }
                foreach (var l in links) { var link = l; Spawn(delegate { RunFiles(link, h, src, () => gen != clipGen); }); }
            });
        }
        public void SendFiles(string peer, string[] paths)
        {
            var l = node.Get(peer);
            if (l == null) { node.Say("Esse PC está desconectado."); return; }
            Spawn(delegate
            {
                List<string> src;
                StreamHead h;
                try { h = Scan(paths, "files", long.MaxValue, out src); }
                catch (Exception e) { node.Say("Não consegui ler os arquivos: " + e.Message); return; }
                RunFiles(l, h, src, () => false);
            });
        }

        static StreamHead Scan(string[] paths, string kind, long limit, out List<string> src)
        {
            var h = new StreamHead { Kind = kind, Files = new List<FileEntry>() };
            src = new List<string>();
            var stack = new Stack<Tuple<string, string>>();
            foreach (var p in paths)
            {
                string full = Path.GetFullPath(p).TrimEnd('\\');
                string name = Path.GetFileName(full);
                stack.Push(Tuple.Create(full, string.IsNullOrEmpty(name) || name.EndsWith(":") ? "Unidade " + full[0] : name));
            }
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                string p = t.Item1.EndsWith(":") ? t.Item1 + "\\" : t.Item1;
                var at = File.GetAttributes(p);
                if ((at & FileAttributes.Directory) != 0)
                {
                    h.Files.Add(new FileEntry { Path = t.Item2, Dir = true });
                    src.Add(p);
                    foreach (var c in Directory.GetFileSystemEntries(p))
                        // Junções e links de pasta podem formar ciclos.
                        if ((File.GetAttributes(c) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != (FileAttributes.ReparsePoint | FileAttributes.Directory))
                            stack.Push(Tuple.Create(c, t.Item2 + "\\" + Path.GetFileName(c)));
                }
                else
                {
                    long len = new FileInfo(p).Length;
                    h.Files.Add(new FileEntry { Path = t.Item2, Size = len });
                    src.Add(p);
                    h.Total += len;
                }
                if (h.Total > limit) return null;
                if (h.Files.Count > 50000) throw new IOException("são mais de 50 mil itens; compacte em um .zip antes");
            }
            return h;
        }

        void RunFiles(Link l, StreamHead h, List<string> src, Func<bool> cancel)
        {
            string top = h.Files[0].Path;
            int tops = h.Files.Count(f => f.Path.IndexOf('\\') < 0);
            string label = "Enviando " + (tops > 1 ? tops + " itens" : top) + " para " + l.Info.Name;
            Exception err = Run(l, h, () => new FilesStream(h.Files, src), label, cancel);
            if (err != null) node.Say("Falha no envio para " + l.Info.Name + ": " + err.Message);
            else if (h.Kind == "files") node.Say((tops > 1 ? tops + " itens enviados" : top + " enviado") + " para " + l.Info.Name + ".");
        }

        /// Devolve null em caso de sucesso ou de cancelamento por uma cópia mais nova.
        Exception Run(Link l, StreamHead h, Func<Stream> open, string label, Func<bool> cancel)
        {
            int sid = Interlocked.Increment(ref nextId);
            var o = new Out { L = l };
            lock (gate) outs[sid] = o;
            var prog = new Progress { Text = label };
            active[o] = prog;
            try
            {
                if (h.Kind == "clip" && h.Total > ClipMax) return null;
                byte[] head = Msg.Text(M.StreamBegin, sid + "|" + Json.To(h));
                if (head.Length > SecureChannel.MaxFrame) throw new IOException("são itens demais; compacte em um .zip antes");
                if (!l.SendBulk(head)) throw new IOException("conexão perdida");
                long sent = 0;
                using (var s = open())
                {
                    while (sent < h.Total)
                    {
                        lock (gate)
                        {
                            while (sent - o.Acked >= Window && !o.Failed && !l.Closed) Monitor.Wait(gate, 1000);
                            if (o.Failed) throw new IOException(o.Error);
                            prog.Fraction = (double)o.Acked / h.Total;
                        }
                        if (cancel()) { l.SendBulk(Msg.Ints(M.StreamCancel, sid)); return null; }
                        var b = new byte[5 + (int)Math.Min(Chunk, h.Total - sent)];
                        b[0] = (byte)M.StreamData;
                        BitConverter.GetBytes(sid).CopyTo(b, 1);
                        int n = s.Read(b, 5, b.Length - 5);
                        if (n <= 0) throw new IOException("o arquivo mudou durante o envio");
                        if (n < b.Length - 5) Array.Resize(ref b, 5 + n);
                        if (!l.SendBulk(b)) throw new IOException("conexão perdida");
                        sent += n;
                    }
                }
                lock (gate)
                {
                    while (!o.Done && !o.Failed && !l.Closed) { prog.Fraction = h.Total == 0 ? 1 : (double)o.Acked / h.Total; Monitor.Wait(gate, 1000); }
                    if (o.Failed) throw new IOException(o.Error);
                    if (!o.Done) throw new IOException("conexão perdida");
                }
                return null;
            }
            catch (Exception e)
            {
                if (!o.Failed) l.SendBulk(Msg.Ints(M.StreamCancel, sid));
                return e;
            }
            finally
            {
                lock (gate) outs.Remove(sid);
                Progress x;
                active.TryRemove(o, out x);
            }
        }

        /// Concatena o conteúdo dos arquivos, com exatamente os tamanhos anunciados.
        class FilesStream : MemoryStream
        {
            readonly List<FileEntry> f; readonly List<string> src;
            int i = -1; long left; FileStream cur;
            public FilesStream(List<FileEntry> f, List<string> src) { this.f = f; this.src = src; }
            public override int Read(byte[] b, int off, int n)
            {
                while (left == 0)
                {
                    if (cur != null) { cur.Dispose(); cur = null; }
                    if (++i >= f.Count) return 0;
                    if (f[i].Dir || f[i].Size == 0) continue;
                    cur = new FileStream(src[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 17, FileOptions.SequentialScan);
                    left = f[i].Size;
                }
                int r = cur.Read(b, off, (int)Math.Min(n, left));
                left -= r;
                return r;
            }
            protected override void Dispose(bool d) { if (cur != null) cur.Dispose(); base.Dispose(d); }
        }

        // ---------- recebimento ----------
        public void Handle(Link l, byte[] m)
        {
            In r;
            switch ((M)m[0])
            {
                case M.StreamBegin:
                    string t = Msg.Text(m);
                    int bar = t.IndexOf('|');
                    int sid = int.Parse(t.Substring(0, bar));
                    r = new In { L = l, H = Json.From<StreamHead>(t.Substring(bar + 1)) };
                    lock (gate) ins[l.Uid + "/" + sid] = r;
                    Spawn(delegate { Receive(r, sid); });
                    break;
                case M.StreamData:
                    lock (gate) ins.TryGetValue(l.Uid + "/" + Msg.Int(m, 0), out r);
                    if (r != null) try { r.Q.Add(m); } catch (InvalidOperationException) { }
                    break;
                case M.StreamCancel:
                    lock (gate) ins.TryGetValue(l.Uid + "/" + Msg.Int(m, 0), out r);
                    if (r != null) r.Q.CompleteAdding();
                    break;
                case M.StreamAck:
                    lock (gate)
                    {
                        Out o;
                        if (outs.TryGetValue(Msg.Int(m, 0), out o) && o.L == l) { o.Acked = BitConverter.ToInt64(m, 5); Monitor.PulseAll(gate); }
                    }
                    break;
                case M.StreamDone:
                    string d = Msg.Text(m);
                    int b2 = d.IndexOf('|');
                    lock (gate)
                    {
                        Out o;
                        if (outs.TryGetValue(int.Parse(d.Substring(0, b2)), out o) && o.L == l)
                        {
                            o.Error = d.Substring(b2 + 1);
                            if (o.Error.Length == 0) o.Done = true; else o.Failed = true;
                            Monitor.PulseAll(gate);
                        }
                    }
                    break;
            }
        }
        public void LinkClosed(Link l)
        {
            lock (gate)
            {
                foreach (var r in ins.Values.Where(x => x.L == l)) r.Q.CompleteAdding();
                Monitor.PulseAll(gate);
            }
        }

        void Receive(In r, int sid)
        {
            var prog = new Progress();
            active[r] = prog;
            string error = "";
            try
            {
                long got = 0;
                Action<int> ack = n =>
                {
                    got += n;
                    var a = new byte[13];
                    a[0] = (byte)M.StreamAck;
                    BitConverter.GetBytes(sid).CopyTo(a, 1);
                    BitConverter.GetBytes(got).CopyTo(a, 5);
                    r.L.Send(a);
                    prog.Fraction = r.H.Total == 0 ? 1 : (double)got / r.H.Total;
                };
                if (r.H.Kind == "clip")
                {
                    if (r.H.Total < 0 || r.H.Total > ClipMax) throw new IOException("área de transferência grande demais");
                    var ms = new MemoryStream();
                    while (ms.Length < r.H.Total)
                    {
                        byte[] b;
                        if (!r.Q.TryTake(out b, Timeout.Infinite)) throw new OperationCanceledException();
                        ms.Write(b, 5, b.Length - 5);
                        ack(b.Length - 5);
                    }
                    ClipReceived(ms.ToArray());
                }
                else ReceiveFiles(r, prog, ack);
            }
            catch (Exception e) { error = e is OperationCanceledException ? "cancelado" : e.Message; }
            finally
            {
                lock (gate) ins.Remove(r.L.Uid + "/" + sid);
                Progress x;
                active.TryRemove(r, out x);
            }
            r.L.Send(Msg.Text(M.StreamDone, sid + "|" + error));
        }

        void ReceiveFiles(In r, Progress prog, Action<int> ack)
        {
            bool clip = r.H.Kind == "clipfiles";
            if (r.H.Files == null || r.H.Files.Count == 0) throw new IOException("lista vazia");
            foreach (var f in r.H.Files) if (!SafePath(f.Path) || f.Size < 0) throw new IOException("nome de arquivo recusado: " + f.Path);
            string dir = clip ? Path.Combine(ClipDir, Guid.NewGuid().ToString("N")) : DownloadDir;
            Directory.CreateDirectory(dir);
            var tops = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var made = new List<string>();
            prog.Text = "Recebendo " + r.H.Files[0].Path.Split('\\')[0] + " de " + r.L.Info.Name;
            try
            {
                byte[] b = null;
                int off = 0;
                foreach (var f in r.H.Files)
                {
                    int cut = f.Path.IndexOf('\\');
                    string top = cut < 0 ? f.Path : f.Path.Substring(0, cut), real;
                    if (!tops.TryGetValue(top, out real))
                    {
                        real = Unique(dir, top);
                        tops[top] = real;
                        made.Add(real);
                    }
                    string path = cut < 0 ? real : real + f.Path.Substring(cut);
                    if (f.Dir) { Directory.CreateDirectory(path); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 17))
                    {
                        long left = f.Size;
                        while (left > 0)
                        {
                            if (b == null)
                            {
                                if (!r.Q.TryTake(out b, Timeout.Infinite)) throw new OperationCanceledException();
                                off = 5;
                            }
                            int n = (int)Math.Min(left, b.Length - off);
                            fs.Write(b, off, n);
                            off += n; left -= n;
                            if (off == b.Length) { ack(b.Length - 5); b = null; }
                        }
                    }
                }
            }
            catch
            {
                // Não deixa arquivo pela metade parecendo completo. Só apaga o que esta transferência criou.
                foreach (var p in made) try { if (Directory.Exists(p)) Directory.Delete(p, true); else File.Delete(p); } catch { }
                throw;
            }
            if (clip) ClipFilesReceived(made);
            else FilesReceived(r.L.Info.Name, made);
        }

        /// O nome vem de outro PC: nunca pode sair da pasta de destino.
        public static bool SafePath(string p)
        {
            if (string.IsNullOrEmpty(p) || p.Length > 2000) return false;
            foreach (var part in p.Split('\\'))
            {
                if (part.Length == 0 || part.Trim(' ', '.').Length == 0 || part.EndsWith(".") || part.EndsWith(" ")) return false;
                if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
                string stem = part.Split('.')[0].Trim().ToUpperInvariant();
                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                    (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]))) return false;
            }
            return true;
        }
        static string Unique(string dir, string name)
        {
            string p = Path.Combine(dir, name);
            for (int i = 2; File.Exists(p) || Directory.Exists(p); i++)
                p = Path.Combine(dir, Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name));
            return p;
        }
        public void CleanClipDir()
        {
            try
            {
                if (!Directory.Exists(ClipDir)) return;
                foreach (var d in Directory.GetDirectories(ClipDir))
                {
                    Guid g;
                    if (Guid.TryParseExact(Path.GetFileName(d), "N", out g) && Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-2)) Directory.Delete(d, true);
                }
            }
            catch { }
        }
    }
}
