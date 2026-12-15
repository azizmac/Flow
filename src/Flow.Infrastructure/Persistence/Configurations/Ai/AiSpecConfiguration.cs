using Flow.Domain.Entities;
using Flow.Domain.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Flow.Infrastructure.Persistence.Configurations.Ai;

internal sealed class AiSpecConfiguration : IEntityTypeConfiguration<AiSpec>,
    IEntityTypeConfiguration<AiPlan>, IEntityTypeConfiguration<AiPlanApplication>
{
    public void Configure(EntityTypeBuilder<AiSpec> b)
    {
        b.ToTable("ai_artifacts");
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Sources).HasColumnType("jsonb");
        b.Property(x => x.Remarks).HasColumnType("jsonb");
        b.HasIndex(x => new { x.BoardId, x.ActorId, x.CreatedAt });
        b.HasIndex(x => new { x.DocumentId, x.Version }).IsUnique();
        b.HasOne<Board>().WithMany().HasForeignKey(x => x.BoardId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<AiSpec>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.NoAction);
    }

    public void Configure(EntityTypeBuilder<AiPlan> b)
    {
        b.ToTable("ai_plans");
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Items).HasColumnType("jsonb");
        b.Property(x => x.State).HasConversion<string>();
        b.HasOne<AiSpec>().WithMany().HasForeignKey(x => x.SpecId).OnDelete(DeleteBehavior.Cascade);
    }

    public void Configure(EntityTypeBuilder<AiPlanApplication> b)
    {
        b.ToTable("ai_plan_applications");
        b.HasKey(x => x.PlanId);
        b.Property(x => x.PlanId).ValueGeneratedNever();
        b.Property(x => x.Result).HasColumnType("jsonb");
        b.HasIndex(x => new { x.BoardId, x.OperationId }).IsUnique();
        b.HasOne<AiPlan>().WithOne().HasForeignKey<AiPlanApplication>(x => x.PlanId).OnDelete(DeleteBehavior.Cascade);
    }
}
