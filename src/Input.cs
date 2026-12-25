using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Transborda
{
    /// Aplica neste PC o que outro PC envia.
    public interface ISink { void Move(int x, int y); void Button(int b, bool down); void Wheel(int d, bool h); void Key(int vk, int scan, bool ext, bool down); }

    public class WindowsSink : ISink
    {
        static void Send(Native.INPUT i) { Native.SendInput(1, new[] { i }, Marshal.SizeOf(typeof(Native.INPUT))); }
        static void Mouse(int dx, int dy, int data, uint flags)
        {
            var i = new Native.INPUT { type = 0 };
            i.u.m = new Native.MOUSEINPUT { dx = dx, dy = dy, data = unchecked((uint)data), flags = flags, extra = Native.Tag };
            Send(i);
        }
        public void Move(int x, int y)
        {
            int vx = Native.GetSystemMetrics(76), vy = Native.GetSystemMetrics(77);
            long w = Math.Max(1, Native.GetSystemMetrics(78)), h = Math.Max(1, Native.GetSystemMetrics(79));
            // Mira o centro do pixel: o Windows trunca ao converter de volta.
            Mouse((int)(((x - vx) * 65536L + 32768) / w), (int)(((y - vy) * 65536L + 32768) / h), 0, 0x8000 | 0x4000 | 0x0001);
        }
        public void Button(int b, bool down)
        {
            if (b <= 1 && Native.GetSystemMetrics(23) != 0) b = 1 - b; // botões invertidos neste PC
            if (b == 0) Mouse(0, 0, 0, down ? 0x02u : 0x04u);
            else if (b == 1) Mouse(0, 0, 0, down ? 0x08u : 0x10u);
            else if (b == 2) Mouse(0, 0, 0, down ? 0x20u : 0x40u);
            else if (b <= 4) Mouse(0, 0, b - 2, down ? 0x80u : 0x100u);
        }
        public void Wheel(int d, bool h) { Mouse(0, 0, d, h ? 0x1000u : 0x800u); }
        public void Key(int vk, int scan, bool ext, bool down)
        {
            if (vk <= 0 || vk > 254) return;
            var i = new Native.INPUT { type = 1 };
            i.u.k = new Native.KEYBDINPUT { vk = (ushort)vk, scan = (ushort)scan, flags = (ext ? 1u : 0) | (down ? 0 : 2u), extra = Native.Tag };
            Send(i);
        }
    }

    /// Só aceita comandos do PC que está no controle e solta tudo que ficou pressionado quando ele sai.
    public class Receiver
    {
        readonly ISink sink;
        readonly object gate = new object();
        readonly Dictionary<int, int[]> keys = new Dictionary<int, int[]>();
        readonly HashSet<int> buttons = new HashSet<int>();
        string from;
        public Receiver(ISink s) { sink = s; }
        public void Handle(string peer, byte[] m)
        {
            lock (gate)
            {
                var t = (M)m[0];
                if (t == M.Enter) { Release(); from = peer; EnsureCursorVisible(true); sink.Move(Msg.Int(m, 0), Msg.Int(m, 1)); return; }
                if (from != peer) return;
                switch (t)
                {
                    case M.Leave: Drop(peer); break;
                    case M.Move: sink.Move(Msg.Int(m, 0), Msg.Int(m, 1)); break;
                    case M.Wheel: sink.Wheel(Msg.Int(m, 0), Msg.Int(m, 1) != 0); break;
                    case M.Button:
                        int b = Msg.Int(m, 0); bool d = Msg.Int(m, 1) != 0;
                        if (d) buttons.Add(b); else buttons.Remove(b);
                        sink.Button(b, d); break;
                    case M.Key:
                        int vk = Msg.Int(m, 0), sc = Msg.Int(m, 1), ex = Msg.Int(m, 2); bool dn = Msg.Int(m, 3) != 0;
                        if (dn) keys[vk] = new[] { sc, ex }; else keys.Remove(vk);
                        sink.Key(vk, sc, ex != 0, dn); break;
                }
            }
        }
        public void Drop(string peer) { lock (gate) if (from == peer) { Release(); from = null; EnsureCursorVisible(false); } }
        void Release()
        {
            foreach (var k in keys) sink.Key(k.Key, k.Value[0], k.Value[1] != 0, false);
            foreach (int b in buttons) sink.Button(b, false);
            keys.Clear(); buttons.Clear();
        }

        // Sem nenhum mouse plugado o Windows esconde o cursor; ligar "Teclas do Mouse" enquanto controlado o mostra.
        Native.MOUSEKEYS saved; bool changed;
        void EnsureCursorVisible(bool on)
        {
            if (!(sink is WindowsSink)) return;
            uint size = (uint)Marshal.SizeOf(typeof(Native.MOUSEKEYS));
            if (on && !changed && Native.GetSystemMetrics(19) == 0)
            {
                saved = new Native.MOUSEKEYS { size = size };
                if (!Native.SystemParametersInfo(0x36, size, ref saved, 0) || (saved.flags & 1) != 0) return;
                var k = saved;
                k.flags = (k.flags | 0x3) & ~0x80u;
                if ((Control.IsKeyLocked(Keys.NumLock))) k.flags &= ~0x80u; else k.flags |= 0x80u;
                changed = Native.SystemParametersInfo(0x37, size, ref k, 0);
            }
            else if (!on && changed) { Native.SystemParametersInfo(0x37, size, ref saved, 0); changed = false; }
        }
    }

    public class InputHost : IRouterHost
    {
        readonly Node node;
        public readonly Router Router;
        public event Action StateChangedEvent = delegate { };
        Cover cover;
        Native.HookProc mouseProc, keyProc;
        Native.WinEventProc deskProc;
        IntPtr hMouse, hKey;
        int lastHook;
        Box[] screens = Native.Screens();
        volatile bool selfMove;
        public string HookError;

        /// Janelinha quase transparente que fica sob o cursor parado e o esconde.
        class Cover : Form
        {
            public Cover()
            {
                FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
                Opacity = 0.01; BackColor = Color.Black; Size = new Size(40, 40);
                Cursor = new Cursor(new Bitmap(32, 32).GetHicon());
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80 | 0x8; return p; } // NOACTIVATE, TOOLWINDOW, TOPMOST
            }
        }

        public InputHost(Node n) { node = n; Router = new Router(this, n.Cfg); }

        public void Start()
        {
            var ready = new ManualResetEvent(false);
            var t = new Thread(delegate()
            {
                cover = new Cover();
                var h = cover.Handle;
                mouseProc = OnMouse; keyProc = OnKey;
                Hook();
                deskProc = delegate { Router.Interrupted(); };
                Native.SetWinEventHook(0x20, 0x20, IntPtr.Zero, deskProc, 0, 0, 0); // troca de área de trabalho segura
                var timer = new System.Windows.Forms.Timer { Interval = 3000 };
                timer.Tick += delegate { Watchdog(); };
                timer.Start();
                ready.Set();
                Application.Run();
            }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "entrada" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            ready.WaitOne();
            SystemEvents.DisplaySettingsChanged += delegate { screens = Native.Screens(); node.ScreensChanged(); };
            SystemEvents.SessionSwitch += delegate { Router.Interrupted(); };
        }
        public void Stop()
        {
            Router.Interrupted();
            if (cover != null) try { cover.Invoke((Action)Unhook); } catch { }
        }
        void Hook()
        {
            IntPtr mod = Native.GetModuleHandle(null);
            hMouse = Native.SetWindowsHookEx(14, mouseProc, mod, 0);
            hKey = Native.SetWindowsHookEx(13, keyProc, mod, 0);
            HookError = hMouse == IntPtr.Zero || hKey == IntPtr.Zero ? "O Windows não deixou capturar o mouse e o teclado." : null;
            lastHook = Environment.TickCount;
        }
        void Unhook() { Native.UnhookWindowsHookEx(hMouse); Native.UnhookWindowsHookEx(hKey); }
        /// O Windows remove em silêncio ganchos que demoram a responder. Se há entrada e não a vemos, reinstala.
        void Watchdog()
        {
            var li = new Native.LASTINPUT { size = 8 };
            if (Native.GetLastInputInfo(ref li) && unchecked((int)li.time - lastHook) > 1500) { Unhook(); Hook(); }
        }

        IntPtr OnMouse(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                lastHook = Environment.TickCount;
                try
                {
                    var m = (Native.MSLL)Marshal.PtrToStructure(l, typeof(Native.MSLL));
                    if (!selfMove && m.extra != Native.Tag && Mouse((int)w, m)) return new IntPtr(1);
                }
                catch { }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }
        bool Mouse(int msg, Native.MSLL m)
        {
            int hi = m.data >> 16;
            switch (msg)
            {
                case 0x200:
                    Native.POINT c;
                    Native.GetCursorPos(out c);
                    return Router.OnMove(m.pt.X, m.pt.Y, c.X, c.Y);
                case 0x201: case 0x202: return Router.OnButton(0, msg == 0x201);
                case 0x204: case 0x205: return Router.OnButton(1, msg == 0x204);
                case 0x207: case 0x208: return Router.OnButton(2, msg == 0x207);
                case 0x20B: case 0x20C: return Router.OnButton(2 + hi, msg == 0x20B);
                case 0x20A: return Router.OnWheel(hi, false);
                case 0x20E: return Router.OnWheel(hi, true);
            }
            return false;
        }
        IntPtr OnKey(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                lastHook = Environment.TickCount;
                try
                {
                    var k = (Native.KBLL)Marshal.PtrToStructure(l, typeof(Native.KBLL));
                    if (k.extra != Native.Tag)
                    {
                        // Ctrl falso que o Windows cria junto com AltGr: o outro PC cria o dele.
                        if (k.vk == 0xA2 && (k.scan & 0x200) != 0) { if (Router.Active != null) return new IntPtr(1); }
                        else if (Router.OnKey(k.vk, k.scan, (k.flags & 1) != 0, (k.flags & 0x80) != 0)) return new IntPtr(1);
                    }
                }
                catch { }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, w, l);
        }

        // ---------- IRouterHost ----------
        public Box[] LocalScreens() { return screens; }
        public Box[] PeerScreens(string id) { var l = node.Get(id); return l == null ? null : l.Screens; }
        public LayoutState Layout() { return node.LayoutCopy(); }
        public void Send(string id, byte[] m) { var l = node.Get(id); if (l != null) l.Send(m); }
        public void SetCursor(int x, int y) { selfMove = true; try { Native.SetCursorPos(x, y); } finally { selfMove = false; } }
        public void BeginRemote()
        {
            var p = screens[0];
            int x = (p.L + p.R) / 2, y = (p.T + p.B) / 2;
            SetCursor(x, y);
            Ui(delegate
            {
                if (Router.Active == null) return;
                Native.SetThreadExecutionState(0x80000003); // este PC não entra em espera enquanto controla outro
                cover.Show();
                Native.SetWindowPos(cover.Handle, new IntPtr(-1), x - 20, y - 20, 40, 40, 0x10);
                SetCursor(x + 1, y);
            });
        }
        public void EndRemote()
        {
            Ui(delegate { if (Router.Active != null) return; Native.SetThreadExecutionState(0x80000000); cover.Hide(); });
        }
        void Ui(Action a) { try { if (cover != null) cover.BeginInvoke(a); } catch (InvalidOperationException) { } }
        public bool KeyIsDown(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }
        public bool Fullscreen()
        {
            IntPtr h = Native.GetForegroundWindow();
            Native.RECT r;
            if (h == IntPtr.Zero || !Native.GetWindowRect(h, out r)) return false;
            var s = new StringBuilder(64);
            Native.GetClassName(h, s, 64);
            string c = s.ToString();
            if (c == "Progman" || c == "WorkerW") return false;
            return screens.Any(b => r.L <= b.L && r.T <= b.T && r.R >= b.R && r.B >= b.B && (r.L == b.L && r.T == b.T));
        }
        public int Now() { return Environment.TickCount; }
        public void StateChanged() { ThreadPool.QueueUserWorkItem(delegate { StateChangedEvent(); }); }
    }
}
