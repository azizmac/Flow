using System.Text.RegularExpressions;

namespace Flow.Application.Features.Ai;

/// <summary>Прототип B3. В B2 подбор не вызывает модель и не добавляет навыки в чат.</summary>
public static partial class SkillMatcher
{
    public sealed record Skill(string Name, string Description);

    public static IReadOnlyList<Skill> Examples { get; } =
    [
        new("spec", "Use when: ТЗ, спецификация, требования"),
        new("diagram", "Use when: draw.io, диаграмма, схема процесса"),
        new("plan", "Use when: декомпозиция, разбить на задачи"),
        new("test", "Use when: тест-кейсы, регрессия, проверка бага")
    ];

    public static IReadOnlyList<string> Match(string question, IEnumerable<Skill> skills)
    {
        var terms = Terms(question);
        const string prefix = "Use when:";
        return skills.Where(skill => skill.Description.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(skill => new
            {
                skill.Name,
                Score = skill.Description[prefix.Length..Math.Min(60, skill.Description.Length)]
                    .Split(',').Select(Terms).Where(trigger => trigger.IsSubsetOf(terms))
                    .Select(trigger => trigger.Count).DefaultIfEmpty().Max()
            })
            .Where(item => item.Score > 0).OrderByDescending(item => item.Score)
            .ThenBy(item => item.Name, StringComparer.Ordinal).Select(item => item.Name).ToArray();
    }

    private static HashSet<string> Terms(string value) =>
        Word().Matches(value.ToLowerInvariant()).Select(m => m.Length > 5 ? m.Value[..5] : m.Value)
            .ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
