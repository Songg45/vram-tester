# VRAM Tester

A 64-bit Windows desktop and command-line tester for discrete AMD and NVIDIA GPUs. Both use the same Direct3D 12 engine to write and compare **every bit of every allocated test buffer**. A full pass runs 74 patterns, and each bit is tested as both zero and one.

**Coverage limit.** Windows gives applications [GPU virtual addresses](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/gpu-virtual-memory-in-wddm-2-0). Windows and the driver control physical placement, reserved memory, and [residency](https://learn.microsoft.com/en-us/windows/win32/direct3d12/residency). Even a successful run cannot certify every physical cell, rule out intermittent faults, or identify a specific memory chip. The percentage compares the allocation size with the dedicated capacity reported by DXGI. It does not measure physical coverage.

## Screenshots

During a full test, the dashboard shows which blocks have been written and checked, the current pattern, and the GPU temperature.

![VRAM Tester checking pattern 26 of 74 across 6,664 MiB, with live GPU temperature and progress](docs/screenshots/live-test.png)

| Full test passed | Fault check with deliberate errors |
| --- | --- |
| ![All 105 blocks passed with zero GPU and CPU mismatches](docs/screenshots/completed-test.png) | ![Two pink blocks and a selected error sample with the changed bits highlighted](docs/screenshots/fault-check.png) |
| All 74 patterns passed across 6,664 MiB. | Both checkers detected all 38 bits deliberately changed by **Fault check**. |

## Run

Extract the ZIP and double-click **VRAM Tester.exe**. Keep `vram-engine.dll` next to it. Select a card, choose **Full** or **Quick**, and click **Start test**. **Stop test** leaves the partial results visible. **Save report** writes the test configuration, result, peak temperature, per-block counts and sample errors to a text file.

Save your work and close GPU-heavy applications first. This is a memory stress test. An unstable GPU can reset the graphics driver or hang the system. The program only writes to buffers it allocates and does not change clock speeds, voltages or driver settings.

### Dashboard

- **Memory coverage** shows an estimate before starting, then one tile per allocated buffer, up to 64 MiB each. Tiles can represent different sizes. Hover to see the logical range and comparisons completed. Blue means written, cyan means checked for that pattern, and green means all requested comparisons passed. Pink marks a block that reported a mismatch at any point in this run.
- **GPU temperature** samples the selected card once per second. The graph shows up to 60 seconds, and the test peak belongs to the current or most recent run. This is the [main GPU sensor reported by Windows](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-_d3dkmt_adapter_perfdata). VRAM junction temperature can differ. If the driver provides no usable reading, the dashboard shows “Sensor unavailable” and testing can continue.
- **Progress** measures the fraction of planned write and verification bytes completed across all passes. CPU readback and retention delays can make some steps take longer. The display includes elapsed time, the current pattern and its checked MiB.
- **Error details** keeps GPU and CPU counts separate. Click a pink tile to locate a sample, or select a row to highlight the changed bits in its 32-bit word. Bit 31 is on the left. The final column counts all bit differences in that block for that pattern and checker. The table and report keep the first 2,000 samples, one per failing block, pattern and checker. All mismatches contribute to totals.
- **Fault check** intentionally changes four words in 65 MiB of test buffers. Select it and click **Inject** to see the error display. A successful check shows 38 changed bits on each checker. These deliberate differences are separate from normal test results. The console self-test below includes extra checks.

The dashboard tests one selected card at a time. To test all eligible cards sequentially, use the console.

### Console

Double-click **vram-tester.exe** for the interactive console, or open PowerShell in the extracted directory. Press **Ctrl+C** to stop a test.

```powershell
.\vram-tester.exe --list
.\vram-tester.exe --self-test
.\vram-tester.exe --run
```

Use an index from `--list` to select a single card. These examples assume index 0.

```powershell
# Quick check of exactly 1 GiB
.\vram-tester.exe --run --gpu 0 --quick --mib 1024

# Three full passes with a 100 ms pause between writing and checking each pattern
.\vram-tester.exe --run --gpu 0 --passes 3 --hold-ms 100

# Also read back every pattern and compare it independently on the CPU
.\vram-tester.exe --run --gpu 0 --cpu-all

# Request the available local budget with no extra margin for budget changes
.\vram-tester.exe --run --gpu 0 --reserve-mib 0

# Keep a text log of the results
.\vram-tester.exe --run --gpu all 2>&1 | Tee-Object -FilePath .\vram-results.txt
```

### Selecting a size

By default the tester uses the smaller of dedicated capacity and the [DXGI local memory budget](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_4/ns-dxgi1_4-dxgi_query_video_memory_info), subtracts current process usage and leaves **512 MiB** spare. This per-process budget can differ from the amount of free memory shown by other tools. A smaller margin increases the chance of stuttering or an incomplete run. Set `--reserve-mib N` to change it.

The tester requests residency in chunks up to 64 MiB, declining over-budget allocations. Automatic sizing can shrink to fit. With `--mib N` it must allocate exactly that many MiB or return an error. The tester samples local usage and budget between phases and stops if usage falls below the allocation size or exceeds budget. Sampling cannot detect every temporary change of placement. A MiB is 1,048,576 bytes.

## Reading results

| Exit | Result | Meaning |
| --- | --- | --- |
| 0 | PASS | All requested comparisons completed without unexpected mismatches. Successful help, listing and self-tests also return 0. |
| 1 | FAIL | At least one unexpected data mismatch was observed. |
| 2 | ERROR or INCOMPLETE | Invalid arguments, unavailable device, insufficient memory, failed self-test, GPU reset, timeout or another incomplete operation. |
| 130 | Cancelled | The user interrupted the run. |

For multiple cards, review each result. Incomplete runs take precedence over mismatches in the exit code. GPU and CPU counts are reported separately because the same fault can appear in both. Counts accumulate observations over patterns and passes. A mismatch reports one example per failing pattern and checker, with its logical byte offset, expected word, observed word and XOR mask. Each set bit in the mask marks a difference. The offset counts bytes from the start of the test buffers.

If errors appear, save the output, reproduce with stock GPU settings and try `--cpu-all`. The GPU, driver and CPU readback path all participate. A single mismatch alone does not isolate the faulty component.

## What gets tested

The GPU fills **the entire allocation** before any verification of that pattern. Buffers stay allocated together throughout the run. Separate Direct3D 12 dispatches write and verify four 32-bit words per thread. Each group records completion and counts differing bits using XOR and population counts. The host rejects incomplete or inconsistent summaries.

| Patterns | Purpose |
| --- | --- |
| All zeros and all ones | Exercise both states at every bit position |
| Repeating A and 5 in hexadecimal | Alternate neighboring bit values |
| Low word address, folded address and both inverses | Distinguish locations across buffers, including offsets above 16 GiB |
| Mixed address and its inverse | Use a reproducible pass-dependent pattern and check the entire range again on the CPU |
| 32 walking ones and 32 walking zeros | Isolate each position in every 32-bit word against both backgrounds |

`--quick` runs the first 10 patterns. `--cpu-all` adds an independent CPU comparison for every pattern. `--passes N` changes the mixed pattern each pass. `--hold-ms N` delays verification after each fill to exercise data retention. Use `--help` for all switches.

### Self-test

`--self-test` uses a 64 MiB buffer plus a 1 MiB tail. It offsets the pattern calculation to cross the 16 GiB boundary without requiring that much hardware. After filling both buffers it changes four words at their ends. Both checkers must find 38 changed bits, then count all 545,259,520 bits in a deliberately inverted comparison. Finally both checkers must pass all 74 clean rewrites. The deliberate errors are excluded from the clean-run totals.

## Requirements and build

Use 64-bit Windows 10 or 11 with a current Direct3D 12 driver. The device must support `ID3D12Device3` and deferred residency. The tester skips software adapters, unified-memory graphics and linked multi-node adapters. It uses the same compute shaders for AMD and NVIDIA. Hardware validation so far covers an NVIDIA GeForce RTX 4060 Laptop GPU. AMD hardware validation remains open.

The desktop interface uses WPF and .NET Framework 4.8. To build from source use Visual Studio 2022 with Desktop development with C++, the .NET Framework 4.8 targeting pack, CMake 3.21 or newer, and a recent Windows SDK including `fxc.exe`. From the repository root run one of the following.

```powershell
.\build.ps1             # Release build and CPU/CLI tests
.\build.ps1 -GpuTests   # Also run bounded tests on all eligible GPUs
```

The build puts the GUI, engine DLL and standalone console in `build\Release` and packages them with this guide in `build\vram-tester-win-x64.zip`. The native binaries include the shaders and C++ runtime. For development, `--self-test --debug-layer` checks Direct3D diagnostics when Windows Graphics Tools is installed. The optional GPU checks exercise a hidden dashboard on the first eligible GPU and save its rendered views in `build`. Run `build\Release\GuiChecks.exe --full` after that build for a complete automatic-size GUI test.
