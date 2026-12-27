using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexora;

class FakeHost : IRouterHost
{
    public Box[] Local = { new Box(0, 0, 1920, 1080) };
    public Dictionary<string, Box[]> Peers = new Dictionary<string, Box[]>();
    public LayoutState Lay = new LayoutState();
    public List<string> Log = new List<string>();
    public HashSet<int> DownKeys = new HashSet<int>();
    public int T = 1000; public bool Full, Remote; public string Cur;
    public Box[] LocalScreens() { return Local; }
    public Box[] PeerScreens(string id) { Box[] b; return Peers.TryGetValue(id, out b) ? b : null; }
    public LayoutState Layout() { return Lay; }
    public void Send(string id, byte[] m) { Log.Add(id + ":" + (M)m[0] + " " + string.Join(",", Enumerable.Range(0, (m.Length - 1) / 4).Select(i => Msg.Int(m, i)))); }
    public void SetCursor(int x, int y) { Cur = x + "," + y; }
    public void BeginRemote() { Remote = true; }
    public void EndRemote() { Remote = false; }
    public bool KeyIsDown(int vk) { return DownKeys.Contains(vk); }
    public bool Fullscreen() { return Full; }
    public int Now() { return T; }
    public void StateChanged() { }
}

static class Tests
{
    static int fail, ok;
    static void Is(bool c, string n) { if (c) ok++; else { fail++; Console.WriteLine("FALHOU: " + n); } }
    static bool Wait(Func<bool> f, int ms = 15000) { for (int i = 0; i < ms / 20; i++) { if (f()) return true; Thread.Sleep(20); } return false; }
    static string tmp = Path.Combine(Path.GetTempPath(), "nexora-teste-" + Guid.NewGuid().ToString("N"));

    static Router R(out FakeHost h, Action<Config> c = null)
    {
        h = new FakeHost();
        h.Lay.Cells["A"] = new[] { 0, 0 }; h.Lay.Cells["B"] = new[] { 1, 0 }; h.Lay.Cells["C"] = new[] { 2, 0 };
        h.Peers["B"] = new[] { new Box(0, 0, 1280, 720) };
        h.Peers["C"] = new[] { new Box(0, 0, 3840, 2160) };
        var cfg = new Config { MachineId = "A" };
        if (c != null) c(cfg);
        return new Router(h, cfg);
    }

