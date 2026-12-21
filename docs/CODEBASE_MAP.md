# TabDock — Codebase Map

Single-read navigation index for coding agents and maintainers. Every file path and `<Compile Include>` entry below is verified against the repository; use this map to jump directly from a subsystem, Win32 invariant, or bug to its owning source files, linked-compile blast radius, and unit test suite.

---

## 1. Projects & Linked-Compile Boundaries

Shared defaults (`TargetFramework=net10.0-windows`, `LangVersion=12.0`, `Nullable=enable`, `AnalysisLevel=latest-default`) live in `Directory.Build.props`. Only `TabDock.csproj` and `TabDock.UnitTests.csproj` belong to `TabDock.sln`; the other three projects build by project path.

| Project | In `.sln` | `ImplicitUsings` | `ProjectReference` | Linked `<Compile Include>` | Role |
| --- | --- | --- | --- | --- | --- |
| `TabDock.csproj` | Yes | `disable` | None | None | Main WPF desktop app (`WinExe`, `StartupObject=TabDock.Program`, `win-x64`) |
| `tests/UnitTests/TabDock.UnitTests.csproj` | Yes | `enable` | `TabDock.csproj` | Linked files from `ValidationDriver` (+ replay JSON fixtures) | Headless xUnit behavioral & invariant suite (`test.runsettings`: `TreatNoTestsAsError=true`) |
| `tests/ValidationDriver/TabDock.ValidationDriver/TabDock.ValidationDriver.csproj` | No | `disable` | None | Linked files from main app & `UnitTests` | Real-input `SendInput` harness + headless `--selftest all` & `--resource-headless` |
| `tests/ValidationDriver/TabDock.GuineaPig/TabDock.GuineaPig.csproj` | No | `disable` | None | None | Disposable WinForms guest window (`UseWindowsForms=true`, no RID) |
| `tests/Performance/TabDock.Performance.csproj` | No | `disable` | `TabDock.csproj` | None | Non-gating micro-benchmark runner (`win-x64`) |

### Linked-Compile Blast Radius (Exact Lists)

Editing any of the linked files below directly compiles into `TabDock.ValidationDriver.csproj` (which has `ImplicitUsings=disable` and no `TabDock.csproj` reference — rebuild `ValidationDriver` after touching them):

1. `NativeMethods.cs`
2. `Services/ProductStorage.cs`
3. `Services/MonitorDpiService.cs`
4. `Services/WinEventRoutingPolicy.cs`
5. `tests/UnitTests/TestInfrastructure/NativeInteractionReplay.cs`
6. `Services/SplitGeometry.cs`
7. `Services/LayoutGeometryEngine.cs`
8. `Models/Group.cs`
9. `Models/CapturedWindow.cs`
10. `Models/PersistedState.cs`
11. `Models/UserSettings.cs`
12. `Models/WorkspaceRule.cs`
13. `Models/WorkspaceTemplate.cs`
14. `Models/LayoutComposite.cs`
15. `Models/SplitPresentationPolicy.cs`

Editing any of the linked files below under `tests/ValidationDriver/TabDock.ValidationDriver/` compiles into `TabDock.UnitTests.csproj` (and `ArchitectureInvariantsTests` guards both `<Compile Include>` lists against drift):

1. `ResourceStability.cs`
2. `ResourceLifecycleProfiles.cs`
3. `ResourceStabilityArtifact.cs`
4. `Pixels.cs`
5. `VisualEvidenceModel.cs`
6. `PhysicalTopologyContracts.cs`
7. `VisualPathPolicy.cs`
8. `VisualPngArtifacts.cs`
9. `VisualCaptureScopes.cs`
10. `VisualEvidenceRecorder.cs`
11. `VisualRingBuffer.cs`
12. `VisualContactSheets.cs`
13. `VisualReviewPackets.cs`
14. `VisualReviewVerifier.cs`
15. `ScenarioOutcome.cs`
16. `VisualQualificationGate.cs`
17. `VisualMeasurement.cs`
18. `VisualMeasurementRunner.cs`

---

## 2. Core Entry Points & Shared Files

