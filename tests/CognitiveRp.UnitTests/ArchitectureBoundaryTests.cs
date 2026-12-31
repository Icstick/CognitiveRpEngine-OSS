using System.Xml.Linq;
using Xunit;

namespace CognitiveRp.UnitTests;

public sealed class ArchitectureBoundaryTests
{
    private static IReadOnlyList<string> GetProjectReferences(string csprojPath)
    {
        var doc = XDocument.Load(csprojPath);
        return doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => Path.GetFileNameWithoutExtension(s.Replace('\\', '/')))
            .ToList();
    }

    [Fact]
    public void Drivers_ReferenceOnlyKernelAbstractions_ZeroCrossReference()
    {
        var root = TestRepoLocator.FindRepoRoot();

        var companionRefs = GetProjectReferences(Path.Combine(root, "src", "Drivers", "Companion", "CognitiveRp.Drivers.Companion.csproj"));
        var theatreRefs = GetProjectReferences(Path.Combine(root, "src", "Drivers", "Theatre", "CognitiveRp.Drivers.Theatre.csproj"));

        Assert.Equal(["CognitiveRp.Kernel.Abstractions"], companionRefs);
        Assert.Equal(["CognitiveRp.Kernel.Abstractions"], theatreRefs);
    }

    [Fact]
    public void KernelAndModelGateway_ReferenceOnlyKernelAbstractions_AndAbstractionsHasNoRefs()
    {
        var root = TestRepoLocator.FindRepoRoot();

        var absRefs = GetProjectReferences(Path.Combine(root, "src", "Kernel.Abstractions", "CognitiveRp.Kernel.Abstractions.csproj"));
        var kernelRefs = GetProjectReferences(Path.Combine(root, "src", "Kernel", "CognitiveRp.Kernel.csproj"));
        var gatewayRefs = GetProjectReferences(Path.Combine(root, "src", "ModelGateway", "CognitiveRp.ModelGateway.csproj"));

        Assert.Empty(absRefs);
        Assert.Equal(["CognitiveRp.Kernel.Abstractions"], kernelRefs);
        Assert.Equal(["CognitiveRp.Kernel.Abstractions"], gatewayRefs);
    }

    [Fact]
    public void H1ToH6HookContracts_StayStrictlyUnder250LinesTotal()
    {
        var root = TestRepoLocator.FindRepoRoot();
        var absDir = Path.Combine(root, "src", "Kernel.Abstractions");

        string[] hookFiles =
        [
            Path.Combine(absDir, "Time", "IClockProvider.cs"),
            Path.Combine(absDir, "Concurrency", "TurnCommitWatermark.cs"),
            Path.Combine(absDir, "Epistemics", "DyadicBeliefContracts.cs"),
            Path.Combine(absDir, "Spatial", "SceneSpatialContracts.cs"),
            Path.Combine(absDir, "Evolution", "CharacterArcContracts.cs"),
            Path.Combine(absDir, "Stage", "StageOverridesContracts.cs"),
            Path.Combine(absDir, "Multimodal", "ParalinguisticCueContracts.cs"),
        ];

        int totalLines = 0;
        foreach (var file in hookFiles)
        {
            Assert.True(File.Exists(file), $"Missing hook contract file: {file}");
            totalLines += File.ReadAllLines(file).Length;
        }

        Assert.True(totalLines < 250, $"H1-H6 hook files totaled {totalLines} lines, expected < 250.");
    }
}
