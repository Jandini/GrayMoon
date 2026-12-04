using System.Text.Json.Serialization;

namespace GrayMoon.Worker.Jobs.Response;

public sealed class DocumentCatalogRowDto
{
    [JsonPropertyName("p")] public string? RelativePath { get; set; }

    [JsonPropertyName("t")] public long ModifiedUtcTicks { get; set; }
}

public sealed class ReadDocumentCatalogResponse
{
    /// <summary>ready, missing, conflict, rootMissing, busy or removalInProgress.</summary>
    [JsonPropertyName("state")] public string? State { get; set; }

    [JsonPropertyName("message")] public string? Message { get; set; }

    [JsonPropertyName("rows")] public List<DocumentCatalogRowDto> Rows { get; set; } = [];

    /// <summary>Pass as <c>after</c> for the next page; null when this was the last one.</summary>
    [JsonPropertyName("nextAfter")] public string? NextAfter { get; set; }

    /// <summary>Raised by every committed write. A different value between two pages means the catalog changed in between.</summary>
    [JsonPropertyName("generation")] public long Generation { get; set; }

    [JsonPropertyName("lastFullScanUtcTicks")] public long? LastFullScanUtcTicks { get; set; }

    [JsonPropertyName("lastScanWasPartial")] public bool LastScanWasPartial { get; set; }
}

public sealed class ReconcileDocumentCatalogResponse
{
    /// <summary>success, partial, cancelled, limitExceeded, conflict, rootMissing, busy, removalInProgress or failed.</summary>
    [JsonPropertyName("outcome")] public string? Outcome { get; set; }

    [JsonPropertyName("message")] public string? Message { get; set; }

    [JsonPropertyName("documentCount")] public int DocumentCount { get; set; }

    [JsonPropertyName("added")] public int Added { get; set; }

    [JsonPropertyName("updated")] public int Updated { get; set; }

    [JsonPropertyName("removed")] public int Removed { get; set; }

    /// <summary>True when an unusable index was replaced by this scan.</summary>
    [JsonPropertyName("rebuilt")] public bool Rebuilt { get; set; }

    /// <summary>The first folders that could not be read (relative, ending in <c>/</c>); <see cref="InaccessibleCount"/> is the total.</summary>
    [JsonPropertyName("inaccessiblePrefixes")] public List<string> InaccessiblePrefixes { get; set; } = [];

    [JsonPropertyName("inaccessibleCount")] public int InaccessibleCount { get; set; }

    [JsonPropertyName("durationMilliseconds")] public long DurationMilliseconds { get; set; }
}

public sealed class ReadDocumentFileResponse
{
    /// <summary>ok, missing, denied, outsideRoot, invalidPath, tooLarge, binary, rootMissing, removalInProgress or failed.</summary>
    [JsonPropertyName("state")] public string? State { get; set; }

    [JsonPropertyName("message")] public string? Message { get; set; }

    [JsonPropertyName("content")] public string? Content { get; set; }

    [JsonPropertyName("contentBase64")] public string? ContentBase64 { get; set; }

    [JsonPropertyName("contentType")] public string? ContentType { get; set; }

    /// <summary>Last-write time of the file that was read.</summary>
    [JsonPropertyName("modifiedUtcTicks")] public long? ModifiedUtcTicks { get; set; }
}
