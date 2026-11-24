namespace DevFortress;

/// <summary>
/// FINDING-023 fix: keeps a <see cref="TierGate"/>'s effective tier following the live,
/// server-confirmed tier reported by <see cref="LicenseManager"/>'s periodic license check,
/// instead of staying pinned forever to whatever deploy-time static tier a caller supplied at
/// SDK construction. Mirrors devfortress.ts's private <c>syncTierGateFromLicense</c> method.
/// </summary>
/// <remarks>
/// Node's reference implementation lives as a private method on <c>DevFortressCore</c>, the
/// class that owns both a <c>TierGate</c> and a <c>LicenseManager</c> instance together. This
/// .NET SDK is still pre-release (see README.md: "Event reporting client for DevFortress
/// (external mode)") and does not yet have an equivalent unifying "main" class — <see
/// cref="TierGate"/> and <see cref="LicenseManager"/> are each standalone, independently
/// constructed components, and (exactly like their Node counterparts, by design) neither file
/// imports the other. This static helper is the wiring point for whoever owns both instances —
/// today, the integrating application; later, a future unifying SDK class, if one is added —
/// to get the exact same fail-open/fail-closed behavior as every other language port:
/// <code>
/// var tierGate = new TierGate(staticTier);
/// using var licenseManager = new LicenseManager(apiKey, endpoint,
///     onLicenseStateChange: state => TierGateLicenseSync.Sync(tierGate, state, staticTier, logger));
/// </code>
/// OUT OF SCOPE (by design, not an oversight — see <see cref="TierGate.UpdateTier"/>'s own
/// remarks too): this never re-resolves the SDK's closed-loop mode (external/internal/hybrid)
/// and never re-provisions an internal/hybrid engine instance on a live tier change — those stay
/// fixed from construction. A tier upgrade that would newly need internal/hybrid mode won't get
/// it without a restart; that is FINDING-023's accepted limitation, not something this helper
/// also solves.
/// </remarks>
public static class TierGateLicenseSync
{
    /// <summary>
    /// Computes the effective tier for <paramref name="state"/> and, if it differs from
    /// <paramref name="gate"/>'s current tier, re-points <paramref name="gate"/> at it (via
    /// <see cref="TierGate.UpdateTier"/>) without touching its in-flight usage counters.
    /// </summary>
    /// <param name="gate">The tier gate to (maybe) update, in place.</param>
    /// <param name="state">
    /// The just-resolved license state — success, an explicit 402/403 rejection, or a transient
    /// failure. Typically supplied via <see cref="LicenseManager"/>'s <c>onLicenseStateChange</c>
    /// callback, which already isolates this call from ever throwing back into a fire-and-forget
    /// license check.
    /// </param>
    /// <param name="staticTier">
    /// The deploy-time static tier a caller supplied at SDK construction (defaults to the lowest
    /// tier when omitted) — the fail-closed fallback used whenever there is no live signal to
    /// trust yet, or the live signal itself says "degraded".
    /// </param>
    /// <param name="logger">Optional logger for an informational line when the tier actually changes.</param>
    /// <returns>The effective tier that now applies (whether or not <paramref name="gate"/> needed updating).</returns>
    public static SubscriptionTier Sync(TierGate gate, LicenseState state, SubscriptionTier staticTier, IDevFortressLogger? logger = null)
    {
        // - No successful check has EVER completed yet (LastCheckedAt == 0): there is no live
        //   signal yet to trust — use the deploy-time static tier.
        // - state.Degraded (the grace period expired since the last success, OR the platform
        //   explicitly rejected the license with 402/403): fail CLOSED to the static tier
        //   rather than keep granting an elevated cached tier indefinitely.
        // - Otherwise: a check has succeeded and state is not degraded — trust the
        //   live-validated tier, even if it's an upgrade OR a downgrade from the static value.
        SubscriptionTier effectiveTier = state.LastCheckedAt == 0 || state.Degraded
            ? staticTier
            : SubscriptionTierExtensions.ParseSubscriptionTier(state.Tier);

        SubscriptionTier currentTier = gate.GetTier();
        if (effectiveTier == currentTier)
        {
            return effectiveTier;
        }

        if (logger is not null)
        {
            try
            {
                logger.Log(
                    "info",
                    $"[DevFortress:TierGate] re-synced from license check: {currentTier.ToWireString()} -> {effectiveTier.ToWireString()}" +
                        (state.Degraded ? " (license state degraded — failing closed)" : ""),
                    new Dictionary<string, object?>());
            }
            catch
            {
                // A throwing logger must not propagate out of a tier re-sync either — same
                // fire-and-forget-safety contract as every other logging call site in this SDK.
            }
        }

        gate.UpdateTier(effectiveTier);
        return effectiveTier;
    }
}
