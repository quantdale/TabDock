using System;

namespace TabDock.Services;

/// <summary>
/// Owns modal/close-prompt elevation state and deferred empty-container close
/// bookkeeping for a ContainerWindow. Delegates all native z-order transitions
/// through callbacks supplied by ContainerWindow -> WindowShepherdService.
/// </summary>
internal sealed class ModalElevationCoordinator
{
    internal bool IsModalOpen { get; private set; }
    internal bool ClosePending { get; private set; }

    internal bool TryDeferEmptyClose()
    {
        if (!IsModalOpen)
            return false;
        ClosePending = true;
        return true;
    }

    internal bool ConsumePendingClose()
    {
        if (!ClosePending)
            return false;
        ClosePending = false;
        return true;
    }

    internal void BeginElevatedModal(
        IntPtr containerHwnd,
        Action<IntPtr, bool> raiseContainerForChrome,
        Action armRaiseTimer)
    {
        IsModalOpen = true;
        if (containerHwnd != IntPtr.Zero)
            raiseContainerForChrome(containerHwnd, true);
        armRaiseTimer();
    }

    internal void EndElevatedModal(
        IntPtr containerHwnd,
        Action cancelRaiseTimer,
        Action<IntPtr>? restoreContainerFromChrome = null)
    {
        IsModalOpen = false;
        cancelRaiseTimer();
        if (containerHwnd != IntPtr.Zero && restoreContainerFromChrome != null)
            restoreContainerFromChrome(containerHwnd);
    }
}
