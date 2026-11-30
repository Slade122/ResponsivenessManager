# Windows responsiveness: observation, investigation, action and proof

## Product objective

Help people understand and improve overall Windows responsiveness without needing
performance-engineering knowledge. Games are one workload, not the product boundary.
Desktop interaction, browsers, creative tools, development, loading, multitasking,
audio/video and networked applications all belong in scope.

The product observes behavior, learns what is normal in context, surfaces unusual
findings, explains plausible contributors, guides or automates safe interventions,
then measures the outcome. It must remain useful when the application, hardware,
driver or failure mode has never been seen before.

No tool can guarantee that every future responsiveness problem will be detected,
attributed or fixed. The architectural requirement is that unknown problems remain
observable and investigable instead of disappearing because a rule is missing.

## Principles

- Do not build a catalog of a thousand problem-specific rules.
- Do not turn the Discord Clips example into a dedicated product feature.
- Separate measured symptoms, unusual behavior, candidate explanations and proven outcomes.
- Learn expected behavior from the machine and application, with explicit baseline quality.
- Detection must not depend on knowing an executable's name.
- A high counter is not automatically bad; a changed counter is not automatically causal.
- Do not assume all slowdowns are CPU/GPU-bound or that every application presents frames.
- Use native instrumentation and label its limits. UI message response is not end-to-end
  input latency; GPU allocation accounting is not physical residency.
- Surface unsupported paths, trace loss, counter anomalies and incomplete coverage.
- Automate collection, context, comparison and supported safe actions, not speculative tuning.
- Require informed approval for changes; preserve original state and a safe recovery path.
- Keep monitoring local, bounded, low overhead and subordinate to the workload.

## Current product gap and delivery priority

Measurement integrity is necessary but is not the product outcome. The app must
turn a supported slowdown into a useful, safe next step and show what happened
afterward. More context fields and isolated collector fixtures alone do not meet
that goal.

Prioritize evidence-linked interventions and actual workload outcome evaluation
over adding further instrumentation for its own sake. Do not replace missing
attribution with a speculative fix. A capability must earn its offer from the
incident, require consent, verify its effective state, retain recovery and preserve
negative/inconclusive outcomes. Broad real-application effectiveness is still open.

### System-stall incidents and trigger attribution

App-subject incidents could not see machine-wide driver stalls. `SystemStallDetector`
now flags seconds where one driver interrupt routine ran ≥1 ms (and ≥3× the recent
median) or interrupts took ≥25% of the busiest core (and ≥2× median), producing a
subject-less `System` incident. The kernel session also records process starts and
DxgKrnl GPU device/context creation (LongHaul keyword, events 27/30 only) with event
timestamps, so `SystemStallInvestigation` names the driver, the longest routine's time
and the nearest preceding GPU creation or launch within 10 s. `StallAssociations`
persists debounced trigger episodes and how often each was followed by a ≥1 ms
interrupt, compared with that driver's chance rate in any 10 s window; it reports
repeats as association, never cause. The headline also reports busiest-core interrupt
share, and incidents where nothing stood out fold behind one toggle.

### Reporting calibration: practical impact before more investigation

The next priority was sensitivity, not another collector or automatic tuning.
The old robust-score / 50%-relative rule could promote submillisecond UI changes
into saved slowdowns. Shared `SignalThresholds` now applies absolute impact floors
as well as relative change, robust score, original process/source/focus context
and persistence. These are conservative reporting policies, **not measured human
perceptibility limits** or proof that rejected observations are harmless.

Response floors are UI response at least 8 ms with at least a 5 ms increase,
mean Present interval +2 ms, slowest-1% mean +8 ms, reported latency +5 ms and timer
wake delay +2 ms. Each also needs at least 50% relative change. Rolling frame
findings require ten consecutive eligible observations spanning at least ten
seconds, rather than three overlapping summaries. Other deviations need three
observations spanning two seconds. Missing context and gaps reset persistence.
Pending deviations do not move their own reference before persistence is assessed;
after detection normal bounded adaptation resumes. Unanswered native UI checks
remain a separate baseline-free warning.

Activity floors are CPU +2 percentage points, busiest thread +10 points, working
set +128 MiB, hard faults +5/s, hard-fault wait +2 ms/sample, disk response +1 ms,
disk transfers +1 MiB/sample, network transfers +2 Mb/sample and interrupt activity
+5 points. ETW transfer totals require 0.95-1.05-second samples and are labeled
per sample instead of claiming normalized rates. Existing paired resource-contrast
requirements remain: activity alone is not contention, network volume is not
peer delay, and temperature/commit contrasts are not a diagnosis of throttling
or paging.

Detection, incident investigation, fresh comparison baselines and passive rechecks
use the same response policy. Completed comparisons use smaller explicit practical
outcome floors: 2 ms UI, 1 ms mean frame, 4 ms slow-frame and 2 ms reported latency,
plus 15% for medians / 20% for tails. Consistency, source/coverage, workload-drift
and tradeoff checks remain. Old small incidents are preserved and labeled below
the current reporting floor; they cannot authorize tuning. User-reported slowdowns
remain user reports, not dismissed experiences.

Individual hitch counting in both Responsiveness Manager and FrameOverlay now
requires an interval above 20 ms, twice the rolling median and 8 ms above it.
This replaces the prior median-times-two / median-plus-four rule that could call
6-17 ms intervals hitches when the Present median was submillisecond. Raw FPS,
worst intervals and slowest-frame measurements remain available. The 8 ms detailed
event-window selection remains observational and is explicitly labeled non-alert:
normal pacing/waits are included; duration alone does not establish a slowdown.

Read-only evaluation of the 27 current saved response deviations found **15 below
the new magnitude floors**: 13/15 UI changes, the 1.00 -> 1.68 ms timer change and
one of two legacy median-frame changes. The two larger UI changes, all eight
slow-frame changes and the reported-latency change still meet magnitude policy.
This is a magnitude audit, not a proven false-positive rate or a retrospective
claim that legacy three-observation incidents satisfy the new persistence policy.

Five retained real recordings (120, 54, 75, 61 and 40 observations) emitted no
response finding when replayed through the context-gated current detector. Their
short/context-changing histories do not establish detection recall. Among bounded
retained distinct event windows in the four recordings with event evidence, old
versus new hitch eligibility was 345 -> 7, 442 -> 10, 368 -> 34 and 229 -> 24.
These captures retain only a bounded set of worst windows per sample, **not the
complete frame stream**. All 64 audited original incident/recording files were
SHA-256 unchanged. No workload, game setting, affinity or priority was modified.
Audit output is retained as session artifact `threshold-actual-audit.txt`.

Calibration regressions cover actual small-UI magnitudes, every channel's
absolute/relative floors, substantial response changes, preserved unanswered
checks, overlapping-window suppression, elapsed-time persistence with the minimum
warmup, historical evidence handling and small comparison differences that must
not become Helped/Worse. The release includes the previously developed
memory/network process-lead routing, but no new real memory/network process lead
or beneficial intervention is claimed.

Final validation: 431 selected companion regressions and the full overlay Go
suite passed. Release built with zero warnings/errors. Both x64 apps were
restarted; native UI verified the calibrated policy, all 15 historical below-floor
labels, kernel tracing with zero lost events and the connected overlay. Recording
was off, no comparison was active, and the overlay's prior visibility was restored.

This improves reporting policy; it does not close the real-intervention
acceptance gap below.

### Actual-use acceptance failure, October 25

Read-only evaluation of the 32 retained real incidents at approximately 19:30 found
30 without an activity lead and two with sampled associations, not causal diagnoses.
The captured applications included the running game, Task Manager, Explorer,
Terminal and the overlay. One game incident associated Defender hard faults,
ripgrep reads and System reads with slower observations. This does not establish
that any of those processes caused a user-perceived slowdown.

A follow-up evaluation of the live, bounded 32-incident history found **zero
eligible background-priority offers, zero saved setting outcomes and zero saved
wait/scheduler investigations**. Thus the new action had not delivered any useful
intervention for the actual retained workload. Passing its fixtures is not product
acceptance. Automatic incidents are deviations from learned counters, not confirmed
user-perceived problems; their count must not be reported as problems solved.

A separate 15-second passive DXGI check of the actual game retained 2,371 intervals,
with a 0.8708 ms median and one observed swap chain. It did not support the
hypothesis that mixing multiple swap chains explained that sample's small median.
No collector change was made from that rejected hypothesis. These are Present-start
intervals, not displayed frames or input latency. This was observation only:
no game priority, affinity, settings or workload were changed.

The next acceptance milestone is a real application incident carried through a
supported explanation and, where justified, an approved intervention with actual
workload outcome and tradeoff measurements. Until then the product remains an
observer/investigation prototype, not a demonstrated responsiveness improver.
More capabilities, collector metadata or isolated benchmarks must not be counted
as closing this acceptance gap.

### Actual-game evidence correction: cadence versus intermittent stalls

The first follow-through uses the real retained game captures, not an owned dummy
workload. Those captures showed a concrete interpretation defect: the rolling
Present-interval median could switch between roughly 0.8 and 6 ms while average
cadence barely changed. A distribution's median changing modes is not by itself
evidence of slower overall cadence. Conversely, stable average FPS can conceal
large regressions in the slowest frames.

New captures retain the exact interval count, mean Present interval and mean of the
slowest 1% of intervals from the same ten-second distribution. Detection and both
guided comparison paths use explicitly distinct mean and slow-tail sources.
The original median remains available as raw evidence; legacy data retains its
original source/semantics. An old median finding cannot authorize a new mean-based
baseline. Invalid new pacing evidence never falls back to a plausible old median.
Frame outcome regression checks now include slow-tail timing, and loss of that
coverage or an ETW-loss change prevents a clean success verdict.

Original captures are also more useful when reopened: their paired reference/flagged
observations show actual average and slow-tail timings. A median-only shift is
labeled a distribution change rather than a confirmed slowdown or a reason to tune
another process. Where average cadence is similar but slow frames worsen, the
overview calls out intermittent frame pacing rather than low average FPS.
Main-window UI wait/scheduler controls are not promoted as the next investigation
for frame-only incidents: that UI thread is not established as the rendering thread.
The controls remain in technical evidence. No original incident was rewritten.

Actual evidence:

- A frozen snapshot of all 32 real incidents contained 17 frame incidents, 16 with
  enough paired reference/flagged timing coverage. Eight were median-only shifts,
  seven had slow-tail regression without an average-cadence regression above the
  practical floor, and one had an average-cadence regression. These are descriptive
  timing categories, not verified user-perceived problems or causal diagnoses.
- At 19:32:38, average interval was 6.30 -> 6.31 ms and slow-tail interval
  18.09 -> 17.71 ms: the old median alert alone did not establish degradation.
  At 19:22:58, average interval was 5.92 -> 5.91 ms but slow-tail interval
  16.87 -> 42.44 ms: the actual lead is intermittent pacing, not average FPS.
- A separate 120-second passive observation of the unchanged actual running game
  fed old and new detectors the same exact Present timestamps and foreground
  context. The old median detector emitted one flagged sample; the mean and
  slow-tail detectors emitted none. ETW loss was zero. This is an actual-workload
  detection comparison, not an FPS gain or a confirmed false-positive-rate study.
- Replaying each short saved incident into an empty baseline did not reproduce
  its original finding: preceding baseline history was not retained. That attempt
  is not counted as successful recall validation; comparisons above instead use
  the original saved symptom and its compatible reference/flagged observations.
- Native UI verification opened the two original incidents above, checked their
  new explanations and exact values, closed the dialogs, and hash-verified both
  original files unchanged. No synthetic incident was injected.
