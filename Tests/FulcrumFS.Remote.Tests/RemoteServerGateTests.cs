using System.Net;
using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Singulink.Net.Http.Api;
using Singulink.Net.Http.Api.Service;

namespace FulcrumFS.Remote;

// The gate before the endpoints: that no endpoint is without it, the order of its checks, who the caller is before it has run, and what it logs of refusals.
[PrefixTestClass]
public sealed class RemoteServerGateTests
{
    // Every endpoint of the service with its right. An endpoint that is added has to be written here, with the right that it is meant to need. The last two
    // exist only in the tests (see RemoteTestHost).
    private static readonly string[] _endpoints =
    [
        "* /health: no key",
        "GET /version: no key",
        "GET /backups/{area}/test-read: backup-read",
        "GET /backups/{area}/test-write: backup-write",
    ];

    // --- Every endpoint is behind it ---

    [TestMethod]
    public async Task Endpoints_AreThoseOfTheList_WithTheirRights()
    {
        await using var host = await RemoteTestHost.StartAsync();

        host.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.Cast<RouteEndpoint>().Select(Describe).ShouldBe(_endpoints, ignoreOrder: true);

        static string Describe(RouteEndpoint endpoint)
        {
            string methods = string.Join(",", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]);
            var right = endpoint.Metadata.GetMetadata<RemoteServerRightMetadata>()?.Right;

            return $"{methods} /{endpoint.RoutePattern.RawText!.Trim('/')}: {(right is null ? "no key" : RemoteServerRightNames.GetName(right.Value))}";
        }
    }

    [TestMethod]
    public async Task AnEndpointOfARole_ThatIsNotBehindTheGate_StopsEveryRequest()
    {
        // The mapping of the service itself, once more below another path, with a role that maps one endpoint on what it gets and not on a group with the gate.
        await using var host = await RemoteTestHost.StartAsync(app => RemoteServerEndpointRouteBuilderExtensions.Map(app.MapGroup("/again"), roles => {
            BackupEndpoints.MapGroup(roles, RemoteServerRights.BackupRead).MapGet("/guarded", () => "in");
            roles.MapGet("/backups/{area}/forgotten", () => "in");
        }));

        foreach (string path in (string[])["/again/backups/group-a/forgotten", RemoteTestHost.ReadPath, "/health"])
        {
            var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await host.GetAsync(path, $"Bearer {host.Writer.Key}"));
            exception.Message.ShouldContain("/backups/{area}/forgotten' needs no access key.");
        }
    }

    [TestMethod]
    public async Task EndpointsOfARole_ThatAreBehindTheGate_AreMapped()
    {
        await using var host = await RemoteTestHost.StartAsync(app => RemoteServerEndpointRouteBuilderExtensions.Map(
            app.MapGroup("/again"), roles => BackupEndpoints.MapGroup(roles, RemoteServerRights.BackupRead).MapGet("/guarded", () => "in")));

        (await host.GetAsync("/again/backups/group-a/guarded")).Status.ShouldBe(401);
        (await host.GetAsync("/again/backups/group-a/guarded", $"Bearer {host.Reader.Key}")).Body.ShouldBe("in");
    }

    [TestMethod]
    public async Task Access_OutsideTheGate_IsAnError()
    {
        await using var host = await RemoteTestHost.StartAsync(app => app.MapGet("/test-access", (RemoteServerAccess access) => access.KeyId));

        (await host.GetAsync("/test-access", $"Bearer {host.Writer.Key}")).Status.ShouldBe(500);
        host.Logs.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Text.Contains("The endpoint is not one that needs a key."));
    }

    // --- What it checks ---

    [TestMethod]
    public async Task Area_IsCheckedBeforeTheRight()
    {
        // The key has neither. What it lacks elsewhere is nothing to tell its client.
        await using var host = await RemoteTestHost.StartAsync();
        (await host.GetAsync("/backups/group-b/test-write", $"Bearer {host.Reader.Key}")).Body.ShouldStartWith("[access-key-wrong-area]");
        (await host.GetAsync("/backups/no-such-area/test-write", $"Bearer {host.Reader.Key}")).Body.ShouldStartWith("[access-key-wrong-area]");
    }

    [TestMethod]
    [DataRow("a.b")]
    [DataRow("group-a.")]
    [DataRow("%C3%A9")]
    [DataRow("a23456789b123456789c123456789d123456789e123456789f123456789g12345")]
    public async Task ANameThatNoAreaCanHave_IsAnsweredAsAnAreaThatDoesNotExist(string name)
    {
        await using var host = await RemoteTestHost.StartAsync();
        var expected = await host.GetAsync("/backups/no-such-area/test-read", $"Bearer {host.Writer.Key}");
        expected.Status.ShouldBe(403);

        (await host.GetAsync($"/backups/{name}/test-read", $"Bearer {host.Writer.Key}")).ShouldBe(expected);
        (await host.GetAsync($"/backups/{name}/test-read")).Status.ShouldBe(401);
    }

    [TestMethod]
    public async Task UnexpectedErrors_AreLogged_AndTheClientGetsAReference()
    {
        await using var host = await RemoteTestHost.StartAsync(
            app => app.MapGet("/test-error", string () => throw new InvalidOperationException("what went wrong")));

        var response = await host.GetAsync("/test-error");
        response.Status.ShouldBe(500);
        response.Body.ShouldNotBeEmpty();
        response.Body.ShouldNotContain("what went wrong");
        host.Logs.Entries.ShouldContain(e => e.Level == LogLevel.Error && e.Text.Contains("what went wrong"));
    }

    // --- Who the caller is ---

    [TestMethod]
    public async Task UserId_IsKnownBeforeTheGate_AndForAKeyThatItRefuses()
    {
        await using var host = await RemoteTestHost.StartAsync(
            app => app.MapGet("/test-user", (Func<HttpContext, ValueTask<string>>)RemoteServerAccess.GetUserIdAsync));

        (await host.GetAsync("/test-user", $"Bearer {host.Reader.Key}")).ShouldBe(new RemoteTestResponse(200, "backups/group-a/reader-a", string.Empty));

        // The error of the gate.
        var refused = await host.GetAsync(RemoteTestHost.ReadPath);
        (await host.GetAsync("/test-user")).ShouldBe(refused);
        (await host.GetAsync("/test-user", $"Bearer {host.Reader.Id}.{host.Writer.Key.Split('.')[1]}")).ShouldBe(refused);
    }

    [TestMethod]
    public void UserId_IsFoundOnceForARequest_AndLetsNobodyThrough()
    {
        int checks = 0;
        var key = RemoteServerKey.Create("node1", "backup-write");
        var options = new RemoteServerOptions { Backups = new() };
        options.Backups.Areas["a"] = new() { Keys = { new() { Id = key.Id, SecretHash = key.SecretHash, Rights = { "backup-write" } } } };

        var keys = new RemoteServerKeys(Microsoft.Extensions.Options.Options.Create(options)) {
            MatchesSecret = (secret, hash) => {
                checks++;
                return RemoteKeySecret.Matches(secret, hash);
            },
        };

        var context = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton(keys).BuildServiceProvider() };
        context.Request.Headers.Authorization = $"Bearer {key.Key}";

        RemoteServerAccess.GetUserIdAsync(context).Result.ShouldBe("backups/a/node1");
        RemoteServerAccess.GetUserIdAsync(context).Result.ShouldBe("backups/a/node1");
        RemoteServerAuthentication.Get(context).Key!.Id.ShouldBe("node1");
        checks.ShouldBe(1);

        Should.Throw<InvalidOperationException>(() => RemoteServerAccess.Get(context));
    }

    [TestMethod]
    public async Task IdempotencyKeys_AreEachOfOneAccessKey_AndDoNotPassTheGate()
    {
        int runs = 0;

        await using var host = await RemoteTestHost.StartAsync(
            app => BackupEndpoints.MapGroup(app, RemoteServerRights.BackupWrite).MapPost("/test-post", () => $"run {Interlocked.Increment(ref runs)}"));

        (await PostAsync("group-a", host.Writer)).ShouldBe((200, "run 1"));
        (await PostAsync("group-a", host.Writer)).ShouldBe((200, "run 1"));

        // The same idempotency key, of others.
        (await PostAsync("group-a", null)).Status.ShouldBe(401);
        (await PostAsync("group-a", host.Reader)).Status.ShouldBe(403);
        (await PostAsync("group-a", host.WriterOfB)).Status.ShouldBe(403);
        (await PostAsync("group-b", host.WriterOfB)).ShouldBe((200, "run 2"));

        // Each was known, so none ran without the protection.
        host.Logs.Entries.ShouldNotContain(e => e.Category.Contains("IdempotencyKey") && e.Level >= LogLevel.Warning);

        async Task<(int Status, string Body)> PostAsync(string area, RemoteServerKey? key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/backups/{area}/test-post");
            request.Headers.TryAddWithoutValidation("Idempotency-Key", "\"one\"").ShouldBeTrue();
            request.Headers.Authorization = key is null ? null : new("Bearer", key.Key);
            using var response = await host.Client.SendAsync(request);

            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
    }

    // --- What it logs ---

    [TestMethod]
    public void Refusals_OfOneKind_AreLoggedOnceAMinute_WithTheirNumber()
    {
        var (counts, logs, time) = CreateCounts();
        var a = IPAddress.Parse("10.0.0.1");
        var b = IPAddress.Parse("10.0.0.2");

        counts.Add(a, RemoteKeyRefusal.Missing, null).ShouldBeTrue();

        for (int i = 0; i < 1000; i++)
            counts.Add(a, RemoteKeyRefusal.Missing, null).ShouldBeFalse();

        // Another address, another reason and another key are each another kind.
        counts.Add(b, RemoteKeyRefusal.Missing, null).ShouldBeTrue();
        counts.Add(a, RemoteKeyRefusal.WrongSecret, "node1").ShouldBeTrue();
        counts.Add(a, RemoteKeyRefusal.WrongSecret, "node2").ShouldBeTrue();
        logs.Entries.ShouldBeEmpty();

        time.Advance(TimeSpan.FromSeconds(59));
        counts.Add(a, RemoteKeyRefusal.Missing, null).ShouldBeFalse();
        logs.Entries.ShouldBeEmpty();

        // When the minute is over, and not with the next refusal.
        time.Advance(TimeSpan.FromSeconds(1));
        logs.Entries.ShouldHaveSingleItem().Text.ShouldStartWith(
            "Refused 1001 more requests from 10.0.0.1 within a minute of the one that was logged (Missing, key ID: not known).");

        // The next minute begins with the next refusal, and one without more of them has nothing to say.
        time.Advance(TimeSpan.FromHours(1));
        counts.Add(a, RemoteKeyRefusal.Missing, null).ShouldBeTrue();
        time.Advance(TimeSpan.FromMinutes(1));
        logs.Entries.Count.ShouldBe(1);

        counts.Add(a, RemoteKeyRefusal.Missing, null).ShouldBeTrue();
        counts.Add(a, RemoteKeyRefusal.Missing, null).ShouldBeFalse();
        time.Advance(TimeSpan.FromMinutes(1));
        logs.Entries.Count.ShouldBe(2);
    }

    [TestMethod]
    public void Refusals_OfManyAddresses_HaveOneNumber()
    {
        var (counts, logs, time) = CreateCounts();

        // Each has an allowance of its own: whoever knows no key, whoever knows the ID of one, which is no secret, and whoever has a valid key.
        AddMany(RemoteKeyRefusal.Missing, null).ShouldBe(RemoteRefusalCounts.MaxKinds);
        AddMany(RemoteKeyRefusal.UnknownId, null).ShouldBe(0);
        AddMany(RemoteKeyRefusal.WrongSecret, "node1").ShouldBe(RemoteRefusalCounts.MaxKindsWithKey);
        AddMany(RemoteKeyRefusal.WrongArea, "node1").ShouldBe(RemoteRefusalCounts.MaxKindsWithKey);
        AddMany(RemoteKeyRefusal.RightMissing, "node1").ShouldBe(0);

        time.Advance(TimeSpan.FromMinutes(1));

        logs.Entries.Select(e => e.Text.Split(',')[0]).ShouldBe(
        [
            "Refused 1975 more requests with a valid key within a minute", "Refused 975 more requests with the ID of a key and another secret within a minute",
            "Refused 1950 more requests without a key of the service within a minute",
        ]);

        int AddMany(RemoteKeyRefusal reason, string? keyId) => Enumerable.Range(0, 1000).Count(i => counts.Add(new IPAddress(i), reason, keyId));
    }

    [TestMethod]
    public async Task Refusals_OfEveryKind_AreLoggedOnce_AndCounted()
    {
        await using var host = await RemoteTestHost.StartAsync();

        for (int i = 0; i < 5; i++)
        {
            (await host.GetAsync(RemoteTestHost.ReadPath)).Status.ShouldBe(401);
            (await host.GetAsync(RemoteTestHost.ReadPath, $"Bearer {host.WriterOfB.Key}")).Status.ShouldBe(403);
            (await host.GetAsync(RemoteTestHost.WritePath, $"Bearer {host.Reader.Key}")).Status.ShouldBe(403);
        }

        host.Logs.Entries.Count(e => e.Category == typeof(RemoteServerGate).FullName).ShouldBe(3);

        // The service writes the counts when it stops.
        await host.App.StopAsync();
        var counts = host.Logs.Entries.Where(e => e.Category == typeof(RemoteServerGate).FullName).Skip(3).Select(e => e.Text).ToList();
        counts.Count.ShouldBe(3);
        counts.ShouldAllBe(t => t.StartsWith("Refused 4 more requests from "));
        counts.ShouldContain(t => t.Contains("(WrongArea, key ID: writer-b)"));
        counts.ShouldContain(t => t.Contains("(RightMissing, key ID: reader-a)"));
    }

    private static (RemoteRefusalCounts Counts, CapturedLogs Logs, ManualTimeProvider Time) CreateCounts()
    {
        var logs = new CapturedLogs();
        var time = new ManualTimeProvider();
        return (new RemoteRefusalCounts(time, new LoggerFactory([logs]).CreateLogger<RemoteServerGate>()), logs, time);
    }

    // With one timer, which runs once each time it is set.
    private sealed class ManualTimeProvider : TimeProvider, ITimer
    {
        private Action _callback = null!;
        private TimeSpan _now;
        private TimeSpan? _dueTime;

        public void Advance(TimeSpan time)
        {
            _now += time;

            if (_dueTime <= _now)
            {
                _dueTime = null;
                _callback();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = () => callback(state);
            Change(dueTime, period);

            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _dueTime = dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;
            return true;
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => default;
    }
}
