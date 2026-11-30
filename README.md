# Responsiveness Manager

A Task Manager built around one question: **why does this feel the way it does?** It is a native WinUI 3 monitor that collects its own data independently of FrameOverlay. It watches the app you are using, catches slow frames, and matches them against observed kernel activity.

The app is licensed under the [MIT License](LICENSE). The bundled PawnIO module is
separately licensed under LGPL-2.1-or-later; its notice and source are included.

## Views

| View | What it answers |
|---|---|
| **Verdict** (top) | Available observations for the current target, worst finding first. Also shows DXGI Present calls/s, 1% low, source-specific reported latency and hitches in the last 10 s. Present rates are neutral: low rates can be normal for on-demand apps or capped content. Missing measurements cannot certify a responsive app. |
| **Overview** | App-owned CPU, GPU, memory, storage, network and interrupt histories, with independent 1/5/15-minute ranges. Windows counters provide basic readings without FrameOverlay or PawnIO. Network interface totals and selected-app endpoint traffic have different scopes; virtual interfaces can count the same traffic more than once. Unknown link capacity uses an explicitly observed graph scale, not a fabricated utilization percentage. |
| **Processes** | Columns grouped like the overlay panels. **Response**: one selected window's WM_NULL response and DXGI Present calls/s. **CPU**: CPU, **top thread** (% of one core; busy is not proof of a bottleneck), thread count, context switches/s. **GPU**: busiest engine % and dedicated allocation accounting. **Memory**: working set, private memory, hard page faults/s, handles. **Disk**: kernel physical read and write rates, completed-request latency. **Network**: kernel TCP/UDP down and up per second. Click a header to sort; double-click a row to pin it as the target. |
| **Drivers** | **Interrupts** combines CPU/call histories, per-CPU activity and searchable DPC/ISR timing, with recent and session values clearly separated. **Loaded drivers** lists native loaded kernel images with company/version metadata and path details. **File-system filters** keeps loaded minifilters visible even without observed callbacks, alongside altitude, instance count and available callback timing. Each view supports search and row details. |
| **Startup** | **Boot timeline**, **Startup apps** and **History** separate Windows-reported boot phases from recorded process activity. Searchable tables retain source/coverage details. Historical summaries never invent per-app timings; an explicitly confirmed next-boot recording supplies process lifetimes and available CPU/disk observations. Startup entries remain unchanged and no reboot is automatic. |
| **Recordings** | **Record** writes one line per second. Select one recording for its summary, or two for a before/after comparison: recorded frame/Present rate, latency, hitch, wake and driver numbers plus grouped statistics. Rate changes are not graded as improvements or regressions; capped or on-demand rates can be intentional. Changes under 2% are not coloured; **Only big changes** hides anything that moved less than 10%. |
| **CPU, Memory, Storage, Network, Services** | Separate sidebar pages: **CPU** graphs the processor and its logical CPUs, with compact hardware-behavior metrics below; **Memory** has physical usage and kernel pools; **Storage** combines per-device usage, mapped volumes and disk-scoped files; **Network** combines per-interface usage with endpoints, TCP connections and listening ports; **Services** lists services and their hosting processes. Per-process memory remains on the main Processes page. Handles and modules remain in process details, not the CPU page. Checked processes are shared across applicable pages and filter associated detail tables. The selected resource is restored on restart. |
| **GPU** | One **Usage** view with an adapter selector, busiest-engine and dedicated/shared memory histories, operating metrics, four representative engine graphs and an expandable all-engine table. Uses the same retained graphs and metric styling as Overview/CPU/Memory. Hardware and source details expand below; process GPU details stay on Processes. Different engines are not added. |
| **Hardware** | Every component with its live sensors (Now / Min / Avg / Max since start) and a details list on click: processor (clocks, temperature, power plan), graphics (load, VRAM, temperature, PCIe link), memory modules (rated vs configured speed), disks (active time, latency, queue, temperature, wear, power-on hours, PCIe link), network adapters (rates, errors, link speed), board sensors/fans/voltages, displays (current vs maximum refresh rate) and PCI/USB/audio devices. Observations are measured, not looked up: a PCIe link running narrower or slower than the device supports while it is busy, a display below its highest refresh rate, devices reporting a Device Manager problem code, rising NIC errors, fans that stopped. Each component shows its driver file, version and any DPC/ISR time it caused. **Rescan** re-reads the inventory (also every 5 min). |
| **Events** | Warnings and errors from the System, Application and Diagnostics-Performance logs over the last 7 days, translated into plain language and grouped by health area (storage, file system, power, hardware, graphics, drivers, apps, services, memory, network, startup/shutdown, updates). A headline summarizes what is worth a look; startup/shutdown history and unexpected shutdowns come from boot records. Known-harmless chatter (DCOM, deprecation alerts, print, WMI and similar) is set aside as **routine noise** and can be shown with a toggle. Each signature is compared with captured slowdowns: hits within 60 s versus how many chance alone would produce, so only repeated, well-above-chance co-occurrence is flagged; this is a lead, not proof of cause. Investigate shows the events logged around an incident, and the verdict mentions responsiveness-related events logged in the last two minutes. **Rescan** re-reads the logs; **Event Viewer** opens the full logs. |
| **Defender** | Live per-component CPU, disk and network rates for known Defender images (antivirus, network inspection, core service, endpoint detection, DLP and supporting security UI), plus longest file-callback latency in milliseconds and driver DPC/ISR CPU percentage (one logical core). Exact image-name matching is attribution context, not signature verification. Driver inventory distinguishes running/stopped/unregistered/unknown components; absent processes say not observed. Totals cover observed known components, not all protection work: inline WFP/AMSI/behavior and shared-service costs are not measured live. No recording is needed for these live metrics. Optional 30-second antimalware-engine recordings rank file/AMSI scan events and check temporal overlap with target hitches; they do not capture every Defender subsystem. General recordings and saved scan context retain the same per-component evidence without top-process/filter truncation. Overlap is not causation; scan time is not CPU or blocked-app time. Evidence stays under `%LOCALAPPDATA%\ResponsivenessManager\DefenderRecordings`. Exclusions remain in the collapsed advanced panel and require confirmation. |

