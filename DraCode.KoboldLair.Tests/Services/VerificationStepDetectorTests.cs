using DraCode.KoboldLair.Models.Agents;
using DraCode.KoboldLair.Services;
using FluentAssertions;

namespace DraCode.KoboldLair.Tests.Services;

/// <summary>
/// TASK-397 (SH-180, SH-186): without steps from Wyrm a project is verified by the build files it holds, each step in its
/// file's folder. The words of the stack do not decide: JavaScript was taken for Java, MongoDB and Django for Go.
/// </summary>
public class VerificationStepDetectorTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"dracode_detect_{Guid.NewGuid():N}")).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void Write(params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_dir, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }
    }

    private IEnumerable<string> Detected(params string[] languages) =>
        VerificationStepDetector.Detect(_dir, new WyrmRecommendation { RecommendedLanguages = [.. languages] })
            .Select(s => $"{s.WorkingDirectory ?? "."}: {s.Command}");

    [Fact]
    public void The_stacks_words_choose_nothing_without_build_files()
    {
        Write("index.html", "app.js");

        VerificationStepDetector.Detect(_dir, new WyrmRecommendation
        {
            RecommendedLanguages = ["javascript"], TechnicalStack = ["JavaScript", "MongoDB", "Django", ".NET", "Node"]
        }).Should().BeEmpty();
    }

    [Theory]
    [InlineData("package.json", "npm run build --if-present", "npm run test --if-present")]
    [InlineData("go.mod", "go build ./...", "go test ./...")]
    [InlineData("Shop.sln", "dotnet build", "dotnet test")]
    [InlineData("pom.xml", "mvn compile -q", "mvn test -q")]
    [InlineData("build.gradle", "gradle assemble -q", "gradle test -q")]
    public void A_build_file_gives_its_toolchains_steps(string file, string build, string test)
    {
        Write(file);

        Detected().Should().Equal($".: {build}", $".: {test}");
    }

    [Fact]
    public void A_build_step_is_critical()
    {
        Write("go.mod");

        VerificationStepDetector.Detect(_dir, null).Select(s => s.Priority).Should().Equal("Critical", "High");
    }

    [Fact]
    public void A_step_runs_in_the_folder_nearest_the_top_and_never_in_what_was_installed()
    {
        Write("web/package.json", "web/node_modules/left-pad/package.json", "web/tools/gen/package.json", "node_modules/x/go.mod", ".cache/go.mod");

        Detected().Should().Equal("web: npm run build --if-present", "web: npm run test --if-present");
    }

    [Fact]
    public void A_solution_is_built_rather_than_each_of_its_projects()
    {
        Write("src/Shop.slnx", "src/Shop/Shop.csproj", "src/Cart/Cart.csproj");

        Detected().Should().Equal("src: dotnet build", "src: dotnet test");
    }

    [Fact]
    public void Python_sources_are_tested_without_a_project_file_only_when_Wyrm_names_Python()
    {
        Write("app.py");

        Detected().Should().BeEmpty();
        Detected("Python").Should().Equal(".: pytest");
    }

    [Fact]
    public void A_missing_code_folder_has_no_steps() =>
        VerificationStepDetector.Detect(Path.Combine(_dir, "gone"), null).Should().BeEmpty();
}