- Final targeted validation passed 244 cases covering pacing, baseline behavior,
  investigations, recording, both comparison coordinators, legacy context and
  action safety. Release built with zero warnings/errors. The installed companion
  was verified responsive, ordinary Kernel/Present sessions remained active, and
  no temporary audit/scheduler trace remained. A subsequent actual capture retained
  40 new pacing-evidence samples, verifying the installed persistence path.

This makes the actual evidence less misleading and distinguishes two different
problems worth investigating. It does **not** establish the cause of the remaining
slow-frame regressions, apply a fix to the game, or satisfy real-app improvement
acceptance. That remains the next product requirement.

### Cross-resource incident guidance and outcome guardrails

Incidents now contrast CPU, memory, storage, GPU, network activity,
scheduling/interrupts and thermals against the same eligible reference/slower
response windows. Audio is explicitly unsupported, not silently passed. Reference
selection still requires compatible process lifetime, response source, focus,
window context, sampling interval and no diagnostic overlap. Each resource channel
requires at least four readings and 80% paired coverage, consistent adverse change
in at least 75% of slower observations, and contrast against reference
counterexamples. Bounded percentages use percentage-point floors and temperature
uses an absolute floor; other activity/timing channels retain relative floors.
A falling reported CPU performance limit is checked in the opposite direction.

Only available, finite, valid readings participate. Target GPU busy timing requires
the selected process lifetime and overlay PID to match, but the overlay does not
certify GPU queue/device/process lifetime; this limitation remains visible.
Per-process kernel I/O requires tracing with no reported loss. Saved transfer and
hard-fault duration totals are not interval-normalized rates: these new assessments
compare only 0.95-1.05-second windows and label them per sample. Legacy recordings
and their raw values are not rewritten. Unverified peer RTT/loss, physical GPU
residency, thermal throttling causes and audio deadlines cannot become diagnoses.

Each supported association gives a resource-appropriate inspection or consented
comparison next step, not an automatic change. Resource-only evidence cannot
authorize background priority or an app-change comparison without compatible
responsiveness evidence. At most two strongest
associations appear in the overview; all eight resource families, their selected
channel, coverage and limitations remain in a collapsed evidence section. An
unchanged selected channel does not rule out another channel in that family.

Both existing guided comparison paths now retain memory commit, target disk request
latency and PID-matched reported CPU/GPU busy time as secondary channels. Losing
previous coverage or changing the disk ETW-loss state makes a result inconclusive.
A primary response gain cannot conceal an increase in these indicators. Resource
cost alone is labeled a tradeoff, not proof that the app became slower; actual
response regression remains distinct. Background task completion time, peer-network
delay, power and audio remain unmeasured.

Read-only evaluation of the actual retained 31-incident history:

| Resource | Associated change | No contrasting change | Insufficient coverage | Unsupported |
| --- | ---: | ---: | ---: | ---: |
| CPU | 1 | 17 | 13 | 0 |
| Memory | 0 | 18 | 13 | 0 |
| Storage | 0 | 4 | 27 | 0 |
| GPU | 1 | 8 | 22 | 0 |
| Network activity | 0 | 18 | 13 | 0 |
| Scheduling/interrupts | 0 | 18 | 13 | 0 |
| Thermals | 0 | 18 | 13 | 0 |
| Audio | 0 | 0 | 0 | 31 |

The actual game incident at 19:37:55 had reported GPU busy time of
3.55 -> 5.52 ms, elevated in 11/13 slower versus 0/25 reference observations.
This supports inspecting rendering work, not blaming a CPU background process or
claiming GPU contention. An overlay incident at 18:37:37 had machine CPU activity
33.09 -> 97.06%, elevated in 18/18 slower versus 7/18 reference observations.
Neither association establishes cause.

Final focused validation passed 279 cases. Release built with zero warnings/errors
and was installed and verified responsive. Native UI opened those two original
incidents, verified their exact resource values, one prominent association each,
all eight coverage rows, unsupported audio and missing game-storage coverage.
Both original files remained hash-unchanged. Ordinary Kernel/Present sessions
continued; no audit/scheduler session remained.

This broadens useful investigation and prevents falsely clean comparison verdicts.
It is not an actual application performance gain or a completed causal/intervention
loop. No user workload setting was changed. Storage coverage, verified workload-peer
network delay, GPU dependency ownership, audio outcomes and an approved real-app
intervention with demonstrated benefit remain product gaps.

### Cross-resource app changes carried through measured outcomes

The existing guided task coordinator now accepts evidence-linked app-change plans
for CPU, memory, storage, GPU, network activity, scheduling/interrupts and thermals.
This closes the previous routing gap: a resource association can reach the
measurement engine without inventing a competing process or requiring the
affected app itself to be paused. Legacy different-process comparisons retain
their original restrictions. Audio remains unsupported because no audio response
outcome is collected.

Every plan comes from the incident's canonical resource channel and compatible
responsiveness finding, never parsed display text. Thirty fresh unchanged
observations must reproduce both the slowdown and the adverse resource contrast.
Only then is the user asked to record the original state and make one identifiable
safe, reversible app-level change. The app does not make or verify that third-party
change. After explicit confirmation, ten seconds of settling precede thirty
response observations. Helped/worse/inconclusive requires actual response
measurement, adequate same-channel resource contrast and the existing secondary
tradeoff checks; a falling resource counter alone is not success. CPU performance
limit recovery uses the opposite direction. Missing readings never become zero.

Guidance excludes terminating workloads, interrupting saves, disabling security
or services, pagefile/cleaner changes, device policies, router/firewall changes,
voltage/firmware changes and thermal-protection changes. Original-state restoration
or resuming optional work remains the user's responsibility, including after
interruption/restart. Version-two durable records distinguish same-subject
resource trials from version-one competing-task trials. Remembered outcomes match
the resource family as well as existing executable/configuration/response context.
The original storage and history bounds remain unchanged.

The Improvements page now exposes the selected app's saved cross-resource result,
saved timestamp, all eight coverage states and resource-specific measurement
buttons. Saved evidence is explicitly not a current diagnosis. Automatic native
dependency checks pause while either comparison is collecting or awaiting its
change, preventing the once-per-minute probe from systematically contaminating
longer measurements. Passive event logging continues; already completed checks
remain reportable. Completion/cancellation restores automatic checking.

Actual evidence and installed acceptance:

- Read-only evaluation of the frozen 32 incidents found one eligible GPU path;
  the CPU association lacked compatible foreground context and was rejected.
  The current 29 incidents additionally supported a scheduling/interrupt path.
  Original incident files were hash-unchanged. Other resource paths were exercised
  by isolated logic cases, not presented as actual-app improvement evidence.
- Native UI showed all eight resource states and the actual original GPU
  association, 3.55 -> 5.52 ms. Its baseline request was safely refused because the
  original reported response channel was no longer available. Historical
  eligibility does not guarantee a live comparable measurement.
- The original scheduling incident, 12.78 -> 24.85% busiest-core interrupt activity,
  successfully started a version-two live baseline for the unchanged original
  game. It collected all 30 observations and stopped with: "The affected app is no
  longer showing the original response slowdown. No task change is recommended."
  The native comparison was closed without a reported change or any after
  samples. Both original inspected incident files remained hash-unchanged.
- Targeted validation passed 333 cases, including native collector checks,
  seven-resource outcomes, persistence/recovery, legacy comparisons and diagnostic
  isolation. Release built with zero warnings/errors and the installed companion
  remained responsive with routine tracing active.
- Separate 30-second recording-off observations measured 5.7796% of one core
  before and 8.1740% afterward, or 0.1806% and 0.2554% machine CPU on 32 logical
  CPUs; private bytes were 420,175,872 and 351,330,304. These were noninterleaved,
  different-condition windows, not a causal overhead or memory-improvement study.

This delivers guarded outcome paths across seven resource families and a real
case where fresh measurements correctly withheld an unnecessary change. It does
not demonstrate a beneficial intervention. No user app control, priority,
affinity or workload was changed; no performance gain is claimed. Exact blocking
dependencies, GPU fences, workload-peer network delay, audio deadlines, broader
actual-app coverage and a justified approved intervention with measured benefit
remain open product work.

### Automatic current-state follow-through across resources

Saved resource associations are now rechecked automatically while the original app
is monitored, rather than requiring the user to open a historical incident and
start a trial just to discover that it recovered. Each resource family uses its
own most recent supported incident and exact response/resource channels; a newer
scheduling incident no longer hides an earlier GPU lead. The current result takes
precedence in the main UI, with saved context collapsed and clearly historical.

A bounded 45-observation/45-second passive window must supply 30 compatible
foreground response observations. Process lifetime, selected app, original source,
UI window context, unanswered checks, sampling cadence, event loss, diagnostics
and discontinuities are guarded. Resource persistence additionally needs at least
24 valid readings and an available latest reading. Existing response and
resource-specific adverse-change floors, including reversed CPU performance-limit
direction, are reused. Frame distributions remain overlapping observations, not
30 independent trials. No new probe or setting change is started.

The result distinguishes a still-present response/resource association, an original
slowdown no longer reproduced, a still-slow response whose resource association
no longer holds, collecting, unavailable, no supported lead and unsupported audio.
Only a currently persistent association gets the prominent route to its original
evidence and existing consented measurement workflow. This does not bypass that
workflow's fresh baseline or consent. Missing storage coverage and the original
channel-specific limitations remain visible; absent leads are never called
healthy. Guided comparisons take precedence, clearing passive recheck history so
their before/after changes cannot become a competing passive outcome.

Actual unchanged-game evaluation, not synthetic improvement evidence:

- A 61-sample installed recording at 22:11:06-22:12:06 supported the original GPU
  association in its final clean window: reported response baseline 17.74 ms versus
  current median 38.96 ms; GPU busy reference 3.55 ms versus current 6.34 ms.
  Simultaneously, the original scheduling slow-tail response was no longer
  reproduced: baseline 20.73 ms versus current 19.70 ms. The app distinguished the
  two automatically without starting a task comparison.
- A separate final 40-sample recording at 22:16:40-22:17:19 changed the conclusion
  without any app control being changed: reported response still exceeded its old
  baseline at 26.93 ms, but GPU busy was about 4.54-4.55 ms, below the original
  adverse-change floor. The app withheld GPU tuning and directed investigation
  toward another dependency. Scheduling's current response was 16.60 ms and still
  did not reproduce its original slowdown.
- Read-only production-code replay independently reproduced both actual sets of
  results. All 28 current original incident hashes were unchanged; native checks
  also verified the inspected original incidents and task-comparison store
  unchanged. Owned recordings were archived, hash-verified and removed from the
  user's recordings folder. No fake incident, modified workload or claimed
  performance gain was used.
- The focused regression selection passed 268 cases across automatic checks,
  seven-resource comparisons, existing guided paths, source/window compatibility,
  loss, freshness, diagnostics and legacy frame evidence. Actual recordings cover
  GPU and scheduling leads; other family paths are logic-tested, not demonstrated
  real-world repairs. Final Release built with zero warnings/errors and was
  installed and verified responsive with routine tracing active, recording off and
  no task comparison started. A separate 30-second recording-off observation
  measured 8.0201% of one core, 0.2506% machine CPU and 324,333,568 private bytes.
  Diagnostics may overlap that window; this is observer-cost characterization,
  not a controlled overhead comparison or a memory/performance optimization claim.

This removes a manual investigation step and automatically retires unsupported
current recommendations. It is not a causal diagnosis or a beneficial intervention.
The actual task/scene can change even within one app lifetime. Exact dependency
ownership, workload-peer network delay, audio deadlines and an approved real-app
intervention with demonstrated benefit remain open.

