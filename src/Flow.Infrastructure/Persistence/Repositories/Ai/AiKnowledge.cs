using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Flow.Application.Features.Ai;
using Flow.Domain.Entities.GitIntegration;
using Flow.Infrastructure.Repositories;
using Flow.Shared.Contracts.Ai;
using Flow.Shared.Contracts.Search;
using Microsoft.EntityFrameworkCore;

namespace Flow.Infrastructure.Persistence.Repositories.Ai;

/// <summary>Задачи читаем из первичного источника. Индекс вложений нужен только для извлечённого текста.</summary>
internal sealed partial class AiKnowledge(FlowDbContext db, GitRepositoryWorkspaceService workspace) : IAiKnowledge
{
    [GeneratedRegex(@"[\p{L}\p{N}_-]{3,64}")]
    private static partial Regex Words();

    private IQueryable<GitRepository> Repositories(Guid boardId) =>
        from repository in db.GitRepositories.AsNoTracking()
        join binding in db.GitRepositoryBoards on repository.Id equals binding.RepositoryId
        where binding.BoardId == boardId && repository.IsActive && repository.LastSyncedCommit != null &&
              (repository.SyncState == GitWorkspaceSyncState.Ready || repository.SyncState == GitWorkspaceSyncState.Failed)
        select repository;

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string TaskHash(string code, string title, string? description) =>
        Hash($"{code}\0{title}\0{description}");

