using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TwinCAT.Ams;

namespace Dahlke.TwinCAT.Ads.Tests;

/// <summary>
/// <c>AmsRouter:LoopbackIP</c> / <c>AmsRouter:LoopbackPort</c> name the loopback channel of the router
/// this process uses. In system-router mode that is another process's router (a gateway hosting the
/// embedded router on the same machine, or a router moved to a non-default port), so the service has to
/// point Beckhoff's process-wide client configuration at it before the pool opens a client. In embedded
/// mode without an <c>IConfiguration</c> the router itself has to open that channel.
/// </summary>
[Collection("AmsConfiguration")]
public class RouterLoopbackEndPointTests
{
    private static readonly TimeSpan RealTimeout = TimeSpan.FromSeconds(10);

    private static TwinCatAdsOptions Options(AmsRouterOptions router) => new()
    {
        Targets = new(StringComparer.OrdinalIgnoreCase)
        {
            ["real1"] = new PlcTargetOptions { Mode = ConnectionMode.Real, AmsNetId = "1.2.3.4.5.6" },
        },
        Router = router,
    };

    private static AdsRouterService Service(TwinCatAdsOptions options, AdsRouterReadySignal signal) =>
        new(Microsoft.Extensions.Options.Options.Create(options), configuration: null, NullLoggerFactory.Instance, signal, new FakeTimeProvider());

    [Fact]
    public async Task SystemRouter_LoopbackPort_PointsTheProcessAtThatRouter()
    {
        var before = AmsConfiguration.RouterLoopbackEndPoint;
        try
        {
            var signal = new AdsRouterReadySignal();
            var svc = Service(Options(new AmsRouterOptions { NetId = null, LoopbackPort = 48903 }), signal);

            await svc.StartAsync(CancellationToken.None);
            await signal.WaitAsync(CancellationToken.None).WaitAsync(RealTimeout);

            Assert.Equal(new IPEndPoint(IPAddress.Loopback, 48903), AmsConfiguration.RouterLoopbackEndPoint);
            await svc.StopAsync(CancellationToken.None);
        }
        finally
        {
            AmsConfiguration.RouterLoopbackEndPoint = before;
        }
    }

    [Fact]
    public async Task SystemRouter_LoopbackIp_PointsTheProcessAtThatAddress()
    {
        var before = AmsConfiguration.RouterLoopbackEndPoint;
        try
        {
            var signal = new AdsRouterReadySignal();
            var svc = Service(Options(new AmsRouterOptions { NetId = "", LoopbackIp = "127.0.0.2" }), signal);

            await svc.StartAsync(CancellationToken.None);
            await signal.WaitAsync(CancellationToken.None).WaitAsync(RealTimeout);

            // The port stays at Beckhoff's default when only the address is given.
            Assert.Equal(new IPEndPoint(IPAddress.Parse("127.0.0.2"), before.Port), AmsConfiguration.RouterLoopbackEndPoint);
            await svc.StopAsync(CancellationToken.None);
        }
        finally
        {
            AmsConfiguration.RouterLoopbackEndPoint = before;
        }
    }

    [Fact]
    public async Task SystemRouter_NoLoopbackSettings_LeavesBeckhoffsDefault()
    {
        var before = AmsConfiguration.RouterLoopbackEndPoint;
        try
        {
            var signal = new AdsRouterReadySignal();
            var svc = Service(Options(new AmsRouterOptions { NetId = null }), signal);

            await svc.StartAsync(CancellationToken.None);
            await signal.WaitAsync(CancellationToken.None).WaitAsync(RealTimeout);

            Assert.Equal(before, AmsConfiguration.RouterLoopbackEndPoint);
            await svc.StopAsync(CancellationToken.None);
        }
        finally
        {
            AmsConfiguration.RouterLoopbackEndPoint = before;
        }
    }

    [Fact]
    public void EmbeddedRouter_CodeFirst_LoopbackSettings_ReachTheRouter()
    {
        // No IConfiguration (Strategy B): Beckhoff's typed constructor knows nothing about the loopback,
        // so the service has to use the explicit one. Construction opens no socket; Start does.
        var svc = Service(Options(new AmsRouterOptions { NetId = "127.0.0.1.1.1", LoopbackIp = "127.0.0.2", LoopbackPort = 48903 }), new AdsRouterReadySignal());

        var router = svc.CreateRouter();

        Assert.Equal(48903, router.LoopbackPort);
        Assert.Equal(IPAddress.Parse("127.0.0.2"), router.Loopback);
    }
}
