using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Switchboard.Storage;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Tests;

public sealed class ServerStartupTests
{
    [Fact]
    public async Task The_store_is_ready_before_the_server_takes_requests()
    {
        // A slow schema setup (a cold disk, a busy machine) widens the window in which requests could reach the store
        // before its tables exist. The delay outlasts the rest of host startup, so without the ordering in
        // EngineHost.StartAsync these requests would always arrive first.
        using var app = new SwitchboardApp();
        using var store = new SqliteMessageStore(Path.Combine(app.Root, "data", "messages.db"));
        using var slow = app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddSingleton(SlowStart.Wrap(store, TimeSpan.FromSeconds(2)))));
        var client = slow.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/metrics")).StatusCode);
    }

    /// <summary>Forwards every call to a real store, but takes longer to initialise it.</summary>
    public class SlowStart : DispatchProxy
    {
        private IMessageStore _inner = null!;
        private TimeSpan _delay;

        public static IMessageStore Wrap(IMessageStore inner, TimeSpan delay)
        {
            var proxy = Create<IMessageStore, SlowStart>();
            var slow = (SlowStart)(object)proxy;
            slow._inner = inner;
            slow._delay = delay;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IMessageStore.InitializeAsync))
                return InitializeAsync((CancellationToken)args![0]!);
            try
            {
                return method.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Throw(ex.InnerException);
                throw;
            }
        }

        private async Task InitializeAsync(CancellationToken ct)
        {
            await Task.Delay(_delay, ct);
            await _inner.InitializeAsync(ct);
        }
    }
}
