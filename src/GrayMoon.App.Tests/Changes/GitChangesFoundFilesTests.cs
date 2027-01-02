using GrayMoon.App.Services.GitChanges;

namespace GrayMoon.App.Tests.Changes;

public sealed class GitChangesFoundFilesTests
{
    private static readonly GitChangesFoundFiles Found = new(
    [
        (1, false, "src.txt"), (1, false, "src/b.cs"), (1, false, "src/a/x.cs"), (1, false, "src0/c.cs"), (1, false, "src-old/d.cs"), (1, false, "src/nested/"),
        (1, true, "src/s.cs"), (2, false, "src/other.cs"),
    ]);

    [Fact]
    public void A_folder_has_what_is_below_it_and_no_folder_whose_name_begins_the_same()
    {
        Assert.Equal(["src/a/x.cs", "src/b.cs"], Found.In(1, isStaged: false, "src"));
        Assert.Equal(["src/a/x.cs"], Found.In(1, isStaged: false, "src/a"));
        Assert.Empty(Found.In(1, isStaged: false, "sr"));
    }

    [Fact]
    public void A_repository_has_its_files_of_the_one_section()
    {
        Assert.Equal(["src-old/d.cs", "src.txt", "src/a/x.cs", "src/b.cs", "src0/c.cs"], Found.In(1, isStaged: false));
        Assert.Equal(["src/s.cs"], Found.In(1, isStaged: true));
        Assert.Empty(Found.In(2, isStaged: true));
        Assert.Empty(Found.In(3, isStaged: false));
    }

    [Fact]
    public void A_folder_that_git_does_not_list_is_an_entry_and_no_file()
    {
        Assert.Equal(["src/a/x.cs", "src/b.cs", "src/nested/"], Found.EntriesIn(1, isStaged: false, "src"));
        Assert.Equal(6, Found.EntriesIn(1, isStaged: false).Count);
        Assert.Equal((2, 1), Found.CountIn(1, isStaged: false, "src"));
        Assert.Equal((5, 1), Found.CountIn(1, isStaged: false));
        Assert.Equal((0, 0), Found.CountIn(3, isStaged: false));
    }
}
