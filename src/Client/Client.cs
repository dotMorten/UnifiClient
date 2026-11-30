using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace dotMorten.Unifi
{
    public sealed class RateLimitException : HttpRequestException
    {
        public TimeSpan RetryAfter { get; }
        public RateLimitException(TimeSpan retryAfter) : base("UniFi sign-in requests are rate-limited (429).")
            => RetryAfter = retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromMinutes(1);
    }

    public abstract class Client : IDisposable
    {
        private readonly byte[] _credentials;
        private Task? _socketProcessTask;
        private Task _openCompleted = Task.CompletedTask;
        private ClientWebSocket? socket;
        private CancellationTokenSource _stop = new CancellationTokenSource();
        private bool _disposed;

        private protected HttpClient HttpClient { get; }
        protected CancellationToken RequestCancellation => _stop.Token;

        protected Client(string hostname, string username, string password, bool ignoreSslErrors)
        {
            HostName = hostname;
            _credentials = Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new { password, username }));
            IgnoreSslErrors = ignoreSslErrors;

            var httpClientHandler = new HttpClientHandler();
            HttpClient = new HttpClient(httpClientHandler);
            if (IgnoreSslErrors)
            {
                httpClientHandler.ServerCertificateCustomValidationCallback = (message, cert, chain, sslPolicyErrors) =>
                    message.RequestUri?.Host == new Uri($"https://{HostName}").Host;
            }
        }

        public string HostName { get; }

        public bool IgnoreSslErrors { get; }
        public bool AutoReconnect { get; set; } = true;

        public async Task OpenAsync(CancellationToken cancellationToken)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(Client));
            if (_stop.IsCancellationRequested)
            {
                await CloseAsync().ConfigureAwait(false);
                if (_disposed) throw new ObjectDisposedException(nameof(Client));
                _stop.Dispose();
                _stop = new CancellationTokenSource();
            }
            await OpenAsync(cancellationToken, false).ConfigureAwait(false);
        }
        
        private async Task OpenAsync(CancellationToken cancellationToken, bool reconnect)
        {
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _openCompleted = completed.Task;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(!reconnect && IsOpen)
                {
                    return;
                }
                var stop = _stop;
                using var registration = cancellationToken.Register(() => stop.Cancel());
                await SignIn().ConfigureAwait(false);
                await OnSignInCompleteAsync().ConfigureAwait(false);
                await ConnectWebSocketAsync().ConfigureAwait(false);
            }
            finally { completed.TrySetResult(true); }
        }

        protected async Task SignIn()
        {
            HttpClient.DefaultRequestHeaders.Remove("Cookie");
            HttpClient.DefaultRequestHeaders.Remove("X-CSRF-Token");
            using var content = new ByteArrayContent(_credentials);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var loginResult = await HttpClient.PostAsync($"https://{HostName}/api/auth/login", content, _stop.Token).ConfigureAwait(false);
            if (loginResult.StatusCode == (HttpStatusCode)429)
            {
                var retry = loginResult.Headers.RetryAfter;
                throw new RateLimitException(retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(1));
            }
            loginResult.EnsureSuccessStatusCode();

            var token = loginResult.Headers.GetValues("X-CSRF-Token").First();
            var cookie = loginResult.Headers.GetValues("Set-Cookie").First();
            HttpClient.DefaultRequestHeaders.Add("Cookie", cookie);
            HttpClient.DefaultRequestHeaders.Add("X-CSRF-Token", token);
        }

        private async Task ConnectWebSocketAsync()
        {
            if (socket != null)
            {
                if (socket.State != WebSocketState.Closed && socket.State != WebSocketState.None && socket.State != WebSocketState.Aborted)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Restarting websocket", CancellationToken.None);
                socket.Dispose();
                socket = null;
            }
            socket = new ClientWebSocket();
            var cookie = HttpClient.DefaultRequestHeaders.GetValues("Cookie").First();
            var token = HttpClient.DefaultRequestHeaders.GetValues("X-CSRF-Token").First();
            socket.Options.SetRequestHeader("Cookie", cookie);
            socket.Options.SetRequestHeader("X-CSRF-Token", token);
#if NETSTANDARD2_1
            if (IgnoreSslErrors)
            {
                socket.Options.RemoteCertificateValidationCallback += (sender, cert, chain, sslPolicyErrors) => true;
            }
#endif

            await socket.ConnectAsync(GetWebSocketUri(), _stop.Token).ConfigureAwait(false);
            IsOpen = true;
            _socketProcessTask = ProcessWebSocket(socket);
            Debug.WriteLine("WebSocket connected");
            Connected?.Invoke(this, EventArgs.Empty);
        }

        private async Task ReconnectWebSocketAsync()
        {
            var cancellation = _stop.Token;
            Reconnecting?.Invoke(this, EventArgs.Empty);
            try
            {
                if (_socketProcessTask != null)
                    await _socketProcessTask;
                if (!cancellation.IsCancellationRequested && !_disposed) await OpenAsync(cancellation, true);
            }
            catch(System.Exception ex)
            {
                Debug.WriteLine("Failed to reconnect to socket: " + ex.Message);
                Disconnected?.Invoke(this, EventArgs.Empty);
                await CloseAsync();
            }
        }

        protected virtual Task OnSignInCompleteAsync() => Task.CompletedTask;

        protected abstract Uri GetWebSocketUri();

        public virtual async Task CloseAsync()
        {
            IsOpen = false;
            if (!_disposed) _stop.Cancel();
            socket?.Abort();
            await _openCompleted.ConfigureAwait(false);
            if (_socketProcessTask != null)
                await _socketProcessTask.ConfigureAwait(false);
        }

        public bool IsOpen { get; private set; }

        public void Dispose()
        {
            if (_disposed) return;
            var stop = _stop;
            stop.Cancel();
            socket?.Abort();
            _disposed = true;
            Dispose(true);
            HttpClient.Dispose();
            Array.Clear(_credentials, 0, _credentials.Length);
            _ = Task.WhenAll(_openCompleted, _socketProcessTask ?? Task.CompletedTask)
                .ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        }

        protected virtual void Dispose(bool disposing)
        {
        }

        private async Task ProcessWebSocket(ClientWebSocket socket)
        {
            var buffer = new byte[1024 * 256];
            using var message = new MemoryStream();
            var cancellation = _stop.Token;
            WebSocketReceiveResult? result = null;
            try
            {
                while (IsOpen && !cancellation.IsCancellationRequested)
                {
                    try
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                    catch(WebSocketException ex)
                    {
                        if (cancellation.IsCancellationRequested) break;
                        Debug.WriteLine($"Socket exception: {ex.Message} ErrorCode={ex.ErrorCode} WebSocketErrorCode={ex.WebSocketErrorCode} NativeErrorCode={ex.NativeErrorCode}");
                        socket.Dispose();
                        if (AutoReconnect) _ = ReconnectWebSocketAsync();
                        return;
                    }
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Debug.WriteLine("Socket closed");
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", cancellation).ConfigureAwait(false);
                        IsOpen = false;
                        break;
                    }
                    try
                    {
                        message.Write(buffer, 0, result.Count);
                        if (message.Length > 4 * 1024 * 1024) throw new InvalidDataException("UniFi websocket message exceeds 4 MB.");
                        if (!result.EndOfMessage) continue;
                        var complete = message.ToArray();
                        message.SetLength(0);
                        ProcessWebSocketMessage(result.MessageType, complete, complete.Length);
                    }
                    catch (System.Exception ex)
                    {
                        message.SetLength(0);
                        Debug.WriteLine("Failed to decode message: " + ex.Message);
                    }
                }
            }
            finally
            {
                IsOpen = false;
                if (ReferenceEquals(this.socket, socket)) this.socket = null;
                socket.Dispose();
                Debug.WriteLine("WebSocket process exiting");
                Disconnected?.Invoke(this, EventArgs.Empty);
            }
        }

        protected abstract void ProcessWebSocketMessage(WebSocketMessageType messageType, byte[] buffer, int count);

        public event EventHandler? Disconnected;
        public event EventHandler? Reconnecting;
        public event EventHandler? Connected;

        internal static Stream Deflate(byte[] buffer, int start, int count)
        {
            var zippedStream = new MemoryStream(buffer, start, count);
            zippedStream.Seek(2, SeekOrigin.Begin); // Skip past ZLib header
            return new DeflateStream(zippedStream, CompressionMode.Decompress);
            //var payload = new MemoryStream();
            //deflate.CopyTo(payload);
            //return payload;
        }
    }
}
