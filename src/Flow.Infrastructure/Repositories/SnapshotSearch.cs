using System.Text.Json;
using System.Text.RegularExpressions;
using Flow.Domain.Entities.GitIntegration;

namespace Flow.Infrastructure.Repositories;

/// <summary>Только Flow читает снимок. В модель уходят фрагменты с путями и номерами строк, без файлового доступа.</summary>
internal static partial class SnapshotSearch
{
    private sealed record Source(string Repository, string Path, int Line, string Text, int Score);

    [GeneratedRegex(@"[\p{L}\p{N}_]{3,64}")]
    private static partial Regex Words();

    public static async Task<string> ReadAsync(
        string snapshot, IReadOnlyList<GitRepository> repositories, string query, CancellationToken token)
    {
        var terms = Words().Matches(query).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(24).ToArray();
        var selected = new List<Source>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Hidden,
            MaxRecursionDepth = 35
        };
        foreach (var repo in repositories)
        {
            var root = Path.Combine(snapshot, $"repository-{repo.Id:N}");
            var candidates = new PriorityQueue<Source, int>();
            var remaining = 32 * 1024 * 1024;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options).Take(10000))
            {
                token.ThrowIfCancellationRequested();
                if (file.Length is 0 or > 524288 || file.Length > remaining || file.Name.EndsWith(".min.js")) continue;
                remaining -= (int)file.Length;
                var text = await File.ReadAllTextAsync(file.FullName, token);
                if (text.Contains('\0') || text.Contains('\uFFFD')) continue;
                var path = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                var score = file.Name.Equals("README.md", StringComparison.OrdinalIgnoreCase) ? 8 : 0;
                var first = -1;
                foreach (var term in terms)
                {
                    if (path.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 4;
                    var hit = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                    if (hit < 0) continue;
                    score++;
                    if (first < 0 || hit < first) first = hit;
                }
                if (score == 0) continue;
                if (candidates.Count >= 24 && candidates.TryPeek(out _, out var minimum) && minimum >= score) continue;
                var start = first <= 300 ? 0 : text.LastIndexOf('\n', first - 300) + 1;
                if (first - start > 1000) start = first - 300;
                var line = 1 + text.AsSpan(0, start).Count('\n');
                candidates.Enqueue(new(repo.FullName, path, line, text.Substring(start, Math.Min(1800, text.Length - start)), score), score);
                if (candidates.Count > 24) candidates.Dequeue();
            }
            selected.AddRange(candidates.UnorderedItems.Select(x => x.Element)
                .OrderByDescending(x => x.Score).ThenBy(x => x.Path, StringComparer.Ordinal)
                .Take(Math.Max(1, 24 / repositories.Count)));
        }
        return JsonSerializer.Serialize(selected.OrderByDescending(x => x.Score).Take(24)
            .Select(x => new { x.Repository, x.Path, x.Line, x.Text }));
    }
}