| File | Responsibility |
| --- | --- |
| `Program.cs` | Custom `[STAThread]` entry point: pre-WPF CLI fast path (`--version`, `--doctor`, `--rescue`, `--selftest-native-abi`, `--watchdog`, `--pending-recovery`, `--recover-pending`, `--support-bundle`, `--validation-storage-probe`) + A02 fail-closed `ProductStorage` check before constructing WPF `App` |
| `App.xaml` / `App.xaml.cs` | Shared WPF control styles, startup orchestration (lease, stale-temp cleanup, services, orphan rescue, state restore, hotkeys, tray, containers) |
| `App.Lifecycle.cs` | Crash/shutdown/session-ending handlers (`DispatcherUnhandledException`, `AppDomain.UnhandledException`, `SessionEnding`, `Exit`) enforcing emergency release + journal flush |
| `NativeMethods.cs` | Sole P/Invoke authority (`user32`, `kernel32`, `advapi32`, `shell32`, `gdi32`, `dwmapi`); 44-byte x64 `WINDOWPLACEMENT`; includes `Test-harness only` declarations used by `ValidationDriver` |
| `Directory.Build.props` | Shared SDK/C# 12/nullability/analyzer defaults across all 5 projects |
| `Properties/AssemblyInfo.cs` | `InternalsVisibleTo("TabDock.UnitTests")` and WPF `ThemeInfo` |
| `Themes/Theme.Dark.xaml`, `Themes/Theme.Light.xaml`, `Themes/Theme.HighContrast.xaml` | Theme brush dictionaries (`po:Freeze="True"` enforced on Dark & Light brushes by `ArchitectureInvariantsTests`) |

---

## 3. Subsystem → Owner Files → Unit Test Files

Production source files under `Services/`, `Views/`, `ViewModels/`, `Models/`, `Infrastructure/`, and `Converters/` are indexed below alongside their covering `tests/UnitTests/` files (helpers: `StaDispatcherFixture.cs`, `TestInfrastructure/{NativeInteractionReplay,PendingRecoveryFixtures,ShepherdTestFixtures}.cs`).

### Shepherd Native Presentation, Identity, Z-Order & Hung-Guest Isolation
- **Services:** `Services/WindowShepherdService.cs` (capture/release/hide/hung-guest `ShowWindowAsync`), `Services/WindowShepherdService.Geometry.cs` (physical-pixel positioning, DWM invisible-border compensation, hung/slow-drag async isolation via `ShouldUseAsyncPosition` & `IsHungAppWindowImpl`), `Services/WindowShepherdService.JournalAndRescue.cs` (v3 crash journal, `RescueOrphanedWindows`, token-gated rescue), `Services/DeferredWindowPositionBatch.cs`, `Services/ZOrder.cs`, `Services/ShowWindowSemantics.cs`, `Services/NativePresentationRestorePolicy.cs`, `Services/GuestHideProvenance.cs`, `Services/GuestPreviewSnapshotService.cs`, `Services/WindowIdentityGate.cs`
- **Models:** `Models/CapturedWindow.cs`, `Models/WindowCaptureTarget.cs`
- **Unit Tests:** `HungGuestIsolationTests.cs`, `DeferredWindowPositionBatchTests.cs`, `ZOrderTests.cs`, `ShowWindowSemanticsTests.cs`, `NativePresentationRestorePolicyTests.cs`, `GuestHideProvenanceTests.cs`, `WindowIdentityGateTests.cs`, `WindowIdentityGateAdmissionTests.cs`, `ReleaseTransactionTests.cs`, `RecoveryIdentityEvaluationTests.cs`, `RecoveryJournalRescueTests.cs`, `MinTrackProbeBufferTests.cs`, `CaptureBoundaryTests.cs`, `ShepherdNPaneGeneralizationTests.cs`, `LocalRebootHardeningTests.cs`, `HardeningRegressionTests.cs`, `T1HardeningRegressionTests.cs`, `RuntimeStabilizationTests.cs`, `CodexRetrospectiveRemediationTests.cs`

