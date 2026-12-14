# Investigation: Live Resource Soak `HandleCount` `LateGrowth` Classification

**Date:** 2026-12-14
**Status:** concluded

## Question

Did the live `--resource-soak` failure (`HandleCount: settled growth finalDelta=0 tailDelta=3 slope=-0.061`, `Trend=LateGrowth`, artifact `2ff2675e8cdd4a7c8a599764dd5140f2`) indicate a real handle leak in TabDock Studio Reboot, transient CLR/OS activity, or a `ResourceSeriesAnalyzer` detector defect?

## Findings

- **Raw series of the prior failing 15-second soak (`2ff2675e8cdd4a7c8a599764dd5140f2`):**
  - 33 samples (3 warmup + 30 settled @ 500ms after 5s startup settle):
  - `HandleCount`: `[726, 723, 723]` (warmup), then `[723×18, 720×7, 723×5]` (settled).
  - `ThreadCount`: `[24, 23, 23]` (warmup), then `[23×3, 24×15, 23×7, 22×5]` (settled).
  - Analysis: `Baseline=723`, `Final=723`, `FinalDelta=0`, `PeakDelta=0`, `TailDelta=3`, `SlopePerCycle=-0.061`, `Trend=LateGrowth`.
  - The process never exceeded its settled baseline of 723 handles; it dipped by 3 when a ThreadPool thread retired (`24 -> 23`) and stepped back to 723 in a single discrete step (`tailPositiveSteps = 1`) when the next thread retired (`23 -> 22`).
- **Four repeated live soak measurements against Release `TabDock.exe` (`947521f`):**
  - **3 × 30-second soaks (`run-1`, `run-2`, `run-3`):** 3/3 **PASS**. All three showed the exact same deterministic ~20s uptime CLR ThreadPool retirement transient at sample 29..36 (`719 -> 722` for ~4s as `ThreadCount` dropped `23 -> 22`, then `722 -> 719 -> 717` as `ThreadCount` dropped `22 -> 21 -> 20`). `UserObjectCount=31` flat, `GdiObjectCount=34` flat, `TopLevelWindowCount=11` flat, `FinalDelta=-2`.
  - **1 × 60-second soak (`run-60s`, 123 samples):** **PASS**. `HandleCount`: `722 -> 719 -> (transient 722 at sample 29..36) -> 719 (67 consecutive samples) -> 715` (`FinalDelta=-4`), `ThreadCount: 24 -> 17`, `UserObjectCount=31` flat, `GdiObjectCount=34` flat, `TopLevelWindowCount=11` flat, `Idle CPU = 0.0000%` (machine and single-core), `Idle PrivateWorkingSet = 112.39 MB` (peak `112.55 MB`).
- **Detector defect in `ResourceSeriesAnalyzer` (`ResourceStability.cs`):**
  - `lateGrowth` was defined solely as `tailDelta > budget.MaxTailDelta && tailSlope > budget.MaxPositiveSlopePerCycle`.
  - Over an 8-sample tail (`[720, 720, 720, 723, 723, 723, 723, 723]`), a single discrete +3 step back to baseline yields OLS `tailSlope = +0.57 > 0.25` and `tailDelta = +3 > 2`, triggering `LateGrowth` even with `FinalDelta == 0`, `PeakDelta == 0`, negative overall slope, and only 1 positive step.

## Approaches tried

- Kept all per-metric budgets (`MaxFinalDelta = 2`, `MaxTailDelta = 2`, `MaxPositiveSlopePerCycle = 0.25`) unchanged.
- Required `lateGrowth` to also satisfy `(finalDelta > budget.MaxFinalDelta || tailPositiveSteps >= 2)`, which still fails:
  1. Any late growth above baseline (`finalDelta > MaxFinalDelta`), including a single-step late jump above baseline.
  2. Any repeated positive growth starting from a dip below baseline (`tailPositiveSteps >= 2`).
  While no longer misclassifying a single-step return from a transient dip back to/below baseline as `LateGrowth`.

## Conclusion

TabDock Studio Reboot has **no handle leak**: across 6 default/extended live soaks (5/5 at default 30s and 1/1 at 60s, including 2 post-fix 30s runs), all passed with net negative handle delta (`-2` to `-4`), `0.0000%` idle CPU, and flat USER/GDI/window counts. The prior 15-second failure was a deterministic CLR ThreadPool idle-thread retirement transient (~19.5s–23.5s uptime, `+3` handles for ~4s) combined with a `ResourceSeriesAnalyzer` `LateGrowth` edge-case bug on single-step dip-and-return series. Fixed in `ResourceStability.cs` without weakening any threshold (`MaxFinalDelta=2`, `MaxTailDelta=2`, `MaxPositiveSlopePerCycle=0.25`), with unit tests in `ResourceStabilityAnalyzerTests.cs` and self-test `R18` in `DeterministicSelfTests.cs`. Note: a truncated `--duration-seconds 15` run ends at ~21.5s process uptime mid-transient and continues to legitimately fail `MonotonicGrowth` (`finalDelta=+3 > 2`) because thresholds were intentionally kept strict; use the default 30s+ duration to observe past the CLR startup thread-retirement window.

## References

- `tests/ValidationDriver/TabDock.ValidationDriver/ResourceStability.cs`
- `tests/UnitTests/ResourceStabilityAnalyzerTests.cs`
- `tests/ValidationDriver/TabDock.ValidationDriver/DeterministicSelfTests.cs`
