using GrayMoon.Common.Manifest;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.Worker.Tests;

/// <summary>
/// Every write into a repository working tree holds a mutating lease on that repository. Without it the exclusive claim
/// of a worktree removal does not know about the write, so a file could still change after the removal compared the
/// uncommitted changes with the reviewed ones.
/// </summary>
public sealed class RepositoryWriteLeaseTests : IDisposable
{
    private const string Before = "<Project><ItemGroup><PackageReference Include=\"Pkg\" Version=\"1.0.0\" /></ItemGroup></Project>";
    private const string PropsBefore = "<Project><ItemGroup><PackageVersion Include=\"Pkg\" Version=\"1.0.0\" /></ItemGroup></Project>";

    private readonly string _root = TestDirectory.Create("write-lease");
    private readonly RepositoryAccess _access = new(NullLogger<RepositoryAccess>.Instance);

    private string Repository => Path.Combine(_root, "ws", "repo");

    public RepositoryWriteLeaseTests() => Directory.CreateDirectory(Repository);

    public void Dispose() => TestDirectory.Delete(_root);

    public static TheoryData<string> Writers => ["write", "delete", "versions", "project", "central"];

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task A_claim_taken_during_a_write_waits_until_the_file_is_written(string writer)
    {
        var (file, run) = Prepare(writer);
        var before = await File.ReadAllTextAsync(file);
        var claiming = new ClaimDuringLease(_access, Repository, () => File.Exists(file) ? File.ReadAllText(file) : null);

        await run(claiming);

        Assert.True(claiming.LeaseCount > 0, "The write held no lease, so a claim would not have waited for it.");
        Assert.Equal(RepositoryAccessKind.Mutating, claiming.Kind);
        Assert.True(claiming.ClaimWaitedForLease, "The claim was granted while the write still ran.");
        Assert.NotEqual(before, claiming.ContentAtRelease);
        using var scope = await claiming.Claim!;
        Assert.True(_access.IsUnderRemoval(Repository));
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task A_write_into_a_claimed_repository_is_refused_and_changes_nothing(string writer)
    {
        var (file, run) = Prepare(writer);
        var before = await File.ReadAllTextAsync(file);
        using var scope = await _access.AcquireExclusiveAsync([Repository], CancellationToken.None);

        await Assert.ThrowsAsync<PathUnderRemovalException>(() => run(_access));

        Assert.Equal(before, await File.ReadAllTextAsync(file));
    }

    [Theory]
    [InlineData("a.csproj")]
    [InlineData("Directory.Packages.props")]
    public async Task A_write_that_a_claim_evicts_leaves_the_whole_old_or_the_whole_new_file(string name)
    {
        // Large enough that the claim arrives while the file is being written. Whichever wins, no half file may be left:
        // the removal can still refuse and keep the folder.
        var filler = "<!-- " + new string('x', 16 * 1024 * 1024) + " -->";
        var element = name == "a.csproj" ? "PackageReference" : "PackageVersion";
        var before = $"<Project><ItemGroup><{element} Include=\"Pkg\" Version=\"1.0.0\" /></ItemGroup>{filler}</Project>";
        if (name != "a.csproj")
            Seed("a.csproj", "<Project />");
        var file = Seed(name, before);
        // The first change in the folder is the start of the write, in the file itself or in a temporary one.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(Repository) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite };
        watcher.Created += (_, _) => started.TrySetResult();
        watcher.Changed += (_, _) => started.TrySetResult();
        watcher.EnableRaisingEvents = true;

        var write = Task.Run(() => UpdatePackagesAsync(_access));
        await Task.WhenAny(write, started.Task);
        using var scope = await _access.AcquireExclusiveAsync(
            [Repository], CancellationToken.None, new RepositoryAccessTimings(TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)));
        var evicted = await Record.ExceptionAsync(() => write);

        Assert.True(evicted is null or PathUnderRemovalException, evicted?.ToString());
        // The claim can also arrive after the file was replaced, while the command still looks at other files.
        var after = await File.ReadAllTextAsync(file);
        Assert.True(after == before.Replace("1.0.0", "2.0.0") || (evicted is not null && after == before), $"{after.Length} of {before.Length} characters are left.");
        Assert.DoesNotContain(Directory.GetFiles(Repository), f => f.EndsWith("-tmp", StringComparison.Ordinal));
    }

