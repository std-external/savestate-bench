# SaveStateBench

An Everest mod that benchmarks Celeste save-state (savestate) performance of two practice tools on the same map and mod set:

- **SpeedrunTool (SRT)** — in-memory deep-clone savestates, background pre-clone.
- **muffinHacksV1** — in-memory deep clone + asynchronous disk mirror, background pre-warm.

The mod starts a configured map automatically, then drives save/load through the tools' own internal APIs, timing each call in-process and writing one JSON line per measured operation.

## How it works

- Hooks `OuiMainMenu.ctor` and starts `LevelLoader` for `BENCH_SID` / `BENCH_ROOM` after a short delay (a new save file is created if none exists; `AreaKey.LevelSet`'s static cache is pre-warmed to avoid an Everest thread race).
- On level begin it resolves the loaded savestate mod by reflection:
  - SRT: `SaveSlotsManager.StateManagerInstance.SaveStateImpl(true, out _)` / `LoadStateImpl(true, out _)` (TAS path: no freeze/wipe, fully synchronous).
  - muffinHacks: `StateManager.DoSave(Level, slot)` / `DoLoad(Level, slot, false)`, then `ReleaseFreeze(level, "bench")` outside the timed region.
- Each operation is timed with `Stopwatch`, together with `GC.GetTotalAllocatedBytes`, gen0/1/2 collection deltas and a settled heap measurement at the end.
- Warm-up cycles run first (JIT + first-save warm-up), then N measured cycles. Between operations the driver idles `BENCH_IDLE_FRAMES` frames so background pre-clone/pre-warm work can finish, as it does between presses in normal play.
- Results are appended to `BENCH_OUT` (JSONL); a run record includes all samples, medians/p95, entity/component counts, loaded mods, and the savestate mod's own counters.

## Environment variables

| variable | meaning |
|---|---|
| `BENCH=1` | enable the driver |
| `BENCH_TARGET` | `srt`, `muffin` or `auto` |
| `BENCH_SID` | map SID (e.g. `LumaCeleste/0/10-FarewellB`) |
| `BENCH_ROOM` | room name to start in (e.g. `j-fin`) |
| `BENCH_AREA` | vanilla area id (alternative to `BENCH_SID`) |
| `BENCH_CYCLES` / `BENCH_WARMUP` | measured / warm-up cycles |
| `BENCH_IDLE_FRAMES` | frames between operations (default 120 = ~2 s) |
| `BENCH_OUT` | JSONL output path |
| `BENCH_EXIT=1` | exit the process after writing the result |
| `BENCH_MUFFIN_PERSIST` / `BENCH_MUFFIN_PREWARM` | `0`/`1` override the muffin settings for A/B runs |
| `BENCH_SRT_PRECLONE` | `0`/`1` override SRT's `PreCloneEnabled` |
| `SRT_PROFILE=1` | enable SRT's compiled-in `SRT_PROFILE` segment logging (profiling build) |

## Build

```bash
dotnet build src/SaveStateBench.csproj -c Release \
  -p:CelesteRoot=/path/to/Celeste.app/Contents/Resources
```

Copy `everest.yaml` and `src/bin/Release/net8.0/SaveStateBench.dll` into `Mods/SaveStateBench/` (`DLL: bin/SaveStateBench.dll`).

## Measurements (macOS x86_64 under Rosetta 2, Apple M5 Pro)

Celeste 1.4 + Everest 1.6722. Same mod set for both sides (FrostHelper 1.81.2, CherryHelper 1.8.2, DJMapHelper 1.13.4), 15-20 measured cycles, 2 s idle between operations.

Farewell B-Side `j-fin` — 2227 entities / 3759 components:

| config | save median | save p95 | load median | load p95 | heap after GC |
|---|---|---|---|---|---|
| SRT, pre-clone on | 60.5 ms | 76.8 ms | 7.5 ms | 12.4 ms | 299 MB |
| SRT, pre-clone off | 58.8 ms | 84.1 ms | 51.2 ms | 85.7 ms | 232 MB |
| muffinHacks, defaults | 42.4 ms | 85.4 ms | 21.1 ms | 26.8 ms | 318 MB |
| muffinHacks, persistence off | 57.3 ms | 90.8 ms | 21.8 ms | 24.9 ms | 297 MB |
| muffinHacks, pre-warm off | 43.1 ms | 67.2 ms | 56.5 ms | 121.1 ms | 308 MB |

Glyph `fall-15` — 630 entities / 1474 components:

| config | save median | load median | heap after GC |
|---|---|---|---|
| SRT | 43.3 ms | 4.1 ms | 261 MB |
| muffinHacks | 38.3 ms | 10.0 ms | 316 MB |

Super-heavy collaboration maps (same mod sets on both sides, 15 cycles):

| room (runtime entities/components) | SRT save/load | muffin save/load | SRT heap | muffin heap |
|---|---|---|---|---|
| Strawberry Jam `ZZ-HeartSide/a1_18-Xplosives` (3565/10252) | 119.0 / 30.1 ms | 60.7 / 48.8 ms | 998 MB | 1168 MB |
| Canvas Contest `youzi_Grave_in_Spring/a_1` (3302/10842) | 97.0 / 13.4 ms | 47.9 / 39.6 ms | 580 MB | 996 MB |

SRT on the Strawberry Jam room: save clone 98 ms, load = unload 12.7 + clone-back 4.0 + actions 11.2 ms; muffin: save clone 51-58 ms, load = unload 17 + pre-warmed clone 7 + fixups 24 ms (its own log).

Crossover Collab could not be installed in time (its dependency tree did not resolve completely), so it is not part of the table.

Per-call allocation: SRT ~19 MB/save and ~2.8 MB/load; muffinHacks ~32 MB/save and ~6 MB/load.

SRT segment medians on `j-fin`: save clone 56 ms; load = unload 3.3 + clone-back 2.0 + actions 2.0 + audio 0.4 ms (clone-back 43 ms when pre-clone is off). muffinHacks reports: save clone 40 ms; load = unload 7 + pre-warmed clone 9 + fixups 8 ms.

### Caveats

- Absolute numbers are Rosetta/macOS specific; the ratios matter more than the absolute values.
- SRT is driven through its TAS path so both sides measure the same thing (synchronous restore without freeze/wipe); muffinHacks has no TAS path, so its real `DoSave`/`DoLoad` are used and the post-load freeze is released outside the timed region.
- The benchmark harness itself lives in the same process and adds a small constant overhead to both sides.
- Heap is sampled after two forced full GCs at the end of a run. Repeated Canvas Contest runs measured 584 MB and 996 MB for the same muffinHacks configuration, because a background pre-warm/pre-clone graph may or may not still be alive at that moment; treat heap figures as approximate (+-400 MB on the heaviest maps). The timing samples are not affected by this.
