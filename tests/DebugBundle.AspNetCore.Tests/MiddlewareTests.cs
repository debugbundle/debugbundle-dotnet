using System.Collections;
using DebugBundle;
using DebugBundle.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace DebugBundle.AspNetCore.Tests;

public sealed class MiddlewareTests
{
    [Fact]
    public async Task RequestOperationEndsWithMiddlewareEvenInCopiedExecutionContexts()
    {
        var transport = new EvidenceTransport();
        using var client = DebugBundleClient.Create(new DebugBundleOptions { ProjectMode = DebugBundleProjectMode.LocalOnly, Transport = transport, EvidenceCapabilities = new EvidenceCapabilities { Features = new[] { "exception_evidence_v1" } } });
        ExecutionContext? copied = null; var original = new InvalidOperationException("request fixture");
        var middleware = new DebugBundleMiddleware(_ => { copied = ExecutionContext.Capture(); throw original; }, client);
        Assert.Same(original, await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(new DefaultHttpContext())));
        ExecutionContext.Run(copied!, _ => client.CaptureException(new Exception("late fixture")), null);
        await client.FlushAsync(); var failures = transport.Events.Where(item => item.EventType == "backend_exception").ToArray();
        Assert.Equal("request", ((Dictionary<string, object?>)failures[0].Payload["execution"]!)["kind"]);
        Assert.False(failures[1].Payload.ContainsKey("execution"));
    }

    [Fact]
    public async Task Middleware_Captures_Request_Metadata_And_Rethrows_Exceptions()
    {
        var fakeClient = new FakeClient();
        using var server = new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton<IDebugBundleClient>(fakeClient);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseDebugBundle();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/orders/{id}", (HttpContext _) => Results.StatusCode(503));
                    endpoints.MapGet("/boom", (HttpContext _) => throw new InvalidOperationException("failed"));
                });
            }));

        var request = new HttpRequestMessage(HttpMethod.Get, "/orders/123");
        request.Headers.TryAddWithoutValidation("X-DebugBundle-Trace-Id", "trace_abc");
        var response = await server.CreateClient().SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var captured = Assert.Single(fakeClient.Requests);
        Assert.Equal("GET", captured.Request.Method);
        Assert.Equal("/orders/123", captured.Request.Path);
        Assert.Equal("/orders/{id}", captured.Request.RouteTemplate);
        Assert.Equal(503, captured.Response!.StatusCode);

        await Assert.ThrowsAsync<InvalidOperationException>(() => server.CreateClient().GetAsync("/boom"));
        Assert.Single(fakeClient.Exceptions);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task Middleware_Captures_NonThrowing_Failure_When_Response_HasStarted(int statusCode)
    {
        var transport = new EvidenceTransport();
        using var client = DebugBundleClient.Create(new DebugBundleOptions
        {
            ProjectMode = DebugBundleProjectMode.LocalOnly,
            Transport = transport,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromHours(1)
        });
        var hasStartedObserved = false;
        var middleware = new DebugBundleMiddleware(async ctx =>
        {
            ctx.Response.StatusCode = statusCode;
            await ctx.Response.WriteAsync("flushed failure body");
            hasStartedObserved = ctx.Response.HasStarted;
        }, client);

        var httpContext = new DefaultHttpContext();
        httpContext.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/checkout";
        httpContext.Request.QueryString = new QueryString("?step=pay");

        await middleware.InvokeAsync(httpContext);
        await client.FlushAsync();

        Assert.True(hasStartedObserved);
        var captured = Assert.Single(transport.Events, item => item.EventType == "request_event");
        Assert.Equal(statusCode, captured.Payload["response_status"]);
        Assert.Equal("POST", captured.Payload["method"]);
        Assert.Equal("/api/checkout", captured.Payload["path"]);
    }

    [Fact]
    public async Task Middleware_Defers_Header_And_Query_Dictionary_Allocations_On_Routine_200_Requests()
    {
        var transport = new EvidenceTransport();
        using var client = DebugBundleClient.Create(new DebugBundleOptions
        {
            ProjectMode = DebugBundleProjectMode.LocalOnly,
            Transport = transport,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromHours(1)
        });
        var middleware = new DebugBundleMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 200;
            return Task.CompletedTask;
        }, client);

        var query = new TrackingQueryCollection(new Dictionary<string, StringValues> { ["page"] = "1", ["sort"] = "asc" });
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/health";
        httpContext.Request.QueryString = new QueryString("?page=1&sort=asc");
        httpContext.Features.Set<IQueryFeature>(new QueryFeature(query));

        await middleware.InvokeAsync(httpContext);
        await client.FlushAsync();

        Assert.Equal(0, query.Enumerations);
        Assert.Empty(transport.Events);

        // Confirm a 500 request DOES materialize and capture the query map.
        var failingMiddleware = new DebugBundleMiddleware(ctx =>
        {
            ctx.Response.StatusCode = 500;
            return Task.CompletedTask;
        }, client);
        await failingMiddleware.InvokeAsync(httpContext);
        await client.FlushAsync();

        Assert.True(query.Enumerations > 0);
        var captured = Assert.Single(transport.Events, item => item.EventType == "request_event");
        Assert.Equal(500, captured.Payload["response_status"]);
    }

    [Fact]
    public async Task Middleware_Skips_4xx_BadHttpRequestException_And_ClientDisconnects_As_BackendException()
    {
        var client = new FakeClient();
        var badRequestMiddleware = new DebugBundleMiddleware(_ => throw new BadHttpRequestException("Invalid JSON", StatusCodes.Status400BadRequest), client);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/v1/security/events";
        await Assert.ThrowsAsync<BadHttpRequestException>(() => badRequestMiddleware.InvokeAsync(httpContext));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceledContext = new DefaultHttpContext { RequestAborted = cts.Token };
        canceledContext.Request.Method = "GET";
        canceledContext.Request.Path = "/stream";
        var cancelMiddleware = new DebugBundleMiddleware(_ => throw new OperationCanceledException(cts.Token), client);
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelMiddleware.InvokeAsync(canceledContext));

        Assert.Empty(client.Exceptions);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(400, client.Requests[0].Response!.StatusCode);
        Assert.Equal(499, client.Requests[1].Response!.StatusCode);
    }

    [Fact]
    public async Task Middleware_Still_Captures_5xx_BadHttpRequest_NonAbortedCancel_And_Uncommitted400Crash()
    {
        var client = new FakeClient();
        var bad500 = new DebugBundleMiddleware(_ => throw new BadHttpRequestException("Upstream fail", StatusCodes.Status502BadGateway), client);
        await Assert.ThrowsAsync<BadHttpRequestException>(() => bad500.InvokeAsync(new DefaultHttpContext()));

        var internalCancel = new DebugBundleMiddleware(_ => throw new OperationCanceledException("httpclient timeout"), client);
        await Assert.ThrowsAsync<OperationCanceledException>(() => internalCancel.InvokeAsync(new DefaultHttpContext()));

        var uncommittedCrash = new DebugBundleMiddleware(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            throw new InvalidOperationException("unexpected crash before response commit");
        }, client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => uncommittedCrash.InvokeAsync(new DefaultHttpContext()));

        Assert.Equal(3, client.Exceptions.Count);
    }

    private sealed class StartedResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = new MemoryStream();
        public bool HasStarted => true;
        public void OnStarting(Func<object, Task> callback, object state) { }
        public void OnCompleted(Func<object, Task> callback, object state) { }
    }

    private sealed class TrackingQueryCollection(Dictionary<string, StringValues> backing) : IQueryCollection
    {
        public int Enumerations { get; private set; }
        public StringValues this[string key] => backing.TryGetValue(key, out var value) ? value : StringValues.Empty;
        public int Count => backing.Count;
        public ICollection<string> Keys => backing.Keys;
        public bool ContainsKey(string key) => backing.ContainsKey(key);
        public bool TryGetValue(string key, out StringValues value) => backing.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, StringValues>> GetEnumerator()
        {
            Enumerations++;
            return backing.GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
