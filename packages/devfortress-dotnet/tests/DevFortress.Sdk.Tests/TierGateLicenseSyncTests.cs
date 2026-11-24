using DevFortress;
using Xunit;

namespace DevFortress.Sdk.Tests;

/// <summary>
/// FINDING-023: TierGate's effective tier must follow LicenseManager's live, server-confirmed
/// tier (upgrade or downgrade) once a check has succeeded within the grace-period staleness
/// window, and fail closed to the deploy-time static tier once license state goes degraded, or
/// before any check has ever succeeded. Covers TierGate.UpdateTier, LicenseManager's
/// onLicenseStateChange hook, and the TierGateLicenseSync glue, mirroring the Node SDK's
/// equivalent syncTierGateFromLicense coverage.
/// </summary>
public class TierGateLicenseSyncTests
{
    // 1. A live check succeeding overrides/upgrades the static tier.
    [Fact]
    public async Task LiveCheckSucceeding_UpgradesStaticTier()
    {
        var transport = new RecordingTransport().Respond(200, "{\"tier\":\"enterprise\"}");
        using var license = new LicenseManager("test-key", "https://example.test", transport: transport);
        var gate = new TierGate(SubscriptionTier.Starter); // deploy-time static tier

        var state = await license.CheckLicenseAsync();
        TierGateLicenseSync.Sync(gate, state, staticTier: SubscriptionTier.Starter);

        Assert.Equal(SubscriptionTier.Enterprise, gate.GetTier());
        Assert.True(gate.CanBlock()); // Enterprise capability, not Starter's
    }

    // 2. A transient failure within the staleness window still trusts the cached live tier —
    //    no premature fail-closed.
    [Fact]
    public async Task TransientFailureWithinGracePeriod_StillTrustsCachedLiveTier()
    {
        var transport = new RecordingTransport()
            .Respond(200, "{\"tier\":\"team\"}")
            .Respond(500, "{}");
        using var license = new LicenseManager("test-key", "https://example.test",
            gracePeriodMs: 72L * 60 * 60 * 1000, transport: transport);
        var gate = new TierGate(SubscriptionTier.Starter);

        var ok = await license.CheckLicenseAsync();
        TierGateLicenseSync.Sync(gate, ok, staticTier: SubscriptionTier.Starter);
        Assert.Equal(SubscriptionTier.Team, gate.GetTier());

        var failed = await license.CheckLicenseAsync();
        Assert.False(failed.Degraded); // grace period not yet exceeded
        TierGateLicenseSync.Sync(gate, failed, staticTier: SubscriptionTier.Starter);

        Assert.Equal(SubscriptionTier.Team, gate.GetTier()); // still trusted, no premature fail-closed
    }

    // 3. Failures persisting past the staleness/grace-period window fail closed to the static tier.
    [Fact]
    public async Task FailuresPastGracePeriod_FailClosedToStaticTier()
    {
        var transport = new RecordingTransport().Respond(200, "{\"tier\":\"team\"}");
        using var license = new LicenseManager("test-key", "https://example.test", gracePeriodMs: 0, transport: transport);
        var gate = new TierGate(SubscriptionTier.Starter);

        var ok = await license.CheckLicenseAsync();
        TierGateLicenseSync.Sync(gate, ok, staticTier: SubscriptionTier.Starter);
        Assert.Equal(SubscriptionTier.Team, gate.GetTier());

        transport.Respond(500, "{}"); // gracePeriodMs=0, so this one failure crosses the boundary immediately
        var failed = await license.CheckLicenseAsync();
        Assert.True(failed.Degraded);
        TierGateLicenseSync.Sync(gate, failed, staticTier: SubscriptionTier.Starter);

        Assert.Equal(SubscriptionTier.Starter, gate.GetTier()); // failed closed to the deploy-time static tier
        Assert.False(gate.CanBlock());
    }

    // 4. No regression to the pre-existing grace-period/degraded bookkeeping itself.
    [Fact]
    public async Task ConsecutiveFailureAndGracePeriodBookkeeping_UnaffectedByNewCallbackWiring()
    {
        var transport = new RecordingTransport().Respond(500, "{}").Respond(500, "{}");
        using var license = new LicenseManager("test-key", "https://example.test",
            gracePeriodMs: 72L * 60 * 60 * 1000, transport: transport,
            onLicenseStateChange: _ => { }); // wiring the new hook must not change existing bookkeeping

        var first = await license.CheckLicenseAsync();
        Assert.Equal(1, first.ConsecutiveFailures);
        Assert.False(first.Degraded); // still within the 72h grace period

        var second = await license.CheckLicenseAsync();
        Assert.Equal(2, second.ConsecutiveFailures);
        Assert.False(second.Degraded); // still within the 72h grace period
    }

    [Fact]
    public async Task OnLicenseStateChange_FiresAfterEveryResolutionAndNeverThrowsOut()
    {
        var transport = new RecordingTransport().Respond(200, "{\"tier\":\"pro\"}").Respond(402, "{}");
        var seen = new List<LicenseState>();
        using var license = new LicenseManager("test-key", "https://example.test", transport: transport,
            onLicenseStateChange: state =>
            {
                seen.Add(state);
                throw new InvalidOperationException("a throwing subscriber must not escape the check routine");
            });

        await license.CheckLicenseAsync();
        await license.CheckLicenseAsync();

        Assert.Equal(2, seen.Count);
        Assert.Equal("pro", seen[0].Tier);
        Assert.True(seen[1].Degraded); // 402 rejection
    }

    [Fact]
    public void NoSuccessfulCheckYet_UsesStaticTier()
    {
        var gate = new TierGate(SubscriptionTier.Pro);
        var neverChecked = new LicenseState(Valid: false, Tier: "starter", LastCheckedAt: 0, ConsecutiveFailures: 0, Degraded: false);

        TierGateLicenseSync.Sync(gate, neverChecked, staticTier: SubscriptionTier.Pro);

        Assert.Equal(SubscriptionTier.Pro, gate.GetTier());
    }

    [Fact]
    public void UpdateTier_PreservesInFlightUsageCounters()
    {
        var gate = new TierGate(SubscriptionTier.Starter);
        gate.RecordEvent();
        gate.RecordEvent();
        gate.RecordMonthlyEvent();

        gate.UpdateTier(SubscriptionTier.Enterprise);

        Assert.Equal(SubscriptionTier.Enterprise, gate.GetTier());
        var snap = gate.ToSnapshot();
        Assert.Equal(2, snap.DailyEventCount);
        Assert.Equal(1, snap.MonthlyEventCount);
    }

    [Fact]
    public void UpdateTier_SameTier_IsNoOp()
    {
        var gate = new TierGate(SubscriptionTier.Pro);
        var before = gate.GetCapabilities();

        gate.UpdateTier(SubscriptionTier.Pro);

        Assert.Same(before, gate.GetCapabilities()); // unchanged reference — a true no-op
    }
}