    /// <summary>
    /// The half-written file itself cannot be forced from a test: the write is too fast to be hit reliably. What makes it
    /// impossible is seen instead: the complete new content is moved over the file, which is never written to.
    /// </summary>
    [Theory]
    [InlineData("project")]
    [InlineData("central")]
    [InlineData("versions")]
    [InlineData("write")]
    public async Task The_new_content_is_moved_over_the_file(string writer)
    {
        var (file, run) = Prepare(writer);
        var name = Path.GetFileName(file);
        var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(Repository) { NotifyFilter = NotifyFilters.FileName };
        watcher.Renamed += (_, e) =>
        {
            if (e.Name == name && e.OldName!.EndsWith("-tmp", StringComparison.Ordinal))
                moved.TrySetResult();
        };
        watcher.EnableRaisingEvents = true;

        await run(_access);

        await moved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(Directory.GetFiles(Repository), f => f.EndsWith("-tmp", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("central")]
    [InlineData("versions")]
    [InlineData("write")]
    public async Task A_file_that_another_program_holds_open_is_named_and_stays_as_it_was(string writer)
    {
        if (!OperatingSystem.IsWindows())
            return; // Open files block nothing elsewhere.

        var (file, run) = Prepare(writer);
        var before = await File.ReadAllTextAsync(file);

        // Shares reading and writing but not deleting, as fopen of the C runtime does.
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var error = await RunForErrorAsync(run);

            Assert.Contains(file, error);
            Assert.Contains("another program", error);
        }

        Assert.Equal(before, await File.ReadAllTextAsync(file));
        Assert.DoesNotContain(Directory.GetFiles(Repository), f => f.EndsWith("-tmp", StringComparison.Ordinal));

        // An editor or a watcher that shares deleting too is not in the way, and keeps reading the old content.
        using var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await run(_access);
        Assert.NotEqual(before, await File.ReadAllTextAsync(file));
        Assert.Equal(before, await new StreamReader(reader).ReadToEndAsync());
    }

    [Fact]
    public async Task A_temporary_file_that_cannot_be_deleted_is_logged_and_the_error_of_the_write_stays()
    {
        if (!OperatingSystem.IsWindows())
            return; // Denying only the deletion of a file is a Windows permission.

        var file = Seed("file.txt", "old\n");
        var folder = new DirectoryInfo(Repository);
        var everyone = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null);
        var noDelete = new System.Security.AccessControl.FileSystemAccessRule(
            everyone,
            System.Security.AccessControl.FileSystemRights.Delete | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
            System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = folder.GetAccessControl();
        security.AddAccessRule(noDelete);
        folder.SetAccessControl(security);
        try
        {
            var logger = new CapturingLogger<WriteRepositoryFileCommand>();

            var error = await Assert.ThrowsAsync<IOException>(() => TextFileRewrite.ReplaceAsync(file, "new\n"u8.ToArray(), logger, CancellationToken.None));

            Assert.StartsWith($"'{file}' was not changed.", error.Message);
            Assert.Equal("old\n", await File.ReadAllTextAsync(file));
            var left = Assert.Single(Directory.GetFiles(Repository, "*.graymoon-tmp"));
            var entry = Assert.Single(logger.Entries);
            Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
            Assert.Contains(left, entry.Message);
        }
        finally
        {
            security = folder.GetAccessControl();
            security.RemoveAccessRule(noDelete);
            folder.SetAccessControl(security);
        }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("versions")]
    [InlineData("project")]
    [InlineData("central")]
    public async Task A_read_only_file_is_named_and_stays_as_it_was(string writer)
    {
        if (!OperatingSystem.IsWindows())
            return; // The attribute only protects a file from being replaced there.

        var (file, run) = Prepare(writer);
        var before = await File.ReadAllTextAsync(file);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            var error = await RunForErrorAsync(run);

            Assert.StartsWith($"'{file}' was not changed.", error);
            Assert.Equal(before, await File.ReadAllTextAsync(file));
            Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
            Assert.Empty(Directory.GetFiles(Repository, "*.graymoon-tmp"));
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task A_rewrite_keeps_the_hidden_attribute_and_the_explicit_permissions()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var (file, run) = Prepare("project");
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        var guests = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinGuestsSid, null);
        security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            guests, System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        info.SetAccessControl(security);
        info.Attributes |= FileAttributes.Hidden;

        await run(_access);

        Assert.Contains("2.0.0", await File.ReadAllTextAsync(file));
        Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.Hidden));
        var rules = new FileInfo(file).GetAccessControl().GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier));
        Assert.Contains(rules.Cast<System.Security.AccessControl.FileSystemAccessRule>(), r => r.IdentityReference.Equals(guests));
    }

    [Fact]
    public async Task A_link_stays_a_link_and_the_executable_bit_stays()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating a link needs a privilege there.

        var (file, run) = Prepare("versions");
        var real = Path.Combine(Repository, "real.sh");
        File.Move(file, real);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(real, mode);
        File.CreateSymbolicLink(file, "real.sh");

        await run(_access);

        Assert.Equal("real.sh", new FileInfo(file).LinkTarget);
        Assert.Contains("2.0.0", await File.ReadAllTextAsync(real));
        Assert.Equal(mode, File.GetUnixFileMode(real));
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task A_rewrite_keeps_the_encoding_the_byte_order_mark_and_the_line_ends(string kind, string encodingName)
    {
        System.Text.Encoding encoding = encodingName switch
        {
            "utf-8" => new System.Text.UTF8Encoding(false),
            "utf-8 bom" => new System.Text.UTF8Encoding(true),
            "utf-16" => new System.Text.UnicodeEncoding(false, true),
            _ => System.Text.Encoding.Latin1,
        };
        var (name, text) = kind switch
        {
            "project" => ("a.csproj", "<Project>\r\n<!-- caf\u00e9 -->\n<ItemGroup><PackageReference Include=\"Pkg\" Version=\"1.0.0\" /></ItemGroup>\r\n</Project>"),
            "central" => ("Directory.Packages.props", "<Project>\r\n<!-- caf\u00e9 -->\n<ItemGroup><PackageVersion Include=\"Pkg\" Version=\"1.0.0\" /></ItemGroup>\r\n</Project>"),
            _ => ("version.txt", "# caf\u00e9\nversion=1.0.0\r\nother=1\rlast=no line end"),
        };
        if (kind == "central")
            Seed("a.csproj", "<Project />");
        var file = Path.Combine(Repository, name);
        byte[] Bytes(string content) => [.. encoding.GetPreamble(), .. encoding.GetBytes(content)];
        await File.WriteAllBytesAsync(file, Bytes(text));

        if (kind == "versions")
            await UpdateVersionFileAsync(_access);
        else
            await UpdatePackagesAsync(_access);

        Assert.Equal(Bytes(text.Replace("1.0.0", "2.0.0")), await File.ReadAllBytesAsync(file));
        Assert.DoesNotContain(Directory.GetFiles(Repository), f => f.EndsWith("-tmp", StringComparison.Ordinal));
    }

    public static TheoryData<string, string> Texts
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var kind in new[] { "project", "central", "versions" })
                foreach (var encoding in new[] { "utf-8", "utf-8 bom", "utf-16", "latin1" })
                    data.Add(kind, encoding);
            return data;
        }
    }

    private async Task<string?> RunForErrorAsync(Func<IRepositoryAccess, Task> run)
    {
        try
        {
            // This command answers with the error; the others throw it, and the Worker answers with its message.
            var running = run(_access);
            await running;
            return (running as Task<WriteRepositoryFileResponse>)?.Result.ErrorMessage;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }

    private Task UpdateVersionFileAsync(IRepositoryAccess access) => new UpdateFileVersionsCommand(access).ExecuteAsync(new UpdateFileVersionsRequest
    {
        WorkspaceRoot = _root,
        WorkspaceName = "ws",
        RepositoryName = "repo",
        FilePath = "version.txt",
        VersionPattern = "version={@Pkg}",
        TokenValues = new Dictionary<string, string> { ["@Pkg"] = "2.0.0" },
    });

    private (string File, Func<IRepositoryAccess, Task> Run) Prepare(string writer)
    {
        switch (writer)
        {
            case "write":
            case "delete":
            {
                var file = Seed("file.txt", "old\n");
                var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
                return (file, access => new WriteRepositoryFileCommand(access).ExecuteAsync(new WriteRepositoryFileRequest
                {
                    WorkspaceRoot = _root,
                    WorkspaceName = "ws",
                    RepositoryName = "repo",
                    FilePath = "file.txt",
                    Content = writer == "delete" ? null : "new\n",
                    Delete = writer == "delete",
                    ExpectedSha256 = hash,
                }));
            }

            case "versions":
                return (Seed("version.txt", "version=1.0.0\n"), UpdateVersionFileAsync);

            case "project":
                return (Seed("a.csproj", Before), UpdatePackagesAsync);

            default:
                Seed("a.csproj", "<Project><ItemGroup><PackageReference Include=\"Pkg\" /></ItemGroup></Project>");
                return (Seed("Directory.Packages.props", PropsBefore), UpdatePackagesAsync);
        }
    }

    private Task UpdatePackagesAsync(IRepositoryAccess access)
        => new CsProjFileService(new CsProjFileParser(), new LibGit2SharpGitIgnoreService(), new WorkspaceManifestFile(), access, NullLogger<CsProjFileService>.Instance)
            .UpdatePackageVersionsAsync(Repository, [("a.csproj", new Dictionary<string, string> { ["Pkg"] = "2.0.0" })]);

    private string Seed(string name, string content)
    {
        var file = Path.Combine(Repository, name);
        File.WriteAllText(file, content);
        return file;
    }

    /// <summary>
    /// Starts a claim as soon as the first lease is taken, and records at the end of that lease whether the claim was
    /// still waiting and what the file held. The grace period is far longer than a write, so the claim never evicts.
    /// </summary>
    private sealed class ClaimDuringLease(RepositoryAccess inner, string path, Func<string?> readFile) : IRepositoryAccess
    {
        private static readonly RepositoryAccessTimings Patient =
            new(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(1));

        public int LeaseCount { get; private set; }
        public RepositoryAccessKind Kind { get; private set; }
        public Task<IRepositoryExclusiveScope>? Claim { get; private set; }
        public bool ClaimWaitedForLease { get; private set; }
        public string? ContentAtRelease { get; private set; }

        public IRepositoryAccessLease? TryAcquireShared(
            string leasePath, RepositoryAccessKind kind, Action? forceTerminate = null, IRepositoryExclusiveScope? owner = null)
        {
            var lease = inner.TryAcquireShared(leasePath, kind, forceTerminate, owner);
            if (lease is null || ++LeaseCount > 1)
                return lease;

            Kind = kind;
            Claim = inner.AcquireExclusiveAsync([path], CancellationToken.None, Patient);
            return new ObservedLease(this, lease);
        }

        public Task<IRepositoryExclusiveScope> AcquireExclusiveAsync(
            IReadOnlyCollection<string> paths, CancellationToken cancellationToken, RepositoryAccessTimings? timings = null)
            => inner.AcquireExclusiveAsync(paths, cancellationToken, timings);

        public IDisposable RegisterReleasable(string releasablePath, IReleasable releasable) => inner.RegisterReleasable(releasablePath, releasable);

        public IDisposable RegisterAncestorObserver(string observedPath, IRepositoryAccessObserver observer) => inner.RegisterAncestorObserver(observedPath, observer);

        public bool IsUnderRemoval(string candidate) => inner.IsUnderRemoval(candidate);

        private sealed class ObservedLease(ClaimDuringLease owner, IRepositoryAccessLease lease) : IRepositoryAccessLease
        {
            public CancellationToken Yield => lease.Yield;

            public void Dispose()
            {
                owner.ClaimWaitedForLease = !owner.Claim!.IsCompleted;
                owner.ContentAtRelease = owner.ReadFile();
                lease.Dispose();
            }
        }

        private string? ReadFile() => readFile();
    }
}
