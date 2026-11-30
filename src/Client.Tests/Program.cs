using dotMorten.Unifi;
using dotMorten.Unifi.Protect.DataModels;
using Newtonsoft.Json;
using System.Net;

var passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
void Pass(string name) { passed++; Console.WriteLine("PASS: " + name); }

foreach (var entry in new[] { ("\"good\"", (bool?)true), ("\"bad\"", (bool?)false), ("\"unknown\"", (bool?)null),
    ("true", (bool?)true), ("false", (bool?)false), ("null", (bool?)null) })
{
    var device = JsonConvert.DeserializeObject<Device>("{\"healthy\":" + entry.Item1 + "}")!;
    Check(device.Healthy == entry.Item2, "Incorrect storage health conversion.");
}
try { JsonConvert.DeserializeObject<Device>("{\"healthy\":\"invalid\"}"); throw new InvalidOperationException("Invalid health was accepted."); }
catch (JsonSerializationException) { }
Pass("Storage health supports current strings and legacy Booleans without accepting invalid values");

foreach (var status in new[] { "offline", "unknown", "neutral", "safe", "high", "low" })
{
    var temperature = JsonConvert.DeserializeObject<Temperature>("{\"value\":null,\"status\":\"" + status + "\"}")!;
    Check(temperature.Value is null && temperature.Status?.ToString().ToLowerInvariant() == status, "Incorrect sensor status.");
}
Check(JsonConvert.DeserializeObject<Sensor>("{\"upSince\":null}")!.UpSinceDate is null, "Unknown sensor uptime was replaced with a date.");
Pass("Unavailable sensor readings and current status values are preserved");

await using var fixture = await ProtectFixture.StartAsync();
ProtectClient Client(bool reconnect = false) => new(fixture.Host, "fixture\"user", "fixture\"password", true) { AutoReconnect = reconnect };
using (var client = Client())
{
    var motion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var ring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.CameraUpdated += (_, camera) => { if (camera.IsMotionDetected) motion.TrySetResult(); };
    client.Ring += (_, _) => ring.TrySetResult();
    await client.OpenAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    Check(client.System!.Cameras.Count == 1 && client.System.Cameras[0].PhyRate == 72.2, "Current bootstrap did not deserialize.");
    await fixture.MotionAsync();
    await motion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await fixture.RingAsync();
    await ring.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
    Check(!client.IsOpen, "Close did not mark the client disconnected.");
    await client.OpenAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
    Pass("Quoted credentials, current schema, compressed fragmented updates and close/reopen");
}

fixture.InvalidSchema = true;
using (var client = Client())
{
    try { await client.OpenAsync(CancellationToken.None); throw new InvalidOperationException("Invalid schema was accepted."); }
    catch (JsonSerializationException ex) when (ex.Message.Contains("rxBytes") && ex.Message.Contains("txBytes")) { }
    Check(client.System is null, "An invalid partial bootstrap was published.");
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
fixture.InvalidSchema = false;
Pass("Bootstrap reports all incompatible fields without accepting partial data");

fixture.LoginStatus = 429;
using (var client = Client())
{
    try { await client.OpenAsync(CancellationToken.None); throw new InvalidOperationException("Rate limit was ignored."); }
    catch (RateLimitException ex) when (ex.RetryAfter == TimeSpan.FromSeconds(120)) { }
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
Pass("Rate-limit exceptions preserve Retry-After");

fixture.LoginStatus = 401;
using (var client = Client())
{
    try { await client.OpenAsync(CancellationToken.None); throw new InvalidOperationException("Rejected credentials were accepted."); }
    catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) { }
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
Pass("Rejected credentials remain explicit and shutdown completes");

fixture.LoginStatus = 200;
fixture.SlowLogin = true;
using (var client = Client())
using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
{
    try { await client.OpenAsync(cancellation.Token); throw new InvalidOperationException("Sign-in cancellation was ignored."); }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
fixture.SlowLogin = false;
Pass("Cancellation interrupts sign-in and shutdown does not hang");

fixture.SlowBootstrap = true;
using (var client = Client())
using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
{
    try { await client.OpenAsync(cancellation.Token); throw new InvalidOperationException("Bootstrap cancellation was ignored."); }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
fixture.SlowBootstrap = false;
Pass("Cancellation interrupts bootstrap and shutdown does not hang");

using (var client = Client(true))
{
    var connected = 0;
    var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Connected += (_, _) => { if (Interlocked.Increment(ref connected) == 2) reconnected.TrySetResult(); };
    await client.OpenAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    fixture.Disconnect();
    await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
}
Pass("Default automatic reconnection survives a dropped socket");
Console.WriteLine($"{passed} checks passed.");