## User-facing workflow

### Pre-incident event logging and automatic results

The routine kernel session now includes context switches and ready-thread events.
A bounded in-memory ring retains up to 30 seconds/32,768 scheduler and I/O intervals
for at most 64 verified threads. Thread identity includes the original process
creation time and native thread creation time, not a bare PID/TID. Delayed
thread-lifecycle events cannot erase a newer verified lifetime. Unpaired,
out-of-order or missing edges remain incomplete, not invented running/wait time.
The ring has a hard count limit; 30 seconds is a maximum, not guaranteed coverage.

WM_NULL probes retain their actual monotonic start/end. DXGI intervals are mapped
to the original adjacent Present timestamps and accepted only when both were
submitted by the same verified thread. This distinguishes the submitting thread
from a main UI thread or arbitrary busy worker. Kernel and DXGI sessions and native
probes use the same QPC clock; no wall-clock approximation aligns their intervals.
Completed windows allow two seconds for kernel event delivery, then intersect the
already collected scheduler and same-thread disk/hard-fault events. At least 95%
known scheduler-state coverage and zero reported kernel loss are required for a
result. A timeout is not an exact response duration.

Each sample retains the eight longest eligible windows and at most 256 scheduler
intervals in total plus 16 I/O intervals per window. Lost coverage, overflowing
windows, ring eviction and omitted windows are disclosed. Raw filenames, network
payloads, stacks, lock names and an unbounded ETL archive are not collected.
Existing recording, incident prehistory/following capture, serialization, reopening
and export carry these windows without rewriting legacy captures. A 400-process,
41-sample fixture with maximum historical frame/event budgets still fits the
unchanged 4 MB incident limit.

The existing investigator now derives a concrete thread-state breakdown:
running, runnable-but-not-scheduled, non-runnable and same-thread I/O overlap.
I/O intersections are unioned, not double-counted. Results distinguish measured
CPU scheduling delay from an app thread running or waiting; none identifies an
unobserved competing owner or authorizes a settings change. Original incident
activity leads remain inspectable, but no longer masquerade as the automatic
event result. Old captures explicitly say their event history was not recorded.

The Improvements page also analyzes its bounded recent event history automatically,
without waiting for a baseline alert or requiring a manual trace. It shows the
longest covered measured window, breakdown and evidence-linked next step. This is
an observation, not a claim that every long interval was a user-perceived slowdown.
Incident investigation runs the same analysis against the saved frozen context.
Technical UI shows only the 12 longest saved windows; export retains the remainder.

Actual unchanged-game acceptance:

- A 54-sample passive recording retained 414 measured windows, 405 covered, with
  zero kernel loss. The longest-window budget omitted 2,849 other observations;
  this is deliberately not exhaustive capture.
- Production analysis of that exact recording found a 40.69 ms Present interval:
  39.97 ms non-runnable, 0.72 ms running and 0.0059 ms runnable-not-scheduled,
  on the original game's submitting thread 11536. No retained same-thread I/O
  explained those waits. This supports investigating rendering synchronization,
  timers, GPU dependencies or intentional pacing rather than offering an unrelated
  CPU-priority change. It does not establish which wait owner or setting caused it.
- Native UI subsequently showed a different actual 43.63 ms interval with
  42.78 ms waiting, 0.84 ms running and 0.01 ms queued for CPU. No fixture incident
  was inserted; no game priority, affinity or graphics setting changed.
- Owned native-window checks separately verified that real sleeping and CPU-working
  WM_NULL handlers produce different scheduler breakdowns. Those checks validate
  instrumentation only, not actual-application improvement. An initial 32-interval
  per-window budget proved inadequate for the native CPU-working check; the final
  shared 256-interval sample budget captures it while preserving explicit truncation.

Observed application cost, separate 30-second windows on the same 32-logical-CPU
machine: before logging, 2.24% of one core; final installed event capture plus live
analysis, recording off, 5.15% of one core (0.161% machine CPU), 325,799,936 private
bytes. An intermediate recording-enabled window measured 8.59% of one core.
These are actual process CPU/memory measurements, not an interleaved controlled
overhead experiment or a game-performance comparison; workload conditions may
differ. Logging adds work and is not presented as a performance optimization.

GPU dependency/fence ownership, actual network-request delay, audio deadlines and
arbitrary lock ownership remain uncollected. The concrete result now narrows the
measured delay category; it is not a demonstrated fix or a complete root-cause
diagnosis of the game. Further automation must pursue these remaining dependencies
from evidence rather than convert non-runnable time into a guessed GPU bottleneck.

Final focused validation passed 318 cases, including the owned native state check,
existing live loopback attribution and driver-interrupt collection. Installed
Release built with zero warnings/errors. Final native UI verified an actual
38.08 ms game interval (36.95 waiting, 1.12 running, 0.01 queued), then reopened an
original legacy incident and verified its explicit missing-event-history status.
The original file's hash was unchanged. Routine Kernel/Present sessions remained
active, with no audit/scheduler helper session left running. The passive test
recording and analysis outputs are preserved as session evidence, not injected
into live incident history.

### Automatic wake-context and dependency follow-through

Waiting windows now trigger a bounded, read-only native dependency check without
requiring an alert or a manual inspection. The exact original process/thread
creation times are verified before and after WCT; neither a main-window thread nor
a busy worker substitutes for the measured thread. Checks share the existing native
gate, have a three-second caller budget and run at most once per minute. Their
diagnostic interval and washout remain excluded from outcome inference. The latest
check remains reportable for one minute, with its temporal distance from the measured
window and explicit labeling when it inspected a different original thread.

ReadyThread records now retain the execution context at wake time. Kernel headers
can omit the executing thread, so the collector uses the preceding context switch
on that same processor when needed. This is execution context, not proof of the
signaller, blocking-object owner or DPC/interrupt cause. Native thread/process
lifetimes must predate the wake event before the app names the context. Tracking
prioritizes the selected application's UI/Present roots, then at most eight measured
wakers, then other visible apps. Wakers are selected by their overlap with actual
response windows; longer idle waits outside those windows cannot crowd them out.
An owned native signal-worker fixture caught and verified this correction.

The existing 256-interval sample budget is shared between measured threads and
followed workers. At most eight wake contexts and two worker dependencies are retained
per sample, with at most 64 intervals per dependency. Missing state coverage and
omitted wake contexts are explicit. A tiny waking edge cannot replace the whole
window's explanation. Recognized current WCT dependencies name only a lifetime-
verified directly adjacent owner, not an arbitrary downstream thread; wait cycles,
unsupported waits, changed lifetimes and access failures remain distinct. No process
priority, affinity or other workload setting changes automatically.

Actual unchanged-game follow-through, October 25:

- A passive 75-sample recording retained 440 Present windows, 327 complete, with
  zero reported kernel loss; the bounded longest-window selection omitted 3,598
  other measured windows. Production parsing accepted every recorded sample.
- The longest covered Present interval was 42.20 ms on original thread 11536:
  41.60 ms non-runnable, 0.60 ms running and 0.01 ms runnable-not-scheduled.
  Its verified wake context was the same game's thread 3120. During that wait,
  thread 3120 spent 36.57 ms non-runnable, 4.83 ms running and 0.20 ms queued.
  There were 58 complete dominant worker follow-through windows in this recording.
  This narrows investigation beyond the submitting thread; it does not prove which
  synchronization object, GPU fence, timer or pacing policy caused the wait.
- The automatic original-thread WCT completed but resolved no supported dependency
  or owner. That limitation is displayed rather than turned into a tuning offer.
  Native UI subsequently verified a different 27.85 ms actual interval, its 26.83 ms
  wait, thread 3120's 7.01 ms running/19.66 ms waiting/0.16 ms ready breakdown and the
  automatically retained unsupported-dependency result. No fixture incident was
  inserted and no game priority, affinity or graphics settings were changed.
- Owned native tests separately verified the actual signalling worker and its
  preceding scheduler states, and an original-thread mutex WCT with a verified
  owner. These are instrumentation checks, not actual application improvements.
  The combined 400-process/41-sample fixture, including wake metadata, maximum
  shared interval budgets and dependency checks, serialized to 4,068,834 bytes
  under the unchanged 4 MB incident limit.

Actual observer measurements in separate, non-interleaved 30-second windows:
before this follow-through, recording off, 5.47% of one core (0.171% machine CPU),
459,304,960 private bytes; with passive recording, 6.30% of one core (0.197% machine);
final installed build, recording off, 8.96% of one core (0.280% machine),
322,445,312 private bytes. These changing workload/UI conditions do not isolate
incremental overhead or establish a memory improvement. Added collection costs
work; no game-performance gain or observer optimization is claimed.

The regression selection passed 292 cases including live network/interrupt,
scheduler, diagnostic exclusion, resource investigation and comparison paths.
A final display/legacy/persistence selection passed 54 cases; Release built with
zero warnings/errors. The remaining acceptance gap is still the actual underlying
dependency and an approved, measured beneficial intervention, not more counter
summaries. GPU/fence ownership, network-request dependencies and audio deadlines
remain unsupported.

### Passive observation

While running, learn per-application response and resource behavior. Show useful
observations during baseline learning, but do not invent a normal baseline.
Users do not select counters, start recordings or diagnose processes.

### Responsiveness incident

Surface "This app responded slower than usual" with a compact explanation:

- What changed relative to its observed baseline.
- Which measurements are available and how much history supports the comparison.
- What else changed in the same interval.
- Whether the relationship is merely concurrent, overlaps the stall, or has a
  measured dependency chain.

Independent unusual activity is still inspectable even when no measured symptom
exists. Label it "unusual activity; impact not established," not an optimization.

### Investigation

The user chooses "Investigate" on a finding or "Something felt slow" when automatic
symptom sensing missed the experience. Freeze the surrounding evidence, keep observing,
and ask a plain-language question only when instrumentation cannot resolve the next step.

The common investigation surface works for every application. It presents the strongest
supported relationship first and exposes an expandable event timeline and alternatives.
Unknown causes remain explicitly unknown and can trigger scoped deeper collection.

### Action and outcome

Offer a capability-based action, explain consequences, obtain approval, apply or guide it,
verify the actual change, and compare eligible observations automatically.

Results: Helped, Tradeoff, No clear change, Worse, or Inconclusive. Distinguish
"change verified," "outcome improved in this session" and "cause established."

No manual A/B terminology, recording filenames, counter selection or expertise required.

## Architecture

### 1. Versioned evidence and provenance

Extend MonitorSnapshot and the existing recording pipeline:

- Monotonic observation time, wall-clock display time, sampling interval and process
  identity including creation time to detect PID reuse.
- Foreground/target context, data availability, source identities and event loss.
- Application UI response, hangs, frame intervals where available, hard-fault waits,
  physical I/O waits, thread CPU, context switches and measured background activity.
- System wake delay, driver interrupts, memory pressure, network peer measurements
  and native hardware counters when exposed.
- Bounded recent history with explicit selection/coverage for process details.
- Versioned JSONL, readable legacy recordings and visible invalid/truncated-row counts.

Do not interpret absent data as zero or as a passed check. Legacy recordings may support
descriptive comparison but cannot reconstruct missing context or change verification.

### 2. Generic behavior baselines

Model metric distributions rather than executable-specific diagnoses.

- Per-process-identity profiles initially; durable per-application profiles only after
  reliable context/hardware/source matching is implemented.
