using ICSharpCode.Decompiler.TypeSystem;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace DecompilerServer.Services;

/// <summary>
/// Analyzes IL code to find usage patterns, callers, and callees.
/// Provides functionality for finding where members are used across the assembly with caching.
/// </summary>
public class UsageAnalyzer
{
    private readonly AssemblyContextManager _contextManager;
    private readonly MemberResolver _memberResolver;
    private readonly BoundedCache<string, List<UsageReference>> _usageCache = new(256, 16 * 1024 * 1024, list => 128 + list.Sum(item => 128L + item.InMember.Length * 2 + item.InType.Length * 2));
    private readonly BoundedCache<string, List<StringLiteralReference>> _stringLiteralCache = new(256, 8 * 1024 * 1024, LiteralBytes);
    private readonly BoundedCache<string, Dictionary<string, List<UsageReference>>> _referenceIndex = new(1, 64 * 1024 * 1024,
        index => index.Sum(entry => 128L + entry.Key.Length * 2 + entry.Value.Sum(item => 128L + item.InMember.Length * 2 + item.InType.Length * 2)));
    private readonly BoundedCache<string, List<StringLiteralReference>> _literalIndex = new(1, 16 * 1024 * 1024, LiteralBytes);
    private int _referenceIndexBuilds;
    private int _literalIndexBuilds;
    private readonly object _cacheLock = new();
    private long _cacheVersion = -1;

    public UsageAnalyzer(AssemblyContextManager contextManager, MemberResolver memberResolver)
    {
        _contextManager = contextManager;
        _memberResolver = memberResolver;
    }

    /// <summary>
    /// Find all usages of a member across the assembly (cached)
    /// </summary>
    public IEnumerable<UsageReference> FindUsages(string memberId, int limit = 100, string? cursor = null)
    {
        return FindUsagesPage(memberId, limit, cursor).Items;
    }

    public AnalysisPage<UsageReference> FindUsagesPage(string memberId, int limit = 100, string? cursor = null)
    {
        EnsureCacheCurrent();

        return Page(CollectUsages(memberId), limit, cursor);
    }

    private List<UsageReference> CollectUsages(string memberId)
    {
        var targetMember = _memberResolver.ResolveMember(memberId);
        if (targetMember == null)
            return new List<UsageReference>();

        return FindUsagesOf(targetMember);
    }

    public List<UsageReference> FindUsagesOf(IEntity targetMember)
    {
        EnsureCacheCurrent();
        var identity = _memberResolver.GenerateMemberId(targetMember);
        return _usageCache.GetOrAdd(identity, _ => CollectUsagesOf(targetMember));
    }

    private List<UsageReference> CollectUsagesOf(IEntity targetMember)
    {
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<IEntity> targets = targetMember switch
        {
            IProperty property => new[] { property.Getter, property.Setter }.OfType<IEntity>(),
            IEvent evt => new[] { evt.AddAccessor, evt.RemoveAccessor, evt.InvokeAccessor }.OfType<IEntity>(),
            _ => new[] { targetMember }
        };
        foreach (var target in targets.Where(target => !target.MetadataToken.IsNil))
            targetIds.Add(_memberResolver.GenerateMemberId(target is IMember member ? member.MemberDefinition : target));

        var index = _referenceIndex.GetOrAdd("references", _ => BuildReferenceIndex());
        return targetIds.SelectMany(id => index.GetValueOrDefault(id) ?? [])
            .OrderBy(item => item.InMember, StringComparer.Ordinal).ThenBy(item => item.Offset).ToList();
    }

