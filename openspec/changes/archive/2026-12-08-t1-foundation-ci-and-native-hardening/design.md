# Design: T1 — Foundation, CI & Native Hardening

## Architecture & Root-Cause Summary

T1 repairs all confirmed P0, P1, and P2 foundation defects discovered in the 2026-12-08 repository-wide audit without introducing new product surfaces or weakening any protected invariant (Shepherd sole native authority, fail-closed identity, journal-before-hide, UIPI, DACL lease, exact-artifact release gates).

### 1. CI & Supply-Chain Blocker (P0)
- **Root cause:** `tools/openspec/package.json` pins `@fission-ai/openspec@1.8.0`, whose transitive `cross-spawn@7.0.6` triggers 3 distinct advisories (`GHSA-ghv9-86vm-4v8m` Critical `<7.1.0`, `GHSA-m6qr-m48x-3xhh` High `<7.1.0`, `GHSA-w3gc-668g-rf8f` High `<7.1.1`), reported by `npm audit --include=dev --json` as 2 vulnerable package nodes (`node_modules/cross-spawn` + `node_modules/@fission-ai/openspec`) at `critical` severity. Exposure is strictly dev-toolchain/CI validation only (`TabDock.exe` ships zero npm or third-party NuGet runtime dependencies).
- **Remedy:** Apply a justified repository-local OpenSpec upgrade or compatible `overrides` pin in `tools/openspec/package.json`, regenerate `tools/openspec/package-lock.json`, and **explicitly verify the resolved dependency tree** (`npm ls cross-spawn --all` + `package-lock.json` inspection) rather than assuming a version bump resolves it automatically: every resolved `cross-spawn` 7.x instance MUST be `>= 7.1.1` (or another verified compatible patched version). Confirm `npm ci --ignore-scripts`, `npm audit --include=dev --audit-level=low` (0 vulns, preserving mandatory security auditing), and `openspec validate --all --strict --no-interactive`.
- **CI hygiene:** Add `scripts/tests/ValidationStorageSafety.Tests.ps1` and `scripts/sync-agent-configs.ps1 -Check` to `.github/workflows/build.yml`; add `logical-status.json` and `$env:COMPUTERNAME` to `Assert-SupportBundlePrivacy` in `scripts/validate.ps1`; remove duplicate `UnitTests` restore from `$restoreProjects`; replace PS 7-only `?.` at `scripts/release-qualify.ps1:365` with PS 5.1-safe null check.

### 2. Native Lifecycle, DPI, Z-Order & Chrome Integrity (P1/P2)
- **`GuestHideProvenance` (`Services/GuestHideProvenance.cs`):** Change `_expectedHides` from `Dictionary<IntPtr, ExpectedHide>` to `Dictionary<IntPtr, Queue<ExpectedHide>>` (capped at 16 entries per HWND; purge stale capture tokens and expired entries on enqueue/consume). In `WindowShepherdService.Hide`, `ReleaseIntentionalHide`, and `ReleaseVisible` (`!OriginallyVisible`), register provenance only when `previouslyVisible == true` before `SW_HIDE`.
- **DPI cache & `DeferWindowPos` (`Services/WindowShepherdService.cs`, `Services/MonitorDpiService.cs`, `Services/GuestDpiPositionScope.cs`):**
  - Expose `internal static IMonitorDpiProbe Probe => CachedProbe;` on `MonitorDpiService` and default `WindowShepherdService` to `monitorDpiProbe ?? MonitorDpiService.Probe`. Resolve guest awareness + target monitor DPI once in `GetEffectiveMinTrackSize`.
  - In `GuestDpiPositionScope.EnterForWindows`, compare `(firstAwareness == DpiAwarenessUnaware) == (secondAwareness == DpiAwarenessUnaware)` and return a distinct `MixedFallback` status so `PositionGuestsDeferred` falls back cleanly without calling `LogPositioningFailureOnce` or recording `repair.native-failure`.
- **Browser F11 exit deadline (`Services/WindowShepherdService.cs`, `Services/NativePresentationRestorePolicy.cs`):**
  - Require `observed` to match the target monitor's `rcMonitor` (within epsilon) in `IsBorderlessGeometryMismatch`.
  - Change `_pendingBrowserFullscreenExits` to `Dictionary<CapturedWindow, long>` storing `Environment.TickCount64 + 750`; once expired without caption/frame restoration, remove the entry and fall through to normal `SetGuestWindowPos`.
