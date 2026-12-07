using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Foreman.Api.Data;
using Foreman.Api.Forwarding;
using Foreman.Api.Mcp;
using Foreman.Api.Workers;

namespace Foreman.Api.Tests;

/// <summary>Apps on a worker, opened through Foreman on a host of their own.</summary>
public sealed class ForwardingTests : IDisposable
{
    private const string Token = "foreman_w_test-token";
    private readonly ForemanApiFactory _factory = new();
    private readonly HttpClient _client;

    public ForwardingTests() => _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false,
        BaseAddress = new Uri(ForemanApiFactory.Origin),
    });

    public void Dispose() => _factory.Dispose();

    private async Task<(string Cookie, Guid WorkerId)> Owner(string email = "ann@example.com", string token = Token)
    {
        var user = await _factory.CreateUser(email);
        var worker = new Worker
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = user.Id,
            Name = "dev-01",
            CreatedAt = DateTime.UtcNow,
            TokenHash = McpSecrets.Hash(token),
        };
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            db.Workers.Add(worker);
            await db.SaveChangesAsync();
        }
        return (await _factory.SignIn(user), worker.Id);
    }

    private Task<HttpResponseMessage> Get(string url, string? cookie = null, string? appCookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cookie is not null) request.Headers.Add("Cookie", $"{ForemanApiFactory.CookieName}={cookie}");
        if (appCookie is not null) request.Headers.Add("Cookie", appCookie);
        return _client.SendAsync(request);
    }

    private static string App(Guid worker, int port = 5173) => $"https://{port}-{worker:N}.foreman.test";

    /// <summary>Open → ticket → access cookie, as the browser follows it.</summary>
    private async Task<string> Access(string cookie, Guid worker, string path = "/")
    {
        var open = await Get($"/api/forward/open?worker={worker}&port=5173&path={Uri.EscapeDataString(path)}", cookie);
        Assert.Equal(HttpStatusCode.Redirect, open.StatusCode);
        var signIn = open.Headers.Location!.ToString();
        Assert.StartsWith($"{App(worker)}/__foreman/sign-in?ticket=", signIn);

        var done = await Get(signIn);
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal(path, done.Headers.Location!.ToString());
        var set = Assert.Single(done.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith("__Host-foreman-app=", set);
        Assert.Contains("secure", set, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", set, StringComparison.OrdinalIgnoreCase);

        // A ticket works once.
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(signIn)).StatusCode);
        return set.Split(';')[0];
    }

    /// <summary>A daemon's tunnel, answering every request with <paramref name="serve"/>.</summary>
    private async Task<WebSocket> Daemon(Guid worker, Func<TunnelMux, Frame, ChannelReader<Frame>, Task> serve)
    {
        var ws = _factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {Token}";
        var socket = await ws.ConnectAsync(new Uri("wss://foreman.test" + ForwardingEndpoints.TunnelPath), CancellationToken.None);
        TunnelMux? mux = null;
        mux = new TunnelMux(socket) { OnOpen = (open, frames) => _ = Task.Run(() => serve(mux!, open, frames)) };
        _ = Task.Run(() => mux.Run(CancellationToken.None));

        var forwarding = _factory.Services.GetRequiredService<Forwarding.Forwarding>();
        for (var i = 0; forwarding.Tunnel(worker) is null && i < 100; i++) await Task.Delay(20);
        Assert.NotNull(forwarding.Tunnel(worker));
        return socket;
    }

    [Fact]
    public async Task Only_the_owner_opens_an_app_of_a_worker()
    {
        var (_, worker) = await Owner();
        var (bob, _) = await Owner("bob@example.com", "foreman_w_bob");

        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/forward/open?worker={worker}&port=5173", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get($"/api/forward/open?worker={worker}&port=70000", bob)).StatusCode);
        var anonymous = await Get($"/api/forward/open?worker={worker}&port=5173");
        Assert.Equal($"{ForemanApiFactory.Origin}/login", anonymous.Headers.Location!.ToString());
    }

    [Fact]
    public async Task A_certificate_is_only_for_the_app_host_of_a_worker_that_exists()
    {
        var (_, worker) = await Owner();
        Assert.Equal(HttpStatusCode.OK, (await Get($"/api/forward/certificate?domain=5173-{worker:N}.foreman.test")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/forward/certificate?domain=5173-{Guid.NewGuid():N}.foreman.test")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get($"/api/forward/certificate?domain=5173-{worker:N}.elsewhere.test")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/api/forward/certificate?domain=foreman.test")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/api/forward/certificate")).StatusCode);
    }

    [Fact]
    public async Task Without_access_an_app_page_goes_by_Foreman_and_a_cookie_is_for_one_app_only()
    {
        var (ann, worker) = await Owner();
        var access = await Access(ann, worker);

        var bare = await Get($"{App(worker)}/page?a=1");
        Assert.Equal(HttpStatusCode.Redirect, bare.StatusCode);
        Assert.Equal($"{ForemanApiFactory.Origin}/api/forward/open?worker={worker}&port=5173&path=%2Fpage%3Fa%3D1", bare.Headers.Location!.ToString());

        // The cookie of port 5173 is no key to port 3000.
        Assert.Equal(HttpStatusCode.Redirect, (await Get($"{App(worker, 3000)}/", appCookie: access)).StatusCode);
        // With access but no daemon connected.
        Assert.Equal(HttpStatusCode.BadGateway, (await Get($"{App(worker)}/", appCookie: access)).StatusCode);
        // Foreman's own host is not an app.
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/health")).StatusCode);
    }

    [Fact]
    public async Task A_request_goes_through_the_tunnel_and_comes_back_rewritten()
    {
        var (ann, worker) = await Owner();
        var access = await Access(ann, worker, "/hello?x=1");
        await Daemon(worker, async (mux, open, frames) =>
        {
            var head = open.Json<OpenHead>();
            var body = new MemoryStream();
            while (await TunnelMux.Next(frames, CancellationToken.None) is { Kind: not FrameKind.End } frame)
                body.Write(frame.Payload.Span);
            var cookie = head.Headers.Where(h => h[0] == "Cookie").Select(h => h[1]).SingleOrDefault();
            var host = head.Headers.Single(h => h[0] == "X-Forwarded-Host")[1];
            await mux.SendJson(open.Stream, FrameKind.Head, new ResponseHead(200,
            [
                ["Content-Type", "text/plain"],
                ["Set-Cookie", "theme=dark; Domain=foreman.test; Path=/"],
                ["Location", "http://localhost:5173/next"],
                ["Location", "https://example.com/elsewhere"],
            ]), CancellationToken.None);
            var text = $"{head.Port} {head.Method} {head.Path} cookie={cookie} host={host} body={Encoding.UTF8.GetString(body.ToArray())}";
            await mux.Send(open.Stream, FrameKind.Body, Encoding.UTF8.GetBytes(text), CancellationToken.None);
            await mux.Send(open.Stream, FrameKind.End, CancellationToken.None);
        });

        var request = new HttpRequestMessage(HttpMethod.Post, $"{App(worker)}/hello?x=1") { Content = new StringContent("hi") };
        request.Headers.Add("Cookie", $"{access}; seen=1");
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"5173 POST /hello?x=1 cookie=seen=1 host=5173-{worker:N}.foreman.test body=hi", await response.Content.ReadAsStringAsync());
        Assert.Equal("theme=dark; Path=/", Assert.Single(response.Headers.GetValues("Set-Cookie")));
        Assert.Equal([$"{App(worker)}/next", "https://example.com/elsewhere"], response.Headers.GetValues("Location"));
    }

    /// <summary>The Location headers of one response whose app redirects to <paramref name="locations"/>, as the browser gets them.</summary>
    private async Task<IEnumerable<string>> Relocated(Guid worker, string access, params string[] locations)
    {
        await Daemon(worker, async (mux, open, frames) =>
        {
            while (await TunnelMux.Next(frames, CancellationToken.None) is { Kind: not FrameKind.End }) { }
            await mux.SendJson(open.Stream, FrameKind.Head,
                new ResponseHead(302, locations.Select(l => new[] { "Location", l }).ToList()), CancellationToken.None);
            await mux.Send(open.Stream, FrameKind.End, CancellationToken.None);
        });
        var response = await Get($"{App(worker)}/", appCookie: access);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        return response.Headers.GetValues("Location");
    }

    [Fact]
    public async Task A_redirect_to_another_localhost_port_goes_to_that_apps_host()
    {
        var (ann, worker) = await Owner();
        var access = await Access(ann, worker);

        var locations = await Relocated(worker, access,
            "http://localhost:3000/login?next=%2F",
            "http://127.0.0.1:8080",
            "http://[::1]:8080#top",
            "HTTP://LOCALHOST:5173/same",
            // Not a localhost port of this worker: as they were.
            "http://localhost:3000.evil.example/",
            "http://localhost:3000@evil.example/",
            "http://localhost:70000/",
            "http://localhost/",
            "https://localhost:3000/",
            "/relative");

        Assert.Equal(
        [
            $"{App(worker, 3000)}/login?next=%2F",
            App(worker, 8080),
            $"{App(worker, 8080)}#top",
            $"{App(worker)}/same",
            "http://localhost:3000.evil.example/",
            "http://localhost:3000@evil.example/",
            "http://localhost:70000/",
            "http://localhost/",
            "https://localhost:3000/",
            "/relative",
        ], locations);
    }

    [Fact]
    public async Task A_member_is_redirected_only_to_ports_they_may_open()
    {
        var (_, worker) = await Owner();
        var bob = await _factory.CreateUser("bob@example.com");
        var project = Guid.CreateVersion7();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ForemanDbContext>();
            var ann = db.Workers.Single(w => w.Id == worker).OwnerUserId;
            db.Projects.Add(new Project { Id = project, OwnerUserId = ann, Name = "Game", CreatedAt = DateTime.UtcNow });
            db.ProjectMembers.Add(new ProjectMember { ProjectId = project, UserId = bob.Id, AddedAt = DateTime.UtcNow });
            db.ProjectWorkers.Add(new ProjectWorker { ProjectId = project, WorkerId = worker, LentAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        _factory.Services.GetRequiredService<WorkerProcesses>().Reported(worker,
        [
            new ProcessReportInput(Guid.NewGuid(), null, "game", "npm run dev", ".", ProcessStatus.Running, null, [5173, 8080], [], project),
        ]);
        var access = await Access(await _factory.SignIn(bob), worker);

        var locations = await Relocated(worker, access, "http://localhost:8080/auth", "http://localhost:22/");

        // Port 22 is no process of the project: Bob gets no address for it, only the redirect as the app sent it.
        Assert.Equal([$"{App(worker, 8080)}/auth", "http://localhost:22/"], locations);
    }

    [Fact]
    public async Task A_websocket_goes_through_the_tunnel()
    {
        var (ann, worker) = await Owner();
        var access = await Access(ann, worker);
        await Daemon(worker, async (mux, open, frames) =>
        {
            var head = open.Json<OpenHead>();
            Assert.True(head.WebSocket);
            await mux.SendJson(open.Stream, FrameKind.Head, new ResponseHead(101, [], head.Protocols?.FirstOrDefault()), CancellationToken.None);
            while (await TunnelMux.Next(frames, CancellationToken.None) is { Kind: FrameKind.WsMessage } frame)
            {
                var (type, data) = TunnelMux.WsData(frame.Payload);
                var echo = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(data.Span).ToUpperInvariant());
                await mux.Send(open.Stream, FrameKind.WsMessage, TunnelMux.WsPayload(type, echo), CancellationToken.None);
            }
        });

        var client = _factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = r => r.Headers.Cookie = access;
        client.SubProtocols.Add("vite-hmr");
        using var socket = await client.ConnectAsync(new Uri($"wss://5173-{worker:N}.foreman.test/hmr"), CancellationToken.None);
        Assert.Equal("vite-hmr", socket.SubProtocol);

        await socket.SendAsync(Encoding.UTF8.GetBytes("ping"), WebSocketMessageType.Text, true, CancellationToken.None);
        var reply = await TunnelMux.ReceiveMessage(socket, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        Assert.Equal("PING", Encoding.UTF8.GetString(reply!.Value.Data));
    }

    [Fact]
    public async Task Removing_the_worker_ends_its_tunnel_its_open_websockets_and_the_app_cookie()
    {
        var (ann, worker) = await Owner();
        var access = await Access(ann, worker);
        await Daemon(worker, async (mux, open, frames) =>
        {
            var head = open.Json<OpenHead>();
            if (head.WebSocket)
            {
                await mux.SendJson(open.Stream, FrameKind.Head, new ResponseHead(101, []), CancellationToken.None);
                while (await TunnelMux.Next(frames, CancellationToken.None) is { Kind: FrameKind.WsMessage }) { }
                return;
            }
            while (await TunnelMux.Next(frames, CancellationToken.None) is { Kind: not FrameKind.End }) { }
            await mux.SendJson(open.Stream, FrameKind.Head, new ResponseHead(200, []), CancellationToken.None);
            await mux.Send(open.Stream, FrameKind.End, CancellationToken.None);
        });

        var client = _factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = r => r.Headers.Cookie = access;
        using var hmr = await client.ConnectAsync(new Uri($"wss://5173-{worker:N}.foreman.test/hmr"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await Get(App(worker) + "/", appCookie: access)).StatusCode);

        var removed = await _client.SendAsync(_factory.Request(HttpMethod.Delete, $"/api/workers/{worker}", ann));
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

        // The browser's WebSocket ends at once, not when the daemon notices.
        Assert.Null(await TunnelMux.ReceiveMessage(hmr, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token));
        Assert.Null(_factory.Services.GetRequiredService<Forwarding.Forwarding>().Tunnel(worker));

        // The app cookie is still signed, but no longer lets anyone in.
        var after = await Get(App(worker) + "/", appCookie: access);
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.StartsWith($"{ForemanApiFactory.Origin}/api/forward/open", after.Headers.Location!.ToString());
    }
}
