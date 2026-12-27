using System.Text;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.Documents;

namespace GrayMoon.Worker.Commands;

/// <summary>Returns one page of the documents catalog of a context root. Reads only; never scans the disk.</summary>
public sealed class ReadDocumentCatalogCommand(DocumentCatalogCoordinator coordinator)
    : ICommandHandler<ReadDocumentCatalogRequest, ReadDocumentCatalogResponse>
{
    /// <summary>Largest page. About 100 bytes a row keeps a full page far below the hub's message limit.</summary>
    internal const int MaxPageSize = 5000;

    public Task<ReadDocumentCatalogResponse> ExecuteAsync(ReadDocumentCatalogRequest request, CancellationToken cancellationToken = default)
    {
        var root = DocumentCommandRoot.Resolve(request.WorkspaceRoot, request.WorkspaceName);
        var take = Math.Clamp(request.Take <= 0 ? MaxPageSize : request.Take, 1, MaxPageSize);
        var result = coordinator.ReadPage(root, string.IsNullOrEmpty(request.After) ? null : request.After, take);

        var response = new ReadDocumentCatalogResponse { State = result.State, Message = result.Message };
        if (result.Page is { } page)
        {
            response.Rows.Capacity = page.Rows.Count;
            foreach (var row in page.Rows)
                response.Rows.Add(new DocumentCatalogRowDto { RelativePath = row.RelativePath, ModifiedUtcTicks = row.ModifiedUtcTicks });
            response.NextAfter = page.NextAfter;
            response.Generation = page.Generation;
            response.LastFullScanUtcTicks = page.LastFullScanUtcTicks;
            response.LastScanWasPartial = page.LastScanWasPartial;
        }

        return Task.FromResult(response);
    }
}

/// <summary>
/// Scans a context root for markdown files and replaces its catalog. Streams a progress line every few seconds,
/// which also keeps the App's inactivity timeout from ending a long scan.
/// </summary>
public sealed class ReconcileDocumentCatalogCommand(DocumentCatalogCoordinator coordinator)
    : ICommandHandler<ReconcileDocumentCatalogRequest, ReconcileDocumentCatalogResponse>
{
    public async Task<ReconcileDocumentCatalogResponse> ExecuteAsync(ReconcileDocumentCatalogRequest request, CancellationToken cancellationToken = default)
    {
        var root = DocumentCommandRoot.Resolve(request.WorkspaceRoot, request.WorkspaceName);
        var sink = CommandLineStreamAmbient.Current.Value;
        Action<string>? progress = sink is null
            ? null
            : text => sink(new CommandLineStreamEvent(WorkerCommandStreamKind.Stdout, text + "\n"));

        var result = await coordinator.ReconcileAsync(root, progress, cancellationToken);
        return new ReconcileDocumentCatalogResponse
        {
            Outcome = result.Outcome,
            Message = result.Message,
            DocumentCount = result.DocumentCount,
            Added = result.Added,
            Updated = result.Updated,
            Removed = result.Removed,
            Rebuilt = result.Rebuilt,
            InaccessiblePrefixes = [.. result.InaccessiblePrefixes],
            InaccessibleCount = result.InaccessibleCount,
            DurationMilliseconds = result.DurationMilliseconds,
        };
    }
}