    private Dictionary<string, List<UsageReference>> BuildReferenceIndex()
    {
        Interlocked.Increment(ref _referenceIndexBuilds);
        var index = new Dictionary<string, List<UsageReference>>(StringComparer.Ordinal);
        var tokenIds = new Dictionary<int, string?>();
        var peFile = _contextManager.GetPEFile();
        var metadata = peFile.Metadata;
        var reader = peFile.Reader;
        var mainMvid = _contextManager.Mvid;
        var module = _contextManager.GetCompilation().MainModule as ICSharpCode.Decompiler.TypeSystem.MetadataModule;

        foreach (var type in _contextManager.GetAllTypes())
        {
            var typeFullName = type.FullName;
            foreach (var method in TypeSurfaceComparer.GetAddressableMembers(type).OfType<IMethod>())
            {
                if (method.MetadataToken.IsNil || method.MetadataToken.Kind != HandleKind.MethodDefinition)
                    continue;

                var methodDef = metadata.GetMethodDefinition((MethodDefinitionHandle)method.MetadataToken);
                if (methodDef.RelativeVirtualAddress == 0)
                    continue;

                var il = reader.GetMethodBody(methodDef.RelativeVirtualAddress).GetILBytes();
                if (il == null || il.Length == 0)
                    continue;

                string? methodId = null;
                var pos = 0;
                while (IlAnalysisService.TryReadNextInstruction(il, ref pos, out var offset, out var code, out _, out var token))
                {
                    UsageKind usageKind;
                    if (code == 0x28 || code == 0x6F) // call / callvirt
                        usageKind = UsageKind.Call;
                    else if (code == 0x73) // newobj
                        usageKind = UsageKind.NewObject;
                    else if (code == 0x7B || code == 0x7E) // ldfld / ldsfld
                        usageKind = UsageKind.FieldRead;
                    else if (code == 0x7D || code == 0x80) // stfld / stsfld
                        usageKind = UsageKind.FieldWrite;
                    else
                        continue;

                    if (!tokenIds.TryGetValue(token, out var identity))
                    {
                        var handle = MetadataTokens.EntityHandle(token);
                        if (mainMvid != null && handle.Kind == HandleKind.MethodDefinition)
                        {
                            identity = $"{mainMvid}:{token:X8}:M";
                        }
                        else if (mainMvid != null && handle.Kind == HandleKind.FieldDefinition)
                        {
                            identity = $"{mainMvid}:{token:X8}:F";
                        }
                        else
                        {
                            IEntity? entity = null;
                            if (module != null)
                            {
                                try { entity = module.ResolveEntity(handle); } catch { }
                            }
                            if (entity is IMember member) entity = member.MemberDefinition;
                            identity = entity != null && !entity.MetadataToken.IsNil ? _memberResolver.GenerateMemberId(entity) : null;
                        }
                        tokenIds[token] = identity;
                    }
                    if (identity == null)
                        continue;

                    methodId ??= _memberResolver.GenerateMemberId(method);
                    if (!index.TryGetValue(identity, out var sites))
                        index[identity] = sites = [];
                    sites.Add(new UsageReference
                    {
                        InMember = methodId,
                        InType = typeFullName,
                        Kind = usageKind,
                        Offset = offset,
                        MemberName = method.Name
                    });
                }
            }
        }
        return index;
    }

    private static long LiteralBytes(List<StringLiteralReference> items) => 128 + items.Sum(item => 128L + (item.Value.Length + item.ContainingMember.Length + item.ContainingType.Length) * 2);

    /// <summary>
    /// Find direct callers of a method
    /// </summary>
    public IEnumerable<UsageReference> FindCallers(string methodId, int limit = 100, string? cursor = null)
    {
        return FindCallersPage(methodId, limit, cursor).Items;
    }

    public AnalysisPage<UsageReference> FindCallersPage(string methodId, int limit = 100, string? cursor = null)
    {
        EnsureCacheCurrent();
        var allCallers = CollectUsages(methodId)
            .Where(u => u.Kind == UsageKind.Call || u.Kind == UsageKind.NewObject)
            .ToList();

        return Page(allCallers, limit, cursor);
    }

    /// <summary>
    /// Find what methods/members a method calls (callees)
    /// </summary>
    public IEnumerable<CalleeReference> FindCallees(string methodId, int limit = 100, string? cursor = null)
    {
        return FindCalleesPage(methodId, limit, cursor).Items;
    }

