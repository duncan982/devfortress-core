package net.devfortress;

import org.junit.jupiter.api.Test;

import java.io.IOException;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertTrue;

/**
 * FINDING-023: TierGate must re-sync from the SDK's own live license-check
 * result once a check has succeeded at least once, trust that cached tier
 * only within the existing grace-period staleness window on failure, and
 * fail closed to the deploy-time static tier once that window is exceeded.
 * Mirrors {@code packages/devfortress-sdk/__tests__/tiergate-live-sync.test.ts}.
 *
 * <p>Wires {@link TierGate#syncFromLicense} as {@link LicenseManager}'s
 * {@code onLicenseStateChange} callback — the integration pattern a host
 * application uses in this Java port (see {@link TierGate#syncFromLicense}'s
 * own javadoc on why there is no single SDK "main class" that does this
 * wiring automatically here, unlike Node's {@code DevFortress}).
 */
class TierGateLicenseSyncTest {

    private static LicenseManager licenseManagerFor(
            RecordingTransport transport, TierGate gate, TierGate.SubscriptionTier staticTier, long gracePeriodMs) {
        return LicenseManager.builder("test-key", "https://platform.example")
                .transport(transport)
                .gracePeriodMs(gracePeriodMs)
                .onLicenseStateChange(state -> gate.syncFromLicense(
                        state.lastCheckedAt(), state.degraded(), state.tier().wireValue(), staticTier))
                .build();
    }

    /** Scenario 1: a live check succeeding overrides/upgrades the static tier. */
    @Test
    void liveCheckSucceedingUpgradesTheStaticTier() {
        TierGate gate = new TierGate(TierGate.SubscriptionTier.STARTER);
        RecordingTransport transport = new RecordingTransport().respond(200, "{\"tier\":\"enterprise\"}");

        try (LicenseManager license = licenseManagerFor(transport, gate, TierGate.SubscriptionTier.STARTER, 72L * 3_600_000)) {
            license.checkLicense();

            assertEquals(TierGate.SubscriptionTier.ENTERPRISE, gate.getTier(),
                    "a successful live check must upgrade TierGate from the deploy-time static tier");
            assertTrue(gate.canBlock(), "Enterprise capabilities must now be in effect");
        }
    }

    /**
     * Scenario 2: a transient failure within the staleness window (grace
     * period not yet exceeded) still trusts the cached live tier — no
     * premature fail-closed.
     */
    @Test
    void transientFailureWithinGracePeriodStillTrustsTheCachedLiveTier() {
        TierGate gate = new TierGate(TierGate.SubscriptionTier.STARTER);
        RecordingTransport transport = new RecordingTransport()
                .respond(200, "{\"tier\":\"team\"}")
                .fail(new IOException("platform unreachable"));

        // Large grace period: a single transient failure must not exceed it.
        try (LicenseManager license = licenseManagerFor(transport, gate, TierGate.SubscriptionTier.STARTER, 72L * 3_600_000)) {
            license.checkLicense(); // succeeds -> upgrades to TEAM
            assertEquals(TierGate.SubscriptionTier.TEAM, gate.getTier());

            license.checkLicense(); // transient failure, well within the grace period
            assertFalse(license.getLicenseState().degraded(), "must not degrade before the grace period elapses");
            assertEquals(TierGate.SubscriptionTier.TEAM, gate.getTier(),
                    "a transient failure within the staleness window must keep trusting the cached live tier");
        }
    }

    /** Scenario 3: failures persisting past the staleness/grace-period window fail closed to the static tier. */
    @Test
    void failuresPastTheGracePeriodFailClosedToTheStaticTier() {
        TierGate gate = new TierGate(TierGate.SubscriptionTier.STARTER);
        RecordingTransport transport = new RecordingTransport()
                .respond(200, "{\"tier\":\"enterprise\"}")
                .fail(new IOException("platform unreachable"));

        // Zero grace period: the very next failure immediately exceeds it.
        try (LicenseManager license = licenseManagerFor(transport, gate, TierGate.SubscriptionTier.STARTER, 0)) {
            license.checkLicense(); // succeeds -> upgrades to ENTERPRISE
            assertEquals(TierGate.SubscriptionTier.ENTERPRISE, gate.getTier());

            license.checkLicense(); // fails, grace period already exhausted
            assertTrue(license.getLicenseState().degraded());
            assertEquals(TierGate.SubscriptionTier.STARTER, gate.getTier(),
                    "once degraded, TierGate must fail closed to the deploy-time static tier");
            assertFalse(gate.canBlock());
        }
    }

    /**
     * Scenario 4: no regression to the pre-existing grace-period/degraded
     * bookkeeping itself — wiring {@code onLicenseStateChange} must not
     * change {@link LicenseManager}'s own degraded/grace-period behavior.
     * Mirrors {@code LicenseManagerTest}'s own coverage of this, run here
     * again specifically alongside the new callback wiring.
     */
    @Test
    void degradedBookkeepingItselfIsUnaffectedByTheNewCallback() {
        RecordingTransport transport = new RecordingTransport().fail(new IOException("platform unreachable"));
        try (LicenseManager license = LicenseManager.builder("test-key", "https://platform.example")
                .transport(transport).gracePeriodMs(0).build()) {
            LicenseManager.LicenseState state = license.checkLicense();

            assertFalse(state.valid());
            assertTrue(state.degraded());
            assertEquals(1, state.consecutiveFailures());
            assertTrue(state.degradationReason().contains("platform unreachable"));
            assertFalse(license.canPerformAction(LicenseManager.Action.BLOCK));
            assertTrue(license.canPerformAction(LicenseManager.Action.OBSERVE), "observe is always allowed, even degraded");
        }
    }

    /**
     * A throwing {@code onLicenseStateChange} listener must be caught and
     * logged, never propagate out of {@link LicenseManager#checkLicense} —
     * a fire-and-forget check's result must not depend on a well-behaved
     * subscriber.
     */
    @Test
    void throwingListenerIsCaughtAndNeverPropagatesOutOfCheckLicense() {
        RecordingTransport transport = new RecordingTransport().respond(200, "{\"tier\":\"pro\"}");
        try (LicenseManager license = LicenseManager.builder("test-key", "https://platform.example")
                .transport(transport)
                .onLicenseStateChange(state -> {
                    throw new RuntimeException("boom");
                })
                .build()) {
            LicenseManager.LicenseState state = license.checkLicense();

            assertTrue(state.valid());
            assertEquals(LicenseManager.Tier.PRO, state.tier());
        }
    }
}
