using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TabDock.Models;

namespace TabDock.Services;

public enum WorkspaceMatchTier
{
    Tier1Exact,
    Tier2UniqueExeClass,
    Ambiguous,
    Missing,
}

public sealed record WorkspaceSlotMatch(
    WorkspaceTemplateSlot Slot,
    WorkspaceMatchTier Tier,
    WindowCaptureTarget? MatchedTarget,
    IReadOnlyList<WindowCaptureTarget> AmbiguousCandidates)
{
    public bool IsPreMatched => Tier is WorkspaceMatchTier.Tier1Exact or WorkspaceMatchTier.Tier2UniqueExeClass;
}

/// <summary>
/// Pure, deterministic 1:1 bipartite window matcher for workspace restoration.
/// Never performs I/O or native Win32 calls; operates solely on a snapshot of
/// template/persisted slots and eligible live WindowCaptureTargets.
///
/// Strict tiers:
/// - Tier 1: Case-insensitive canonical ExePath + exact WindowClass + normalized
///   title hint match, ONLY when strictly 1:1 (no competing slots or candidates).
/// - Tier 2: Case-insensitive canonical ExePath + exact WindowClass when
///   strictly 1 remaining slot matches 1 remaining candidate.
/// - Tier 3: Any remaining slot with >=1 matching remaining candidate ->
///   Ambiguous(candidates). Zero silent guessing.
/// - Missing: Remaining slots with zero eligible matching candidates.
/// </summary>
public static class WorkspaceWindowMatcher
{
    public static IReadOnlyList<WorkspaceSlotMatch> Match(
        IReadOnlyList<PersistedTabMetadata> persistedTabs,
        IReadOnlyList<WindowCaptureTarget> eligibleCandidates)
    {
        if (persistedTabs == null)
            throw new ArgumentNullException(nameof(persistedTabs));

        var slots = new List<WorkspaceTemplateSlot>(persistedTabs.Count);
        foreach (PersistedTabMetadata tab in persistedTabs)
        {
            if (tab != null)
                slots.Add(WorkspaceTemplateSlot.FromPersistedTab(tab));
        }

        return Match(slots, eligibleCandidates);
    }

