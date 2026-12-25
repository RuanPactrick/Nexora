using System;
using System.Collections.Generic;
using System.Linq;

namespace Transborda
{
    public interface IRouterHost
    {
        Box[] LocalScreens();
        Box[] PeerScreens(string id); // null = desconectado
        LayoutState Layout();
        void Send(string id, byte[] msg);
        void SetCursor(int x, int y);
        void BeginRemote();
        void EndRemote();
        bool KeyIsDown(int vk);
        bool Fullscreen();
        int Now();
        void StateChanged();
    }

    /// Decide para qual PC vão o mouse e o teclado. Não toca no Windows, por isso dá para testar.
    public class Router
    {
        readonly object gate = new object();
        readonly IRouterHost host;
        readonly Config cfg;
        readonly string self;
        string active;      // PC que este teclado/mouse está controlando (null = este)
        string controller;  // PC que está controlando este
        Box[] screens;      // telas do PC ativo
        int rx, ry;
        bool locked;
        int pushSince = -1, pushDir = -1, lastPush, lastPos;
        readonly HashSet<int> phys = new HashSet<int>(), localKeys = new HashSet<int>(), remoteKeys = new HashSet<int>(), eatUp = new HashSet<int>();
        readonly Dictionary<int, int[]> remoteKeyInfo = new Dictionary<int, int[]>();
        readonly HashSet<int> localButtons = new HashSet<int>(), remoteButtons = new HashSet<int>();

        public Router(IRouterHost h, Config c) { host = h; cfg = c; self = c.MachineId; }
        public string Active { get { lock (gate) return active; } }
        public string Controller { get { lock (gate) return controller; } }
        public bool Locked { get { lock (gate) return locked; } set { lock (gate) locked = value; host.StateChanged(); } }

        const int Left = 0, Right = 1, Up = 2, Down = 3;

        /// x,y: onde o Windows quer pôr o cursor; cx,cy: onde ele está. Devolve true para engolir o evento.
        public bool OnMove(int x, int y, int cx, int cy)
        {
            lock (gate)
            {
                if (active == null)
                {
                    var scr = host.LocalScreens();
                    if (controller != null && host.Now() - lastPos > 25)
                    {
                        lastPos = host.Now();
                        host.Send(controller, Msg.Ints(M.LocalPos, x, y));
                    }
                    if (scr.Any(b => b.Has(x, y))) { pushDir = -1; return false; }
                    return localButtons.Count == 0 && TryLeave(scr, x, y, cx, cy);
                }
                int nx = rx + (x - cx), ny = ry + (y - cy);
                if (nx == rx && ny == ry) return true;
                if (!screens.Any(b => b.Has(nx, ny)))
                {
                    if (remoteButtons.Count == 0 && TryLeave(screens, nx, ny, rx, ry)) return true;
                    Clamp(Nearest(screens, rx, ry), ref nx, ref ny);
                }
                else pushDir = -1;
                if (nx != rx || ny != ry) { rx = nx; ry = ny; host.Send(active, Msg.Ints(M.Move, rx, ry)); }
                return true;
            }
        }
        public bool OnButton(int b, bool down)
        {
            lock (gate)
            {
                if (active == null)
                {
                    if (down) localButtons.Add(b); else localButtons.Remove(b);
                    return false;
                }
                if (!down && localButtons.Remove(b)) return false;
                if (down) remoteButtons.Add(b); else if (!remoteButtons.Remove(b)) return true;
                host.Send(active, Msg.Ints(M.Button, b, down ? 1 : 0));
                return true;
            }
        }
        public bool OnWheel(int delta, bool horizontal)
        {
            lock (gate)
            {
                if (active == null) return false;
                host.Send(active, Msg.Ints(M.Wheel, delta, horizontal ? 1 : 0));
                return true;
            }
        }
        public bool OnKey(int vk, int scan, bool ext, bool up)
        {
            lock (gate)
            {
                if (up)
                {
                    phys.Remove(vk);
                    if (eatUp.Remove(vk)) return true;
                    if (localKeys.Remove(vk)) return false;
                    if (active == null) return false;
                    if (remoteKeys.Remove(vk)) { remoteKeyInfo.Remove(vk); host.Send(active, Msg.Ints(M.Key, vk, scan, ext ? 1 : 0, 0)); }
                    return true;
                }
                phys.Add(vk);
                if (eatUp.Contains(vk)) return true; // repetição de um atalho já tratado
                if (Hotkey(vk)) { eatUp.Add(vk); return true; }
                if (active == null) { localKeys.Add(vk); return false; }
                if (localKeys.Contains(vk))
                {
                    if (host.KeyIsDown(vk)) return true; // já estava pressionada antes de trocar de PC
                    localKeys.Remove(vk);
                }
                remoteKeys.Add(vk);
                remoteKeyInfo[vk] = new[] { scan, ext ? 1 : 0 };
                host.Send(active, Msg.Ints(M.Key, vk, scan, ext ? 1 : 0, 1));
                return true;
            }
        }
        bool Hotkey(int vk)
        {
            bool ctrl = phys.Contains(0xA2) || phys.Contains(0xA3), alt = phys.Contains(0xA4) || phys.Contains(0xA5);
            if (!ctrl || !alt) return false;
            if (vk == 0x24) { Jump(self); return true; }             // Home: voltar para este PC
            if (vk == 0x7B) { locked = !locked; host.StateChanged(); return true; } // F12: prender/soltar
            if (vk >= 0x70 && vk <= 0x77)                             // F1..F8: ir para o PC n
            {
                var order = host.Layout().Order();
                int i = vk - 0x70;
                if (i >= order.Count) return false;
                Jump(order[i]);
                return true;
            }
            return false;
        }

