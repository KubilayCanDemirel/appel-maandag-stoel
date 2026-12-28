// Bootst de iPhone-app na (HTTP) en de usb-service van Apple (usbmux), voor tests zonder iPhone.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace IPhoneAI
{
    public class FakePhone
    {
        public const string Token = "TESTCODE";
        public readonly int HttpPort, MuxPort;
        public volatile bool Plugged = true;
        public volatile bool SawDisconnect;
        public volatile string LastBody = "";
        public readonly Dictionary<string, long> Files = new Dictionary<string, long> { { "llama-1b.gguf", 807000000 }, { "qwen-3b.gguf", 1929000000 } };
        string loaded = "";

        public FakePhone()
        {
            HttpPort = Listen(c => Http(c.GetStream()));
            MuxPort = Listen(c => Mux(c.GetStream()));
        }

        static int Listen(Action<TcpClient> handler)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            new Thread(() =>
            {
                while (true)
                {
                    var c = l.AcceptTcpClient();
                    new Thread(() => { try { using (c) handler(c); } catch (Exception) { } }) { IsBackground = true }.Start();
                }
            }) { IsBackground = true }.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }

        static byte[] Read(Stream s, int n)
        {
            var b = new byte[n];
            for (var i = 0; i < n; ) { var k = s.Read(b, i, n - i); if (k == 0) throw new EndOfStreamException(); i += k; }
            return b;
        }

        void Mux(Stream s)
        {
            while (true)
            {
                var head = Read(s, 16);
                var xml = Encoding.UTF8.GetString(Read(s, BitConverter.ToInt32(head, 0) - 16));
                string reply;
                var tunnel = false;
                if (xml.Contains("<string>ListDevices</string>"))
                    reply = "<key>DeviceList</key><array>" + (Plugged ? Device(3, "Network") + Device(7, "USB") : "") + "</array>";
                else
                {
                    // 8080 in netwerkvolgorde is 36895
                    tunnel = Plugged && xml.Contains("<key>DeviceID</key><integer>7<") && xml.Contains("<key>PortNumber</key><integer>36895<");
                    reply = "<key>MessageType</key><string>Result</string><key>Number</key><integer>" + (tunnel ? 0 : 3) + "</integer>";
                }
                var body = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                    "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n" + reply + "\n</dict>\n</plist>\n");
                BitConverter.GetBytes(16 + body.Length).CopyTo(head, 0);
                s.Write(head, 0, 16);
                s.Write(body, 0, body.Length);
                if (tunnel) { Http(s); return; }
            }
        }

        static string Device(int id, string type)
        {
            return "<dict><key>DeviceID</key><integer>" + id + "</integer><key>MessageType</key><string>Attached</string><key>Properties</key><dict>" +
                "<key>ConnectionType</key><string>" + type + "</string><key>DeviceID</key><integer>" + id + "</integer></dict></dict>";
        }

        static void Send(Stream s, string text) { var b = Encoding.UTF8.GetBytes(text); s.Write(b, 0, b.Length); s.Flush(); }

        static void Reply(Stream s, int status, object body)
        {
            var json = Json.Write(body);
            Send(s, "HTTP/1.1 " + status + " X\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(json) + "\r\nConnection: close\r\n\r\n" + json);
        }

        static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (var i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        static void Error(Stream s, int status, string message) { Reply(s, status, D("error", D("message", message, "code", status))); }

        void Http(Stream s)
        {
            var head = new StringBuilder();
            while (!head.ToString().EndsWith("\r\n\r\n")) head.Append((char)Read(s, 1)[0]);
            var text = head.ToString();
            var first = text.Substring(0, text.IndexOf('\r')).Split(' ');
            var path = first[1].Split('?')[0];
            if (path == "/health") { Reply(s, 200, D("app", "iphone-ai", "ok", true)); return; }
            if (!text.Contains("Authorization: Bearer " + Token + "\r\n")) { Error(s, 401, "Onjuiste toegangscode."); return; }
            var m = Regex.Match(text, "Content-Length: (\\d+)", RegexOptions.IgnoreCase);
            var length = m.Success ? int.Parse(m.Groups[1].Value) : 0;

            if (path == "/api/upload")
            {
                var name = Uri.UnescapeDataString(first[1].Split('=')[1]);
                if (Files.ContainsKey(name)) { Error(s, 409, "'" + name + "' staat al op de iPhone."); return; }
                if (text.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0) Send(s, "HTTP/1.1 100 Continue\r\n\r\n");
                Read(s, length);
                Files[name] = length;
                Reply(s, 200, D("ok", true));
                return;
            }
            var body = length > 0 ? Encoding.UTF8.GetString(Read(s, length)) : "{}";
            LastBody = body;
            var json = Json.Parse(body);
            switch (path)
            {
                case "/v1/models":
                    Reply(s, 200, D("data", Files.Select(f => D("id", f.Key, "size", f.Value, "loaded", f.Key == loaded)).ToList()));
                    return;
                case "/api/load":
                    if (!Files.ContainsKey(Json.Str(json, "model"))) { Error(s, 404, "Model bestaat niet."); return; }
                    loaded = Json.Str(json, "model");
                    break;
                case "/api/delete": Files.Remove(Json.Str(json, "model")); break;
                case "/v1/chat/completions": Chat(s, json); return;
            }
            Reply(s, 200, D("model", loaded, "thermal", "warm", "battery", 81, "charging", true, "storage_available", 52400000000L));
        }

        void Chat(Stream s, Dictionary<string, object> json)
        {
            var question = Json.Str(Json.List(json, "messages").Last(), "content");
            if (loaded == "") loaded = Files.Keys.First();
            Send(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
            var words = question == "lang" ? Enumerable.Range(1, 400).Select(i => "woord" + i + " ").ToArray()
                : ("Hallo! Je vroeg: \"" + question + "\". Dit antwoord komt van een nagebootste iPhone, met één emoji 🎉 en een tweede regel.\n\n" +
                   "def hallo():\n    print(\"café\")").Split(' ').Select(w => w + " ").ToArray();
            try
            {
                var n = 0;
                foreach (var w in words)
                {
                    if (question == "kapot" && n == 5) { Send(s, "data: " + Json.Write(D("error", D("message", "Rekenfout in het model."))) + "\n\n"); return; }
                    if (question == "wegvallen" && n == 5) return;
                    Send(s, "data: " + Json.Write(D("model", loaded, "choices", new[] { D("index", 0, "delta", D("content", w), "finish_reason", null) })) + "\n\n");
                    n++;
                    Thread.Sleep(question == "lang" ? 25 : 8);
                }
                Send(s, "data: " + Json.Write(D("model", loaded, "choices", new[] { D("index", 0, "delta", D(), "finish_reason", "stop") },
                    "usage", D("prompt_tokens", 12, "completion_tokens", n), "timings", D("tokens_per_second", 17.4))) + "\n\ndata: [DONE]\n\n");
            }
            catch (IOException) { SawDisconnect = true; }
        }
    }
}