    static void Routing()
    {
        FakeHost h;
        var r = R(out h);
        Is(!r.OnMove(500, 500, 400, 400), "movimento normal passa");
        Is(!r.OnMove(-5, 500, 0, 500), "sem vizinho à esquerda não troca");
        Is(!r.OnMove(1925, 5, 1919, 5), "canto bloqueado");
        Is(r.OnMove(1925, 540, 1919, 540) && r.Active == "B" && h.Remote, "borda direita leva a B");
        Is(h.Log.Last() == "B:Enter 0,360", "entra proporcional: " + h.Log.Last());
        Is(r.OnMove(970, 545, 960, 540) && h.Log.Last() == "B:Move 10,365", "movimento relativo: " + h.Log.Last());
        r.OnKey(0x41, 30, false, false); r.OnButton(0, true);
        Is(h.Log.Contains("B:Key 65,30,0,1") && h.Log.Last() == "B:Button 0,1", "tecla e botão vão para B");
        r.OnMove(960 + 3000, 540, 960, 540);
        Is(r.Active == "B", "não troca com botão pressionado");
        r.OnButton(0, false);
        r.OnMove(961, 540, 960, 540);
        Is(r.Active == "C", "B leva a C");
        Is(h.Log.Contains("B:Key 65,30,0,0") && h.Log.Contains("B:Leave "), "solta tecla ao sair de B");
        r.OnMove(955, 540, 960, 540);
        Is(r.Active == "B", "C volta para B");
        r.OnMove(-3000, 540, 960, 540);
        Is(r.Active == null && !h.Remote && h.Cur.StartsWith("1919,"), "volta para A pela borda: " + h.Cur);

        r = R(out h); h.Peers.Remove("B");
        r.OnMove(1925, 540, 1919, 540);
        Is(r.Active == "C", "pula PC desconectado");
        r.PeerLost("C");
        Is(r.Active == null && !h.Remote, "queda da conexão devolve o controle");

        r = R(out h, c => c.Wrap = true);
        r.OnMove(-5, 540, 0, 540);
        Is(r.Active == "C", "dar a volta");

        r = R(out h, c => c.EdgeDelayMs = 200);
        r.OnMove(1925, 540, 1919, 540); Is(r.Active == null, "resistência segura");
        h.T += 100; r.OnMove(1925, 540, 1919, 540); Is(r.Active == null, "resistência ainda segura");
        h.T += 120; r.OnMove(1925, 540, 1919, 540); Is(r.Active == "B", "resistência vencida");

        r = R(out h, c => c.SkipFullscreen = true); h.Full = true;
        r.OnMove(1925, 540, 1919, 540); Is(r.Active == null, "tela cheia segura");

        r = R(out h); r.Locked = true;
        r.OnMove(1925, 540, 1919, 540); Is(r.Active == null, "cursor preso");

        r = R(out h);
        h.DownKeys.Add(0xA2); h.DownKeys.Add(0xA4);
        Is(!r.OnKey(0xA2, 29, false, false) && !r.OnKey(0xA4, 56, false, false), "ctrl/alt passam");
        Is(r.OnKey(0x71, 60, false, false) && r.Active == "B", "Ctrl+Alt+F2 vai a B");
        int n = h.Log.Count;
        Is(r.OnKey(0x71, 60, false, true) && !r.OnKey(0xA2, 29, false, true) && !r.OnKey(0xA4, 56, false, true) && h.Log.Count == n, "soltar o atalho não vaza para B");
        r.OnKey(0xA2, 29, false, false); r.OnKey(0xA4, 56, false, false);
        Is(r.OnKey(0x24, 71, true, false) && r.Active == null && h.Log.Contains("B:Key 162,29,0,0"), "Ctrl+Alt+Home volta e solta ctrl");

        r = R(out h); r.GoTo("B"); r.PeerEntered("B");
        Is(r.Active == null && r.Controller == "B", "ser controlado encerra o controle");

        r = R(out h); r.GoTo("B"); r.PeerMovedItself("B", 1279, 300); r.OnMove(970, 540, 960, 540);
        Is(r.Active == "C", "acompanha o mouse físico do outro PC");

        r = R(out h);
        h.Local = new[] { new Box(0, 0, 1920, 1080), new Box(1920, 0, 3840, 1080) };
        Is(!r.OnMove(1925, 540, 1919, 540) && r.Active == null, "vai ao segundo monitor antes");
        r.OnMove(3850, 540, 3839, 540); Is(r.Active == "B", "sai pelo último monitor");
    }

