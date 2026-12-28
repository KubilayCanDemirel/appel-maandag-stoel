using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace IPhoneAI
{
    static class Cli
    {
        const string Help = @"iphone-ai - gebruik het AI-model op je iPhone

  iphone-ai                      gesprek voeren
  iphone-ai ""je vraag""           een vraag stellen
  type tekst.txt | iphone-ai ""vat samen""

  iphone-ai setup                verbinding instellen
  iphone-ai status               toestand van de iPhone
  iphone-ai models               modellen op de iPhone
  iphone-ai load <model>         model laden
  iphone-ai pull <https-link>    iPhone laat zelf een model downloaden
  iphone-ai push <bestand.gguf>  model vanaf de pc sturen (zonder internet)
  iphone-ai remove <model>       model van de iPhone verwijderen
  iphone-ai tunnel [poort]       usb doorgeven op http://127.0.0.1:8080/v1

Opties: --usb  --wifi [adres]  --model <naam>  --system <tekst>
        --temp <0-2>  --max <tokens>  --quiet";

        static CancellationTokenSource current;

        static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.CancelKeyPress += (s, e) =>
            {
                // Eerste Ctrl+C stopt het antwoord, niet het programma.
                var c = current;
                if (c != null && !c.IsCancellationRequested) { e.Cancel = true; c.Cancel(); }
            };
            try { return Run(args); }
            catch (AppException e) { return Fail(e.Message); }
            catch (OperationCanceledException) { return Fail("Gestopt."); }
            catch (IOException e) { return Fail(e.Message); }
            catch (UnauthorizedAccessException e) { return Fail(e.Message); }
        }

        static int Fail(string message)
        {
            Colored(ConsoleColor.Red, message, true);
            return 1;
        }

        static void Colored(ConsoleColor color, string text, bool error = false)
        {
            Console.ForegroundColor = color;
            (error ? Console.Error : Console.Out).WriteLine(text);
            Console.ResetColor();
        }

        static int Run(string[] args)
        {
            var s = Settings.Load();
            var rest = new List<string>();
            var quiet = false;
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                Func<string> next = () =>
                {
                    if (i + 1 >= args.Length) throw new AppException("Na " + a + " ontbreekt een waarde.");
                    return args[++i];
                };
                switch (a)
                {
                    case "-h": case "--help": case "/?": Console.WriteLine(Help); return 0;
                    case "--usb": s.Mode = "usb"; break;
                    case "--wifi":
                        s.Mode = "wifi";
                        System.Net.IPAddress ip;
                        if (i + 1 < args.Length && System.Net.IPAddress.TryParse(args[i + 1].Split(':')[0], out ip) && args[i + 1].Contains(".")) s.Host = args[++i];
                        break;
                    case "--model": s.Model = next(); break;
                    case "--system": s.System = next(); break;
                    case "--quiet": quiet = true; break;
                    case "--temp":
                        double t;
                        if (!double.TryParse(next().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out t) || t < 0 || t > 2)
                            throw new AppException("--temp moet tussen 0 en 2 liggen.");
                        s.Temperature = t;
                        break;
                    case "--max":
                        int m;
                        if (!int.TryParse(next(), out m) || m < 1) throw new AppException("--max moet een getal boven 0 zijn.");
                        s.MaxTokens = m;
                        break;
                    default:
                        if (a.StartsWith("--")) throw new AppException("Onbekende optie: " + a);
                        rest.Add(a);
                        break;
                }
            }

            var command = rest.Count > 0 ? rest[0].ToLowerInvariant() : "";
            var argument = rest.Count > 1 ? rest[1] : "";
            // Een vraag van meerdere woorden zonder aanhalingstekens is geen opdracht.
            if (rest.Count <= 2)
            {
                switch (command)
                {
                    case "setup": if (rest.Count == 1) return Setup(s); break;
                    case "status": if (rest.Count == 1) { With(s, c => Console.WriteLine("Verbonden via " + c.Route + ": " + Client.Describe(c.Status()))); return 0; } break;
                    case "models": if (rest.Count == 1) { With(s, c => PrintModels(c.Models())); return 0; } break;
                    case "load": Need(argument, "load <model>"); With(s, c => { c.Load(Match(c, argument)); Console.WriteLine("Geladen."); }); return 0;
                    case "pull": Need(argument, "pull <https-link>"); With(s, c => Pull(c, argument)); return 0;
                    case "push": Need(argument, "push <bestand.gguf>"); With(s, c => Push(c, argument)); return 0;
                    case "remove": Need(argument, "remove <model>"); With(s, c => Remove(c, argument)); return 0;
                    case "tunnel": return Tunnel(argument);
                    case "help": Console.WriteLine(Help); return 0;
                }
            }

            var question = string.Join(" ", rest);
            if (Console.IsInputRedirected)
            {
                using (var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), true))
                {
                    var piped = reader.ReadToEnd().Trim();
                    if (piped != "") question = question == "" ? piped : question + "\n\n" + piped;
                }
                if (question == "") throw new AppException("Geen vraag ontvangen.");
            }
            With(s, c =>
            {
                if (s.Model != "") s.Model = Match(c, s.Model);
                if (question != "")
                {
                    var history = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("user", question) };
                    Ask(c, s, history, quiet);
                }
                else Interactive(c, s);
            });
            return 0;
        }

        static void Need(string value, string usage)
        {
            if (value == "") throw new AppException("Gebruik: iphone-ai " + usage);
        }

        static void With(Settings s, Action<Client> action)
        {
            using (var c = Client.Connect(s)) action(c);
        }

        static ChatResult Ask(Client c, Settings s, List<KeyValuePair<string, string>> history, bool quiet)
        {
            using (current = new CancellationTokenSource())
            {
                try
                {
                    var result = c.Chat(history, s, t => { Console.Write(t); Console.Out.Flush(); }, current.Token);
                    Console.WriteLine();
                    // Naar stderr, zodat het antwoord schoon naar een bestand kan.
                    if (!quiet) Colored(ConsoleColor.DarkGray, result.FinishReason == "cancelled" ? "gestopt" : result.Summary, true);
                    return result;
                }
                finally { current = null; }
            }
        }

        static void Interactive(Client c, Settings s)
        {
            Colored(ConsoleColor.Green, "Verbonden via " + c.Route + " · " + Client.Describe(c.Status()));
            Colored(ConsoleColor.DarkGray, "/nieuw  /modellen  /model <naam>  /systeem <tekst>  /bewaar <bestand>  /stop     Ctrl+C breekt een antwoord af");
            var history = new List<KeyValuePair<string, string>>();
            while (true)
            {
                Console.ForegroundColor = ConsoleColor.Cyan;
                Console.Write("\n> ");
                Console.ResetColor();
                var line = Console.ReadLine();
                if (line == null) return;
                line = line.Trim();
                if (line == "") continue;
                var space = line.IndexOf(' ');
                var command = space < 0 ? line : line.Substring(0, space);
                var argument = space < 0 ? "" : line.Substring(space + 1).Trim();
                try
                {
                    switch (command)
                    {
                        case "/stop": case "/exit": case "/quit": return;
                        case "/nieuw": history.Clear(); Console.WriteLine("Nieuw gesprek."); continue;
                        case "/modellen": PrintModels(c.Models()); continue;
                        case "/model": Need(argument, "… /model <naam>"); s.Model = Match(c, argument); c.Load(s.Model); Console.WriteLine("Geladen: " + s.Model); continue;
                        case "/systeem": s.System = argument; Console.WriteLine("Aangepast."); continue;
                        case "/bewaar":
                            Need(argument, "… /bewaar <bestand>");
                            if (File.Exists(argument)) throw new AppException("Dat bestand bestaat al.");
                            File.WriteAllText(argument, Transcript(history), new UTF8Encoding(true));
                            Console.WriteLine("Bewaard.");
                            continue;
                    }
                    history.Add(new KeyValuePair<string, string>("user", line));
                    var result = Ask(c, s, history, false);
                    if (result.Text != "") history.Add(new KeyValuePair<string, string>("assistant", result.Text));
                    else history.RemoveAt(history.Count - 1);
                }
                catch (Exception e)
                {
                    if (!(e is AppException || e is IOException || e is UnauthorizedAccessException || e is ArgumentException)) throw;
                    if (history.Count > 0 && history[history.Count - 1].Key == "user") history.RemoveAt(history.Count - 1);
                    Fail(e.Message);
                }
            }
        }

        static string Transcript(IEnumerable<KeyValuePair<string, string>> history)
        {
            return string.Join("\r\n\r\n", history.Select(m => (m.Key == "user" ? "## Jij" : "## iPhone") + "\r\n\r\n" + m.Value));
        }

        static void PrintModels(List<ModelInfo> models)
        {
            if (models.Count == 0) Console.WriteLine("Nog geen modellen. Download er een in de iPhone-app, of gebruik pull of push.");
            foreach (var m in models) Console.WriteLine(m);
        }

        /// <summary>Een deel van de naam is genoeg, zolang het maar bij één model past.</summary>
        static string Match(Client c, string text)
        {
            var names = c.Models().Select(m => m.Name).ToList();
            var exact = names.FirstOrDefault(n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var hits = names.Where(n => n.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (hits.Count == 1) return hits[0];
            throw new AppException(hits.Count == 0 ? "Geen model gevonden met '" + text + "'." : "Meerdere modellen passen: " + string.Join(", ", hits));
        }

        static void Progress(string label, double value)
        {
            if (!Console.IsOutputRedirected) Console.Write("\r" + label + " " + (value * 100).ToString("0") + "%   ");
        }

        static void Pull(Client c, string url)
        {
            c.Download(url);
            while (true)
            {
                var s = c.Status();
                if (Json.Str(s, "download_error") != "") { Console.WriteLine(); throw new AppException(Json.Str(s, "download_error")); }
                var d = Json.Obj(s, "download");
                if (d == null) break;
                Progress("Downloaden", Json.Num(d, "progress"));
                Thread.Sleep(1000);
            }
            Console.WriteLine("\nKlaar.");
        }

        static void Push(Client c, string file)
        {
            using (current = new CancellationTokenSource())
            {
                try { c.Upload(file, p => Progress("Versturen", p), current.Token); }
                finally { current = null; }
            }
            Console.WriteLine("\nKlaar.");
        }

        static void Remove(Client c, string text)
        {
            var name = Match(c, text);
            Console.Write("'" + name + "' definitief van de iPhone verwijderen? (j/n) ");
            var answer = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
            if (answer != "j" && answer != "ja") { Console.WriteLine("Niet verwijderd."); return; }
            c.Delete(name);
            Console.WriteLine("Verwijderd.");
        }

        static int Tunnel(string argument)
        {
            var port = 8080;
            if (argument != "" && (!int.TryParse(argument, out port) || port < 1 || port > 65535)) throw new AppException("Ongeldige poort.");
            using (UsbMux.Connect(Client.PhonePort)) { }
            using (var tunnel = new UsbTunnel(port))
            {
                Console.WriteLine("De iPhone is via usb bereikbaar op http://127.0.0.1:" + tunnel.Port + "/v1");
                Console.WriteLine("Gebruik de toegangscode als API-sleutel. Stoppen met Ctrl+C.");
                Thread.Sleep(Timeout.Infinite);
            }
            return 0;
        }

        static int Setup(Settings s)
        {
            Console.Write("Toegangscode (staat in de iPhone-app): ");
            var code = (Console.ReadLine() ?? "").Trim().ToUpperInvariant();
            if (code != "") s.Token = code;
            Console.Write("Verbinding: [1] automatisch  [2] alleen usb  [3] alleen wifi: ");
            var choice = (Console.ReadLine() ?? "").Trim();
            s.Mode = choice == "2" ? "usb" : choice == "3" ? "wifi" : "auto";
            if (s.Mode != "usb")
            {
                Console.Write("Wifi-adres (leeg = zoeken): ");
                s.Host = (Console.ReadLine() ?? "").Trim();
                if (s.Host == "")
                {
                    Console.WriteLine("Zoeken op je netwerk…");
                    s.Host = Client.Find() ?? "";
                    Console.WriteLine(s.Host == "" ? "Niet gevonden via wifi." : "Gevonden: " + s.Host);
                }
            }
            s.Save();
            With(s, c => Colored(ConsoleColor.Green, "Gelukt, verbonden via " + c.Route + "."));
            return 0;
        }
    }
}
