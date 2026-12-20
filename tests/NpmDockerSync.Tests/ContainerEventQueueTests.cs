using System.Net;
using System.Net.Http.Json;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NpmDockerSync.Services;
using Xunit;

namespace NpmDockerSync.Tests;

public class ContainerEventQueueTests
{
    [Fact]
    public async Task Restart_WhileDeleteIsPending_RecreatesProxyWithUnchangedLabels()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NPM_URL"] = "http://proxy.test",
            ["NPM_EMAIL"] = "test@example.test",
            ["NPM_PASSWORD"] = "unused",
            ["SYNC_INSTANCE_ID"] = "test"
        }).Build();
        var api = new ProxyHandler();
        using var http = new HttpClient(api);
        using var docker = new DockerClientConfiguration(new Uri("http://localhost:1")).CreateClient();
        using var services = new ServiceCollection().BuildServiceProvider();
        var npm = new NginxProxyManagerClient(http, NullLogger<NginxProxyManagerClient>.Instance, config);
        var sync = new SyncOrchestrator(NullLogger<SyncOrchestrator>.Instance, npm,
            new LabelParser(NullLogger<LabelParser>.Instance, config),
            new DockerNetworkService(NullLogger<DockerNetworkService>.Instance, docker, config),
            new CertificateService(NullLogger<CertificateService>.Instance, npm),
            new InstanceIdentifier(NullLogger<InstanceIdentifier>.Instance, docker, config),
            config, services);
        var labels = new Dictionary<string, string>
        {
            ["npm.proxy.domain"] = "app.example.test",
            ["npm.proxy.host"] = "app",
            ["npm.proxy.port"] = "9000"
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await sync.ProcessContainer("id", "app", labels, timeout.Token);
        Assert.Equal(1, api.Created);

        var queue = new ContainerEventQueue();
        var processing = queue.ProcessAsync((message, token) =>
            message.Action == "die"
                ? sync.RemoveContainer("id", "app", token)
                : sync.ProcessContainer("id", "app", labels, token),
            NullLogger.Instance, timeout.Token);

        queue.Report(Event("die"));
        await api.Deleting.Task.WaitAsync(timeout.Token);
        queue.Report(Event("start"));
        queue.Report(Event("update"));
        queue.Complete();
        api.AllowDelete.SetResult();
        await processing.WaitAsync(timeout.Token);

        Assert.Equal(new[] { "create", "delete", "create" }, api.Changes);
    }

    [Fact]
    public async Task ProcessAsync_AfterHandlerFailure_ContinuesInOrder()
    {
        var queue = new ContainerEventQueue();
        var actions = new List<string>();
        foreach (var action in new[] { "stop", "destroy", "health_status: healthy", "start" })
            queue.Report(Event(action));
        queue.Complete();

        await queue.ProcessAsync((message, _) =>
        {
            actions.Add(message.Action);
            if (message.Action == "stop") throw new InvalidOperationException();
            return Task.CompletedTask;
        }, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(new[] { "stop", "destroy", "start" }, actions);
    }

    [Fact]
    public async Task ProcessAsync_Shutdown_StopsBeforeNextEvent()
    {
        using var stop = new CancellationTokenSource();
        var queue = new ContainerEventQueue();
        queue.Report(Event("stop"));
        queue.Report(Event("start"));
        queue.Complete();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queue.ProcessAsync((_, _) =>
            {
                calls++;
                stop.Cancel();
                return Task.CompletedTask;
            }, NullLogger.Instance, stop.Token));
        Assert.Equal(1, calls);
    }

    private static Message Event(string action) => new() { Type = "container", Action = action };

    private sealed class ProxyHandler : HttpMessageHandler
    {
        public TaskCompletionSource Deleting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowDelete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Changes { get; } = new();
        public int Created { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/tokens") return Json(new { token = "test" });
            if (path == "/api/nginx/proxy-hosts" && request.Method == HttpMethod.Get)
                return Json(Array.Empty<object>());
            if (path == "/api/nginx/proxy-hosts" && request.Method == HttpMethod.Post)
            {
                Changes.Add("create");
                return Json(new { id = ++Created });
            }
            if (path == "/api/nginx/proxy-hosts/1" && request.Method == HttpMethod.Delete)
            {
                Deleting.SetResult();
                await AllowDelete.Task.WaitAsync(token);
                Changes.Add("delete");
                return Json(true);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
