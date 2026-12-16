using System.Net;
using System.Text.Json;
using Xunit;
using Zyron.Print.Configuration;
using Zyron.Print.Infrastructure;
using Zyron.Print.Models;
using Zyron.Print.Printing;
using Zyron.Print.Services;

namespace Zyron.Print.Tests;

public sealed class PrintQueueWorkerTests
{
    private const string Open = """{"store_open":true}""";
    private const string Closed = """{"store_open":false}""";
    private const string Heartbeat = "heartbeat_print_device";
    private const string Claim = "claim_print_job";
    private const string Complete = "complete_print_job";
    private const string Fail = "fail_print_job";

    [Theory]
    [InlineData(Closed)]
    [InlineData("{}")]
    [InlineData("""{"store_open":"true"}""")]
    [InlineData("""{"store_open":null}""")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("")]
    public async Task ClosedOrUnknown_DoesNotClaimBetweenHeartbeats(string response)
    {
        using var loop = new WorkerFixture();
        loop.Beat = () => response;

        await loop.RunThroughAsync(225);

        Assert.Equal([0, 60, 120, 180], loop.Times(Heartbeat));
        Assert.Empty(loop.Times(Claim));
        Assert.Empty(loop.Printed);
        Assert.Equal(16, loop.Waits);
        Assert.True(loop.WaitCancelled);
    }

    [Fact]
    public async Task ClosedForThreeMinutes_PrintsOnFirstOpenHeartbeat_ThenPausesAgain()
    {
        using var loop = new WorkerFixture();
        loop.Beat = () => loop.Second == 180 ? Open : Closed;
        loop.Jobs.Enqueue(loop.Job());

        await loop.RunThroughAsync(285);

        Assert.Equal([0, 60, 120, 180, 240], loop.Times(Heartbeat));
        Assert.Equal([180, 180, 195, 210, 225], loop.Times(Claim));
        Assert.Equal([180], loop.Printed);
        Assert.Equal([180], loop.Times(Complete));
        Assert.Empty(loop.Times(Fail));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("invalid-json")]
    [InlineData("http-error")]
    public async Task HeartbeatError_RevokesOpenResultUntilNextGoodHeartbeat(string error)
    {
        using var loop = new WorkerFixture();
        loop.Beat = () => loop.Second != 60 ? Open : error switch
        {
            "timeout" => throw new TaskCanceledException("timeout"),
            "invalid-json" => "{",
            _ => throw new HttpRequestException()
        };

        await loop.RunThroughAsync(135);

        Assert.Equal([0, 60, 120], loop.Times(Heartbeat));
        Assert.Equal([0, 15, 30, 45, 120, 135], loop.Times(Claim));
        Assert.Contains(ConnectionState.Error, loop.States);
    }

    [Theory]
    [InlineData("restaurant")]
    [InlineData("device")]
    [InlineData("paired-at")]
    [InlineData("unpair")]
    public async Task PairingChange_RequiresFreshHeartbeatBeforeClaim(string change)
    {
        using var loop = new WorkerFixture();
        loop.Beat = () => loop.Second == 0 ? Open : Closed;
        loop.OnWake = () =>
        {
            if (loop.Second == 15)
            {
                if (change == "unpair") { loop.Credentials.Clear(); return; }
                if (change == "restaurant") loop.Device.RestaurantId = Guid.NewGuid();
                if (change == "device") loop.Device.DeviceId = Guid.NewGuid();
                if (change == "paired-at") loop.Device.PairedAt = loop.Device.PairedAt.AddMinutes(1);
                loop.Credentials.Save(loop.Device);
            }
            if (change == "unpair" && loop.Second == 30) loop.Credentials.Save(loop.Device);
        };

        await loop.RunThroughAsync(60);

        Assert.Equal([0, change == "unpair" ? 30 : 15], loop.Times(Heartbeat));
        Assert.Equal([0], loop.Times(Claim));
    }

    [Theory]
    [InlineData(Heartbeat)]
    [InlineData(Claim)]
    public async Task PairingChangesDuringRequest_DiscardsOldResponse(string action)
    {
        using var loop = new WorkerFixture();
        loop.Jobs.Enqueue(loop.Job());
        loop.OnRequest = request =>
        {
            if (request != action) return;
            loop.OnRequest = null;
            loop.Device.DeviceId = Guid.NewGuid();
            loop.Credentials.Save(loop.Device);
        };
        loop.Beat = () => loop.Times(Heartbeat).Count() == 1 ? Open : Closed;

        await loop.RunThroughAsync(45);

        Assert.Equal([0, 0], loop.Times(Heartbeat));
        Assert.Equal(action == Claim ? 1 : 0, loop.Times(Claim).Count());
        Assert.Empty(loop.Printed);
        Assert.Empty(loop.Times(Complete));
        Assert.Empty(loop.Times(Fail));
    }

    [Fact]
    public async Task StopDuringHeartbeat_CancelsRequestWithoutClaimOrRetry()
    {
        using var loop = new WorkerFixture { HoldHeartbeat = true };

        await loop.RunThroughAsync(0);

        Assert.True(loop.RequestCancelled);
        Assert.Equal([0], loop.Times(Heartbeat));
        Assert.Empty(loop.Times(Claim));
        Assert.Empty(loop.Printed);
        Assert.Equal(0, loop.Waits);
        Assert.DoesNotContain(ConnectionState.Error, loop.States);
    }