Enable the **Recordings page** in **Settings → Experiments** to access it under **Tools**. The former Improvements/Troubleshoot and Hitches pages are unavailable. Existing incident data and recordings are not deleted.

Listening-port firewall estimates use the Windows Firewall current-profile API and refresh every 30 seconds; they are not connectivity tests or evaluations of other filters.

**Table columns** (Processes, Drivers, every resource table): columns size to their content as data arrives. Drag a header's right edge to resize, double-click the edge to fit that column, right-click a header for **Size all columns to fit** or **Reset column widths**. Widths you set are saved; wide tables scroll horizontally.

**Fan control** is disabled by default. Opt in with **Tools > Enable fan control**.
When disabled, its tab and cooling discovery/polling are off; Corsair LED control can still
start the shared helper in lighting-only mode without loading the cooling providers.
Disabling fan control releases active rules to original automatic control before turning
the feature off. An already-open shared helper stays available for existing LED clients,
but its cooling providers and polling are disabled. When enabled but hidden, display-only
polling pauses unless cooling rules
are active; active-rule safety checks and the UI-heartbeat watchdog remain running.

When enabled, **Fan control** has its own tab: administrator-only manual duty and four-point temperature
curves for writable motherboard/GPU channels through LibreHardwareMonitor, plus native
Corsair Commander CORE (0C1C, firmware 2.x) connected fans and pump. A channel list and
single editor show live RPM, manual duty and curves; narrow windows use a selector.
Temperature-only sensors are curve inputs, not writable fans.
No cooling duty is applied on discovery or startup. Verify physical header identity and the
fan/pump manufacturer's safe range before applying; zero RPM does not prove a stopped
pump. Fan-stop is not offered, and the 30% software floor is not a guaranteed safe pump
minimum. Corsair fans use a 30% floor and the pump a 50% floor; these are software
limits, not manufacturer guarantees. At 85 C device/source or 60 C Corsair coolant,
safety readings request maximum cooling; missing
temperature/control readings restore original automatic control. Cooling increases are
immediate; reductions are limited to two percentage points per second.

Rules last only for the current app session. A separate hidden console controller (no WinUI runtime) restores
original control when the app exits or its UI heartbeat is absent for five seconds.
Motherboard takeover requires explicit permission to temporarily stop the ASUS fan
service; it is restarted after motherboard controls are released. Known competing
fan-control apps block takeover. Restoration failures remain visible; a controller,
driver or OS crash can still leave the last requested duty until recovery or reboot.
Discovery and automated regression checks do not establish that physical PWM writes
or restoration work on every connected fan.

The existing supervised helper owns the Commander HID connection for both cooling and
lighting, serializing their transactions. Cooling uses only volatile software PWM
endpoint 0x18; stored hardware profiles (0x60/0x61/0x62) are not modified. Release
returns the device to hardware cooling, then reapplies any remaining owned channels
and active RGB frame. This mode transition can briefly interrupt the lighting.
Corsair duty displays are requested values; RPM and coolant are device telemetry.

**LED control** has its own tab with native, exact-device adapters:
Windows Dynamic Lighting static/off; ASUS Aura USB motherboard (0B05:19AF) per-zone
color and hardware effects; Corsair Commander CORE (0C1C, firmware 2.x) fan/pump LED
static/off; MSI RTX 4090 Gaming X Trio (2684/51031462) static/off/hardware rainbow
through the installed NVIDIA driver's I2C interface. No external RGB application,
additional driver or software animation loop is used. Corsair Dominator Titanium RAM
uses the installed PawnIO driver and an unmodified signed PIIX4 SMBus module. Discovery
checks the known Corsair lighting address ranges, validates each controller's vendor,
product and CRC, and requires all installed supported DIMMs to be found. SPD addresses
and memory timings are never written. The module license and corresponding source
are included under ThirdParty/PawnIO.
The Commander needs a small 10-second keepalive only while software lighting is active.
Discovery queries identity/capabilities and live cooling telemetry; Commander RGB layout is queried after
explicit Apply takes ownership. Cooling endpoints are never written by LED controls.

Apply sends runtime commands, never firmware flash saves. Confirm the physical LEDs:
USB/driver acknowledgements are not color readback. Release/refresh/close relinquishes
Windows lighting and restores the Commander's RGB port layout. Hardware mode is
restored when no cooling rule still needs software ownership.
ASUS/MSI/RAM effects remain until another command or firmware changes them;
prior colors cannot be read back reliably. Other Corsair peripherals and RAM models
are not implemented. Controller/USB failures can interrupt restoration and are surfaced.

**Sync all** applies one shared color/brightness/effect to every discovered device and
zone, including all DIMMs and motherboard headers. Only effects supported by every
device are offered (currently static/off with Commander CORE). Commands are sequential,
not frame-locked animation. A failed device is named without silently skipping it;
other devices still receive the request.

**Graphs** (Ctrl+0): show selected CPU, graphics, memory, wake/DPC, disk and network metrics on a shared timeline. The last 15 minutes of existing samples are retained in memory even off-tab; no extra collectors run. Choose 30 seconds, 1, 5 or 15 minutes, wheel to zoom, drag to pan, hover for values and visible-window min/average/max, or freeze and return to live. Each metric has its own scale; matching heights do not mean equal values. Missing readings and collection gaps are not joined. GPU history resets when the selected adapter changes; disk latency follows the busiest disk, which may change. Wake lag remains unavailable without its timing probe. Metric choices and range are saved; history is not persisted. Drawing happens only while the view is visible.

