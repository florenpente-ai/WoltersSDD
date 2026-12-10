using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace FiscalDataPlatform.UnitTests;

public sealed class ProjectDependencyTests
{
    private static readonly string RepositoryRoot = FindRepositoryRoot();
    private static readonly string Configuration =
        typeof(ProjectDependencyTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;

    [Theory]
    [InlineData("src", "Domain")]
    [InlineData("src", "Application", "../FiscalDataPlatform.Domain/FiscalDataPlatform.Domain.csproj")]
    [InlineData("src", "Infrastructure", "../FiscalDataPlatform.Application/FiscalDataPlatform.Application.csproj")]
    [InlineData("src", "Api", "../FiscalDataPlatform.Application/FiscalDataPlatform.Application.csproj", "../FiscalDataPlatform.Infrastructure/FiscalDataPlatform.Infrastructure.csproj")]
    [InlineData("tests", "UnitTests", "../../src/FiscalDataPlatform.Domain/FiscalDataPlatform.Domain.csproj", "../../src/FiscalDataPlatform.Application/FiscalDataPlatform.Application.csproj")]
    [InlineData("tests", "IntegrationTests", "../../src/FiscalDataPlatform.Api/FiscalDataPlatform.Api.csproj")]
    public async Task Direct_project_references_match_the_approved_graph(
        string folder, string layer, params string[] expectedReferences)
    {
        var project = GetProjectPath(folder, layer);
        var references = await EvaluateReferencesAsync(project);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var expectedPaths = expectedReferences.Select(reference => ResolveReferencePath(project, reference));

        Assert.Equal(expectedPaths.Order(comparer), GetProjectReferences(references).Order(comparer), comparer);
    }

    [Theory]
    [InlineData("Domain")]
    [InlineData("Application")]
    public void Core_projects_declare_exactly_the_base_sdk(string layer)
    {
        var project = XElement.Load(GetProjectPath("src", layer));

        Assert.Equal("Microsoft.NET.Sdk", (string?)project.Attribute("Sdk"));
    }

    [Theory]
    [InlineData("Domain")]
    [InlineData("Application")]
    public async Task Core_projects_use_only_the_implicit_base_framework(string layer)
    {
        var references = await EvaluateReferencesAsync(GetProjectPath("src", layer));

        Assert.Empty(GetDisallowedCoreReferences(references));
    }

    [Fact]
    public async Task Imported_references_are_visible_to_the_architecture_checks()
    {
        var fixture = Directory.CreateTempSubdirectory("FiscalDataPlatform-");
        var project = Path.Combine(fixture.FullName, "Application.csproj");
        var props = Path.Combine(fixture.FullName, "Directory.Build.props");
        var cancellationToken = TestContext.Current.CancellationToken;

        try
        {
            await File.WriteAllTextAsync(project, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """, cancellationToken);
            await File.WriteAllTextAsync(props, """
                <Project>
                  <ItemGroup>
                    <ProjectReference Include="Infrastructure.csproj" />
                    <FrameworkReference Include="Microsoft.AspNetCore.App" />
                    <PackageReference Include="Microsoft.EntityFrameworkCore" />
                    <PackageReference Include="Azure.Storage.Files.DataLake" />
                  </ItemGroup>
                </Project>
                """, cancellationToken);

            var references = await EvaluateReferencesAsync(project);

            Assert.Equal([ResolveReferencePath(project, "Infrastructure.csproj")], GetProjectReferences(references));
            Assert.Equal(
                ["Azure.Storage.Files.DataLake", "Microsoft.AspNetCore.App", "Microsoft.EntityFrameworkCore"],
                GetDisallowedCoreReferences(references).Order(StringComparer.Ordinal));
        }
        finally
        {
            File.Delete(props);
            File.Delete(project);
            fixture.Delete();
        }
    }

    private static IEnumerable<string> GetProjectReferences(JsonElement references) =>
        references.GetProperty("ProjectReference").EnumerateArray()
            .Select(reference => reference.GetProperty("FullPath").GetString()!);

    private static IEnumerable<string> GetDisallowedCoreReferences(JsonElement references) =>
        references.GetProperty("PackageReference").EnumerateArray()
            .Concat(references.GetProperty("FrameworkReference").EnumerateArray().Where(reference =>
                reference.GetProperty("Identity").GetString() != "Microsoft.NETCore.App"
                || !reference.TryGetProperty("IsImplicitlyDefined", out var implicitReference)
                || implicitReference.GetString() != "true"))
            .Select(reference => reference.GetProperty("Identity").GetString()!);

    private static async Task<JsonElement> EvaluateReferencesAsync(string project)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = RepositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            ArgumentList =
            {
                "msbuild", project, "-nologo", "-verbosity:quiet", $"-property:Configuration={Configuration}",
                "-getItem:ProjectReference,PackageReference,FrameworkReference"
            }
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start MSBuild.");

        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await outputTask;
            var errors = await errorTask;

            Assert.True(process.ExitCode == 0, $"MSBuild could not evaluate {project}.{Environment.NewLine}{output}{errors}");
            using var result = JsonDocument.Parse(output);
            return result.RootElement.GetProperty("Items").Clone();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static string ResolveReferencePath(string project, string reference) =>
        Path.GetFullPath(reference, Path.GetDirectoryName(project)!);

    private static string GetProjectPath(string folder, string layer)
    {
        var project = $"FiscalDataPlatform.{layer}";
        return Path.Combine(RepositoryRoot, folder, project, $"{project}.csproj");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "FiscalDataPlatform.slnx")))
        {
            directory = directory.Parent ?? throw new DirectoryNotFoundException("Could not find FiscalDataPlatform.slnx.");
        }

        return directory.FullName;
    }
}