    public AnalysisPage<CalleeReference> FindCalleesPage(string methodId, int limit = 100, string? cursor = null)
    {
        EnsureCacheCurrent();

        var method = _memberResolver.ResolveMethod(methodId);
        if (method == null)
            return AnalysisPage<CalleeReference>.Empty();

        var peFile = _contextManager.GetPEFile();
        var metadata = peFile.Metadata;
        var body = IlAnalysisService.ReadMethodBody(method, _contextManager);
        var results = new List<CalleeReference>();
        if (!body.HasBody)
            return AnalysisPage<CalleeReference>.Empty();

        foreach (var instruction in body.Instructions)
        {
            var kind = GetCalleeKind(instruction.OpCode);
            if (kind == null)
                continue;

            results.Add(CreateCalleeReference(metadata, instruction, kind));
        }

        return Page(results, limit, cursor);
    }

    /// <summary>
    /// Find string literals in a method
    /// </summary>
    public IEnumerable<string> FindStringLiteralsInMethod(IMethod method)
    {
        EnsureCacheCurrent();
        _memberResolver.EnsureOwnedEntity(method);

        if (method.MetadataToken.IsNil)
            return Enumerable.Empty<string>();

        var peFile = _contextManager.GetPEFile();
        var metadata = peFile.Metadata;
        if (method.MetadataToken.Kind != HandleKind.MethodDefinition)
            return Enumerable.Empty<string>();

        var methodDef = metadata.GetMethodDefinition((MethodDefinitionHandle)method.MetadataToken);
        if (methodDef.RelativeVirtualAddress == 0)
            return Enumerable.Empty<string>();
        var body = peFile.Reader.GetMethodBody(methodDef.RelativeVirtualAddress);

        var literals = new List<string>();
        var il = body.GetILBytes();
        if (il == null || il.Length == 0)
            return literals;

        var pos = 0;
        while (IlAnalysisService.TryReadNextInstruction(il, ref pos, out _, out _, out var opCode, out var operand))
        {
            if (opCode == OpCodes.Ldstr)
            {
                var strHandle = MetadataTokens.UserStringHandle(operand);
                var value = metadata.GetUserString(strHandle);
                literals.Add(value);
            }
        }

        return literals;
    }

    /// <summary>
    /// Find all string literals in the assembly (cached)
    /// </summary>
    public IEnumerable<StringLiteralReference> FindStringLiterals(string query, bool regex = false, int limit = 100, string? cursor = null)
    {
        return FindStringLiteralsPage(query, regex, limit, cursor).Items;
    }

    public AnalysisPage<StringLiteralReference> FindStringLiteralsPage(string query, bool regex = false, int limit = 100, string? cursor = null)
    {
        EnsureCacheCurrent();
        ValidateRegex(query, regex);

        var cacheKey = $"{query}:{regex}";

        var allLiterals = _stringLiteralCache.GetOrAdd(cacheKey, _ => CollectStringLiterals(query, regex));
        return Page(allLiterals, limit, cursor);
    }

    private List<StringLiteralReference> CollectStringLiterals(string query, bool regex)
    {
        return _literalIndex.GetOrAdd("literals", _ => BuildLiteralIndex())
            .Where(item => MatchesStringQuery(item.Value, query, regex)).ToList();
    }