- Robust location/spread estimates, minimum baseline history and a noise floor.
- Evaluate new observations against prior observations, not against themselves.
- Require persistence before promoting a deviation into a finding.
- Track warmup, baseline size, interruptions, drift, source changes and stale profiles.
- Bound signal count and history. Evict inactive signals; a changing PID must not leak memory.
- Treat distributions with zero variance and near-zero values carefully.
- Show the direction of a change without assuming that increasing every metric is harmful.
- Do not claim statistical confidence or causality from a generic anomaly score.

The initial baseline mechanism is an inspectable deterministic method, not an LLM.
More sophisticated change-point or context models must earn their complexity with real
replay accuracy, false-positive rates and measured overhead.

### 3. Responsiveness symptoms and temporal relationships

Separate outcome signals from explanatory/resource signals.

Outcome examples include UI message-response delays, hung windows, scheduling lateness,
loading waits, audio deadlines and frame pacing. Each source has different semantics.
Some require additional instrumentation; an unavailable symptom channel is not healthy.

For each symptom interval:

- Find concurrent changes on the target and other observed processes.
- Prefer direct measured wait/overlap evidence over sampled correlation.
- Track lead/lag and repeated co-occurrence where the data resolution supports it.
- Retain counterexamples: the suspect was busy but the app was responsive.
- Consider multiple contributors, shared dependencies and changes in workload.
- Never infer contention from utilization alone or network causality from an unrelated peer.

This relationship layer must work without a known-problem rule. Domain knowledge can
improve explanations, but it must not determine whether an incident exists.

### 4. On-demand deeper investigation

Routine monitoring stays light. When evidence is insufficient, offer a bounded trace
with an explicit collection budget and consent.

Potential extensions:

- Thread scheduling/wait attribution and stack sampling where native support permits.
- App-specific I/O dependencies, hard-fault timing and driver overlap.
- GPU scheduling/queue evidence and accurately attributed display/input paths.
- Audio deadline/glitch evidence and DPC/ISR overlap.
- Network timing attributed to the actual workload peer.

Stop on budget exhaustion or trace loss; preserve partial evidence as incomplete.
Use symbols locally when available; do not upload traces or expose unrelated content.

### 5. Capability-based actions, independent of detection

A small set of reusable action adapters replaces a large set of problem rules.

| Capability | Automation boundary |
|---|---|
| Inspect target/process/dependency | Navigate to the relevant evidence and explain the next uncertainty |
| Pause or close a workload | Use supported controls; warn about interrupted work; approve and verify |
| Change a supported Windows setting | Preview, save original, approve, apply and read back |
| Change a third-party setting | Use a documented integration; otherwise provide contextual guided steps |
| Restore an earlier change | Compare-and-restore; never overwrite a newer user choice |
| Hardware/driver/firmware intervention | Evidence-backed guidance only unless a safe supported path is explicitly designed |

An unusual finding need not offer a change. "Inspect" or "Collect deeper evidence" is
the correct action when attribution is weak. Never manufacture a fix to fill a button.

Avoid undocumented configuration writes, coordinate-based click automation, arbitrary
process termination, automatic driver updates, overclocking, or disabling protections.

### 6. Shared durable experiment coordinator

Watching -> Baseline -> Approval -> Applying/Guiding -> Verifying -> Settling ->
Measuring -> Evaluating -> Result -> Kept/Reverted/Dismissed.

Additional states: Cancelled, Failed, Interrupted and RecoveryRequired.

- Select primary outcomes from the incident: desktop response is not judged by FPS.
- Reuse recent eligible history when it actually matches the target/context.
- Exclude foreground transitions, missing samples, incompatible sources and washout periods.
- Change one thing at a time and save intent/original state before side effects.
- Persist transitions atomically. Never repeat an action blindly after a crash.
- Detect target exit/restart, PID reuse, sleep, stale callbacks and storage failure.
- Verify effective state separately from user confirmation.
- Keep interruption, cancellation, rollback and inconclusive outcomes first class.

### 7. Evidence-based comparison

Extend RecordingComparison beyond descriptive averages:

- Match target/context/source; display known comparability limits.
- Use time-normalized rates, duration-aware values and distributions appropriate to the outcome.
- Do not treat overlapping rolling summaries as independent statistical samples.
- Check consistency across independent intervals and practical effect size.
- Include uncertainty, coverage, exclusions and meaningful regressions.
- Offer bounded extension/repetition when useful; stop rather than test indefinitely.
- Never claim identical gameplay or application workloads can always be detected.
- Do not claim a true whole-session 1% low from averaged rolling lows.

An action that helps one outcome and hurts another is a tradeoff. A measurement channel
that disappears cannot be silently discarded to create a success verdict.

### 8. Native UI

Keep expert Processes/Drivers/Hitches views. Evolve Improvements into:

- **Findings:** unusual behavior, symptoms and data-quality observations.
- **Active investigation:** one focused next step, progress, cancellation and undo.
- **Results:** demonstrated local changes with evidence and limitations.

Show baseline versus observation in plain language. Group by affected app/incident.
Deduplicate persistent findings, use cooldowns, and let users dismiss noisy observations.
Keep the overlay compact and optional; Windows desktop use must not require the overlay.
Provide accessible names, keyboard navigation and readable non-color-only states.

## Delivery phases

### Phase 1: Evidence and general baseline foundation

Implement versioned recordings, process identity, provenance, bounded recent history and
a generic distribution-based finding engine. Surface findings for non-game applications.

Acceptance:

- Unknown executable names can produce findings without adding code or a rule.
- A synthetic non-game UI slowdown appears relative to its own baseline.
- Resource anomalies are not falsely described as proven causes.
- New processes/source changes start a fresh baseline.
- Warmup, missing data, stale profiles, PID reuse and memory/sample budgets are tested.
- Legacy files remain readable; invalid rows are visible.
- Measure live CPU/memory cost and realistic recording size before/after.

### Phase 2: Incident context and inspection

Join response deviations to concurrent resource deviations. Add a user "Something felt
slow" marker and bounded automatic incident capture.

Acceptance:

- General Windows UI symptoms work without FPS or DirectX.
- Related and unrelated activity are distinguishable; unknown causes remain unknown.
- Exact overlap is labeled separately from sampled co-occurrence.
- Inspect navigates to the relevant process, driver or wait evidence.
- Recorded incidents survive restart and retain measurement limitations.

### Phase 3: Shared guided intervention loop

Implement reusable coordinator and capability adapters. Choose a safe verifiable action
to exercise the full loop, without making that specific issue a product feature.

Acceptance:

- Start from any eligible finding with the same investigation experience.
- Automatic before/after measurement uses the incident's outcome, not always FPS.
- Approval, verification, cancellation, interruption and recovery are implemented.
- Source/workload changes cannot produce false success.
- Results explain improvement, tradeoffs or uncertainty without technical prerequisites.

### Phase 4: Supported action automation and deeper traces

Add reversible Windows actions and bounded native wait/scheduler/driver/audio/network
investigation as supported by actual instrumentation.

Acceptance:

- Verified read-back, saved original state and compare-and-restore.
- Device/display changes have a tested recovery path.
- Trace cost, collection duration, privileges and limitations are explicit.
- No promise to automate unsafe or unsupported third-party changes.

### Phase 5: Personalization and validation at scale

Improve context matching, persistence/cooldowns and local remembered outcomes.
Evaluate against diverse real workloads, not just known successful demonstrations.

Acceptance:

- Report detection coverage, false positives, missed incidents and attribution accuracy.
- Compare against user-marked slow events and known controlled interventions.
- Benchmark idle, multitasking, browsers, development, media and games.
- Maintain local retention limits and user-controlled export/deletion.
- Adapt after software/hardware changes rather than treating old conclusions as permanent.

## Validation and deployment

- Unit/replay tests for baselines, noise, sustained shifts, missing values and identity/source changes.
- Tests for unseen process names and non-presenting desktop applications.
- Counter-anomaly tests; no success-shaped fallback or invented measurement.
- Experiment tests for apply/verify/undo, crash recovery, cancellation and external changes.
- Interleaved before/after overhead measurements with realistic process counts.
- Native UI verification for learning, findings, inspect, recording compatibility and accessibility.
- No destructive validation on the user's live applications or production workloads.
- Build, relaunch and verify the app; document delivered versus deferred capabilities.

## Current implementation scope

Phase 1's foundation, Phase 2's bounded incident/context surface and the first
Phase 3 guided-comparison slice are implemented, along with scoped Phase 4 current-wait
inspection, consented native UI-thread scheduler tracing, bounded historical frame overlaps, multi-channel comparison safeguards
and Phase 5 local evidence controls. This is not completion of the full roadmap.
Historical dependency attribution, additional supported actions, repeated controlled
trials, persistent context learning and scale validation remain open.

The guided-comparison surface also supports a user-selected reversible change inside
the affected app when a supported foreground response deviation exists, even if no
external activity lead was attributed. It rechecks the slowdown with a fresh baseline
and compares the same response plus available regressions. The user performs and
reports the change; the app does not select, apply, verify or restore arbitrary
third-party controls. This is workload-independent measurement for supported response
channels, not a universal automatic fix or proof of causality.

### Incident context and guided-comparison boundaries

- Automatic captures require a current responsiveness finding, not activity alone.
  A per-subject two-minute cooldown and 15-second global spacing bound automatic
  captures. Four windows can capture simultaneously.
- Capture freezes up to 30 preceding seconds and 10 following seconds, capped at 45
  observations. Initial evidence is saved immediately; completed windows are replaced
  atomically. Interrupted windows remain inspectable after restart.
- Newest 32 incident files, at most 4 MB each and 64 MB total. Failures are surfaced;
  pending writes retry. Corrupt or unsupported files are reported, not treated as healthy.
- Nearby activity is ranked by sampled co-occurrence and deviation, with earlier
  occurrences shown separately. This does not establish exact overlap, causality or
  that earlier activity happened while the app was healthy.
- The native incident dialog and a manual marker were verified live. A saved marker
  survived a full app restart; only the test-created incident was removed afterward.
- The first reusable action adapter changes the active Windows power plan through
  documented power APIs. Available choices are enumerated, not invented, and an
  alternative is never selected automatically.
- Baseline collection is read-only. Thirty eligible observations precede a separate
  explicit approval. Apply intent is durable before the setting changes; read-back
  is required before a ten-second settling period and thirty outcome observations.
- Outcomes are selected from UI response, frame time or reported latency. Foreground,
  identity and source gates apply. Collection is bounded to three minutes per stage.
- Evaluation reports median and 90th-percentile response, with a practical noise floor,
  a tail-regression tradeoff and a conservative CPU-context shift gate. It does not
  claim independent rolling samples, identical workloads or causal certainty.
- New comparisons use schema version 2 and preserve available secondary UI response,
  frame time, reported latency, system wake delay and CPU/GPU temperature readings.
  Genuine version 1 files without secondary fields still load; missing old channels
  remain unassessed. At most six secondary channel types are supported.
- Secondary outcomes require 24/30 valid readings in each window and one unchanged
  source. Loss of previously established coverage, a source change or changed ETW
  loss for frame evidence makes the result inconclusive, not successful. Counts for
  every secondary channel are included even when it cannot be assessed.
- A faster primary outcome with another measured regression is a tradeoff. Response
  regression floors are max(0.25 ms, 15%) for medians and max(0.5 ms, 20%) for p90;
  temperature regressions use a 5 C floor. These are conservative practical gates,
  not calibrated universal health thresholds. Overlay temperature source labels
  are not hardware/sensor fingerprints.
- A positive result requires improvement above the practical floor in all three
  chronological ten-observation blocks. CPU-context shifts are checked per block
  so an aggregate median cannot hide a changed subinterval. Blocks and overlapping
  rolling summaries are explicitly not independent trials; repeat interventions
  and independent outcome confirmation remain future work.
