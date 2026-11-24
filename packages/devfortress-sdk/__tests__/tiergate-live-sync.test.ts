/**
 * FINDING-023: TierGate must re-sync from the SDK's own live license-check
 * result once a check has succeeded at least once, trust that cached tier
 * only within the existing grace-period staleness window on failure, and
 * fail closed to the deploy-time static tier once that window is exceeded.
 *
 * Coverage: live check overriding the static tier; the cached tier surviving
 * an outage within the grace period; fail-closed once the grace period is
 * exceeded; no regression to the existing degraded/grace-period bookkeeping
 * itself (that remains LicenseManager's own concern, covered separately in
 * license-manager.test.ts).
 */
import { DevFortressCore } from '../src/devfortress';

jest.mock('axios', () => {
  const inst = {
    post: jest.fn().mockResolvedValue({ data: { success: true } }),
    get: jest.fn().mockResolvedValue({ data: { blocked: false } }),
    patch: jest.fn().mockResolvedValue({ data: { success: true } }),
  };
  return {
    create: jest.fn(() => inst),
    __mockInstance: inst,
    isAxiosError: (e: unknown) =>
      e && typeof e === 'object' && 'isAxiosError' in e,
  };
});

const CHECK_INTERVAL_MS = 5_000;
const GRACE_PERIOD_MS = 10_000;

describe('TierGate live re-sync from LicenseManager', () => {
  const realFetch = globalThis.fetch;
  let fetchMock: jest.Mock;

  beforeEach(() => {
    jest.useFakeTimers();
    jest.spyOn(console, 'log').mockImplementation(() => {});
    jest.spyOn(console, 'warn').mockImplementation(() => {});
  });

  afterEach(() => {
    globalThis.fetch = realFetch;
    jest.useRealTimers();
    jest.restoreAllMocks();
  });

  function makeSdk() {
    return new DevFortressCore({
      apiKey: 'test-key',
      appId: 'test-app',
      endpoint: 'https://platform.example.com/api/events/ingest',
      tier: 'starter', // deploy-time static default
      license: {
        checkIntervalMs: CHECK_INTERVAL_MS,
        gracePeriodMs: GRACE_PERIOD_MS,
      },
      telemetry: { enabled: false },
    } as never);
  }

  it('upgrades TierGate from the static tier once a live check succeeds', async () => {
    fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'pro' }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const df = makeSdk();
    expect(df.getTierGate().getTier()).toBe('starter'); // not yet synced

    await jest.advanceTimersByTimeAsync(0); // flush the constructor's fire-and-forget init()

    expect(df.getTierGate().getTier()).toBe('pro');
    expect(df.getTierGate().canBlock()).toBe(true);

    df.destroy();
  });

  it('keeps trusting the cached live tier through an outage within the grace period', async () => {
    fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'team' }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const df = makeSdk();
    await jest.advanceTimersByTimeAsync(0);
    expect(df.getTierGate().getTier()).toBe('team');

    // Platform becomes unreachable — every subsequent check fails.
    fetchMock.mockRejectedValue(new Error('network error'));

    // One interval tick (5s) — well inside the 10s grace period.
    await jest.advanceTimersByTimeAsync(CHECK_INTERVAL_MS);

    expect(df.getLicenseManager()?.isDegraded()).toBe(false);
    expect(df.getTierGate().getTier()).toBe('team'); // still cached, still trusted

    df.destroy();
  });

  it('fails closed to the static tier once the grace period is exceeded', async () => {
    fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'enterprise' }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const df = makeSdk();
    await jest.advanceTimersByTimeAsync(0);
    expect(df.getTierGate().getTier()).toBe('enterprise');

    fetchMock.mockRejectedValue(new Error('network error'));

    // Advance well past the 10s grace period (3 interval ticks = 15s).
    await jest.advanceTimersByTimeAsync(CHECK_INTERVAL_MS * 3);

    expect(df.getLicenseManager()?.isDegraded()).toBe(true);
    // Fails closed to the deploy-time static tier, not stuck on the last-cached
    // elevated tier — this is the exact gap FINDING-023 reported.
    expect(df.getTierGate().getTier()).toBe('starter');
    expect(df.getTierGate().canBlock()).toBe(false);

    df.destroy();
  });

  it('downgrades immediately if a later live check reports a lower tier (no artificial stickiness)', async () => {
    fetchMock = jest
      .fn()
      .mockResolvedValueOnce({
        ok: true,
        status: 200,
        json: async () => ({ tier: 'enterprise' }),
      })
      .mockResolvedValue({
        ok: true,
        status: 200,
        json: async () => ({ tier: 'starter' }),
      });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const df = makeSdk();
    await jest.advanceTimersByTimeAsync(0);
    expect(df.getTierGate().getTier()).toBe('enterprise');

    await jest.advanceTimersByTimeAsync(CHECK_INTERVAL_MS);
    expect(df.getTierGate().getTier()).toBe('starter');

    df.destroy();
  });

  it('never calls updateTier when the resolved effective tier is unchanged (no-op path)', async () => {
    fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'starter' }),
    });
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const df = makeSdk();
    const spy = jest.spyOn(df.getTierGate(), 'updateTier');

    await jest.advanceTimersByTimeAsync(0);
    await jest.advanceTimersByTimeAsync(CHECK_INTERVAL_MS);

    // Static tier is already 'starter' and every check also reports 'starter' —
    // syncTierGateFromLicense should see no change and skip the update.
    expect(spy).not.toHaveBeenCalled();

    df.destroy();
  });
});