## Recordings and wait inspection

Recordings retain process identities, measurement sources, timing, available performance counters, and slow-frame evidence. Existing recordings still load, and invalid or incomplete rows are counted. A driver or disk event overlapping a frame does not establish that it caused the delay.

Use the Monitor process menu or Process Inspector for a read-only snapshot of current waits. The snapshot reports what Windows could observe at that moment; it does not explain an earlier slowdown.

The former Improvements/Troubleshoot and Hitches workflows, automatic stall captures, and guided comparisons have been retired. Existing incident and comparison files under `%LOCALAPPDATA%\ResponsivenessManager` are left untouched. If an earlier guided comparison left a change applied, consult the original state in `Comparison.json` and restore it manually if still appropriate; the new build does not replay or revert old changes.

## Overlay control

System collection belongs to Responsiveness Manager. It neither reads FrameOverlay's pipe nor starts an overlay to obtain data. **Start overlay with this app** starts the optional overlay only when enabled. The **Overlay** button/menu can show, hide, start and exit it; **Locate FrameOverlay.exe...** chooses its executable. Missing or stopped FrameOverlay does not disable system panels. The matching FrameOverlay build is a display-only consumer; older binaries must be updated to stop their independent collectors.

The app publishes version-1, newline-delimited JSON to the local, same-user `ResponsivenessManager.Telemetry` named pipe, with up to eight independent display clients. Sampling never waits for a display: only the latest snapshot is retained and a blocked reader is disconnected after one second without blocking other clients. The overlay reconnects independently and clears disconnected/stale measurements instead of displaying them as current. It does not need PawnIO or request administrator privileges. GPU identity remains per-adapter; an unidentified target on a multi-GPU system does not inherit the first GPU's readings. Native DXGI Present pacing is not displayed-frame timing or input-to-photon latency; unsupported timing channels remain unavailable.

The **Network collection check** distinguishes unavailable native tracing, lost events, idle traffic and observed selected-app endpoint activity. Interface counters do not measure selected-peer RTT, jitter or retransmission share; those remain unavailable without a matching timing provider. Lost ETW events are missing measurements, not packet loss. Restarting FrameOverlay is not a repair for native collection.

### Windows-first collection audit

| Area | Primary source and justified fallback |
|---|---|
| CPU/load/topology/clocks | Windows processor counters and logical-processor/NUMA APIs. PDH instances are NUMA-relative and explicitly joined to Windows processor-group identities. Reported frequency can fall back to Windows processor power information on verified single-group systems; neither source establishes active/effective clocks. |
| CPU package power | Windows Energy Meter package-domain counters first, in milliwatts converted to watts. Every discovered socket must have one valid package meter; DRAM, subdomains and `_Total` are excluded to avoid overlap. Optional validated package sensors are a fallback. |
| CPU temperature/firmware limits | No universal Windows package-temperature or PPT/TDC/EDC API. Optional, capability-detected hardware providers remain necessary. ACPI thermal zones are not relabeled as CPU packages. Missing PawnIO/access withholds low-level readings instead of accepting library defaults. No driver is installed automatically. |
| GPU | DXGI identity/capacity and capability-checked DXCore adapter/engine APIs first. Consecutive engine running-time samples provide individual loads; dedicated/shared resident bytes provide memory usage. Existing WDDM counters remain fallbacks and supply process accounting. D3DKMT adapter/node queries and optional NVML/LHM supply supported operating metrics. Queries retain exact adapter/physical/engine identity. Units follow the SDK/WDK; power percentage is never labeled watts, and fan duty is not RPM. Unsupported or inconsistent fields remain unavailable. Optional sensor failures do not discard native telemetry. |
| RAM/pools | GlobalMemoryStatusEx, GetPerformanceInfo, Windows memory counters and native process accounting. Detailed PFN/pool classification additionally uses privileged, version-sensitive NT interfaces; failure must not invalidate basic RAM usage. |
| Storage | Native storage-property/device-number APIs identify Windows disks; native volume enumeration, extents and space APIs map filesystems without opening their files. Existing PhysicalDisk counters supply activity, throughput, completed-request latency, IOPS and current outstanding requests. Optional native temperature and Storage WMI health are capability-checked; provider association requires a unique serial and exact capacity. RAID/driver support can limit health and physical-media visibility. |
| Network | Network Usage uses native IP Helper `GetIfTable2` identities, 64-bit counters, state and directional link rates; .NET's Windows IP Helper wrappers supply address/DNS/gateway configuration. Overview retains its existing interface-counter aggregation. Kernel TCP/UDP events supply process/endpoint activity; IP Helper tables/TCP EStats and the existing, separately scoped gateway ICMP probe retain their own semantics. Enabling EStats and active probes are not passive observations. |
| Responsiveness/events | Windows ETW, Event Log, WCT and window-message timing. Keep Microsoft's TraceEvent/EventLog/WMI wrappers; replacing a proven wrapper does not improve hardware independence. |
| Fan/lighting control | Explicit device-specific control/HID/SMBus providers remain optional and separate from baseline monitoring. Existing fan mappings and automatic CPU-gap probes need their own capability/safety scope; they are not generic passive telemetry. |

Actual collector validation covers i9-12900K/24 LP on Windows 11, Ryzen 7735HS/16 LP on Server 2025, and dual Xeon E5-2670/32 LP/two NUMA nodes on Server 2025. All three expose Windows Energy Meter package power without PawnIO, including both Xeon sockets. CPU load/reported clocks, RAM/commit, network and storage counters passed on each platform; unavailable CPU temperatures remained unavailable. These are native collector checks, not remote GUI validation or blanket support for every hardware metric. No driver was installed and no workload stress test was run.

