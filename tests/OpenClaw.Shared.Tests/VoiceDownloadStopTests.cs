using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenClaw.Shared.Audio;
using OpenClaw.TestSupport;

namespace OpenClaw.Shared.Tests;

public sealed class VoiceDownloadStopTests : IDisposable
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);
    private readonly TempDirectory _temp = new();
    private readonly StallingServer _server = new();
    private readonly Func<HttpMessageHandler> _createHandler = AllowedAssetDownload.CreateHandler;
    private readonly TimeSpan _stallTimeout = AllowedAssetDownload.StallTimeout;

    public VoiceDownloadStopTests() =>
        AllowedAssetDownload.CreateHandler = () => new ToLoopback(_server.Port);

    public void Dispose()
    {
        AllowedAssetDownload.CreateHandler = _createHandler;
        AllowedAssetDownload.StallTimeout = _stallTimeout;
        _server.Dispose();
        _temp.Dispose();
    }

    [Fact]
    public async Task CancelingAPiperDownload_ClosesTheConnection()
    {
        var manager = new PiperVoiceManager(_temp.Path, NullLogger.Instance);
        using var cancel = new CancellationTokenSource();
        var download = manager.DownloadVoiceAsync("en_US-amy-low", progress: null, cancel.Token);
        var connection = await _server.NextAsync(StepTimeout);

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        await connection.WaitAsync(StepTimeout);
    }

    [Fact]
    public async Task ACallerThatJoinedACanceledPiperDownload_StartsItsOwn()
    {
        var manager = new PiperVoiceManager(_temp.Path, NullLogger.Instance);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var owner = manager.DownloadVoiceAsync("en_GB-alan-low", progress: null, first.Token);
        await _server.NextAsync(StepTimeout);
        var joined = manager.DownloadVoiceAsync("en_GB-alan-low", progress: null, second.Token);

        first.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);
        await _server.NextAsync(StepTimeout);
        Assert.False(joined.IsCompleted);
        second.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);
    }

    [Fact]
    public async Task ASilentWhisperDownload_FailsSoTheNextTryStartsFresh()
    {
        AllowedAssetDownload.StallTimeout = TimeSpan.FromMilliseconds(500);
        var manager = new WhisperModelManager(_temp.Path, NullLogger.Instance);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var download = manager.DownloadModelAsync("tiny");
            await _server.NextAsync(StepTimeout);
            await Assert.ThrowsAsync<TimeoutException>(() => download.WaitAsync(StepTimeout));
            Assert.True(download.IsFaulted, "The download itself has to end, not just this wait.");
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(_temp.Path, "models")));
    }

    private sealed class ToLoopback(int port) : DelegatingHandler(new SocketsHttpHandler { UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri($"http://127.0.0.1:{port}/");
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Sends the headers and 64 KB of a large file, then goes silent.</summary>
    private sealed class StallingServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public StallingServer() => _listener.Start();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>Returns once the next download is under way, with a task that ends when its client disconnects.</summary>
        public async Task<Task> NextAsync(TimeSpan timeout)
        {
            var client = await _listener.AcceptTcpClientAsync().WaitAsync(timeout);
            var stream = client.GetStream();
            var buffer = new byte[4096];
            var request = "";
            while (!request.EndsWith("\r\n\r\n", StringComparison.Ordinal))
                request += Encoding.ASCII.GetString(buffer, 0, await stream.ReadAsync(buffer).AsTask().WaitAsync(timeout));
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 50000000\r\n\r\n"u8.ToArray());
            await stream.WriteAsync(new byte[64 * 1024]);
            return Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        while (await stream.ReadAsync(buffer) > 0) { }
                    }
                    catch (IOException)
                    {
                    }
                }
            });
        }

        public void Dispose() => _listener.Dispose();
    }
}
