# Controlled recovery ramp (proposal — not authorized)

**Status:** PROPOSED — awaiting owner approval. **Not enabled in production.**  
**Does not clear the current SAFETY_PAUSE.** Does not authorize SES dispatch.

Enforcement measurement is a **rolling 30-day** unique-email window (`OutreachPolicy.EnforcementWindowDays`). Lifetime rates remain visible only. Suppressions never expire with the window.

## When this path applies

After adverse events age out of the rolling window, rolling health may show **INSUFFICIENT_SAMPLE** (`contacted < MinSendsForRate` = 30) while campaign flags still show a deliverability pause. Full resume to normal automatic sending remains **blocked**.

Controlled recovery is a separate owner-authorized state: `ELIGIBLE_FOR_CONTROLLED_RECOVERY`. It is **never** entered automatically from `SAFETY_PAUSED`.

## Proposed ramp (for approval)

| Step | Daily SES cap | Minimum wait before next step | Monitoring |
|------|---------------|-------------------------------|------------|
| R0 | 0 (prep only) | — | Pause held; prep continues |
| R1 | 5 | 3 weekdays with sends | Bounce / complaint / unsub on rolling 30d |
| R2 | 10 | 3 weekdays with sends | Same |
| R3 | 20 | 3 weekdays with sends | Same |
| R4 | Return to configured DailyLimit (100 max) only after rolling sample ≥ 30 **and** all rates under stop thresholds | — | Normal fail-closed pause rules |

Configured DailyLimit stays **100**. Controlled recovery **caps effective dispatch** below that limit until R4.

## Stop conditions (immediate)

Any of the following restores full SAFETY_PAUSE (capacity 0) without waiting for owner:

- Rolling bounce ≥ 3%
- Rolling complaint ≥ 0.1%
- Rolling unsubscribe ≥ 2%
- Any new complaint event (existing complaint handling)
- SES provider / config failure

## Hard constraints (unchanged)

- Do not delete or age out suppressions.
- Do not resend unsubscribed / bounced / duplicate initial outreach.
- Do not send merely to dilute rates.
- Do not auto-transition from SAFETY_PAUSED to ACTIVE.
- Earliest potential recovery date in Admin is **not** authorization.

## Owner authorization required before enablement

Approve explicitly:

1. This ramp table (or a stricter revision).
2. Minimum wait of **3 sending weekdays** per step.
3. Stop conditions above.
4. That insufficient-sample recovery uses this ramp rather than full DailyLimit 100.

Until that approval is recorded, Admin may show controlled-recovery **eligibility** only; resume and ramp execution stay disabled.