### DPI & Multi-Monitor Probing
- **Services:** `Services/MonitorDpiService.cs`, `Services/DpiCapturePolicy.cs`, `Services/GuestDpiPositionScope.cs`
- **Unit Tests:** `MonitorDpiSeamTests.cs`, `GuestDpiPositionScopeTests.cs`, `ContainerMaximizeBoundsTests.cs`

### Split Presentation, Progressive Multi-Pane Layout & Containment
- **Services:** `Services/SplitPresentationController.cs`, `Services/SplitGeometry.cs`, `Services/LayoutGeometryEngine.cs`, `Services/LayoutPersistenceMapper.cs`, `Services/SplitAffordancePolicy.cs`, `Services/SplitInteractionPolicy.cs`, `Services/PresentationLayoutCoordinator.cs`, `Services/InitialPresentationReconciliationPolicy.cs`, `Services/PaneContainmentCoordinator.cs`, `Services/PaneContainmentPolicy.cs`, `Services/IPresentationOperations.cs`
- **Models:** `Models/SplitPresentationPolicy.cs`, `Models/LayoutComposite.cs`
- **Views / ViewModels:** `Views/ContainerWindow.Split.cs`, `ViewModels/SplitCompositeViewModel.cs`
- **Unit Tests:** `GeometryTests.cs`, `LayoutGeometryEngineTests.cs`, `EnhancedDualPaneLayoutTests.cs`, `MultiPaneAndCompositesTests.cs`, `SplitPresentationPolicyTests.cs`, `SplitPresentationControllerTests.cs`, `SplitControllerPolicyAuthorityTests.cs`, `SplitControllerTransitionBehaviorTests.cs`, `SplitAffordancePolicyTests.cs`, `SplitInteractionPolicyTests.cs`, `PaneContainmentPolicyTests.cs`, `PaneContainmentCoordinatorTests.cs`, `InitialCapturePresentationTests.cs`, `RequestRelayoutFinalPassTests.cs`, `Wave3PresentationOwnershipContractTests.cs`, `StatefulOrchestrationModelTests.cs`, `ContainerCoordinatorTests.cs`, `ContainerLifetimeTests.cs`

### WinEvent Pipeline & Guest Lifecycle
- **Services:** `Services/WinEventMonitor.cs`, `Services/WinEventRoutingPolicy.cs`, `Services/GuestLifecycleService.cs`, `Services/GuestMinimizeRecoveryPolicy.cs`, `Services/GuestPresentationDriftPolicy.cs`, `Services/ReplaceableDispatcherTimer.cs`
- **Unit Tests:** `WinEventMonitorTests.cs`, `WinEventRoutingPolicyTests.cs`, `GuestLifecycleDispatchTests.cs`, `GuestPresentationDriftPolicyTests.cs`, `NativeInteractionReplayTests.cs`, `ReplaceableDispatcherTimerTests.cs`, `PresentationChromeIntegrityTests.cs`

### Groups, Tabs, Drag, Navigation, Capture Admission & Icons
- **Services:** `Services/GroupManager.cs`, `Services/CaptureAdmissionState.cs`, `Services/CaptureFailureReport.cs`, `Services/TabDragCoordinator.cs`, `Services/TabStripDragProjection.cs`, `Services/TabNavigationPolicy.cs`, `Services/GlobalTabNavigationPolicy.cs`, `Services/TabSearchPolicy.cs`, `Services/IconService.cs`
- **Models:** `Models/Group.cs`
- **Views / ViewModels:** `Views/ContainerWindow.TabManagement.cs`, `Views/CapturePickerWindow.xaml(.cs)`, `Views/CapturePickerResult.cs`, `Views/QuickSwitcherPopup.xaml(.cs)`, `ViewModels/GroupViewModel.cs`, `ViewModels/TabViewModel.cs`, `ViewModels/CapturePickerViewModel.cs`, `ViewModels/QuickSwitcherViewModel.cs`, `ViewModels/MainViewModel.cs`, `ViewModels/ViewModelBase.cs`
- **Unit Tests:** `GroupTests.cs`, `GroupNamingTests.cs`, `GroupViewModelDisplayTabsTests.cs`, `GroupViewModelMutationTests.cs`, `MainViewModelTests.cs`, `CaptureAdmissionStateTests.cs`, `CaptureFailureReportTests.cs`, `CapturePickerViewModelTests.cs`, `CapturePickerUxTests.cs`, `CaptureSelectionHighlightTests.cs`, `TabNavigationPolicyTests.cs`, `GlobalTabNavigationPolicyTests.cs`, `TabStripDragProjectionTests.cs`, `TabIconNonblockingTests.cs`, `T3AdvancedTabManagementTests.cs`, `ProductTrustInteractionIntegrationTests.cs`

