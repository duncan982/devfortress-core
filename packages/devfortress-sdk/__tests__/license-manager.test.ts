/**
 * Tests for LicenseManager's `onLicenseStateChange` hook (FINDING-023).
 *
 * Coverage: fires on a successful check, on an explicit 402/403 rejection,
 * and on a transient failure; a throwing callback doesn't propagate out of
 * checkLicense().
 */
import { LicenseManager, type LicenseState } from '../src/license-manager';

function makeManager(
  fetchFn: jest.Mock,
  overrides: Partial<ConstructorParameters<typeof LicenseManager>[0]> = {}
) {
  return new LicenseManager({
    apiKey: 'test-key',
    endpoint: 'https://platform.example.com',
    debug: false,
    fetchFn: fetchFn as unknown as typeof fetch,
    ...overrides,
  });
}

describe('LicenseManager — onLicenseStateChange', () => {
  beforeEach(() => {
    jest.spyOn(console, 'log').mockImplementation(() => {});
    jest.spyOn(console, 'warn').mockImplementation(() => {});
  });

  afterEach(() => {
    jest.restoreAllMocks();
  });

  it('fires with the finalized state after a successful check', async () => {
    const fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'pro' }),
    });
    const onLicenseStateChange = jest.fn();
    const manager = makeManager(fetchMock, { onLicenseStateChange });

    await manager.checkLicense();

    expect(onLicenseStateChange).toHaveBeenCalledTimes(1);
    const state = onLicenseStateChange.mock.calls[0][0] as LicenseState;
    expect(state.valid).toBe(true);
    expect(state.tier).toBe('pro');
    expect(state.degraded).toBe(false);
  });

  it('fires with degraded:true and tier reset to starter on an explicit 402/403 rejection', async () => {
    const fetchMock = jest.fn().mockResolvedValue({
      ok: false,
      status: 403,
    });
    const onLicenseStateChange = jest.fn();
    const manager = makeManager(fetchMock, { onLicenseStateChange });

    await manager.checkLicense();

    const state = onLicenseStateChange.mock.calls[0][0] as LicenseState;
    expect(state.valid).toBe(false);
    expect(state.degraded).toBe(true);
    expect(state.tier).toBe('starter');
  });

  it('fires on a transient failure too (not degraded, within grace period)', async () => {
    const fetchMock = jest.fn().mockRejectedValue(new Error('network error'));
    const onLicenseStateChange = jest.fn();
    const manager = makeManager(fetchMock, {
      onLicenseStateChange,
      gracePeriodMs: 72 * 60 * 60 * 1000,
    });

    await manager.checkLicense();

    expect(onLicenseStateChange).toHaveBeenCalledTimes(1);
    const state = onLicenseStateChange.mock.calls[0][0] as LicenseState;
    expect(state.valid).toBe(false);
    expect(state.consecutiveFailures).toBe(1);
    // First-ever failure, well within a 72h grace period — not yet degraded.
    expect(state.degraded).toBe(false);
  });

  it('does not let a throwing callback escape checkLicense()', async () => {
    const fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'team' }),
    });
    const onLicenseStateChange = jest.fn(() => {
      throw new Error('subscriber bug');
    });
    const manager = makeManager(fetchMock, { onLicenseStateChange });

    await expect(manager.checkLicense()).resolves.toMatchObject({
      tier: 'team',
      valid: true,
    });
    expect(onLicenseStateChange).toHaveBeenCalledTimes(1);
  });

  it('works normally with no onLicenseStateChange configured', async () => {
    const fetchMock = jest.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ tier: 'starter' }),
    });
    const manager = makeManager(fetchMock);

    await expect(manager.checkLicense()).resolves.toMatchObject({
      tier: 'starter',
      valid: true,
    });
  });
});