    private List<StringLiteralReference> BuildLiteralIndex()
    {
        Interlocked.Increment(ref _literalIndexBuilds);
        var results = new List<StringLiteralReference>();
        var peFile = _contextManager.GetPEFile();
        var metadata = peFile.Metadata;
        var reader = peFile.Reader;

        foreach (var type in _contextManager.GetAllTypes())
        {
            var typeFullName = type.FullName;
            foreach (var method in TypeSurfaceComparer.GetAddressableMembers(type).OfType<IMethod>())
            {
                if (method.MetadataToken.IsNil || method.MetadataToken.Kind != HandleKind.MethodDefinition)
                    continue;

                var methodDef = metadata.GetMethodDefinition((MethodDefinitionHandle)method.MetadataToken);
                if (methodDef.RelativeVirtualAddress == 0)
                    continue;

                var il = reader.GetMethodBody(methodDef.RelativeVirtualAddress).GetILBytes();
                if (il == null || il.Length == 0)
                    continue;

                string? methodId = null;
                var pos = 0;
                while (IlAnalysisService.TryReadNextInstruction(il, ref pos, out _, out _, out var opCode, out var strToken))
                {
                    if (opCode == OpCodes.Ldstr)
                    {
                        var value = metadata.GetUserString(MetadataTokens.UserStringHandle(strToken));
                        methodId ??= _memberResolver.GenerateMemberId(method);
                        results.Add(new StringLiteralReference(value, methodId, typeFullName, null));
                    }
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Clear usage analysis caches
    /// </summary>
    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _usageCache.Clear();
            _stringLiteralCache.Clear();
            _referenceIndex.Clear();
            _literalIndex.Clear();
            _referenceIndexBuilds = _literalIndexBuilds = 0;
            _cacheVersion = _contextManager.ContextVersion;
        }
    }

    /// <summary>
    /// Get usage analysis cache statistics
    /// </summary>
    public UsageAnalyzerCacheStats GetCacheStats()
    {
        EnsureCacheCurrent();

        return new UsageAnalyzerCacheStats(
              _usageCache.Count,
              _stringLiteralCache.Count,
              _usageCache.Values.Sum(list => list.Count),
              _stringLiteralCache.Values.Sum(list => list.Count), _referenceIndexBuilds, _literalIndexBuilds,
              _usageCache.Bytes + _stringLiteralCache.Bytes + _referenceIndex.Bytes + _literalIndex.Bytes);
    }

    private void EnsureCacheCurrent()
    {
        var version = _contextManager.ContextVersion;
        if (_cacheVersion == version)
            return;

        lock (_cacheLock)
        {
            if (_cacheVersion == version)
                return;

            _usageCache.Clear();
            _stringLiteralCache.Clear();
            _referenceIndex.Clear();
            _literalIndex.Clear();
            _referenceIndexBuilds = _literalIndexBuilds = 0;
            _cacheVersion = version;
        }
    }

    private static string? GetCalleeKind(string opcode)
    {
        return opcode switch
        {
            "call" or "callvirt" => nameof(UsageKind.Call),
            "newobj" => nameof(UsageKind.NewObject),
            "ldfld" or "ldsfld" => nameof(UsageKind.FieldRead),
            "stfld" or "stsfld" => nameof(UsageKind.FieldWrite),
            _ => null
        };
    }

    private CalleeReference CreateCalleeReference(MetadataReader metadata, IlInstructionInfo instruction, string kind)
    {
        var target = instruction.OperandToken.HasValue
            ? ResolveCalleeTarget(metadata, instruction.OperandToken.Value)
            : null;

        var symbol = target?.Symbol
            ?? instruction.OperandSummary
            ?? instruction.OperandTokenHex
            ?? instruction.Operand?.ToString()
            ?? "unknown";

        return new CalleeReference
        {
            TargetMemberId = target?.MemberId,
            CandidateMemberId = target?.CandidateMemberId,
            ReferencedAssembly = target?.ReferencedAssembly,
            Symbol = symbol,
            DeclaringType = target?.DeclaringType,
            Kind = kind,
            Opcode = instruction.OpCode,
            Offset = instruction.Offset,
            Resolved = target?.MemberId != null,
            Resolution = target?.Resolution ?? "unresolved",
            OperandToken = instruction.OperandToken,
            OperandTokenHex = instruction.OperandTokenHex
        };
    }

    private CalleeTarget? ResolveCalleeTarget(MetadataReader metadata, int token)
    {
        try
        {
            var handle = MetadataTokens.EntityHandle(token);
            return handle.Kind switch
            {
                HandleKind.MethodDefinition or HandleKind.FieldDefinition => ResolveLocalTarget(handle, metadata, token),
                HandleKind.MemberReference or HandleKind.MethodSpecification => ResolveReferenceTarget(metadata, handle),
                _ => new CalleeTarget(null, $"0x{token:X8}", null, "unresolved")
            };
        }
        catch
        {
            return new CalleeTarget(null, $"0x{token:X8}", null, "unresolved");
        }
    }

    private CalleeTarget ResolveLocalTarget(EntityHandle handle, MetadataReader metadata, int token)
    {
        var entity = ResolveEntity(handle);
        if (entity != null)
        {
            var declaringType = entity is IMember member
                ? member.DeclaringType?.FullName
                : (entity as ITypeDefinition)?.FullName;
            return new CalleeTarget(
                _memberResolver.GenerateMemberId(entity),
                entity.FullName,
                declaringType,
                "assembly");
        }

        return handle.Kind switch
        {
            HandleKind.MethodDefinition => ResolveMethodDefinitionTarget(metadata, (MethodDefinitionHandle)handle, token),
            HandleKind.FieldDefinition => ResolveFieldDefinitionTarget(metadata, (FieldDefinitionHandle)handle, token),
            _ => new CalleeTarget(null, $"0x{token:X8}", null, "unresolved")
        };
    }

    private CalleeTarget ResolveMethodDefinitionTarget(MetadataReader metadata, MethodDefinitionHandle handle, int token)
    {
        var methodDefinition = metadata.GetMethodDefinition(handle);
        var declaringType = GetFullTypeName(metadata, methodDefinition.GetDeclaringType());
        var name = metadata.GetString(methodDefinition.Name);
        var symbol = declaringType == null ? name : $"{declaringType}.{name}";
        return new CalleeTarget(null, symbol, declaringType, "unresolved");
    }

    private CalleeTarget ResolveFieldDefinitionTarget(MetadataReader metadata, FieldDefinitionHandle handle, int token)
    {
        var fieldDefinition = metadata.GetFieldDefinition(handle);
        var declaringType = GetFullTypeName(metadata, fieldDefinition.GetDeclaringType());
        var name = metadata.GetString(fieldDefinition.Name);
        var symbol = declaringType == null ? name : $"{declaringType}.{name}";
        return new CalleeTarget(null, symbol, declaringType, "unresolved");
    }

    private CalleeTarget ResolveReferenceTarget(MetadataReader metadata, EntityHandle handle)
    {
        var entity = ResolveEntity(handle);
        if (entity is IMember member)
            entity = member.MemberDefinition;
        if (entity != null && !entity.MetadataToken.IsNil)
        {
            var id = _memberResolver.GenerateMemberId(entity);
            var local = entity.ParentModule == _contextManager.GetCompilation().MainModule;
            return new CalleeTarget(local ? id : null, entity.FullName,
                entity.DeclaringType?.FullName, local ? "assembly" : "external",
                local ? null : id, local ? null : entity.ParentModule?.FullAssemblyName);
        }
        if (handle.Kind == HandleKind.MethodSpecification)
            handle = metadata.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        if (handle.Kind != HandleKind.MemberReference)
            return new CalleeTarget(null, $"0x{MetadataTokens.GetToken(handle):X8}", null, "unresolved");
        var reference = metadata.GetMemberReference((MemberReferenceHandle)handle);
        var declaringType = GetFullTypeName(metadata, reference.Parent);
        var name = metadata.GetString(reference.Name);
        return new CalleeTarget(null, declaringType == null ? name : $"{declaringType}.{name}", declaringType, "external",
            ReferencedAssembly: GetReferencedAssembly(metadata, reference.Parent));
    }

    private static string? GetReferencedAssembly(MetadataReader metadata, EntityHandle handle)
    {
        if (handle.Kind == HandleKind.TypeReference)
            return GetReferencedAssembly(metadata, metadata.GetTypeReference((TypeReferenceHandle)handle).ResolutionScope);
        if (handle.Kind == HandleKind.AssemblyReference)
        {
            var reference = metadata.GetAssemblyReference((AssemblyReferenceHandle)handle);
            return metadata.GetString(reference.Name) + ", Version=" + reference.Version;
        }
        return null;
    }

    private IEntity? ResolveEntity(EntityHandle handle)
    {
        try
        {
            if (_contextManager.GetCompilation().MainModule is ICSharpCode.Decompiler.TypeSystem.MetadataModule module)
                return module.ResolveEntity(handle);
        }
        catch
        {
            return null;
        }

        return null;
    }

    private string? GetFullTypeName(MetadataReader metadata, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                var td = metadata.GetTypeDefinition((TypeDefinitionHandle)handle);
                var ns = metadata.GetString(td.Namespace);
                var name = metadata.GetString(td.Name);
                if (!td.GetDeclaringType().IsNil)
                    return GetFullTypeName(metadata, td.GetDeclaringType()) + "." + name;
                return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            case HandleKind.TypeReference:
                var tr = metadata.GetTypeReference((TypeReferenceHandle)handle);
                var ns2 = metadata.GetString(tr.Namespace);
                var name2 = metadata.GetString(tr.Name);
                if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                    return GetFullTypeName(metadata, tr.ResolutionScope) + "." + name2;
                return string.IsNullOrEmpty(ns2) ? name2 : $"{ns2}.{name2}";
            case HandleKind.MethodDefinition:
                var methodDefinition = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
                return GetFullTypeName(metadata, methodDefinition.GetDeclaringType());
            case HandleKind.MemberReference:
                var memberReference = metadata.GetMemberReference((MemberReferenceHandle)handle);
                return GetFullTypeName(metadata, memberReference.Parent);
            default:
                return null;
        }
    }

    private bool MatchesStringQuery(string text, string query, bool regex)
    {
        if (string.IsNullOrEmpty(query))
            return true;

        if (regex)
        {
            try
            {
                return System.Text.RegularExpressions.Regex.IsMatch(text, query,
                      System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                      TimeSpan.FromSeconds(1));
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateRegex(string query, bool regex)
    {
        if (!regex || string.IsNullOrEmpty(query))
            return;

        try
        {
            _ = new System.Text.RegularExpressions.Regex(
                query,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid regex pattern '{query}': {ex.Message}", nameof(query), ex);
        }
    }

    internal static AnalysisPage<T> Page<T>(IReadOnlyList<T> items, int limit, string? cursor)
    {
        var normalizedLimit = limit <= 0 ? 100 : Math.Min(limit, 100);
        var startIndex = ToolValidation.ParseCursor(cursor);

        var pageItems = items.Skip(startIndex).Take(normalizedLimit).ToList();
        var hasMore = startIndex + normalizedLimit < items.Count;
        return new AnalysisPage<T>(
            pageItems,
            hasMore,
            hasMore ? (startIndex + normalizedLimit).ToString() : null,
            items.Count);
    }
}

public sealed record AnalysisPage<T>(List<T> Items, bool HasMore, string? NextCursor, int TotalEstimate)
{
    public static AnalysisPage<T> Empty()
    {
        return new AnalysisPage<T>(new List<T>(), false, null, 0);
    }
}

/// <summary>
/// Represents a usage of a member
/// </summary>
public record UsageReference
{
    public required string InMember { get; init; }
    public required string InType { get; init; }
    public required UsageKind Kind { get; init; }
    public int? Offset { get; init; }
    public string? MemberName { get; init; }
    public int? Line { get; init; }
    public string? Snippet { get; init; }
}

/// <summary>
/// Represents a direct callee referenced by a method body.
/// </summary>
public record CalleeReference
{
    public string? TargetMemberId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? CandidateMemberId { get; init; }
    public string? ReferencedAssembly { get; init; }
    public required string Symbol { get; init; }
    public string? DeclaringType { get; init; }
    public required string Kind { get; init; }
    public required string Opcode { get; init; }
    public required int Offset { get; init; }
    public required bool Resolved { get; init; }
    public required string Resolution { get; init; }
    public int? OperandToken { get; init; }
    public string? OperandTokenHex { get; init; }

    // Compatibility aliases for older callers that consumed find_callees as UsageReference-shaped output.
    public string InMember => TargetMemberId ?? Symbol;
    public string? InType => DeclaringType;
}

internal sealed record CalleeTarget(
    string? MemberId,
    string Symbol,
    string? DeclaringType,
    string Resolution,
    string? CandidateMemberId = null,
    string? ReferencedAssembly = null);

/// <summary>
/// Types of member usage
/// </summary>
public enum UsageKind
{
    Call,
    FieldRead,
    FieldWrite,
    PropertyRead,
    PropertyWrite,
    NewObject,
    TypeReference
}

/// <summary>
/// Represents a string literal reference
/// </summary>
public record StringLiteralReference(string Value, string ContainingMember, string ContainingType, int? Line);

/// <summary>
/// Usage analyzer cache statistics
/// </summary>
public record UsageAnalyzerCacheStats(int CachedUsageQueries, int CachedStringLiteralQueries, int TotalUsageResults,
      int TotalStringLiteralResults, int ReferenceIndexBuilds = 0, int LiteralIndexBuilds = 0, long EstimatedBytes = 0);
