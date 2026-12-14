import test from 'node:test';
import assert from 'node:assert/strict';
import { etHour, isGithubAdminReportBackupWindowEt } from '../lib/time.mjs';

test('GitHub Admin-report backup window is 09–21 ET inclusive', () => {
  // 2026-12-14 is EST (UTC-5)
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T04:58:00.000Z'), false); // 23:58 ET prior evening
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T05:53:00.000Z'), false); // 00:53 ET midnight
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T12:00:00.000Z'), false); // 07:00 ET Cursor primary
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T13:30:00.000Z'), false); // 08:30 ET Windows backup hour still before GH window
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T14:00:00.000Z'), true); // 09:00 ET
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T15:00:00.000Z'), true); // 10:00 ET ≈ GH 15:00 UTC slot
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-14T20:00:00.000Z'), true); // 15:00 ET
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-15T02:00:00.000Z'), true); // 21:00 ET
  assert.equal(isGithubAdminReportBackupWindowEt('2026-12-15T03:00:00.000Z'), false); // 22:00 ET
});

test('etHour matches America/New_York clock', () => {
  assert.equal(etHour('2026-12-14T05:53:00.000Z'), 0);
  assert.equal(etHour('2026-12-14T12:11:00.000Z'), 7);
  assert.equal(etHour('2026-12-14T15:00:00.000Z'), 10);
});
