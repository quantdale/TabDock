using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using TabDock.Models;

namespace TabDock.Services;

/// <summary>
/// Pure in-memory migrator upgrading parsed v1 and v2 persisted state payloads
/// to the current schema v3 representation without touching disk during Load().
/// </summary>
internal static class StateSchemaMigrator
{
    internal static PersistedState MigrateToCurrent(PersistedState source, int sourceVersion)
    {
        if (source == null)
            throw new ArgumentNullException(nameof(source));

        if (sourceVersion < 1 || sourceVersion > PersistedState.CurrentVersion)
            throw new ArgumentOutOfRangeException(nameof(sourceVersion), sourceVersion, "Unsupported persisted state schema version.");

        var migrated = new PersistedState
        {
            Version = PersistedState.CurrentVersion,
            Groups = new List<PersistedGroup>(source.Groups?.Count ?? 0),
        };

        if (source.Groups == null)
            return migrated;

        foreach (PersistedGroup group in source.Groups)
        {
            if (group == null)
                continue;

            var upgradedGroup = new PersistedGroup
            {
                Id = group.Id,
                Name = group.Name ?? string.Empty,
                AccentColor = group.AccentColor ?? string.Empty,
                ActiveIndex = group.ActiveIndex,
                TemplateId = group.TemplateId,
                Layout = group.Layout?.Clone(),
                LastActiveUtc = group.LastActiveUtc,
                Tabs = new List<PersistedTab>(group.Tabs?.Count ?? 0),
            };

            if (group.Tabs != null)
            {
                for (int i = 0; i < group.Tabs.Count; i++)
                {
                    PersistedTab tab = group.Tabs[i];
                    if (tab == null)
                        continue;

                    Guid tabId = tab.TabId != Guid.Empty
                        ? tab.TabId
                        : SynthesizeDeterministicTabId(upgradedGroup.Id, i, tab.ExePath, tab.OriginalTitle);

                    upgradedGroup.Tabs.Add(new PersistedTab
                    {
                        TabId = tabId,
                        IsPinned = tab.IsPinned,
                        ExePath = tab.ExePath ?? string.Empty,
                        WindowClass = tab.WindowClass ?? string.Empty,
                        OriginalTitle = tab.OriginalTitle ?? string.Empty,
                        MatchTitleHint = string.IsNullOrEmpty(tab.MatchTitleHint)
                            ? (tab.OriginalTitle ?? string.Empty)
                            : tab.MatchTitleHint,
                        CustomLabel = tab.CustomLabel ?? string.Empty,
                        TemplateSlotId = tab.TemplateSlotId,
                        Left = tab.Left,
                        Top = tab.Top,
                        Right = tab.Right,
                        Bottom = tab.Bottom,
                        WasMaximized = tab.WasMaximized,
                    });
                }
            }

            migrated.Groups.Add(upgradedGroup);
        }

        return migrated;
    }

    internal static Guid SynthesizeDeterministicTabId(Guid groupId, int index, string? exePath, string? originalTitle)
    {
        string seed = $"{groupId:N}|{index}|{(exePath ?? string.Empty).ToLowerInvariant()}|{originalTitle ?? string.Empty}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        Span<byte> guidBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(guidBytes);
        // Set RFC 4122 version 5 / variant bits for clean canonical GUID formatting.
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        return new Guid(guidBytes);
    }
}