    class Rec : ISink
    {
        public List<string> L = new List<string>();
        public void Move(int x, int y) { L.Add("m" + x + "," + y); } public void Button(int b, bool d) { L.Add("b" + b + d); }
        public void Wheel(int d, bool h) { L.Add("w" + d); } public void Key(int v, int s, bool e, bool d) { L.Add("k" + v + d); }
    }
    static void Updates()
    {
        string dir = Path.Combine(tmp, "upd"), exe = Path.Combine(dir, "Nexora.exe"), baseUrl = "https://github.com/RuanPactrick/Nexora/releases/download/v9.1.0/";
        Directory.CreateDirectory(dir); File.WriteAllText(exe, "antigo");
        string tag = "v9.1.0", url = baseUrl, sum = new string('0', 64); byte[] file = { 1, 2, 3 };
        var real = Updater.Fetch;
        Updater.Fetch = (u, p) => u.Contains("api.github.com")
            ? Encoding.UTF8.GetBytes("{\"tag_name\":\"" + tag + "\",\"draft\":false,\"prerelease\":false,\"assets\":[{\"name\":\"Nexora.exe\",\"browser_download_url\":\"" + url + "Nexora.exe\"},{\"name\":\"Nexora.exe.sha256\",\"browser_download_url\":\"" + url + "Nexora.exe.sha256\"}]}")
            : u.EndsWith(".sha256") ? Encoding.ASCII.GetBytes(sum + "  Nexora.exe\r\n") : file;
        try
        {
            var up = Updater.Check(new Version(1, 2, 0, 0));
            Is(up != null && up.Version == new Version(9, 1, 0), "acha versão nova");
            Is(Updater.Check(new Version(9, 1, 0, 0)) == null && Updater.Check(new Version(9, 10, 0)) == null, "não oferece igual nem anterior");
            url = "https://exemplo.test/"; Is(Updater.Check(new Version(1, 0)) == null, "recusa endereço de fora do repositório"); url = baseUrl;
            tag = "teste"; Is(Updater.Check(new Version(1, 0)) == null, "ignora tag que não é versão"); tag = "v9.1.0";
            Func<bool> refuses = () => { try { Updater.Prepare(up, exe, null); return false; } catch (IOException) { return true; } };
            Is(refuses() && !File.Exists(exe + ".novo") && File.ReadAllText(exe) == "antigo", "recusa arquivo com soma errada");
            using (var h = System.Security.Cryptography.SHA256.Create()) sum = string.Concat(h.ComputeHash(file).Select(b => b.ToString("X2")));
            Is(refuses() && !File.Exists(exe + ".novo") && File.ReadAllText(exe) == "antigo", "recusa arquivo que não é o Nexora");
            File.WriteAllText(exe + ".novo", "novo"); Updater.Swap(exe, exe + ".novo");
            Is(File.ReadAllText(exe) == "novo" && File.ReadAllText(exe + ".antigo") == "antigo", "troca o programa");
            Updater.Undo(exe); Is(File.ReadAllText(exe) == "antigo", "desfaz a troca");
            bool threw = false; try { Updater.Swap(exe, exe + ".naoexiste"); } catch { threw = true; }
            Is(threw && File.ReadAllText(exe) == "antigo", "troca que falha mantém o atual");
        }
        finally { Updater.Fetch = real; }
    }
    static void Receiving()
    {
        var s = new Rec(); var r = new Receiver(s);
        r.Handle("X", Msg.Ints(M.Key, 65, 30, 0, 1)); Is(s.L.Count == 0, "ignora entrada sem Enter");
        r.Handle("X", Msg.Ints(M.Enter, 5, 6)); r.Handle("X", Msg.Ints(M.Key, 65, 30, 0, 1));
        r.Handle("Y", Msg.Ints(M.Key, 66, 30, 0, 1)); Is(!s.L.Contains("k66True"), "ignora quem não está no controle");
        r.Drop("X"); Is(s.L.Last() == "k65False", "solta teclas na queda");
    }

    static void Crypto()
    {
        Func<byte[], byte[], Tuple<SecureChannel, SecureChannel>> pair = (k1, k2) =>
        {
            var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
            var c = new TcpClient(); c.Connect((IPEndPoint)l.LocalEndpoint); var srv = l.AcceptTcpClient(); l.Stop();
            c.ReceiveTimeout = srv.ReceiveTimeout = 3000;
            var t = Task.Run(() => SecureChannel.Handshake(srv.GetStream(), false, Guid.NewGuid().ToString("N"), k2));
            var a = SecureChannel.Handshake(c.GetStream(), true, Guid.NewGuid().ToString("N"), k1);
            return Tuple.Create(a, t.Result);
        };
        byte[] key = PairCode.Key("ABCD-1234-EFGH-5678"), bad = PairCode.Key("ABCD-1234-EFGH-5679");
        var p = pair(key, key);
        var big = new byte[300000]; new Random(1).NextBytes(big);
        var w = Task.Run(() => { p.Item1.Write(new byte[] { 7 }); p.Item1.Write(big); });
        Is(p.Item2.Read()[0] == 7 && p.Item2.Read().SequenceEqual(big), "cifra ida"); w.Wait();
        p.Item2.Write(new byte[] { 9 }); Is(p.Item1.Read()[0] == 9, "cifra volta");
        var q = pair(key, bad); q.Item1.Write(new byte[] { 1 });
        bool thrown = false; try { q.Item2.Read(); } catch { thrown = true; } Is(thrown, "código errado é recusado");
        Is(PairCode.Normalize("abcd 1234efgh-5678") == "ABCD-1234-EFGH-5678" && PairCode.Normalize("abc") == null && PairCode.Normalize("ABCD-1234-EFGH-567*") == null, "normaliza código");
        Is(PairCode.Normalize(PairCode.New()) != null, "código novo é válido");
    }