    [Fact]
    public async Task UnpairedDuringRefresh_DoesNotRestoreOldCredential()
    {
        using var loop = new WorkerFixture();
        loop.Device.ExpiresAt = DateTimeOffset.UtcNow;
        loop.Device.RefreshToken = "old";
        loop.Credentials.Save(loop.Device);
        loop.OnRequest = action =>
        {
            if (action == "refresh") loop.Credentials.Clear();
        };

        await loop.RunThroughAsync(75);

        Assert.Equal([0], loop.Times("refresh"));
        Assert.Null(loop.Credentials.Load());
        Assert.Empty(loop.Times(Heartbeat));
        Assert.Empty(loop.Times(Claim));
    }

    [Fact]
    public async Task ForeignRestaurantJob_IsNeitherPrintedNorAcknowledged()
    {
        using var loop = new WorkerFixture();
        loop.Jobs.Enqueue(loop.Job(Guid.NewGuid()));

        await loop.RunThroughAsync(45);

        Assert.Equal([0], loop.Times(Claim));
        Assert.Contains(ConnectionState.Error, loop.States);
        Assert.Empty(loop.Printed);
        Assert.Empty(loop.Times(Complete));
        Assert.Empty(loop.Times(Fail));
    }

    [Fact]
    public async Task LostConfirmation_DoesNotReportPrintedJobForRetry()
    {
        using var loop = new WorkerFixture();
        loop.Jobs.Enqueue(loop.Job());
        loop.OnRequest = action =>
        {
            if (action == Complete) throw new HttpRequestException();
        };

        await loop.RunThroughAsync(45);

        Assert.Equal([0], loop.Printed);
        Assert.Equal([0], loop.Times(Complete));
        Assert.Empty(loop.Times(Fail));
        Assert.Contains(ConnectionState.Error, loop.States);
    }

    [Fact]
    public async Task PrinterFailure_ReportsFailureWithoutCompletingOrSpinning()
    {
        using var loop = new WorkerFixture { PrinterOffline = true };
        loop.Jobs.Enqueue(loop.Job());

        await loop.RunThroughAsync(45);

        Assert.Equal([0], loop.Times(Claim));
        Assert.Equal([0], loop.Times(Fail));
        Assert.Empty(loop.Times(Complete));
    }

    // Only the HTTP transport, clock and printer are simulated. Settings, credentials
    // and logs stay in a private directory under the test build output.
    private sealed class WorkerFixture : HttpMessageHandler, IWorkerClock, IReceiptPrinter
    {
        private readonly string _directory = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        private readonly List<(int Second, string Action)> _calls = [];
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HttpClient _http;
        private readonly PrintQueueWorker _worker;
        private int _stopAt;

        public DeviceCredential Device { get; } = new()
        {
            DeviceId = Guid.NewGuid(), RestaurantId = Guid.NewGuid(), PairedAt = DateTimeOffset.UtcNow,
            AccessToken = "test", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };
        public CredentialStore Credentials { get; }
        public Func<string> Beat { get; set; } = () => Open;
        public Action<string>? OnRequest { get; set; }
        public Action? OnWake { get; set; }
        public Queue<string> Jobs { get; } = new();
        public List<ConnectionState> States { get; } = [];
        public List<int> Printed { get; } = [];
        public bool PrinterOffline { get; init; }
        public bool HoldHeartbeat { get; init; }
        public bool RequestCancelled { get; private set; }
        public TimeSpan Elapsed { get; private set; }
        public int Second => (int)Elapsed.TotalSeconds;
        public int Waits { get; private set; }
        public bool WaitCancelled { get; private set; }

        public WorkerFixture()
        {
            var paths = new AppPaths(_directory, _directory, Path.Combine(_directory, "settings.json"),
                Path.Combine(_directory, "device.dat"));
            var logger = new FileLogger(_directory);
            var settings = new SettingsStore(paths, logger);
            settings.Save(new AppSettings { PrinterName = "Fake", SupabaseUrl = "https://test.invalid" });
            Credentials = new CredentialStore(paths, logger);
            Credentials.Save(Device);
            _http = new HttpClient(this, disposeHandler: false);
            var api = new SupabaseDeviceClient(settings, Credentials, logger, _http);
            _worker = new PrintQueueWorker(settings, Credentials, api, this, logger, this);
            _worker.StatusChanged += (_, status) => States.Add(status.State);
        }

        public IEnumerable<int> Times(string action) =>
            _calls.Where(call => call.Action == action).Select(call => call.Second);

        public string Job(Guid? restaurant = null) => JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid(), restaurant_id = restaurant ?? Device.RestaurantId,
            receipt_payload = new { orderNumber = 123 }
        });

        public async Task RunThroughAsync(int second)
        {
            _stopAt = second;
            _worker.Start();
            await _paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await _worker.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            Waits++;
            if (Elapsed + duration > TimeSpan.FromSeconds(_stopAt))
            {
                _paused.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                finally { WaitCancelled = cancellationToken.IsCancellationRequested; }
            }
            Elapsed += duration;
            OnWake?.Invoke();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var action = body.RootElement.TryGetProperty("action", out var name) ? name.GetString()! : "refresh";
            _calls.Add((Second, action));
            OnRequest?.Invoke(action);
            if (action == Heartbeat && HoldHeartbeat)
            {
                _paused.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                finally { RequestCancelled = cancellationToken.IsCancellationRequested; }
            }
            var result = action switch
            {
                "refresh" => """{"access_token":"refreshed","expires_in":3600}""",
                Heartbeat => Beat(),
                Claim => Jobs.TryDequeue(out var job) ? job : "[]",
                Complete or Fail => "null",
                _ => throw new InvalidOperationException(action)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) };
        }

        public void Print(string printerName, byte[] bytes, string documentName)
        {
            if (PrinterOffline) throw new IOException("offline");
            Printed.Add(Second);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _worker.Dispose();
                _http.Dispose();
                Directory.Delete(_directory, recursive: true);
            }
            base.Dispose(disposing);
        }
    }
}
