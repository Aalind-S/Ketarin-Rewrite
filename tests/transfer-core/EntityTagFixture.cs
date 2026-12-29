using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

internal static class EntityTagFixture
{
    internal static async Task Run()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var url = $"http://{server.LocalEndpoint}/package.bin";
        var job = new XElement("ApplicationJob", new XElement("Name", "Fixed package"), new XElement("FixedDownloadUrl", url));
        var folder = Directory.CreateTempSubdirectory();
        var path = Path.Combine(folder.FullName, "package.bin");
        try
        {
            async Task<DownloadResult> Fetch(string tag, string body)
            {
                var run = DirectDownload.RunAsync(job, path, false, token);
                using var peer = await server.AcceptTcpClientAsync(token);
                var stream = peer.GetStream();
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                // A gateway may ignore If-None-Match and send HTTP 200 anyway.
                var response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nETag: {tag}\r\nContent-Type: application/octet-stream\r\nContent-Length: 4\r\n\r\n{body}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
                peer.Close();
                return await run;
            }
            if (await Fetch("\"v1\"", "data") != DownloadResult.Updated)
                throw new Exception("Initial download failed.");
            // No body is sent. Reading it would cause a premature EOF.
            if (await Fetch("W/\"v1\"", "") != DownloadResult.Unchanged)
                throw new Exception("Changing only ETag strength caused a repeat download.");
            if (await Fetch("W/\"V1\"", "next") != DownloadResult.Updated || await File.ReadAllTextAsync(path) != "next")
                throw new Exception("A different case-sensitive ETag was ignored.");
        }
        finally { folder.Delete(true); }
    }
}
