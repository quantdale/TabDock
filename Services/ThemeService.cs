using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TabDock.Infrastructure;
using TabDock.Models;
using ThemeMode = TabDock.Models.ThemeMode;

namespace TabDock.Services;

/// <summary>
/// Resolves and applies TabDock's active visual theme (Dark, Light, or Windows
/// High Contrast) live without restarting the application. Tracks live OS theme,
/// High Contrast, and animation preference changes via
/// <see cref="SystemEvents.UserPreferenceChanged"/> and
/// <see cref="SystemParameters.StaticPropertyChanged"/>.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private const string PersonalizeSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValueName = "AppsUseLightTheme";

    private static ResolvedTheme s_activeTheme = ResolvedTheme.Dark;

    private readonly LoggingService _log;
    private readonly Func<bool> _isHighContrastProvider;
    private readonly Func<bool> _systemUsesLightThemeProvider;
    private readonly Action<ResolvedTheme>? _applyThemeOverride;
    private readonly Dispatcher? _dispatcher;
    private readonly bool _subscribeSystemEvents;

    private ThemeMode _themeMode = ThemeMode.System;
    private ResolvedTheme _currentTheme = ResolvedTheme.Dark;
    private bool _hasApplied;
    private bool _disposed;

    public static ResolvedTheme ActiveTheme => s_activeTheme;

    public ThemeMode CurrentThemeMode => _themeMode;
    public ResolvedTheme CurrentTheme => _currentTheme;

    public event EventHandler<ResolvedTheme>? ThemeChanged;

    public ThemeService(LoggingService log)
        : this(
            log,
            isHighContrastProvider: () => SystemParameters.HighContrast,
            systemUsesLightThemeProvider: ReadSystemAppsUseLightTheme,
            applyThemeOverride: null,
            dispatcher: Application.Current?.Dispatcher,
            subscribeSystemEvents: true)
    {
    }

    internal ThemeService(
        LoggingService log,
        Func<bool> isHighContrastProvider,
        Func<bool> systemUsesLightThemeProvider,
        Action<ResolvedTheme>? applyThemeOverride = null,
        Dispatcher? dispatcher = null,
        bool subscribeSystemEvents = false)
    {
        _log = log;
        _isHighContrastProvider = isHighContrastProvider ?? throw new ArgumentNullException(nameof(isHighContrastProvider));
        _systemUsesLightThemeProvider = systemUsesLightThemeProvider ?? throw new ArgumentNullException(nameof(systemUsesLightThemeProvider));
        _applyThemeOverride = applyThemeOverride;
        _dispatcher = dispatcher;
        _subscribeSystemEvents = subscribeSystemEvents;

        if (_subscribeSystemEvents)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            SystemParameters.StaticPropertyChanged += OnSystemParametersStaticPropertyChanged;
        }
    }

    /// <summary>
    /// Pure theme precedence resolver: Windows High Contrast unconditionally
    /// overrides all user selections; otherwise explicit Dark/Light wins, and
    /// System follows Windows' AppsUseLightTheme setting.
    /// </summary>
    public static ResolvedTheme ResolveTheme(ThemeMode mode, bool isHighContrast, bool systemUsesLightTheme)
    {
        if (isHighContrast)
            return ResolvedTheme.HighContrast;

        return mode switch
        {
            ThemeMode.Dark => ResolvedTheme.Dark,
            ThemeMode.Light => ResolvedTheme.Light,
            ThemeMode.System => systemUsesLightTheme ? ResolvedTheme.Light : ResolvedTheme.Dark,
            _ => ResolvedTheme.Dark,
        };
    }

    public static string GetThemeDictionaryPath(ResolvedTheme theme) => theme switch
    {
        ResolvedTheme.Light => "Themes/Theme.Light.xaml",
        ResolvedTheme.HighContrast => "Themes/Theme.HighContrast.xaml",
        _ => "Themes/Theme.Dark.xaml",
    };

    public static Uri GetThemeResourceUri(ResolvedTheme theme) =>
        new($"pack://application:,,,/TabDock;component/{GetThemeDictionaryPath(theme)}", UriKind.Absolute);

    public ResolvedTheme ApplyThemeMode(ThemeMode mode)
    {
        _themeMode = mode;
        return RefreshTheme(force: !_hasApplied);
    }

    public ResolvedTheme RefreshTheme(bool force = false)
    {
        if (_disposed)
            return _currentTheme;

        bool highContrast = _isHighContrastProvider();
        bool systemLight = !highContrast && _themeMode == ThemeMode.System && _systemUsesLightThemeProvider();
        ResolvedTheme next = ResolveTheme(_themeMode, highContrast, systemLight);

        if (!force && _hasApplied && next == _currentTheme && next != ResolvedTheme.HighContrast)
            return _currentTheme;

        _currentTheme = next;
        _hasApplied = true;
        s_activeTheme = next;

        if (_applyThemeOverride != null)
        {
            _applyThemeOverride(next);
        }
        else
        {
            ApplyToApplication(next);
        }

        MotionProfile.NotifyThemeChanged();
        _log.Log($"THEME[apply] mode={_themeMode} resolved={next} highContrast={highContrast}");
        ThemeChanged?.Invoke(this, next);
        return next;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_subscribeSystemEvents)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemParameters.StaticPropertyChanged -= OnSystemParametersStaticPropertyChanged;
        }
    }

    internal void HandleSystemPreferenceChanged()
    {
        if (_disposed)
            return;

        if (_dispatcher != null && !_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                _dispatcher.BeginInvoke(new Action(() => RefreshTheme(force: false)));
            return;
        }

        RefreshTheme(force: false);
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General
            or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle
            or UserPreferenceCategory.Accessibility)
        {
            HandleSystemPreferenceChanged();
        }
    }

    private void OnSystemParametersStaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SystemParameters.HighContrast)
            or nameof(SystemParameters.ClientAreaAnimation)
            or null)
        {
            HandleSystemPreferenceChanged();
        }
    }

    private void ApplyToApplication(ResolvedTheme theme)
    {
        Application? app = Application.Current;
        if (app == null)
            return;

        try
        {
            var merged = app.Resources.MergedDictionaries;
            ResourceDictionary? existing = merged.FirstOrDefault(IsThemeDictionary);
            var replacement = new ResourceDictionary { Source = GetThemeResourceUri(theme) };
            FreezeDictionaryResources(replacement);

            if (existing != null)
            {
                int index = merged.IndexOf(existing);
                merged[index] = replacement;
            }
            else
            {
                merged.Insert(0, replacement);
            }

            foreach (Window window in app.Windows.OfType<Window>().ToArray())
            {
                if (window.WindowStyle != WindowStyle.None)
                    WindowChromeTheme.ApplyTheme(window, theme);
            }
        }
        catch (Exception ex)
        {
            _log.LogException($"THEME[apply] failed for {theme}", ex);
        }
    }

    internal static void FreezeDictionaryResources(ResourceDictionary dictionary)
    {
        foreach (System.Collections.DictionaryEntry entry in dictionary)
        {
            if (entry.Value is Freezable { IsFrozen: false, CanFreeze: true } freezable)
                freezable.Freeze();
        }
    }

    internal static bool IsThemeDictionary(ResourceDictionary dictionary)
    {
        string? source = dictionary.Source?.OriginalString;
        if (string.IsNullOrWhiteSpace(source))
            return false;
        return source.Contains("Themes/Theme.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ReadSystemAppsUseLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKeyPath, writable: false);
            if (key?.GetValue(AppsUseLightThemeValueName) is int value)
                return value != 0;
        }
        catch
        {
            // Fall back to Dark if the registry key is unavailable.
        }
        return false;
    }
}
