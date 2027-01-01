using System.Runtime.CompilerServices;

namespace GrayMoon.Worker.Tests;

/// <summary>A test that needs a link to a file. Every account may make one on Linux; Windows wants a right that most accounts do not have.</summary>
public sealed class FileLinkFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Missing = new(Try);

    public FileLinkFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber) => Skip = Missing.Value;

    private static string? Try()
    {
        var folder = Directory.CreateTempSubdirectory("gm-file-link-").FullName;
        var link = Path.Combine(folder, "link");
        try
        {
            File.CreateSymbolicLink(link, Path.Combine(folder, "target"));
            File.Delete(link);
            return null;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return "This Windows account may not make a link to a file (Developer Mode is off): " + ex.Message;
        }
        finally
        {
            Directory.Delete(folder);
        }
    }
}