    static Node MakeNode(string n, int port)
    {
        var c = Config.Load(Path.Combine(tmp, n)); c.Name = n; c.Port = port;
        var x = new Node(c); x.Transfers.DownloadDir = Path.Combine(tmp, n, "dl"); x.Transfers.ClipDir = Path.Combine(tmp, n, "clip");
        x.SearchNets = () => new List<string>(); // os testes não varrem a rede de verdade
        x.Start(); return x;
    }
    static string Lay(Node n) { var l = n.LayoutCopy(); return string.Join(";", l.Order().Select(i => i + l.Cells[i][0] + "," + l.Cells[i][1])); }

    static void Network()
    {
        Node a = MakeNode("Alfa", 25311), b = MakeNode("Beta", 25312), c = MakeNode("Gama", 25313);
        Is(b.Join("AAAA-AAAA-AAAA-AAAA", "127.0.0.1:25311") != null && b.Cfg.Code != "AAAA-AAAA-AAAA-AAAA", "código errado não altera o grupo");
        Is(b.Join(a.Cfg.Code, "127.0.0.1:25399") != null, "endereço errado avisa");
        string e = b.Join(a.Cfg.Code, "127.0.0.1:25311");
        Is(e == null, "entra com código: " + e);
        Is(Wait(() => a.Links().Count == 1 && b.Links().Count == 1), "A e B conectados");
        Is(c.Join(b.Cfg.Code, "127.0.0.1:25312") == null && Wait(() => b.Links().Count == 2 && c.Links().Count >= 1), "C entra");
        bool mesh = Wait(() => a.Links().Count == 2 && c.Links().Count == 2, 12000);
        Console.WriteLine("  descoberta automática A-C nesta máquina: " + (mesh ? "sim" : "não"));
        if (!mesh) { c.Join(a.Cfg.Code, "127.0.0.1:25311"); }
        Is(mesh, "descoberta forma a malha");
        Is(Wait(() => Lay(a) == Lay(b) && Lay(b) == Lay(c) && a.LayoutCopy().Cells.Count == 3), "posições iguais nos três");
        var cells = a.LayoutCopy().Cells; cells[b.Cfg.MachineId] = new[] { 0, -5 }; a.SetLayout(cells);
        Is(Wait(() => c.LayoutCopy().Cells[b.Cfg.MachineId][1] == -5), "mudança de posição se propaga");

        var ghost = MakeNode("Delta", 25314); ghost.SearchPort = 25399; ghost.SearchNets = () => new List<string> { "127.0.0" };
        string other = PairCode.New();
        Is((ghost.Join(other, "") ?? "").Contains("ao contrário"), "busca sem resultado orienta");
        ghost.Stop();
        a.Get(b.Cfg.MachineId).Tcp.Close();
        Thread.Sleep(300);
        Is(Wait(() => a.Get(b.Cfg.MachineId) != null && b.Get(a.Cfg.MachineId) != null, 20000), "reconecta sozinho");
        a.NewCode();
        Is(Wait(() => b.Get(a.Cfg.MachineId) == null) && a.Links().Count == 0, "novo código sai do grupo");
        Thread.Sleep(5000); Is(a.Links().Count == 0, "e continua fora");
        a.Stop(); b.Stop(); c.Stop();
        var again = Config.Load(Path.Combine(tmp, "Beta"));
        Is(again.Code == b.Cfg.Code && again.MachineId == b.Cfg.MachineId && !File.ReadAllText(Path.Combine(tmp, "Beta", "config.json")).Contains(b.Cfg.Code), "configuração salva sem o código em claro");
    }

