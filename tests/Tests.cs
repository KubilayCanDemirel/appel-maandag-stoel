using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace IPhoneAI
{
    static class Tests
    {
        static int failed;
        static string bin;
        static FakePhone phone;

        static void Check(string name, bool ok, string detail = "")
        {
            Console.WriteLine((ok ? "  ok    " : "  FOUT  ") + name + (ok ? "" : "  -> " + detail));
            if (!ok) failed++;
        }

        static string Throws(Action a)
        {
            try { a(); return ""; } catch (AppException e) { return e.Message; }
        }

        static List<KeyValuePair<string, string>> Q(string text) { return new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("user", text) }; }

        [STAThread]
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            bin = args[0];
            var temp = args[1];
            phone = new FakePhone();
            Environment.SetEnvironmentVariable("IPHONE_AI_USBMUX_PORT", phone.MuxPort.ToString());
            Environment.SetEnvironmentVariable("IPHONE_AI_CONFIG", Path.Combine(temp, "config"));

            var s = new Settings { Token = FakePhone.Token, Host = "127.0.0.1:" + phone.HttpPort };
            s.Save();
            Check("instellingen komen terug", Settings.Load().Token == FakePhone.Token && Settings.Load().Host == s.Host);
            Check("toegangscode staat niet leesbaar op schijf", !File.ReadAllText(Path.Combine(temp, "config", "config.json")).Contains(FakePhone.Token));

            var part = args[2];
            foreach (var mode in new[] { "usb", "wifi" }.Where(x => x == part))
            {
                s.Mode = mode;
                using (var c = Client.Connect(s))
                {
                    Check(mode + ": juiste route", c.Route == mode, c.Route);
                    Check(mode + ": modellen", c.Models().Count == 2);
                    c.Load("qwen-3b.gguf");
                    Check(mode + ": laden", c.Models().Single(m => m.Loaded).Name == "qwen-3b.gguf");
                    var pieces = 0;
                    var r = c.Chat(Q("wat is é?"), s, t => pieces++, CancellationToken.None);
                    Check(mode + ": streaming in stukken", pieces > 10, pieces.ToString());
                    Check(mode + ": accenten en emoji", r.Text.Contains("🎉") && r.Text.Contains("café") && r.Text.Contains("wat is é?"), r.Text);
                    Check(mode + ": snelheid", Math.Abs(r.TokensPerSecond - 17.4) < 0.01);

                    phone.SawDisconnect = false;
                    var cancel = new CancellationTokenSource(400);
                    r = c.Chat(Q("lang"), s, t => { }, cancel.Token);
                    Check(mode + ": stoppen behoudt tekst", r.FinishReason == "cancelled" && r.Text.StartsWith("woord1 "), r.FinishReason);
                    for (var i = 0; i < 30 && !phone.SawDisconnect; i++) Thread.Sleep(100);
                    Check(mode + ": stop bereikt de iPhone", phone.SawDisconnect);

                    Check(mode + ": modelfout gemeld", Throws(() => c.Chat(Q("kapot"), s, t => { }, CancellationToken.None)).Contains("Rekenfout"));
                    Check(mode + ": wegvallen gemeld", Throws(() => c.Chat(Q("wegvallen"), s, t => { }, CancellationToken.None)) != "");

                    var file = Path.Combine(temp, "nieuw-" + mode + ".gguf");
                    var data = new byte[5000000];
                    Encoding.ASCII.GetBytes("GGUF").CopyTo(data, 0);
                    File.WriteAllBytes(file, data);
                    double last = 0;
                    c.Upload(file, p => last = p, CancellationToken.None);
                    Check(mode + ": bestand sturen", last == 1 && phone.Files[Path.GetFileName(file)] == data.Length);
                    var again = Throws(() => c.Upload(file, null, CancellationToken.None));
                    Check(mode + ": dubbel bestand geweigerd", again.Contains("staat"), again);
                    c.Delete(Path.GetFileName(file));
                }
            }
            if (part == "venster") Gui(Path.Combine(temp, "gui.png"));
            if (part == "overig") Rest(s, temp);
            return failed == 0 ? 0 : 1;
        }

        static void Rest(Settings s, string temp)
        {
            var wrong = Path.Combine(temp, "nep.gguf");
            File.WriteAllText(wrong, "geen model");
            using (var c = Client.Connect(s)) Check("nepbestand geweigerd", Throws(() => c.Upload(wrong, null, CancellationToken.None)).Contains("geen GGUF"));

            var bad = new Settings { Token = "FOUT", Mode = "wifi", Host = s.Host };
            Check("verkeerde code", Throws(() => Client.Connect(bad)).Contains("toegangscode"));
            s.Mode = "auto";
            using (var c = Client.Connect(s)) Check("auto kiest usb", c.Route == "usb");
            phone.Plugged = false;
            using (var c = Client.Connect(s)) Check("auto valt terug op wifi", c.Route == "wifi");
            s.Mode = "usb";
            Check("geen kabel geeft uitleg", Throws(() => Client.Connect(s)).Contains("Geen iPhone gevonden"));
            phone.Plugged = true;

            Console.WriteLine("Console:");
            s.Mode = "auto";
            s.Save();
            string err;
            var o = Cli("--model qwen hallo daar", null, out err);
            Check("vraag", o.Contains("\"hallo daar\"") && o.Contains("🎉"), o + err);
            Check("statistiek op stderr", err.Contains("tokens/s") && !o.Contains("tokens/s"), err);
            Check("model gekozen op deel van naam", phone.LastBody.Contains("qwen-3b.gguf"), phone.LastBody);
            o = Cli("\"vat samen\"", "piped tékst", out err);
            Check("invoer via pipe", o.Contains("vat samen\n\npiped tékst"), o + err);
            Check("status", Cli("status", null, out err).Contains("via usb"));
            Check("models", Cli("models", null, out err).Contains("llama-1b.gguf"));
            Cli("--onzin", null, out err);
            Check("onbekende optie", err.Contains("Onbekende optie"));

            Console.WriteLine("Tunnel voor andere programma's:");
            using (var t = new UsbTunnel(0))
            using (var web = new WebClient { Proxy = null })
            {
                web.Headers["Authorization"] = "Bearer " + FakePhone.Token;
                Check("OpenAI-adres via usb", web.DownloadString("http://127.0.0.1:" + t.Port + "/v1/models").Contains("qwen-3b"));
            }

        }

        static string Cli(string arguments, string input, out string error)
        {
            var p = Process.Start(new ProcessStartInfo(Path.Combine(bin, "iphone-ai.exe"), arguments) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 });
            if (input != null) { var b = Encoding.UTF8.GetBytes(input); p.StandardInput.BaseStream.Write(b, 0, b.Length); }
            p.StandardInput.Close();
            var e = p.StandardError.ReadToEndAsync();
            var o = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(20000)) p.Kill();
            error = e.Result;
            return o;
        }

        static void Gui(string png)
        {
            var app = new Application();
            var w = new MainWindow { ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = 0 };
            app.DispatcherUnhandledException += (s, e) => { Check("venster zonder fouten", false, e.Exception.ToString()); e.Handled = true; app.Shutdown(); };
            var limit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            limit.Tick += (s, e) => { Check("venster klaar binnen 25 s", false); app.Shutdown(); };
            limit.Start();
            w.Loaded += async (s, e) =>
            {
                await Task.Delay(2500);
                w.SetInput("Schrijf een kleine functie");
                await w.Send();
                w.SetInput("kapot");
                await w.Send();
                await Task.Delay(300);
                w.UpdateLayout();
                var root = (FrameworkElement)w.Content;
                var image = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                var visual = new DrawingVisual();
                using (var d = visual.RenderOpen())
                {
                    var area = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
                    d.DrawRectangle(w.Background, null, area);
                    d.DrawRectangle(new VisualBrush(root), null, area);
                }
                image.Render(visual);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var f = File.Create(png)) encoder.Save(f);
                Check("venster voert gesprek", phone.LastBody.Contains("Schrijf een kleine functie"), phone.LastBody);
                w.Close();
                app.Shutdown();
            };
            app.Run(w);
        }
    }
}
