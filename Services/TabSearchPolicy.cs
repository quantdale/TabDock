using System;
using System.Collections.Generic;
using System.IO;
using TabDock.Models;

namespace TabDock.Services;

public enum QuickSwitcherItemKind
{
    Tab,
    Workspace,
    Command,
}

public sealed class QuickSwitcherCommand
{
    public QuickSwitcherCommand(string id, string title, Action execute, string? shortcutHint = null)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Title = title ?? throw new ArgumentNullException(nameof(title));
        Execute = execute ?? throw new ArgumentNullException(nameof(execute));
        ShortcutHint = shortcutHint;
    }

    public string Id { get; }
    public string Title { get; }
    public string? ShortcutHint { get; }
    public Action Execute { get; }
}

public sealed class QuickSwitcherMatch
{
    public QuickSwitcherMatch(
        QuickSwitcherItemKind kind,
        string title,
        string subtitle,
        string? shortcutHint,
        Group? group,
        CapturedWindow? tab,
        QuickSwitcherCommand? command,
        int matchTier,
        int fieldPriority,
        long mruOrder,
        bool isCurrentWorkspace,
        int stableOrder)
    {
        Kind = kind;
        Title = title;
        Subtitle = subtitle;
        ShortcutHint = shortcutHint;
        Group = group;
        Tab = tab;
        Command = command;
        MatchTier = matchTier;
        FieldPriority = fieldPriority;
        MruOrder = mruOrder;
        IsCurrentWorkspace = isCurrentWorkspace;
        StableOrder = stableOrder;
    }

    public QuickSwitcherItemKind Kind { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string? ShortcutHint { get; }
    public Group? Group { get; }
    public CapturedWindow? Tab { get; }
    public QuickSwitcherCommand? Command { get; }

    /// <summary>3 = exact prefix, 2 = word-boundary, 1 = substring, 0 = unfiltered.</summary>
    public int MatchTier { get; }

    /// <summary>Higher value indicates a stronger matched field (e.g. DisplayLabel > ExeName > Group.Name).</summary>
    public int FieldPriority { get; }

    public long MruOrder { get; }
    public bool IsCurrentWorkspace { get; }
    public int StableOrder { get; }

    public string KindBadge => Kind switch
    {
        QuickSwitcherItemKind.Tab => Tab?.IsPinned == true ? "PIN" : "TAB",
        QuickSwitcherItemKind.Workspace => "WS",
        QuickSwitcherItemKind.Command => "CMD",
        _ => string.Empty,
    };

    public string AutomationName => string.IsNullOrWhiteSpace(Subtitle)
        ? $"{Kind}: {Title}"
        : $"{Kind}: {Title}, {Subtitle}";
}

/// <summary>
/// Pure, read-only ranking policy for the Ctrl+K Quick Switcher.
/// Never mutates <see cref="Group.Members"/> or the input collections.
/// Ranking order: exact-prefix &gt; word-boundary &gt; substring &gt; MRU tie-breaking.
/// </summary>
public static class TabSearchPolicy
{
    public const int TierUnfiltered = 0;
    public const int TierSubstring = 1;
    public const int TierWordBoundary = 2;
    public const int TierExactPrefix = 3;

