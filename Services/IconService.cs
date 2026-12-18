using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TabDock.Services;

/// <summary>
/// Extracts the executable path for a process and converts its icon into a WPF ImageSource.
/// </summary>
public sealed class IconService
{
    private readonly LoggingService _log;
    private readonly object _cacheGate = new();
    private readonly Func<string, ImageSource?>? _testExtractor;
    private readonly Func<long> _clockMs;

    internal const int MaximumCachedIcons = 256;
    internal static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(60);

    private sealed class CacheEntry
    {
        public ImageSource? Icon { get; set; }
        public long CachedAtMs { get; set; }
        public LinkedListNode<string> Node { get; }

        public CacheEntry(ImageSource? icon, long cachedAtMs, LinkedListNode<string> node)
        {
            Icon = icon;
            CachedAtMs = cachedAtMs;
            Node = node;
        }
    }

    public IconService(LoggingService log)
        : this(log, testExtractor: null, clockMs: null)
    {
    }

    internal IconService(LoggingService log, Func<string, ImageSource?>? testExtractor, Func<long>? clockMs = null)
    {
        _log = log;
        _testExtractor = testExtractor;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    // Bounded case-insensitive LRU cache keyed by exe path. Positive entries
    // stay cached up to MaximumCachedIcons; negative (null) extraction failures
    // expire after NegativeCacheTtl so transient file locks can recover.
    private readonly Dictionary<string, CacheEntry> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _lruOrder = new();
    private readonly Dictionary<string, TaskCompletionSource<ImageSource?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public string? GetProcessImagePath(uint pid)
    {
        return NativeMethods.GetProcessImagePath(pid);
    }


    internal const int MaximumActiveProducers = 2;
    internal const int MaximumQueuedPaths = 256;
    private readonly Queue<(string Path, TaskCompletionSource<ImageSource?> Completion)> _pending = new();
    private int _workers;

    /// <summary>
    /// Bounded case-insensitive single-flight extraction. Cancellation abandons
    /// only this consumer, never the shared native producer. Queue refusal is
    /// not cached, whereas an actual extraction failure is cached as null.
    /// </summary>
    public Task<ImageSource?> GetFileIconAsync(string exePath, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<ImageSource?>(cancellationToken);
        if (string.IsNullOrEmpty(exePath))
            return Task.FromResult<ImageSource?>(null);

        Task<ImageSource?> task;
        lock (_cacheGate)
        {
            if (TryGetCacheEntryLocked(exePath, out ImageSource? cached))
                return Task.FromResult(cached);
            if (!_inFlight.TryGetValue(exePath, out TaskCompletionSource<ImageSource?>? completion))
            {
                if (_workers >= MaximumActiveProducers && _pending.Count >= MaximumQueuedPaths)
                    return Task.FromResult<ImageSource?>(null);
                completion = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
                _inFlight.Add(exePath, completion);
                _pending.Enqueue((exePath, completion));
                if (_workers < MaximumActiveProducers)
                {
                    _workers++;
                    _ = Task.Run(DrainQueue);
                }
            }
            task = completion.Task;
        }
        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    private void DrainQueue()
    {
        while (true)
        {
            (string Path, TaskCompletionSource<ImageSource?> Completion) work;
            lock (_cacheGate)
            {
                if (_pending.Count == 0)
                {
                    _workers--;
                    return;
                }
                work = _pending.Dequeue();
            }
            ImageSource? result;
            try
            {
                result = _testExtractor != null ? _testExtractor(work.Path) : ExtractFileIcon(work.Path);
                if (result is { IsFrozen: false })
                {
                    if (result.CanFreeze)
                        result.Freeze();
                    else
                        result = null;
                }
            }
            catch
            {
                result = null;
            }
            lock (_cacheGate)
            {
                PutCacheEntryLocked(work.Path, result);
                _inFlight.Remove(work.Path);
            }
            work.Completion.TrySetResult(result);
        }
    }

    /// <summary>
    /// Returns only a completed cache entry. A miss never performs native icon
    /// extraction, which lets the capture picker display candidate rows before
    /// uncached icons are resolved by its bounded worker.
    /// </summary>
    internal bool TryGetCachedFileIcon(string exePath, out ImageSource? icon)
    {
        if (string.IsNullOrEmpty(exePath))
        {
            icon = null;
            return true;
        }

        lock (_cacheGate)
            return TryGetCacheEntryLocked(exePath, out icon);
    }

    private bool TryGetCacheEntryLocked(string exePath, out ImageSource? icon)
    {
        if (!_iconCache.TryGetValue(exePath, out CacheEntry? entry))
        {
            icon = null;
            return false;
        }

        if (entry.Icon == null && (_clockMs() - entry.CachedAtMs) >= (long)NegativeCacheTtl.TotalMilliseconds)
        {
            _lruOrder.Remove(entry.Node);
            _iconCache.Remove(exePath);
            icon = null;
            return false;
        }

        if (!ReferenceEquals(_lruOrder.First, entry.Node))
        {
            _lruOrder.Remove(entry.Node);
            _lruOrder.AddFirst(entry.Node);
        }

        icon = entry.Icon;
        return true;
    }

    private void PutCacheEntryLocked(string exePath, ImageSource? icon)
    {
        long now = _clockMs();
        if (_iconCache.TryGetValue(exePath, out CacheEntry? existing))
        {
            existing.Icon = icon;
            existing.CachedAtMs = now;
            if (!ReferenceEquals(_lruOrder.First, existing.Node))
            {
                _lruOrder.Remove(existing.Node);
                _lruOrder.AddFirst(existing.Node);
            }
            return;
        }

        var node = new LinkedListNode<string>(exePath);
        _lruOrder.AddFirst(node);
        _iconCache[exePath] = new CacheEntry(icon, now, node);

        while (_iconCache.Count > MaximumCachedIcons && _lruOrder.Last != null)
        {
            LinkedListNode<string> evicted = _lruOrder.Last;
            _lruOrder.RemoveLast();
            _iconCache.Remove(evicted.Value);
        }
    }

    /// <summary>
    /// Attempts to extract a window's own live HICON (for PWAs, Chrome/Edge apps,
    /// and Electron windows that override their executable icon) via non-blocking
    /// <c>SendMessageTimeout(WM_GETICON)</c> and <c>GetClassLongPtr</c>, falling
    /// back to the bounded exe-path LRU cache.
    /// </summary>
    public async Task<ImageSource?> GetWindowOrFileIconAsync(
        IntPtr hwnd,
        string exePath,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        if (_testExtractor == null && hwnd != IntPtr.Zero && NativeMethods.IsWindow(hwnd))
        {
            ImageSource? windowIcon = TryExtractWindowIcon(hwnd);
            if (windowIcon != null)
                return windowIcon;
        }

        return await GetFileIconAsync(exePath, cancellationToken).ConfigureAwait(false);
    }

    private static ImageSource? TryExtractWindowIcon(IntPtr hwnd)
    {
        try
        {
            IntPtr hIcon = QueryWindowIconHandle(hwnd, NativeMethods.ICON_SMALL2);
            if (hIcon == IntPtr.Zero)
                hIcon = QueryWindowIconHandle(hwnd, NativeMethods.ICON_SMALL);
            if (hIcon == IntPtr.Zero)
                hIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICONSM);
            if (hIcon == IntPtr.Zero)
                hIcon = QueryWindowIconHandle(hwnd, NativeMethods.ICON_BIG);
            if (hIcon == IntPtr.Zero)
                hIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICON);

            if (hIcon == IntPtr.Zero)
                return null;

            // WM_GETICON / GetClassLongPtr return a shared HICON owned by the
            // target window/class — do NOT call DestroyIcon on it.
            var image = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    private static IntPtr QueryWindowIconHandle(IntPtr hwnd, int iconKind)
    {
        IntPtr sent = NativeMethods.SendMessageTimeout(
            hwnd,
            NativeMethods.WM_GETICON,
            new IntPtr(iconKind),
            IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG,
            50,
            out IntPtr result);
        return sent != IntPtr.Zero ? result : IntPtr.Zero;
    }

    private ImageSource? ExtractFileIcon(string exePath)
    {
        // Try the small icon first; fall back to large.
        IntPtr hSmall = IntPtr.Zero;
        IntPtr hLarge = IntPtr.Zero;
        try
        {
            uint count = NativeMethods.ExtractIconEx(exePath, 0, out hLarge, out hSmall, 1);
            // 0xFFFFFFFF means the call itself failed (file unreadable), as
            // opposed to 0 (no icons in file) — distinguishable only because
            // the import now declares SetLastError.
            if (count == 0xFFFFFFFF)
                _log.Log($"ExtractIconEx failed for '{DiagnosticEnvironmentService.RedactPath(exePath)}': {NativeMethods.FormatLastError()}");
            IntPtr hIcon = hSmall != IntPtr.Zero ? hSmall : hLarge;
            if (hIcon == IntPtr.Zero)
                return null;

            var image = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
        finally
        {
            // Both handles must be destroyed on every path, including an
            // exception from CreateBitmapSourceFromHIcon — the previous
            // catch-and-return skipped this and leaked both GDI icon handles
            // on every failure (finding M7).
            if (hSmall != IntPtr.Zero)
                NativeMethods.DestroyIcon(hSmall);
            if (hLarge != IntPtr.Zero)
                NativeMethods.DestroyIcon(hLarge);
        }
    }
}
