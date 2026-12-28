using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace IPhoneAI
{
    public static class Program
    {
        [STAThread]
        public static void Main()
        {
            var app = new Application();
            app.DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show(e.Exception.Message, "iPhone AI", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            app.Run(new MainWindow());
        }
    }

    public class MainWindow : Window
    {
        static readonly Brush Back = Rgb(0xF5, 0xF6, 0xF8), Panel = Brushes.White, Line = Rgb(0xDD, 0xE0, 0xE5),
            Text1 = Rgb(0x1C, 0x1F, 0x24), Text2 = Rgb(0x5F, 0x67, 0x73), Accent = Rgb(0x1F, 0x5F, 0xD6), Mine = Rgb(0xE3, 0xEC, 0xFC),
            Red = Rgb(0xB3, 0x26, 0x1E), Green = Rgb(0x1B, 0x7A, 0x3D);

        readonly Settings settings = Settings.Load();
        readonly List<KeyValuePair<string, string>> history = new List<KeyValuePair<string, string>>();
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        Client client;
        CancellationTokenSource running, uploading;
        bool polling;

        readonly ComboBox mode = new ComboBox { Padding = new Thickness(8, 5, 8, 5) };
        readonly TextBox host = Field(), code = Field(), system = Field(), maxTokens = Field(), url = Field();
        readonly Slider temperature = new Slider { Minimum = 0, Maximum = 1.5, TickFrequency = 0.1, IsSnapToTickEnabled = true };
        readonly TextBlock temperatureLabel = Label("");
        readonly TextBlock state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        readonly Button connect = Primary("Verbinden"), find = Plain("Zoek via wifi"), load = Plain("Laden"), push = Plain("Stuur bestand…"),
            pull = Plain("Download link"), send = Primary("Verstuur"), stop = Plain("Stop"), fresh = Plain("Nieuw gesprek"), save = Plain("Bewaar…");
        readonly ListBox models = new ListBox { MinHeight = 70, MaxHeight = 150, BorderBrush = Line };
        readonly StackPanel chat = new StackPanel { Margin = new Thickness(24, 16, 24, 16) };
        readonly ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        readonly TextBox input = Field();
        readonly TextBlock footer = Label("");

        public MainWindow()
        {
            Title = "iPhone AI";
            Width = 1080;
            Height = 740;
            MinWidth = 760;
            MinHeight = 480;
            Background = Back;
            Foreground = Text1;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 14;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            foreach (var m in new[] { "Automatisch (usb, dan wifi)", "Alleen usb", "Alleen wifi" }) mode.Items.Add(m);
            mode.SelectedIndex = settings.Mode == "usb" ? 1 : settings.Mode == "wifi" ? 2 : 0;
            host.Text = settings.Host;
            code.Text = settings.Token;
            code.FontFamily = new FontFamily("Consolas");
            system.Text = settings.System;
            system.AcceptsReturn = true;
            system.TextWrapping = TextWrapping.Wrap;
            system.MinHeight = 62;
            system.MaxHeight = 130;
            maxTokens.Text = settings.MaxTokens.ToString();
            temperature.Value = settings.Temperature;
            input.AcceptsReturn = true;
            input.TextWrapping = TextWrapping.Wrap;
            input.MinHeight = 44;
            input.MaxHeight = 180;
            input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

            var left = new StackPanel { Margin = new Thickness(16) };
            Add(left, Head("Verbinding"), mode, Label("Toegangscode"), code, Label("Wifi-adres (niet nodig bij usb)"), host, Row(connect, find), state);
            Add(left, Head("Modellen op de iPhone"), models, Row(load, push), Label("Link naar een .gguf-bestand"), url, Row(pull));
            Add(left, Head("Instellingen"), Label("Rol van de assistent"), system, temperatureLabel, temperature, Label("Maximale lengte (tokens)"), maxTokens);

            var side = new Border { Background = Panel, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 0), Width = 300,
                Child = new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };

            var top = Row(fresh, save);
            top.Margin = new Thickness(24, 12, 24, 0);
            top.HorizontalAlignment = HorizontalAlignment.Right;
            scroll.Content = chat;
            stop.Visibility = Visibility.Collapsed;
            stop.Margin = send.Margin = new Thickness(8, 0, 0, 0);
            send.VerticalAlignment = stop.VerticalAlignment = VerticalAlignment.Bottom;
            var compose = new DockPanel { Margin = new Thickness(24, 0, 24, 6) };
            DockPanel.SetDock(send, Dock.Right);
            DockPanel.SetDock(stop, Dock.Right);
            Add(compose, send, stop, input);
            footer.Margin = new Thickness(24, 0, 24, 12);
            footer.TextTrimming = TextTrimming.CharacterEllipsis;

            var main = new DockPanel();
            DockPanel.SetDock(top, Dock.Top);
            DockPanel.SetDock(footer, Dock.Bottom);
            DockPanel.SetDock(compose, Dock.Bottom);
            Add(main, top, footer, compose, scroll);

            var root = new DockPanel();
            DockPanel.SetDock(side, Dock.Left);
            Add(root, side, main);
            Content = root;

            connect.Click += (s, e) => Connect();
            find.Click += async (s, e) => await FindPhone();
            load.Click += async (s, e) => await LoadModel();
            models.MouseDoubleClick += async (s, e) => await LoadModel();
            push.Click += async (s, e) => await PushFile();
            pull.Click += async (s, e) => await Work(pull, c => c.Download(url.Text.Trim()), "Download gestart.");
            send.Click += async (s, e) => await Send();
            stop.Click += (s, e) => { if (running != null) running.Cancel(); };
            fresh.Click += (s, e) => { if (running == null) { history.Clear(); chat.Children.Clear(); Welcome(); } };
            save.Click += (s, e) => SaveChat();
            temperature.ValueChanged += (s, e) => ShowTemperature();
            input.PreviewKeyDown += async (s, e) =>
            {
                if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; await Send(); }
            };
            timer.Tick += async (s, e) => await Refresh();
            Closing += (s, e) =>
            {
                if (running != null) running.Cancel();
                if (uploading != null) uploading.Cancel();
                timer.Stop();
                TryStore();
                if (client != null) client.Dispose();
            };
            Loaded += (s, e) => { if (settings.Token != "") Connect(); };

            ShowTemperature();
            SetConnected(false);
            Welcome();
        }

        // ---- Acties ----

        bool TryStore()
        {
            int max;
            if (!int.TryParse(maxTokens.Text.Trim(), out max) || max < 1) { Say("De maximale lengte moet een getal boven 0 zijn.", Red); return false; }
            settings.Mode = mode.SelectedIndex == 1 ? "usb" : mode.SelectedIndex == 2 ? "wifi" : "auto";
            settings.Host = host.Text.Trim();
            settings.Token = code.Text.Trim().ToUpperInvariant();
            settings.System = system.Text;
            settings.Temperature = temperature.Value;
            settings.MaxTokens = max;
            try { settings.Save(); }
            catch (IOException e) { Say("Instellingen niet bewaard: " + e.Message, Red); }
            return true;
        }

        public async void Connect() { await ConnectAsync(); }

        public async Task ConnectAsync()
        {
            if (running != null || uploading != null || !TryStore()) return;
            timer.Stop();
            if (client != null) client.Dispose();
            client = null;
            SetConnected(false);
            connect.IsEnabled = false;
            Say("Verbinden…", Text2);
            try
            {
                client = await Task.Run(() => Client.Connect(settings));
                SetConnected(true);
                await Refresh();
                timer.Start();
                input.Focus();
            }
            catch (AppException e) { Say(e.Message, Red); }
            finally { connect.IsEnabled = true; }
        }

        async Task FindPhone()
        {
            find.IsEnabled = false;
            Say("Zoeken op je netwerk…", Text2);
            var found = await Task.Run(() => Client.Find());
            find.IsEnabled = true;
            if (found == null) { Say("Niet gevonden. Staat de app open en zit de iPhone op hetzelfde wifi-netwerk?", Red); return; }
            host.Text = found;
            Say("Gevonden op " + found + ".", Green);
            if (code.Text.Trim() != "") Connect();
        }

        async Task Refresh()
        {
            if (polling || client == null) return;
            polling = true;
            var c = client;
            try
            {
                var data = await Task.Run(() => Tuple.Create(c.Status(), c.Models()));
                if (c != client) return;
                Say("Verbonden via " + c.Route, Green);
                footer.Text = Client.Describe(data.Item1);
                footer.ToolTip = footer.Text;
                var selected = models.SelectedItem as ModelInfo;
                var name = selected == null ? null : selected.Name;
                models.Items.Clear();
                foreach (var m in data.Item2)
                {
                    models.Items.Add(m);
                    if (m.Name == name || (name == null && m.Loaded)) models.SelectedItem = m;
                }
            }
            catch (AppException e) { if (c == client) Say(e.Message, Red); }
            finally { polling = false; }
        }

        async Task Work(Button button, Action<Client> action, string success)
        {
            var c = client;
            if (c == null) return;
            button.IsEnabled = false;
            try
            {
                await Task.Run(() => action(c));
                await Refresh();
                Say(success, Green);
            }
            catch (AppException e) { Say(e.Message, Red); }
            finally { button.IsEnabled = client != null; }
        }

        async Task LoadModel()
        {
            var m = models.SelectedItem as ModelInfo;
            if (m == null) { Say("Kies eerst een model in de lijst.", Red); return; }
            Say("Model laden…", Text2);
            await Work(load, c => c.Load(m.Name), "Geladen: " + m.Name);
        }

        async Task PushFile()
        {
            if (uploading != null) { uploading.Cancel(); return; }
            var c = client;
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "GGUF-modellen (*.gguf)|*.gguf" };
            if (c == null || dialog.ShowDialog(this) != true) return;
            uploading = new CancellationTokenSource();
            timer.Stop();
            var last = -1;
            try
            {
                var cancel = uploading.Token;
                await Task.Run(() => c.Upload(dialog.FileName, p =>
                {
                    var percent = (int)(p * 100);
                    if (percent == last) return;
                    last = percent;
                    Dispatcher.BeginInvoke(new Action(() => { if (uploading != null) push.Content = "Stop (" + percent + "%)"; }));
                }, cancel));
                uploading = null;
                await Refresh();
                Say("Model verstuurd.", Green);
            }
            catch (AppException e) { Say(e.Message, Red); }
            catch (IOException e) { Say(e.Message, Red); }
            catch (OperationCanceledException) { Say("Versturen gestopt.", Text2); }
            finally
            {
                uploading = null;
                push.Content = "Stuur bestand…";
                if (client != null) timer.Start();
            }
        }

        public void SetInput(string text) { input.Text = text; }

        public async Task Send()
        {
            var question = input.Text.Trim();
            if (question == "" || running != null || client == null || !TryStore()) return;
            if (history.Count == 0) chat.Children.Clear();
            input.Clear();
            history.Add(new KeyValuePair<string, string>("user", question));
            Bubble(question, true);
            TextBlock note;
            var answer = Bubble("…", false, out note);
            note.Text = "De iPhone denkt na…";
            scroll.ScrollToEnd();

            running = new CancellationTokenSource();
            SetRunning(true);
            var started = false;
            var pending = new StringBuilder();
            var gate = new object();
            Action flush = () =>
            {
                string text;
                lock (gate) { text = pending.ToString(); pending.Clear(); }
                if (text == "") return;
                // Alleen meescrollen als je onderaan staat, zodat teruglezen kan.
                var atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 30;
                if (!started) { answer.Text = ""; started = true; }
                answer.AppendText(text);
                if (atEnd) scroll.ScrollToEnd();
            };
            var painter = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            painter.Tick += (s, e) => flush();
            painter.Start();
            try
            {
                var c = client;
                var messages = history.ToList();
                var token = running.Token;
                var result = await Task.Run(() => c.Chat(messages, settings, t => { lock (gate) pending.Append(t); }, token));
                flush();
                note.Text = result.FinishReason == "cancelled" ? "Gestopt" : result.Summary;
                if (result.Text == "") { history.RemoveAt(history.Count - 1); answer.Text = "(geen antwoord)"; }
                else history.Add(new KeyValuePair<string, string>("assistant", result.Text));
            }
            catch (AppException e)
            {
                flush();
                if (!started) answer.Text = "Geen antwoord ontvangen.";
                note.Text = e.Message;
                note.Foreground = Red;
                history.RemoveAt(history.Count - 1);
                if (input.Text == "") input.Text = question; // zodat je opnieuw kunt proberen
            }
            finally
            {
                painter.Stop();
                running.Dispose();
                running = null;
                SetRunning(false);
                input.Focus();
            }
        }

        void SaveChat()
        {
            if (history.Count == 0) { Say("Er is nog geen gesprek om te bewaren.", Text2); return; }
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Markdown (*.md)|*.md", FileName = "gesprek.md" };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                File.WriteAllText(dialog.FileName, string.Join("\r\n\r\n",
                    history.Select(m => (m.Key == "user" ? "## Jij" : "## iPhone") + "\r\n\r\n" + m.Value)), new UTF8Encoding(true));
            }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                Say(e.Message, Red);
            }
        }

        // ---- Weergave ----

        void Say(string text, Brush color) { state.Text = text; state.Foreground = color; }

        void ShowTemperature() { temperatureLabel.Text = "Creativiteit: " + temperature.Value.ToString("0.0"); }

        void SetConnected(bool on)
        {
            send.IsEnabled = load.IsEnabled = push.IsEnabled = pull.IsEnabled = on;
            if (!on) { models.Items.Clear(); footer.Text = "Niet verbonden"; }
        }

        void SetRunning(bool on)
        {
            send.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            stop.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            fresh.IsEnabled = connect.IsEnabled = !on;
        }

        void Welcome()
        {
            chat.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Text2, LineHeight = 24, Margin = new Thickness(0, 40, 0, 0),
                Text = "Open de app iPhone AI op je iPhone en neem de toegangscode links over.\nVerstuur met Enter, gebruik Shift+Enter voor een nieuwe regel." });
        }

        TextBox Bubble(string text, bool mine)
        {
            TextBlock note;
            return Bubble(text, mine, out note);
        }

        TextBox Bubble(string text, bool mine, out TextBlock note)
        {
            // Een alleen-lezen tekstvak, zodat je tekst kunt selecteren en kopiëren.
            var box = new TextBox { Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Foreground = Text1, FontSize = 15 };
            box.PreviewMouseWheel += (s, e) => { scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta / 2.0); e.Handled = true; };
            note = Label("");
            var content = new StackPanel();
            content.Children.Add(box);
            if (!mine)
            {
                var copy = new Button { Content = "Kopieer", Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = Accent,
                    FontSize = 12, Cursor = Cursors.Hand, Padding = new Thickness(6, 2, 0, 2) };
                copy.Click += (s, e) =>
                {
                    try { Clipboard.SetText(box.Text); copy.Content = "Gekopieerd"; }
                    catch (System.Runtime.InteropServices.COMException) { copy.Content = "Klembord bezet"; }
                };
                var bottom = new DockPanel { Margin = new Thickness(2, 6, 0, 0) };
                DockPanel.SetDock(copy, Dock.Right);
                note.Margin = new Thickness(0);
                note.VerticalAlignment = VerticalAlignment.Center;
                Add(bottom, copy, note);
                content.Children.Add(bottom);
            }
            chat.Children.Add(new Border { Child = content, Background = mine ? Mine : Panel, BorderBrush = Line, BorderThickness = new Thickness(mine ? 0 : 1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 9), MaxWidth = 720,
                Margin = new Thickness(mine ? 60 : 0, 0, mine ? 0 : 60, 12),
                HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left });
            return box;
        }

        static Brush Rgb(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        static void Add(System.Windows.Controls.Panel panel, params UIElement[] items) { foreach (var i in items) panel.Children.Add(i); }
        static TextBox Field() { return new TextBox { Padding = new Thickness(7, 6, 7, 6), BorderBrush = Line, Background = Brushes.White }; }
        static TextBlock Label(string text)
        {
            return new TextBlock { Text = text, Foreground = Text2, FontSize = 12, Margin = new Thickness(0, 9, 0, 3), TextWrapping = TextWrapping.Wrap };
        }
        static TextBlock Head(string text)
        {
            return new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 14, 0, 8) };
        }
        static Button Plain(string text)
        {
            return new Button { Content = text, Padding = new Thickness(12, 7, 12, 7), Background = Brushes.White, BorderBrush = Line, Foreground = Text1 };
        }
        static Button Primary(string text)
        {
            return new Button { Content = text, Padding = new Thickness(16, 7, 16, 7), Background = Accent, BorderBrush = Accent, Foreground = Brushes.White };
        }
        static WrapPanel Row(params UIElement[] items)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            foreach (var i in items) { ((FrameworkElement)i).Margin = new Thickness(0, 0, 8, 0); row.Children.Add(i); }
            return row;
        }
    }
}
