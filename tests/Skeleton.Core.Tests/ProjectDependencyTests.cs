using System.Xml.Linq;

namespace Skeleton.Core.Tests;

// Dependencies point inward: the API depends on the rest, the worker on Core and Infrastructure
// only (no model, no API), the middle layers depend only on Core, and Core depends on nothing. Read from the project files because an empty project emits no
// assembly references, so a reflection check would pass vacuously.
public sealed class ProjectDependencyTests
{
    private static readonly string[] MiddleLayers = ["Skeleton.AI", "Skeleton.Infrastructure"];

    private static readonly Dictionary<string, Project> SourceProjects = LoadSourceProjects();

    [Fact]
    public void Every_source_project_has_a_layer()
    {
        SourceProjects.Keys.ShouldBe(
            ["Skeleton.AI", "Skeleton.Api", "Skeleton.Core", "Skeleton.Infrastructure", "Skeleton.Worker"],
            ignoreOrder: true,
            "A new project under src/ needs a place in the dependency rules in this test.");
    }

    [Fact]
    public void Core_has_no_project_or_package_references()
    {
        var core = SourceProjects["Skeleton.Core"];

        core.ProjectReferences.ShouldBeEmpty();
        core.PackageReferences.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(MiddleLayerNames))]
    public void Middle_layers_reference_only_core(string name)
    {
        SourceProjects[name].ProjectReferences.ShouldAllBe(reference => reference == "Skeleton.Core");
    }

    // A job never calls the model and never runs API code: what it can reach is its tenant's data.
    [Fact]
    public void The_worker_references_only_core_and_infrastructure()
    {
        SourceProjects["Skeleton.Worker"].ProjectReferences.ShouldBe(["Skeleton.Core", "Skeleton.Infrastructure"], ignoreOrder: true);
    }

    [Fact]
    public void Source_projects_reference_only_source_projects()
    {
        foreach (var project in SourceProjects.Values)
        {
            project.ProjectReferences.ShouldAllBe(
                reference => SourceProjects.ContainsKey(reference),
                $"{project.Name} references a project outside src/.");
        }
    }

    public static TheoryData<string> MiddleLayerNames() => new(MiddleLayers);

    private static Dictionary<string, Project> LoadSourceProjects()
    {
        var src = Path.Combine(RepoRoot(), "src");

        return Directory
            .EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .Select(Project.Load)
            .ToDictionary(project => project.Name);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Skeleton.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not find Skeleton.slnx above the test output directory.");
    }

    private sealed record Project(string Name, string[] ProjectReferences, string[] PackageReferences)
    {
        public static Project Load(string path)
        {
            var document = XDocument.Load(path);

            string[] Includes(string itemName) =>
                [.. document.Descendants(itemName).Select(item => (string?)item.Attribute("Include") ?? "")];

            return new Project(
                Path.GetFileNameWithoutExtension(path),
                [.. Includes("ProjectReference").Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))],
                Includes("PackageReference"));
        }
    }
}
