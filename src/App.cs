using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;

[assembly: AssemblyTitle("Nexora")]
[assembly: AssemblyProduct("Nexora")]
[assembly: AssemblyDescription("Compartilha mouse, teclado e arquivos entre PCs com Windows. Código aberto: https://github.com/RuanPactrick/Nexora")]
[assembly: AssemblyCompany("Ruan Pactrick")]
[assembly: AssemblyCopyright("Copyright 2026 Ruan Pactrick")]
[assembly: AssemblyVersion("1.3.1.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace Nexora
{
    /// Só para testes (--simular): registra o que seria digitado, sem mexer no PC.
    class LogSink : ISink
    {
        readonly string f; public LogSink(string f) { this.f = f; }
        void W(string s) { lock (f) File.AppendAllText(f, s + "\r\n"); }
        public void Move(int x, int y) { W("move " + x + " " + y); }
        public void Button(int b, bool d) { W("button " + b + " " + d); }
        public void Wheel(int d, bool h) { W("wheel " + d + " " + h); }
        public void Key(int v, int s, bool e, bool d) { W("key " + v + " " + s + " " + e + " " + d); }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            string dir = Arg(args, "--dados") ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Nexora");
            bool simulate = args.Contains("--simular"), restart = args.Contains("--reinicio");
            string key = "Nexora-" + (uint)StableHash(System.IO.Path.GetFullPath(dir).ToLowerInvariant());
            var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\" + key + "-mostrar");
            using (var mutex = new Mutex(false, "Local\\" + key))
            {
                bool mine;
                try { mine = mutex.WaitOne(restart ? 8000 : 0); } catch (AbandonedMutexException) { mine = true; }
                if (!mine) { show.Set(); return; }
                var cfg = Config.Load(dir);
                int port;
                if (int.TryParse(Arg(args, "--porta"), out port)) cfg.Port = port;
                string name = Arg(args, "--nome");
                if (name != null) cfg.Name = name;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                AppDomain.CurrentDomain.UnhandledException += (o, e) =>
                {
                    try { File.AppendAllText(System.IO.Path.Combine(dir, "erros.log"), DateTime.Now + "\r\n" + e.ExceptionObject + "\r\n\r\n"); } catch { }
                };
                new Ui(app, cfg, show, simulate).Run(!args.Contains("--bandeja"));
                Updater.Clean(Assembly.GetExecutingAssembly().Location);
                app.Run();
                mutex.ReleaseMutex();
            }
        }
        static string Arg(string[] a, string n) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
        static int StableHash(string s) { int h = 17; foreach (char c in s) h = unchecked(h * 31 + c); return h; }
    }

    class Ui
    {
        const double CW = 172, CH = 122;
        readonly Application app; readonly Config cfg; readonly Node node; readonly InputHost input; readonly ClipSync clip;
        readonly bool simulate;
        Window win; Canvas map; WF.NotifyIcon tray;
        bool quitting, loading;
        string dragId; Point dragStart; Vector dragOffset; bool dragMoved; Point origin;
        int warnTick; string warning;

        public Ui(Application a, Config c, EventWaitHandle show, bool sim)
        {
            app = a; cfg = c; simulate = sim;
            node = new Node(c);
            input = new InputHost(node);
            clip = new ClipSync(node);
            var t = new Thread(delegate() { while (true) { show.WaitOne(); app.Dispatcher.BeginInvoke((Action)Show); } }) { IsBackground = true };
            t.Start();
        }
        T F<T>(string n) where T : class { return (T)win.FindName(n); }

        public void Run(bool visible)
        {
            Theme();
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml")) win = (Window)XamlReader.Load(s);
            map = F<Canvas>("Map");
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("nexora.ico"))
                win.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            if (simulate) win.Title = "Nexora (simulação) - " + cfg.Name;
            win.SourceInitialized += delegate { TitleBar(); };
            BindOptions();
            BuildTray();

            var receiver = new Receiver(simulate ? (ISink)new LogSink(System.IO.Path.Combine(cfg.Dir, "entrada.log")) : new WindowsSink());
            node.GetScreens = input.LocalScreens;
            node.Busy = () => input.Router.Active != null || input.Router.Controller != null;
            node.Input += (l, m) =>
            {
                if (m[0] == (byte)M.Enter) input.Router.PeerEntered(l.Id);
                if (m[0] == (byte)M.LocalPos) { input.Router.PeerMovedItself(l.Id, Msg.Int(m, 0), Msg.Int(m, 1)); return; }
                receiver.Handle(l.Id, m);
                if (m[0] == (byte)M.Leave) input.Router.PeerLeft(l.Id);
            };
            node.PeerLost += id => { input.Router.PeerLost(id); receiver.Drop(id); };
            node.LockRequested += delegate { if (!simulate) Native.LockWorkStation(); };
            node.Changed += () => app.Dispatcher.BeginInvoke((Action)delegate
            {
                foreach (var l in node.Links()) input.Router.PeerScreensChanged(l.Id);
                Refresh();
            });
            node.Notice += s => Say(s);
            node.Transfers.FilesReceived += (from, files) =>
            {
                string s = (files.Count > 1 ? files.Count + " itens recebidos" : System.IO.Path.GetFileName(files[0]) + " recebido") + " de " + from + ".";
                Say(s);
                app.Dispatcher.BeginInvoke((Action)delegate { tray.ShowBalloonTip(4000, "Nexora", s, WF.ToolTipIcon.None); });
            };
            input.StateChangedEvent += () => app.Dispatcher.BeginInvoke((Action)Refresh);

            node.Transfers.CleanClipDir();
            if (!simulate) input.Start();
            node.Start();
            if (!simulate) clip.Start();

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += delegate { if (win.IsVisible) ShowProgress(); };
            timer.Start();
            // Logo após abrir e depois a cada 6 horas.
            var upd = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            upd.Tick += delegate { upd.Interval = TimeSpan.FromHours(6); if (cfg.CheckUpdates) CheckUpdate(false); };
            upd.Start();
            SystemEvents.UserPreferenceChanged += delegate { app.Dispatcher.BeginInvoke((Action)Theme); };
            app.SessionEnding += delegate { Quit(); };
            win.Closing += (o, e) =>
            {
                if (quitting) return;
                e.Cancel = true;
                win.Hide();
            };
            map.SizeChanged += delegate { Refresh(); };
            Refresh();
            if (visible) Show();
        }
        void Show() { win.Show(); if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal; win.Activate(); Refresh(); }
        void Quit()
        {
            if (quitting) return;
            quitting = true;
            if (!simulate) input.Stop();
            node.Stop();
            tray.Visible = false; tray.Dispose();
            app.Shutdown();
        }
        void Say(string s) { app.Dispatcher.BeginInvoke((Action)delegate { F<TextBlock>("Status").Text = s; }); }

        bool Dark()
        {
            if (cfg.Theme != null) return cfg.Theme == "escuro";
            try { return Convert.ToInt32(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1)) == 0; }
            catch { return false; }
        }
        void TitleBar()
        {
            IntPtr h = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            int on = Dark() ? 1 : 0;
            if (h != IntPtr.Zero) Native.DwmSetWindowAttribute(h, 20, ref on, 4);
        }
        void Theme()
        {
            bool light = !Dark();
            string[] k = { "Bg", "Raised", "Desk", "Ink", "Soft", "Line", "Off", "Accent", "OnAccent", "WarnBg", "WarnInk", "Screen" };
            string[] v = light
                ? new[] { "#FFFFFF", "#FAF8FF", "#EFE8FC", "#1B1127", "#625573", "#DCD0F0", "#A99ABF", "#6D28D9", "#FFFFFF", "#FFF0CC", "#744200", "#FFFFFF" }
                : new[] { "#08060C", "#110D19", "#040306", "#F3EEFB", "#AEA1C2", "#2E2440", "#5B4D73", "#A974FF", "#14042B", "#33260B", "#F8CE86", "#1A1427" };
            for (int i = 0; i < k.Length; i++)
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(v[i]));
                b.Freeze();
                app.Resources[k[i]] = b;
            }
            if (win == null) return;
            TitleBar();
            Refresh();
        }
        Brush B(string k) { return (Brush)app.Resources[k]; }

        // ---------- opções ----------
        void BindOptions()
        {
            loading = true;
            F<RadioButton>(Dark() ? "TDark" : "TLight").IsChecked = true;
            F<RadioButton>("TDark").Checked += delegate { cfg.Theme = "escuro"; cfg.Save(); Theme(); };
            F<RadioButton>("TLight").Checked += delegate { cfg.Theme = "claro"; cfg.Save(); Theme(); };
            Opt("OClip", () => cfg.ShareClipboard, x => { cfg.ShareClipboard = x; F<CheckBox>("OClipFiles").IsEnabled = x; });
            Opt("OClipFiles", () => cfg.ShareClipboardFiles, x => cfg.ShareClipboardFiles = x);
            F<CheckBox>("OClipFiles").Content = "Incluir arquivos (até " + cfg.ClipboardFilesLimitMB + " MB)";
            F<CheckBox>("OClipFiles").IsEnabled = cfg.ShareClipboard;
            Opt("OCorners", () => cfg.BlockCorners, x => cfg.BlockCorners = x);
            Opt("OWrap", () => cfg.Wrap, x => cfg.Wrap = x);
            Opt("OFull", () => cfg.SkipFullscreen, x => cfg.SkipFullscreen = x);
            Opt("OAuto", Autostart, SetAutostart);
            Opt("OUpd", () => cfg.CheckUpdates, x => cfg.CheckUpdates = x);
            F<TextBlock>("Ver").Text = "Nexora " + Current;
            F<Button>("CheckUpd").Click += delegate { CheckUpdate(true); };
            F<Button>("UpdNow").Click += delegate { InstallUpdate(); };
            var d = F<Slider>("Delay");
            d.Value = cfg.EdgeDelayMs;
            Action txt = () => F<TextBlock>("DelayText").Text = "Resistência da borda: " + (cfg.EdgeDelayMs == 0 ? "nenhuma" : cfg.EdgeDelayMs + " ms");
            txt();
            d.ValueChanged += delegate { cfg.EdgeDelayMs = (int)d.Value; txt(); cfg.Save(); };
            loading = false;

            F<Button>("Copy").Click += delegate
            {
                try { string ips = string.Join(",", node.MyAddrs().Take(5)); Clipboard.SetText(cfg.Code + (ips.Length > 0 ? "@" + ips : "")); F<TextBlock>("Status").Text = "Convite copiado. Cole no campo de código do outro PC."; }
                catch (COMException) { F<TextBlock>("Status").Text = "A área de transferência está ocupada. Tente de novo."; }
            };
            F<Button>("Join").Click += delegate { Join(); };
            F<TextBox>("Code").KeyDown += (o, e) => { if (e.Key == Key.Enter) Join(); };
            F<TextBox>("Ip").KeyDown += (o, e) => { if (e.Key == Key.Enter) Join(); };
            F<Button>("Hold").Click += delegate { input.Router.Locked = !input.Router.Locked; };
            F<Button>("LockAll").Click += delegate { node.LockAll(); };
            F<Button>("OpenFolder").Click += delegate
            {
                Directory.CreateDirectory(node.Transfers.DownloadDir);
                Process.Start("explorer.exe", "\"" + node.Transfers.DownloadDir + "\"");
            };
            F<Button>("NewCode").Click += delegate
            {
                if (cfg.Peers.Count > 0 && MessageBox.Show(win, "Este PC vai sair do grupo atual e precisará ser conectado de novo. Continuar?", "Gerar novo código",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                node.NewCode();
            };
            var adm = F<Button>("Admin");
            if (IsAdmin()) { adm.IsEnabled = false; adm.Content = "Rodando como administrador"; }
            adm.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo(Exe, RestartArgs()) { Verb = "runas", UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { return; }
                Quit();
            };
        }
        static string RestartArgs()
        {
            return string.Join(" ", Environment.GetCommandLineArgs().Skip(1).Where(x => x != "--reinicio" && x != "--bandeja")
                .Select(x => "\"" + x.TrimEnd('\\') + "\"")) + " --reinicio";
        }

        // ---------- atualização ----------
        Update update; Version announced; bool updating;
        static Version Current { get { return Updater.Norm(Assembly.GetExecutingAssembly().GetName().Version); } }
        void CheckUpdate(bool asked)
        {
            if (updating) return;
            var b = F<Button>("CheckUpd");
            if (asked) { b.IsEnabled = false; b.Content = "Procurando..."; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                Update u = null; string err = null;
                try { u = Updater.Check(Current); } catch (Exception e) { err = e.Message; }
                app.Dispatcher.BeginInvoke((Action)delegate
                {
                    b.IsEnabled = true; b.Content = "Procurar atualizações";
                    if (u != null)
                    {
                        update = u;
                        F<TextBlock>("UpdText").Text = "Nexora " + u.Version + " disponível. Atualize também os outros PCs.";
                        F<Border>("UpdBox").Visibility = Visibility.Visible;
                        if (!asked && !win.IsVisible && announced != u.Version)
                            tray.ShowBalloonTip(6000, "Nexora " + u.Version + " disponível", "Abra o Nexora para atualizar.", WF.ToolTipIcon.None);
                        announced = u.Version;
                    }
                    else if (asked) F<TextBlock>("Status").Text = err == null ? "Você já tem a versão mais nova (" + Current + ")." : "Não consegui procurar atualizações: " + err;
                });
            });
        }
        void InstallUpdate()
        {
            if (update == null || updating) return;
            updating = true;
            var b = F<Button>("UpdNow"); var t = F<TextBlock>("UpdText");
            b.IsEnabled = false;
            t.Text = "Baixando o Nexora " + update.Version + "...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                try
                {
                    string novo = Updater.Prepare(update, Exe, x => app.Dispatcher.BeginInvoke((Action)delegate { t.Text = "Baixando o Nexora " + update.Version + "... " + (int)(x * 100) + "%"; }));
                    Updater.Swap(Exe, novo);
                    try { Process.Start(new ProcessStartInfo(Exe, RestartArgs()) { UseShellExecute = false }); }
                    catch { Updater.Undo(Exe); throw; }
                }
                catch (Exception e) { err = e.Message; }
                app.Dispatcher.BeginInvoke((Action)delegate
                {
                    if (err == null) { Quit(); return; }
                    updating = false; b.IsEnabled = true;
                    t.Text = "A atualização falhou: " + err + ". A versão atual continua funcionando.";
                });
            });
        }

        void Opt(string n, Func<bool> get, Action<bool> set)
        {
            var c = F<CheckBox>(n);
            c.IsChecked = get();
            RoutedEventHandler h = delegate { if (!loading) { set(c.IsChecked == true); cfg.Save(); } };
            c.Checked += h; c.Unchecked += h;
        }
        static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }
        static bool IsAdmin() { using (var i = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(i).IsInRole(WindowsBuiltInRole.Administrator); }
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static bool Autostart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && (k.GetValue("Nexora") as string ?? "").StartsWith("\"" + Exe + "\"", StringComparison.OrdinalIgnoreCase);
        }
        static void SetAutostart(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (on) k.SetValue("Nexora", "\"" + Exe + "\" --bandeja"); else k.DeleteValue("Nexora", false);
        }

        void Join()
        {
            var b = F<Button>("Join");
            if (!b.IsEnabled) return;
            string code = F<TextBox>("Code").Text, ip = F<TextBox>("Ip").Text;
            b.IsEnabled = false; b.Content = "Procurando o outro PC...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                try { err = node.Join(code, ip); } catch (Exception e) { err = e.Message; }
                app.Dispatcher.BeginInvoke((Action)delegate
                {
                    b.IsEnabled = true; b.Content = "Conectar";
                    var m = F<TextBlock>("JoinMsg");
                    m.Text = err ?? "";
                    if (err != null) F<Expander>("IpBox").IsExpanded = true;
                    m.Visibility = err == null ? Visibility.Collapsed : Visibility.Visible;
                    if (err == null) { F<TextBox>("Code").Text = ""; F<TextBox>("Ip").Text = ""; F<TextBlock>("Status").Text = "Código aceito. Conectando os PCs..."; }
                });
            });
        }

        // ---------- bandeja ----------
        void BuildTray()
        {
            System.Drawing.Icon ic;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("nexora.ico")) ic = new System.Drawing.Icon(s, WF.SystemInformation.SmallIconSize);
            var menu = new WF.ContextMenuStrip();
            menu.Items.Add("Abrir o Nexora", null, delegate { Show(); });
            var hold = new WF.ToolStripMenuItem("Prender cursor neste PC", null, delegate { input.Router.Locked = !input.Router.Locked; });
            menu.Items.Add(hold);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add("Sair", null, delegate { Quit(); });
            menu.Opening += delegate { hold.Checked = input.Router.Locked; };
            tray = new WF.NotifyIcon { Icon = ic, Text = "Nexora", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (o, e) => { if (e.Button == WF.MouseButtons.Left) Show(); };
        }

        // ---------- tela ----------
        static string LocalIps()
        {
            var r = new List<string>();
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                if (n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
                    r.AddRange(n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => a.Address.ToString()));
            return string.Join(", ", r);
        }
        string Warning()
        {
            if (node.ListenError != null) return node.ListenError;
            if (input.HookError != null) return input.HookError;
            if (Process.GetProcessesByName("MouseWithoutBorders").Length > 0)
                return "O Mouse without Borders também está aberto. Feche-o nos dois PCs antes de usar o Nexora, para um não disputar o mouse com o outro.";
            return null;
        }
        void Refresh()
        {
            if (win == null || !win.IsVisible || dragId != null) return;
            var lay = node.LayoutCopy();
            var links = node.Links();
            string active = input.Router.Active, ctl = input.Router.Controller;
            Func<string, string> nm = id => { var p = node.Peers().FirstOrDefault(x => x.Id == id); return p == null ? "outro PC" : p.Name; };
            F<TextBlock>("Headline").Text = active != null ? "Controlando " + nm(active) : ctl != null ? "Controlado por " + nm(ctl)
                : links.Count == 0 ? "Nenhum PC conectado" : links.Count == 1 ? "Conectado a " + nm(links[0].Id) : links.Count + " PCs conectados";
            F<TextBlock>("Sub").Text = lay.Cells.Count > 1
                ? "Arraste as telas para a posição real na mesa. Solte arquivos sobre um PC para enviá-los."
                : "Use o código ao lado para conectar o primeiro PC.";
            F<Button>("Hold").Content = input.Router.Locked ? "Soltar cursor" : "Prender cursor";
            F<TextBox>("MyCode").Text = cfg.Code;
            var str = node.Strangers();
            F<TextBlock>("Seen").Text = str.Count == 0 ? "" : "Na rede: " + string.Join(", ", str.Select(s => s.Name).Take(6));
            if (warnTick++ % 3 == 0)
            {
                warning = Warning();
                F<TextBlock>("MyIp").Text = "IP deste PC: " + LocalIps();
            }
            F<TextBlock>("Warn").Text = warning ?? "";
            F<Border>("WarnBox").Visibility = warning == null ? Visibility.Collapsed : Visibility.Visible;

            int c0 = lay.Cells.Values.Min(c => c[0]), c1 = lay.Cells.Values.Max(c => c[0]), r0 = lay.Cells.Values.Min(c => c[1]), r1 = lay.Cells.Values.Max(c => c[1]);
            origin = new Point(map.ActualWidth / 2 - (c0 + c1 + 1) * CW / 2, map.ActualHeight / 2 - (r0 + r1 + 1) * CH / 2);
            map.Children.Clear();
            int n = 1;
            foreach (string id in lay.Order())
            {
                var card = Card(id, n++, node.Get(id), id == (active ?? cfg.MachineId) && ctl == null, id == cfg.MachineId ? cfg.Name : nm(id));
                Canvas.SetLeft(card, origin.X + lay.Cells[id][0] * CW);
                Canvas.SetTop(card, origin.Y + lay.Cells[id][1] * CH);
                map.Children.Add(card);
            }
        }
        FrameworkElement Card(string id, int num, Link l, bool here, string name)
        {
            bool me = id == cfg.MachineId, on = me || l != null;
            string state = me ? "este PC" : l == null ? (node.Seeking ? "procurando..." : "desconectado") : l.LatencyMs < 0 ? "conectado" : l.LatencyMs < 1 ? "menos de 1 ms" : l.LatencyMs + " ms";
            if (l != null && l.Rank > 0) state += ", pela internet";
            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
            txt.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = here ? B("OnAccent") : B("Ink") });
            txt.Children.Add(new TextBlock { Text = state, FontSize = 12, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 3, 0, 0), Foreground = here ? B("OnAccent") : B("Soft") });
            var g = new Grid();
            g.Children.Add(txt);
            g.Children.Add(new TextBlock { Text = "F" + num, FontSize = 11, Margin = new Thickness(9, 6, 0, 0), Foreground = here ? B("OnAccent") : B("Soft"), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left });
            var screen = new Border { Height = 92, CornerRadius = new CornerRadius(7), Background = here ? B("Accent") : B("Screen"), BorderBrush = here ? B("Accent") : B("Line"), BorderThickness = new Thickness(1.5), Child = g };
            var stand = new Rectangle { Width = 46, Height = 5, RadiusX = 2.5, RadiusY = 2.5, Fill = here ? B("Accent") : B("Off"), Margin = new Thickness(0, 5, 0, 0) };
            var card = new StackPanel { Width = CW - 14, Margin = new Thickness(7, 10, 7, 0), Opacity = on ? 1 : 0.6, Cursor = Cursors.SizeAll, Background = Brushes.Transparent, Tag = id };
            card.Children.Add(screen); card.Children.Add(stand);

            card.MouseLeftButtonDown += (o, e) =>
            {
                dragId = id; dragMoved = false; dragStart = e.GetPosition(map);
                dragOffset = dragStart - new Point(Canvas.GetLeft(card), Canvas.GetTop(card));
                Panel.SetZIndex(card, 5);
                card.CaptureMouse();
            };
            card.MouseMove += (o, e) =>
            {
                if (dragId != id) return;
                var p = e.GetPosition(map);
                if ((p - dragStart).Length > 5) dragMoved = true;
                if (dragMoved) { Canvas.SetLeft(card, p.X - dragOffset.X); Canvas.SetTop(card, p.Y - dragOffset.Y); }
            };
            card.MouseLeftButtonUp += (o, e) => { if (dragId == id) card.ReleaseMouseCapture(); };
            card.LostMouseCapture += (o, e) =>
            {
                if (dragId != id) return;
                dragId = null;
                if (dragMoved) Drop(id, (int)Math.Round((Canvas.GetLeft(card) - origin.X) / CW), (int)Math.Round((Canvas.GetTop(card) - origin.Y) / CH));
                Refresh();
            };
            if (!me)
            {
                var menu = new ContextMenu { Style = (Style)win.FindResource("Menu") };
                if (l != null) menu.Items.Add(Item("Ir para este PC", () => input.Router.GoTo(id)));
                if (l != null) menu.Items.Add(Item("Enviar arquivos...", () =>
                {
                    var d = new OpenFileDialog { Multiselect = true, Title = "Enviar para " + name };
                    if (d.ShowDialog(win) == true) node.Transfers.SendFiles(id, d.FileNames);
                }));
                if (l == null) menu.Items.Add(Item("Ligar pela rede", () => Say(node.Wake(id)
                    ? "Sinal enviado a " + name + ". Só funciona se o Wake-on-LAN estiver ativo nele." : "Ainda não sei o endereço de rede desse PC.")));
                if (l == null) menu.Items.Add(Item("Remover da lista", () => node.Forget(id)));
                card.ContextMenu = menu;
                card.AllowDrop = l != null;
                card.DragOver += (o, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
                card.DragEnter += delegate { screen.BorderBrush = B("Accent"); };
                card.DragLeave += delegate { screen.BorderBrush = here ? B("Accent") : B("Line"); };
                card.Drop += (o, e) => { var f = e.Data.GetData(DataFormats.FileDrop) as string[]; if (f != null) node.Transfers.SendFiles(id, f); };
            }
            return card;
        }
        MenuItem Item(string t, Action a) { var i = new MenuItem { Header = t, Style = (Style)win.FindResource("MenuEntry") }; i.Click += delegate { a(); }; return i; }
        void Drop(string id, int col, int row)
        {
            var cells = node.LayoutCopy().Cells;
            int[] old;
            if (!cells.TryGetValue(id, out old) || (old[0] == col && old[1] == row)) return;
            string other = cells.FirstOrDefault(k => k.Value[0] == col && k.Value[1] == row).Key;
            if (other != null) cells[other] = old; // lugar ocupado: troca
            cells[id] = new[] { col, row };
            node.SetLayout(cells);
        }
        void ShowProgress()
        {
            var p = node.Transfers.Active();
            F<Grid>("ProgBox").Visibility = p.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (p.Count == 0) return;
            F<TextBlock>("ProgText").Text = p[0].Text + "  " + (int)(p[0].Fraction * 100) + "%" + (p.Count > 1 ? "  (+" + (p.Count - 1) + ")" : "");
            F<ProgressBar>("Prog").Value = p[0].Fraction;
        }
    }
}