### WPF Chrome, Frontend, Motion, Hotkeys, Tray & Startup
- **Services:** `Services/HotkeyService.cs`, `Services/HotkeyRegistrationPolicy.cs`, `Services/ChromePopupCoordinator.cs`, `Services/ModalElevationCoordinator.cs`, `Services/ThemeService.cs`, `Services/TrayIconService.cs`, `Services/StartupOptions.cs`, `Services/StartupRegistrationService.cs`, `Services/StartupFirstPaintTracker.cs`, `Services/StartupMetrics.cs`, `Services/SessionEndingPolicy.cs`
- **Infrastructure:** `Infrastructure/NativeHwndHost.cs`, `Infrastructure/WindowChromeTheme.cs`, `Infrastructure/MotionProfile.cs`, `Infrastructure/CaptureSelection.cs`, `Infrastructure/BindingTraceDiagnostics.cs`
- **Converters:** `Converters/BoolToVisibilityConverter.cs`, `Converters/ColorToBrushConverter.cs`, `Converters/RemainingHeightConverter.cs`
- **Views / ViewModels:** `Views/MainWindow.xaml(.cs)`, `Views/ContainerWindow.xaml(.cs)`, `Views/SettingsWindow.xaml(.cs)`, `Views/WorkspaceCloseDialog.xaml(.cs)`, `ViewModels/SettingsViewModel.cs`
- **Unit Tests:** `ArchitectureInvariantsTests.cs`, `FrontendDesignContractTests.cs`, `FrontendInteractionRegressionTests.cs`, `CaptionCenteringTests.cs`, `ReleaseCandidateUiContractTests.cs`, `ProductionTemplateContinuityTests.cs`, `InteractionSourceContractTests.cs`, `LauncherStartupBindingTests.cs`, `BindingTraceDiagnosticsTests.cs`, `ButtonFeedbackTimingTests.cs`, `FreezableBrushAuthorityTests.cs`, `MotionBrushAuthorityTests.cs`, `MotionColorStateTests.cs`, `MotionFeedbackLifecycleTests.cs`, `MotionReattachmentRegressionTests.cs`, `ConverterTests.cs`, `RemainingHeightConverterTests.cs`, `HotkeyAvailabilityTests.cs`, `HotkeyBindingsTests.cs`, `SessionEndingPolicyTests.cs`, `ShutdownLayoutIntentTests.cs`, `PerformanceAndStartupFastPathTests.cs`, `T6NativePremiumExperienceTests.cs`

### Persistence, Settings, Workspaces & Storage Isolation (A02)
- **Services:** `Services/AtomicJsonFileStore.cs`, `Services/PersistenceService.cs`, `Services/StateSchemaMigrator.cs`, `Services/StateSchemaVersionPolicy.cs`, `Services/SettingsService.cs`, `Services/TemplatesService.cs`, `Services/WorkspaceRestorationService.cs`, `Services/WorkspaceRuleEngine.cs`, `Services/WorkspaceWindowMatcher.cs`, `Services/ProductStorage.cs`, `Services/ProductMutationLease.cs`
- **Models:** `Models/PersistedState.cs`, `Models/UserSettings.cs`, `Models/WorkspaceTemplate.cs`, `Models/WorkspaceRule.cs`
- **ViewModels:** `ViewModels/WorkspaceRestoreViewModel.cs`
- **Unit Tests:** `PersistenceTests.cs`, `PersistenceBackupDurabilityTests.cs`, `PersistenceLatestRequestWinsTests.cs`, `PersistenceMalformedVersionRecoveryTests.cs`, `PersistenceServiceClassificationTests.cs`, `PersistenceSingleWriterTests.cs`, `PersistenceSoakTortureTests.cs`, `PersistenceUnexpectedLoadProtectionTests.cs`, `StateSchemaMigratorTests.cs`, `SettingsServiceTests.cs`, `T4IntelligentWorkspacesTests.cs`, `ValidationStorageRootTests.cs`, `ProductMutationLeaseTests.cs`, `ResourceLifecycleSeamTests.cs`