    /// Dois PCs que não se ouvem por anúncio, como em roteadores diferentes.
    static void Routers()
    {
        Node a = MakeNode("Alfa", 25361), b = MakeNode("Beta", 25362), c = MakeNode("Gama", 25363);
        foreach (var n in new[] { a, b, c }) n.Deaf = true;
        b.SearchPort = 25361; b.SearchNets = () => new List<string> { "127.0.0" };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string e = b.Join(a.Cfg.Code, "");
        Is(e == null && Wait(() => a.Links().Count == 1 && b.Links().Count == 1), "busca encontra pelo código: " + e);
        Console.WriteLine("  busca em " + sw.ElapsedMilliseconds + " ms");
        c.SearchNets = () => new List<string>();
        e = c.Join(a.Cfg.Code.ToLower() + "@127.0.0.1:25399,127.0.0.1:25361", "");
        Is(e == null && Wait(() => a.Links().Count == 2), "convite tenta cada IP: " + e);
        Is(Node.IsHome(IPAddress.Parse("192.168.100.1")) && Node.IsHome(IPAddress.Parse("10.0.0.1")) && !Node.IsHome(IPAddress.Parse("10.50.3.1"))
            && !Node.IsHome(IPAddress.Parse("100.64.0.1")) && !Node.IsHome(IPAddress.Parse("200.217.223.1")), "não procura na rede do provedor");
        a.Stop(); b.Stop(); c.Stop();
    }

    /// Troca de rede: cada 127.0.0.x faz o papel de um IP; Reach diz quais existem na rede do momento.
    static void Moving()
    {
        Is(Node.Rank("192.168.0.4") == 0 && Node.Rank("10.1.2.3") == 0 && Node.Rank("100.67.1.2") == 1 && Node.Rank("8.8.8.8") == 1, "rede local tem preferência sobre o Tailscale");
        var pi = new PeerInfo(); pi.Remember("a", true); for (int i = 0; i < 20; i++) pi.Remember("x" + i, false);
        Is(pi.Known.Count == 12 && pi.Known[0] == "a" && pi.Known.Contains("x19"), "guarda o endereço que funcionou e limita a lista");

        Node a = MakeNode("Alfa", 25371), b = MakeNode("Beta", 25372);
        a.Deaf = b.Deaf = true;
        string net = "127.0.0.2"; bool far = false;
        Func<string, int> rank = s => s == "127.0.0.9" ? 1 : 0;
        a.RankOf = b.RankOf = rank;
        a.MyAddrs = () => new List<string> { "127.0.0.2", "127.0.0.3", "127.0.0.9" };
        a.Reach = s => false; // A nunca alcança B, como com o notebook atrás do repetidor
        b.Reach = s => s == net || (far && s == "127.0.0.9");
        string mine = null; // IP local da conexão, que "some" quando B troca de rede
        b.AllAddrs = () => mine == null ? new List<string> { "10.0.0.7" } : new List<string> { mine };
        Func<Link> ab = () => b.Get(a.Cfg.MachineId);
        Is(b.Join(a.Cfg.Code, "127.0.0.2:25371") == null && Wait(() => ab() != null && a.Links().Count == 1), "conecta na primeira rede");
        Is(b.Peers()[0].Known.Contains("127.0.0.3") && b.Peers()[0].Known[0] == "127.0.0.2", "aprende os outros endereços do PC");
        Is(Config.Load(Path.Combine(tmp, "Beta")).Peers[0].Known.Contains("127.0.0.9"), "e guarda para a próxima vez que abrir");

        var said = new List<string>(); b.Notice += s => { lock (said) said.Add(s); };
        var first = ab(); net = "127.0.0.3";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        mine = "10.0.0.8"; b.NetworkChanged();
        Is(Wait(() => ab() != null && ab() != first), "reconecta por outro endereço ao trocar de rede");
        Console.WriteLine("  reconectou em " + sw.ElapsedMilliseconds + " ms");
        Is(ab() != null && ab().Remote == "127.0.0.3" && Wait(() => { lock (said) return said.Any(s => s.EndsWith("reconectado.")); }, 2000), "e avisa na tela");

        // Fora de casa: só o caminho longo existe.
        first = ab(); net = "nenhuma"; far = true; mine = "10.0.0.9"; b.NetworkChanged();
        Is(Wait(() => ab() != null && ab() != first) && ab().Rank == 1, "fora de casa usa o caminho longo");
        bool lostA = false, lostB = false; a.PeerLost += x => lostA = true; b.PeerLost += x => lostB = true;
        bool busy = true; b.Busy = () => busy;
        net = "127.0.0.2"; Thread.Sleep(12000);
        Is(ab() != null && ab().Rank == 1, "não troca de caminho enquanto o mouse está em uso");
        busy = false;
        Is(Wait(() => ab() != null && ab().Rank == 0 && a.Links().Count == 1 && a.Links()[0].Rank == 0), "de volta em casa, volta para a rede local");
        Is(!lostA && !lostB, "sem derrubar a conexão no meio");
        Thread.Sleep(3000); Is(ab() != null && ab().Rank == 0 && a.Links().Count == 1, "e fica nela");

        // IP totalmente novo: nenhum endereço conhecido serve, então procura na rede.
        first = ab(); net = "nenhuma"; far = false; b.SearchPort = 25371; b.SearchNets = () => new List<string> { "127.0.0" };
        mine = "10.0.0.10"; sw.Restart(); b.NetworkChanged();
        Is(Wait(() => ab() != null && ab() != first, 25000), "procura e acha em um IP novo");
        Console.WriteLine("  achou o IP novo em " + sw.ElapsedMilliseconds + " ms");
        a.Stop(); b.Stop();
    }

