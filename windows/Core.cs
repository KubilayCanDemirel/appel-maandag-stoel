// Gedeelde code voor de console- en GUI-versie. Geschreven in C# 5, zodat de
// compiler die bij Windows zit volstaat.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;

namespace IPhoneAI
{
    public class AppException : Exception
    {
        public AppException(string message) : base(message) { }
    }

    public static class Json
    {
        static JavaScriptSerializer New() { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 100 }; }
        public static string Write(object value) { return New().Serialize(value); }
        public static Dictionary<string, object> Parse(string text)
        {
            try { return New().Deserialize<Dictionary<string, object>>(text) ?? new Dictionary<string, object>(); }
            catch (Exception) { throw new AppException("Onverwacht antwoord van de iPhone."); }
        }
        public static Dictionary<string, object> Obj(object parent, string key)
        {
            return Get(parent, key) as Dictionary<string, object>;
        }
        public static object Get(object parent, string key)
        {
            var d = parent as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }
        public static string Str(object parent, string key) { return Get(parent, key) as string ?? ""; }
        public static double Num(object parent, string key)
        {
            var v = Get(parent, key);
            return v == null || v is string ? 0 : Convert.ToDouble(v);
        }
        public static bool Bool(object parent, string key) { var v = Get(parent, key); return v is bool && (bool)v; }
        public static IEnumerable<Dictionary<string, object>> List(object parent, string key)
        {
            var a = Get(parent, key) as IEnumerable;
            return a == null ? Enumerable.Empty<Dictionary<string, object>>() : a.OfType<Dictionary<string, object>>().ToList();
        }
    }

    public class Settings
    {
        public string Mode = "auto"; // auto, usb of wifi
        public string Host = "";
        public string Token = "";
        public string System = "Je bent een behulpzame assistent. Antwoord in de taal van de gebruiker.";
        public string Model = "";
        public double Temperature = 0.7;
        public int MaxTokens = 1024;

        public static string Folder
        {
            get
            {
                var custom = Environment.GetEnvironmentVariable("IPHONE_AI_CONFIG");
                return !string.IsNullOrEmpty(custom) ? custom
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iPhoneAI");
            }
        }
        static string FilePath { get { return Path.Combine(Folder, "config.json"); } }

        public static Settings Load()
        {
            var s = new Settings();
            if (!File.Exists(FilePath)) return s;
            try
            {
                var d = Json.Parse(File.ReadAllText(FilePath));
                if (Json.Str(d, "mode") != "") s.Mode = Json.Str(d, "mode");
                s.Host = Json.Str(d, "host");
                s.Model = Json.Str(d, "model");
                if (d.ContainsKey("system")) s.System = Json.Str(d, "system");
                if (d.ContainsKey("temperature")) s.Temperature = Json.Num(d, "temperature");
                if (Json.Num(d, "max_tokens") > 0) s.MaxTokens = (int)Json.Num(d, "max_tokens");
                var secret = Json.Str(d, "token");
                if (secret != "")
                    s.Token = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), null, DataProtectionScope.CurrentUser));
            }
            catch (AppException) { }
            catch (CryptographicException) { }
            catch (FormatException) { }
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(Folder);
            // De code wordt versleuteld met je Windows-account.
            var secret = Token == "" ? "" : Convert.ToBase64String(
                ProtectedData.Protect(Encoding.UTF8.GetBytes(Token), null, DataProtectionScope.CurrentUser));
            File.WriteAllText(FilePath, Json.Write(new Dictionary<string, object> {
                { "mode", Mode }, { "host", Host }, { "token", secret }, { "system", System },
                { "model", Model }, { "temperature", Temperature }, { "max_tokens", MaxTokens } }));
        }
    }

    /// <summary>Praat met de usb-service van Apple (onderdeel van iTunes) om een poort op de iPhone te openen.</summary>
    public static class UsbMux
    {
        static int ServicePort
        {
            get
            {
                int port;
                return int.TryParse(Environment.GetEnvironmentVariable("IPHONE_AI_USBMUX_PORT"), out port) ? port : 27015;
            }
        }

        static TcpClient Open()
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                if (!client.ConnectAsync(IPAddress.Loopback, ServicePort).Wait(3000)) throw new SocketException(10060);
                return client;
            }
            catch (Exception)
            {
                client.Close();
                throw new AppException("De Apple-usb-service draait niet. Installeer iTunes van apple.com (niet uit de Microsoft Store) en start het een keer.");
            }
        }

        static string Message(string type, string extra)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict>" +
                "<key>MessageType</key><string>" + type + "</string>" +
                "<key>ClientVersionString</key><string>iphone-ai</string>" +
                "<key>ProgName</key><string>iphone-ai</string>" +
                "<key>kLibUSBMuxVersion</key><integer>3</integer>" + extra + "</dict></plist>";
        }

        static XmlElement Exchange(Stream stream, string xml)
        {
            var body = Encoding.UTF8.GetBytes(xml);
            var packet = new byte[16 + body.Length];
            BitConverter.GetBytes(packet.Length).CopyTo(packet, 0);
            BitConverter.GetBytes(1).CopyTo(packet, 4); // versie: plist
            BitConverter.GetBytes(8).CopyTo(packet, 8); // type: plist-bericht
            BitConverter.GetBytes(1).CopyTo(packet, 12);
            body.CopyTo(packet, 16);
            stream.Write(packet, 0, packet.Length);

            var head = ReadExact(stream, 16);
            var length = BitConverter.ToInt32(head, 0) - 16;
            if (length < 0 || length > 1 << 20) throw new AppException("Onverwacht antwoord van de Apple-usb-service.");
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null };
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(new MemoryStream(ReadExact(stream, length)), settings)) doc.Load(reader);
            var dict = doc.DocumentElement.SelectSingleNode("dict") as XmlElement;
            if (dict == null) throw new AppException("Onverwacht antwoord van de Apple-usb-service.");
            return dict;
        }

        static byte[] ReadExact(Stream stream, int count)
        {
            var data = new byte[count];
            for (var done = 0; done < count; )
            {
                var n = stream.Read(data, done, count - done);
                if (n == 0) throw new AppException("De Apple-usb-service verbrak de verbinding.");
                done += n;
            }
            return data;
        }

        static XmlElement Value(XmlElement dict, string key)
        {
            var node = dict == null ? null : dict.SelectSingleNode("key[text()='" + key + "']/following-sibling::*[1]");
            return node as XmlElement;
        }

        public static List<int> UsbDevices()
        {
            using (var client = Open())
            {
                var stream = client.GetStream();
                stream.ReadTimeout = 5000;
                var list = Value(Exchange(stream, Message("ListDevices", "")), "DeviceList");
                var result = new List<int>();
                if (list == null) return result;
                foreach (var item in list.ChildNodes.OfType<XmlElement>())
                {
                    var type = Value(Value(item, "Properties"), "ConnectionType");
                    var id = Value(item, "DeviceID");
                    if (id != null && type != null && type.InnerText == "USB") result.Add(int.Parse(id.InnerText));
                }
                return result;
            }
        }

        /// <summary>Geeft een verbinding die rechtstreeks uitkomt op de poort van de app.</summary>
        public static TcpClient Connect(int port)
        {
            var devices = UsbDevices();
            if (devices.Count == 0)
                throw new AppException("Geen iPhone gevonden via usb. Sluit de kabel aan, ontgrendel de iPhone en kies 'Vertrouw'.");
            foreach (var device in devices)
            {
                var client = Open();
                var stream = client.GetStream();
                stream.ReadTimeout = 5000;
                var swapped = ((port & 0xFF) << 8) | (port >> 8); // netwerkvolgorde
                var reply = Exchange(stream, Message("Connect",
                    "<key>DeviceID</key><integer>" + device + "</integer><key>PortNumber</key><integer>" + swapped + "</integer>"));
                var number = Value(reply, "Number");
                if (number != null && number.InnerText == "0")
                {
                    stream.ReadTimeout = Timeout.Infinite;
                    return client;
                }
                client.Close();
            }
            throw new AppException("De iPhone is aangesloten, maar de app reageert niet. Open 'iPhone AI' op de iPhone.");
        }
    }

    /// <summary>Lokale poort op de pc die via de usb-kabel bij de iPhone uitkomt.</summary>
    public class UsbTunnel : IDisposable
    {
        readonly TcpListener listener;
        public int Port { get; private set; }

        public UsbTunnel(int localPort)
        {
            listener = new TcpListener(IPAddress.Loopback, localPort);
            try { listener.Start(); }
            catch (SocketException) { throw new AppException("Poort " + localPort + " is al in gebruik."); }
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var thread = new Thread(Accept) { IsBackground = true };
            thread.Start();
        }

        void Accept()
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (Exception) { return; } // gestopt
                Task.Run(() => Forward(client));
            }
        }

        static async Task Forward(TcpClient local)
        {
            TcpClient remote = null;
            try
            {
                local.NoDelay = true;
                remote = UsbMux.Connect(Client.PhonePort);
                var up = Pump(local.GetStream(), remote.GetStream());
                var down = Pump(remote.GetStream(), local.GetStream());
                await Task.WhenAny(up, down);
            }
            catch (Exception) { }
            finally
            {
                // Sluit beide kanten, zodat Stop op de pc ook de iPhone bereikt.
                local.Close();
                if (remote != null) remote.Close();
            }
        }

        static async Task Pump(Stream from, Stream to)
        {
            try { await from.CopyToAsync(to, 64 * 1024); }
            catch (Exception) { }
        }

        public void Dispose() { listener.Stop(); }
    }

    public class ChatResult
    {
        public string Text = "";
        public string Model = "";
        public string FinishReason = "";
        public int PromptTokens, CompletionTokens;
        public double TokensPerSecond;
        public double FirstTokenSeconds;

        public string Summary
        {
            get
            {
                return string.Format("{0} tokens · {1:0.0} tokens/s · eerste woord na {2:0.0} s{3}", CompletionTokens, TokensPerSecond,
                    FirstTokenSeconds, FinishReason == "length" ? " · afgekapt op maximum" : "");
            }
        }
    }

    public class ModelInfo
    {
        public string Name;
        public long Size;
        public bool Loaded;
        public override string ToString()
        {
            return Name + "  (" + (Size / 1e9).ToString("0.0") + " GB)" + (Loaded ? "  ● geladen" : "");
        }
    }

    public class Client : IDisposable
    {
        public const int PhonePort = 8080;
        readonly string baseUrl;
        readonly string token;
        UsbTunnel tunnel;
        public string Route { get; private set; }

        Client(string url, string token, string route)
        {
            baseUrl = url;
            this.token = token;
            Route = route;
        }

        static Client()
        {
            ServicePointManager.DefaultConnectionLimit = 20;
            ServicePointManager.Expect100Continue = false;
        }

        /// <summary>Verbindt via usb of wifi. 'auto' probeert eerst usb.</summary>
        public static Client Connect(Settings s)
        {
            if (s.Token == "") throw new AppException("Vul eerst de toegangscode in die de iPhone-app toont.");
            string usbError = null;
            if (s.Mode != "wifi")
            {
                try
                {
                    using (UsbMux.Connect(PhonePort)) { }
                    var tunnel = new UsbTunnel(0);
                    var c = new Client("http://127.0.0.1:" + tunnel.Port, s.Token, "usb") { tunnel = tunnel };
                    try { c.Status(); }
                    catch { c.Dispose(); throw; }
                    return c;
                }
                catch (AppException e)
                {
                    if (s.Mode == "usb" || s.Host == "") throw;
                    usbError = e.Message;
                }
            }
            if (s.Host == "") throw new AppException("Vul het wifi-adres in dat de iPhone-app toont, of laat de pc zoeken.");
            var host = s.Host.Contains(":") ? s.Host : s.Host + ":" + PhonePort;
            Uri parsed;
            if (!Uri.TryCreate("http://" + host, UriKind.Absolute, out parsed) || parsed.PathAndQuery != "/")
                throw new AppException("Ongeldig wifi-adres: " + s.Host);
            var client = new Client("http://" + host, s.Token, "wifi");
            try { client.Status(); }
            catch (AppException e)
            {
                throw new AppException(e.Message + (usbError == null ? "" : "\nUsb: " + usbError));
            }
            return client;
        }

        /// <summary>Zoekt de app op het eigen wifi-netwerk (maximaal 254 adressen per netwerkkaart).</summary>
        public static string Find()
        {
            var candidates = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var ip = nic.GetIPProperties();
                // Alleen netwerken met een router; dat slaat virtuele netwerkkaarten over.
                if (!ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) continue;
                foreach (var a in ip.UnicastAddresses.Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    var b = a.Address.GetAddressBytes();
                    for (var i = 1; i < 255; i++)
                        if (i != b[3]) candidates.Add(b[0] + "." + b[1] + "." + b[2] + "." + i);
                }
            }
            var tasks = candidates.Distinct().Select(h => Probe(h)).ToArray();
            Task.WaitAll(tasks);
            var hit = tasks.FirstOrDefault(t => t.Result != null);
            return hit == null ? null : hit.Result;
        }

        static async Task<string> Probe(string host)
        {
            using (var tcp = new TcpClient())
            {
                try
                {
                    var connect = tcp.ConnectAsync(host, PhonePort);
                    if (await Task.WhenAny(connect, Task.Delay(1500)) != connect)
                    {
                        var ignored = connect.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        return null;
                    }
                    await connect;
                    var stream = tcp.GetStream();
                    var request = Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(request, 0, request.Length);
                    var reader = new StreamReader(stream).ReadToEndAsync();
                    if (await Task.WhenAny(reader, Task.Delay(2000)) != reader) return null;
                    return (await reader).Contains("iphone-ai") ? host : null;
                }
                catch (Exception) { return null; }
            }
        }

        HttpWebRequest Request(string method, string path, int timeoutMs)
        {
            var r = (HttpWebRequest)WebRequest.Create(baseUrl + path);
            r.Method = method;
            r.Proxy = null;
            r.KeepAlive = false;
            r.AllowAutoRedirect = false;
            r.Timeout = timeoutMs;
            r.ReadWriteTimeout = timeoutMs;
            r.Headers["Authorization"] = "Bearer " + token;
            return r;
        }

        static AppException Translate(WebException e)
        {
            var response = e.Response as HttpWebResponse;
            if (response != null)
            {
                using (response)
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var text = reader.ReadToEnd();
                    try
                    {
                        var message = Json.Str(Json.Obj(Json.Parse(text), "error"), "message");
                        if (message != "") return new AppException(message);
                    }
                    catch (AppException) { }
                    return new AppException("De iPhone gaf fout " + (int)response.StatusCode + ".");
                }
            }
            if (e.Status == WebExceptionStatus.Timeout) return new AppException("De iPhone reageert niet op tijd.");
            return new AppException("Geen verbinding met de iPhone. Staat de app open op het scherm?");
        }

        Dictionary<string, object> Call(string method, string path, object body, int timeoutMs)
        {
            try
            {
                var r = Request(method, path, timeoutMs);
                if (body != null)
                {
                    var data = Encoding.UTF8.GetBytes(Json.Write(body));
                    r.ContentType = "application/json";
                    r.ContentLength = data.Length;
                    using (var s = r.GetRequestStream()) s.Write(data, 0, data.Length);
                }
                using (var response = r.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    return Json.Parse(reader.ReadToEnd());
            }
            catch (WebException e) { throw Translate(e); }
            catch (IOException) { throw new AppException("De verbinding met de iPhone viel weg."); }
        }

        static Dictionary<string, object> Args(string key, string value) { return new Dictionary<string, object> { { key, value } }; }

        public Dictionary<string, object> Status() { return Call("GET", "/api/status", null, 6000); }
        public Dictionary<string, object> Load(string model) { return Call("POST", "/api/load", Args("model", model), 180000); }
        public Dictionary<string, object> Unload() { return Call("POST", "/api/unload", new Dictionary<string, object>(), 60000); }
        public Dictionary<string, object> Download(string url) { return Call("POST", "/api/download", Args("url", url), 15000); }
        public Dictionary<string, object> Delete(string model) { return Call("POST", "/api/delete", Args("model", model), 60000); }

        public List<ModelInfo> Models()
        {
            return Json.List(Call("GET", "/v1/models", null, 10000), "data").Select(m => new ModelInfo {
                Name = Json.Str(m, "id"), Size = (long)Json.Num(m, "size"), Loaded = Json.Bool(m, "loaded") }).ToList();
        }

        /// <summary>Stuurt een .gguf-bestand vanaf de pc; daarvoor is geen internet nodig.</summary>
        public void Upload(string file, Action<double> progress, CancellationToken cancel)
        {
            using (var source = File.OpenRead(file))
            {
                var magic = new byte[4];
                if (source.Read(magic, 0, 4) < 4 || Encoding.ASCII.GetString(magic) != "GGUF")
                    throw new AppException("Dit is geen GGUF-model: " + Path.GetFileName(file));
                source.Position = 0;
                var r = Request("PUT", "/api/upload?name=" + Uri.EscapeDataString(Path.GetFileName(file)), 120000);
                r.ContentType = "application/octet-stream";
                r.ContentLength = source.Length;
                r.AllowWriteStreamBuffering = false;
                // Een weigering (bijvoorbeeld: model bestaat al) komt zo terug voordat alles verstuurd is.
                r.ServicePoint.Expect100Continue = true;
                try
                {
                    using (cancel.Register(r.Abort))
                    {
                        using (var target = r.GetRequestStream())
                        {
                            var buffer = new byte[256 * 1024];
                            long sent = 0;
                            int n;
                            while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                target.Write(buffer, 0, n);
                                sent += n;
                                if (progress != null) progress((double)sent / source.Length);
                            }
                        }
                        using (r.GetResponse()) { }
                    }
                }
                catch (WebException e)
                {
                    if (cancel.IsCancellationRequested) throw new OperationCanceledException();
                    throw Translate(e);
                }
                catch (IOException)
                {
                    if (cancel.IsCancellationRequested) throw new OperationCanceledException();
                    throw new AppException("Het versturen is afgebroken. Is er genoeg ruimte, en staat het model er niet al op?");
                }
            }
        }

        /// <summary>Stelt een vraag en geeft de tekst door zodra die binnenkomt. Bij annuleren blijft de tekst tot dan toe behouden.</summary>
        public ChatResult Chat(IEnumerable<KeyValuePair<string, string>> messages, Settings s, Action<string> onText, CancellationToken cancel)
        {
            var list = new List<object>();
            if (s.System.Trim() != "") list.Add(new Dictionary<string, object> { { "role", "system" }, { "content", s.System } });
            foreach (var m in messages) list.Add(new Dictionary<string, object> { { "role", m.Key }, { "content", m.Value } });
            var body = Encoding.UTF8.GetBytes(Json.Write(new Dictionary<string, object> {
                { "model", s.Model }, { "messages", list }, { "stream", true },
                { "temperature", s.Temperature }, { "max_tokens", s.MaxTokens } }));

            var result = new ChatResult();
            var text = new StringBuilder();
            var start = DateTime.UtcNow;
            // Ruime tijd: een model laden en een lange prompt verwerken kan minuten duren.
            var r = Request("POST", "/v1/chat/completions", 600000);
            r.ContentType = "application/json";
            r.ContentLength = body.Length;
            var done = false;
            try
            {
                using (cancel.Register(r.Abort))
                {
                    using (var stream = r.GetRequestStream()) stream.Write(body, 0, body.Length);
                    using (var response = r.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (!line.StartsWith("data: ")) continue;
                            var data = line.Substring(6);
                            if (data == "[DONE]") { done = true; break; }
                            var d = Json.Parse(data);
                            var error = Json.Obj(d, "error");
                            if (error != null) throw new AppException(Json.Str(error, "message"));
                            result.Model = Json.Str(d, "model");
                            var choice = Json.List(d, "choices").FirstOrDefault();
                            var piece = Json.Str(Json.Obj(choice, "delta"), "content");
                            if (piece != "")
                            {
                                if (text.Length == 0) result.FirstTokenSeconds = (DateTime.UtcNow - start).TotalSeconds;
                                text.Append(piece);
                                onText(piece);
                            }
                            if (Json.Str(choice, "finish_reason") != "") result.FinishReason = Json.Str(choice, "finish_reason");
                            if (d.ContainsKey("timings"))
                            {
                                result.PromptTokens = (int)Json.Num(Json.Obj(d, "usage"), "prompt_tokens");
                                result.CompletionTokens = (int)Json.Num(Json.Obj(d, "usage"), "completion_tokens");
                                result.TokensPerSecond = Json.Num(Json.Obj(d, "timings"), "tokens_per_second");
                            }
                        }
                    }
                }
            }
            catch (WebException e)
            {
                if (!cancel.IsCancellationRequested) throw Translate(e);
            }
            catch (IOException)
            {
                if (!cancel.IsCancellationRequested) throw new AppException("De verbinding met de iPhone viel weg.");
            }
            result.Text = text.ToString();
            if (cancel.IsCancellationRequested) result.FinishReason = "cancelled";
            else if (!done) throw new AppException("Het antwoord brak af. Bleef de app open op de iPhone?");
            return result;
        }

        public static string Describe(Dictionary<string, object> s)
        {
            var model = Json.Str(s, "loading") != "" ? Json.Str(s, "loading") + " wordt geladen"
                : Json.Str(s, "model") != "" ? Json.Str(s, "model") : "geen model geladen";
            var text = model + " · " + Json.Str(s, "thermal");
            if (Json.Num(s, "battery") >= 0) text += " · accu " + Json.Num(s, "battery") + "%" + (Json.Bool(s, "charging") ? " (laadt)" : "");
            text += " · " + (Json.Num(s, "storage_available") / 1e9).ToString("0.0") + " GB opslag vrij";
            var download = Json.Obj(s, "download");
            if (download != null) text += " · downloadt " + Json.Str(download, "model") + " " + (Json.Num(download, "progress") * 100).ToString("0") + "%";
            if (Json.Str(s, "download_error") != "") text += " · downloadfout: " + Json.Str(s, "download_error");
            return text;
        }

        public void Dispose() { if (tunnel != null) tunnel.Dispose(); }
    }
}
