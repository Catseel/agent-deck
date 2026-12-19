using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace AgentDeck
{
    // Single-request loopback transport. No URL reservations, CORS, cookies or filesystem routes.
    sealed class LocalPage : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly ConsoleHost host;
        readonly ModelRelay relay;
        public string ModelUrl { get { return "http://" + authority + "/" + secret; } }
        readonly string secret, authority;
        readonly SemaphoreSlim slots = new SemaphoreSlim(12);
        public string Url { get { return "http://" + authority + "/#" + secret; } }

        public LocalPage(ConsoleHost host, ModelRelay relay = null)
        {
            this.host = host;
            this.relay = relay;
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            secret = BitConverter.ToString(bytes).Replace("-", "");
            listener.Start();
            authority = listener.LocalEndpoint.ToString();
            Task.Run((Action)Listen);
        }

        void Listen()
        {
            try
            {
                while (true)
                {
                    var client = listener.AcceptTcpClient();
                    if (!slots.Wait(0)) { client.Close(); continue; }
                    Task.Run(() => {
                        using (client)
                        {
                            try { Serve(client); }
                            catch (IOException) {}
                            catch (SocketException) {}
                            finally { slots.Release(); }
                        }
                    });
                }
            }
            catch (SocketException) {}
            catch (ObjectDisposedException) {}
        }

        void Serve(TcpClient client)
        {
            client.ReceiveTimeout = client.SendTimeout = 5000;
            var stream = client.GetStream();
            var bytes = new byte[16384];
            int length = 0, pos = -1;
            while (pos < 0)
            {
                int n = stream.Read(bytes, length, bytes.Length - length);
                if (n == 0) return;
                length += n;
                pos = Encoding.ASCII.GetString(bytes, 0, length).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
            var headers = Encoding.ASCII.GetString(bytes, 0, pos).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = headers[0].Split(' ');
            if (first.Length != 3) return;
            var fields = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in headers.Skip(1))
            {
                int sep = line.IndexOf(':');
                if (sep < 1 || fields.ContainsKey(line.Substring(0, sep))) return;
                fields.Add(line.Substring(0, sep), line.Substring(sep + 1).Trim());
            }
            string value;
            if (!fields.TryGetValue("Host", out value) || value != authority || fields.ContainsKey("Transfer-Encoding") ||
                (fields.TryGetValue("Origin", out value) && value != "http://" + authority))
            {
                Reply(stream, "403 Forbidden", "text/plain", "Forbidden");
                return;
            }
            string path = first[1];
            if (relay == null && first[0] == "GET" && new[] { "/", "/style.css", "/app.js", "/models.js", "/deck.js", "/deck.css", "/local.css", "/replies.js", "/replies.css", "/plugins.js" }.Contains(path))
            {
                string file = path == "/" ? "index.html" : path.Substring(1);
                using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(file)))
                    Reply(stream, "200 OK", path == "/" ? "text/html" : path.EndsWith(".css") ? "text/css" : "text/javascript", reader.ReadToEnd());
                return;
            }
            int size;
            bool authorized = relay == null ? fields.TryGetValue("X-Deck", out value) && value == secret :
                path == "/" + secret + "/responses" && !fields.ContainsKey("Origin");
            if (first[0] != "POST" || !authorized ||
                !fields.TryGetValue("Content-Length", out value) || !Int32.TryParse(value, out size) ||
                size < 0 || size > (relay == null ? 1048576 : 16000000))
            {
                Reply(stream, "403 Forbidden", "text/plain", "Forbidden");
                return;
            }
            byte[] payload = new byte[size];
            int count = Math.Min(size, length - pos - 4);
            Buffer.BlockCopy(bytes, pos + 4, payload, 0, count);
            while (count < size)
            {
                int n = stream.Read(payload, count, size - count);
                if (n == 0) return;
                count += n;
            }
            if (relay != null)
            {
                string streamBody;
                try { streamBody = relay.Respond(Encoding.UTF8.GetString(payload)); }
                catch (Exception ex)
                {
                    relay.Failure = ex is InvalidOperationException ? Json.Clip(ex.Message, 200) : "服务商请求或协议转换失败";
                    Reply(stream, "400 Bad Request", "application/json", Json.Encode(new { error = new { message = relay.Failure } }));
                    return;
                }
                Reply(stream, "200 OK", "text/event-stream", streamBody);
                return;
            }
            string result;
            try { result = host.Handle(path, Encoding.UTF8.GetString(payload)); }
            catch (Exception ex)
            {
                Reply(stream, "400 Bad Request", "application/json", Json.Encode(new { error = ex.Message }));
                return;
            }
            Reply(stream, "200 OK", "application/json", result);
        }

        static void Reply(Stream stream, string status, string type, string body)
        {
            var data = Encoding.UTF8.GetBytes(body);
            var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Type: " + type +
                "; charset=utf-8\r\nContent-Length: " + data.Length + "\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer" +
                "\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'none'\r\n\r\n");
            stream.Write(header, 0, header.Length);
            stream.Write(data, 0, data.Length);
        }

        public void Dispose() { listener.Stop(); }
    }
}