### WDK, HLK and Windows Performance Toolkit

The [WDK graphics interfaces](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/) include useful user-mode entry points, not just interfaces for custom kernel drivers. The D3DKMT sensor path above uses the installed Windows graphics stack; shipping or installing a new kernel driver is not required. Adapter/engine support is detected from actual query results, not GPU vendor names. Local checks returned native readings for both an NVIDIA discrete GPU and AMD integrated GPU. An actual UHD 770 driver returned an impossible 8.55 GHz against its own 1.55 GHz maximum despite a success status: native clocks now require a positive reported ceiling and must not exceed the normal/overclocked maximum. Inconsistent readings are withheld and counted in sensor status. This is not a universal CPU-temperature solution.

Further read-only candidates include [D3DKMTQueryVideoMemoryInfo](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/nf-d3dkmthk-d3dkmtqueryvideomemoryinfo) for explicitly scoped video-memory budgets/usage. It must not be conflated with physical residency or assumed to replace every existing GPU counter. Do not adopt reserved/internal interfaces merely because a WDK header exposes them; Microsoft's current [D3DKMTQueryStatistics documentation](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/nf-d3dkmthk-d3dkmtquerystatistics) marks it reserved for system use.

The [Windows Performance Toolkit](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/) belongs to the ADK and is directly relevant to investigations: WPR records ETW traces, WPA analyzes them, and WPRControl offers programmatic recording control. The app already uses native ETW, WPR flight recordings, Windows device-tree APIs and WHEA events. Adding another wrapper is justified only by a specific missing capability, not by kit branding.

