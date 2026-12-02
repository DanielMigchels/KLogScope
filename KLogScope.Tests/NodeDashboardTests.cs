using System.Net;
using System.Net.Http;
using System.Text;
using k8s;
using KubeLogViewer;
using Xunit;

namespace KLogScope.Tests;

public class NodeDashboardTests
{
    [Fact]
    public async Task MetricsUseAllocatableAndKubernetesQuantities()
    {
        var handler = new FakeApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/nodes" => Json("""
                {"apiVersion":"v1","kind":"NodeList","items":[
                  {"metadata":{"name":"node-a"},"spec":{"unschedulable":true},
                   "status":{"allocatable":{"cpu":"2","memory":"4Gi"}}},
                  {"metadata":{"name":"node-b"},"status":{"allocatable":{}}}]}
                """),
            "/apis/metrics.k8s.io/v1beta1/nodes" => Json("""
                {"apiVersion":"metrics.k8s.io/v1beta1","kind":"NodeMetricsList","items":[
                  {"metadata":{"name":"node-a"},"usage":{"cpu":"250000000n","memory":"512Mi"}},
                  {"metadata":{"name":"node-b"},"usage":{"cpu":"1m","memory":"1024Ki"}}]}
                """),
            _ => throw new InvalidOperationException(request.RequestUri!.ToString())
        });
        var service = CreateService(handler);

        var (metrics, states) = await service.GetNodeStatsAsync();

        Assert.Equal(2, metrics.Count);
        Assert.Equal(new NodeTopMetric("node-a", "250m", 12, "512Mi", 12), metrics[0]);
        Assert.Equal(new NodeTopMetric("node-b", "1m", null, "1Mi", null), metrics[1]);
        Assert.True(states["node-a"]);
        Assert.False(states["node-b"]);
    }

    [Fact]
    public async Task UncordonPatchesOnlySchedulingState()
    {
        var handler = new FakeApi(request =>
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("/api/v1/nodes/node-a", request.RequestUri!.AbsolutePath);
            Assert.Equal("application/merge-patch+json", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal("""{"spec":{"unschedulable":false}}""", request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            return Json("""{"apiVersion":"v1","kind":"Node","metadata":{"name":"node-a"}}""");
        });

        await CreateService(handler).UncordonNodeAsync("node-a");
    }

    [Fact]
    public async Task DrainCordonsAndEvictsPodsButSkipsMirrorAndDaemonSetPods()
    {
        var calls = new List<string>();
        var handler = new FakeApi(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add($"{request.Method} {path}");
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Contains("\"unschedulable\":true", request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return Json("""{"apiVersion":"v1","kind":"Node","metadata":{"name":"node-a"}}""");
            }
            if (path == "/api/v1/pods")
            {
                Assert.Contains("spec.nodeName", Uri.UnescapeDataString(request.RequestUri.Query));
                return Json("""
                    {"apiVersion":"v1","kind":"PodList","items":[
                      {"metadata":{"name":"mirror","namespace":"default","uid":"mirror-id","annotations":{"kubernetes.io/config.mirror":"hash"}}},
                      {"metadata":{"name":"daemon","namespace":"default","uid":"daemon-id","ownerReferences":[{"apiVersion":"apps/v1","kind":"DaemonSet","name":"agent","uid":"ds-id","controller":true}]}},
                      {"metadata":{"name":"app","namespace":"default","uid":"pod-id"}},
                      {"metadata":{"name":"terminating","namespace":"default","uid":"old-id","deletionTimestamp":"2026-01-01T00:00:00Z"}}]}
                    """);
            }
            if (path == "/apis/apps/v1/namespaces/default/daemonsets/agent")
                return Json("""{"apiVersion":"apps/v1","kind":"DaemonSet","metadata":{"name":"agent"}}""");
            if (path == "/api/v1/namespaces/default/pods/app/eviction")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("\"uid\":\"pod-id\"", body);
                Assert.Contains("\"policy/v1\"", body);
                return Json("""{"apiVersion":"v1","kind":"Status","status":"Success"}""", HttpStatusCode.Created);
            }
            if (path == "/api/v1/namespaces/default/pods/app")
                return Json("""{"apiVersion":"v1","kind":"Pod","metadata":{"name":"app","uid":"replacement"}}""");
            if (path == "/api/v1/namespaces/default/pods/terminating")
                return Json("""{"apiVersion":"v1","kind":"Status","reason":"NotFound","code":404}""", HttpStatusCode.NotFound);
            throw new InvalidOperationException(path);
        });

        await CreateService(handler).DrainNodeAsync("node-a");

        Assert.StartsWith("PATCH /api/v1/nodes/node-a", calls[0]);
        Assert.Single(calls, call => call.EndsWith("/eviction"));
        Assert.DoesNotContain(calls, call => call.Contains("/pods/mirror"));
        Assert.DoesNotContain(calls, call => call.Contains("/pods/daemon"));
    }

    [Fact]
    public async Task DrainSurfacesEvictionErrorsAfterCordoning()
    {
        var handler = new FakeApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/nodes/node-a" => Json("""{"apiVersion":"v1","kind":"Node","metadata":{"name":"node-a"}}"""),
            "/api/v1/pods" => Json("""{"apiVersion":"v1","kind":"PodList","items":[{"metadata":{"name":"app","namespace":"default","uid":"pod-id"}}]}"""),
            "/api/v1/namespaces/default/pods/app/eviction" => Json("""{"apiVersion":"v1","kind":"Status","reason":"Forbidden","message":"eviction forbidden","code":403}""", HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException(request.RequestUri!.ToString())
        });

        await Assert.ThrowsAsync<k8s.Autorest.HttpOperationException>(
            () => CreateService(handler).DrainNodeAsync("node-a"));
    }

    [Fact]
    public async Task DrainHonorsCancellationWhileWaitingForDisruptionBudget()
    {
        using var cts = new CancellationTokenSource();
        var evictions = 0;
        var handler = new FakeApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/nodes/node-a" => Json("""{"apiVersion":"v1","kind":"Node","metadata":{"name":"node-a"}}"""),
            "/api/v1/pods" => Json("""{"apiVersion":"v1","kind":"PodList","items":[{"metadata":{"name":"app","namespace":"default","uid":"pod-id"}}]}"""),
            "/api/v1/namespaces/default/pods/app/eviction" => RejectEviction(),
            _ => throw new InvalidOperationException(request.RequestUri!.ToString())
        });

        HttpResponseMessage RejectEviction()
        {
            evictions++;
            cts.CancelAfter(TimeSpan.FromMilliseconds(100));
            return Json("""{"apiVersion":"v1","kind":"Status","reason":"TooManyRequests","code":429}""", HttpStatusCode.TooManyRequests);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService(handler).DrainNodeAsync("node-a", cts.Token));
        Assert.Equal(1, evictions);
    }

    [Fact]
    public async Task DrainRetriesDisruptionBudgetRejection()
    {
        var evictions = 0;
        var handler = new FakeApi(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/nodes/node-a" => Json("""{"apiVersion":"v1","kind":"Node","metadata":{"name":"node-a"}}"""),
            "/api/v1/pods" => Json("""{"apiVersion":"v1","kind":"PodList","items":[{"metadata":{"name":"app","namespace":"default","uid":"pod-id"}}]}"""),
            "/api/v1/namespaces/default/pods/app/eviction" => Evict(),
            "/api/v1/namespaces/default/pods/app" => Json("""{"apiVersion":"v1","kind":"Status","reason":"NotFound","code":404}""", HttpStatusCode.NotFound),
            _ => throw new InvalidOperationException(request.RequestUri!.ToString())
        });

        HttpResponseMessage Evict()
        {
            evictions++;
            return evictions == 1
                ? Json("""{"apiVersion":"v1","kind":"Status","reason":"TooManyRequests","code":429}""", HttpStatusCode.TooManyRequests)
                : Json("""{"apiVersion":"v1","kind":"Status","status":"Success"}""", HttpStatusCode.Created);
        }

        await CreateService(handler).DrainNodeAsync("node-a");
        Assert.Equal(2, evictions);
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
}
