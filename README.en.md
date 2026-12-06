# MemStress — Windows Memory Stress Test

[中文](README.md) | **English**

A memory stress test tool for Windows: graphical interface, structured error logging, MIT licensed.

[![release](https://img.shields.io/github/v/release/guagua159/MemStress)](https://github.com/guagua159/MemStress/releases/latest)

## Why this exists

Two concrete things led to building it:

- **TM5 (TestMem5) and MemTestPro have not been updated in a long time.** They are the
  memory testing tools the overclocking community reaches for most, but both projects
  are effectively unmaintained — when a new platform, new memory or a new problem shows
  up, there is no expecting them to handle it.
- **Tools like MemTest86 are cumbersome to use.** You have to prepare a UEFI boot stick,
  reboot into the test environment, drive a text interface, and then find a way to turn
  the results into text you can paste into a forum post.

So what this project aims to do is: take memory stress testing and redo it in a more modern way, as an optional alternative to TM5 or MemTestPro.

## What it does

Continuously reads and writes a region of memory, verifies it byte by byte, and records
where and how it went wrong — so you can judge whether a set of memory settings is stable.

A timing problem often does not show up immediately; it tends to appear under sustained
load, or as "the test passed but the game crashed".

## Features

- **8 fault models**, byte-by-byte verification. Every error is logged with block index, offset, absolute address, expected value and actual value.
- **Runs inside Windows** — no reboot into a UEFI test environment.
- **The report distinguishes pass / fail / not tested.** An unreadable event log says "not monitored"; an unfinished cross-check says "cannot determine". Neither is written as "pass".
- **WHEA monitoring** brings hardware-corrected errors into the verdict.
- Optional **y-cruncher cross-check** covers what pure memory verification cannot reach.
- English and Chinese UI, and a report you can paste straight into a forum post or support ticket.

## Typical use

- You have just enabled XMP / EXPO or changed memory timings, and want to know whether that is stable;
- You want a quick screen before running TM5 — or the other way round, screening here and double-checking with another tool;
- You need a report with error addresses and error contents, to explain a problem in a forum thread or a support ticket;
- You want a cross-check: y-cruncher on top of pure memory verification.

## Installation

Download the latest [`MemStress-*-win-x64.zip`](https://github.com/guagua159/MemStress/releases/latest), extract it anywhere, and double-click `MemStress.exe`.

**The .NET 10 Desktop Runtime is required** (.NET Desktop Runtime 10.0).
Without it, double-clicking gives you `You must install .NET to run this application.`

Download: on [Microsoft's page](https://dotnet.microsoft.com/en-us/download/dotnet/10.0), find the "Run desktop apps" section and get the x64 **.NET Desktop Runtime**.

Two things to note:

1. The plain ".NET Runtime" is not enough — that one is for console programs. This is a GUI app and needs the Desktop Runtime.
2. It must be version 10.x.

To check whether it is installed:

```bash
dotnet --list-runtimes
```

The output should include `Microsoft.WindowsDesktop.App 10.x.x`.

Building from source needs the .NET SDK 10.x (the SDK already includes the runtime, so nothing extra to install):

```bash
dotnet build src/MemStress/MemStress.csproj
```

The build output lands in the repository root.

## Usage

1. Pick a profile (default "Quick"), set the duration (whole minutes)
2. Click "Start Test"

Memory usage is fixed at **75% of physical RAM**,This ratio was measured not to trigger system paging while keeping good coverage.
The UI no longer shows a pass counter: tests run by duration and finish naturally when
the set time elapses.

The UI shows elapsed time, throughput, total I/O and error count as it runs.

**No administrator rights required** — just double-click and run.

Details, per-profile pattern coverage, and using it while tuning timings: [Wiki](https://github.com/guagua159/MemStress/wiki).

## Output

Each test creates a session folder under `logs\`:

| File | Contents |
|---|---|
| `report.md` | Verdict, parameters, error table, WHEA |
| `errors.csv` | Error details, opens directly in Excel |
| `errors.jsonl` | Same, as JSON Lines |
| `session.json` | Machine info, parameters, version |
| `run.log` | Process log |

The "Report" tab shows it in the app.

## Reading the result

1. **Any memory error** → fail. If errors cluster on one block and offset, suspect that address's DRAM chip or timing parameters first.
2. **Zero memory errors but a WHEA-Logger event** → still fail.
   - `17`: a corrected hardware error, often on a PCIe root port.
   - `47`: a corrected memory/machine check (Component: Memory).
   - `18` / `46`: the uncorrected versions — more serious.

   Correction is not free: a normal baseline rate is fine, but a climbing rate means margin is draining away.
3. **Test aborted** → no verdict, only evidence.
4. **Everything passed** → means "no errors found in this configuration", which is not the same as the memory being reliable; cross-check with another tool.

## Known limits

- Every pattern covers the whole block; no sampling truncation. (Early walking-ones only tested the first 32 MiB of each block; it now walks the entire block.)
- Only memory the user-mode allocator can reach is testable; kernel and reserved regions are not.
- On DDR5, on-die ECC corrects single-bit errors inside the memory chip without reporting them to the system. Some weak cells can therefore stay hidden, so "zero errors" is weaker evidence on DDR5 than on DDR4.
- It cannot tell you which DIMM is at fault. The address-to-slot mapping is not exposed to user-mode code, so locating a bad stick means swapping sticks and retesting.
- Temperature-related instability needs a GPU load or a long run to reproduce.
- It changes no system settings, installs no drivers and requires no reboot.

## References

- [MemTest86's official algorithm notes](https://www.memtest86.com/tech_memtest-algoritm.html) — the basis for this tool's patterns and parameters.
- [RunMemtestStartup](https://github.com/rictirse/RunMemtestStartup) (rictirse) — launcher and SMBIOS collection approach.
- [y-cruncher](https://www.numberworld.org/y-cruncher/) (Mysticial) — the non-cached workload used for cross-checking.
- Public community memory-parameter configs from `extreme@anta777` and `absolutnew`.

## Wiki

[中文](https://github.com/guagua159/MemStress/wiki/Home) | [English](https://github.com/guagua159/MemStress/wiki/Home-en)

- [Usage guide](https://github.com/guagua159/MemStress/wiki/Usage-en) — the full guide: prerequisites, step-by-step operation, how to use each feature
- [Tuning timings](https://github.com/guagua159/MemStress/wiki/Tuning-en) — the four-step workflow and how to read the errors
- [Test patterns](https://github.com/guagua159/MemStress/wiki/Patterns-en) — what each of the 8 fault models stresses
- [FAQ](https://github.com/guagua159/MemStress/wiki/FAQ-en) — memory usage display, CPU utilisation, report states, log cleanup
- [Command line](https://github.com/guagua159/MemStress/wiki/CLI-en) — all self-test flags, CI integration

## Contributing

This is currently maintained by one person, and other people are welcome to join:

- **Report a problem**: open an [Issue](https://github.com/guagua159/MemStress/issues) and attach the `report.md` and `errors.csv` from the matching session folder under `logs\` — that saves a lot of back and forth.
- **Suggest an improvement**: anything that feels awkward is fair game. Interface behaviour, report format, new test patterns.
- **Change the code**: MIT licensed — [fork it](https://github.com/guagua159/MemStress/fork) and open a PR. The environment setup, code layout, and the verification checklist to run after a change are all in [Wiki: Contributing](https://github.com/guagua159/MemStress/wiki/参与开发).
- **Translate**: the UI is already English and Chinese; interface text in other languages is welcome too.

## License and disclaimer

[MIT](LICENSE). Third-party tools such as y-cruncher are obtained by the user and are not distributed with this repository. If third-party binary files (a kernel driver, say) ever become necessary, the maintainer's agreement comes first before deciding how to distribute them.

A stress test keeps memory and CPU at full load for a long time, which can destabilise the system or cause data loss. Please assess the risk yourself.