        public void GoTo(string id) { lock (gate) Jump(id); }
        void Jump(string id)
        {
            if (id == (active ?? self)) return;
            var scr = id == self ? host.LocalScreens() : host.PeerScreens(id);
            if (scr != null) Switch(id, scr, (scr[0].L + scr[0].R) / 2, (scr[0].T + scr[0].B) / 2);
        }

        bool TryLeave(Box[] scr, int x, int y, int cx, int cy)
        {
            if (locked) return false;
            var m = Nearest(scr, cx, cy);
            int ox = x < m.L ? m.L - x : x >= m.R ? x - m.R + 1 : 0;
            int oy = y < m.T ? m.T - y : y >= m.B ? y - m.B + 1 : 0;
            if (ox == 0 && oy == 0) return false;
            int dir = ox >= oy ? (x < m.L ? Left : Right) : (y < m.T ? Up : Down);
            var u = Box.Union(scr);
            if (cfg.BlockCorners)
            {
                int along = dir <= Right ? cy : cx, lo = dir <= Right ? m.T : m.L, hi = dir <= Right ? m.B : m.R;
                int z = Math.Min(60, (hi - lo) / 10);
                if (along < lo + z || along >= hi - z) return false;
            }
            string to = Neighbor(active ?? self, dir);
            if (to == null) return false;
            int now = host.Now();
            if (cfg.EdgeDelayMs > 0)
            {
                // Precisa continuar empurrando a borda; parar por 300 ms recomeça a contagem.
                if (pushDir != dir || now - lastPush > 300) { pushDir = dir; pushSince = now; }
                lastPush = now;
                if (now - pushSince < cfg.EdgeDelayMs) return false;
            }
            if (cfg.SkipFullscreen && active == null && host.Fullscreen()) return false;
            var dst = to == self ? host.LocalScreens() : host.PeerScreens(to);
            if (dst == null) return false;
            var d = Box.Union(dst);
            double fy = (double)(cy - u.T) / (u.B - u.T), fx = (double)(cx - u.L) / (u.R - u.L);
            int ex = d.L + (int)(fx * (d.R - d.L)), ey = d.T + (int)(fy * (d.B - d.T));
            if (dir == Left) ex = d.R - 1;
            if (dir == Right) ex = d.L;
            if (dir == Up) ey = d.B - 1;
            if (dir == Down) ey = d.T;
            // Com monitores desalinhados, entra pelo monitor mais perto desse ponto.
            Clamp(Nearest(dst, ex, ey), ref ex, ref ey);
            Switch(to, dst, ex, ey);
            return true;
        }

