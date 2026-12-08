## ADDED Requirements

### Requirement: Diagnostic CLI SHALL reject unsupported output flags and tolerate duplicate container HWNDs
`DiagnosticCommandLine.TryParse` SHALL fail with a clear usage error when `--output` is supplied to commands that do not write to a file (`--version`, `--selftest-native-abi`, `--recover-pending`, `--validation-storage-probe`). `NativeSnapshotService.CaptureTabDockWindows` SHALL handle duplicate non-zero `ContainerHwnd` entries inside its guarded boundary without aborting the snapshot. `LoggingService.Dispose` SHALL enforce the 512-line memory-tail cap when draining a stalled writer queue.

#### Scenario: Unsupported --output flag fails closed with usage error
- **WHEN** `TabDock.exe --version --output out.txt` is invoked
- **THEN** `DiagnosticCommandLine.TryParse` rejects the invocation with a non-zero exit code instead of silently ignoring `--output`

#### Scenario: Duplicate ContainerHwnd in logical input does not drop native snapshot
- **WHEN** `NativeSnapshotService.CaptureTabDockWindows` receives two logical snapshots with the same non-zero `ContainerHwnd`
- **THEN** it degrades safely without throwing an unhandled `ArgumentException` and emits the remaining native snapshot data
