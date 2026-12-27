using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Common.FileVersions;
using GrayMoon.Common.Git;
using Microsoft.Extensions.Logging;
using GrayMoon.Worker.Services;
namespace GrayMoon.Worker.Commands;
public sealed class CheckFileVersionsCommand(ILogger<CheckFileVersionsCommand> logger) : ICommandHandler<CheckFileVersionsRequest, CheckFileVersionsResponse>
{
    public async Task<CheckFileVersionsResponse> ExecuteAsync(CheckFileVersionsRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var items = request.Files;
        if (items == null || items.Count == 0)
            return new CheckFileVersionsResponse { Files = [] };
        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var results = new List<CheckFileVersionsResult>();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var repositoryName = item.RepositoryName;
            var filePath = item.FilePath;
            var pattern = item.Pattern;
            var expectedValues = item.ExpectedValues ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(repositoryName) || string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(pattern))
                continue;
            var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);
            // The App is not a trusted source of paths: a rooted or ".." path is never opened. It reports as a
            // missing file, which is what the App shows for a configured file that cannot be read.
            var validation = GitRepositoryPathValidator.Validate(repoPath, filePath);
            var fullFilePath = validation.IsValid ? validation.FullPath : null;
            var fileName = Path.GetFileName(filePath.Replace('\\', '/').TrimEnd('/'));
            var patternEntries = FileVersionTokenParser.ParsePatternLines(pattern);
            if (patternEntries.Count == 0)
                continue;
            var expectedTokenCount = patternEntries.Count(e => expectedValues.ContainsKey(e.Token.TokenKey));
            if (fullFilePath is null)
                logger.LogWarning("CheckFileVersions rejected {FilePath}: {Reason}", filePath, validation.ErrorMessage);
            // Before the read: everything after the prefix of a pattern is the "version", so a value could be any line of the file.
            if (fullFilePath is not null && RepositoryPathContainment.GetEscapeReason(repoPath, fullFilePath) is { } escape)
            {
                logger.LogWarning("CheckFileVersions did not read {FilePath}: {Reason}", filePath, escape);
                results.Add(new CheckFileVersionsResult
                {
                    RepositoryName = repositoryName,
                    FilePath = filePath,
                    FileName = fileName,
                    ExpectedTokenCount = expectedTokenCount,
                    ErrorMessage = escape,
                    OutOfDateLines = []
                });
                continue;
            }

            if (fullFilePath is null || !File.Exists(fullFilePath))
            {
                results.Add(new CheckFileVersionsResult
                {
                    RepositoryName = repositoryName,
                    FilePath = filePath,
                    FileName = fileName,
                    TotalMatchedLines = 0,
                    ExpectedTokenCount = expectedTokenCount,
                    FileMissing = true,
                    OutOfDateLines = []
                });
                continue;
            }
            // A binary (or huge) file is never parsed: every token reports as not found.
            string[] fileLines = [];
            if (TextFileGuard.GetRejectionReason(fullFilePath) is { } rejection)
                logger.LogWarning("CheckFileVersions skipped {FilePath}: {Reason}", filePath, rejection);
            else
                fileLines = await File.ReadAllLinesAsync(fullFilePath, cancellationToken);
            var totalMatchedLines = 0;
            var outOfDateLines = new List<CheckFileVersionsOutOfDateLine>();
            var matchedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in fileLines)
            {
                var (_, contentStart) = GetLeadingWhitespace(line);
                var trimmedLine = contentStart >= line.Length ? "" : line[contentStart..];
                foreach (var entry in patternEntries)
                {
                    var prefix = entry.Prefix;
                    var suffix = entry.Suffix;
                    var tokenKey = entry.Token.TokenKey;
                    if (!trimmedLine.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (suffix.Length > 0 && (trimmedLine.Length < prefix.Length + suffix.Length || !trimmedLine.EndsWith(suffix, StringComparison.Ordinal)))
                        continue;
                    var valueEnd = suffix.Length > 0 ? trimmedLine.Length - suffix.Length : trimmedLine.Length;
                    var currentValue = trimmedLine[prefix.Length..valueEnd];
                    totalMatchedLines++;
                    matchedTokens.Add(tokenKey);
                    if (expectedValues.TryGetValue(tokenKey, out var expectedValue))
                    {
                        var match = currentValue == expectedValue;
                        logger.LogInformation(
                            "CheckFileVersions {FilePath} token {Token}: current={Current} expected={Expected} match={Match}",
                            filePath, tokenKey, currentValue, expectedValue, match);
                        if (!match)
                        {
                            outOfDateLines.Add(new CheckFileVersionsOutOfDateLine
                            {
                                TokenName = tokenKey,
                                CurrentValue = currentValue,
                                ExpectedValue = expectedValue
                            });
                        }
                    }
                    break;
                }
            }
            var notMatchedTokens = patternEntries
                .Select(e => e.Token.TokenKey)
                .Where(r => !matchedTokens.Contains(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var token in notMatchedTokens)
            {
                logger.LogInformation(
                    "CheckFileVersions {FilePath} token {Token}: NOT FOUND in file (not counted as out-of-date)",
                    filePath, token);
            }
            results.Add(new CheckFileVersionsResult
            {
                RepositoryName = repositoryName,
                FilePath = filePath,
                FileName = fileName,
                TotalMatchedLines = totalMatchedLines,
                ExpectedTokenCount = expectedTokenCount,
                OutOfDateLines = outOfDateLines,
                NotMatchedTokens = notMatchedTokens
            });
        }
        return new CheckFileVersionsResponse { Files = results };
    }
    private static (string LeadingWhitespace, int ContentStart) GetLeadingWhitespace(string line)
    {
        var i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        return (line[..i], i);
    }
}
