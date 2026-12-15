using Flow.Domain.Entities.GitIntegration;

namespace Flow.Application.Abstractions;

public interface IRepositoryWorkspaceService
{
    Task<string> SynchronizeAsync(GitRepository repository, CancellationToken cancellationToken);

    Task<string> ReadContextAsync(IReadOnlyList<GitRepository> repositories, string query, CancellationToken cancellationToken);
}
