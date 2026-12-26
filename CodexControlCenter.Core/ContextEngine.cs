using System.Text;

namespace CodexControlCenter.Core;

public enum ContextPolicy { Pin, Auto, Once, Exclude }
public enum CapsuleDepth { Minimal, Balanced, Full }

public sealed record ContextEntry(Guid Id, string Source, string Text, ContextPolicy Policy, string Reason,
    VideoFocusSelection? Video = null)
{
    public static ContextEntry Attach(string source, string text, string reason) =>
        new(Guid.NewGuid(), source, text, ContextPolicy.Once, reason);

    public override string ToString() => $"{Source} · {Policy switch
    {
        ContextPolicy.Pin => "Every message",
        ContextPolicy.Once => "This message",
        ContextPolicy.Auto => "If there’s room",
        _ => "Off"
    }}";
}

public sealed record ContextDecision(ContextEntry Entry, bool Included, string Reason, bool ConsumeOnAcceptance);

public sealed record ContextPreview(string OutboundText, IReadOnlyList<ContextDecision> Decisions, int EstimatedTokens);

public sealed record TaskCapsule(string Task, string Goal, string Constraints, string AcceptanceCriteria,
    string ExpectedResult, string ProtectedAreas, string Plan);

public static class ContextEngine
{
    public const int MaxEntryChars = 24_000;

    public static int Estimate(string text) => (Encoding.UTF8.GetByteCount(text) + 3) / 4;

    public static ContextPreview Prepare(string input, IEnumerable<ContextEntry> entries,
        CapsuleDepth depth = CapsuleDepth.Balanced)
    {
        var budget = depth switch { CapsuleDepth.Minimal => 2_000, CapsuleDepth.Balanced => 6_000, _ => 14_000 };
        var outgoing = new StringBuilder(input);
        var seen = new HashSet<string>(StringComparer.Ordinal) { Normalize(input) };
        var decisions = new List<ContextDecision>();
        foreach (var entry in entries.OrderBy(x => x.Policy switch
        {
            ContextPolicy.Pin => 0,
            ContextPolicy.Once => 1,
            ContextPolicy.Auto => 2,
            _ => 3
        }))
        {
            var content = Normalize(entry.Text);
            var reason = entry.Policy switch
            {
                ContextPolicy.Exclude => "Excluded by policy",
                ContextPolicy.Auto when depth == CapsuleDepth.Minimal => "Auto excerpts omitted in Minimal",
                _ when content.Length == 0 => "Empty",
                _ when content.Length > MaxEntryChars => "Excerpt exceeds the per-item limit",
                _ when seen.Contains(content) => "Duplicate text",
                _ => null
            };
            var block = $"\n\n--- {SafeLabel(entry.Source)} ---\n{entry.Text.Trim()}";
            if (reason is null && Estimate(outgoing.ToString()) + Estimate(block) > budget)
                reason = "Context budget exceeded";
            if (reason is null)
            {
                outgoing.Append(block);
                seen.Add(content);
            }
            decisions.Add(new(entry, reason is null, reason ?? entry.Reason,
                entry.Policy == ContextPolicy.Once && (reason is null || reason == "Duplicate text")));
        }
        var text = outgoing.ToString();
        return new ContextPreview(text, decisions, Estimate(text));
    }

    public static ContextPreview Simplify(TaskCapsule capsule, IEnumerable<ContextEntry> entries, CapsuleDepth depth)
    {
        var lines = new StringBuilder();
        void Add(string label, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (lines.Length > 0) lines.AppendLine().AppendLine();
            lines.Append(label).AppendLine().Append(text.Trim());
        }

        Add("Task", capsule.Task);
        Add("Goal", capsule.Goal);
        Add("Constraints", capsule.Constraints);
        Add("Acceptance criteria", capsule.AcceptanceCriteria);
        Add("Expected result", capsule.ExpectedResult);
        Add("Protected areas", capsule.ProtectedAreas);
        Add("Requested agent profile", capsule.Plan);
        return Prepare(lines.ToString(), entries, depth);
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();
    private static string SafeLabel(string source) =>
        new(source.Where(ch => !char.IsControl(ch)).Take(160).ToArray());
}
