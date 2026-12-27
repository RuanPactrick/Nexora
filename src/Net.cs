using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Nexora
{
    public enum M : byte
    {
        Hello = 1, Ping = 2, Pong = 3,
        Enter = 10, Leave = 11, Move = 12, Button = 13, Wheel = 14, Key = 15, LocalPos = 16,
        Layout = 20, Lock = 21,
        StreamBegin = 30, StreamData = 31, StreamAck = 32, StreamDone = 33, StreamCancel = 34
    }

    public static class Msg
    {
        public static byte[] Ints(M t, params int[] v)
        {
            var b = new byte[1 + 4 * v.Length];
            b[0] = (byte)t;
            for (int i = 0; i < v.Length; i++) BitConverter.GetBytes(v[i]).CopyTo(b, 1 + 4 * i);
            return b;
        }
        public static int Int(byte[] m, int i) { return BitConverter.ToInt32(m, 1 + 4 * i); }
        public static byte[] Text(M t, string s)
        {
            var u = Encoding.UTF8.GetBytes(s);
            var b = new byte[1 + u.Length];
            b[0] = (byte)t;
            u.CopyTo(b, 1);
            return b;
        }
        public static string Text(byte[] m) { return Encoding.UTF8.GetString(m, 1, m.Length - 1); }
    }

    public struct Box
    {
        public int L, T, R, B;
        public Box(int l, int t, int r, int b) { L = l; T = t; R = r; B = b; }
        public bool Has(int x, int y) { return x >= L && x < R && y >= T && y < B; }
        public static Box Union(Box[] a) { return new Box(a.Min(r => r.L), a.Min(r => r.T), a.Max(r => r.R), a.Max(r => r.B)); }
    }

    public class Hello
    {
        public string Name { get; set; }
        public int Port { get; set; }
        public string Mac { get; set; }
        public int[][] Screens { get; set; }
        public string[] Addrs { get; set; } // IPs deste PC; null em versões antigas
        public Box[] Boxes()
        {
            var l = (Screens ?? new int[0][]).Where(s => s != null && s.Length == 4 && s[2] > s[0] && s[3] > s[1])
                .Select(s => new Box(s[0], s[1], s[2], s[3])).ToArray();
            return l.Length > 0 ? l : new[] { new Box(0, 0, 1920, 1080) };
        }
    }

    /// Uma conexão autenticada. Entrada tem prioridade sobre arquivos, então transferir não trava o mouse.
    public class Link
    {
        public readonly SecureChannel Channel;
        public readonly TcpClient Tcp;
        public readonly bool Dialed;
        public Hello Info;
        public byte[] Key;
        static int uids;
        public readonly int Uid = Interlocked.Increment(ref uids);
        public volatile Box[] Screens;
        public volatile int LatencyMs = -1;
        public int LastSeen = Environment.TickCount;
        public string Local, Remote;
        public int Rank; // 0: rede local; 1: caminho longo, como Tailscale ou internet
        readonly LinkedList<byte[]> hi = new LinkedList<byte[]>();
        readonly Queue<byte[]> lo = new Queue<byte[]>();
        readonly object q = new object();
        volatile bool closed;
        public string Id { get { return Channel.PeerId; } }
        public bool Closed { get { return closed; } }

        public Link(TcpClient t, SecureChannel c, bool dialed, Hello info)
        {
            Tcp = t; Channel = c; Dialed = dialed; Info = info; Screens = info.Boxes();
            Local = ((IPEndPoint)t.Client.LocalEndPoint).Address.ToString();
            Remote = ((IPEndPoint)t.Client.RemoteEndPoint).Address.ToString();
        }
        public void StartWriter() { new Thread(WriteLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "rede-escrita" }.Start(); }

        public void Send(byte[] m)
        {
            lock (q)
            {
                if (closed) return;
                if (m[0] == (byte)M.Move && hi.Last != null && hi.Last.Value[0] == (byte)M.Move) hi.Last.Value = m;
                else hi.AddLast(m);
                Monitor.PulseAll(q);
            }
        }
        /// Fila de volume: bloqueia quem envia quando está cheia.
        public bool SendBulk(byte[] m)
        {
            lock (q)
            {
                while (!closed && lo.Count >= 4) Monitor.Wait(q);
                if (closed) return false;
                lo.Enqueue(m);
                Monitor.PulseAll(q);
                return true;
            }
        }
        void WriteLoop()
        {
            try
            {
                while (true)
                {
                    byte[] m;
                    lock (q)
                    {
                        while (!closed && hi.Count == 0 && lo.Count == 0) Monitor.Wait(q);
                        if (closed) return;
                        if (hi.Count > 0) { m = hi.First.Value; hi.RemoveFirst(); }
                        else { m = lo.Dequeue(); Monitor.PulseAll(q); }
                    }
                    Channel.Write(m);
                }
            }
            catch { Close(); }
        }
        public void Close()
        {
            lock (q) { closed = true; Monitor.PulseAll(q); }
            try { Tcp.Close(); } catch { }
        }
    }

    public class Found
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public int Port { get; set; }
        public string Tag { get; set; }
        public string App { get; set; }
        public string Address;
        public int Seen;
    }

    public class Node
    {
        public const int DiscoveryPort = 15201;
        public readonly Config Cfg;
        public readonly Transfers Transfers;
        public Func<Box[]> GetScreens = delegate { return new[] { new Box(0, 0, 1920, 1080) }; };
        public event Action Changed = delegate { };
        public event Action<string> Notice = delegate { };
        public event Action<Link, byte[]> Input = delegate { };
        public event Action<string> PeerLost = delegate { };
        public event Action LockRequested = delegate { };

        readonly object gate = new object();
        readonly Dictionary<string, Link> links = new Dictionary<string, Link>();
        readonly Dictionary<string, Found> found = new Dictionary<string, Found>();
        readonly HashSet<string> dialing = new HashSet<string>();
        byte[] psk;
        volatile bool stop;
        int handshakes;
        TcpListener listener;
        UdpClient udp;
        public string ListenError;

        public Node(Config c) { Cfg = c; psk = PairCode.Key(c.Code); Transfers = new Transfers(this); }

        public void Start()
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, Cfg.Port);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start();
                Spawn(AcceptLoop, "rede-aceitar");
            }
            catch (SocketException e) { ListenError = "Não foi possível abrir a porta " + Cfg.Port + ": " + e.Message; }
            try
            {
                udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.EnableBroadcast = true;
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                Spawn(DiscoverLoop, "rede-descoberta");
            }
            catch (SocketException) { udp = null; }
            Spawn(TickLoop, "rede-relogio");
        }
        static void Spawn(ThreadStart f, string n) { new Thread(f) { IsBackground = true, Name = n }.Start(); }

        public void Stop()
        {
            stop = true;
            try { if (listener != null) listener.Stop(); } catch { }
            try { if (udp != null) udp.Close(); } catch { }
            foreach (var l in Links()) l.Close();
        }

        public List<Link> Links() { lock (gate) return links.Values.ToList(); }
        public Link Get(string id) { lock (gate) { Link l; return id != null && links.TryGetValue(id, out l) && !l.Closed ? l : null; } }
        public LayoutState LayoutCopy() { lock (gate) return Cfg.Layout.Clone(); }
        public List<PeerInfo> Peers() { lock (gate) return Cfg.Peers.ToList(); }
        /// PCs vistos na rede que ainda usam outro código.
        public List<Found> Strangers()
        {
            lock (gate) return found.Values.Where(f => Environment.TickCount - f.Seen < 15000 && f.Tag != PairCode.Tag(psk, f.Id)).ToList();
        }

        Hello MyHello()
        {
            return new Hello
            {
                Name = Cfg.Name, Port = Cfg.Port, Mac = MyMac(), Addrs = MyAddrs().Take(8).ToArray(),
                Screens = GetScreens().Select(b => new[] { b.L, b.T, b.R, b.B }).ToArray()
            };
        }
        static string MyMac()
        {
            try
            {
                var n = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(i => i.OperationalStatus == OperationalStatus.Up
                    && i.NetworkInterfaceType != NetworkInterfaceType.Loopback && i.GetPhysicalAddress().GetAddressBytes().Length == 6
                    && i.GetIPProperties().GatewayAddresses.Count > 0);
                return n == null ? "" : n.GetPhysicalAddress().ToString();
            }
            catch { return ""; }
        }
        public void ScreensChanged()
        {
            var m = Msg.Text(M.Hello, Json.To(MyHello()));
            foreach (var l in Links()) l.Send(m);
        }

        // ---------- conexões ----------
        void AcceptLoop()
        {
            while (!stop)
            {
                TcpClient t;
                try { t = listener.AcceptTcpClient(); } catch { if (stop) return; Thread.Sleep(200); continue; }
                if (Interlocked.Increment(ref handshakes) > 16) { Interlocked.Decrement(ref handshakes); t.Close(); continue; }
                Spawn(delegate
                {
                    Link l = null;
                    try { l = Establish(t, false, psk); }
                    catch { t.Close(); }
                    finally { Interlocked.Decrement(ref handshakes); }
                    if (l != null) RunLink(l);
                }, "rede-conexao");
            }
        }

        Link Establish(TcpClient t, bool client, byte[] key)
        {
            t.NoDelay = true;
            t.SendBufferSize = 64 * 1024;
            t.ReceiveTimeout = t.SendTimeout = 5000;
            // O prazo total impede que alguém segure a vaga mandando um byte por vez.
            using (new Timer(delegate { try { t.Close(); } catch { } }, null, 10000, Timeout.Infinite))
            {
                var ch = SecureChannel.Handshake(t.GetStream(), client, Cfg.MachineId, key);
                byte[] mine = Msg.Text(M.Hello, Json.To(MyHello()));
                if (client) ch.Write(mine);
                byte[] first = ch.Read(64 * 1024);
                if (first[0] != (byte)M.Hello) throw new IOException("protocolo");
                if (!client) ch.Write(mine);
                var link = new Link(t, ch, client, Json.From<Hello>(Msg.Text(first))) { Key = key };
                link.Rank = Math.Max(RankOf(link.Local), RankOf(link.Remote));
                t.ReceiveTimeout = 0; t.SendTimeout = 10000;
                return link;
            }
        }

        static TcpClient Connect(string address, int port, int ms)
        {
            var t = new TcpClient();
            try
            {
                if (!t.ConnectAsync(address, port).Wait(ms)) throw new TimeoutException();
                return t;
            }
            catch { t.Close(); throw; }
        }

        /// Se os dois lados discarem ao mesmo tempo, ambos ficam com a conexão iniciada pelo menor id.
        /// Uma conexão pela rede local sempre vence uma por caminho longo.
        bool Register(Link l)
        {
            Link old;
            lock (gate)
            {
                if (l.Key != psk) return false; // o código do grupo mudou durante a conexão
                links.TryGetValue(l.Id, out old);
                bool smallerDialed = l.Dialed == (string.CompareOrdinal(Cfg.MachineId, l.Id) < 0);
                // Sem notícia há 3 s (há um ping por segundo): o outro PC trocou de rede e já está voltando.
                bool alive = old != null && !old.Closed && Environment.TickCount - old.LastSeen < 3000;
                if (alive && (l.Rank > old.Rank || (l.Rank == old.Rank && !smallerDialed))) return false;
                links[l.Id] = l;
                var p = Cfg.Peers.FirstOrDefault(x => x.Id == l.Id);
                if (p == null) Cfg.Peers.Add(p = new PeerInfo { Id = l.Id });
                p.Name = Clean(l.Info.Name);
                p.Address = l.Remote;
                p.Port = l.Info.Port;
                Learn(p, l.Info);
                if (l.Dialed) p.Remember(l.Remote, true); // quem foi chamado pode estar vendo só o roteador do outro
                if (!string.IsNullOrEmpty(l.Info.Mac)) p.Mac = l.Info.Mac;
                EnsurePlaced();
                Cfg.Save();
            }
            if (old != null) old.Close();
            return true;
        }
        static void Learn(PeerInfo p, Hello h)
        {
            foreach (string s in (h.Addrs ?? new string[0]).Take(8))
            {
                IPAddress a;
                if (IPAddress.TryParse(s ?? "", out a) && a.AddressFamily == AddressFamily.InterNetwork
                    && (IsPrivate(a) || IsShared(a) || IPAddress.IsLoopback(a))) p.Remember(a.ToString(), false);
            }
        }
        static string Clean(string s)
        {
            s = new string((s ?? "").Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
            return s.Length == 0 ? "PC" : s;
        }
        void EnsurePlaced()
        {
            bool ch = Cfg.Layout.Place(Cfg.MachineId);
            foreach (var id in links.Keys) ch |= Cfg.Layout.Place(id);
            if (ch) { Cfg.Layout.Stamp++; Cfg.Layout.Author = Cfg.MachineId; }
        }

        void RunLink(Link l)
        {
            bool reg;
            try { reg = Register(l); } catch { reg = false; }
            if (!reg) { l.Close(); return; }
            l.StartWriter();
            BroadcastLayout();
            if (moved) { moved = false; Notice(Clean(l.Info.Name) + " reconectado."); }
            Changed();
            try
            {
                while (!stop)
                {
                    byte[] m = l.Channel.Read();
                    l.LastSeen = Environment.TickCount;
                    if (m.Length > 0) Handle(l, m);
                }
            }
            catch { }
            l.Close();
            bool lost = false;
            lock (gate)
            {
                Link cur;
                if (links.TryGetValue(l.Id, out cur) && cur == l) { links.Remove(l.Id); lost = true; }
            }
            Transfers.LinkClosed(l);
            if (lost) { SearchIn(8000, true); wake.Set(); PeerLost(l.Id); Changed(); }
        }

        void Handle(Link l, byte[] m)
        {
            switch ((M)m[0])
            {
                case M.Hello:
                    l.Info = Json.From<Hello>(Msg.Text(m)); l.Screens = l.Info.Boxes();
                    lock (gate) { var p = Cfg.Peers.FirstOrDefault(x => x.Id == l.Id); if (p != null) { p.Name = Clean(l.Info.Name); Learn(p, l.Info); Cfg.Save(); } }
                    Changed();
                    break;
                case M.Ping: m[0] = (byte)M.Pong; l.Send(m); break;
                case M.Pong: l.LatencyMs = Math.Max(0, Environment.TickCount - Msg.Int(m, 0)); break;
                case M.Layout:
                    var lay = Json.From<LayoutState>(Msg.Text(m));
                    if (lay == null || !lay.Valid()) break;
                    bool again = false, adopted = false;
                    lock (gate)
                        if (lay.NewerThan(Cfg.Layout))
                        {
                            adopted = true;
                            Cfg.Layout = lay;
                            EnsurePlaced();
                            again = Cfg.Layout.Author == Cfg.MachineId;
                            Cfg.Save();
                        }
                    if (again) BroadcastLayout();
                    if (adopted) Changed();
                    break;
                case M.Lock: LockRequested(); break;
                case M.Enter: case M.Leave: case M.Move: case M.Button: case M.Wheel: case M.Key: case M.LocalPos:
                    Input(l, m); break;
                default: Transfers.Handle(l, m); break;
            }
        }

        void BroadcastLayout()
        {
            byte[] m;
            lock (gate) m = Msg.Text(M.Layout, Json.To(Cfg.Layout));
            foreach (var l in Links()) l.Send(m);
        }
        public void SetLayout(Dictionary<string, int[]> cells)
        {
            lock (gate)
            {
                Cfg.Layout.Cells = cells;
                EnsurePlaced();
                Cfg.Layout.Stamp++;
                Cfg.Layout.Author = Cfg.MachineId;
                Cfg.Save();
            }
            BroadcastLayout();
            Changed();
        }
        public void Forget(string id)
        {
            var l = Get(id);
            if (l != null) return;
            lock (gate) Cfg.Peers.RemoveAll(p => p.Id == id);
            var c = LayoutCopy().Cells;
            c.Remove(id);
            SetLayout(c);
        }
        public void LockAll() { foreach (var l in Links()) l.Send(new[] { (byte)M.Lock }); LockRequested(); }

        // ---------- descoberta e reconexão ----------
        void TickLoop()
        {
            int n = 0, last = Environment.TickCount;
            string net = Signature();
            NetworkAddressChangedEventHandler h = delegate { check = true; wake.Set(); };
            try { NetworkChange.NetworkAddressChanged += h; } catch (NetworkInformationException) { }
            while (!stop)
            {
                try
                {
                    int now = Environment.TickCount;
                    bool woke = now - last > 10000; // o PC estava suspenso
                    last = now;
                    if (check || woke || n % 5 == 0)
                    {
                        check = false;
                        string s = Signature();
                        if (s != net || woke) { net = s; NetworkMoved(); n = 0; }
                    }
                    if (n % 3 == 0) Announce();
                    foreach (var l in Links())
                    {
                        if (Environment.TickCount - l.LastSeen > 6000) l.Close();
                        else l.Send(Msg.Ints(M.Ping, Environment.TickCount));
                    }
                    if (n % 2 == 0) DialAll();
                    if (n % 3 == 1) Changed();
                    if (n % 10 == 5) Improve();
                    if (searchWait >= 0 && Environment.TickCount - searchFrom >= searchWait && Lost().Count > 0
                        && Interlocked.CompareExchange(ref searching, 1, 0) == 0)
                    {
                        // Encontrar de primeira é o comum; se não, o PC deve estar desligado: insiste cada vez menos.
                        SearchIn(searchTries++ == 0 ? 30000 : 300000, false);
                        Spawn(delegate { try { SearchLost(); } catch { } finally { searching = 0; } }, "rede-busca");
                    }
                }
                catch { }
                n++;
                wake.WaitOne(1000);
            }
            try { NetworkChange.NetworkAddressChanged -= h; } catch (NetworkInformationException) { }
        }

        // ---------- troca de rede ----------
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        volatile bool check, moved;
        int searchFrom = Environment.TickCount, searchWait = 15000, searchTries, searching;
        public Func<bool> Busy = delegate { return false; };       // controlando ou sendo controlado agora
        public Func<List<string>> AllAddrs = delegate { return Addresses(true); };
        public Func<List<string>> MyAddrs = delegate { return Addresses(false); };
        public Func<string, int> RankOf = Rank;
        public Func<string, bool> Reach = delegate { return true; }; // testes: endereços alcançáveis nesta rede

        void SearchIn(int ms, bool fresh) { searchFrom = Environment.TickCount; searchWait = ms; if (fresh) searchTries = 0; }
        public void NetworkChanged() { check = true; wake.Set(); }
        List<PeerInfo> Lost() { lock (gate) return Cfg.Peers.Where(p => !links.ContainsKey(p.Id)).ToList(); }
        string Signature() { try { return string.Join(",", AllAddrs().OrderBy(x => x)); } catch (NetworkInformationException) { return ""; } }

        /// IPv4 deste PC. Sem "all", só os que servem para outro PC chegar aqui: com roteador, ou os do Tailscale (por último).
        static List<string> Addresses(bool all)
        {
            var r = new List<string>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var p = n.GetIPProperties();
                bool gw = p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
                foreach (var a in p.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && (all || gw || IsShared(a.Address))) r.Add(a.Address.ToString());
            }
            return r.Distinct().OrderBy(Rank).ToList();
        }
        /// 100.64.0.0/10, a faixa que o Tailscale usa.
        static bool IsShared(IPAddress a) { var b = a.GetAddressBytes(); return b.Length == 4 && b[0] == 100 && (b[1] & 192) == 64; }
        public static int Rank(string s)
        {
            IPAddress a;
            if (!IPAddress.TryParse(s, out a)) return 1;
            var b = a.GetAddressBytes();
            return IsPrivate(a) || IPAddress.IsLoopback(a) || (b.Length == 4 && b[0] == 169 && b[1] == 254) ? 0 : 1;
        }

        void NetworkMoved()
        {
            var mine = new HashSet<string>(AllAddrs());
            // Conexões presas a um IP que este PC não tem mais nunca voltam; não vale esperar o prazo delas.
            bool cut = false;
            foreach (var l in Links()) if (!mine.Contains(l.Local)) { l.Close(); cut = true; }
            SearchIn(5000, true);
            ScreensChanged(); // reenvia o Hello, com os IPs novos, a quem continua conectado
            if (cut || Lost().Count > 0) { moved = true; Notice(mine.Count == 0 ? "Sem rede. O Nexora reconecta sozinho quando ela voltar." : "A rede mudou. Procurando os outros PCs..."); }
            Changed();
        }

        /// Conectado por caminho longo: tenta voltar para a rede local, sem interromper quem está usando.
        void Improve()
        {
            if (Busy() || Transfers.Active().Count > 0) return;
            foreach (var l in Links())
            {
                if (l.Rank == 0 || l.Info.Addrs == null) continue; // versões antigas recusariam a troca
                var c = Candidates(l.Id).Where(x => RankOf(x.Item1) == 0).ToList();
                string id = l.Id;
                lock (gate) if (c.Count == 0 || !dialing.Add(id)) continue;
                Spawn(delegate
                {
                    Link better = null;
                    try { better = Dial(c, 3000); } catch { } finally { lock (gate) dialing.Remove(id); }
                    if (better == null) return;
                    if (Busy() || Transfers.Active().Count > 0) better.Close(); else RunLink(better);
                }, "rede-melhorar");
            }
        }

        /// Todos os endereços onde o PC pode estar, do mais provável ao menos.
        List<Tuple<string, int>> Candidates(string id)
        {
            var r = new List<Tuple<string, int>>();
            var mine = new HashSet<string>(AllAddrs());
            lock (gate)
            {
                Found f;
                if (found.TryGetValue(id, out f) && Environment.TickCount - f.Seen < 15000 && f.Tag == PairCode.Tag(psk, id)) r.Add(Tuple.Create(f.Address, f.Port));
                var p = Cfg.Peers.FirstOrDefault(x => x.Id == id);
                if (p != null)
                {
                    if (!string.IsNullOrEmpty(p.Address)) r.Add(Tuple.Create(p.Address, p.Port));
                    foreach (string a in p.Known ?? new List<string>()) r.Add(Tuple.Create(a, p.Port));
                }
            }
            return r.Distinct().Where(x => !(mine.Contains(x.Item1) && x.Item2 == Cfg.Port) && Reach(x.Item1)).ToList();
        }

        /// Chama todos ao mesmo tempo e fica com o primeiro que provar ser do grupo.
        Link Dial(List<Tuple<string, int>> to, int ms)
        {
            var open = to.Select(x => { var t = new TcpClient(); return new { Tcp = t, Task = t.ConnectAsync(x.Item1, x.Item2) }; }).ToList();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (open.Count > 0 && !stop)
                {
                    int i = System.Threading.Tasks.Task.WaitAny(open.Select(o => (System.Threading.Tasks.Task)o.Task).ToArray(), Math.Max(0, ms - (int)sw.ElapsedMilliseconds));
                    if (i < 0) return null;
                    var c = open[i];
                    open.RemoveAt(i);
                    if (c.Task.Status == System.Threading.Tasks.TaskStatus.RanToCompletion)
                        try { return Establish(c.Tcp, true, psk); } catch { }
                    var ignored = c.Task.Exception;
                    c.Tcp.Close();
                }
                return null;
            }
            finally { foreach (var o in open) o.Tcp.Close(); }
        }

        static IEnumerable<IPAddress> BroadcastAddresses()
        {
            var r = new HashSet<IPAddress> { IPAddress.Broadcast };
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in n.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || a.IPv4Mask == null) continue;
                    byte[] ip = a.Address.GetAddressBytes(), mask = a.IPv4Mask.GetAddressBytes();
                    r.Add(new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
                }
            }
            return r;
        }
        void Announce()
        {
            if (udp == null) return;
            byte[] b = Encoding.UTF8.GetBytes(Json.To(new Found
            { App = "NEXOR1", Id = Cfg.MachineId, Name = Cfg.Name, Port = Cfg.Port, Tag = PairCode.Tag(psk, Cfg.MachineId) }));
            foreach (var a in BroadcastAddresses())
                try { udp.Send(b, b.Length, new IPEndPoint(a, DiscoveryPort)); } catch (SocketException) { }
        }
        void DiscoverLoop()
        {
            while (!stop)
            {
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] b = udp.Receive(ref from);
                    if (Deaf) continue;
                    if (b.Length > 1024) continue;
                    var f = Json.From<Found>(Encoding.UTF8.GetString(b));
                    Guid g;
                    if (f == null || f.App != "NEXOR1" || f.Id == Cfg.MachineId || !Guid.TryParseExact(f.Id, "N", out g)
                        || f.Port < 1 || f.Port > 65535) continue;
                    f.Name = Clean(f.Name);
                    f.Address = from.Address.ToString();
                    f.Seen = Environment.TickCount;
                    lock (gate)
                    {
                        if (found.Count >= 64 && !found.ContainsKey(f.Id)) found.Remove(found.OrderBy(k => k.Value.Seen).First().Key);
                        found[f.Id] = f;
                    }
                }
                catch (ObjectDisposedException) { return; }
                catch { if (stop) return; Thread.Sleep(50); }
            }
        }
        void DialAll()
        {
            List<string> targets;
            lock (gate)
                targets = Cfg.Peers.Select(p => p.Id)
                    .Concat(found.Values.Where(f => Environment.TickCount - f.Seen < 15000 && f.Tag == PairCode.Tag(psk, f.Id)).Select(f => f.Id))
                    .Distinct().Where(id => !links.ContainsKey(id) && dialing.Add(id)).ToList();
            foreach (string t in targets)
            {
                string id = t;
                Spawn(delegate
                {
                    Link l = null;
                    try
                    {
                        // Primeiro a rede local; o Tailscale só se não houver caminho direto.
                        foreach (var g in Candidates(id).GroupBy(x => RankOf(x.Item1)).OrderBy(g => g.Key))
                            if ((l = Dial(g.ToList(), 3000)) != null) break;
                    }
                    catch { }
                    finally { lock (gate) dialing.Remove(id); }
                    if (l != null) RunLink(l);
                }, "rede-discar");
            }
        }

        // ---------- código do grupo ----------
        /// Só troca de código depois de confirmar que algum PC responde com ele. Devolve null ou a mensagem de erro.
        public string Join(string code, string address)
        {
            // Convite: CÓDIGO@IP ou CÓDIGO@IP1,IP2 (o que o botão Copiar gera).
            var invited = new List<string>();
            int at = (code ?? "").IndexOf('@');
            if (at >= 0)
            {
                invited = code.Substring(at + 1).Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Take(6).ToList();
                code = code.Substring(0, at);
            }
            code = PairCode.Normalize(code);
            if (code == null) return "O código tem 16 letras e números, como ABCD-1234-EFGH-5678.";
            byte[] key = PairCode.Key(code);
            Link link = null;
            address = (address ?? "").Trim();
            if (address.Length == 0 && !Heard(key))
            {
                foreach (var a in invited)
                {
                    int p = 15200, c = a.LastIndexOf(':');
                    if (c > 0 && !int.TryParse(a.Substring(c + 1), out p)) continue;
                    if ((link = TryHost(c > 0 ? a.Substring(0, c) : a, p, key, 2500)) != null) break;
                }
                if (link == null) link = Search(SearchNets(), key);
                if (link == null)
                    return "Não encontrei o outro PC. Se eles estão em Wi-Fi ou roteadores diferentes, tente ao contrário: "
                        + "vá ao outro PC e digite lá o código deste. Confira também se o Nexora está aberto nos dois.";
            }
            else if (address.Length > 0)
            {
                int port = 15200, i = address.LastIndexOf(':');
                if (i > 0) { if (!int.TryParse(address.Substring(i + 1), out port) || port < 1 || port > 65535) return "Porta inválida."; address = address.Substring(0, i); }
                TcpClient t;
                try { t = Connect(address, port, 4000); }
                catch { return "Não consegui falar com " + address + ". Confira o IP, se o Nexora está aberto lá e se o Firewall do Windows permitiu."; }
                try { link = Establish(t, true, key); }
                catch { t.Close(); return "O outro PC respondeu, mas recusou o código. Confira se digitou o que aparece nele."; }
            }
            UseCode(code, key);
            if (link != null) Spawn(delegate { RunLink(link); }, "rede-conexao");
            return null;
        }
        bool Heard(byte[] key)
        {
            lock (gate) return found.Values.Any(f => Environment.TickCount - f.Seen < 15000 && f.Tag == PairCode.Tag(key, f.Id));
        }
        Link TryHost(string host, int port, byte[] key, int ms)
        {
            TcpClient t;
            try { t = Connect(host, port, ms); } catch { return null; }
            try { return Establish(t, true, key); } catch { t.Close(); return null; }
        }

        // ---------- busca em outras redes da casa ----------
        // O anúncio automático não atravessa roteadores. Um PC atrás de um segundo roteador, porém, consegue
        // abrir conexão para a rede do primeiro; por isso procuramos ali, porta a porta.
        public int SearchPort = 15200;
        public volatile bool Deaf; // testes: ignora anúncios, como se houvesse um roteador no meio
        public Func<List<string>> SearchNets = HomeNets;

        /// Redes /24 a procurar: as deste PC e a do roteador seguinte, se também for doméstica.
        static List<string> HomeNets()
        {
            var r = new List<string>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                var p = n.GetIPProperties();
                if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) continue;
                foreach (var a in p.UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(a.Address)) r.Add(Net24(a.Address));
            }
            try
            {
                using (var ping = new Ping())
                    for (int ttl = 2; ttl <= 3; ttl++)
                    {
                        var rep = ping.Send("1.1.1.1", 800, new byte[8], new PingOptions(ttl, true));
                        if (rep.Status != IPStatus.TtlExpired || !IsHome(rep.Address)) break; // já saiu da casa
                        r.Add(Net24(rep.Address));
                    }
            }
            catch (PingException) { }
            return r.Distinct().Take(5).ToList();
        }
        static string Net24(IPAddress a) { var b = a.GetAddressBytes(); return b[0] + "." + b[1] + "." + b[2]; }
        static bool IsPrivate(IPAddress a)
        {
            var b = a.GetAddressBytes();
            return b.Length == 4 && (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168));
        }
        /// Provedores usam 10.x por dentro; só aceita as faixas que roteadores domésticos trazem de fábrica.
        public static bool IsHome(IPAddress a)
        {
            var b = a.GetAddressBytes();
            return b.Length == 4 && ((b[0] == 192 && b[1] == 168) || (b[0] == 10 && b[1] == 0 && b[2] <= 1));
        }
        public Link Search(List<string> nets, byte[] key)
        {
            foreach (string net in nets)
            {
                var open = new List<string>();
                for (int start = 1; start < 255 && !stop; start += 64)
                {
                    var batch = Enumerable.Range(start, Math.Min(64, 255 - start)).Select(i =>
                    {
                        var t = new TcpClient();
                        return new { Host = net + "." + i, Tcp = t, Task = t.ConnectAsync(net + "." + i, SearchPort) };
                    }).ToList();
                    try { System.Threading.Tasks.Task.WaitAll(batch.Select(b => b.Task).ToArray(), 700); } catch (AggregateException) { }
                    foreach (var b in batch)
                    {
                        if (b.Task.Status == System.Threading.Tasks.TaskStatus.RanToCompletion) open.Add(b.Host);
                        b.Tcp.Close();
                    }
                }
                foreach (string h in open.Take(16))
                {
                    var l = TryHost(h, SearchPort, key, 1500);
                    if (l != null && Get(l.Id) == null) return l;
                    if (l != null) l.Close(); // esse já está conectado; continua atrás dos que faltam
                }
            }
            return null;
        }
        /// Um PC sumiu, porque ele ou este trocou de rede ou de IP: procura onde ele já esteve e nas redes daqui.
        /// Sozinho, só varre faixas domésticas, para não incomodar redes de empresas.
        void SearchLost()
        {
            byte[] key = psk;
            IPAddress a = null;
            var nets = Lost().SelectMany(p => new[] { p.Address }.Concat(p.Known ?? new List<string>()))
                .Where(s => IPAddress.TryParse(s, out a) && IsPrivate(a)).Select(s => Net24(IPAddress.Parse(s)))
                .Concat(SearchNets()).Distinct()
                .Where(n => { var x = IPAddress.Parse(n + ".1"); return !IsPrivate(x) || IsHome(x); }).Take(5).ToList();
            for (int i = Lost().Count; i > 0; i--)
            {
                var l = Search(nets, key);
                if (l == null) return;
                Spawn(delegate { RunLink(l); }, "rede-conexao");
                Thread.Sleep(500); // dá tempo de registrar antes de procurar o próximo
            }
        }
        /// Verdadeiro logo depois de perder a conexão ou trocar de rede, enquanto vale mostrar que está procurando.
        public bool Seeking { get { return searching != 0 || searchTries == 0; } }

        public void NewCode() { string c = PairCode.New(); UseCode(c, PairCode.Key(c)); }
        void UseCode(string code, byte[] key)
        {
            List<Link> old;
            lock (gate)
            {
                old = links.Values.ToList();
                psk = key;
                Cfg.Code = code;
                Cfg.Peers.Clear();
                Cfg.Layout = new LayoutState();
                Cfg.Layout.Place(Cfg.MachineId);
                Cfg.Save();
            }
            foreach (var l in old) l.Close();
            try { Announce(); } catch { }
            Changed();
        }

        public bool Wake(string id)
        {
            PeerInfo p;
            lock (gate) p = Cfg.Peers.FirstOrDefault(x => x.Id == id);
            if (p == null || udp == null) return false;
            PhysicalAddress mac;
            try { mac = PhysicalAddress.Parse(p.Mac ?? ""); } catch { return false; }
            byte[] a = mac.GetAddressBytes();
            if (a.Length != 6) return false;
            byte[] pkt = Enumerable.Repeat((byte)255, 6).Concat(Enumerable.Repeat(a, 16).SelectMany(x => x)).ToArray();
            foreach (var b in BroadcastAddresses()) try { udp.Send(pkt, pkt.Length, new IPEndPoint(b, 9)); } catch (SocketException) { }
            return true;
        }
        public void Say(string s) { Notice(s); }
    }
}
