using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Data;

public partial class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
        // EF Core saves a single row without a transaction by default. That save would take no write lease, because
        // the lease of a save is taken when its transaction starts (DatabaseWriteInterceptor).
        Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
    }

    public DbSet<Connector> Connectors => Set<Connector>();
    public DbSet<Repository> Repositories => Set<Repository>();
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceRepositoryLink> WorkspaceRepositories => Set<WorkspaceRepositoryLink>();
    public DbSet<WorkspaceRepositoryPullRequest> WorkspaceRepositoryPullRequests => Set<WorkspaceRepositoryPullRequest>();
    public DbSet<WorkspaceRepositoryAction> WorkspaceRepositoryActions => Set<WorkspaceRepositoryAction>();
    public DbSet<WorkspaceProject> WorkspaceProjects => Set<WorkspaceProject>();
    public DbSet<ProjectDependency> ProjectDependencies => Set<ProjectDependency>();
    public DbSet<AmbiguousPackageReference> AmbiguousPackageReferences => Set<AmbiguousPackageReference>();
    public DbSet<RepositoryBranch> RepositoryBranches => Set<RepositoryBranch>();
    public DbSet<WorkspaceFile> WorkspaceFiles => Set<WorkspaceFile>();
    public DbSet<WorkspaceFileVersionConfig> WorkspaceFileVersionConfigs => Set<WorkspaceFileVersionConfig>();
    public DbSet<WorkspaceFileLineStatus> WorkspaceFileLineStatuses => Set<WorkspaceFileLineStatus>();
    public DbSet<WorkspaceRepositoryCustomDependency> WorkspaceRepositoryCustomDependencies => Set<WorkspaceRepositoryCustomDependency>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<AgentEnvironmentVariableRow> AgentEnvironmentVariables => Set<AgentEnvironmentVariableRow>();
    public DbSet<GrayMoon.App.Models.Mcp.McpGrant> McpGrants => Set<GrayMoon.App.Models.Mcp.McpGrant>();
    public DbSet<GrayMoon.App.Models.Operations.OperationReceipt> OperationReceipts => Set<GrayMoon.App.Models.Operations.OperationReceipt>();
    public DbSet<GrayMoon.App.Models.Operations.OperationHoldRecord> OperationHolds => Set<GrayMoon.App.Models.Operations.OperationHoldRecord>();
    public DbSet<GrayMoon.App.Models.Operations.OperationApprovalRecord> OperationApprovals => Set<GrayMoon.App.Models.Operations.OperationApprovalRecord>();
    public DbSet<GrayMoon.App.Models.Operations.MergeAuthorizationRecord> MergeAuthorizations => Set<GrayMoon.App.Models.Operations.MergeAuthorizationRecord>();
    public DbSet<GrayMoon.App.Models.Operations.WorkAuthorizationRecord> WorkAuthorizations => Set<GrayMoon.App.Models.Operations.WorkAuthorizationRecord>();
    public DbSet<WorkspaceGitRepositoryStatus> WorkspaceGitRepositoryStatuses => Set<WorkspaceGitRepositoryStatus>();
    public DbSet<WorkspaceGitChangeEntry> WorkspaceGitChangeEntries => Set<WorkspaceGitChangeEntry>();
    public DbSet<WorkspaceFeature> WorkspaceFeatures => Set<WorkspaceFeature>();
    public DbSet<WorkspaceFeatureContext> WorkspaceFeatureContexts => Set<WorkspaceFeatureContext>();
    public DbSet<WorkspaceFeatureRepository> WorkspaceFeatureRepositories => Set<WorkspaceFeatureRepository>();
    public DbSet<WorkspaceRepositoryContextState> WorkspaceRepositoryContextStates => Set<WorkspaceRepositoryContextState>();
    public DbSet<WorkspaceRepositoryBranchBaseline> WorkspaceRepositoryBranchBaselines => Set<WorkspaceRepositoryBranchBaseline>();
    public DbSet<WorkspaceSelectedFeatureContext> WorkspaceSelectedFeatureContexts => Set<WorkspaceSelectedFeatureContext>();
    public DbSet<WorkspaceOpenInRecentTool> WorkspaceOpenInRecentTools => Set<WorkspaceOpenInRecentTool>();
    public DbSet<WorkspaceRepositoryContextPullRequest> WorkspaceRepositoryContextPullRequests => Set<WorkspaceRepositoryContextPullRequest>();
    public DbSet<WorkspaceRepositoryContextAction> WorkspaceRepositoryContextActions => Set<WorkspaceRepositoryContextAction>();
    public DbSet<WorkspaceGitContextRepositoryStatus> WorkspaceGitContextRepositoryStatuses => Set<WorkspaceGitContextRepositoryStatus>();
    public DbSet<WorkspaceGitContextChangeEntry> WorkspaceGitContextChangeEntries => Set<WorkspaceGitContextChangeEntry>();
    public DbSet<WorkspaceFileContextState> WorkspaceFileContextStates => Set<WorkspaceFileContextState>();
    public DbSet<WorkspaceGitContextBranchHistory> WorkspaceGitContextBranchHistories => Set<WorkspaceGitContextBranchHistory>();
    public DbSet<WorkspaceGitContextCommit> WorkspaceGitContextCommits => Set<WorkspaceGitContextCommit>();
    public DbSet<WorkspaceGitContextCommitFile> WorkspaceGitContextCommitFiles => Set<WorkspaceGitContextCommitFile>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Connector>(entity =>
        {
            entity.ToTable("Connectors");
            entity.HasIndex(connector => connector.ConnectorName)
                .IsUnique();

            entity.Property(connector => connector.ConnectorName)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(connector => connector.ConnectorType)
                .IsRequired()
                .HasConversion<int>()
                .HasDefaultValue(ConnectorType.GitHub)
                .HasSentinel((ConnectorType)0);

            entity.Property(connector => connector.ApiBaseUrl)
                .IsRequired()
                .HasMaxLength(300);

            entity.Property(connector => connector.UserName)
                .HasMaxLength(100);

            entity.Property(connector => connector.UserToken)
                .HasMaxLength(500);

            entity.Property(connector => connector.Status)
                .IsRequired()
                .HasMaxLength(20);

            entity.Property(connector => connector.IsActive)
                .HasDefaultValue(true);

            entity.Property(connector => connector.LastError)
                .HasMaxLength(1000);
        });

        modelBuilder.Entity<Repository>(entity =>
        {
            entity.ToTable("Repositories");
            entity.Property(repository => repository.IsFork).HasDefaultValue(false);
            // Non-unique index for name lookups - renames must not be blocked by a unique constraint.
            entity.HasIndex(repository => new { repository.ConnectorId, repository.RepositoryName, repository.OrgName })
                .IsUnique(false)
                .HasDatabaseName("IX_Repositories_ConnectorId_Name_Org");

            // Unique stable-identity index (filtered: only rows that have a provider ID).
            entity.HasIndex(repository => new { repository.ConnectorId, repository.GitHubRepositoryId })
                .IsUnique()
                .HasFilter("\"GitHubRepositoryId\" > 0")
                .HasDatabaseName("IX_Repositories_ConnectorId_GitHubRepositoryId");

            entity.HasIndex(repository => repository.CloneUrl)
                .HasDatabaseName("IX_Repositories_CloneUrl");

            entity.HasIndex(repository => new { repository.RepositoryName, repository.RepositoryId })
                .HasDatabaseName("IX_Repositories_RepositoryName_RepositoryId");

            entity.Property(repository => repository.RepositoryName)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(repository => repository.OrgName)
                .HasMaxLength(200);

            entity.Property(repository => repository.Visibility)
                .IsRequired()
                .HasMaxLength(20);

            entity.Property(repository => repository.Archived)
                .HasDefaultValue(false);

            entity.Property(repository => repository.CloneUrl)
                .IsRequired()
                .HasMaxLength(500);

            entity.Property(repository => repository.GitHubRepositoryId)
                .HasDefaultValue(0L);

            entity.Property(repository => repository.NodeId)
                .HasMaxLength(100);

            entity.Property(repository => repository.Topics)
                .HasMaxLength(2000);

            entity.HasOne(repository => repository.Connector)
                .WithMany()
                .HasForeignKey(repository => repository.ConnectorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Workspace>(entity =>
        {
            entity.HasIndex(workspace => workspace.Name)
                .IsUnique();

            entity.Property(workspace => workspace.Name)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(workspace => workspace.IsInSync)
                .HasDefaultValue(false);

            entity.Property(workspace => workspace.ExcludeAiWorkflows)
                .HasDefaultValue(true);

            entity.Property(workspace => workspace.Type)
                .IsRequired()
                .HasConversion<int>()
                .HasDefaultValue(WorkspaceType.Basic);

            entity.Property(workspace => workspace.VersioningMode)
                .IsRequired()
                .HasConversion<int>()
                .HasDefaultValue(WorkspaceVersioningMode.None);

            entity.Property(workspace => workspace.CiProvider)
                .IsRequired()
                .HasConversion<int>()
                .HasDefaultValue(WorkspaceCiProvider.None);

            entity.Property(workspace => workspace.ManagedFeatureStorageRoot)
                .HasMaxLength(1000);

            entity.Property(workspace => workspace.ManifestDriftDetectedAt);

            entity.Property(workspace => workspace.ReferenceDefault)
                .HasDefaultValue(false);

            entity.Property(workspace => workspace.SharedReferenceDefault)
                .HasDefaultValue(false);

            entity.Property(workspace => workspace.LocalReferenceDefault);

            entity.Property(workspace => workspace.LocalSettingsProblem);

            entity.Property(workspace => workspace.PinnedAiProviderId)
                .HasMaxLength(32);

            entity.Property(workspace => workspace.McpEnabled)
                .HasDefaultValue(false);
        });

        modelBuilder.Entity<GrayMoon.App.Models.Mcp.McpGrant>(entity =>
        {
            entity.ToTable("McpGrants");
            entity.HasKey(g => g.McpGrantId);
            entity.Property(g => g.McpGrantId).ValueGeneratedOnAdd();
            entity.Property(g => g.ClientId).IsRequired().HasMaxLength(32);
            entity.Property(g => g.Name).IsRequired().HasMaxLength(200);
            entity.Property(g => g.TokenHash).IsRequired().HasMaxLength(64);
            entity.Property(g => g.LastClientName).HasMaxLength(100);
            entity.Property(g => g.LastClientVersion).HasMaxLength(50);
            entity.HasIndex(g => g.TokenHash).IsUnique();
        });

        modelBuilder.Entity<GrayMoon.App.Models.Operations.OperationReceipt>(entity =>
        {
            entity.ToTable("OperationReceipts");
            entity.HasKey(r => r.OperationReceiptId);
            entity.Property(r => r.OperationReceiptId).ValueGeneratedOnAdd();
            entity.Property(r => r.OperationId).IsRequired().HasMaxLength(32);
            entity.Property(r => r.Intent).IsRequired().HasMaxLength(100);
            entity.Property(r => r.ActorLabel).IsRequired().HasMaxLength(200);
            entity.Property(r => r.Summary).HasMaxLength(2000);
            entity.Property(r => r.CancelActorLabel).HasMaxLength(200);
            entity.Property(r => r.CancelReason).HasMaxLength(500);
            entity.HasIndex(r => r.OperationId).IsUnique();
            entity.Property(r => r.IdempotencyKey).HasMaxLength(100);
            entity.Property(r => r.ArgumentsFingerprint).HasMaxLength(64);
            entity.Property(r => r.AuthorizationId).HasMaxLength(40);
            entity.HasIndex(r => new { r.McpGrantId, r.Intent, r.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL").HasDatabaseName("IX_OperationReceipts_Idempotency");
            entity.HasIndex(r => new { r.WorkspaceId, r.ContextId });
            entity.HasIndex(r => r.McpGrantId);
            entity.HasIndex(r => r.ExecutionState);
        });

        modelBuilder.Entity<GrayMoon.App.Models.Operations.OperationHoldRecord>(entity =>
        {
            entity.ToTable("OperationHolds");
            entity.HasKey(h => h.OperationHoldRecordId);
            entity.Property(h => h.OperationHoldRecordId).ValueGeneratedOnAdd();
            entity.Property(h => h.OperationId).HasMaxLength(32);
            entity.Property(h => h.PlacedBy).IsRequired().HasMaxLength(200);
            entity.HasIndex(h => h.WorkspaceId);
        });

        modelBuilder.Entity<GrayMoon.App.Models.Operations.OperationApprovalRecord>(entity =>
        {
            entity.ToTable("OperationApprovals");
            entity.HasKey(a => a.ApprovalId);
            entity.Property(a => a.ApprovalId).HasMaxLength(32);
            entity.Property(a => a.Intent).IsRequired().HasMaxLength(100);
            entity.Property(a => a.ArgumentsFingerprint).IsRequired().HasMaxLength(64);
            entity.Property(a => a.EvidenceFingerprint).IsRequired().HasMaxLength(64);
            entity.Property(a => a.Summary).IsRequired().HasMaxLength(4000);
            entity.Property(a => a.ConsumedByOperationId).HasMaxLength(32);
            entity.HasIndex(a => a.State);
        });

        modelBuilder.Entity<GrayMoon.App.Models.Operations.MergeAuthorizationRecord>(entity =>
        {
            entity.ToTable("MergeAuthorizations");
            entity.HasKey(a => a.AuthorizationId);
            entity.Property(a => a.AuthorizationId).HasMaxLength(32);
            entity.Property(a => a.RepositoryIds).IsRequired().HasMaxLength(4000);
            entity.Property(a => a.PlanFingerprint).IsRequired().HasMaxLength(64);
            entity.Property(a => a.Summary).IsRequired().HasMaxLength(4000);
            entity.HasIndex(a => a.State);
        });

        modelBuilder.Entity<GrayMoon.App.Models.Operations.WorkAuthorizationRecord>(entity =>
        {
            entity.ToTable("WorkAuthorizations");
            entity.HasKey(a => a.AuthorizationId);
            entity.Property(a => a.AuthorizationId).HasMaxLength(40);
            entity.Property(a => a.Note).HasMaxLength(500);
            entity.HasIndex(a => a.State);
            // Pending (0) or approved (1): at most one per grant and context, whatever two requests do at once.
            entity.HasIndex(a => new { a.McpGrantId, a.ContextId }).IsUnique().HasFilter("\"State\" IN (0, 1)").HasDatabaseName("IX_WorkAuthorizations_Open");
        });

        modelBuilder.Entity<WorkspaceRepositoryLink>(entity =>
        {
            entity.ToTable("WorkspaceRepositories");
            entity.HasKey(wr => wr.WorkspaceRepositoryId);
            entity.Property(wr => wr.WorkspaceRepositoryId).ValueGeneratedOnAdd();

            entity.HasIndex(wr => new { wr.WorkspaceId, wr.RepositoryId })
                .IsUnique();

            entity.HasIndex(wr => new
            {
                wr.WorkspaceId,
                wr.DependencyLevel,
                wr.RepositoryType,
                wr.Dependencies,
                wr.WorkspaceRepositoryId,
            });

            entity.Property(wr => wr.Role)
                .HasConversion<int>()
                .HasDefaultValue(WorkspaceRepositoryRole.Source);

            entity.Property(wr => wr.IsReference)
                .HasDefaultValue(false);

            entity.Property(wr => wr.SharedIsReference)
                .HasDefaultValue(false);

            entity.Property(wr => wr.LocalIsReference);

            entity.HasIndex(wr => wr.WorkspaceId)
                .IsUnique()
                .HasFilter("\"Role\" = 1")
                .HasDatabaseName("IX_WorkspaceRepositories_WorkspaceId_WorkspaceRole");

            entity.Property(wr => wr.GitVersion)
                .HasMaxLength(100);

            entity.Property(wr => wr.BranchName)
                .HasMaxLength(200);

            entity.Property(wr => wr.SyncStatus)
                // The sentinel is a value no row has. With a real status as the sentinel, a row inserted with that
                // status got the column default instead: a first row stored as "in sync" was saved as "sync".
                .HasDefaultValue(RepoSyncStatus.NeedsSync)
                .HasSentinel((RepoSyncStatus)(-1));

            entity.HasOne(wr => wr.Workspace)
                .WithMany(workspace => workspace.Repositories)
                .HasForeignKey(wr => wr.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(wr => wr.Repository)
                .WithMany()
                .HasForeignKey(wr => wr.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(wr => wr.PullRequest)
                .WithOne(pr => pr.WorkspaceRepository)
                .HasForeignKey<WorkspaceRepositoryPullRequest>(pr => pr.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(wr => wr.Action)
                .WithOne(a => a.WorkspaceRepository)
                .HasForeignKey<WorkspaceRepositoryAction>(a => a.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(wr => wr.GitStatus)
                .WithOne(s => s.WorkspaceRepository)
                .HasForeignKey<WorkspaceGitRepositoryStatus>(s => s.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceRepositoryPullRequest>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryPullRequests");
            entity.HasKey(pr => pr.WorkspaceRepositoryId);

            entity.Property(pr => pr.State).HasMaxLength(20);
            entity.Property(pr => pr.MergeableState).HasMaxLength(50);
            entity.Property(pr => pr.HtmlUrl).HasMaxLength(500);
        });

        modelBuilder.Entity<WorkspaceRepositoryAction>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryActions");
            entity.HasKey(a => a.WorkspaceRepositoryId);

            entity.Property(a => a.Status).HasMaxLength(20);
            entity.Property(a => a.HtmlUrl).HasMaxLength(500);
            entity.Property(a => a.BranchName).HasMaxLength(200);
            entity.Property(a => a.WorkflowName).HasMaxLength(200);
        });

        modelBuilder.Entity<WorkspaceProject>(entity =>
        {
            entity.HasKey(p => p.ProjectId);
            // Physical projects are unique by normalized path, generated package rows by package id; names may repeat.
            entity.HasIndex(p => new { p.WorkspaceFeatureContextId, p.RepositoryId, p.IsGenerated, p.ProjectIdentityKey })
                .IsUnique()
                .HasFilter("\"ProjectIdentityKey\" IS NOT NULL AND \"WorkspaceFeatureContextId\" IS NOT NULL")
                .HasDatabaseName("IX_WorkspaceProjects_Context_Repo_Identity");

            entity.HasIndex(p => new { p.WorkspaceFeatureContextId, p.RepositoryId, p.ProjectName })
                .HasDatabaseName("IX_WorkspaceProjects_Context_Repo_Name");

            entity.HasIndex(p => new { p.WorkspaceId, p.RepositoryId, p.ProjectName })
                .HasDatabaseName("IX_WorkspaceProjects_Workspace_Repo_Name");

            entity.HasIndex(p => new { p.WorkspaceId, p.ProjectName, p.ProjectId })
                .HasDatabaseName("IX_WorkspaceProjects_WorkspaceId_ProjectName_ProjectId");

            entity.Property(p => p.ProjectName)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(p => p.ProjectFilePath)
                .IsRequired()
                .HasMaxLength(500);

            entity.Property(p => p.TargetFramework)
                .IsRequired()
                .HasMaxLength(100);

            entity.Property(p => p.PackageId)
                .HasMaxLength(200);

            entity.HasOne(p => p.MatchedConnector)
                .WithMany()
                .HasForeignKey(p => p.MatchedConnectorId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasOne(p => p.Workspace)
                .WithMany()
                .HasForeignKey(p => p.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(p => p.WorkspaceFeatureContext)
                .WithMany()
                .HasForeignKey(p => p.WorkspaceFeatureContextId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(p => p.Repository)
                .WithMany()
                .HasForeignKey(p => p.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProjectDependency>(entity =>
        {
            entity.HasKey(d => d.ProjectDependencyId);
            entity.HasIndex(d => new { d.DependentProjectId, d.ReferencedProjectId })
                .IsUnique();

            entity.HasIndex(d => d.DependentProjectId)
                .HasDatabaseName("IX_ProjectDependencies_DependentProjectId");

            entity.Property(d => d.Version)
                .HasMaxLength(100);

            entity.HasOne(d => d.DependentProject)
                .WithMany(p => p.DependsOn)
                .HasForeignKey(d => d.DependentProjectId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.ReferencedProject)
                .WithMany(p => p.ReferencedBy)
                .HasForeignKey(d => d.ReferencedProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AmbiguousPackageReference>(entity =>
        {
            entity.HasKey(d => d.AmbiguousPackageReferenceId);
            entity.HasIndex(d => new { d.DependentProjectId, d.PackageId })
                .IsUnique()
                .HasDatabaseName("IX_AmbiguousPackageReferences_DependentProjectId_PackageId");

            entity.Property(d => d.PackageId)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(d => d.Version)
                .HasMaxLength(100);

            entity.HasOne(d => d.DependentProject)
                .WithMany()
                .HasForeignKey(d => d.DependentProjectId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<RepositoryBranch>(entity =>
        {
            entity.ToTable("RepositoryBranches");
            entity.HasKey(rb => rb.RepositoryBranchId);
            entity.Property(rb => rb.RepositoryBranchId).ValueGeneratedOnAdd();

            entity.HasIndex(rb => new { rb.WorkspaceRepositoryId, rb.BranchName, rb.IsRemote })
                .IsUnique();

            entity.HasIndex(rb => rb.WorkspaceRepositoryId)
                .HasDatabaseName("IX_RepositoryBranches_WorkspaceRepositoryId");

            entity.Property(rb => rb.BranchName)
                .IsRequired()
                .HasMaxLength(200);

            entity.Property(rb => rb.IsRemote)
                .IsRequired();

            entity.Property(rb => rb.LastSeenAt)
                .IsRequired();

            entity.Property(rb => rb.IsDefault)
                .IsRequired();

            entity.HasOne(rb => rb.WorkspaceRepository)
                .WithMany()
                .HasForeignKey(rb => rb.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceFile>(entity =>
        {
            entity.ToTable("WorkspaceFiles");
            entity.HasKey(f => f.FileId);
            entity.Property(f => f.FileId).ValueGeneratedOnAdd();

            entity.HasIndex(f => new { f.WorkspaceId, f.RepositoryId, f.FilePath })
                .IsUnique();

            entity.HasIndex(f => f.WorkspaceId)
                .HasDatabaseName("IX_WorkspaceFiles_WorkspaceId");

            entity.Property(f => f.FileName)
                .IsRequired()
                .HasMaxLength(260);

            entity.Property(f => f.FilePath)
                .IsRequired()
                .HasMaxLength(2000);

            entity.Property(f => f.IsMissingOnDisk);

            entity.HasOne(f => f.Workspace)
                .WithMany()
                .HasForeignKey(f => f.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(f => f.Repository)
                .WithMany()
                .HasForeignKey(f => f.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceFileVersionConfig>(entity =>
        {
            entity.ToTable("WorkspaceFileVersionConfigs");
            entity.HasKey(c => c.ConfigId);
            entity.Property(c => c.ConfigId).ValueGeneratedOnAdd();
            entity.HasIndex(c => c.FileId).IsUnique();
            entity.Property(c => c.VersionPattern).IsRequired();
            entity.HasOne(c => c.File)
                .WithMany()
                .HasForeignKey(c => c.FileId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkspaceFileLineStatus>(entity =>
        {
            entity.ToTable("WorkspaceFileLineStatuses");
            entity.HasKey(s => s.StatusId);
            entity.Property(s => s.StatusId).ValueGeneratedOnAdd();
            entity.HasIndex(s => new { s.WorkspaceFeatureContextId, s.RepositoryId, s.FilePath, s.TokenName }).IsUnique()
                .HasDatabaseName("IX_WorkspaceFileLineStatuses_Context_Repo_Path_Token");
            entity.HasIndex(s => new { s.WorkspaceId, s.WorkspaceFeatureContextId, s.RepositoryId })
                .HasDatabaseName("IX_WorkspaceFileLineStatuses_Workspace_Context_Repo");
            entity.Property(s => s.FilePath).IsRequired().HasMaxLength(2000);
            entity.Property(s => s.FileName).IsRequired().HasMaxLength(260);
            entity.Property(s => s.TokenName).IsRequired().HasMaxLength(260);
            entity.Property(s => s.CurrentValue).HasMaxLength(100);
            entity.Property(s => s.ExpectedValue).HasMaxLength(100);
        });

        modelBuilder.Entity<WorkspaceRepositoryCustomDependency>(entity =>
        {
            entity.ToTable("WorkspaceRepositoryCustomDependencies");
            entity.HasKey(d => d.CustomDependencyId);
            entity.Property(d => d.CustomDependencyId).ValueGeneratedOnAdd();
            entity.HasIndex(d => new { d.DependentWorkspaceRepositoryId, d.ReferencedWorkspaceRepositoryId })
                .IsUnique();

            entity.HasOne(d => d.DependentWorkspaceRepository)
                .WithMany()
                .HasForeignKey(d => d.DependentWorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.ReferencedWorkspaceRepository)
                .WithMany()
                .HasForeignKey(d => d.ReferencedWorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Setting>(entity =>
        {
            entity.ToTable("Settings");
            entity.HasKey(s => s.SettingId);
            entity.HasIndex(s => s.Key).IsUnique();
            entity.Property(s => s.Key).IsRequired().HasMaxLength(200);
            entity.Property(s => s.Value).HasMaxLength(2000);
        });

        modelBuilder.Entity<AgentEnvironmentVariableRow>(entity =>
        {
            entity.ToTable("AgentEnvironmentVariables");
            entity.HasKey(v => v.AgentEnvironmentVariableId);
            entity.Property(v => v.AgentEnvironmentVariableId).ValueGeneratedOnAdd();
            entity.Property(v => v.Scope).IsRequired().HasMaxLength(32);
            // Windows compares variable names without case, so "Path" and "PATH" are one variable.
            entity.Property(v => v.Name).IsRequired().HasMaxLength(128).UseCollation("NOCASE");
            entity.Property(v => v.ProtectedValue).IsRequired();
            entity.HasIndex(v => new { v.Scope, v.Name }).IsUnique();
        });

        modelBuilder.Entity<WorkspaceGitRepositoryStatus>(entity =>
        {
            entity.ToTable("WorkspaceGitRepositoryStatus");
            entity.HasKey(s => s.WorkspaceRepositoryId);

            entity.Property(s => s.BranchName).HasMaxLength(200);
            entity.Property(s => s.HeadCommit).HasMaxLength(64);
            entity.Property(s => s.LastErrorCode).HasMaxLength(100);
            entity.Property(s => s.LastErrorMessage).HasMaxLength(2000);
            // Persisted column name predates the Agent -> Worker rename; do not change it (existing databases).
            entity.Property(s => s.WorkerScannedAt).HasColumnName("AgentScannedAt");
        });

        modelBuilder.Entity<WorkspaceGitChangeEntry>(entity =>
        {
            entity.ToTable("WorkspaceGitChangeEntries");
            entity.HasKey(e => e.WorkspaceGitChangeEntryId);
            entity.Property(e => e.WorkspaceGitChangeEntryId).ValueGeneratedOnAdd();

            entity.HasIndex(e => e.WorkspaceRepositoryId)
                .HasDatabaseName("IX_WorkspaceGitChangeEntries_WorkspaceRepositoryId");

            entity.Property(e => e.Path).IsRequired().HasMaxLength(2000);
            entity.Property(e => e.OriginalPath).HasMaxLength(2000);
            entity.Property(e => e.IndexChange).HasConversion<int>();
            entity.Property(e => e.WorktreeChange).HasConversion<int>();

            entity.HasOne<WorkspaceRepositoryLink>()
                .WithMany(wr => wr.GitChangeEntries)
                .HasForeignKey(e => e.WorkspaceRepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        ConfigureFeatureEntities(modelBuilder);
    }
}