- Undo uses compare-and-restore and verifies the effective original state. Restart
  stops measurement and requires explicit recovery; actions are never blindly replayed.
- Lifecycle failures, partial apply, storage failure, recovery and result shapes are
  exercised with isolated fake capabilities. Native capability enumeration/read is
  validated without changing this machine's power settings.
- The native comparison preview enumerated named plans, required a choice, collected
  a read-only baseline and cancelled without applying. Balanced remained active.
  Actual apply/restore paths are covered by isolated fake capabilities, not a live
  configuration experiment on the user's PC.
- On-demand Windows Wait Chain Traversal is scoped to the original process lifetime,
  prioritizes UI/busiest threads, limits 16 threads and 16 nodes per chain and bounds
  UI waiting to three seconds. If a native call exceeds that budget, no second probe
  can run until it finishes. The UI does not claim to have cancelled a native API.
- A real isolated native mutex test produced a three-node dependency chain. CLR
  wait wrappers did not expose that dependency in the first fixture, reinforcing
  that single-node/unsupported results must not be called healthy.
- A native UI inspection of the isolated validation window collected 15 thread
  chains and saved the timestamped result with the incident. Current wait state is
  never presented as a reconstruction of an earlier incident.
- Confirmed per-incident deletion also removes pending captures. One-click JSON
  export remains local and includes process names/measurement data; exported copies
  are outside automatic incident retention.
- Final native export preserved the selected incident identity, 41 context samples
  and its saved wait snapshot in a 1,831,431-byte JSON file. Confirmed deletion removed
  only that incident; the test export and fixture were cleaned up.
- The previous delivered core suite passed 117 tests. The Release app was rebuilt and
  relaunched, with native incident/history/comparison controls verified.
- A final 30.01-second Processes-view sample with 347 processes measured 1,375 ms
  CPU time (4.58% of one core) and 298.3 MB working set. This is an observed footprint,
  not a controlled/interleaved comparison or a claim of improved monitor overhead.

### Historical frame retention and expanded accuracy checks

- No new ETW provider or continuous trace is enabled. The existing DXGI/kernel
  correlator now retains the original native event intervals and their actual
  intersection with each slow frame. Correlator ranking weights are not reused
  as wait durations.
- Up to eight longest slow frames per sample and eight largest event intersections
  per frame are retained. Original observed counts expose truncation. The native
  investigation shows twelve longest retained frames; local export includes the
  remainder. File/sample/incident budgets remain unchanged.
- Frame history includes the sampled process creation identity. Analysis resets
  on a lifetime change and discards presents before the current creation time.
  Frames preceding that lifetime are not reattributed to a reused PID. Unidentified
  frame lifetimes are omitted with visible coverage limits.
- Only driver interrupts and the subject process's disk/hard-fault events enter
  the retained overlap set. Unrelated process I/O and nonoverlapping events do not.
  A system interrupt may be on another processor; process I/O does not identify a
  blocked thread. Temporal overlap is not proof of contention, dependency or cause.
- Legacy recordings/incidents still load without inventing event intervals.
  Counts, intervals, frame durations, intersection durations, event kinds and
  same-process I/O identities are validated before accepting new historical data.
- A 400-process, 41-sample fixture with 16 slow frames/sample and 32 overlapping
  events/frame serialized to 2,445,998 bytes, below the existing 4 MB incident cap.
  Generation, correlation and serialization took 96.8 ms in that single run.
  This is a controlled storage/processing fixture, not a live overhead comparison.
- Isolated native UI threads exercised both CPU work and waits. Actual measured
  baseline/delayed medians were 15.24/120.05 ms and 15.48/123.33 ms. Both sustained
  shifts produced a generic response finding and no baseline finding; recovery
  cleared it. Native response values were replayed on deterministic one-second
  envelopes: this is not a live sample-rate, broad recall or false-positive-rate
  certification. No user's application or production workload was modified.
- The full suite now passes 162 tests and Release builds without warnings/errors.
  Native investigation displayed the exact selected isolated fixture, its 50 ms
  frame and two 20 ms intersections, including the system-versus-process labels
  and explicit dependency/causality limits. Confirmed deletion removed only that
  fixture; four genuine incidents and the original recordings were preserved.
  Balanced remained active; no native power-plan write was exercised.

### Foundation verification

- Unknown-process desktop replay detects slower UI message response with no overlay,
  FPS, DirectX or kernel session. Activity-only changes remain activity, not causes.
- Native end-to-end validation used a temporary, isolated window, not a modified user
  application: its measured UI-message response shifted from a 25.3 ms baseline to
  210.2 ms. The live Improvements UI surfaced it, Inspect filtered its original PID,
  and Dismiss removed it. The fixture was stopped and removed afterward.
- Version 2 recording was verified live with 349 process identities, 30 selected
  process details and one-second intervals. Both original legacy recordings loaded.
  Only the temporary validation recording was deleted.
- All 76 tests pass, including legacy JSON without version fields, missing native
  probes, PID reuse, source changes, trace loss, gaps and bounded evidence selection.
- A 400-process replay measured 34,460 bytes per evidence row versus 394 legacy bytes,
  and 0.547 ms mean baseline analysis per observation over 180 observations. Sizes
  and timings describe that fixture, not a universal bound or production guarantee.
- Separate 30-second live samples in Processes view measured 3.49% of one core before
  and 3.75% after; working sets were 302.7 MB and 266.1 MB. These are overhead
  observations under changing live workload, not controlled/interleaved evidence
  of a performance improvement. Broader workload validation remains outstanding.

### Remaining roadmap work

The incident-to-next-step slice now automatically contrasts same-lifetime/source,
foreground-matched slower and reference observations, checks activity counterexamples
and paired coverage, ranks up to three distinct process leads, and routes Inspect to
the original lead's lifetime. Unsupported/insufficient evidence routes to an honest
current-wait/reproduction next step, not a generic power-plan recommendation.
Reference observations are not certified healthy; leads are associations, not causes.
The landing page and incident dialog use progressive disclosure, hiding live counters,
threshold checks and technical evidence until requested.

The external-lead path now has a candidate-specific guided measurement loop. It collects
30 eligible before observations, verifies that both the response slowdown and unusual
candidate activity are still present, guides one optional task pause using the original
app's controls, records the user's report, settles for ten seconds and collects 30 after
observations. It compares measured response/regressions and candidate activity; missing
activity is not zero and an unchanged lead cannot justify success. This is read-only
guidance, not an automated third-party toggle or verified task change. Resume remains a
user action. Internal-to-subject leads do not offer this pause experiment because doing
so could remove the outcome workload itself.

Task state uses atomic bounded local persistence, per-stage three-minute budgets,
source/lifetime/foreground gates, stale-dialog IDs and explicit restart interruption.
It is mutually exclusive with the Windows-setting experiment. The latest two completed
results and their measurements are attached to the original incident and survive closing
the comparison; deleting an incident cannot recreate it from a completed result.

If no activity lead is established and a live matching UI slowdown is still present,
Investigate performs one bounded read-only current-wait inspection. Guidance distinguishes
the identified UI thread from arbitrary workers, explains supported dependencies and
Windows-reported cycles, and leaves unsupported/absent chains explicitly unknown.
Original raw chains remain collapsed and historical causality is not claimed.

These additions do not prove attribution, provide an arbitrary safe pause API across
third-party apps, or complete automatic causal investigation. Supported documented
integrations, repeated independent interventions and broader validation remain open.

Guided-lead validation at this milestone:

- All 205 tests pass; the final Release build succeeds without warnings/errors.
  The existing test-only xUnit1031 analyzer warning remains outside the changed code.
- Deterministic lifecycle coverage includes relevant-lead selection, recovered
  symptoms/activity, explicit user reports, missing/changed channels and lifetimes,
  foreground/interval exclusion, timeouts, restart interruption, failed writes,
  activity contrast, bounded result retention and deletion without resurrection.
- The native incident action opened the correct guided preview and started a
  read-only baseline. Only two eligible foreground observations were collected;
  observations while another application was foreground were correctly excluded.
  The comparison was cancelled without a reported change. This did not complete
  a live task-pause effectiveness trial and is not claimed as one.
- A separate explicitly synthetic completed replay verified native result rendering
  (10 -> 5 ms), collapsed details, close behavior and attachment of both complete
  30-observation windows to the original incident. Those values are fixture values,
  not a measured improvement to a real application. Only synthetic records/helpers
  were removed afterward; no user task was paused and no Windows setting was changed.
- Native WCT collection remains covered by the isolated mutex tests. UI guidance
  tests distinguish a verified UI-thread ID, running/unsupported or inaccessible
  dependencies, internal/external owner PIDs and Windows-reported cycles.
- Final app relaunched responsive; no test comparison is active. The selected
  Windows power plan remains Balanced. No overhead improvement is claimed.

- Consented UI-thread scheduler ready/wait intervals are delivered below. GPU, audio,
  actual dependency-owner attribution and workload-peer evidence remain open;
  current WCT snapshots are not a substitute for those channels.
- Additional supported reversible action adapters driven by actual evidence, not
  recommendations to test power plans for every incident.
- Additional response/regression channels, source/hardware fingerprinting and
  repeated controlled trials; today's 30-observation comparison and chronological
  consistency checks are descriptive, not causal or statistical certification.
- Persistent per-application/context distributions after trustworthy workload/mode
  comparability. Exact-context remembered local outcomes are delivered below but
  do not seed new-process learning or establish identical workloads.
- Diverse real-workload evaluation, user-marker recall, false positives/missed
  incidents and controlled/interleaved monitoring-overhead measurements.

### Remembered outcomes and repeat-task investigation

Completed comparisons can now carry original-process-lifetime-checked executable
fingerprints: full path, SHA-256, size and file version. Reads are capped at 128 MB
per executable and checked against a two-second between-read budget; a blocked
filesystem call itself cannot be forcibly interrupted. Files modified after process
creation are rejected. CPU identity, GPU adapter/driver versions, installed memory,
OS/architecture, display modes and available power/Windows settings form a local
configuration fingerprint. This is not a hardware attestation, loaded-DLL inventory,
third-party feature verification or certificate of identical workload.

Fingerprint reads run on the existing serialized background analysis worker only at
explicit comparison start/finish, never every passive sample. Missing identity leaves
the fresh comparison usable but ineligible for future matching. Changed or unavailable
finish context makes the result inconclusive. Matching boundaries do not prove the
configuration stayed constant between them.

The existing bounded incident history supplies up to three matching outcomes from the
last 30 days, including negative/inconclusive results, with exact response source/channel
and lead metric matching. New PID lifetimes are allowed only through matching file and
configuration fingerprints. Earlier observations never seed fresh measurement windows,
authorize a setting change, or become a permanent recommendation. Deletion/retention of
the original incident removes its matching history; no duplicate outcome database was
introduced. The active comparison has one quiet hint and collapsed remembered details.
Legacy comparisons without fingerprints remain readable but cannot match.

When a single wait snapshot misses an intermittent slowdown, Investigate now offers
**Watch UI waits for 12 seconds while I repeat the task**. This explicit read-only action
checks only the original app's main-window UI thread, up to six times roughly two seconds
apart. It reserves the native probe timeout before starting another check, rejects
overlapping investigations, stops on missing UI coverage or changed identity, and
supports cancellation/closing the dialog. A native call may finish after cancellation;
no additional probe follows it.

The plain-language result describes supported sampled dependencies and a relevant safe
next step, or says nothing supported was captured. Counts are not wait duration,
statistical confidence or proof of the original incident's cause. Worker threads are
not substituted; owner PIDs remain lifetime-unverified. Up to two bounded reproduced-wait
investigations stay with the original incident, including partial evidence and native-call
timing. They export/delete with it and cannot recreate a deleted incident.

