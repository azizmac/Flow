using Flow.Domain.Entities;
using Flow.Domain.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Flow.Infrastructure.Persistence.Configurations.Ai;

internal sealed class AiConfiguration : IEntityTypeConfiguration<AiMemoryEntry>,
    IEntityTypeConfiguration<AiSession>, IEntityTypeConfiguration<AiMessage>, IEntityTypeConfiguration<AiSummary>
{
    public void Configure(EntityTypeBuilder<AiMemoryEntry> b)
    {
        b.ToTable("ai_memory_entries");
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Content).HasMaxLength(AiMemoryEntry.MaxLength);
        b.HasIndex(x => new { x.BoardId, x.ActorId, x.Scope, x.TaskId });
        b.HasOne<Board>().WithMany().HasForeignKey(x => x.BoardId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<AiSession> b)
    {
        b.ToTable("ai_sessions");
        b.Property(x => x.Id).ValueGeneratedNever();
        b.HasIndex(x => new { x.BoardId, x.ActorId, x.CreatedAt });
        b.HasOne<Board>().WithMany().HasForeignKey(x => x.BoardId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<AiMessage> b)
    {
        b.ToTable("ai_messages");
        b.HasKey(x => new { x.SessionId, x.Sequence });
        b.Property(x => x.Role).HasMaxLength(16);
        b.HasOne<AiSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<AiSummary> b)
    {
        b.ToTable("ai_summaries");
        b.HasKey(x => new { x.SessionId, x.Through });
        b.HasOne<AiMessage>().WithMany().HasForeignKey(x => new { x.SessionId, x.Through }).OnDelete(DeleteBehavior.Cascade);
    }
}
