using System.Runtime.CompilerServices;

namespace Tests;

public class ReleaseWorkflowTests
{
    // Without this flag every new server process JIT-compiles itself and ILSpy again.
    [Fact]
    public void ReleaseBundle_IsPrecompiled()
    {
        var workflow = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", "release.yml"));

        Assert.Contains("-p:PublishReadyToRun=true", workflow);
    }

    private static string RepoRoot([CallerFilePath] string testFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, ".."));
}