This WCT action is repeated current-state sampling, **not historical scheduler tracing**.
The separate scheduler action is delivered below. GPU/audio/workload-peer attribution, context-conditioned
durable distribution learning, supported third-party action integrations, repeated
independent effectiveness trials and diverse real-workload evaluation remain open.

Verification of these slices:

- Full suite: 234 passing tests. Native executable/configuration reads succeeded on
  this machine; the isolated context probe took 95.9 ms in one run. That is a coverage
  check, not an interleaved overhead benchmark or performance-improvement claim.
- Native UI automation verified the Watch action, explicit unavailable-dependency
  result for an intentionally exited synthetic subject, durable attachment, reopened
  evidence under the collapsed technical expander and confirmed deletion. Hashes of
  the three original incident files were unchanged. No user task or setting was changed.
- Six synthetic 400-process population replays used baselines from 0.5 to 120 ms:
  all 12 deliberately sustained response shifts were detected, with no false response
  observations in the defined reference intervals. Background CPU bursts remained
  activity findings. These fixed distributions do not represent diverse real workloads.
- Explicit blind-spot fixtures cover two-observation stalls, unavailable UI measurement
  and a change below the detection noise floor. They are not automatically detected;
  manual markers retain context and do not invent a diagnosis.
- A hidden isolated native test window was sampled at actual one-second cadence for
  36 seconds. Reference/wait medians were 15.46/124.03 ms. The single sustained injected
  wait was detected, reference observations produced no finding and recovery cleared
  it. Unlike the earlier accelerated replay, these intervals were measured live.
  This is still one controlled UI wait, not end-to-end input-latency accuracy, general
  application recall or measured effectiveness of a real-world intervention.
- Release built without warnings/errors and the companion relaunched responsive.
  Broad scheduler/GPU/audio attribution, diverse live workloads and controlled
  interleaved overhead measurements remain unverified and incomplete.

### Consented native scheduler investigation

The incident flow now escalates beyond repeated current-state wait snapshots. For an
unknown lead, a collapsed **Check short delays that wait snapshots can miss** action
offers a 10-second native scheduler investigation. If repeated UI wait checks establish
no supported dependency, that next step opens automatically; starting the heavier trace
still requires the user's explicit action. The app explains collection scope and
instrumentation overhead rather than asking the user to choose providers or counters.

The collector pins the selected thread handle and verifies the original process lifetime,
thread owner and continued thread existence. Native context-switch and ready-thread
events pair Running, Ready, Waiting and explicitly unclassified intervals. ETW and
Stopwatch use the native QPC clock for collection-window gating. Missing switch/ready
edges, out-of-order events, changed main-window threads, loss, cancellation and exhausted
budgets cannot become a complete result. Ready notifications for already runnable/running
threads do not fabricate waits or restart a previously established ready delay.

First/last unpaired intervals are excluded; no capture-boundary duration is invented.
Non-runnable waiting is not automatically a symptom: normal idle message waits can be
long. Kernel wait reasons are not identified lock owners. Ready delay is not enough to
blame whichever process had the largest CPU counter. Missing ready/wait intervals are
reported as unobserved, never zero. This trace does not measure GPU or audio deadlines,
network dependencies, click-to-display latency or the original recovered incident.

Only one explicitly approved trace can run. It owns a unique NoRestartOnCreate ETW
session and never attaches to, stops or reconfigures another collector's session.
The provider sees system-wide scheduling, but only the selected thread's paired
intervals are retained: no ETL, stacks, file contents or other processes' intervals.
Limits: a 16 MB ETW buffer request, 10-second observation gate, 500,000 processed
system scheduler events, 4,096 selected-thread events and 1,024 retained intervals.
Native start/stop and buffer drain can extend elapsed wall time beyond the observation
gate. Budgets stay fixed even on busy machines; partial coverage is explicit.
A budget-exhausted result without reported loss offers a separate, explicitly consented
three-second retry. It does not increase event/storage limits or automatically repeat.

Capture is rejected during a response comparison so new instrumentation does not
silently change comparison conditions. Stop/dialog close cancels; closing the app
waits for owned-trace shutdown and flushes its pending partial evidence before exit.
Hard process termination/crash can still leave a native ETW session until recovery.
New session names encode their owner PID, original creation time and a unique capture
GUID. Startup performs a bounded cleanup before starting the routine kernel collectors,
so recoverable orphan sessions do not consume their logger slots. Only exact recognized
names whose encoded process lifetime has ended are eligible; matching live owners are
left alone. Inaccessible owners, unrecognized names, enumeration limits and failed stop
requests produce a visible incident-status error rather than guessed ownership.
Native Stop is checked against the remaining session inventory. Legacy names without
owner metadata are not automatically stopped. Nothing replays a user action or a trace.

Up to two validated scheduling captures stay with the original incident, survive
capture completion/restart, export with it and disappear on incident deletion.
The latest plain-language summary is visible on reopening; full bounded history
and the 20 longest displayed intervals remain under technical details.

Verification:

- The expanded core suite passed 251 tests before diagnostic-window isolation;
  the expanded scheduler suite passes 17 tests. An isolated actual native thread
  produced 318 selected events/317 paired intervals, zero reported loss and a longest
  non-runnable wait of 43.23 ms in one three-second fixture. Other companion ETW
  sessions remained intact. This is instrumentation verification, not a tuning gain.
- The native app workflow was exercised against a separate offscreen synthetic UI
  window, never a user's task. The busy-machine ten-second attempt reached the
  system-wide processing budget after retaining 432 paired intervals with zero loss.
  It was correctly saved and rendered as **incomplete**, not interpreted as a complete
  bottleneck diagnosis. The budget was not increased to obtain a prettier result.
- The separately consented three-second retry retained 248 paired intervals with
  complete coverage and zero reported loss under the same limits.
- Native consent/start, reopened result, explicit cancellation, close-during-trace
  partial-result persistence and confirmed incident deletion all worked. Original
  incident-file hashes were unchanged. No Windows setting or third-party task changed.
- Release builds without warnings/errors. Broader real-workload accuracy, controlled
  overhead/effectiveness trials, GPU/audio/peer attribution
  and workload-conditioned durable learning remain open.

Recovery verification uses actual temporary ETW sessions: an intentionally mismatched
owner creation time is stopped, the matching current owner stays active, and existing
companion non-scheduler sessions remain present. Unknown/malformed names cannot
authorize cleanup. The ownership fixture uses unregistered user providers rather
than consuming two additional scarce kernel-logger slots; scheduler interval parsing
is separately exercised with a real kernel provider and isolated thread.

### Diagnostic-window provenance and measurement isolation

On-demand collection is itself a change in measurement conditions. Scoped activity
tracking now covers scheduler setup/observation/drain, the entire repeated-WCT window,
the actual native WCT worker even after its UI timeout, executable/configuration
fingerprint reads, and orphan-session shutdown.
Nested scopes and start/end generations catch collection wholly between ordinary ticks.
Scope disposal is idempotent; cancellation and failure paths still end the scope.

Native snapshots tag affected observations and the following ten-second settling
period, shared with the existing rolling-frame window rather than an unrelated timer.
The settling check uses the observation's start clock, not a later serialization time.
Recording conversion only copies provenance: unrelated synthetic fixtures do not
consult global live-collector state.

Tagged observations do not train baselines, extend consecutive deviations, trigger
automatic symptoms, support activity/reference relationships, or supply primary,
secondary or candidate-activity comparison values. Current findings clear rather than
presenting an instrumented window as healthy. A comparison interrupted by diagnostics
becomes explicitly inconclusive; a verified setting change retains its recovery path
and is not silently undone. Instrumented readings cannot start or approve a change.
An empty, not-yet-measured baseline waits through context-read settling rather than
cancelling its own startup; those observations do not count, and the existing
three-minute collection deadline is not extended. Collection after baseline sampling
has begun still interrupts the comparison instead of mixing conditions.

Manual markers retain the raw tagged context with an instrumentation limitation.
Recording summaries expose diagnostic/settling row counts and preserve raw statistics;
comparisons involving those recordings suppress directional improvement colors and
state that instrumentation prevents an improvement verdict. Legacy rows still load;
an absent new marker cannot retrospectively certify that old collection was unaffected.
The landing page adds only a status explanation while affected; no new counter panel.

Verification:

- The 262 existing regressions passed before the independent native-intervention
  fixtures were warmed correctly. The expanded final run is documented separately;
  incomplete fixture runs are not claimed as passing suites.
- Native end-to-end recording retained 17 actual diagnostic/settling rows, with
  eligible ordinary observations before and after collection. Original incident
  hashes were unchanged. The verification recording and synthetic incident were
  removed; no user's task or Windows setting changed.
- Tests cover nested/double-disposed scopes, brief between-tick collection, settling,
  baseline exclusion/persistence reset, manual retention, absent activity leads,
  interrupted comparisons, no-side-effect approval rejection, serialization and
  legacy defaults. Generic conversion remains deterministic during native tests.
- Release builds without warnings/errors. This prevents contaminated evidence;
  it is not a measured reduction in collector overhead or broad workload validation.

### Repeated isolated native intervention trials

The actual guided-setting coordinator and durable comparison store now run against
a hidden native UI window with a fixture-only reversible action. Each trial uses a
fresh window/store, 30 real one-second baseline observations, explicit approval,
read-back, ten-second settling, 30 outcome observations and verified restoration.
UI response and process CPU are measured natively. Foreground eligibility is nominated
in the fixture envelope; no user's foreground window, task or Windows setting changes.

Four isolated trials passed:

| Controlled intervention | Measured median before -> after | Evaluator result |
|---|---|---|
| Reduce injected UI-handler wait, trial 1 | 123.86 -> 15.50 ms | Helped in this session |
| Repeat with a fresh window/store, trial 2 | 124.25 -> 15.51 ms | Helped in this session |
| Leave injected delay unchanged | 46.47 -> 46.44 ms | No clear change |
| Increase injected UI-handler wait | 15.53 -> 124.12 ms | Worse |

Each trial took approximately 72-73 seconds. Both improvements exceeded the practical
floor in all three chronological blocks. Full before/after readings and the result
survived store reload; restore was read back and measured afterward. Fixture files and
windows were removed. The process sampler is primed before collecting rates; its first
empty initialization result is not invented as zero CPU.

These are independently repeated controlled fixture interventions, not independent
machines, actual application effectiveness trials, end-to-end input latency or broad
real-workload recall. The isolated action does not add a new production setting adapter.
Unmeasured audio, GPU, power and other channels remain unassessed.

### Focus-conditioned passive baselines

Reproduced a concrete false-finding path: learning a 0.5 ms foreground response then
observing a normal 100 ms background/unknown-focus mode incorrectly surfaced a persistent
slowdown against the foreground history. Focus switches also incorrectly extended the
same consecutive-deviation run. These failures were captured before changing behavior.

Per-process profiles now separate observed foreground, background and unavailable-focus
contexts. They retain the original lifetime/source keys, bounded history, warmup and
global 2,048-profile cap. A switch clears findings/persistence for the mode being left;
it never relabels the last background finding as a current foreground problem.
Background symptoms remain detectable against a learned background distribution.
System-wide signals stay system-wide rather than acquiring a fictitious process mode.

Rolling frame observations additionally wait for a full existing ten-second frame
window after focus changes, so mixed-mode rolling data does not seed a new mode.
Findings explain their observed focus context under existing evidence details; no
new dashboard or controls are added.

