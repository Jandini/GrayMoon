using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using GrayMoon.Common;
using Microsoft.Win32;
using static GrayMoon.Worker.Tests.NestedRepositoryScenario;

namespace GrayMoon.Worker.Tests.Infra;

/// <summary>
/// Measures the boundary on a mapped network drive. It connects a free drive letter to the administrative share of this
/// computer, which changes the session of the person, so it runs only when somebody sets <see cref="Variable"/>=1. It
/// creates no share, writes no setting and takes the letter away again. It needs the rights to that share.
/// </summary>
public sealed class MappedDriveTheoryAttribute : TheoryAttribute
{
    public const string Variable = "GRAYMOON_MAPPED_DRIVE";

    public MappedDriveTheoryAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Only Windows has drive letters.";
        else if (Environment.GetEnvironmentVariable(Variable) != "1")
            Skip = $"Connects a drive letter to this computer for a moment: set {Variable}=1.";
    }
}

/// <summary>Git can answer with the server path of a mapped drive while it was started on the letter.</summary>
/// <remarks>
/// Only the share of this computer is measured, not a server, and of the spellings only the case of the letter. A test
/// process that is killed cannot take the letter away: it then stays until the person signs out.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class MappedDriveBoundaryTests
{
    /// <summary>The Workspace is the share itself, so the repository lies directly below the root of the drive.</summary>
    private const string BelowTheRoot = "nested below the root";

    public static TheoryData<string, bool, bool> Cases()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var place in new[] { "nested", "worktree", BelowTheRoot })
        foreach (var upperCase in new[] { true, false })
        foreach (var healthy in new[] { true, false })
            data.Add(place, upperCase, healthy);
        return data;
    }

    [MappedDriveTheory]
    [MemberData(nameof(Cases))]
    public async Task The_boundary_holds_on_a_mapped_drive(string place, bool upperCase, bool healthy)
    {
        using var scenario = Create();
        if (place == "worktree")
            NestedRepositoryScenario.Git(scenario.Nested, $"worktree add -q -b on-the-drive \"{Path.Combine(scenario.Outer, "worktree").Replace('\\', '/')}\"");
        var name = place == "worktree" ? place : scenario.RepositoryName;
        if (!healthy)
            BreakAt(Path.Combine(scenario.Outer, name), BrokenGit.Removed);
        var before = scenario.Snapshot();
        using var drive = new MappedDrive(place == BelowTheRoot ? scenario.Outer : scenario.Root);
        var letter = upperCase ? drive.Letter.ToUpperInvariant() : drive.Letter.ToLowerInvariant();
        var folder = letter + @":\" + (place == BelowTheRoot ? name : Path.Combine(scenario.WorkspaceName, name));
        Assert.True(Directory.Exists(folder));
        using var processes = new WorkerProcesses();
        // Git does not trust the owner of a folder on a server; that is not what is tested here.
        var trust = new Dictionary<string, string> { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "safe.directory", ["GIT_CONFIG_VALUE_0"] = "*" };
        using var scope = new GitProcessEnvironmentScope(trust);

        var top = await processes.CommandLine.RunAsync("git", "rev-parse --show-toplevel", folder);
        var bounded = await processes.Bounded.RunAsync(
            new BoundedProcessRequest("git", ["rev-parse", "--show-prefix"]) { WorkingDirectory = folder, Environment = trust.ToDictionary(pair => pair.Key, string? (pair) => pair.Value) },
            CancellationToken.None);
        // What would change the repository above. A healthy one has its own changes, and they are not part of this.
        var add = healthy ? null : await processes.CommandLine.RunAsync("git", "add --all :/", folder);

        Assert.Equal("", Differences(before, scenario.Snapshot()));
        Assert.Equal(healthy, top.ExitCode == 0);
        Assert.Equal(healthy, bounded.ExitCode == 0);
        if (healthy)
        {
            Assert.EndsWith("/" + name, top.Stdout?.Trim(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("", System.Text.Encoding.UTF8.GetString(bounded.Stdout).Trim());
        }
        else
        {
            Assert.NotEqual(0, add!.ExitCode);
        }
    }

    /// <summary>
    /// A drive letter for a folder on the administrative share of this computer. It is connected through the Windows API and
    /// not with <c>net use</c>, whose <c>/persistent</c> also changes the default for later connections of the person.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private sealed class MappedDrive : IDisposable
    {
        private const int Disk = 1;
        private const int Temporary = 4; // CONNECT_TEMPORARY: Windows does not remember the connection.
        private const int AlreadyAssigned = 85;
        private const int AlreadyRemembered = 1202;

        public MappedDrive(string folder)
        {
            var share = @"\\localhost\" + folder[0] + "$" + folder[2..];
            foreach (var letter in "QRTUVWYPO")
            {
                if (Directory.Exists(letter + @":\") || DriveInfo.GetDrives().Any(drive => drive.Name[0] == letter) || IsRemembered(letter))
                    continue;
                var error = WNetAddConnection2W(new NetResource { Type = Disk, LocalName = letter + ":", RemoteName = share }, null, null, Temporary);
                if (error is AlreadyAssigned or AlreadyRemembered)
                    continue;
                if (error != 0)
                    throw new Win32Exception(error, $"{letter}: could not be connected to {share}. {new Win32Exception(error).Message}");
                Letter = letter.ToString();
                return;
            }

            throw new InvalidOperationException("There is no free drive letter.");
        }

        public string Letter { get; }

        public void Dispose()
        {
            // Without the flag that would change what Windows remembers; forced, so that an open file does not keep the letter.
            var error = WNetCancelConnection2W(Letter + ":", 0, force: true);
            Assert.True(error == 0, $"{Letter}: is still connected. {new Win32Exception(error).Message}");
        }

        /// <summary>A drive of the person that is not connected now has no letter in the list of drives.</summary>
        private static bool IsRemembered(char letter)
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Network\" + letter);
            return key is not null;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection2W(NetResource resource, string? password, string? userName, int flags);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetCancelConnection2W(string name, int flags, bool force);

        /// <summary>NETRESOURCEW.</summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private sealed class NetResource
        {
            public int Scope;
            public int Type;
            public int DisplayType;
            public int Usage;
            public string? LocalName;
            public string? RemoteName;
            public string? Comment;
            public string? Provider;
        }
    }
}
