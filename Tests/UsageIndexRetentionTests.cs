using System.Reflection;
using System.Reflection.Emit;
using DecompilerServer.Services;

namespace Tests;

public sealed class UsageIndexRetentionTests : IDisposable
{
    private const int BulkMethods = 60;
    private const int CallsPerMethod = 5_000;
    private readonly string _tempDir = Directory.CreateTempSubdirectory("usage-index-").FullName;

    [Fact]
    public void GameSizedAssembly_BuildsReferenceIndexOnceForDifferentTargets()
    {
        using var context = new AssemblyContextManager();
        context.LoadAssemblyDirect(BuildAssembly());
        var analyzer = new UsageAnalyzer(context, new MemberResolver(context));

        var first = Assert.Single(analyzer.FindCallers("M:Bulk.Calls.First"));
        var second = Assert.Single(analyzer.FindCallers("M:Bulk.Calls.Second"));
        var bulk = analyzer.FindCallersPage("M:Bulk.Calls.Target", limit: 2);

        Assert.Equal(("CallFirst", "Bulk.Calls", UsageKind.Call, 0), (first.MemberName, first.InType, first.Kind, first.Offset));
        Assert.Equal(("CallSecond", "Bulk.Calls", UsageKind.Call, 0), (second.MemberName, second.InType, second.Kind, second.Offset));
        Assert.Equal(BulkMethods * CallsPerMethod, bulk.TotalEstimate);
        Assert.Equal(new int?[] { 0, 5 }, bulk.Items.Select(item => item.Offset));
        Assert.Equal(1, analyzer.GetCacheStats().ReferenceIndexBuilds);
    }

    // 300,000 call sites, about as many as a large game assembly. Emitted directly because compiling them from source is slow.
    private string BuildAssembly()
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Bulk"), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule("Bulk").DefineType("Bulk.Calls", TypeAttributes.Public);
        var target = Define("Target");
        Define("CallFirst", Define("First"));
        Define("CallSecond", Define("Second"));
        for (var index = 0; index < BulkMethods; index++)
            Define($"Bulk{index}", target, CallsPerMethod);
        type.CreateType();

        var path = Path.Combine(_tempDir, "Bulk.dll");
        assembly.Save(path);
        return path;

        MethodBuilder Define(string name, MethodInfo? callee = null, int calls = 1)
        {
            var method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            var il = method.GetILGenerator();
            for (var call = 0; callee != null && call < calls; call++)
                il.Emit(OpCodes.Call, callee);
            il.Emit(OpCodes.Ret);
            return method;
        }
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);
}
