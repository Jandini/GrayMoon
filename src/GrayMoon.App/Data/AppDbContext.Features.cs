using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Data;

public partial class AppDbContext
{
    private static void ConfigureFeatureEntities(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkspaceFeature>(entity =>
        {
            entity.ToTable("WorkspaceFeatures");
            entity.HasKey(f => f.WorkspaceFeatureId);
            entity.Property(f => f.WorkspaceFeatureId).ValueGeneratedOnAdd();
            entity.HasIndex(f => new { f.WorkspaceId, f.Name }).IsUnique();
            // NOCASE: 'Foo' and 'foo' count as the same Feature name (E1). The strict migration step
            // recreates the matching index with the same collation for databases from before this change.
            entity.Property(f => f.Name).IsRequired().HasMaxLength(200).UseCollation("NOCASE");
            entity.Property(f => f.LastError).HasMaxLength(2000);
            entity.Property(f => f.LifecycleState).HasConversion<int>();
            entity.Property(f => f.BaseKind).HasConversion<int>();
            entity.HasOne(f => f.Workspace)
                .WithMany()
                .HasForeignKey(f => f.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.BaseWorkspaceFeature)
                .WithMany()
                .HasForeignKey(f => f.BaseWorkspaceFeatureId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkspaceFeatureContext>(entity =>
        {
            entity.ToTable("WorkspaceFeatureContexts");
            entity.HasKey(c => c.WorkspaceFeatureContextId);
            entity.Property(c => c.WorkspaceFeatureContextId).ValueGeneratedOnAdd();
            entity.Property(c => c.Kind).HasConversion<int>();
            entity.Property(c => c.StateRevision).HasDefaultValue(0L);
            entity.HasIndex(c => c.WorkspaceId)
                .IsUnique()
                .HasFilter("\"Kind\" = 0")
                .HasDatabaseName("IX_WorkspaceFeatureContexts_Workspace_KindWorkspace");
            entity.HasIndex(c => c.WorkspaceId, "IX_WorkspaceFeatureContexts_WorkspaceId")
                .HasDatabaseName("IX_WorkspaceFeatureContexts_WorkspaceId");
            entity.HasIndex(c => c.WorkspaceFeatureId)
                .IsUnique()
                .HasFilter("\"WorkspaceFeatureId\" IS NOT NULL")
                .HasDatabaseName("IX_WorkspaceFeatureContexts_FeatureId");
            entity.HasOne(c => c.Workspace)
                .WithMany()
                .HasForeignKey(c => c.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(c => c.WorkspaceFeature)
                .WithOne(f => f.Context)
                .HasForeignKey<WorkspaceFeatureContext>(c => c.WorkspaceFeatureId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceFeatureRepository>(entity =>
        {
            entity.ToTable("WorkspaceFeatureRepositories");
            entity.HasKey(r => r.WorkspaceFeatureRepositoryId);
            entity.Property(r => r.WorkspaceFeatureRepositoryId).ValueGeneratedOnAdd();
            entity.HasIndex(r => new { r.WorkspaceFeatureContextId, r.WorkspaceRepositoryId }).IsUnique();
            entity.HasIndex(r => r.WorkspaceRepositoryId)
                .HasDatabaseName("IX_WorkspaceFeatureRepositories_WorkspaceRepositoryId");
            entity.Property(r => r.WorktreePath).IsRequired().HasMaxLength(2000);
            entity.Property(r => r.BaseCommitSha).IsRequired().HasMaxLength(64);
            entity.Property(r => r.ParentBranchName).HasMaxLength(200);
            entity.Property(r => r.PinnedTag).HasMaxLength(200);
            entity.Property(r => r.IsReferenceSnapshot).HasDefaultValue(false);
            entity.Property(r => r.SourceBranchName).HasMaxLength(200);
            entity.Property(r => r.LastError).HasMaxLength(2000);
            entity.Property(r => r.State).HasConversion<int>();
            entity.HasOne(r => r.WorkspaceFeatureContext)
                .WithMany(c => c.FeatureRepositories)
                .HasForeignKey(r => r.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(r => r.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(r => r.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceRepositoryContextState>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryContextStates");
            entity.HasKey(s => s.WorkspaceRepositoryContextStateId);
            entity.Property(s => s.WorkspaceRepositoryContextStateId).ValueGeneratedOnAdd();
            entity.HasIndex(s => new { s.WorkspaceFeatureContextId, s.WorkspaceRepositoryId }).IsUnique();
            entity.Property(s => s.BranchName).HasMaxLength(200);
            entity.Property(s => s.CheckedOutTag).HasMaxLength(200);
            entity.Property(s => s.HeadCommit).HasMaxLength(64);
            entity.Property(s => s.GitVersion).HasMaxLength(100);
            entity.Property(s => s.EffectiveVersion).HasMaxLength(100);
            entity.Property(s => s.EffectiveVersionCommitSha).HasMaxLength(64);
            entity.Property(s => s.EffectiveVersionReasonCode).HasMaxLength(50);
            entity.Property(s => s.EffectiveVersionEvidenceKey).HasMaxLength(64);
            entity.Property(s => s.AgentHeadCommit).HasMaxLength(64);
            entity.Property(s => s.SyncStatus)
                // The sentinel is a value no row has. With a real status as the sentinel, a row inserted with that
                // status got the column default instead: a first row stored as "in sync" was saved as "sync".
                .HasDefaultValue(RepoSyncStatus.NeedsSync)
                .HasSentinel((RepoSyncStatus)(-1));
            entity.HasOne(s => s.WorkspaceFeatureContext)
                .WithMany(c => c.RepositoryStates)
                .HasForeignKey(s => s.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(s => s.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(s => s.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceRepositoryBranchBaseline>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryBranchBaselines");
            entity.HasKey(b => b.WorkspaceRepositoryBranchBaselineId);
            entity.Property(b => b.WorkspaceRepositoryBranchBaselineId).ValueGeneratedOnAdd();
            entity.HasIndex(b => new { b.WorkspaceFeatureContextId, b.WorkspaceRepositoryId, b.BranchName })
                .IsUnique()
                .HasDatabaseName("IX_WorkspaceRepositoryBranchBaselines_Context_Repo_Branch");
            entity.HasIndex(b => b.WorkspaceRepositoryId)
                .HasDatabaseName("IX_WorkspaceRepositoryBranchBaselines_WorkspaceRepositoryId");
            entity.Property(b => b.BranchName).IsRequired().HasMaxLength(200);
            entity.Property(b => b.ParentBranchName).IsRequired().HasMaxLength(200);
            entity.Property(b => b.BaseCommitSha).IsRequired().HasMaxLength(64);
            entity.Property(b => b.ResolvedStartRef).HasMaxLength(250);
            entity.HasOne(b => b.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(b => b.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(b => b.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(b => b.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceSelectedFeatureContext>(entity =>
        {
            entity.ToTable("WorkspaceSelectedFeatureContexts");
            entity.HasKey(s => s.WorkspaceId);
            entity.HasOne(s => s.Workspace)
                .WithOne()
                .HasForeignKey<WorkspaceSelectedFeatureContext>(s => s.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(s => s.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(s => s.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceOpenInRecentTool>(entity =>
        {
            entity.ToTable("WorkspaceOpenInRecentTools");
            entity.HasKey(t => new { t.WorkspaceId, t.ToolId });
            entity.Property(t => t.ToolId).HasMaxLength(32);
            entity.HasOne(t => t.Workspace)
                .WithMany()
                .HasForeignKey(t => t.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceRepositoryContextPullRequest>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryContextPullRequests");
            entity.HasKey(pr => pr.WorkspaceRepositoryContextPullRequestId);
            entity.Property(pr => pr.WorkspaceRepositoryContextPullRequestId).ValueGeneratedOnAdd();
            entity.HasIndex(pr => new { pr.WorkspaceFeatureContextId, pr.WorkspaceRepositoryId }).IsUnique();
            entity.Property(pr => pr.State).HasMaxLength(20);
            entity.Property(pr => pr.MergeableState).HasMaxLength(50);
            entity.Property(pr => pr.HtmlUrl).HasMaxLength(500);
            entity.HasOne(pr => pr.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(pr => pr.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(pr => pr.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(pr => pr.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceRepositoryContextAction>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryContextActions");
            entity.HasKey(a => a.WorkspaceRepositoryContextActionId);
            entity.Property(a => a.WorkspaceRepositoryContextActionId).ValueGeneratedOnAdd();
            entity.HasIndex(a => new { a.WorkspaceFeatureContextId, a.WorkspaceRepositoryId }).IsUnique();
            entity.Property(a => a.Status).HasMaxLength(20);
            entity.Property(a => a.HtmlUrl).HasMaxLength(500);
            entity.Property(a => a.BranchName).HasMaxLength(200);
            entity.Property(a => a.WorkflowName).HasMaxLength(200);
            entity.HasOne(a => a.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(a => a.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(a => a.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(a => a.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceGitContextRepositoryStatus>(entity =>
        {
            entity.ToTable("WorkspaceGitContextRepositoryStatuses");
            entity.HasKey(s => s.WorkspaceGitContextRepositoryStatusId);
            entity.Property(s => s.WorkspaceGitContextRepositoryStatusId).ValueGeneratedOnAdd();
            entity.HasIndex(s => new { s.WorkspaceFeatureContextId, s.WorkspaceRepositoryId }).IsUnique();
            entity.Property(s => s.BranchName).HasMaxLength(200);
            entity.Property(s => s.HeadCommit).HasMaxLength(64);
            entity.Property(s => s.LastErrorCode).HasMaxLength(100);
            entity.Property(s => s.LastErrorMessage).HasMaxLength(2000);
            // Persisted column name predates the Agent -> Worker rename; do not change it (existing databases).
            entity.Property(s => s.WorkerScannedAt).HasColumnName("AgentScannedAt");
            entity.HasOne(s => s.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(s => s.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(s => s.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(s => s.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceGitContextChangeEntry>(entity =>
        {
            entity.ToTable("WorkspaceGitContextChangeEntries");
            entity.HasKey(e => e.WorkspaceGitContextChangeEntryId);
            entity.Property(e => e.WorkspaceGitContextChangeEntryId).ValueGeneratedOnAdd();
            entity.HasIndex(e => new { e.WorkspaceFeatureContextId, e.WorkspaceRepositoryId, e.Path })
                .HasDatabaseName("IX_WorkspaceGitContextChangeEntries_Context_Repo_Path");
            entity.HasIndex(e => new { e.WorkspaceFeatureContextId, e.Path })
                .HasDatabaseName("IX_WorkspaceGitContextChangeEntries_Context_Path");

            entity.Property(e => e.Path).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.OriginalPath).HasMaxLength(2000);
            entity.Property(e => e.IndexChange).HasConversion<int>();
            entity.Property(e => e.WorktreeChange).HasConversion<int>();
            entity.HasOne(e => e.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(e => e.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(e => e.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceFileContextState>(entity =>
        {
            entity.ToTable("WorkspaceFileContextStates");
            entity.HasKey(s => s.WorkspaceFileContextStateId);
            entity.Property(s => s.WorkspaceFileContextStateId).ValueGeneratedOnAdd();
            entity.HasIndex(s => new { s.WorkspaceFeatureContextId, s.FileId }).IsUnique();
            entity.HasOne(s => s.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(s => s.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(s => s.File)
                .WithMany()
                .HasForeignKey(s => s.FileId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceGitContextBranchHistory>(entity =>
        {
            entity.ToTable("WorkspaceGitContextBranchHistories");
            entity.HasKey(h => h.Id);
            entity.HasIndex(h => new { h.WorkspaceFeatureContextId, h.WorkspaceRepositoryId })
                .IsUnique()
                .HasDatabaseName("IX_WorkspaceGitContextBranchHistories_Context_Repo");
            entity.HasIndex(h => h.WorkspaceRepositoryId)
                .HasDatabaseName("IX_WorkspaceGitContextBranchHistories_WorkspaceRepositoryId");
            entity.Property(h => h.RangePolicy).HasConversion<int>();
            entity.Property(h => h.Coverage).HasConversion<int>();
            entity.Property(h => h.ParentSource).HasConversion<int>();
            entity.Property(h => h.State).HasConversion<int>();
            entity.HasOne(h => h.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(h => h.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(h => h.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(h => h.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceGitContextCommit>(entity =>
        {
            entity.ToTable("WorkspaceGitContextCommits");
            entity.HasKey(c => c.Id);
            entity.HasIndex(c => new { c.HistoryId, c.Sha })
                .IsUnique()
                .HasDatabaseName("IX_WorkspaceGitContextCommits_History_Sha");
            entity.HasIndex(c => new { c.HistoryId, c.Ordinal })
                .HasDatabaseName("IX_WorkspaceGitContextCommits_History_Ordinal");
            entity.Property(c => c.Flags).HasConversion<int>();
            entity.HasOne(c => c.History)
                .WithMany()
                .HasForeignKey(c => c.HistoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceGitContextCommitFile>(entity =>
        {
            entity.ToTable("WorkspaceGitContextCommitFiles");
            entity.HasKey(f => f.Id);
            entity.HasIndex(f => new { f.CommitId, f.Seq })
                .HasDatabaseName("IX_WorkspaceGitContextCommitFiles_Commit_Seq");
            entity.Property(f => f.Kind).HasConversion<int>();
            entity.HasOne(f => f.Commit)
                .WithMany(c => c.Files)
                .HasForeignKey(f => f.CommitId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