Focus is only one observed condition, not task identity, user intent or causal proof.
Rate samples can span the focus transition within their one-second interval. No old
history is persisted across process lifetimes, and unavailable focus is not assumed
to mean foreground or background. Workload/task comparability and safely durable
context-conditioned distributions remain open.

Validation: 271 complementary tests pass after the change, including the six new
focus-mode cases and a 400-process alternating-focus budget fixture. The four
real-cadence native intervention trials above passed separately. The native scheduler
fixture now accepts only its explicitly supported budget-exhausted partial result on
a busy machine, still asserting interval retention, zero reported loss, incomplete
guidance and preservation of unrelated sessions; all other incomplete reasons fail.

Latest Release verification rebuilt without warnings/errors and exercised native
startup recovery/live-owner preservation, consent, durable results, reopened evidence,
explicit cancellation, close-during-trace persistence and confirmed deletion. The
ten-second attempt retained 313 paired intervals before its budget; the separately
consented three-second retry completed with 252 intervals and no reported loss.
Fourteen real recording observations retained diagnostic/settling provenance, with
eligible observations before and after. Original incident hashes were unchanged.

### Interleaved core observer-cost characterization

Added an actual off/on/on/off/off/on run against a hidden native window. Each block
collects 80 UI response probes over eight seconds; core monitoring, when enabled,
collects the complete observed process population rather than a small fake process set.
The main companion is gracefully closed for this fixture and restored afterward.
Only isolated window behavior is exercised; no user application or Windows setting
is changed. The test asserts native coverage and zero reported companion event loss.

A first run measured mean one-core CPU 0.78% off / 3.50% on. Its first off block was
1.95% while subsequent off blocks were 0.19%, exposing cold test-host/runtime effects.
The repeat therefore explicitly warms 50 native response probes and CPU-time reads
before the interleaved sequence. Neither run is discarded or called an optimization.

Repeat measurements:

| Block | Core monitoring | CPU, percent of one core | UI median | UI p90 | Observed processes |
|---|---|---|---|---|---|
| 1 | Off | 0.00% | 15.39 ms | 15.65 ms | Not collected |
| 2 | On | 4.87% | 15.41 ms | 15.52 ms | 347 |
| 3 | On | 1.75% | 15.38 ms | 15.63 ms | 351 |
| 4 | Off | 0.19% | 15.49 ms | 15.72 ms | Not collected |
| 5 | Off | 0.39% | 15.38 ms | 15.60 ms | Not collected |
| 6 | On | 1.56% | 15.56 ms | 15.80 ms | 346 |

Means: 0.19% off / 2.73% on of one CPU core; UI block medians 15.42 / 15.45 ms,
block p90 values 15.66 / 15.65 ms. All on blocks reported zero event loss. This
characterizes observed cost, not a performance improvement or statistically proven
effect on UI latency. The first on block still includes runtime/startup variability
despite the 2.5-second per-block exclusion. Short blocks, one sleep-based UI workload,
same-process test-host CPU accounting, changing system activity and already-running
external collectors limit interpretation. WinUI rendering, recordings and on-demand
diagnostics are outside this core-only measurement. Broader steady-state/workload
and diagnostic-cost evaluation remains open.

The 271 complementary regressions, four repeated native outcome trials and warmed
interleaved observer fixture pass in separate targeted runs. These are 276 distinct
passing cases, not a claim of one combined full-suite run.

### Focus provenance through incidents and guidance

Focus-conditioned baseline findings now retain typed Foreground, Background,
Unavailable or System provenance. The optional field survives incident save/reload
and export; older findings retain an explicitly unspecified mode instead of being
rewritten with guessed metadata. Invalid modes or process/system contradictions
are rejected before saving.

Investigation contrasts only samples matching a new finding's recorded focus mode.
Background and unavailable-focus incidents can still expose supported activity
associations, but cannot offer or authorize foreground-only setting/task experiments.
Guidance explains the need for a fresh compatible foreground incident instead.
The automatic current-wait escalation checks actual matching live focus and excludes
diagnostic observations before comparing current response against a saved baseline.
Older findings preserve their previous foreground-only analysis path with an explicit
warning that their original baseline focus was not retained.

Native UI verification reopened isolated Foreground, Background and Unavailable
incidents, confirmed their mode-matched lead, exposed the guided task action only for
Foreground, rendered the nonforeground explanation and deleted only its fixtures.
Original incident hashes remained unchanged. This is context preservation, not
certification of identical workloads or durable cross-lifetime distribution learning.

### Native unanswered-window symptoms before baseline learning

Reproduced another missed-event path before fixing it: three consecutive native
unanswered-window observations during warmup produced no finding because there was
not yet a normal distribution to deviate from.

The same bounded per-process/source/focus profiles now retain consecutive unanswered
checks independently of numeric response deviations. Three eligible consecutive
checks produce a first-class UnansweredUiProbe symptom and automatic incident even
without a baseline. These use the collector's timeout/hung-window status, not an
executable rule or a new guessed "slow" threshold. One or two checks do not promote
a finding. Missing/ineligible observations, focus changes and diagnostics break
persistence; a completed response clears the unanswered finding. Existing dismissal,
incident spacing, cooldown and storage/profile caps still apply.

Timeout/hung observations do not train the completed-latency distribution. Their
baseline is explicitly null, their anomaly score is not fabricated, and UI text
reports unanswered checks rather than "0 -> 500 ms" or a completed latency value.
Old numeric-baseline findings still deserialize as ordinary deviations. New malformed
failure/deviation shapes are rejected by incident validation.

Investigation explains the native symptom and directs current-wait inspection, without
selecting a CPU culprit from censored timeout values. A still-unanswered live window
can trigger the existing bounded current-wait inspection on opening Investigate, only
in matching focus. No automatic setting change, task termination or heavier trace
is introduced. Optional setting experiments are unavailable for that incident with
an explicit explanation.

Both guided coordinators reject unanswered UI readings at start/approval/confirmation.
If the affected foreground UI becomes unanswered during collection, the comparison
stops explicitly inconclusive even when FPS or another primary channel remains
available. It does not silently discard the failed UI check as a missing secondary
sample and claim success. A previously verified Windows change retains its
compare-and-restore path; a reported optional-task pause retains resume guidance.

Actual isolated native validation used an 800 ms UI-handler wait and real one-second
probe starts. The first three probes timed out at 508.62, 510.93 and 509.94 ms;
the fourth answered in 15.34 ms after the fixture restored its handler. The third
check produced a persisted incident with a null baseline; recovery cleared the
finding. Those timeout values are observed probe wait/bounds, not measured completed
application response durations or input-to-display latency. Only the hidden fixture
changed; no user task or Windows setting was modified.

Final validation at this milestone:

- One complete suite passed all 299 tests in 6 minutes 59 seconds, including the four
  independently repeated real-cadence intervention trials, warmed interleaved
  observer-cost fixture and native unanswered-window test. The pre-existing
  test-only xUnit1031 warning remains; Release builds without warnings/errors.
- Native fixtures sharing routine ETW session names now run serially without other
  test collections, and refuse to start if the companion's routine sessions exist.
  The companion was gracefully closed for the complete run and restored afterward;
  verification does not restart a user's existing routine sessions.
- The final native UI run verified saved focus modes, foreground-only action gating,
  unanswered-check guidance with no invented baseline/latency, collapsed technical
  evidence, confirmed fixture deletion and unchanged original incident hashes.
- No overhead optimization or broad real-application recall is claimed. Multiple
  windows/UI threads, sub-observation stalls, app content/input paths that answer
  WM_NULL promptly, GPU/audio/peer attribution and safely durable workload matching
  remain sensing/roadmap limits rather than silently passed checks.

### Scheduler intervals aligned with native UI-check windows

Consented scheduler investigations now include bounded WM_NULL checks against the
same original HWND and pinned UI thread: no more than ten, at most one per second,
using the existing 500 ms timeout. Checks start only when their timeout fits inside
the remaining observation budget. Window ownership is rechecked before and after
each check and after shutdown; a changed/unavailable window cannot silently become
a different measurement subject. A running native call can delay cancellation by
its timeout, which is disclosed before collection.

The retained check start/end offsets and ETW interval offsets share QPC. Explanations
intersect paired running/ready/waiting/unknown intervals with each actual caller-side
check window rather than assigning the entire long scheduler wait to the response.
Unpaired leading/trailing time stays unobserved. Event loss, cancellation, budget
exhaustion or failed lifetime verification prohibit an interpreted delay breakdown.
The caller window includes probe overhead and the probe may wake the target; temporal
overlap is not a dependency owner, click-to-display latency or proof of an earlier
incident's cause. Long idle waits outside check windows are not promoted as stalls.

Answered, timed-out, Windows-reported-hung and unavailable checks remain distinct.
Windows' pre-existing hung flag does not acquire a fictional 500 ms measured duration.
Timeouts remain unanswered bounds, never completed UI latency. Unavailable results
retain native errors. Legacy traces remain readable with an explicit absence of
time-aligned response coverage. New check collections are bounded and validated on
incident save/reopen/export, and displayed inside existing collapsed evidence rather
than adding a dashboard panel.

Initial actual isolated-window trials, two checks per two-second trace:

- 120 ms CPU handler: longest check 120.08 ms, intersecting 117.24 ms running,
  2.81 ms ready and 0.01 ms waiting.
- 120 ms waiting handler: longest check 124.17 ms, intersecting 124.08 ms waiting,
  0.04 ms running and 0.04 ms ready.
- 2 ms waiting handler: longest check 15.54 ms, including 15.20 ms waiting.
  The configured handler duration is not substituted for the actual measurement.
- 800 ms waiting handler: both native calls timed out. The longest caller window
  was 510.62 ms; 510.57 ms had no complete paired interval because its terminating
  scheduler edge lay beyond the collection gate. It remained explicitly unobserved,
  not filled with the known fixture delay or represented as a completed response.

All four native traces retained the intended thread, reported zero event loss and
complete event-stream coverage. Complete stream coverage does not mean every check
has paired boundary intervals. Separate native validation exercises refusal of a
mismatched window/thread and cancellation without leaving an owned trace running.
Synthetic tests cover clipped overlaps, idle exclusion, gaps, timeout/status
semantics, partial/lost traces, bounded malformed shapes, incident export and legacy
JSON. These are measurement-integrity improvements, not a Windows speedup or broad
real-application effectiveness/recall certification.

Validation and installed state for this slice:

- The complete run executed 319 tests in 7 minutes 9 seconds: 318 passed; the live
  loopback-network test reported no fixture traffic. That single unchanged test
  passed on an immediate isolated rerun. This is not recorded as a clean complete
  run; all scheduler/response, incident, comparison and native outcome cases passed.
- Release built with zero warnings/errors. Native UI reopened five saved trace
  shapes (answered, timeout, hung/unavailable, partial/lost and legacy), verified
  their explanations and collapsed evidence, then deleted only its fixtures.
  All pre-existing incident hashes stayed unchanged; the rebuilt companion was
  restored and verified responsive afterward.

### UI-window context inside one process

Process lifetime and foreground mode alone do not establish that successive UI
checks measured the same window. The routine collector selects one eligible
top-level window per process; windows on separate threads can have very different
response distributions even when that process remains foreground.

Native response results now retain their observed HWND/thread locator, rechecking
ownership after the call. That context travels through process rows, recordings,
findings, saved incidents and comparisons. UI distributions are separated by the
locator as well as process lifetime/source/focus. Switching locators clears outgoing
findings and persistence immediately, without discarding another window's bounded
history. Consecutive unanswered checks cannot accumulate across different windows.
The existing global profile/sample caps still bound a process that creates many
windows.