/// <summary>
/// Reads one file by its path relative to the context root: text for a document, Base64 for an image. The path is
/// checked as text, then against links that lead out of the root. A markdown file that was read gets its catalog
/// row refreshed; one that is confirmed gone loses its row.
/// </summary>
public sealed class ReadDocumentFileCommand(DocumentCatalogCoordinator coordinator, IRepositoryAccess access)
    : ICommandHandler<ReadDocumentFileRequest, ReadDocumentFileResponse>
{
    private const long MaxBase64Bytes = 2 * 1024 * 1024;

    public async Task<ReadDocumentFileResponse> ExecuteAsync(ReadDocumentFileRequest request, CancellationToken cancellationToken = default)
    {
        var root = DocumentCatalogCoordinator.NormalizeRoot(DocumentCommandRoot.Resolve(request.WorkspaceRoot, request.WorkspaceName));

        var rejection = DocumentCatalogPaths.GetRejection(request.RelativePath, out var relativePath);
        if (rejection != null || relativePath is null)
            return Fail("invalidPath", rejection ?? "Invalid path.");
        var validation = GitRepositoryPathValidator.Validate(root, relativePath);
        if (!validation.IsValid || validation.FullPath is null)
            return Fail("invalidPath", validation.ErrorMessage ?? "Invalid path.");
        var fullPath = validation.FullPath;

        using var lease = access.TryAcquireShared(root, RepositoryAccessKind.ReadOnly);
        if (lease is null)
            return Fail("removalInProgress", "The folder is being removed.");
        if (!Directory.Exists(root))
            return Fail("rootMissing", $"The folder {root} does not exist or is offline.");

        // The text check does not see a junction or symlink on the way; this one follows them.
        if (RepositoryPathContainment.GetEscapeReason(root, fullPath, hasOtherRepositories: true) is { } escape)
            return Fail("outsideRoot", escape);

        var isDocument = MarkdownFileExtensions.IsMarkdownPath(relativePath);
        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
            // Throws for "not there" and for "not allowed", which File.Exists would both answer with false.
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) != 0)
                return Fail("missing", $"{relativePath} is a folder, not a file.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (isDocument)
                await coordinator.WriteRowAsync(root, relativePath, null, cancellationToken);
            return Fail("missing", $"{relativePath} no longer exists.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail("denied", $"Access to {relativePath} was denied: {ex.Message}");
        }
        catch (IOException ex)
        {
            return Fail("failed", $"{relativePath} could not be read: {ex.Message}");
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Yield);
            if (request.AsBase64)
            {
                if (info.Length > MaxBase64Bytes)
                    return Fail("tooLarge", $"File too large to embed ({info.Length} bytes).");
                var bytes = await File.ReadAllBytesAsync(fullPath, linked.Token);
                return new ReadDocumentFileResponse
                {
                    State = "ok",
                    ContentBase64 = Convert.ToBase64String(bytes),
                    ContentType = GetFileContentsCommand.GuessContentType(fullPath),
                    ModifiedUtcTicks = info.LastWriteTimeUtc.Ticks,
                };
            }

            if (TextFileGuard.GetRejectionReason(fullPath) is { } textRejection)
                return Fail(textRejection.Contains("binary", StringComparison.OrdinalIgnoreCase) ? "binary" : textRejection.Contains("large", StringComparison.OrdinalIgnoreCase) ? "tooLarge" : "denied", textRejection);

            var content = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, linked.Token);
            var modified = info.LastWriteTimeUtc.Ticks;
            if (isDocument)
                await coordinator.WriteRowAsync(root, relativePath, modified, cancellationToken);
            return new ReadDocumentFileResponse { State = "ok", Content = content, ModifiedUtcTicks = modified };
        }
        catch (OperationCanceledException) when (lease.Yield.IsCancellationRequested)
        {
            return Fail("removalInProgress", "The folder is being removed.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (isDocument)
                await coordinator.WriteRowAsync(root, relativePath, null, cancellationToken);
            return Fail("missing", $"{relativePath} no longer exists.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Fail("denied", $"Access to {relativePath} was denied: {ex.Message}");
        }
        catch (IOException ex)
        {
            return Fail("failed", $"{relativePath} could not be read: {ex.Message}");
        }
    }

    private static ReadDocumentFileResponse Fail(string state, string message) => new() { State = state, Message = message };
}

internal static class DocumentCommandRoot
{
    /// <summary>The context root named by a request, as every workspace command resolves it.</summary>
    public static string Resolve(string? workspaceRoot, string? workspaceName)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("workspaceRoot required");
        if (string.IsNullOrWhiteSpace(workspaceName))
            throw new ArgumentException("workspaceName required");
        return WorkerRepositoryPaths.GetWorkspacePath(workspaceRoot, workspaceName);
    }
}
