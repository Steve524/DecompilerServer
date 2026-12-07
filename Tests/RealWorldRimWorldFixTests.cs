using System.Text.Json;
using DecompilerServer;
using DecompilerServer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public class RealWorldRimWorldFixTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ServiceProvider _serviceProvider;

    public RealWorldRimWorldFixTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"RimWorldFixes_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        var services = new ServiceCollection();
        services.AddSingleton(_ => new DecompilerWorkspace(Path.Combine(_tempDir, "contexts.json")));
        services.AddSingleton<AssemblyContextManager>();
        services.AddSingleton<MemberResolver>();
        services.AddSingleton<DecompilerService>();
        services.AddSingleton<UsageAnalyzer>();
        services.AddSingleton<InheritanceAnalyzer>();
        services.AddSingleton<ResponseFormatter>();

        _serviceProvider = services.BuildServiceProvider();
        ServiceLocator.SetServiceProvider(_serviceProvider);
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void GetOverrides_FindsAbstractAndIntermediateOverrideBases_AndSetsIsOverride()
    {
        var dll = TemporaryAssemblyBuilder.BuildLibrary(_tempDir, "OverrideFixLib", """
            namespace RimSim;
            public abstract class LordToil
            {
                public abstract void UpdateAllDuties();
            }
            public class LordToil_DefendPoint : LordToil
            {
                public override void UpdateAllDuties() { }
            }
            public class LordToil_DefendTraderCaravan : LordToil_DefendPoint
            {
                public override void UpdateAllDuties() { }
                public override string ToString() => "Caravan";
            }
            public class SlotBase { public virtual void Ping() { } }
            public class SlotHidden : SlotBase { public new virtual void Ping() { } }
            public class SlotDerived : SlotHidden { public override void Ping() { } }
            """);

        LoadAssemblyTool.LoadAssembly(assemblyPath: dll, contextAlias: "ov");

        using var doc = JsonDocument.Parse(GetOverridesTool.GetOverrides("RimSim.LordToil_DefendTraderCaravan.UpdateAllDuties"));
        var data = doc.RootElement.GetProperty("data");
        var rootId = data.GetProperty("baseDefinition").GetProperty("memberId").GetString();
        Assert.Equal("RimSim.LordToil", data.GetProperty("baseDefinition").GetProperty("declaringType").GetString());
        Assert.True(data.GetProperty("baseDefinition").GetProperty("isAbstract").GetBoolean());
        var overrides = data.GetProperty("overrides").EnumerateArray().Select(o => o.GetProperty("declaringType").GetString()).ToArray();
        Assert.Contains("RimSim.LordToil_DefendPoint", overrides);
        Assert.Contains("RimSim.LordToil_DefendTraderCaravan", overrides);
        Assert.Equal(2, data.GetProperty("totalEstimate").GetInt32());

        // `new virtual` boundary: SlotDerived.Ping must root at SlotHidden.Ping, not SlotBase.Ping
        using var slotDoc = JsonDocument.Parse(GetOverridesTool.GetOverrides("RimSim.SlotDerived.Ping"));
        Assert.Equal("RimSim.SlotHidden", slotDoc.RootElement.GetProperty("data").GetProperty("baseDefinition").GetProperty("declaringType").GetString());
        using var baseSlotDoc = JsonDocument.Parse(GetOverridesTool.GetOverrides("RimSim.SlotBase.Ping"));
        Assert.Empty(baseSlotDoc.RootElement.GetProperty("data").GetProperty("overrides").EnumerateArray());

        // External base override (System.Object.ToString) must not throw context_not_loaded
        using var extDoc = JsonDocument.Parse(GetOverridesTool.GetOverrides("RimSim.LordToil_DefendTraderCaravan.ToString"));
        Assert.Equal("ok", extDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("System.Object", extDoc.RootElement.GetProperty("data").GetProperty("baseDefinition").GetProperty("declaringType").GetString());

        using var detailsDoc = JsonDocument.Parse(GetMemberDetailsTool.GetMemberDetails("RimSim.LordToil_DefendTraderCaravan.UpdateAllDuties"));
        Assert.True(detailsDoc.RootElement.GetProperty("data").GetProperty("isOverride").GetBoolean());
        Assert.Equal(rootId, detailsDoc.RootElement.GetProperty("data").GetProperty("baseDefinitionId").GetString());
    }

    [Fact]
    public void UnresolvedMember_HandlesWrongNamespace_AndInheritedMember_WithContextAlias()
    {
        var dll = TemporaryAssemblyBuilder.BuildLibrary(_tempDir, "DiagFixLib", """
            namespace RimWorld
            {
                public class Selector { public void Select() { } }
            }
            namespace Verse
            {
                public class Entity { public virtual void TickInterval(int delta) { } }
                public class Thing : Entity { public void DoTick() { } }
            }
            """);

        LoadAssemblyTool.LoadAssembly(assemblyPath: dll, contextAlias: "rw17");

        using var wrongNsDoc = JsonDocument.Parse(ResolveMemberIdTool.ResolveMemberId("Verse.Selector"));
        var wrongNsErr = wrongNsDoc.RootElement.GetProperty("error");
        Assert.Equal("type_not_found", wrongNsErr.GetProperty("code").GetString());
        Assert.Equal("rw17", wrongNsErr.GetProperty("details").GetProperty("contextAlias").GetString());
        var nsCandidates = wrongNsErr.GetProperty("details").GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Contains(nsCandidates, c => c.GetProperty("fullName").GetString() == "RimWorld.Selector");

        using var inhDoc = JsonDocument.Parse(ResolveMemberIdTool.ResolveMemberId("Verse.Thing.TickInterval"));
        var inhErr = inhDoc.RootElement.GetProperty("error");
        Assert.Equal("member_not_found", inhErr.GetProperty("code").GetString());
        var inhCandidates = inhErr.GetProperty("details").GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal("Verse.Entity", inhCandidates[0].GetProperty("declaringType").GetString());
        Assert.Equal("TickInterval", inhCandidates[0].GetProperty("name").GetString());
    }

    [Fact]
    public void ExactCaseDisambiguates_AndGetOverloadsAcceptsOverloadedName_AndAmbiguousHasHints()
    {
        var dll = TemporaryAssemblyBuilder.BuildLibrary(_tempDir, "AmbigFixLib", """
            namespace Verse;
            public class ZoneManager
            {
                private int allZones;
                public int AllZones => allZones;
                public void Look(int a) { }
                public void Look(int a, string b) { }
            }
            """);

        LoadAssemblyTool.LoadAssembly(assemblyPath: dll, contextAlias: "amb");

        using var exactDoc = JsonDocument.Parse(ResolveMemberIdTool.ResolveMemberId("Verse.ZoneManager.AllZones"));
        Assert.Equal("ok", exactDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal("Property", exactDoc.RootElement.GetProperty("data").GetProperty("kind").GetString());

        using var ambDoc = JsonDocument.Parse(ResolveMemberIdTool.ResolveMemberId("Verse.ZoneManager.Look"));
        Assert.Equal("ambiguous_member", ambDoc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.NotEmpty(ambDoc.RootElement.GetProperty("error").GetProperty("hints").EnumerateArray());

        using var ovDoc = JsonDocument.Parse(GetOverloadsTool.GetOverloads("Verse.ZoneManager.Look"));
        Assert.Equal("ok", ovDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, ovDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());

        using var ctorDoc = JsonDocument.Parse(SearchMembersTool.SearchMembers(".ctor", declaringTypeFilter: "ZoneManager", kind: "Constructor"));
        Assert.Equal("ok", ctorDoc.RootElement.GetProperty("status").GetString());
        Assert.True(ctorDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength() >= 1);
    }

    [Fact]
    public void ReferenceAssembly_IsDetectedOnLoadAndDecompile()
    {
        var dll = TemporaryAssemblyBuilder.BuildLibrary(_tempDir, "RefAsmLib", """
            [assembly: System.Runtime.CompilerServices.ReferenceAssembly]
            namespace RimWorld;
            public class StubType
            {
                public int Value() => 0;
            }
            """);

        using var loadDoc = JsonDocument.Parse(LoadAssemblyTool.LoadAssembly(assemblyPath: dll, contextAlias: "ref16"));
        Assert.True(loadDoc.RootElement.GetProperty("data").GetProperty("isReferenceAssembly").GetBoolean());

        using var srcDoc = JsonDocument.Parse(GetDecompiledSourceTool.GetDecompiledSource("RimWorld.StubType.Value"));
        Assert.True(srcDoc.RootElement.GetProperty("data").GetProperty("isReferenceAssembly").GetBoolean());

        // Assemblies starting with delegates/PInvoke must NOT false-positive as reference assemblies.
        var delegateDll = TemporaryAssemblyBuilder.BuildLibrary(_tempDir, "DelegateAndNativeLib", """
            using System.Runtime.InteropServices;
            namespace RimWorld;
            public delegate void A1();
            public delegate void A2();
            public delegate void A3();
            public delegate void A4();
            public delegate void A5();
            public static class Native
            {
                [DllImport("kernel32.dll")]
                public static extern int GetCurrentProcessId();
                public static int RealBody(int input) => input + 1;
                public static System.Collections.Generic.List<int> GenericRef(ref int value, out string text) { text = ""; return new(); }
                public static (int count, string label) NullableTuple(int? maybe) => (maybe ?? 0, "");
            }
            """);

        using var realDoc = JsonDocument.Parse(LoadAssemblyTool.LoadAssembly(assemblyPath: delegateDll, contextAlias: "real"));
        Assert.False(realDoc.RootElement.GetProperty("data").TryGetProperty("isReferenceAssembly", out _));

        // Signature search matches parameter names, generics, ref/out modifiers, nullable value types, and named tuples
        using var sigDoc = JsonDocument.Parse(SearchMembersTool.SearchMembers("input", declaringTypeFilter: "Native"));
        Assert.Equal(1, sigDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());
        using var genDoc = JsonDocument.Parse(SearchMembersTool.SearchMembers("List<Int32>", declaringTypeFilter: "Native"));
        Assert.Equal(1, genDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());
        using var refDoc = JsonDocument.Parse(SearchMembersTool.SearchMembers("ref Int32 value", declaringTypeFilter: "Native"));
        Assert.Equal(1, refDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());
        using var nullDoc = JsonDocument.Parse(SearchMembersTool.SearchMembers("Int32? maybe", declaringTypeFilter: "Native"));
        Assert.Equal(1, nullDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());
        using var tupleDoc = JsonDocument.Parse(SearchMembersTool.SearchMembers("Int32 count", declaringTypeFilter: "Native"));
        Assert.Equal(1, tupleDoc.RootElement.GetProperty("data").GetProperty("items").GetArrayLength());
    }
}
