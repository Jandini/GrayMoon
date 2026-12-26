using System.ComponentModel.DataAnnotations.Schema;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Models;

/// <summary>One path a commit changed against its first parent. Paths are Git identities: case sensitive, forward slashes.</summary>
[Table("WorkspaceGitContextCommitFiles")]
public sealed class WorkspaceGitContextCommitFile
{
    public int Id { get; set; }
    public int CommitId { get; set; }

    [ForeignKey(nameof(CommitId))]
    public WorkspaceGitContextCommit? Commit { get; set; }

    /// <summary>From 0, in the order Git lists them.</summary>
    public int Seq { get; set; }
    public GitChangeKind Kind { get; set; }
    public string Path { get; set; } = "";

    /// <summary>The source of a rename or a copy.</summary>
    public string? OriginalPath { get; set; }
    public int? Similarity { get; set; }
    public string? OldMode { get; set; }
    public string? NewMode { get; set; }
    public string? OldBlob { get; set; }
    public string? NewBlob { get; set; }
}