Slower/reference investigation matches the finding's measured UI context; another
window's samples cannot create an activity lead. Guided setting and optional-task
comparisons capture the current context, reject mismatched incident starts and
approval/confirmation, and stop inconclusively on a measured window/thread change.
This also applies when UI response is a secondary channel behind an available frame
outcome. A verified setting retains its existing restore controls; reported paused
work retains its resume guidance. Secondary readings retain their own context so an
offline comparison cannot hide a changed UI window behind the same WM_NULL source
label.

The locator is deliberately not described as a durable native window lifetime.
Windows can reuse handles/thread IDs. Matching locators do not establish identical
tasks, and no cross-lifetime baseline is authorized. Legacy evidence remains
readable without invented context; it is not silently matched to a newly identified
window. New malformed locators are rejected by saved incident/comparison validation.
Raw context stays inside existing collapsed technical evidence, including the
per-observation timeline; no new panel, setting or routine probe is added.

This slice preserves context, not exhaustive sensing. Routine monitoring still
checks one selected window per process. A responsive window can mask a different
unselected window. Current deeper main-window investigation remains a separate
reproduction, not reconstruction of a saved selected window or proof of its cause.
Durable task-equivalent learning, diverse real-application recall, GPU/audio and
workload-peer attribution remain open.

Native validation used two independent hidden UI threads/windows in the same actual
process, with real one-second probe starts and 32 initial baseline observations.
On the repeated trial, the first window's initial median was 15.37 ms and the
second window's median was 123.54 ms. The second window did not inherit the first
window's fast baseline. Replaying the identical actual readings without window
provenance reproduced the false cross-window deviation. A subsequent sustained
120 ms handler delay on the original window produced its own finding and retained
context in an incident; restoration cleared it. The fixture nominated foreground
eligibility without changing user focus. This is an isolated native correctness
trial, not broad real-application recall or a measured Windows speedup.

Validation for this slice:

- One complete run passed 336 tests in 7 minutes 51 seconds, including native
  scheduler, outcome, observer-cost and the two-window trial. A final focused run
  passed 185 cases, including two subsequently added missing-provenance/signed
  handle regressions. The two-window trial also passed a separate repeated run.
- Release built with zero warnings/errors. The existing test-only xUnit1031 warning
  is unchanged. Native UI reopened identified and legacy saved incidents, confirmed
  raw window/thread context stays inside collapsed technical evidence, disclosed
  missing legacy provenance and deleted only the fixtures. Original incident hashes
  remained unchanged; the rebuilt companion was restored and verified responsive.

### Evidence-linked background-priority experiment

The product gap is not solved by recording more provenance. The first targeted
automated intervention now starts from a supported CPU activity lead instead of
asking the user to guess a Windows power plan or manually pause a task.

When an incident has a matched foreground response deviation and a distinct
background process whose CPU activity/busiest-thread activity distinguished slower
from reference observations, Investigate offers a below-normal priority experiment.
Disk-only leads, unanswered UI symptoms, unsupported/background focus findings and
same-process activity do not authorize this offer. Association is still not a
proven cause, and the button is a way to check an optional task, not a fix claim.

The user sees the affected app, background task, exact proposed change and its
consequences. Baseline collection changes nothing. Thirty fresh eligible response
observations must still show the original slowdown, with at least 24 matched
activity readings retaining the CPU lead, before approval is offered. Approval
rechecks the response, lead, original process lifetimes and original priority.
Recovered or incompatible conditions cause no priority write.

After separate explicit approval, the adapter changes only the original process
from Normal to Below normal, reads the effective priority back and uses the existing
10-second settling/30-outcome loop. The process continues running; it is not paused,
terminated or CPU-capped. System/monitoring/critical processes, session-zero services
and other sessions are excluded. A process with a pre-existing non-Normal scheduling
policy is not used for the experiment. A target that becomes foreground work is
not newly lowered; observation also stops if the background lead becomes foreground
or its original lifetime disappears.

The process-local action identity survives restart. Saved intent is never replayed;
recovery resolves the original capability and offers compare-and-restore. Restoration
refuses a newer external priority choice or a replacement PID. When the original
process has ended, closing the comparison makes no write to a replacement.
Existing children are not changed, but future children may inherit lower priority;
restore changes only the original process. Both approval and results disclose that
background task completion time is unmeasured and may regress.

Outcome/restore state is saved with the originating incident (at most two setting
comparisons), not just a replaceable global comparison. Newer restore/keep states
update the same result rather than duplicating it. Capture completion preserves
these attachments; deletion cannot be undone by a late result. Saved results are
reopenable/exportable and visible in incident history. This also closes the previous
gap where setting outcomes disappeared from incident context after a new comparison.

Validation deliberately separates capability correctness from effectiveness:

- Native tests start only owned hidden PowerShell helper processes. They verify
  Normal -> Below normal -> Normal, read-back, no early write, refusal of externally
  changed priority, wrong creation time, original-lifetime exit, restart without
  replay and durable incident results. No user's task or Windows power plan changed.
- Helped/no-change/worse and recovered-lead state-machine checks use explicitly
  synthetic response/activity values around the native priority adapter. They are
  not evidence that this change speeds up real applications. Actual workload
  effectiveness remains an open product acceptance requirement.
- One complete run passed 363 tests in 8 minutes 15 seconds. A final focused run
  passed 181 tests, including later admission/approval checks. Native UI verified the
  evidence-linked offer, explicit approval preview/child-inheritance warning,
  cancel-without-write, saved measured-result/restoration rendering and deletion.
  At-capacity incident files were temporarily preserved outside the store during
  this fixture; all originals were restored and hash-verified unchanged.
- Final storage/action regressions passed 98 tests, including malformed nested
  outcome rejection without a null dereference. Installed Release built with zero
  warnings/errors and the companion was verified responsive with routine
  Kernel/Present sessions running and no investigation session remaining.

#### Native CPU-priority effectiveness characterization

Two additional real scheduler-contention trials used an owned hidden hashing process
and an owned hidden UI thread on the same logical CPU (`0x80000000` affinity).
Only those fixtures were pinned; no user process affinity, priority or focus changed.
The UI performed a fixed amount of computational work for every WM_NULL check,
not a wall-clock delay that would silently do less work under contention.
The background task repeatedly hashed a fixed 64 KiB buffer and exposed completed
hashes through a private shared-memory counter. Throughput was measured from
completed work per elapsed second, not inferred from CPU usage.

Each window retained 30 actual checks at one-second cadence. The capability was
read back after Normal -> Below normal -> Normal, with ten seconds settling after
each priority change. The complete six-window run passed in 3 minutes 42 seconds:

| Round/state | Median response (ms) | p90 response (ms) | Background hashes/s |
| --- | ---: | ---: | ---: |
| 1 / Normal | 6.909 | 8.396 | 32573.7 |
| 1 / Below normal | 6.843 | 8.243 | 31390.7 |
| 1 / Restored | 6.796 | 7.277 | 32809.3 |
| 2 / Normal | 6.570 | 8.212 | 32430.6 |
| 2 / Below normal | 6.930 | 8.298 | 30972.3 |
| 2 / Restored | 6.580 | 7.434 | 33653.3 |

Neither round showed a median improvement above the application's practical floor.
Measured background throughput was 3.63% and 4.50% lower during reduced priority;
these sequential windows do not isolate all environmental causes of that difference.
The truthful conclusion is **no demonstrated benefit in this controlled workload**,
not that the action fixes CPU contention or improves real applications. The test
asserts valid measurement, progress, read-back and restoration, never an obligatory
speedup. Real-app effectiveness and richer task-completion tradeoffs remain open.

### Completing measured-window investigation routing

The previously started window-context slice is also wired end to end: identified
incident UI windows and manual-marker window context are passed into WCT, repeated
WCT and public scheduler collection. Identified windows cannot fall back to a main
window/worker. Ownership is checked before/after; repeated observations pin the first
selected window and reject a changed window/thread before merging its dependencies.
Saved wait/scheduler evidence retains its verified scope. Legacy traces/snapshots
remain readable with missing scope disclosed. Native two-window, wrong-thread and
destroyed-window fixtures verify that another live window is not substituted.

These safeguards support a trustworthy action loop. They do not substitute for
delivering and evaluating useful interventions on representative actual workloads.

### Stall investigation: versions, victims, impact, flight recorder, timeline

- **Driver versions.** Interrupt evidence carries the driver file version (NVIDIA shown as e.g. `621.01`). `StallAssociations` keeps observed and stall time per driver version so the incident explains whether a driver update changed the stall rate.
- **Victim.** The longest DPC/ISR records its CPU and the process that CPU was running, from the collector's per-CPU context-switch state (DPC event headers carry no process). Shown as "interrupted X on CPU n" or "CPU n was idle".
- **Impact column.** `ResponsivenessImpact` scores each process 0-100 by its worst user-visible symptom (hang, UI response, hard faults, disk latency, busy thread, CPU, or a stall this session just saw follow its GPU work within 1 s, fading over 2 min). No saved lists of past offenders feed the score.
- **Quiet incident expiry.** Completed observed-response incidents with no finding are deleted after 3 days.
- **Flight recorder.** When elevated, a WPR memory-mode kernel trace (DPC/ISR, CSwitch, ReadyThread, process/image, DxgKrnl) runs as instance `ResponsivenessManager`. A new stall incident saves the ring to `%LOCALAPPDATA%\ResponsivenessManager\Traces` (at most one capture per 5 min; 6 traces / 2 GB retained), linked from the incident as "Open stall trace in WPA".
- **Timeline.** The incident dialog lines up the longest interrupt, busiest-core DPC/ISR, GPU creations, process starts, UI response, hard faults and disk latency on one axis centered on the stall, so ordering is visible without reading text.

### File-system filter (minifilter / antivirus) metrics

- **Collection.** Minifilter timing is kernel group mask 4 (`0x00080000` init, `0x00100000` FilterIO, `0x00200000` FastIO; `0x00400000` failures left off). TraceEvent cannot set it, so `KernelGroupMask` ORs the bits into the running `ResponsivenessManager-Kernel` session; a separate system logger is not available while the flight recorder runs.
- **Decoding.** Events arrive under the FileIo task (opcodes 96/97 init, 98/99 pre/post completion). Completions carry the callback's start QPC and routine address, so duration needs no matching; pre-op inits are matched only to charge time to the issuing process. Routines resolve to drivers with the existing `DriverResolver`.
- **Surfacing.** Drivers tab has a file-system filter table; `ProcessRow.FilterMsPerSecond` feeds the Impact score ("file-system filters spent N ms/s inside its file operations (WdFilter.sys most)"); recordings carry the top six filters.
- **Open.** Attributing filter time to specific hitches/incidents (timeline lane), and per-file attribution for scans.

### Hardware tab

- **Inventory.** WMI (processor, memory modules, disks, adapters, board) plus cfgmgr32 device properties for PCIe current/maximum link, problem codes, driver file. Re-read at startup, every 5 min and on Rescan, off the UI thread.
- **Live readings.** PDH per-disk and per-NIC counters, overlay GPU/CPU/board sensors, PCIe link refreshed live, and `MSFT_StorageReliabilityCounter` every 60 s (only reachable through `MSFT_PhysicalDisk` associations; direct enumeration returns nothing). Min/Avg/Max are since start.
- **Observations.** Evidence-based only: degraded PCIe links are warnings only while the device is busy (idle GPUs drop generation by design); configured memory below rated speed; displays below their best refresh mode; problem codes; NIC error growth from a baseline; fans that spun then stopped. Driver DPC/ISR time is joined by driver file.
- **Open.** Friendly monitor names (EDID), per-device interrupt attribution beyond driver file, SMART attributes beyond the reliability counters.
