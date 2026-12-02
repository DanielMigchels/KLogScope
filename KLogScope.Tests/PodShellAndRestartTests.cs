using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using k8s;
using KubeLogViewer;
using Xunit;

namespace KLogScope.Tests;

public class PodShellAndRestartTests
{
    [Fact]
    public async Task RestartPatchesPodTemplateAndChecksResourceVersion()
    {
        var calls = new List<string>();
        var handler = new FakeApi(request =>
        {
            calls.Add(request.Method.Method);
            Assert.Equal("/apis/apps/v1/namespaces/example/deployments/web", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return Json("""{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","resourceVersion":"42"},"spec":{"paused":false}}""");

            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("application/strategic-merge-patch+json", request.Content!.Headers.ContentType!.MediaType);
            using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("42", body.RootElement.GetProperty("metadata").GetProperty("resourceVersion").GetString());
            var restartedAt = body.RootElement.GetProperty("spec").GetProperty("template").GetProperty("metadata")
                .GetProperty("annotations").GetProperty("kubectl.kubernetes.io/restartedAt").GetString();
            Assert.True(DateTimeOffset.TryParse(restartedAt, out _));
            return Json("""{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web"}}""");
        });

        await CreateService(handler).RestartDeploymentAsync("example", "web");
        Assert.Equal(new[] { "GET", "PATCH" }, calls);
    }

    [Fact]
    public async Task RestartRefusesPausedDeployment()
    {
        var handler = new FakeApi(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return Json("""{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"resourceVersion":"42"},"spec":{"paused":true}}""");
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => CreateService(handler).RestartDeploymentAsync("example", "web"));
        Assert.Contains("paused", error.Message);
    }

    [Fact]
    public async Task RestartSurfacesPatchConflicts()
    {
        var handler = new FakeApi(request => request.Method == HttpMethod.Get
            ? Json("""{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"resourceVersion":"42"},"spec":{"paused":false}}""")
            : Json("""{"apiVersion":"v1","kind":"Status","reason":"Conflict","code":409}""", HttpStatusCode.Conflict));

        await Assert.ThrowsAsync<k8s.Autorest.HttpOperationException>(
            () => CreateService(handler).RestartDeploymentAsync("example", "web"));
    }

    [Fact]
    public async Task ShellConnectsWithCorrectTargetAndStreams()
    {
        var socket = new FakeSocket();
        using var client = new ExecClient(socket);
        var service = new KubernetesService(client);
        using var shell = await service.OpenPodShellAsync("ns", "pod", "container", "/bin/sh");
        await shell.SendAsync("echo hello\n", CancellationToken.None);
        Assert.Equal("ns/pod/container:/bin/sh -i", client.Target);
        Assert.Equal(new byte[] { 0 }.Concat(Encoding.UTF8.GetBytes("echo hello\n")), socket.Sent);
    }

    [Fact]
    public async Task ShellHandlesFragmentedUtf8AndExitStatus()
    {
        var socket = new FakeSocket();
        socket.Enqueue(new byte[] { 1, (byte)'A', 0xE2 }, false);
        socket.Enqueue(new byte[] { 0x82 }, false);
        socket.Enqueue(new byte[] { 0xAC }, true);
        socket.Enqueue(new byte[] { 2, (byte)'!' }, true);
        socket.Enqueue(new byte[] { 3 }.Concat(Encoding.UTF8.GetBytes(
            """{"status":"Failure","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"7"}]}}""")).ToArray(), true);
        socket.Close();
        using var shell = new PodShellSession(socket);
        var text = new StringBuilder();

        var code = await shell.ReceiveAsync(s => text.Append(s), CancellationToken.None);

        Assert.Equal("A€!", text.ToString());
        Assert.Equal(7, code);
    }

    [Fact]
    public async Task ShellReportsMissingExitStatus()
    {
        var socket = new FakeSocket();
        socket.Close();
        using var shell = new PodShellSession(socket);
        await Assert.ThrowsAsync<System.IO.IOException>(
            () => shell.ReceiveAsync(_ => { }, CancellationToken.None));
    }

    [Fact]
    public async Task ShellExecWorksOverWebSocket()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
            Assert.Equal("/api/v1/namespaces/ns/pods/pod/exec", context.Request.Url!.AbsolutePath);
            Assert.Equal("container", context.Request.QueryString["container"]);
            Assert.Equal(new[] { "/bin/sh", "-i" }, context.Request.QueryString.GetValues("command"));
            Assert.Equal("0", context.Request.QueryString["tty"]);
            var accepted = await context.AcceptWebSocketAsync(WebSocketProtocol.V4BinaryWebsocketProtocol);
            using var socket = accepted.WebSocket;
            var buffer = new byte[128];
            var received = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
            Assert.Equal(new byte[] { 0 }.Concat(Encoding.UTF8.GetBytes("echo hello\n")), buffer.Take(received.Count));
            await socket.SendAsync(new byte[] { 1 }.Concat(Encoding.UTF8.GetBytes("hello\n")).ToArray(),
                WebSocketMessageType.Binary, true, timeout.Token);
            await socket.SendAsync(new byte[] { 3 }.Concat(Encoding.UTF8.GetBytes("""{"status":"Success"}""")).ToArray(),
                WebSocketMessageType.Binary, true, timeout.Token);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
            await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
        });

        using var client = new Kubernetes(new KubernetesClientConfiguration { Host = $"http://localhost:{port}" });
        var service = new KubernetesService(client);
        using var shell = await service.OpenPodShellAsync("ns", "pod", "container", "/bin/sh", timeout.Token);
        await shell.SendAsync("echo hello\n", timeout.Token);
        var output = new StringBuilder();
        var exitCode = await shell.ReceiveAsync(text => output.Append(text), timeout.Token);
        await server;
        Assert.Equal("hello\n", output.ToString());
        Assert.Equal(0, exitCode);
    }

    private static KubernetesService CreateService(FakeApi handler) =>
        new(new Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" }, handler));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeApi(Func<HttpRequestMessage, HttpResponseMessage> respond) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class ExecClient(FakeSocket socket) : Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" })
    {
        public string? Target { get; private set; }

        public override Task<WebSocket> WebSocketNamespacedPodExecAsync(
            string name, string @namespace = "default", IEnumerable<string>? command = null,
            string? container = null, bool stderr = true, bool stdin = true, bool stdout = true, bool tty = true,
            string? webSocketSubProtocol = WebSocketProtocol.V4BinaryWebsocketProtocol,
            Dictionary<string, List<string>>? customHeaders = null, CancellationToken cancellationToken = default)
        {
            Assert.True(stdin && stdout && stderr);
            Assert.False(tty);
            Assert.Equal(WebSocketProtocol.V4BinaryWebsocketProtocol, webSocketSubProtocol);
            Target = $"{@namespace}/{name}/{container}:{string.Join(" ", command!)}";
            return Task.FromResult<WebSocket>(socket);
        }
    }

    private sealed class FakeSocket : WebSocket
    {
        private readonly Queue<(byte[] Data, bool End, WebSocketMessageType Type)> _messages = new();
        public byte[]? Sent { get; private set; }
        public void Enqueue(byte[] data, bool end) => _messages.Enqueue((data, end, WebSocketMessageType.Binary));
        public void Close() => _messages.Enqueue((Array.Empty<byte>(), true, WebSocketMessageType.Close));
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => WebSocketProtocol.V4BinaryWebsocketProtocol;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var (data, end, type) = _messages.Dequeue();
            data.AsSpan().CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(data.Length, type, end));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            Sent = buffer.ToArray();
            return Task.CompletedTask;
        }
    }
}
