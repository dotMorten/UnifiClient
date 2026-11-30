using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal sealed class ProtectFixture : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly X509Certificate2 _certificate;
    private readonly List<WebSocket> _sockets = [];
    public string Host { get; private set; } = "";
    public int LoginStatus { get; set; } = 200;
    public bool SlowLogin { get; set; }
    public bool SlowBootstrap { get; set; }
    public bool InvalidSchema { get; set; }

    private ProtectFixture()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        _certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(_certificate)));
        _app = builder.Build();
        _app.UseWebSockets();
        _app.MapPost("/api/auth/login", async (HttpContext context) =>
        {
            if (SlowLogin) await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
            if (LoginStatus != 200)
            {
                if (LoginStatus == 429) context.Response.Headers["Retry-After"] = "120";
                context.Response.StatusCode = LoginStatus;
                return;
            }
            using var input = await JsonDocument.ParseAsync(context.Request.Body);
            if (input.RootElement.GetProperty("username").GetString() != "fixture\"user" ||
                input.RootElement.GetProperty("password").GetString() != "fixture\"password")
            {
                context.Response.StatusCode = 401;
                return;
            }
            context.Response.Headers["X-CSRF-Token"] = "fixture";
            context.Response.Headers.Append("Set-Cookie", "fixture=1; Secure; HttpOnly; Path=/");
            await context.Response.WriteAsJsonAsync(new { ok = true });
        });
        _app.MapGet("/proxy/protect/api/bootstrap", async (HttpContext context) =>
        {
            if (SlowBootstrap) await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
            return Results.Json(new
            {
                lastUpdateId = "fixture",
                cameras = new[] { new
                {
                    id = "camera", name = "Test camera", isConnected = true, isMotionDetected = false, phyRate = 72.2,
                    stats = new { storage = new { rate = (double?)null }, wifi = new { linkSpeedMbps = 72.2 },
                        rxBytes = InvalidSchema ? (long?)null : 0, txBytes = InvalidSchema ? (long?)null : 0 }
                } },
                nvr = new { systemInfo = new { storage = new { devices = new[] { new { healthy = "good" } } } } },
                bridges = new[] { new { hardwareRevision = "e1" } },
                sensors = new[] { new
                {
                    hardwareRevision = "e1", upSince = (long?)null, isOpened = (bool?)null,
                    bluetoothConnectionState = new { signalQuality = (int?)null, signalStrength = (int?)null },
                    batteryStatus = new { percentage = (int?)null },
                    stats = new { humidity = new { value = (double?)null }, temperature = new { value = (double?)null, status = "offline" } }
                } }
            });
        });
        _app.Map("/proxy/protect/ws/updates", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest || context.Request.Query["lastUpdateId"] != "fixture")
            {
                context.Response.StatusCode = 400;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            lock (_sockets) _sockets.Add(socket);
            try
            {
                var buffer = new byte[128];
                while (socket.State == WebSocketState.Open)
                {
                    var message = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                    if (message.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (WebSocketException) { }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            finally { lock (_sockets) _sockets.Remove(socket); }
        });
    }

    public static async Task<ProtectFixture> StartAsync()
    {
        var fixture = new ProtectFixture();
        await fixture._app.StartAsync();
        fixture.Host = new Uri(fixture._app.Urls.Single()).Authority;
        return fixture;
    }

    public Task MotionAsync() => SendAsync(new { action = "update", modelKey = "camera", id = "camera", newUpdateId = "fixture" },
        new { isMotionDetected = true });
    public Task RingAsync() => SendAsync(new { action = "add", modelKey = "event", id = "ring" },
        new { type = "ring", camera = "camera", start = DateTimeOffset.Now.ToUnixTimeMilliseconds(), id = "ring" });

    private async Task SendAsync(object action, object payload)
    {
        static byte[] Frame(byte type, object data)
        {
            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true))
                zlib.Write(JsonSerializer.SerializeToUtf8Bytes(data));
            var frame = new byte[8 + compressed.Length];
            frame[0] = type;
            frame[1] = 1;
            frame[2] = 1;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), (int)compressed.Length);
            compressed.ToArray().CopyTo(frame, 8);
            return frame;
        }
        byte[] packet = [.. Frame(1, action), .. Frame(2, payload)];
        WebSocket[] sockets;
        lock (_sockets) sockets = _sockets.Where(socket => socket.State == WebSocketState.Open).ToArray();
        if (sockets.Length != 1) throw new InvalidOperationException("Expected one connected fixture client.");
        await sockets[0].SendAsync(packet.AsMemory(0, 7), WebSocketMessageType.Binary, false, CancellationToken.None);
        await sockets[0].SendAsync(packet.AsMemory(7), WebSocketMessageType.Binary, true, CancellationToken.None);
    }

    public void Disconnect()
    {
        lock (_sockets) foreach (var socket in _sockets.ToArray()) socket.Abort();
    }

    public async ValueTask DisposeAsync()
    {
        Disconnect();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _certificate.Dispose();
    }
}
