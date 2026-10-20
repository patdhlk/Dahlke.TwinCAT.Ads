using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Dahlke.TwinCAT.Ads.Tests;

/// <summary>
/// Unit tests for <see cref="TwinCatAdsOptionsValidator"/>.
/// All tests hit the validator directly — no hosting, no background services.
/// </summary>
public class TwinCatAdsOptionsValidatorTests
{
    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static readonly TwinCatAdsOptionsValidator Validator = new();

    private static ValidateOptionsResult Validate(TwinCatAdsOptions options) =>
        Validator.Validate(null, options);

    private static PlcTargetOptions ValidTarget(
        string amsNetId = "1.2.3.4.5.6",
        int port = 851,
        int timeoutMs = 5000,
        int symbolBrowseTimeoutMs = 30000) =>
        new()
        {
            AmsNetId = amsNetId,
            Port = port,
            TimeoutMs = timeoutMs,
            SymbolBrowseTimeoutMs = symbolBrowseTimeoutMs,
        };

    private static TwinCatAdsOptions ValidOptions(string? routerNetId = null) =>
        new()
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["plc1"] = ValidTarget(),
            },
            Router = new() { NetId = routerNetId },
        };

    // ------------------------------------------------------------------
    // Happy path
    // ------------------------------------------------------------------

    [Fact]
    public void Valid_Config_Passes()
    {
        var result = Validate(ValidOptions());
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Valid_Config_With_Router_NetId_Passes()
    {
        var result = Validate(ValidOptions(routerNetId: "192.168.0.1.1.1"));
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Null_Router_NetId_Passes()
    {
        // Null/empty router NetId means "use system router" — always legal.
        var result = Validate(ValidOptions(routerNetId: null));
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Empty_Router_NetId_Passes()
    {
        var result = Validate(ValidOptions(routerNetId: string.Empty));
        Assert.True(result.Succeeded);
    }

    // ------------------------------------------------------------------
    // Targets — empty
    // ------------------------------------------------------------------

    [Fact]
    public void Empty_Targets_Fails_With_Helpful_Message()
    {
        var options = ValidOptions();
        options.Targets.Clear();

        var result = Validate(options);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failures);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);

        var msg = failures[0];
        // Message should tell user what configuration key to set.
        Assert.Contains("PlcTargets", msg, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // Per-target: AmsNetId
    // ------------------------------------------------------------------

    [Fact]
    public void Target_NullAmsNetId_Fails_Naming_TargetId()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = new PlcTargetOptions { AmsNetId = null!, Port = 851, TimeoutMs = 5000 };

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
        Assert.Contains("AmsNetId", failures[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Target_EmptyAmsNetId_Fails_Naming_TargetId()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = new PlcTargetOptions { AmsNetId = "", Port = 851, TimeoutMs = 5000 };

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
    }

    [Fact]
    public void Target_WhitespaceAmsNetId_Fails_Naming_TargetId()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = new PlcTargetOptions { AmsNetId = "   ", Port = 851, TimeoutMs = 5000 };

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
    }

    [Fact]
    public void Target_InvalidAmsNetId_Fails_With_OffendingValue()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(amsNetId: "not.an.amsnetid");

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        // Message must contain the target id and the offending value.
        Assert.Contains("plc1", failures[0]);
        Assert.Contains("not.an.amsnetid", failures[0]);
    }

    // ------------------------------------------------------------------
    // Per-target: Port
    // ------------------------------------------------------------------

    [Fact]
    public void Target_PortZero_Fails_Naming_TargetId_And_Value()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(port: 0);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
        Assert.Contains("0", failures[0]);
    }

    [Fact]
    public void Target_NegativePort_Fails()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(port: -1);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
    }

    [Fact]
    public void Target_PortAbove65535_Fails_Naming_TargetId_And_Value()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(port: 65536);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
        Assert.Contains("65536", failures[0]);
    }

    [Fact]
    public void Target_Port65535_Passes()
    {
        // Base: plc1 with port 851. Change to max valid.
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(port: 65535);
        Assert.True(Validate(options).Succeeded);
    }

    [Fact]
    public void Target_Port1_Passes()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(port: 1);
        Assert.True(Validate(options).Succeeded);
    }

    // ------------------------------------------------------------------
    // Per-target: TimeoutMs
    // ------------------------------------------------------------------

    [Fact]
    public void Target_TimeoutMs_Zero_Fails_Naming_TargetId_And_Value()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(timeoutMs: 0);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
        Assert.Contains("0", failures[0]);
    }

    [Fact]
    public void Target_TimeoutMs_Negative_Fails()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(timeoutMs: -100);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
    }

    // ------------------------------------------------------------------
    // Per-target: SymbolBrowseTimeoutMs
    // ------------------------------------------------------------------

    // Was previously unvalidated AND unreachable: AdsClient.Timeout was never
    // wired to it, so Beckhoff's invisible 5000 ms default made a bad value
    // inert. Task 12 makes both true at once — reachable and now validated at
    // startup, matching the standard this validator already applies elsewhere
    // (e.g. raw-channel seed entries).

    [Fact]
    public void Target_SymbolBrowseTimeoutMs_Zero_Fails_Naming_TargetId_And_Value()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(symbolBrowseTimeoutMs: 0);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
        Assert.Contains("0", failures[0]);
    }

    [Fact]
    public void Target_SymbolBrowseTimeoutMs_Negative_Fails()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(symbolBrowseTimeoutMs: -5);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("plc1", failures[0]);
    }

    [Fact]
    public void Target_SymbolBrowseTimeoutMs_Positive_Passes()
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(symbolBrowseTimeoutMs: 30000);

        var result = Validate(options);

        Assert.True(result.Succeeded);
    }

    // ------------------------------------------------------------------
    // Multiple violations — all reported
    // ------------------------------------------------------------------

    [Fact]
    public void Multiple_Violations_All_Reported_In_Single_Result()
    {
        var options = new TwinCatAdsOptions
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                // target1: bad AmsNetId
                ["target1"] = new PlcTargetOptions { AmsNetId = "bad-id", Port = 851, TimeoutMs = 5000 },
                // target2: bad port and bad timeout
                ["target2"] = new PlcTargetOptions { AmsNetId = "1.2.3.4.5.6", Port = 0, TimeoutMs = -1 },
            },
            Router = new() { NetId = "also-bad-router-id" },
        };

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();

        // At minimum: bad AmsNetId for target1, bad port for target2,
        // bad timeout for target2, bad Router.NetId = 4 failures.
        Assert.True(failures.Count >= 4,
            $"Expected ≥4 failures but got {failures.Count}: {string.Join("; ", failures)}");
    }

    [Fact]
    public void Multiple_Targets_Single_Bad_Reports_Correct_TargetId()
    {
        var options = new TwinCatAdsOptions
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["good"]  = ValidTarget(),
                ["bad"]   = ValidTarget(amsNetId: "not-valid"),
            },
        };

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("bad", failures[0]);
        Assert.DoesNotContain("good", failures[0]);
    }

    // ------------------------------------------------------------------
    // Per-target: Simulated mode relaxes AmsNetId
    // ------------------------------------------------------------------

    [Fact]
    public void Simulated_Target_Without_AmsNetId_Passes()
    {
        // A simulated target talks to an in-memory store, not AMS/ADS, so it
        // needs no AMS Net ID. The validator must skip the AmsNetId checks.
        var options = new TwinCatAdsOptions
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["sim1"] = new PlcTargetOptions { Mode = ConnectionMode.Simulated },
            },
        };

        Assert.True(Validate(options).Succeeded);
    }

    [Fact]
    public void Simulated_Target_StillValidates_Port_And_Timeout()
    {
        // Port/TimeoutMs checks still apply to simulated targets.
        var options = new TwinCatAdsOptions
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["sim1"] = new PlcTargetOptions
                {
                    Mode = ConnectionMode.Simulated,
                    Port = 0,
                    TimeoutMs = -1,
                },
            },
        };

        var result = Validate(options);
        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        // Port and TimeoutMs failures — but NOT an AmsNetId failure.
        Assert.Equal(2, failures.Count);
        Assert.DoesNotContain(failures, f => f.Contains("AmsNetId", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Real_Target_Without_AmsNetId_Still_Fails()
    {
        // The default Mode is Real; a real target without an AMS Net ID is still invalid.
        var options = new TwinCatAdsOptions
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["real1"] = new PlcTargetOptions { Mode = ConnectionMode.Real },
            },
        };

        var result = Validate(options);
        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("AmsNetId", failures[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Mixed_RealValid_And_SimulatedWithoutNetId_Passes()
    {
        var options = new TwinCatAdsOptions
        {
            Targets = new(StringComparer.OrdinalIgnoreCase)
            {
                ["real1"] = ValidTarget(),
                ["sim1"]  = new PlcTargetOptions { Mode = ConnectionMode.Simulated },
            },
        };

        Assert.True(Validate(options).Succeeded);
    }

    // ------------------------------------------------------------------
    // Router.NetId
    // ------------------------------------------------------------------

    [Fact]
    public void Router_InvalidNetId_Fails_With_OffendingValue()
    {
        var options = ValidOptions(routerNetId: "totally.invalid");

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("totally.invalid", failures[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void Router_LoopbackPort_OutOfRange_Fails(int port)
    {
        var options = ValidOptions();
        options.Router.LoopbackPort = port;

        var result = Validate(options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("AmsRouter:LoopbackPort") && f.Contains(port.ToString()));
    }

    [Fact]
    public void Router_LoopbackIp_NotAnAddress_Fails()
    {
        var options = ValidOptions();
        options.Router.LoopbackIp = "localhost";

        var result = Validate(options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("AmsRouter:LoopbackIP") && f.Contains("localhost"));
    }

    [Fact]
    public void Router_LoopbackSettings_Valid_Pass_InBothModes()
    {
        foreach (var netId in new[] { null, "127.0.0.1.1.1" })
        {
            var options = ValidOptions(netId);
            options.Router.LoopbackIp = "127.0.0.1";
            options.Router.LoopbackPort = 48903;

            Assert.True(Validate(options).Succeeded);
        }
    }

    [Fact]
    public void Router_ValidNetId_Passes()
    {
        var result = Validate(ValidOptions(routerNetId: "10.0.0.1.1.1"));
        Assert.True(result.Succeeded);
    }

    // ------------------------------------------------------------------
    // Diagnostics.SymbolDump.MaxDepth
    // ------------------------------------------------------------------

    [Fact]
    public void SymbolDump_NegativeMaxDepth_Fails()
    {
        var options = ValidOptions();
        options.Diagnostics.SymbolDump.MaxDepth = -1;

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failures = result.Failures!.ToList();
        Assert.Single(failures);
        Assert.Contains("-1", failures[0]);
    }

    [Fact]
    public void SymbolDump_ZeroMaxDepth_Passes()
    {
        var options = ValidOptions();
        options.Diagnostics.SymbolDump.MaxDepth = 0;

        var result = Validate(options);

        Assert.True(result.Succeeded);
    }

    // ------------------------------------------------------------------
    // Integration-style: ValidateOnStart wiring
    // ------------------------------------------------------------------

    [Fact]
    public void ValidateOnStart_AddTwinCatAds_InvalidConfig_ThrowsOptionsValidationException()
    {
        // Arrange: empty config → no PlcTargets → validation must fail.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddTwinCatAds(config);
        using var sp = services.BuildServiceProvider();

        // Resolving .Value always invokes IValidateOptions — this is the standard
        // way to prove validation is wired up without requiring a hosted app.
        var options = sp.GetRequiredService<IOptions<TwinCatAdsOptions>>();
        Assert.Throws<OptionsValidationException>(() => _ = options.Value);
    }

    [Fact]
    public void ValidateOnStart_AddTwinCatAdsSimulation_InvalidConfig_ThrowsOptionsValidationException()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddTwinCatAdsSimulation(config);
        using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<TwinCatAdsOptions>>();
        Assert.Throws<OptionsValidationException>(() => _ = options.Value);
    }

    [Fact]
    public void ValidateOnStart_AddTwinCatAds_ValidConfig_DoesNotThrow()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PlcTargets:plc1:AmsNetId"]  = "1.2.3.4.5.6",
                ["PlcTargets:plc1:Port"]      = "851",
                ["PlcTargets:plc1:TimeoutMs"] = "5000",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddTwinCatAds(config);
        using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<IOptions<TwinCatAdsOptions>>();
        var value = options.Value; // Should not throw.
        Assert.Single(value.Targets);
    }

    [Fact]
    public async Task ValidateOnStart_InvalidConfig_ThrowsDuringHostStart()
    {
        using var host = new HostBuilder()
            .ConfigureServices(services =>
                services.AddTwinCatAds(new ConfigurationBuilder().Build()))
            .Build();

        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    // ------------------------------------------------------------------
    // 0.6.0: laundering declarations now fail
    // ------------------------------------------------------------------

    /// <summary>
    /// An out-of-range octet in a target's Net ID FAILS the host rather than being
    /// laundered onto a different device.
    /// </summary>
    /// <remarks>
    /// <b>This is the 0.6.0 behaviour change.</b> Until 0.6.0 this key was validated
    /// with <c>AmsNetId.TryParse</c>, which returns <see langword="true"/> for
    /// <c>999.1.1.1.1.1</c> and yields <c>0.1.1.1.1.1</c> — so the host booted and
    /// talked to a device nobody wrote down, and <c>256</c>, <c>300</c> and
    /// <c>999</c> all reached the same one. A target's Net ID is a DECLARATION whose
    /// typo has no correct reading, so it is now held to the same strict rule as a
    /// route and a raw-channel seed. Without this test the tightening could silently
    /// revert to the laundering spelling.
    /// </remarks>
    [Theory]
    [InlineData("999.1.1.1.1.1")]
    [InlineData("256.1.1.1.1.1")]
    [InlineData("1.2.3.4.5.256")]
    [InlineData("1.2.3.4.5")]
    [InlineData(" 1.2.3.4.5.6")]
    public void Target_LaunderableAmsNetId_FailsAtStartup(string amsNetId)
    {
        var options = ValidOptions();
        options.Targets["plc1"] = ValidTarget(amsNetId: amsNetId);

        var result = Validate(options);

        Assert.False(result.Succeeded);
        var failure = Assert.Single(result.Failures!);
        Assert.Contains("PlcTargets:plc1:AmsNetId", failure);
        Assert.Contains(amsNetId, failure);

        // The "remove the key" remedy is AmsRouter:NetId's alone — a target has no
        // such escape hatch, and wiring the remedy into every site would be wrong.
        Assert.DoesNotContain("system router", failure);
    }

    /// <summary>
    /// The same 0.6.0 tightening for <c>AmsRouter:NetId</c>: an out-of-range octet
    /// fails the host rather than starting the embedded router under a laundered
    /// address, where every route it serves would be reachable only by accident.
    /// </summary>
    [Theory]
    [InlineData("999.1.1.1.1.1")]
    [InlineData("256.1.1.1.1.1")]
    [InlineData("1.2.3.4.5.256")]
    [InlineData("1.2.3.4.5")]
    [InlineData(" 1.2.3.4.5.6")]
    public void Router_LaunderableNetId_FailsAtStartup(string netId)
    {
        var result = Validate(ValidOptions(routerNetId: netId));

        Assert.False(result.Succeeded);
        var failure = Assert.Single(result.Failures!);
        Assert.Contains("AmsRouter:NetId", failure);
        Assert.Contains(netId, failure);
    }

    /// <summary>
    /// Removing <c>AmsRouter:NetId</c> is a legitimate fix unique to that key — it
    /// falls back to the system router — so the failure says so rather than only
    /// naming the bad value. It rides on the SAME failure, because an operator
    /// counting failures should count misconfigurations, not sentences.
    /// </summary>
    [Fact]
    public void Router_InvalidNetId_SaysRemovingTheKeyIsAFix()
    {
        var result = Validate(ValidOptions(routerNetId: "999.1.1.1.1.1"));

        var failure = Assert.Single(result.Failures!);
        Assert.Contains("system router", failure);
    }
}