### Crash Watchdog & Pending Legacy Recovery
- **Services:** `Services/CrashWatchdogService.cs`, `Services/PendingRecoveryService.cs`
- **Unit Tests:** `CrashWatchdogTests.cs`, `PendingRecoveryAttentionTests.cs`, `PendingRecoveryDiscoveryTests.cs`, `PendingRecoveryExecutionTests.cs`, `PendingRecoveryInspectionNonMutationTests.cs`, `PendingRecoveryLedgerTests.cs`, `PendingRecoverySidecarLifecycleTests.cs`

### Diagnostics, CLI, Logging & Telemetry
- **Services:** `Services/DiagnosticCommandLine.cs`, `Services/DiagnosticEnvironmentService.cs`, `Services/DiagnosticReportService.cs`, `Services/DiagnosticTrace.cs`, `Services/EnvironmentFingerprint.cs`, `Services/LogicalSnapshotCapture.cs`, `Services/NativeSnapshotService.cs`, `Services/BuildIdentity.cs`, `Services/ConsoleSession.cs`, `Services/LoggingService.cs`, `Services/RuntimeTelemetry.cs`
- **Models:** `Models/Diagnostics.cs`
- **Unit Tests:** `DiagnosticCommandLineParserTests.cs`, `DiagnosticCommandLineTests.cs`, `DiagnosticEnvironmentClassificationTests.cs`, `DiagnosticEnvironmentProductNamingTests.cs`, `DiagnosticsSanitizationTests.cs`, `DiagnosticTraceTests.cs`, `DispatcherDiagnosticExportTests.cs`, `SupportBundlePrivacyTests.cs`, `BuildIdentityTests.cs`, `ConsoleSessionTests.cs`

### ValidationDriver Isolation, Visual & Resource Contracts
- **Driver Isolation:** `tests/ValidationDriver/TabDock.ValidationDriver/ScenarioStorageIsolation.cs`, `tests/ValidationDriver/TabDock.ValidationDriver/ValidationStorageProof.cs` (default `--isolated-storage` A02 run-owned root, child-observed storage-proof verification, & `--live-appdata` opt-out for real-input scenarios, covered by `ValidationDriver --selftest all`)
- **Linked Sources (into `UnitTests`):** `ResourceStability.cs`, `ResourceLifecycleProfiles.cs`, `ResourceStabilityArtifact.cs`, `Pixels.cs`, `Visual*.cs`, `PhysicalTopologyContracts.cs`, `ScenarioOutcome.cs`
- **Unit Tests:** `ResourceLifecycleQualificationTests.cs`, `ResourceStabilityAnalyzerTests.cs`, `VisualCaptureScopeTests.cs`, `VisualContactSheetTests.cs`, `VisualEvidenceModelTests.cs`, `VisualEvidenceRecorderTests.cs`, `VisualMeasurementTests.cs`, `VisualOutcomeAggregationTests.cs`, `VisualPixelsRegressionTests.cs`, `VisualPngArtifactTests.cs`, `VisualReviewPacketTests.cs`, `VisualReviewVerifierTests.cs`, `VisualRingBufferTests.cs`

---

## 4. Scripts, Verification Modes & Desktop Safety Boundary

All PowerShell entry points dot-source `scripts/Resolve-DotNet.ps1` so they work from a default shell even when `PATH` lacks the .NET 10 SDK declared in `global.json`.

