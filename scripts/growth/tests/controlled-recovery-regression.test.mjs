import test from 'node:test';
import assert from 'node:assert/strict';
import { composeGrowthReport, isDeliverabilitySafetyPaused } from '../lib/compose-report.mjs';
import { validateGrowthReportConsistency } from '../lib/report-consistency.mjs';
import { aggregateSkipReasons } from '../lib/acq-skip-reasons.mjs';

function makeSnapshotWithGa4AuditStart() {
  return {
    reportDateEt: '2026-12-11',
    ga4DataThrough: '2026-12-10',
    windows: {
      '7d': {
        start: '2026-12-04',
        end: '2026-12-10',
        ga4ExplicitEvents: {
          audit_started: 1,
          audit_completed: 1,
          signup_completed: 0,
          checkout_started: 0
        },
        ga4: {
          rows: [
            { eventName: 'audit_started', eventCount: 1, pagePath: '/audit' },
            { eventName: 'audit_completed', eventCount: 1, pagePath: '/audit' },
            { eventName: 'session_start', eventCount: 12, pagePath: '/audit' }
          ]
        },
        stripe: { paidCustomers: 0, revenueUsd: 0 }
      },
      '30d': {
        start: '2026-11-11',
        end: '2026-12-10',
        ga4ExplicitEvents: {
          audit_started: 4,
          audit_completed: 4,
          signup_completed: 0,
          checkout_started: 0
        },
        ga4: {
          rows: [
            { eventName: 'audit_started', eventCount: 4, pagePath: '/audit' },
            { eventName: 'audit_completed', eventCount: 4, pagePath: '/audit' },
            { eventName: 'session_start', eventCount: 40, pagePath: '/audit' }
          ]
        },
        stripe: { paidCustomers: 0, revenueUsd: 0 }
      }
    }
  };
}

test('CONTROLLED_RECOVERY reports active recovery (not SAFETY_PAUSED), rolling vs lifetime stats, and reconciled counters', () => {
  const report = composeGrowthReport({
    snapshot: makeSnapshotWithGa4AuditStart(),
    health: { ok: true, checks: [] },
    generatedAt: '2026-12-11T06:30:00.000Z',
    distribution: {
      campaign: 'COOK-001',
      automaticSending: true,
      sendingMode: 'automatic',
      automaticPauseReason: null,
      controlledRecoveryActive: true,
      controlledRecoveryStep: 1,
      controlledRecoveryDailyCap: 2,
      effectiveDailyCapacity: 2,
      dailyLimit: 100,
      dailyRemaining: 0,
      sentToday: 2,
      sesAcceptedThisRun: 0,
      crmSummaryOk: true,
      deliveryTelemetryAvailable: true,
      deliveryTracking: 'TRACKED',
      outreachFunnel: { drafted: 130, approved: 0, sent: 60, delivered: 25, clicked: 2, converted: 0 },
      messageCounters: {
        uniqueContactedRecipients: 51,
        contactedProspectRows: 60,
        initialOutreachMessages: 51,
        followUpMessages: 68,
        totalSesAcceptedMessages: 119,
        indexedSesMessageRecords: 89,
        confirmedDeliveryEvents: 43,
        uniqueDeliveredRecipients: 20,
        deliveredProspectRows: 25
      },
      deliverability: {
        rolling30d: '2 contacted; unsub 0 (n/a); bounce 0 (n/a); complaint 0 (n/a); status=CONTROLLED_RECOVERY',
        lifetimeHistorical: '51 contacted; unsub 5 (9.80%); bounce 1 (1.96%); complaint 0',
        bounceRate: 'n/a (INSUFFICIENT_SAMPLE)',
        complaintRate: 'n/a (INSUFFICIENT_SAMPLE)',
        unsubscribeRate: 'n/a (INSUFFICIENT_SAMPLE)',
        dailyLimit: 100,
        effectiveDailyCapacity: 2,
        nextRampDecision: 'CONTROLLED_RECOVERY step 1 — effective max 2/day (configured ceiling 100)'
      },
      activations: '0 COOK-001 CRM audit_started (site-wide 7d GA4 audit_starts: 0)',
      checkoutStarts: '0 COOK-001 CRM checkout_started (site-wide 7d GA4: 0)'
    }
  });

  // Must report CONTROLLED_RECOVERY, never SAFETY_PAUSED!
  assert.match(report.text, /CONTROLLED_RECOVERY \(step 1, max 2\/day/);
  assert.doesNotMatch(report.text, /AUTOMATIC ACQUISITION: SAFETY_PAUSED/);
  assert.doesNotMatch(report.subject, /Safety paused/);
  assert.match(report.html, /CONTROLLED_RECOVERY \(STEP 1\)/);

  // Rolling 30d vs lifetime historical & reconciled counters all rendered.
  assert.match(report.text, /Rolling 30d \(enforcement\):/);
  assert.match(report.text, /Lifetime \(historical only\):/);
  assert.match(report.text, /UNIQUE CONTACTED RECIPIENTS: 51/);
  assert.match(report.text, /INITIAL OUTREACH MESSAGES: 51/);
  assert.match(report.text, /FOLLOW-UP MESSAGES: 68/);
  assert.match(report.text, /TOTAL SES-ACCEPTED MESSAGES: 119/);
  assert.match(report.text, /CONFIRMED DELIVERY EVENTS: 43/);
  assert.match(report.text, /UNIQUE DELIVERED RECIPIENTS: 20/);

  // Section 7: GA4 7d scoreboard (1 audit_started) MUST reconcile site-wide 7d GA4 audit_starts in acquisition section!
  assert.match(report.text, /0 COOK-001 CRM audit_started \(site-wide 7d GA4 audit_starts: 1\)/);
  assert.doesNotMatch(report.text, /site-wide 7d GA4 audit_starts:\s*0\b/);

  const check = validateGrowthReportConsistency({
    decision: report.decision,
    subject: report.subject,
    dist: report.distribution
  });
  assert.equal(check.ok, true, `Consistency check failed: ${check.errors.join('; ')}`);
});

test('DAILY LIMIT REACHED is not treated as a deliverability safety pause', () => {
  assert.equal(isDeliverabilitySafetyPaused({ automaticPauseReason: 'DAILY LIMIT REACHED' }), false);
  assert.equal(isDeliverabilitySafetyPaused({ automaticPauseReason: 'RECOVERY_DAILY_CAP_REACHED' }), false);
  assert.equal(
    isDeliverabilitySafetyPaused({ automaticPauseReason: 'DELIVERABILITY SAFETY PAUSE — bounce_rate' }),
    true
  );
  const skips = aggregateSkipReasons(['recovery_daily_cap_reached']);
  assert.equal(skips.DAILY_LIMIT_REACHED, 1);
  assert.equal(skips.SAFETY_PAUSED || 0, 0);
});

test('report consistency catches site-wide 7d GA4 audit_starts: 0 mismatch when scoreboard has 1', () => {
  const check = validateGrowthReportConsistency({
    decision: 'sample',
    subject: 'sample',
    dist: {
      _siteWideAuditStarts7d: 1,
      activations: '0 COOK-001 CRM audit_started (site-wide 7d GA4 audit_starts: 0)',
      cohort: { emailsSent: 0 },
      sesAcceptedThisRun: 0
    }
  });
  assert.equal(check.ok, false);
  assert.ok(check.errors.some((e) => e.includes('site-wide GA4 audit starts 0')));
});
