using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Transborda
{
    /// Sincroniza a área de transferência copiando os bytes de cada formato, sem converter nada.
    public class ClipSync
    {
        const uint Dib = 8, UText = 13, HDrop = 15;
        static readonly string[] Named = { "Rich Text Format", "HTML Format", "PNG" };
        readonly Node node;
        readonly uint marker, dropEffect, exclude, history;
        Win win;

        class Win : NativeWindow
        {
            public Action OnChange;
            public Win() { CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); }
            protected override void WndProc(ref Message m) { if (m.Msg == 0x31D) OnChange(); base.WndProc(ref m); }
        }

        public ClipSync(Node n)
        {
            node = n;
            marker = Native.RegisterClipboardFormat("Transborda.Origem");
            dropEffect = Native.RegisterClipboardFormat("Preferred DropEffect");
            exclude = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
            history = Native.RegisterClipboardFormat("CanUploadToCloudClipboard");
        }

        System.Windows.Forms.Timer debounce;
        Control sync;
        public void Start()
        {
            var ready = new ManualResetEvent(false);
            var t = new Thread(delegate()
            {
                sync = new Control(); var h = sync.Handle;
                // Vários programas gravam a mesma cópia em etapas; espera assentar antes de ler.
                debounce = new System.Windows.Forms.Timer { Interval = 120 };
                debounce.Tick += delegate { debounce.Stop(); try { Read(); } catch { } };
                win = new Win { OnChange = delegate { debounce.Stop(); debounce.Start(); } };
                Native.AddClipboardFormatListener(win.Handle);
                ready.Set();
                Application.Run();
            }) { IsBackground = true, Name = "clipboard" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.WaitOne();
            node.Transfers.ClipReceived += b => { if (node.Cfg.ShareClipboard) sync.BeginInvoke((Action)delegate { Write(Unpack(b)); }); };
            node.Transfers.ClipFilesReceived += f =>
            {
                if (node.Cfg.ShareClipboard && node.Cfg.ShareClipboardFiles) sync.BeginInvoke((Action)delegate { WriteFiles(f); });
            };
        }

        bool Open()
        {
            for (int i = 0; i < 12; i++) { if (Native.OpenClipboard(win.Handle)) return true; Thread.Sleep(25); }
            return false;
        }
        static byte[] Get(uint f)
        {
            if (!Native.IsClipboardFormatAvailable(f)) return null;
            IntPtr h = Native.GetClipboardData(f);
            if (h == IntPtr.Zero) return null;
            long n = (long)Native.GlobalSize(h);
            IntPtr p = Native.GlobalLock(h);
            if (p == IntPtr.Zero || n <= 0 || n > 128L * 1024 * 1024) { if (p != IntPtr.Zero) Native.GlobalUnlock(h); return null; }
            try { var b = new byte[n]; Marshal.Copy(p, b, 0, (int)n); return b; } finally { Native.GlobalUnlock(h); }
        }
        static void Put(uint f, byte[] b)
        {
            IntPtr h = Native.GlobalAlloc(2, new UIntPtr((uint)b.Length));
            if (h == IntPtr.Zero) return;
            IntPtr p = Native.GlobalLock(h);
            Marshal.Copy(b, 0, p, b.Length);
            Native.GlobalUnlock(h);
            if (Native.SetClipboardData(f, h) == IntPtr.Zero) Native.GlobalFree(h);
        }

        void Read()
        {
            if (!node.Cfg.ShareClipboard || node.Links().Count == 0) return;
            var data = new Dictionary<string, byte[]>();
            byte[] drop = null;
            if (!Open()) return;
            try
            {
                if (Native.IsClipboardFormatAvailable(marker) || Native.IsClipboardFormatAvailable(exclude)) return;
                byte[] h = Get(history); // gerenciadores de senha gravam 0 aqui
                if (h != null && h.Length >= 4 && BitConverter.ToInt32(h, 0) == 0) return;
                drop = Get(HDrop);
                if (drop == null)
                {
                    byte[] b = Get(UText);
                    if (b != null) data["text"] = b;
                    foreach (var n in Named) { b = Get(Native.RegisterClipboardFormat(n)); if (b != null) data[n] = b; }
                    b = Get(Dib);
                    if (b != null) data["dib"] = b;
                }
            }
            finally { Native.CloseClipboard(); }
            if (drop != null)
            {
                if (node.Cfg.ShareClipboardFiles) node.Transfers.SendClipFiles(ParseDrop(drop), node.Cfg.ClipboardFilesLimitMB * 1048576L);
            }
            else if (data.Count > 0) ThreadPool.QueueUserWorkItem(delegate { node.Transfers.SendClip(Pack(data)); });
        }
        void Write(Dictionary<string, byte[]> data)
        {
            if (data.Count == 0 || !Open()) return;
            try
            {
                Native.EmptyClipboard();
                foreach (var k in data)
                    if (k.Key == "text") Put(UText, k.Value);
                    else if (k.Key == "dib") Put(Dib, k.Value);
                    else if (Named.Contains(k.Key)) Put(Native.RegisterClipboardFormat(k.Key), k.Value);
                Put(marker, new byte[] { 1 });
            }
            finally { Native.CloseClipboard(); }
        }
        void WriteFiles(List<string> files)
        {
            if (!Open()) return;
            try
            {
                Native.EmptyClipboard();
                Put(HDrop, BuildDrop(files));
                Put(dropEffect, BitConverter.GetBytes(1)); // copiar
                Put(marker, new byte[] { 1 });
            }
            finally { Native.CloseClipboard(); }
        }

        public static byte[] BuildDrop(IEnumerable<string> files)
        {
            var b = new byte[20];
            b[0] = 20; b[16] = 1;
            return b.Concat(Encoding.Unicode.GetBytes(string.Join("\0", files) + "\0\0")).ToArray();
        }
        public static string[] ParseDrop(byte[] b)
        {
            int off = BitConverter.ToInt32(b, 0);
            var e = BitConverter.ToInt32(b, 16) != 0 ? Encoding.Unicode : Encoding.Default;
            string s = e.GetString(b, off, b.Length - off);
            int end = s.IndexOf("\0\0", StringComparison.Ordinal);
            return (end < 0 ? s : s.Substring(0, end)).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }
        public static byte[] Pack(Dictionary<string, byte[]> d)
        {
            var ms = new MemoryStream();
            using (var z = new DeflateStream(ms, CompressionLevel.Fastest, true))
            using (var w = new BinaryWriter(z))
            {
                w.Write(d.Count);
                foreach (var k in d) { w.Write(k.Key); w.Write(k.Value.Length); w.Write(k.Value); }
            }
            return ms.ToArray();
        }
        public static Dictionary<string, byte[]> Unpack(byte[] b)
        {
            var d = new Dictionary<string, byte[]>();
            using (var r = new BinaryReader(new DeflateStream(new MemoryStream(b), CompressionMode.Decompress)))
            {
                int n = r.ReadInt32();
                for (int i = 0; i < n && i < 16; i++)
                {
                    string k = r.ReadString();
                    int len = r.ReadInt32();
                    if (len < 0 || len > 128 * 1024 * 1024) throw new IOException("tamanho inválido");
                    d[k] = r.ReadBytes(len);
                }
            }
            return d;
        }
    }
}
