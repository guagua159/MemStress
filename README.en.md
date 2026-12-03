# MemStress — Windows Memory Stress Test

[中文](README.md) | **English**

A **Windows memory stress test tool** built with .NET 10 + WPF: graphical interface, structured error logging, zero NuGet dependencies, MIT licensed.

[![release](https://img.shields.io/github/v/release/guagua159/MemStress)](https://github.com/guagua159/MemStress/releases/latest)

## For memory overclockers

**One clean pass does not mean stable, and an hour without errors does not mean it will survive a game.**

The hard part of memory overclocking is not "run it once". It is telling whether this run was **actually stable or just lucky**. This tool exists to give you evidence you can act on while you iterate on timings — not a bare "PASS".

**It runs inside Windows, no reboot into UEFI.** You can keep using the machine while it runs, and paste the report straight into a forum thread instead of rebooting into a test USB with an English-only UI.

**Errors are reported down to the byte, so you can see which block and which bit:**

| What the report gives you | Why it matters when tuning timings |
|---|---|
| Block index, in-block offset, absolute address | Errors clustering in one address range usually points at a bad region or address decoding; errors spread across the whole range point more at timings / voltage / IMC |
| Expected vs actual value | Lets you work out how many bits flipped and which ones; comparing the two also tells you whether the error went 0→1 or 1→0 |
| Timing (how long before the first error) | Errors within seconds means the timing margin is already thin; errors only after tens of minutes points more at temperature or a cumulative effect |
| Which patterns caught it | Only one pattern failing suggests a data- or access-pattern-sensitive fault; every pattern failing suggests something global |
| WHEA records | Hardware-corrected errors count toward the verdict too, not just what software observed |

**Design choices aimed at the overclocking workflow:**

- **8 fault models that each stress something different** — this is not the same test run eight times. `ModuloX` deliberately steps around the write buffer and cache, because algorithms that read straight back miss an entire class of errors. `Retention` writes, leaves the memory idle, then reads it back, which is the only way to catch **insufficient refresh / weak retention** — the classic symptom of pushing tREFI too far, and structurally unreachable by the other patterns. The first 7 are grouped into profiles automatically; `Retention` needs several minutes of idle time, so you **tick it and run it on its own**.
- **The report distinguishes pass / fail / not tested.** When the WHEA event log cannot be read it says "not monitored", not "no events"; when the cross-check did not complete it says "cannot determine", not "pass". While tuning timings a false "pass" is worse than an error.
- **Cross-checks against y-cruncher** to cover what pure memory verification cannot reach.
- **Stop after N errors** — useful when you want a quick answer on whether a setting is viable, instead of running the full duration every time.
- English and Chinese UI, and a report you can paste straight into a forum post or support ticket.

## What it does

It repeatedly reads and writes a percentage of your memory that you specify, using 7 fault models, then reads the data back and compares it byte by byte. Any mismatched bit is logged with the block index, in-block offset, absolute address, expected value and actual value.

An optional external tool cross-check covers what pure memory verification cannot reach; WHEA monitoring brings hardware-corrected errors into the verdict as well.

**The report distinguishes three states — pass / fail / not tested.** When the WHEA event log cannot be read it says "not monitored", not "no events". When the cross-check did not complete it says "cannot determine", not "pass".

## Installation

### Option 1: download a release (recommended)

Download the latest `MemStress-*-win-x64.zip` from [Releases](https://github.com/guagua159/MemStress/releases/latest), extract it anywhere and double-click `MemStress.exe`. No .NET SDK and no build required.

**You must install the .NET 10 Desktop Runtime first** (.NET Desktop Runtime 10.0).

Without it, double-clicking shows `You must install .NET to run this application.`

Download page (Microsoft official): https://dotnet.microsoft.com/en-us/download/dotnet/10.0

On that page, under "Run desktop apps", download the x64 installer for the **.NET Desktop Runtime**.

Two things to note:

- The plain ".NET Runtime" is not enough — that is for console apps. This is a GUI app and needs the **Desktop Runtime**.
- The version must be **10.x**. 8.x or 9.x will not run it.

To confirm it is installed, open a command prompt and run:

```
dotnet --list-runtimes
```

The output should contain a line starting with `Microsoft.WindowsDesktop.App 10.`.

### Option 2: build from source

Requires .NET SDK **10.x** (10.0.100 or newer).

```bash
dotnet build src/MemStress/MemStress.csproj
```

The build output lands in the repository root; double-click `MemStress.exe` to run. This route does not need the Desktop Runtime installed separately — the SDK includes it.

### Enabling large pages (optional, needs administrator)

Whichever route you use, running as administrator is recommended so that large pages (2 MB) are available and coverage is higher. Running without elevation falls back to 4 KB pages automatically; both the UI and the report state which allocation was actually used.

```
secpol.msc → Local Policies → User Rights Assignment → Lock pages in memory → add your user → sign in again
```

## Usage

### Using it while tuning timings

A workflow for memory overclockers — **screen fast first, then confirm over a long run**:

1. **Screen**: pick the "Quick Check" profile, set "Stop after N errors" to `1`, run for a few minutes. If it errors, your margin is already thin — **don't run the full duration yet**, look at where the errors land. If it's clean, continue.
2. **Locate**: read the error table in the report.
   - Errors **clustered in a few blocks / one address range** → usually a bad region or an address-decoding problem, not a timing issue;
   - Errors **spread across the whole range** → more likely a timing, voltage or IMC margin problem;
   - **Errors within seconds** → the timing margin is already thin; consider loosening tCL/tRCD/tRP or raising DRAM voltage;
   - **Errors only after a long run** → more likely temperature or a cumulative effect; check cooling and `tREFI`.
3. **Confirm**: set "Stop after N errors" back to 0, pick the "Deep" or "Thorough" profile, and let it run for a few hours. When tuning timings, **re-run after every change** — adjusting one parameter can mask a problem with another.
4. **Cross-check**: tick "Run y-cruncher cross-check after the test". Pure memory verification cannot reach CPU-side or some controller behaviour; y-cruncher covers that gap. Only treat a setting as stable once both pass.

**A few things people get wrong:**

- **Don't judge timing headroom with the "Standard" profile.** It only runs 4 patterns and misses `ModuloX` (which steps around the write buffer and cache) and `Retention` (insufficient refresh) — and those are exactly the ones behind "passes the test, crashes in a game". The "Thorough" profile covers the first; **the second needs "Retention test" ticked and run on its own**.
- **Be extra careful on DDR5**: on-die ECC silently corrects single-bit errors inside the memory chip without telling the system, so "zero errors" is **weaker evidence on DDR5 than on DDR4**. DDR5 users should soak longer.
- **If you changed the chunk size by hand, remember you can undo it**: enter **0** to hand it back to auto, or click "Back to auto".

### Basic flow

1. Pick a profile (default "Standard")
2. Adjust the memory percentage (default 85% of available memory)
3. Click "Start Test"

While the test runs, the UI shows elapsed time, throughput, total I/O, passes and error count in real time. Errors found appear in the table below.

**Passes and duration are mutually exclusive**: whichever one you fill in, the other is greyed out and shows 0, so there is no confusion about "I filled in both but only one took effect". Editing is never interrupted (you can clear and retype freely); the value applies when you press **Enter** or click elsewhere. To hand control to the other field, set the current one to 0 and press Enter.

**"Stop after N errors"** defaults to 0, meaning never stop automatically — the run continues until the duration or pass count is reached. Set it to 1 to stop on the first error, which is good for quickly judging whether a set of parameters is usable at all; a larger number lets you collect a few errors to see their distribution without letting an error storm flood the machine. The same value can be set from the command line with `--stop-on-errors N`.

**"Chunk size MiB"** is filled in automatically from your hardware, with the reasoning shown underneath (available memory, physical core count, L3 size, how many blocks it can split into). Chunk size affects two things at once: the block count determines how many workers can run concurrently, and a chunk smaller than L3 means the read-back hits cache and never reaches DRAM.

The value is remembered: if the hardware has not changed, the next launch reuses the previous value; it is recalculated only when the CPU or memory changes. You can of course set it yourself, and once you do, your number is always used (across restarts too). To hand it back to the automatic calculation, set this field to **0**.

### Profiles

| Profile | Patterns | Notes |
|---|---|---|
| Quick | 2 | Shortest; for a first sanity check |
| Standard | 4 | Default; everyday use |
| Deep | 6 | Covers more fault types |
| Thorough | 7 | Most comprehensive; noticeably slower |

### UI language

The interface ships in Chinese and English. On startup it follows your system UI language: any Chinese variant gets Chinese, everything else gets English. The dropdown in the top-right corner switches it at any time; the switch takes effect immediately and the choice is remembered (stored in `ui-lang.txt` next to the executable). The language names "中文 / English" are always written in their own language, so you can find your way back to Chinese even while the UI is in English.

The report body follows the UI language, but field labels (the verdict line, coverage line, etc.) always stay in Chinese so that both languages parse identically.

This README also has a Chinese edition: [README.md](README.md). The two mirror each other — please keep them in sync when editing (the Chinese one is the default shown on the repository page).

### Tabs

| Tab | Contents |
|---|---|
| Stress | Parameters, live metrics, error table |
| Report | Verdict and details, open log folder |
| y-cruncher | External tool discovery and execution |
| Method & Limits | Verdict rules, known limits, references |

The process record is written to `run.log` in the session folder rather than occupying its own tab — it is for after-the-fact diagnosis, not something to watch while the test runs. When the tool itself has a problem (log not writable, external tool failure), the report's "diagnosis" section explains why and gives that file's path.

### Test patterns

7 patterns, each aimed at a class of memory fault. A profile selects several of them.

| Pattern | What it does |
|---|---|
| MovingInversion | Write A → write ~A → read back, moving through the whole block |
| AddressAsData | Write the in-block offset and verify it; exercises address decoding |
| RandomFill | Seeded random byte stream, compared over the whole block; widest coverage |
| BlockCopy | Neighbouring blocks copied into each other, then verified |
| WalkingOnes | A single bit walks through each byte, verified as it goes |
| Checkerboard | Alternating 0x55/0xAA fill |
| ModuloX | Access order spread by a modulus; catches errors hidden by cache |

## Output

Each run creates a folder `logs\<timestamp>-<mode>\` containing:

| File | Contents |
|---|---|
| `session.json` | Machine info, NUMA, large-page granularity, parameters, version |
| `errors.csv` | One row per error; opens directly in Excel |
| `errors.jsonl` | Same data, JSON Lines format |
| `report.md` | Exported report: verdict, machine info, error details, reasoning |
| `run.log` | Line-by-line process record: start, allocation, stop, external tools, parameter fallbacks |

The report is generated automatically when a run ends and written to `report.md` — no button to press. A banner appears in the UI; if the verdict is not a pass, the app switches to the report tab automatically. On a normal finish or a manual stop it does not switch, so it does not interrupt whatever you were reading.

Session folders are pruned automatically so they do not pile up into the tens of thousands over time: the last 50 GUI runs are kept, and each self-test kind keeps 10–20. Older ones are deleted first. `logs\dumps` (crash dumps) is untouched, and neither are folders you put there yourself.

## External tools (optional)

The program downloads no third-party binaries. Fetch what you need yourself and drop it into `tools\<id>\`.

| Tool | Purpose | Official site |
|---|---|---|
| y-cruncher | Non-cached workload; complements verification of the memory controller and cache hierarchy | https://www.numberworld.org/y-cruncher/ |

Lookup order: a manually specified path → `tools\<id>\` → common install locations on the machine (`C:\Tools`, `C:\Program Files`, `C:\y-cruncher`). A tool already installed elsewhere does not need to be moved.

### y-cruncher presets

| Preset | Algorithms | Per test | Time limit | Memory |
|---|---|---|---|---|
| Quick Check | N63 + VT3 | 60 s | 15 min | 70% of physical |
| Standard | FFTv4 + N63 + VT3 | 120 s | 1 h | 85% of physical |
| Deep Resident | FFTv4 + N63 + VT3 | 300 s | 4 h | 90% of physical |

Pick a preset on the y-cruncher tab and click Run; arguments are computed from physical memory automatically.

Stopping cleans up only the process this run started — a y-cruncher you launched yourself outside the app will not be killed.

## Reading the result

- **Any memory error** → fail. If errors cluster on one block and one offset, suspect that address range or the timing parameters first.
- **Zero memory errors but a WHEA event** → still fail.
- **Test aborted** → no verdict, only evidence.
- **Everything passed** → means "no errors found in this configuration", which is not the same as the memory being reliable.

## Two things you will see while it runs (neither is a fault)

Once a test is going, two readings often make people think it is not really testing. Both are expected.

### Task Manager shows only a few dozen MB of memory

**Why**: the tool prefers large pages (2 MB), and **large pages are not counted in the process working set** — which is exactly what Task Manager's "Memory" column reads.

Measured comparison (with about 2.4 GiB allocated):

| Task Manager column | Shows |
|---|---|
| Memory (working set) | roughly 54 MB |
| Commit size (private bytes) | roughly 2400 MB ← this one reflects the real allocation |

To see the real figure, add the **Commit size** column in Task Manager, or watch the overall memory graph on the Performance tab. The tool's own "System" card and the report state the actual allocation, so you can compare.

### CPU sits at 50% and the fan does not spin up

**Why**: this is a memory-bandwidth-bound workload, not a compute-bound one.

- The engine starts one worker per **physical** core (8 physical / 16 logical here), so total utilisation lands around 50%. Skipping SMT is deliberate: for memory testing hyperthreading only slows the siblings down, and MemTest86 disables it by default too.
- The hot loop is just "vector read → compare → write". The bottleneck is DRAM, not the execution units. At a measured throughput in the low tens of GiB/s, more than half the memory bandwidth is already in use while most of the CPU's execution capacity is idle.
- Compare with Prime95 and similar CPU burners, which run dense floating-point/AES work, draw close to TDP and audibly ramp the fan. This tool draws and heats far less.

**How to confirm it is really running**:

1. Task Manager → Performance → CPU → right-click and switch to the "Logical processors" view. You should see **half the cores busy and half idle** (physical cores and their SMT siblings come in pairs). All idle would mean it really is not running.
2. The throughput the tool reports, multiplied by two (one read pass, one write pass), should approach more than half your memory bandwidth.
3. The session folder has a complete `run.log`, and `errors.csv` has at least the header row.

If you want the CPU loaded hard enough to hear the fan, run the y-cruncher cross-check — that one is genuinely compute-heavy.

## Known limits

- If large pages are unavailable it falls back to 4 KB pages; coverage drops and both the UI and the report say so.
- Only memory the user-mode allocator can reach is testable; kernel and reserved regions are not.
- Temperature-related instability needs a GPU load or a long run to reproduce.
- It changes no system settings, installs no drivers and requires no reboot.
- On DDR5, on-die ECC corrects single-bit errors inside the memory chip without reporting them to the system. Some weak cells can therefore stay hidden, so "zero errors" is weaker evidence on DDR5 than on DDR4.
- It cannot tell you which DIMM is at fault. The address-to-slot mapping is not exposed to user-mode code, so locating a bad stick means swapping sticks and retesting.

## Command-line self-test

For verifying that the program itself works. Exit code `0` means pass, `2` means fail:

```bash
# Basic run: 8 seconds, 20% of available memory
MemStress.exe --selftest --seconds 8 --percent 0.2

# Error path: corrupt one byte on purpose, verify all three logs see it
MemStress.exe --selftest --seconds 8 --percent 0.2 --inject-error

# External tool orchestration path
MemStress.exe --toolselftest

# WHEA parsing and verdict path
MemStress.exe --wheaselftest

# Tool discovery: list found tools and the directories searched
MemStress.exe --toolscan

# y-cruncher log parsing and failure detection
MemStress.exe --yctailtest

# CSV escaping and log-write failure fallback
MemStress.exe --p0test
```

`--selftest` uses a memory percentage of 0.2 by default, so it will not grab 85% of your RAM.

## Repository layout

```
MemStress\
├─ MemStress.exe          build output; double-click to run
├─ src\MemStress\         source code
├─ scripts\               test and verification scripts
├─ logs\                  one session folder per run (not tracked)
└─ tools\                 drop-in location for external tools (not tracked)
```

## License and disclaimer

[MIT](LICENSE) — free and open source. Third-party tools such as y-cruncher are obtained by the user and are not distributed with this repository.

A stress test keeps memory and CPU at full load for a long time, which can destabilise the system or cause data loss.
**Assess the risk yourself.**
