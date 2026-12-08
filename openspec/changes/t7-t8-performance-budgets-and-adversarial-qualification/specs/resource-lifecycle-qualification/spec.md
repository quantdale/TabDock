## ADDED Requirements

### Requirement: Real-process resource probes SHALL capture CPU% and Private Working Set with absolute ceilings
`ResourceSnapshotProbe` SHALL query `GetProcessTimes` (reporting settled process CPU% normalized to both machine-total and single-core) and `GetProcessMemoryInfo` (`PROCESS_MEMORY_COUNTERS_EX2.PrivateWorkingSetSize`) on run-owned TabDock processes during `--resource-soak`, evaluating both plateau/slope stability and absolute ceiling budgets (`Idle CPU <= 1.0%`, `Idle Private WS <= 150 MB`) while maintaining strict `SYNTHETIC` vs `PROCESS` classification boundaries.

#### Scenario: Process soak records CPU% and PrivateWorkingSetSize and enforces ceilings
- **WHEN** `ValidationDriver --resource-soak` samples a run-owned idle TabDock process
- **THEN** `resource-stability.json` records `CpuPercentMachine`, `CpuPercentSingleCore`, and `PrivateWorkingSetBytes` and fails closed if a metric is missing or exceeds its ceiling