    public async Task<List<AiExcerpt>> FindAsync(Guid boardId, string question, bool local, CancellationToken token)
    {
        var terms = Words().Matches(question.ToLowerInvariant()).Select(m => m.Value).Distinct().Take(16).ToArray();
        if (terms.Length == 0) return [];
        var candidates = new List<(int Score, AiExcerpt Excerpt)>();

        void Consider(AiSpecSource source, string text)
        {
            var score = 0;
            var first = text.Length;
            foreach (var term in terms)
            {
                if (source.Title.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 3;
                var hit = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (hit < 0) continue;
                first = Math.Min(hit, first);
                score++;
            }
            if (score == 0 || text.Length == 0) return;
            var start = first == text.Length ? 0 : Math.Max(0, first - 300);
            if (char.IsLowSurrogate(text[start])) start--;
            var end = Math.Min(text.Length, start + 1200);
            if (char.IsHighSurrogate(text[end - 1])) end--;
            candidates.Add((score, new AiExcerpt(source, text[start..end])));
        }

        // Отбираем до LIMIT и только внутри текущего проекта, в том числе при поиске по коду.
        var patterns = terms.Select(s => "%" + s.Replace("_", "\\_") + "%").ToArray();
        var tasks = db.TaskItems.AsNoTracking().Where(t => t.BoardId == boardId);
        var codes = terms.Where(s => Regex.IsMatch(s, "^[a-z][a-z0-9]{1,9}-[1-9][0-9]{0,8}$"))
            .Select(s => Domain.Entities.TaskCode.FromValue(s.ToUpperInvariant())).ToArray();
        var matches = await tasks.Where(t => codes.Contains(t.Code) ||
                patterns.Any(pattern => EF.Functions.ILike(t.Title + "\n" + (t.Description ?? ""), pattern, "\\")))
            .OrderByDescending(t => codes.Contains(t.Code)).ThenByDescending(t => t.UpdatedAt).ThenBy(t => t.Id)
            .Select(t => new { t.Id, t.Code, t.Title, t.Description }).Take(100).ToListAsync(token);
        foreach (var row in matches)
        {
            var name = $"{row.Code.Value} {row.Title}";
            Consider(new($"task:{row.Id:N}", name, TaskHash(row.Code.Value, row.Title, row.Description),
                $"/tasks/{row.Id}"), $"{name}\n{row.Description}");
        }

        if (local)
        {
            var attachments = await (
                from chunk in db.SearchChunks.AsNoTracking()
                join file in db.Attachments on chunk.SourceId equals file.Id
                join task in tasks on file.TaskId equals task.Id
                where chunk.SourceType == SearchSourceType.Attachment && chunk.BoardId == boardId &&
                      file.BoardId == boardId && chunk.SourceUpdatedAt == file.UploadedAt &&
                      patterns.Any(pattern => EF.Functions.ILike(chunk.Content, pattern, "\\"))
                orderby file.UploadedAt descending, chunk.Id
                select new { file.Id, file.TaskId, file.FileName, file.ContentHash, chunk.Content }
            ).Take(80).ToListAsync(token);
            foreach (var row in attachments)
                Consider(new($"file:{row.Id:N}", row.FileName, Convert.ToHexStringLower(row.ContentHash),
                    $"/tasks/{row.TaskId}"), row.Content);

            var repos = await Repositories(boardId).OrderBy(r => r.Id).Take(20).ToListAsync(token);
            if (repos.Count > 0)
            {
                var snapshot = await workspace.CreateAnalysisDirectoryAsync(repos, token);
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = 20,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Hidden
                };
                var remaining = 16 * 1024 * 1024;
                foreach (var repo in repos)
                {
                    var root = Path.Combine(snapshot, $"repository-{repo.Id:N}");
                    var docs = new DirectoryInfo(Path.Combine(root, "docs"));
                    if (!docs.Exists) continue;
                    foreach (var file in docs.EnumerateFiles("*", options)
                        .Where(f => f.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                            f.Extension.Equals(".drawio", StringComparison.OrdinalIgnoreCase)).Take(2000))
                    {
                        token.ThrowIfCancellationRequested();
                        var diagram = file.Extension.Equals(".drawio", StringComparison.OrdinalIgnoreCase);
                        if (file.Length == 0 || file.Length > (diagram ? 1048576 : 524288) || file.Length > remaining)
                            continue;
                        remaining -= (int)file.Length;
                        var text = await File.ReadAllTextAsync(file.FullName, token);
                        if (text.Contains('\0') || text.Contains('\uFFFD')) continue;
                        var path = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                        if (path.Any(char.IsControl)) continue;
                        var sections = diagram ? DiagramKnowledge.Sections(text) : Regex.Split(text, @"(?m)(?=^#{1,6} )");
                        foreach (var section in sections.Take(250))
                        {
                            var heading = section.StartsWith('#') ? section.Split('\n', 2)[0].Trim('#', ' ', '\r') : "";
                            if (diagram) heading = section.Split('\n', 2)[0];
                            var name = $"{repo.FullName}/{path} {heading[..Math.Min(120, heading.Length)]}".Trim();
                            Consider(new($"doc:{repo.Id:N}:{Hash(path + "\0" + section)}", name, repo.LastSyncedCommit!, null), section);
                        }
                    }
                }
            }
        }

        return candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Excerpt.Source.Key, StringComparer.Ordinal)
            .DistinctBy(c => c.Excerpt.Source.Key).Take(5).Select(c => c.Excerpt).ToList();
    }

    public async Task CheckAsync(Guid boardId, IReadOnlyList<AiSpecSource> sources, CancellationToken token)
    {
        foreach (var source in sources)
        {
            var parts = source.Key.Split(':');
            var id = Guid.ParseExact(parts[1], "N");
            bool current;
            switch (parts[0])
            {
                case "task":
                    var task = await db.TaskItems.AsNoTracking().Where(t => t.Id == id && t.BoardId == boardId)
                        .Select(t => new { t.Code, t.Title, t.Description }).SingleOrDefaultAsync(token);
                    current = task != null && TaskHash(task.Code.Value, task.Title, task.Description) == source.Revision;
                    break;
                case "file":
                    var file = await (from f in db.Attachments.AsNoTracking()
                                      join t in db.TaskItems on f.TaskId equals t.Id
                                      where f.Id == id && f.BoardId == boardId && t.BoardId == boardId
                                      select new { f.ContentHash, f.TaskId }).SingleOrDefaultAsync(token);
                    current = file != null && Convert.ToHexStringLower(file.ContentHash) == source.Revision &&
                              $"/tasks/{file.TaskId}" == source.Url;
                    break;
                case "doc":
                    current = await Repositories(boardId).AnyAsync(r => r.Id == id && r.LastSyncedCommit == source.Revision, token);
                    break;
                default:
                    current = false;
                    break;
            }
            if (!current) throw new AiSpecConflictException("Источник изменён или недоступен. Составьте новый черновик.");
        }
    }
}