- **ContainerWindow popup/modal/settle safety (`Views/ContainerWindow.xaml.cs`, `Views/ContainerWindow.Split.cs`, `App.xaml.cs`):**
  - Extract a shared `OpenTabContextMenu(FrameworkElement owner, ContextMenu menu, ...)` path used by both right-click and `TabsListBox_PreviewKeyDown` (`Apps`/`Shift+F10`), subscribing `menu.Closed += TabContextMenu_Closed`, adding to `_trackedTabContextMenus`, and resolving `SplitCompositeViewModel` to its focused member.
  - Elevate container via `RaiseContainerForChrome(..., useTopmostBand: true)` + `ArmClosePromptRaise()` around `ViewModel_DeleteGroupRequested` and capture-results modals, reconciling z-order on close. Add `ShowOwnedMessageBox(Window? preferredOwner, ...)` in `App.xaml.cs`.
  - Track `bool _settleRenderingSubscribed` on `ContainerWindow` so `DisarmSplitPresentationSettle()` always unsubscribes `CompositionTarget.Rendering -= SplitPresentationSettle_Rendering` even when `_splitController` already cleared `SettlePending`.
  - Unsubscribe `TabsListBox.PreviewMouseDown`, `MouseMove`, `PreviewMouseLeftButtonUp`, `PreviewKeyDown`, `LocationChanged`, and `SizeChanged` in `ContainerWindow_Closed`; guard deferred `BeginInvoke` popup callbacks on `IsLoaded && _containerHwnd != IntPtr.Zero`.
  - Guard `App.OnTabNavigationHotkeyPressed` on `_pickerOpen` and deduplicate the second slow-path `IsCurrentCapturedWindow`. Restore `CaptureAllowed` in `App.SyncWinEventMonitor` when `!IsMonitoringNeeded && !_winEventFailureHandled && _shepherd.RecoveryJournalStorageAvailable`. Add one-way reentrancy guard to `Application_DispatcherUnhandledException`.
- **Policy/Interop defensive fixes:**
  - `SplitPresentationPolicy.FocusMember` & `SplitPresentationController.FocusMember`: guard on `PairPresented`/`IsPresented`. Forward `focusedMember` in `Reconfigure`; key policy IDs on per-instance token (`WindowIdentityToken` or monotonic instance ID).
  - `PresentationLayoutCoordinator.RequestRelayout`: `try/catch` around `scheduleRender` and `finally` cleanup for `_relayoutAfterPending`.
  - `NativeMethods.GetWindowTextLength`: add `CharSet = CharSet.Unicode`. `NativeMethods.GetWindowRect` & `HotkeyService.Register`: capture `GetLastWin32Error()` before cleanup P/Invokes.
  - `WinEventMonitor.OnWinEvent`: fast-reject `eventType != EVENT_OBJECT_REORDER && (idObject != 0 || idChild != 0)` before calling `_getDesktopWindow()`.
  - `ReplaceableDispatcherTimer`: set `_timer = null` after one-shot completion.

### 3. Persistence, Recovery & Privacy (P1/P2)
- `GroupManager.OnMembersChanged`: clear `group.PersistedTabs` and `PersistedActiveIndex = 0` when live members are added to a restored group.
- `GroupManager.CloseGroup`: pass `requestSave: false` in the member release loop and keep the single `RequestDurableSave` afterward. Deduplicate `SessionEnding` + `Exit` saves via a `bool _shutdownStatePersisted` latch.
- `PersistenceService`: mark `_stateLoadFailed` `volatile`; set it only during load classification; on partial salvage (`skippedGroups > 0 || skippedTabs > 0`), copy raw file to `.salvaged.<timestamp>` before returning; best-effort delete `.tmp`/`.bak.tmp` on `CommitJson` exception.
- `PendingRecoveryService`: persist `TransactionNeedsRebind` before `MarkResolved` in `AbandonInterruptedTransaction`; copy `UpdatedUtc` in `MarkResolved`; use cached/source-generated `JsonSerializerOptions`.
- `DiagnosticEnvironmentService.SanitizeText`: redact `Environment.MachineName`, standalone `Environment.UserDomainName`, and bare `https?://\S+` URLs (`<url>`); narrow `s_absolutePath` so unquoted paths terminate at whitespace/token boundaries rather than consuming the entire rest of the line.
- `IconService`: bounded LRU (256 entries), 60-second TTL for negative (`null`) lookups, redact `exePath` in error logs; `GroupViewModel.ProjectIcon`: track active in-flight tasks instead of chaining `Task.WhenAll` forever.
- `DiagnosticCommandLine.TryParse`: reject `--output` for commands that do not consume it; `NativeSnapshotService.CaptureTabDockWindows`: move `ToDictionary` inside `try/catch` (using last-wins loop instead of throwing); `LoggingService.Dispose`: cap drained lines to 512.

## Risks & Mitigations
- **Risk:** Updating `s_absolutePath` and bare-URL redaction may require updating `DiagnosticsSanitizationTests.cs:40-46` (which currently asserts `example.com` survives). **Mitigation:** Update that test explicitly to match `production-diagnostics/spec.md:18` and add positive/negative cases proving both bare URLs and credentials redact while preserving surrounding diagnostic fields.
- **Risk:** Upgrading `@fission-ai/openspec` to `2.3.0` could change CLI flags. **Mitigation:** Verify `openspec validate --all --strict --no-interactive` and `scripts/validate.ps1 -Ci` immediately; fall back to `overrides.cross-spawn` if `2.3.0` breaks existing CI contracts.
- **Rollback:** All changes are localized and reversible via Git; zero schema version bumps in T1.