| Script / Mode | Desktop Input? | Purpose & Notes |
| --- | --- | --- |
| `scripts/Resolve-DotNet.ps1` | Headless | Shared `global.json`-aware .NET 10 resolver (`Resolve-TabDockDotNet`, `Use-TabDockDotNet`). Dot-source in interactive shells when `dotnet` on `PATH` is not .NET 10. |
| `scripts/dev-doctor.ps1` | Headless | Machine preflight: parses `global.json`, resolves compatible .NET 10 SDK, checks optional `node`/`npm`. |
| `scripts/validate.ps1 -Fast` | Headless | Fastest dev loop: builds `TabDock.sln` (`--no-restore` when warm), runs `Category!=Slow` unit tests (`TreatNoTestsAsError=true`), runs `--selftest-native-abi`. |
| `scripts/validate.ps1` (default) | Headless | Builds all 5 projects, runs full xUnit suite, `--selftest-native-abi`, `--version`, `--doctor`, `--pending-recovery`, isolated recovery process smoke, `--support-bundle` privacy check. |
| `scripts/validate.ps1 -Full` | Headless | Default + `--resource-headless` (32 cycles, synthetic), `ValidationStorageSafety.Tests.ps1`, and `ValidationDriver --selftest all` bound to built `TabDock.exe`. |
| `scripts/validate.ps1 -Ci` | Headless | Audited NuGet restore (`NuGetAudit=true`), full builds & tests, `--resource-headless`, `npm audit` + `openspec validate --all` (GitHub Actions runs `ValidationStorageSafety.Tests.ps1` and `ValidationDriver --selftest all` as separate steps). |
| `scripts/validate.ps1 -Publish` | Headless | Adds Release `win-x64` self-contained single-file publish smoke + framework-dependent single-file publish smoke (when Desktop Runtime 10 is present). |
| `scripts/qa-split.ps1` | `-Tier deterministic` headless; `controlled`/`interactive`/`browser`/`stress`/`compare`/`all` **LIVE** | Focused split qualification orchestrator (`artifacts/qa-split/<run-id>/`); non-`deterministic` tiers refuse unattended/CI or redirected stdin without `-AllowLiveDesktop`. |
| `scripts/perf.ps1` | Headless | Non-gating micro-benchmarks (`tests/Performance/`) writing JSON to `artifacts/perf/`. |
| `scripts/measure-startup.ps1` | **LIVE UI** | Launches built/published `TabDock.exe` against real `%APPDATA%\TabDock` (requires `-AllowLiveDesktop` in CI / redirected stdin or interactive `YES`; refuses if TabDock runs, state is non-empty, or journal exists). |
| `scripts/install-local.ps1` | Local install | Publishes slim framework-dependent ReadyToRun single-file Release (`-SelfContained` optional) to `%LOCALAPPDATA%\TabDock\app` + Start Menu shortcut. |
| `scripts/ValidationStorage.ps1` | Headless library | Shared A02 fail-closed validation-storage proof (`TABDOCK_VALIDATION_STATE_ROOT` + `TABDOCK_VALIDATION_RUN_ID`) and marker-verified cleanup helpers. |
| `scripts/tests/ValidationStorageSafety.Tests.ps1` | Headless | Script-level safety tests for `ValidationStorage.ps1` (disposable fake roots only). |
| `.agents/scripts/post-edit-build.ps1` | Headless hook | Post-edit incremental `dotnet build --no-restore` hook wired in `.agents/hooks.json` for `.cs`/`.xaml` edits. |

**Safety boundary:** Headless commands never send `SendInput` and never touch `%APPDATA%\TabDock`. Real-input `ValidationDriver` scenarios default to `--isolated-storage` (A02 run-owned temp root; `--live-appdata` is an explicit opt-out) and MUST only run under active human supervision with an exclusive desktop lease (`DesktopQualificationLease`). Wrapper scripts (`scripts/validate.ps1 -Scenario`, `scripts/qa-split.ps1` non-`deterministic` tiers, `scripts/measure-startup.ps1`) require `-AllowLiveDesktop` in CI or non-interactive (redirected stdin) shells.