    public static IReadOnlyList<WorkspaceSlotMatch> Match(
        IReadOnlyList<WorkspaceTemplateSlot> slots,
        IReadOnlyList<WindowCaptureTarget> eligibleCandidates)
    {
        if (slots == null)
            throw new ArgumentNullException(nameof(slots));
        if (eligibleCandidates == null)
            throw new ArgumentNullException(nameof(eligibleCandidates));

        // Deduplicate candidates by HWND and drop invalid entries.
        var candidates = new List<NormalizedCandidate>(eligibleCandidates.Count);
        var seenHwnds = new HashSet<IntPtr>();
        for (int i = 0; i < eligibleCandidates.Count; i++)
        {
            WindowCaptureTarget? target = eligibleCandidates[i];
            if (target == null || target.Hwnd == IntPtr.Zero || !seenHwnds.Add(target.Hwnd))
                continue;

            string exe = NormalizeExePath(target.ExePath);
            string cls = (target.ClassName ?? string.Empty).Trim();
            if (exe.Length == 0 || cls.Length == 0)
                continue;

            candidates.Add(new NormalizedCandidate(
                Index: candidates.Count,
                Target: target,
                NormalizedExe: exe,
                WindowClass: cls,
                NormalizedTitle: NormalizeTitle(target.Title)));
        }

        var normalizedSlots = new List<NormalizedSlot>(slots.Count);
        for (int i = 0; i < slots.Count; i++)
        {
            WorkspaceTemplateSlot slot = slots[i];
            normalizedSlots.Add(new NormalizedSlot(
                Index: i,
                Slot: slot,
                NormalizedExe: NormalizeExePath(slot.ExePath),
                WindowClass: (slot.WindowClass ?? string.Empty).Trim(),
                NormalizedTitleHint: NormalizeTitle(slot.TitleHint)));
        }

        var results = new WorkspaceSlotMatch?[slots.Count];
        var usedSlots = new HashSet<int>();
        var usedCandidates = new HashSet<int>();

        // Tier 1: Canonical ExePath + Exact WindowClass + Normalized TitleHint (strictly unique 1:1).
        var tier1Pairs = new List<(int SlotIndex, int CandidateIndex)>();
        foreach (NormalizedSlot slot in normalizedSlots)
        {
            if (slot.NormalizedExe.Length == 0 || slot.WindowClass.Length == 0 || slot.NormalizedTitleHint.Length == 0)
                continue;

            foreach (NormalizedCandidate candidate in candidates)
            {
                if (string.Equals(slot.NormalizedExe, candidate.NormalizedExe, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(slot.WindowClass, candidate.WindowClass, StringComparison.Ordinal)
                    && string.Equals(slot.NormalizedTitleHint, candidate.NormalizedTitle, StringComparison.OrdinalIgnoreCase))
                {
                    tier1Pairs.Add((slot.Index, candidate.Index));
                }
            }
        }

        var tier1SlotDegree = new Dictionary<int, int>();
        var tier1CandidateDegree = new Dictionary<int, int>();
        foreach ((int sIdx, int cIdx) in tier1Pairs)
        {
            tier1SlotDegree[sIdx] = tier1SlotDegree.GetValueOrDefault(sIdx) + 1;
            tier1CandidateDegree[cIdx] = tier1CandidateDegree.GetValueOrDefault(cIdx) + 1;
        }

        foreach ((int sIdx, int cIdx) in tier1Pairs)
        {
            if (tier1SlotDegree[sIdx] == 1 && tier1CandidateDegree[cIdx] == 1)
            {
                usedSlots.Add(sIdx);
                usedCandidates.Add(cIdx);
                results[sIdx] = new WorkspaceSlotMatch(
                    normalizedSlots[sIdx].Slot,
                    WorkspaceMatchTier.Tier1Exact,
                    candidates[cIdx].Target,
                    Array.Empty<WindowCaptureTarget>());
            }
        }

        // Tier 2: Unique 1:1 Canonical ExePath + Exact WindowClass among remaining unassigned items.
        var tier2Pairs = new List<(int SlotIndex, int CandidateIndex)>();
        foreach (NormalizedSlot slot in normalizedSlots)
        {
            if (usedSlots.Contains(slot.Index))
                continue;
            if (slot.NormalizedExe.Length == 0 || slot.WindowClass.Length == 0)
                continue;

            foreach (NormalizedCandidate candidate in candidates)
            {
                if (usedCandidates.Contains(candidate.Index))
                    continue;
                if (string.Equals(slot.NormalizedExe, candidate.NormalizedExe, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(slot.WindowClass, candidate.WindowClass, StringComparison.Ordinal))
                {
                    tier2Pairs.Add((slot.Index, candidate.Index));
                }
            }
        }

        var tier2SlotDegree = new Dictionary<int, int>();
        var tier2CandidateDegree = new Dictionary<int, int>();
        foreach ((int sIdx, int cIdx) in tier2Pairs)
        {
            tier2SlotDegree[sIdx] = tier2SlotDegree.GetValueOrDefault(sIdx) + 1;
            tier2CandidateDegree[cIdx] = tier2CandidateDegree.GetValueOrDefault(cIdx) + 1;
        }

        foreach ((int sIdx, int cIdx) in tier2Pairs)
        {
            if (tier2SlotDegree[sIdx] == 1 && tier2CandidateDegree[cIdx] == 1)
            {
                usedSlots.Add(sIdx);
                usedCandidates.Add(cIdx);
                results[sIdx] = new WorkspaceSlotMatch(
                    normalizedSlots[sIdx].Slot,
                    WorkspaceMatchTier.Tier2UniqueExeClass,
                    candidates[cIdx].Target,
                    Array.Empty<WindowCaptureTarget>());
            }
        }

        // Tier 3 (Ambiguous) and Missing for all remaining unassigned slots.
        foreach (NormalizedSlot slot in normalizedSlots)
        {
            if (usedSlots.Contains(slot.Index))
                continue;

            var matchingCandidates = new List<WindowCaptureTarget>();
            if (slot.NormalizedExe.Length > 0)
            {
                foreach (NormalizedCandidate candidate in candidates)
                {
                    if (usedCandidates.Contains(candidate.Index))
                        continue;

                    bool exeMatches = string.Equals(slot.NormalizedExe, candidate.NormalizedExe, StringComparison.OrdinalIgnoreCase);
                    bool classMatches = slot.WindowClass.Length == 0
                        || string.Equals(slot.WindowClass, candidate.WindowClass, StringComparison.Ordinal);

                    if (exeMatches && classMatches)
                        matchingCandidates.Add(candidate.Target);
                }
            }

            if (matchingCandidates.Count > 0)
            {
                results[slot.Index] = new WorkspaceSlotMatch(
                    slot.Slot,
                    WorkspaceMatchTier.Ambiguous,
                    MatchedTarget: null,
                    AmbiguousCandidates: matchingCandidates);
            }
            else
            {
                results[slot.Index] = new WorkspaceSlotMatch(
                    slot.Slot,
                    WorkspaceMatchTier.Missing,
                    MatchedTarget: null,
                    AmbiguousCandidates: Array.Empty<WindowCaptureTarget>());
            }
        }

        var finalResults = new List<WorkspaceSlotMatch>(slots.Count);
        for (int i = 0; i < results.Length; i++)
            finalResults.Add(results[i]!);
        return finalResults;
    }

    internal static string NormalizeExePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string trimmed = path.Trim();
        try
        {
            if (Path.IsPathFullyQualified(trimmed) && !ProductStorage.HasUnsupportedNamespace(trimmed))
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception)
        {
            // Keep trimmed spelling for non-filesystem or malformed strings.
        }
        return trimmed;
    }

    internal static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var sb = new StringBuilder(title.Length);
        bool previousWhitespace = false;
        foreach (char ch in title.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!previousWhitespace)
                {
                    sb.Append(' ');
                    previousWhitespace = true;
                }
            }
            else
            {
                sb.Append(ch);
                previousWhitespace = false;
            }
        }
        return sb.ToString();
    }

    private readonly record struct NormalizedSlot(
        int Index,
        WorkspaceTemplateSlot Slot,
        string NormalizedExe,
        string WindowClass,
        string NormalizedTitleHint);

    private readonly record struct NormalizedCandidate(
        int Index,
        WindowCaptureTarget Target,
        string NormalizedExe,
        string WindowClass,
        string NormalizedTitle);
}