    static void Files()
    {
        Node a = MakeNode("Alfa", 25321), b = MakeNode("Beta", 25322);
        Is(b.Join(a.Cfg.Code, "127.0.0.1:25321") == null && Wait(() => a.Links().Count == 1 && b.Links().Count == 1), "conecta");
        string src = Path.Combine(tmp, "origem"), dir = Path.Combine(src, "Pasta ção");
        Directory.CreateDirectory(Path.Combine(dir, "vazia"));
        var data = new byte[30 * 1024 * 1024 + 17]; new Random(2).NextBytes(data);
        File.WriteAllBytes(Path.Combine(dir, "grande.bin"), data); File.WriteAllText(Path.Combine(dir, "zero.txt"), "");
        string solo = Path.Combine(src, "nota é.txt"); File.WriteAllText(solo, "olá");
        int got = 0; string note = null; b.Transfers.FilesReceived += (f, l) => got++; a.Notice += s => note = s;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        a.Transfers.SendFiles(b.Cfg.MachineId, new[] { dir, solo });
        Is(Wait(() => got == 1, 30000), "arquivos chegam: " + note);
        Console.WriteLine("  30 MB em " + sw.ElapsedMilliseconds + " ms");
        string dl = b.Transfers.DownloadDir;
        Is(File.ReadAllBytes(Path.Combine(dl, "Pasta ção", "grande.bin")).SequenceEqual(data), "conteúdo idêntico");
        Is(Directory.Exists(Path.Combine(dl, "Pasta ção", "vazia")) && new FileInfo(Path.Combine(dl, "Pasta ção", "zero.txt")).Length == 0 && File.ReadAllText(Path.Combine(dl, "nota é.txt")) == "olá", "pasta vazia, arquivo vazio e acentos");
        a.Transfers.SendFiles(b.Cfg.MachineId, new[] { solo });
        Is(Wait(() => File.Exists(Path.Combine(dl, "nota é (2).txt"))), "não sobrescreve");

        byte[] cb = null; List<string> cf = null; b.Transfers.ClipReceived += x => cb = x; b.Transfers.ClipFilesReceived += x => cf = x;
        var clip = new Dictionary<string, byte[]> { { "text", Encoding.Unicode.GetBytes("ação\0") } };
        a.Transfers.SendClip(ClipSync.Pack(clip));
        Is(Wait(() => cb != null) && Encoding.Unicode.GetString(ClipSync.Unpack(cb)["text"]) == "ação\0", "texto copiado chega");
        a.Transfers.SendClipFiles(new[] { solo }, 1000); Is(Wait(() => cf != null) && File.ReadAllText(cf[0]) == "olá", "arquivo copiado chega");
        note = null; a.Transfers.SendClipFiles(new[] { dir }, 1000); Is(Wait(() => note != null) && note.Contains("passam"), "limite avisa");

        // PC do grupo tentando gravar fora da pasta
        var evil = a.Get(b.Cfg.MachineId);
        evil.SendBulk(Msg.Text(M.StreamBegin, "999|" + Json.To(new StreamHead { Kind = "files", Total = 1, Files = new List<FileEntry> { new FileEntry { Path = "..\\fora.txt", Size = 1 } } })));
        Thread.Sleep(400); Is(!File.Exists(Path.Combine(tmp, "Beta", "fora.txt")) && a.Get(b.Cfg.MachineId) != null, "caminho malicioso recusado");
        a.Stop(); b.Stop();
    }