        string Neighbor(string from, int dir)
        {
            var cells = host.Layout().Cells;
            int[] c;
            if (!cells.TryGetValue(from, out c)) return null;
            int axis = dir <= Right ? 0 : 1, sign = dir == Left || dir == Up ? -1 : 1;
            var line = cells.Where(k => k.Key != from && k.Value[1 - axis] == c[1 - axis] && (k.Key == self || host.PeerScreens(k.Key) != null))
                .Select(k => new { k.Key, D = (k.Value[axis] - c[axis]) * sign }).ToList();
            var next = line.Where(k => k.D > 0).OrderBy(k => k.D).FirstOrDefault();
            if (next == null && cfg.Wrap) next = line.Where(k => k.D < 0).OrderBy(k => k.D).FirstOrDefault();
            return next == null ? null : next.Key;
        }

        void Switch(string to, Box[] scr, int x, int y)
        {
            string from = active;
            pushDir = -1;
            if (from != null) ReleaseRemote(true);
            if (to == self)
            {
                active = null;
                host.SetCursor(x, y);
                host.EndRemote();
            }
            else
            {
                active = to; screens = scr; rx = x; ry = y;
                if (controller != null) { controller = null; }
                if (from == null)
                {
                    localKeys.RemoveWhere(k => !host.KeyIsDown(k));
                    host.BeginRemote();
                }
                host.Send(to, Msg.Ints(M.Enter, x, y));
            }
            host.StateChanged();
        }
        void ReleaseRemote(bool leave)
        {
            foreach (int k in remoteKeys) host.Send(active, Msg.Ints(M.Key, k, remoteKeyInfo[k][0], remoteKeyInfo[k][1], 0));
            foreach (int b in remoteButtons) host.Send(active, Msg.Ints(M.Button, b, 0));
            remoteKeys.Clear(); remoteKeyInfo.Clear(); remoteButtons.Clear();
            if (leave) host.Send(active, new[] { (byte)M.Leave });
        }
        /// Volta para este PC sem escolher a posição do cursor.
        void Home(bool leave)
        {
            if (active == null) return;
            ReleaseRemote(leave);
            active = null;
            host.EndRemote();
            host.StateChanged();
        }

        // ---------- eventos da rede ----------
        public void PeerEntered(string id) { lock (gate) { Home(true); controller = id; host.StateChanged(); } }
        public void PeerLeft(string id) { lock (gate) if (controller == id) { controller = null; host.StateChanged(); } }
        public void PeerLost(string id)
        {
            lock (gate)
            {
                if (active == id) Home(false);
                if (controller == id) { controller = null; host.StateChanged(); }
            }
        }
        public void PeerMovedItself(string id, int x, int y)
        {
            lock (gate) if (active == id) { Clamp(Nearest(screens, x, y), ref x, ref y); rx = x; ry = y; }
        }
        public void PeerScreensChanged(string id) { lock (gate) if (active == id) screens = host.PeerScreens(id) ?? screens; }
        /// Sessão bloqueada ou Ctrl+Alt+Del: o gancho perde eventos, então o estado das teclas é descartado.
        public void Interrupted()
        {
            lock (gate) { Home(true); phys.Clear(); localKeys.Clear(); eatUp.Clear(); localButtons.Clear(); }
        }

        static Box Nearest(Box[] scr, int x, int y)
        {
            return scr.OrderBy(b =>
            {
                long dx = x < b.L ? b.L - x : x >= b.R ? x - b.R + 1 : 0, dy = y < b.T ? b.T - y : y >= b.B ? y - b.B + 1 : 0;
                return dx * dx + dy * dy;
            }).First();
        }
        static void Clamp(Box b, ref int x, ref int y)
        {
            x = Math.Max(b.L, Math.Min(b.R - 1, x));
            y = Math.Max(b.T, Math.Min(b.B - 1, y));
        }
    }
}