The [HLK](https://learn.microsoft.com/en-us/windows-hardware/test/hlk/) is a hardware/driver compatibility test framework, not a production telemetry dependency. Its tests can inform a separate controlled compatibility matrix; installing/running certification, stress, power-transition or device-reset tests on the user's working machine or homelab services is outside passive monitoring. No HLK test or Driver Verifier configuration is enabled by this app.

## Menu and shortcuts

**Network Usage** replaces the duplicate process subview with an interface picker, paired receive/send throughput and packet histories, reported link rates, separate receive/send link usage, and driver-reported errors/discards per second. It shares the resource-page styling, renderer and **1 / 5 / 15 minute** range behavior. Histories retain 15 minutes off-tab and follow GUID + LUID identity, not mutable indices or ambiguous descriptions. First samples, counter resets, reconnects, link-rate changes and stale samples are gaps rather than spikes or invented zeros. Native NDIS filter layers are excluded; physical, virtual, tunnel and loopback interfaces remain distinct and are not summed as unique Internet traffic. Link speed is not an Internet-speed test; receive and send are not added against one directional capacity.

Address configuration refreshes in one background query every 10 seconds, with stale/unavailable details explicit. Expand **Hardware and telemetry details** for MAC, MTU, interface identity, driver counter totals and scope limitations. Packet accounting can differ with offloads and virtualization; interface errors/discards are not TCP retransmission rates or end-to-end packet loss. **Endpoints**, **TCP connections** and **Listening ports** keep their existing all-adapter scope and shared process selection; selecting an interface does not invent an ETW route/interface association. Usage adds no probes, DNS lookups, new traces or connection-control actions.

**Storage Usage** combines the device picker, active-time, paired read/write throughput and paired response-time graphs with IOPS, current queue, supported temperature/reported health and mapped volumes. The **1 / 5 / 15 minute** range persists; per-device history is retained off-tab for 15 minutes and is keyed by native identity rather than a reusable disk number. Idle throughput and IOPS remain real zero; a direction without completed requests has no average latency sample. Active time is not maximum-throughput utilization, and current queue is neither an average nor a hardware limit. Volume space is filesystem-level, with native quota-independent accounting; spanned volumes show whole-volume capacity, never an invented per-device share. Hardware/source facts remain expandable.

**Storage Files** reuses the existing rolling-minute ETW completed-disk-I/O table and shared process selection. **View files** scopes it to the selected device; **All local disks** retains unnamed/unassigned events. Attribution uses the ETW disk number with current native mapping, not filename/path inference. Cached application reads are not necessarily physical I/O. Stale mapping, trace loss and unavailable samples are explicit; device replacement clears retained attribution rather than transferring old files to a reused number. Native discovery/volume refresh runs in one bounded background query every five seconds, optional health every minute; unsupported fields stay unavailable. No benchmarks, filesystem scans, file hydration, SMART self-tests, new tracing, drivers or disk-performance counter toggles are introduced. `IOCTL_DISK_PERFORMANCE` is deliberately not used: it enables performance counters rather than providing a passive counter-free replacement.

**GPU Usage** reuses Overview's retained per-adapter history rather than starting another sampler or history buffer. Its **1 / 5 / 15 minute** range persists across restarts. Engine graphs use fixed 0-100% scales; memory graphs include the driver's dedicated capacity or shared limit, which is not reserved RAM. Four representative engines are graphed and all reported engines remain available in the expandable table. DXCore support is checked per device/state and every query is validated; first intervals, resets and invalid timing do not become zero. Native engine queries use the SDK's `DXCoreEngineQueryInput` and `DXCoreEngineQueryOutput` layouts, not shorter buffers inferred from prose documentation. Resident memory is not relabeled as allocation accounting or an inferred pressure score. This view does not add tracing, eviction analysis or automatic bottleneck detection.

**Memory Usage history** shows physical RAM in use, committed memory, system-wide page faults/s and sampled process hard faults/s with the same retained line renderer as Overview/CPU, subtle gradient areas and quarter-window guides. Fault graphs have independent scales and share the same timeline and **1 / 5 / 15 minute** range; the selector persists across restarts. Total page faults come from Windows `\Memory\Page Faults/sec` in the existing PDH query. They include soft and hard faults; most faults do not require disk access. Hard faults cover sampled processes and can miss short-lived processes, so the two rates are not an exact split and are never subtracted to invent a soft-fault rate. Counts alone are not a memory-pressure alarm. Hover for a crosshair, timestamp and measured value; missing intervals show no sample rather than snapping across gaps. There is no new polling loop or overlay requirement; history starts with the session and retains 15 minutes while resource counters are active. Missing/inactive/paused samples remain gaps, not zeros. Hidden/minimized graphs do not redraw. RAM and commit scales include the respective capacities seen in the selected window; fault-rate scaling preserves peaks. These are capacity/backing/fault histories, not DRAM bandwidth. The live state bar and native PFN map remain below the graphs.

**Pool-tag definitions** add searchable **Binary / component** and **Allocation purpose** columns, plus catalog details in row and bar tooltips. The app reads the installed Microsoft Debugging Tools/WDK `pooltag.txt` once off the UI thread, or uses a user-provided copy beside the executable; the catalog is not redistributed with the app. Definitions are case-sensitive, exact tags override wildcard families, and multiple catalog mappings are retained. Unknown binaries/purposes remain explicit, and missing or unreadable catalogs show a status message without discarding allocation counters. These mappings describe documented allocation categories, not traced runtime ownership, call stacks, or individual objects. Search matches tags, binaries/components and purposes; the pool bars remain system-wide.

**Scan binaries** on Kernel pool searches currently loaded, locally available kernel images for the sampled four-byte tag strings, off the UI thread with progress and cancellation. It does not crawl directories, hydrate offline files, or run automatically. Undocumented binaries gain a **Possible:** fallback; documented mappings and allocation purposes remain unchanged. Binary searches also show a matching candidate beside a different catalog mapping, rather than hiding why the row matched. Candidate paths are searchable and row help identifies string evidence, SHA-256 and cache provenance. String hits can be coincidental and are not proof of allocation ownership; cached binaries may no longer be loaded. Results persist separately from settings in `%LocalAppData%\ResponsivenessManager\pool-tag-binaries.json`. Reload validates file size/last-write time and drops changed, missing or offline images without rereading their contents. An explicit scan reuses unchanged files only if its cached searched-tag set covers the request; new tags or changed files are scanned again. Skipped files and cache-write failures are explicit, and cancellation keeps the previous cache.

**Memory** keeps Usage and Kernel pool views; process memory stays on the main Processes page instead of a duplicate subview. **Usage / Commit / Capacity** metrics and the live physical-state bar report Windows counters: in use, modified, standby and free, scaled to usable RAM. Cached overlaps available memory; committed virtual memory is not physical RAM usage. The **PFN map** provides the detailed native page-use snapshot. There is no custom Windows/program/hardware ownership split, software-purpose classifier or attribution Properties view. **Kernel pool** remains a separate allocation-byte view with paged/nonpaged bars, searchable tag samples and explicit catalog provenance; allocation bytes are not substituted for physical-page totals.

**PFN map** follows Usage with a category bar and the original Windows page-use table: Total / RAM % / In use / Active / Standby / Modified / Transition. The bar and table describe the same physical-page snapshot, not inferred software ownership. Zeroed/free/bad-page lists have separate matching rows, with per-use states unavailable rather than incorrectly counted as active memory. Stable colors match each bar segment to its table row. Definitions, formulas and scan provenance remain in tooltips and accessibility help. **Update details** refreshes this snapshot on demand; the existing page-open stale-snapshot check is retained. Collection uses a private impersonation token and restores caller identity, without process metadata, package catalogs or allocation-owner scans.

Across the app, table-backed segmented bars use small matching colored dots in the corresponding table cells instead of duplicate legends. This includes PFN map, both kernel pools, process-inspector category breakdowns and reported GPU mappings. Pool dots sit beside the respective Paged/Nonpaged amounts; gray groups the remaining tags. Inspector rows retain their correct aggregate-segment membership through filtering, sorting and pagination. Standalone capacity bars and time-series charts keep the labels needed to understand them.

**CPU** in the sidebar shows a compact 60-second graph for each logical processor on a fixed 0-100% Windows CPU-time scale, using the retained Overview graph renderer with one gradient area for the primary series. The kernel/app overlays remain separate lines, not stacked areas; fills are suppressed in high contrast. Hover inspects the primary series at a measured timestamp without continuously animating the graph. Toggle **User** (teal) and **Kernel** (amber) independently; clear both for total CPU time. Group by verified hardware relationships, NUMA, shared L3 cache, or package; tooltips identify physical cores, and selecting a tile opens sibling histories and available Windows-reported frequencies. Groups collapse and tiles recycle for large topologies. Group means average logical-thread CPU time, not heterogeneous compute capacity. Grouping and time-display preferences survive restart; the refresh button rediscovers topology. Missing readings remain unavailable, collection gaps break histories, and CPU-page sampling stops while hidden, paused, minimized, or covered by a dialog.

Select **Total** in the grouping dropdown for a single whole-CPU graph with the same independent user/kernel controls. This averages all logical processors on the fixed 0-100% scale; incomplete intervals leave gaps rather than understating usage. Hardware groupings and selected-core details remain available when switching back.

CPU information is a compact metric strip beneath the graph: **Load** (total CPU, busiest logical processor and user/kernel), **Speed (CPU-wide)** (Windows-reported and available active/effective clocks), **Limits** (measured temperature/power and available firmware margins/caps), and **Topology** (physical/logical layout, shared caches and meaningful hardware differences). Each graph-group header also shows the Windows-reported clock range for its own logical processors, following the selected Hardware, NUMA, Shared L3 or Package grouping. Missing/invalid clocks are excluded rather than counted as zero, with coverage in the tooltip. Active/effective sensor clocks remain CPU-wide because their entries lack verified processor identities. Groups wrap on smaller windows. Power policy, Windows ceiling and measurement provenance remain in tooltips; hardware context is visible directly, without a specifications dropdown. DPC/ISR attribution remains on Drivers. Effective clock means include reported idle zeros. Missing data stays unavailable; temperature, cap usage and raw limit flags do not by themselves establish throttling. Information uses the existing CPU-page sampling lifecycle; power policy refreshes off-thread every five seconds while active.

Enable **Top processes** for an optional compact table above the hardware metrics. Choose any positive process count; the viewport stays bounded and scrolls larger lists. CPU, User and Kernel columns use native process CPU-time deltas normalized to whole-machine capacity. Clicking one of those headers chooses the ranking across all sampled processes before taking the requested count. Enabled/count preferences persist.

Select a process row to overlay that **app and its children** in purple across the core graphs, selected-core details and Total. This reuses the existing kernel context-switch stream: the overlay measures scheduled/running CPU residency, including interrupt preemption, not exact per-core user/kernel execution time. It trails live counters by roughly 2-3 seconds. Missing or lost scheduler evidence leaves gaps; Total requires complete CPU coverage. PID/creation-time identity protects against reuse, and selection survives falling out of the top list. Clearing selection, disabling the table or hiding/pausing/minimizing the CPU page stops the optional capture. The app overlay currently requires one Windows processor group with verified contiguous native CPU identities; unsupported mappings show unavailable rather than inventing a cross-group index. Existing hardware graphs remain group-aware.

Windows processor-group/number identities join topology to counters; array position is never used. Intel P/E-family and AMD CCD labels require verified vendor evidence; unsupported identities remain neutral Windows class/cache relationships. An E-family identity alone does not distinguish E from LP-E, and a shared L3 group is not automatically a CCD. Optional overlay clock arrays lack explicit processor identities and are not assigned to tiles. Package/system temperature readings do not establish per-core temperature.

**CPU >** in the resource strip (also **Tools > CPU details**, or the single-thread recommendation's button) opens live CPU clocks and boost diagnostics. It shows the busiest logical processor, each processor's OS-measured **Actual Frequency**, performance relative to nominal, Windows performance-limit percentage and raw limit flags, plus the active power plan's boost mode and maximum processor state. The map and dialog share one counter source; no competing sampler runs behind the dialog.

The target's busiest thread ID and utilization are shown separately: threads can migrate, so a processor's clock is **not attributed to that thread**. Above-nominal performance reports boost, not spare turbo headroom. A 100% performance limit does not prove maximum clock or absence of hardware limits. Unsupported readings say so; raw flags are not decoded into thermal/power/current causes. This is read-only and installs no driver.

| Key | Action |
|---|---|
| Ctrl+1, Ctrl+4 … Ctrl+9 / Ctrl+0 | Switch to an available view / Graphs |
| Ctrl+F | Filter processes by name or PID |
| Enter / Esc | Pin the selected process as the target / follow the foreground app again |
| Ctrl+C | Copy the selected row |
| Del | End the selected process (asks first) |
| Ctrl+P | Pause updates |
| Ctrl+T | Always on top |
| Ctrl+R | Start/stop recording |
| Ctrl+E | Export the process table to CSV |
| Ctrl+Shift+O | Show/hide the overlay |
| F1 | Reading the numbers (heat colors and thresholds) |

Right-click a process for the same actions. **Tools** opens Task Manager, Resource Monitor, Device Manager, Event Viewer and the relevant Windows settings pages.

Window position, view, sort order, panel visibility and overlay options are saved to `%LOCALAPPDATA%\ResponsivenessManager\settings.json`.

**Settings** (gear in the title bar, **File → Settings** or `Ctrl+,`) is tabbed into Appearance, General, Features, Experiments, Symbols and Data. Changes save immediately. Dark, Light and Windows themes, accent and severity colors update cached brushes and charts live; text size and row spacing also apply immediately. **Features** turns overlay, fan control, LED control, Defender, and startup tracing on or off; a disabled feature's page leaves the sidebar and menus, and turning LED control off releases the lights. **Experiments** holds the verdict text and the Recordings page toggle. Import validates JSON before applying it and uses the normal fan-control confirmation and rollback. Export and reset are available on the same page.

## Data sources (all built into Windows, no drivers)

- **Kernel ETW** (`ResponsivenessManager-Kernel`): DPC, ISR, DiskIO, HardFault, TCP/IP, Process and Thread events.
  The same session also enables the kernel's minifilter timing group (FilterIO, FastIO, FilterIOInit) through `TraceSetInformation`, so no extra system logger is used. Cost is zero at idle and scales with file activity (about a tenth of one core during a sustained recursive-directory-scan storm).
- **DXGI ETW** (`ResponsivenessManager-Present`): `Present_Start` per process, giving exact frame timestamps.
- `NtQuerySystemInformation`: per-process and per-thread CPU, context switches, hard faults, working set, private bytes, handles, and kernel module ranges for driver lookup.
- **PDH** `GPU Engine` / `GPU Process Memory` counters (WDDM, the same data Task Manager uses): per-process GPU % (busiest engine) and dedicated VRAM.
- `SendMessageTimeout(WM_NULL)` sent to one visible window per UI thread (up to 8 threads per app, owned dialogs included); each app reports its slowest UI thread.
- **App-owned system counters**: Windows processor, physical-disk, interface and memory/energy counters plus native RAM/commit APIs. Optional hardware sensors cannot be prerequisites for these readings. The legacy telemetry DTO/transport helpers remain for compatibility; the live engine does not create an overlay pipe client.

### Drivers and file-system filters

The Drivers page is system-wide; checked processes do not filter it. Interrupt CPU history averages the logical CPUs on a whole-machine scale, while each driver's **One core %** uses one logical CPU as its denominator. Histories retain up to 15 minutes of the existing 10-second rolling measurements; session columns and duration buckets cover observed calls since launch, grouped by image name. Missing or lossy interrupt samples remain gaps.

Loaded images come from the existing native `SystemModuleInformation` reader. Filter inventory comes directly from Filter Manager, independently of WMI and callback activity; both inventories refresh off-thread every 30 seconds while Drivers is open. Filter timing is joined only when native service image paths identify a unique loaded image and filter. Unmapped timing remains explicitly observed-only. Instances are not necessarily distinct volumes, and absence of observed callbacks does not prove inactivity. Callback wall time is neither CPU usage nor total application wait.

Company/version fields are local file resources, not signature checks. Offline, recall-on-access, reparse and remote files are not opened for metadata. No extra trace session, driver control, Driver Verifier or traffic probe is enabled.

### Startup measurements

Boot summaries read named fields from Diagnostics-Performance event 100 through the Windows Event Log API. Main-path, post-boot and sign-in-wait durations remain separate; nested initialization durations are not summed or positioned as if their offsets were known. The event's report timestamp is not boot start. Kernel-Boot event 27 identifies the transition only when its timestamp matches the reported boot start. History compares earlier matching transition types, not Fast Startup against full boot; unknown types have no automatic baseline. Firmware and unverified desktop-ready boundaries remain unavailable.

Startup inventory uses read-only registry APIs for Run/RunOnce, known Startup folders, and Task Scheduler COM for boot/sign-in tasks. The current user's registry keys are shared across WOW64 views and read once; machine keys retain both views. Registry/folder enabled state is unknown, and packaged StartupTask entries and other extensibility points are not claimed as covered. Local resident shortcuts are read without resolving/opening targets. Offline, recall-on-access and reparse entries are not opened.

The default view needs no new trace. A next-boot recording requires explicit confirmation and administrator rights. It uses a uniquely owned boot recording and hidden, bounded cleanup, without enabling a permanent service or changing application startup entries. Kernel traces and temporary analysis files have no application size limit and can consume substantial disk space; the separate auxiliary event collector retains its size limit and may stop the capture early. ETW can still lose events. Process IDs are qualified by lifetimes; attribution requires exact executable/argument evidence, respects known user identities, and propagates only through a unique parent alive at child launch. A command match is a startup candidate, not proof of launch causality. Unmatched observed processes remain visible.

Recorded CPU is labeled with its method; sampled CPU is an estimate, not initialization elapsed time. Disk bytes cover observed disk operations, not all cached/logical file I/O. Missing measurements stay unavailable, loss/truncation stays explicit, and process lifetime bars end at exit or capture end, never inferred readiness. All recorded offsets use trace start. **Observed settled** requires a matched launch in the recording user's interactive session, then ten complete seconds below 10% machine CPU and 10% busiest-disk activity after the last recorded matched launch. It is a custom quiet-period observation, distinct from Windows' post-boot metric; delayed work may occur outside the capture. A historical boot's Startup apps view explicitly labels today's inventory as current configuration, not reconstructed historical configuration.

### Measurement scope and accuracy

Defender separates **Activity**, **Components**, **Scan recording** and **Exclusions**. Searchable process and component tables show known image-name matches, not verified identities or total protection cost. Driver state uses native SCM queries; Filter Manager reports instances, not distinct volumes or an actual per-volume I/O stack. All-vendor filter investigation remains on Drivers.

Protection status and reported exclusions are read directly from the Windows Defender CIM provider. App checks evaluate exact path/process matches only; missing matches do not establish protection coverage. Exclusion changes retain confirmation and read-back verification. Scan recording remains opt-in, preserves protection, and ranks captured event wall time rather than CPU usage or potential savings.

| Measurement | Meaning and limits |
|---|---|
| Process CPU / busiest thread | Deltas of native CPU accounting over measured elapsed time. Process % is normalized to machine capacity; thread % is one logical processor. Summed sampled-process CPU can omit lifetimes between polls. Thread migration prevents assigning a sampled core clock to that thread. |
| CPU time / share | Lifetime user + kernel CPU time from the same native accounting (like Task Manager's CPU time). Share is that time over the sum for all currently running processes; it favors long-running processes and excludes exited ones. |
| UI response / waits | Synchronous WM_NULL timing of the identified selected window. Includes delivery/scheduling, not click/key handling or input-to-photon. Timeout is a lower bound, not an exact delay. Wait Chain Traversal is a timestamped current snapshot, not historical causality. |
| Present FPS / slow frames | Manager statistics isolate one stable DXGI swap chain; selection is not verified as the visible/main window. Present calls are not guaranteed displayed frames. FrameOverlay also isolates swap chains and reports displayed versus Present pacing. Native frame QPC timestamps, not batch receipt times, drive history and freshness. Rolling windows overlap. |
| Reported PC / input latency | PresentMon software-event metrics with distinct definitions, not independent physical input/display instrumentation. Native capture IDs prevent repeatedly counting the same held observation. New timestamped sources allow measured service delay under 3 seconds, with latency within 1 second of the latest captured frame; transport/queue age is included. Legacy records lack this provenance and retain the stricter subsecond age gate. |
| GPU busy / CPU busy ratio | Only paired valid timing samples contribute. Valid zero activity remains zero. The bound label is a timing heuristic, not proof of contention, a bottleneck, or spare capacity. |
| Memory / paging | Working set and private bytes differ. Process hard faults can involve mapped files as well as pagefiles. Overview `Pages Input/sec` counts pages read from disk, not hard-fault events or paging read operations. Recorded native page-ins are kept separate from legacy system measurements of uncertain scope. Summed fault-service times can overlap and do not measure UI blocking. |
| Disk | Kernel completed-request timing is not end-to-end file-operation latency. Read/write PDH latencies are separate; directions with no completed requests or unavailable request counts remain unavailable, not fabricated zero. Sizes and rates everywhere auto-scale through KB/MB/GB/TB (1024-based, like Explorer and Task Manager); raw bytes and bits are never shown. CSV export uses fixed MB and MB/s columns. Per-process rates, event/s and driver rates use measured kernel-drain durations, not an assumed one-second timer. |
| Network | Machine-wide interface rates and foreground-process selected-flow rates have different scopes. Flow rates use five one-second buckets, so boundary rates are approximate; flow PID is reported separately from frame PID. TCP EStats uses the exact owner and connection tuple, and expires stale probes. |
| RTT / variation / retransmission | TCP RTT is Windows' estimator, not ICMP or one-way delay. TCP RTT variation is not a +/- confidence interval. UDP packet-pair timing/spacing deviation is heuristic, not protocol RTT. Retransmissions/outgoing data segments is not packet-loss probability; no outgoing data means the ratio is unavailable. |
| Drivers / timer wake | DPC/ISR time and overlap identify observed interrupt work, not which app was blocked. Driver totals span CPUs and do not identify the driver responsible for the busiest CPU. Timer wake delay measures the companion's own diagnostic thread, including delivery and scheduling. |
| File-system filters | Callback durations are wall time inside the filter, including waits; they add latency to the intercepted operation but are not necessarily CPU. Only pre-operation callbacks can name the process that issued the I/O; post-operations run in arbitrary context. |
| CPU temperature and power limits | Package temperature/power sensors are optional app-owned providers with platform/driver limitations. Windows package energy meters take priority for power. Missing sensors are unavailable, not zero. Firmware thermal/PPT/TDC/EDC limits are not inferred from temperature, TDP or Windows performance ceilings. Legacy recordings retain their original source-specific fields; the current native path does not reproduce every legacy AMD/board metric. |
| Core clocks, board sensors, WHEA | Reported Windows frequency is distinct from active/effective APERF/MPERF clocks; it is never substituted into an active-clock diagnosis. Sensor arrays without explicit processor identities are not assigned to logical processors. Board monitoring/control is capability-specific. WHEA comes from Microsoft-Windows-WHEA-Logger events; direct MCA access is not assumed under Hyper-V/VBS. |
| Monitor view | Disk and network activity are kernel ETW bytes averaged over a rolling 60 s window (shown as KB/s, MB/s, ...), like Resource Monitor; file rows are per file object. The memory bar comes from the Memory PDH counters plus installed RAM; in use = total - modified - standby - free. Handles are named handles only, resolved with a timeout so pipes cannot hang the collector; the manager's own handles are excluded. TCP loss is retransmitted / sent segments over the connection's life, not current loss. Firewall status asks Windows Defender Firewall whether the image may listen on that port and protocol. |
| Collector coverage | Native failure, lost ETW events, unsupported sensors, stale readings and missing processes are coverage gaps, not healthy zeros. Allocation accounting is not physical GPU-memory residency; clocks, limit flags and vendor temperatures are not calibrated measurements of every component. |

Regression and installed-service checks establish units, native layouts, timing, attribution and failure handling; they do not establish a blanket percentage accuracy or hardware sensor calibration. Historical disk/network evidence retains its original per-sample semantics rather than silently reinterpreting older recordings as rates.

## Requirements and limitations

- Releases target Windows x64 and require the .NET 11 Desktop Runtime. The
  application and releases are unsigned; Windows may warn before running them.
- **Runs elevated** (kernel ETW needs it). The manifest requests administrator rights.
- Frame and hitch analysis covers **DirectX (DXGI) apps only**. Vulkan and OpenGL apps still get the process, driver and input columns.
- Grey (context) causes are correlation, not proof; orange causes are measured overlap.
- A busy thread with GPU-dominant timing is not automatically labeled the bottleneck; neither timing ratio proves a cause.
- Measured cost (A/B, 2×60 s each, COD running): about **3.5% of one core** (~0.1% of the machine), working set ~205 MB. The per-process GPU and network columns add about +0.2% of a core (PDH sampling is 2.3 ms/s) and ~15 MB.

## Install

Install the [Windows x64 .NET 11 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/11.0).
Then download `ResponsivenessManager-win-x64.zip` from
[Releases](https://github.com/Slade122/ResponsivenessManager/releases), extract it
to a dedicated folder, and run `ResponsivenessManager.exe`. Keep the extracted
files together.

## Build

```powershell
dotnet test tests\ResponsivenessManager.Tests -p:Platform=x64
dotnet publish src\ResponsivenessManager -p:PublishProfile=win-x64
```

Output: `src\ResponsivenessManager\bin\publish\win-x64\ResponsivenessManager.exe` (self-contained Windows App SDK; requires the .NET 11 runtime). The publish profile precompiles with ReadyToRun: the window appears in 623 ms instead of 701 ms, startup CPU is 9% lower, and private memory is about 6 MB higher (A/B, 8 alternating runs). `dotnet build` still works for development, but its output is JIT-only.

GitHub Actions builds on pushes and pull requests and runs a hosted test suite.
Hardware, interactive-desktop, and privileged native tests are excluded from that
suite; see the workflow for the exact exclusions. Pushing a `vMAJOR.MINOR.PATCH`
tag builds and publishes the corresponding Windows x64 release.

Window size, position and maximized state are saved within a second of changing, so they survive crashes and forced exits.

Debug hook: if `RM_DEBUG_SNAPSHOT` is set to a path containing `{0}`, the app cycles through its views and renders each one to a PNG. This lets the UI be verified without bringing the window to the front.
