using System.Data;
using GrayMoon.App.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GrayMoon.App;

public static partial class Migrations
{
    /// <summary>
    /// Strict step 38: the branch history of every checkout, with its commits and their changed paths. Three new tables;
    /// no existing row is read or written. Idempotent. No try/catch: a failure reaches <see cref="RunStrictStepAsync"/>,
    /// which rolls back.
    /// </summary>
    public static async Task MigrateBranchHistoryAsync(AppDbContext dbContext, ILogger? logger = null)
    {
        var conn = dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync();

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "WorkspaceGitContextBranchHistories" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_WorkspaceGitContextBranchHistories" PRIMARY KEY AUTOINCREMENT,
                "WorkspaceFeatureContextId" INTEGER NOT NULL,
                "WorkspaceRepositoryId" INTEGER NOT NULL,
                "BranchName" TEXT NULL,
                "TipSha" TEXT NULL,
                "RangePolicy" INTEGER NOT NULL,
                "Coverage" INTEGER NOT NULL,
                "Reason" TEXT NULL,
                "ParentRef" TEXT NULL,
                "ParentSource" INTEGER NOT NULL,
                "ExcludedShas" TEXT NOT NULL,
                "AnchorSha" TEXT NULL,
                "StickyAnchorSha" TEXT NULL,
                "RecordedBaseSha" TEXT NULL,
                "RangeKey" TEXT NOT NULL,
                "Generation" INTEGER NOT NULL,
                "State" INTEGER NOT NULL,
                "LastError" TEXT NULL,
                "SpineCount" INTEGER NOT NULL,
                "CommitCount" INTEGER NOT NULL,
                "RefreshedAtUtc" TEXT NULL,
                "LastViewedAtUtc" TEXT NULL,
                CONSTRAINT "FK_WorkspaceGitContextBranchHistories_WorkspaceFeatureContexts_WorkspaceFeatureContextId" FOREIGN KEY ("WorkspaceFeatureContextId") REFERENCES "WorkspaceFeatureContexts" ("WorkspaceFeatureContextId") ON DELETE CASCADE,
                CONSTRAINT "FK_WorkspaceGitContextBranchHistories_WorkspaceRepositories_WorkspaceRepositoryId" FOREIGN KEY ("WorkspaceRepositoryId") REFERENCES "WorkspaceRepositories" ("WorkspaceRepositoryId") ON DELETE CASCADE
            )
            """);
        await ExecuteNonQueryAsync(conn, """
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_WorkspaceGitContextBranchHistories_Context_Repo" ON "WorkspaceGitContextBranchHistories" ("WorkspaceFeatureContextId", "WorkspaceRepositoryId")
            """);
        await ExecuteNonQueryAsync(conn, """
            CREATE INDEX IF NOT EXISTS "IX_WorkspaceGitContextBranchHistories_WorkspaceRepositoryId" ON "WorkspaceGitContextBranchHistories" ("WorkspaceRepositoryId")
            """);

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "WorkspaceGitContextCommits" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_WorkspaceGitContextCommits" PRIMARY KEY AUTOINCREMENT,
                "HistoryId" INTEGER NOT NULL,
                "Sha" TEXT NOT NULL,
                "Ordinal" INTEGER NOT NULL,
                "ParentShas" TEXT NOT NULL,
                "AuthorName" TEXT NOT NULL,
                "AuthoredAtUtc" TEXT NULL,
                "CommittedAtUtc" TEXT NULL,
                "Subject" TEXT NOT NULL,
                "SpineIndex" INTEGER NULL,
                "MergedBySha" TEXT NULL,
                "Flags" INTEGER NOT NULL,
                "FileCount" INTEGER NOT NULL,
                CONSTRAINT "FK_WorkspaceGitContextCommits_WorkspaceGitContextBranchHistories_HistoryId" FOREIGN KEY ("HistoryId") REFERENCES "WorkspaceGitContextBranchHistories" ("Id") ON DELETE CASCADE
            )
            """);
        await ExecuteNonQueryAsync(conn, """
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_WorkspaceGitContextCommits_History_Sha" ON "WorkspaceGitContextCommits" ("HistoryId", "Sha")
            """);
        await ExecuteNonQueryAsync(conn, """
            CREATE INDEX IF NOT EXISTS "IX_WorkspaceGitContextCommits_History_Ordinal" ON "WorkspaceGitContextCommits" ("HistoryId", "Ordinal")
            """);

        await ExecuteNonQueryAsync(conn, """
            CREATE TABLE IF NOT EXISTS "WorkspaceGitContextCommitFiles" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_WorkspaceGitContextCommitFiles" PRIMARY KEY AUTOINCREMENT,
                "CommitId" INTEGER NOT NULL,
                "Seq" INTEGER NOT NULL,
                "Kind" INTEGER NOT NULL,
                "Path" TEXT NOT NULL,
                "OriginalPath" TEXT NULL,
                "Similarity" INTEGER NULL,
                "OldMode" TEXT NULL,
                "NewMode" TEXT NULL,
                "OldBlob" TEXT NULL,
                "NewBlob" TEXT NULL,
                CONSTRAINT "FK_WorkspaceGitContextCommitFiles_WorkspaceGitContextCommits_CommitId" FOREIGN KEY ("CommitId") REFERENCES "WorkspaceGitContextCommits" ("Id") ON DELETE CASCADE
            )
            """);
        await ExecuteNonQueryAsync(conn, """
            CREATE INDEX IF NOT EXISTS "IX_WorkspaceGitContextCommitFiles_Commit_Seq" ON "WorkspaceGitContextCommitFiles" ("CommitId", "Seq")
            """);

        logger?.LogDebug("Branch history tables are present.");
    }
}