    public static IReadOnlyList<QuickSwitcherMatch> Rank(
        string? query,
        IReadOnlyList<Group> groups,
        IReadOnlyList<QuickSwitcherCommand>? commands = null,
        Group? currentGroup = null,
        IReadOnlyDictionary<CapturedWindow, long>? mruTicks = null)
    {
        string normalizedQuery = query?.Trim() ?? string.Empty;
        bool hasQuery = normalizedQuery.Length > 0;
        var results = new List<QuickSwitcherMatch>();
        int stableOrder = 0;

        if (groups != null)
        {
            for (int gIndex = 0; gIndex < groups.Count; gIndex++)
            {
                Group group = groups[gIndex];
                if (group == null)
                    continue;

                bool isCurrent = ReferenceEquals(group, currentGroup);

                for (int mIndex = 0; mIndex < group.Members.Count; mIndex++)
                {
                    CapturedWindow member = group.Members[mIndex];
                    if (member == null)
                        continue;

                    string displayLabel = member.DisplayLabel ?? string.Empty;
                    string originalTitle = member.OriginalTitle ?? string.Empty;
                    string exeName = ExtractExecutableBaseName(member.ExePath);
                    string groupName = group.Name ?? string.Empty;

                    long mru = 0;
                    if (mruTicks != null && mruTicks.TryGetValue(member, out long recorded))
                        mru = recorded;
                    else if (mIndex == group.ActiveIndex)
                        mru = 1;

                    if (!hasQuery)
                    {
                        string subtitle = BuildTabSubtitle(groupName, exeName);
                        results.Add(new QuickSwitcherMatch(
                            QuickSwitcherItemKind.Tab,
                            displayLabel,
                            subtitle,
                            shortcutHint: null,
                            group: group,
                            tab: member,
                            command: null,
                            matchTier: TierUnfiltered,
                            fieldPriority: 3,
                            mruOrder: mru,
                            isCurrentWorkspace: isCurrent,
                            stableOrder: stableOrder++));
                    }
                    else
                    {
                        (int tier, int fieldPriority) = ScoreTabFields(
                            normalizedQuery,
                            displayLabel,
                            originalTitle,
                            exeName,
                            groupName);
                        if (tier > 0)
                        {
                            string subtitle = BuildTabSubtitle(groupName, exeName);
                            results.Add(new QuickSwitcherMatch(
                                QuickSwitcherItemKind.Tab,
                                displayLabel,
                                subtitle,
                                shortcutHint: null,
                                group: group,
                                tab: member,
                                command: null,
                                matchTier: tier,
                                fieldPriority: fieldPriority,
                                mruOrder: mru,
                                isCurrentWorkspace: isCurrent,
                                stableOrder: stableOrder++));
                        }
                    }
                }

                // Workspace entry
                string wsName = group.Name ?? string.Empty;
                int wsTier = hasQuery ? ScoreField(normalizedQuery, wsName) : TierUnfiltered;
                if (!hasQuery || wsTier > 0)
                {
                    string wsSubtitle = group.Members.Count == 1
                        ? "1 tab"
                        : $"{group.Members.Count} tabs";
                    results.Add(new QuickSwitcherMatch(
                        QuickSwitcherItemKind.Workspace,
                        wsName,
                        wsSubtitle,
                        shortcutHint: null,
                        group: group,
                        tab: null,
                        command: null,
                        matchTier: wsTier,
                        fieldPriority: hasQuery ? 2 : 2,
                        mruOrder: group.LastActiveUtc?.UtcTicks ?? 0,
                        isCurrentWorkspace: isCurrent,
                        stableOrder: stableOrder++));
                }
            }
        }

        if (commands != null)
        {
            for (int i = 0; i < commands.Count; i++)
            {
                QuickSwitcherCommand cmd = commands[i];
                if (cmd == null)
                    continue;

                int cmdTier = hasQuery ? ScoreField(normalizedQuery, cmd.Title) : TierUnfiltered;
                if (!hasQuery || cmdTier > 0)
                {
                    results.Add(new QuickSwitcherMatch(
                        QuickSwitcherItemKind.Command,
                        cmd.Title,
                        "Command",
                        shortcutHint: cmd.ShortcutHint,
                        group: null,
                        tab: null,
                        command: cmd,
                        matchTier: cmdTier,
                        fieldPriority: hasQuery ? 2 : 1,
                        mruOrder: 0,
                        isCurrentWorkspace: false,
                        stableOrder: stableOrder++));
                }
            }
        }

        results.Sort(CompareMatches);
        return results;
    }

    private static int CompareMatches(QuickSwitcherMatch a, QuickSwitcherMatch b)
    {
        int cmp = b.MatchTier.CompareTo(a.MatchTier);
        if (cmp != 0)
            return cmp;

        cmp = b.FieldPriority.CompareTo(a.FieldPriority);
        if (cmp != 0)
            return cmp;

        // Tabs before workspaces before commands when tier & field priority tie
        cmp = a.Kind.CompareTo(b.Kind);
        if (cmp != 0)
            return cmp;

        cmp = b.MruOrder.CompareTo(a.MruOrder);
        if (cmp != 0)
            return cmp;

        cmp = b.IsCurrentWorkspace.CompareTo(a.IsCurrentWorkspace);
        if (cmp != 0)
            return cmp;

        return a.StableOrder.CompareTo(b.StableOrder);
    }

    private static (int Tier, int FieldPriority) ScoreTabFields(
        string query,
        string displayLabel,
        string originalTitle,
        string exeName,
        string groupName)
    {
        int bestTier = 0;
        int bestPriority = 0;

        Consider(ScoreField(query, displayLabel), priority: 4, ref bestTier, ref bestPriority);
        Consider(ScoreField(query, originalTitle), priority: 3, ref bestTier, ref bestPriority);
        Consider(ScoreField(query, exeName), priority: 2, ref bestTier, ref bestPriority);
        Consider(ScoreField(query, groupName), priority: 1, ref bestTier, ref bestPriority);

        return (bestTier, bestPriority);
    }

    private static void Consider(int tier, int priority, ref int bestTier, ref int bestPriority)
    {
        if (tier > bestTier || (tier == bestTier && tier > 0 && priority > bestPriority))
        {
            bestTier = tier;
            bestPriority = priority;
        }
    }

    internal static int ScoreField(string query, string? candidate)
    {
        if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(candidate))
            return 0;

        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return TierExactPrefix;

        int searchFrom = 0;
        bool foundSubstring = false;
        while (searchFrom <= candidate.Length - query.Length)
        {
            int idx = candidate.IndexOf(query, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                break;

            foundSubstring = true;
            if (idx == 0 || IsWordBoundary(candidate[idx - 1]))
                return TierWordBoundary;

            searchFrom = idx + 1;
        }

        return foundSubstring ? TierSubstring : 0;
    }

    private static bool IsWordBoundary(char c)
        => char.IsWhiteSpace(c) || c is '-' or '_' or '.' or '/' or '\\' or ':' or '(' or '[';

    private static string ExtractExecutableBaseName(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return string.Empty;
        try
        {
            return Path.GetFileNameWithoutExtension(exePath) ?? string.Empty;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    private static string BuildTabSubtitle(string groupName, string exeName)
    {
        if (string.IsNullOrWhiteSpace(groupName))
            return exeName;
        if (string.IsNullOrWhiteSpace(exeName))
            return groupName;
        return $"{groupName} · {exeName}";
    }
}
