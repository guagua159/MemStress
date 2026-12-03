# MemStress — Windows Memory Stress Test

[中文](README.md) | **English**

A memory stress test tool for Windows: graphical interface, structured error logging, zero NuGet dependencies, MIT licensed.

[![release](https://img.shields.io/github/v/release/guagua159/MemStress)](https://github.com/guagua159/MemStress/releases/latest)

## Features

- **8 fault models**, byte-by-byte verification. Every error is logged with block index, offset, absolute address, expected value and actual value.
- **Runs inside Windows** — no reboot into a UEFI test environment.
- **The report distinguishes pass / fail / not tested.** An unreadable event log says "not monitored"; an unfinished cross-check says "cannot determine". Neither is written as "pass".
- **WHEA monitoring** brings hardware-corrected errors into the verdict.
- Optional **y-cruncher cross-check** covers what pure memory verification cannot reach.
- English and Chinese UI, and a report you can paste straight into a forum post or support ticket.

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

1. Pick a profile (default "Standard"), adjust the memory percentage (default 85% of available memory)
2. Click "Start Test"

The UI shows elapsed time, throughput, total I/O, passes and error count as it runs.
"Passes" and "Duration" are mutually exclusive — filling one greys out the other.

**Run as administrator** if you can: that enables large pages (2 MB), which improves coverage.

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

- **Any memory error** → fail.
- **Zero memory errors but a WHEA event** → still fail.
- **Test aborted** → no verdict, only evidence.
- **Everything passed** → means "no errors found in this configuration", which is not the same as the memory being reliable.

## Known limits

- If large pages are unavailable it falls back to 4 KB pages; coverage drops and both the UI and the report say so.
- Only memory the user-mode allocator can reach is testable; kernel and reserved regions are not.
- On DDR5, on-die ECC corrects single-bit errors inside the memory chip without reporting them to the system. Some weak cells can therefore stay hidden, so "zero errors" is weaker evidence on DDR5 than on DDR4.
- It cannot tell you which DIMM is at fault. The address-to-slot mapping is not exposed to user-mode code, so locating a bad stick means swapping sticks and retesting.
- Temperature-related instability needs a GPU load or a long run to reproduce.
- It changes no system settings, installs no drivers and requires no reboot.

## Wiki

[中文](https://github.com/guagua159/MemStress/wiki/Home) | [English](https://github.com/guagua159/MemStress/wiki/Home-en)

- [Usage guide](https://github.com/guagua159/MemStress/wiki/Usage-en) — the full guide: prerequisites, step-by-step operation, how to use each feature
- [Tuning timings](https://github.com/guagua159/MemStress/wiki/Tuning-en) — the four-step workflow and how to read the errors
- [Test patterns](https://github.com/guagua159/MemStress/wiki/Patterns-en) — what each of the 8 fault models stresses
- [FAQ](https://github.com/guagua159/MemStress/wiki/FAQ-en) — memory usage display, CPU utilisation, report states, log cleanup
- [Command line](https://github.com/guagua159/MemStress/wiki/CLI-en) — all self-test flags, CI integration
- [Large pages](https://github.com/guagua159/MemStress/wiki/LargePages-en) — what they are, how to enable them, what they buy you

## License and disclaimer

[MIT](LICENSE). Third-party tools such as y-cruncher are obtained by the user and are not distributed with this repository.

A stress test keeps memory and CPU at full load for a long time, which can destabilise the system or cause data loss. Please assess the risk yourself.
