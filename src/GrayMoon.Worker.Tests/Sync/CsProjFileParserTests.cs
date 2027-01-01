using GrayMoon.Worker.Models;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Tests.Sync;

public class CsProjFileParserTests
{
    private static string WriteTempCsproj(string contents)
    {
        var path = Path.Combine(Path.GetTempPath(), $"gm-parser-test-{Guid.NewGuid():N}.csproj");
        File.WriteAllText(path, contents);
        return path;
    }

    [Fact]
    public async Task FindPackageReferenceForVersionPatternAsync_matches_self_closing_element_on_single_line()
    {
        var path = WriteTempCsproj(
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="GrayMoon.Abstractions" Version="1.2.3" />
              </ItemGroup>
            </Project>
            """);
        try
        {
            var parser = new CsProjFileParser();
            var result = await parser.FindPackageReferenceForVersionPatternAsync(path, "Version=\"", "\" />");

            Assert.NotNull(result);
            Assert.Equal("GrayMoon.Abstractions", result.Include);
            Assert.Equal("1.2.3", result.Version);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FindPackageReferenceForVersionPatternAsync_matches_multiline_attributes_regardless_of_order()
    {
        var path = WriteTempCsproj(
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference
                    Version="9.9.9"
                    Include="GrayMoon.Common" />
              </ItemGroup>
            </Project>
            """);
        try
        {
            var parser = new CsProjFileParser();
            var result = await parser.FindPackageReferenceForVersionPatternAsync(path, "Version=\"", "\"");

            Assert.NotNull(result);
            Assert.Equal("GrayMoon.Common", result.Include);
            Assert.Equal("9.9.9", result.Version);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FindPackageReferenceForVersionPatternAsync_matches_child_element_form()
    {
        var path = WriteTempCsproj(
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="GrayMoon.Common">
                  <Version>4.5.6</Version>
                </PackageReference>
              </ItemGroup>
            </Project>
            """);
        try
        {
            var parser = new CsProjFileParser();
            var result = await parser.FindPackageReferenceForVersionPatternAsync(path, "<Version>", "</Version>");

            Assert.NotNull(result);
            Assert.Equal("GrayMoon.Common", result.Include);
            Assert.Equal("4.5.6", result.Version);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FindPackageReferenceForVersionPatternAsync_ignores_matches_outside_PackageReference_elements()
    {
        var path = WriteTempCsproj(
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <SomeUnrelatedTag Version="1.0.0" />
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="GrayMoon.Common" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        try
        {
            var parser = new CsProjFileParser();
            var result = await parser.FindPackageReferenceForVersionPatternAsync(path, "Version=\"1.0.0\" ", "");

            // The pattern only matches the unrelated tag's Version attribute, which is not inside a
            // PackageReference element, so no package should be resolved.
            Assert.Null(result);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FindPackageReferenceForVersionPatternAsync_returns_null_when_no_element_matches()
    {
        var path = WriteTempCsproj(
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="GrayMoon.Common" Version="2.0.0" />
              </ItemGroup>
            </Project>
            """);
        try
        {
            var parser = new CsProjFileParser();
            var result = await parser.FindPackageReferenceForVersionPatternAsync(path, "Version=\"", "\" NoSuchSuffix");

            Assert.Null(result);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FindPackageReferenceForVersionPatternAsync_returns_null_when_file_missing()
    {
        var parser = new CsProjFileParser();
        var result = await parser.FindPackageReferenceForVersionPatternAsync(
            Path.Combine(Path.GetTempPath(), $"does-not-exist-{Guid.NewGuid():N}.csproj"), "Version=\"", "\"");

        Assert.Null(result);
    }

    /// <summary>A test project of xUnit 3 is a program: OutputType Exe says nothing about what the project is for.</summary>
    [Theory]
    [InlineData("Microsoft.NET.Test.Sdk")]
    [InlineData("xunit.v3")]
    [InlineData("xunit.v3.mtp-off")]
    [InlineData("xunit.v3.mtp-v2")]
    [InlineData("xunit.v3.core")]
    [InlineData("xunit.v3.core.mtp-off")]
    [InlineData("NUnit")]
    [InlineData("MSTest.TestFramework")]
    public async Task A_test_project_that_is_a_program_is_a_test_project(string package) =>
        Assert.Equal(ProjectType.Test, await TypeOfAsync("<OutputType>Exe</OutputType>", package));

    [Theory]
    [InlineData("Exe", "Serilog")]
    [InlineData("WinExe", "Serilog")]
    [InlineData("Exe", "xunit.v3.assert")]
    [InlineData("Exe", "xunit.v3.extensibility.core")]
    public async Task A_program_without_a_test_framework_is_executable(string outputType, string package) =>
        Assert.Equal(ProjectType.Executable, await TypeOfAsync($"<OutputType>{outputType}</OutputType>", package));

    [Theory]
    [InlineData("xunit")]
    [InlineData("xunit.v3")]
    public async Task A_test_project_without_an_output_type_is_a_test_project(string package) =>
        Assert.Equal(ProjectType.Test, await TypeOfAsync("", package));

    private static async Task<ProjectType> TypeOfAsync(string properties, string package)
    {
        var path = WriteTempCsproj(
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework>{properties}</PropertyGroup>
              <ItemGroup><PackageReference Include="{package}" Version="1.0.0" /></ItemGroup>
            </Project>
            """);
        try
        {
            return (await new CsProjFileParser().ParseAsync(path))!.ProjectType;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