    // A área de transferência pertence à "window station". Criar uma própria deixa a do usuário intocada.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct SI { public int cb; public string r, desktop, title; public int x, y, w, h, cx, cy, fill, flags; public short show, cb2; public IntPtr r2, i, o, e; }
    [StructLayout(LayoutKind.Sequential)] struct PI { public IntPtr p, t; public int pid, tid; }
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowStation(string n, int f, uint a, IntPtr s);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktop(string n, IntPtr d, IntPtr m, int f, uint a, IntPtr s);
    [DllImport("user32")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32", SetLastError = true)] static extern bool SetProcessWindowStation(IntPtr h);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int i, StringBuilder s, int n, out int need);
    [DllImport("kernel32")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcess(string a, StringBuilder c, IntPtr p, IntPtr t, bool inh, int f, IntPtr e, string d, ref SI si, out PI pi);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr h, out int c);
    static string StationName() { var b = new StringBuilder(200); int n; GetUserObjectInformation(GetProcessWindowStation(), 2, b, 400, out n); return b.ToString(); }

    static int IsolatedClipboard()
    {
        IntPtr old = GetProcessWindowStation(), ws = CreateWindowStation(null, 0, 0x37F, IntPtr.Zero);
        if (ws == IntPtr.Zero || !SetProcessWindowStation(ws)) { Console.WriteLine("FALHOU: criar window station " + Marshal.GetLastWin32Error()); return 1; }
        string name = StationName();
        IntPtr desk = CreateDesktop("teste", IntPtr.Zero, IntPtr.Zero, 0, 0x1FF, IntPtr.Zero);
        SetProcessWindowStation(old);
        var si = new SI { desktop = name + "\\teste", flags = 0x100, i = GetStdHandle(-10), o = GetStdHandle(-11), e = GetStdHandle(-12) };
        si.cb = Marshal.SizeOf(typeof(SI));
        PI pi; int code = 1;
        string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
        if (desk == IntPtr.Zero || !CreateProcess(exe, new StringBuilder("\"" + exe + "\" dentro " + name), IntPtr.Zero, IntPtr.Zero, true, 0, IntPtr.Zero, null, ref si, out pi))
        { Console.WriteLine("FALHOU: abrir sessão isolada " + Marshal.GetLastWin32Error()); return 1; }
        WaitForSingleObject(pi.p, 50000); GetExitCodeProcess(pi.p, out code);
        return code;
    }
    static T Sta<T>(Func<T> f)
    {
        T r = default(T); Exception x = null;
        var t = new Thread(() => { try { r = f(); } catch (Exception e) { x = e; } }); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
        if (x != null) throw x; return r;
    }
    static void RealClipboard(string station)
    {
        if (StationName() != station || station == "WinSta0") { Is(false, "sessão isolada"); return; } // nunca toca na área do usuário
        Node a = MakeNode("Alfa", 25351), b = MakeNode("Beta", 25352);
        Is(b.Join(a.Cfg.Code, "127.0.0.1:25351") == null && Wait(() => a.Links().Count == 1 && b.Links().Count == 1), "conecta");
        byte[] got = null; List<string> files = null; int n = 0;
        b.Transfers.ClipReceived += x => { got = x; n++; }; b.Transfers.ClipFilesReceived += x => files = x;
        new ClipSync(a).Start();
        Sta(() => { var d = new System.Windows.Forms.DataObject(); d.SetData("UnicodeText", "ação €"); d.SetData("Rich Text Format", "{\\rtf1 oi}"); System.Windows.Forms.Clipboard.SetDataObject(d, true, 10, 50); return 0; });
        Is(Wait(() => got != null, 6000) && Encoding.Unicode.GetString(ClipSync.Unpack(got)["text"]).StartsWith("ação €") && ClipSync.Unpack(got).ContainsKey("Rich Text Format"), "copiar texto formatado envia");
        got = null;
        Sta(() => { var bmp = new System.Drawing.Bitmap(300, 200); bmp.SetPixel(5, 7, System.Drawing.Color.Red); System.Windows.Forms.Clipboard.SetImage(bmp); return 0; });
        Is(Wait(() => got != null, 6000), "copiar imagem envia");
        byte[] image = got; int before;
        b.Transfers.SendClip(ClipSync.Pack(new Dictionary<string, byte[]> { { "text", Encoding.Unicode.GetBytes("vindo de B: ã\0") } }));
        Thread.Sleep(600); before = n;
        Is(Sta(() => System.Windows.Forms.Clipboard.GetText()) == "vindo de B: ã", "texto recebido pode ser colado");
        Thread.Sleep(600); Is(n == before, "não devolve o que recebeu (sem eco)");
        b.Transfers.SendClip(image);
        Is(Wait(() => Sta(() => { var i = System.Windows.Forms.Clipboard.GetImage() as System.Drawing.Bitmap; return i != null && i.Width == 300 && i.GetPixel(5, 7).R == 255 && i.GetPixel(5, 7).G == 0; }), 6000), "imagem recebida pode ser colada");
        string f = Path.Combine(tmp, "é um.txt"); File.WriteAllText(f, "x");
        b.Transfers.SendClipFiles(new[] { f }, 1000);
        Is(Wait(() => Sta(() => System.Windows.Forms.Clipboard.GetFileDropList().Count == 1), 6000) && File.Exists(Sta(() => System.Windows.Forms.Clipboard.GetFileDropList()[0])), "arquivo recebido pode ser colado");
        Sta(() => { var l = new System.Collections.Specialized.StringCollection(); l.Add(f); System.Windows.Forms.Clipboard.SetFileDropList(l); return 0; });
        Is(Wait(() => files != null, 6000), "copiar arquivo envia");
        got = null;
        Sta(() => { var d = new System.Windows.Forms.DataObject(); d.SetData("UnicodeText", "senha"); d.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[] { 1 })); System.Windows.Forms.Clipboard.SetDataObject(d, true, 10, 50); return 0; });
        Thread.Sleep(1000); Is(got == null, "senha marcada como privada não é enviada");
        a.Stop(); b.Stop();
    }

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string g = args.Length > 0 ? args[0] : "tudo";
        if (g == "clipboard") return IsolatedClipboard();
        if (g == "logica" || g == "tudo")
        {
            foreach (var bad in new[] { "..\\a", "a\\..\\b", "C:\\x", "\\\\s\\x", "a:b", "", "CON", "nul.txt", "a\\", "a/b", "x." }) Is(!Transfers.SafePath(bad), "SafePath " + bad);
            Is(Transfers.SafePath("Pasta ção\\b.tar.gz"), "SafePath bom");
            Is(ClipSync.ParseDrop(ClipSync.BuildDrop(new[] { "C:\\á.txt", "D:\\b" })).SequenceEqual(new[] { "C:\\á.txt", "D:\\b" }), "lista de arquivos");
            Routing(); Receiving(); Crypto(); Updates();
        }
        try { if (g == "rede" || g == "tudo") Network(); if (g == "arquivos" || g == "tudo") Files(); if (g == "roteadores" || g == "tudo") Routers(); if (g == "mudanca" || g == "tudo") Moving(); if (g == "dentro") RealClipboard(args[1]); }
        finally { try { Directory.Delete(tmp, true); } catch { } }
        Console.WriteLine(g + ": " + ok + " verificações ok, " + fail + " falhas");
        return fail == 0 ? 0 : 1;
    }
}
