using ICSharpCode.Decompiler.TypeSystem;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System;
using ICSharpCode.Decompiler.Documentation;

namespace DecompilerServer.Services;

/// <summary>
/// Resolves member IDs to IEntity objects and handles member ID normalization.
/// Supports various member ID formats and provides consistent resolution with caching.
/// </summary>
public class MemberResolver
{
    private readonly AssemblyContextManager _contextManager;
    private readonly BoundedCache<string, IEntity?> _resolutionCache = new(4096, 2 * 1024 * 1024, _ => 256);
    private readonly BoundedCache<string, string> _signatureCache = new(100_000, 16 * 1024 * 1024, value => 128 + value.Length * 2L);
    private readonly object _cacheLock = new();
    private long _cacheVersion = -1;
    private readonly ConcurrentDictionary<string, string> _dependencyPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ICSharpCode.Decompiler.Metadata.MetadataFile, string> _moduleMvids = new();

    public MemberResolver(AssemblyContextManager contextManager)
    {
        _contextManager = contextManager;
    }

    /// <summary>
    /// Resolve a member ID to an IEntity (type, method, field, property, event) with caching
    /// </summary>
    public IEntity? ResolveMember(string memberId)
    {
        EnsureCacheCurrent();

        if (string.IsNullOrWhiteSpace(memberId))
            return null;

        if (IsZeroTokenMemberId(memberId))
            throw new ToolErrorException("invalid_member_id", "A zero metadata token does not identify a real member.", new { input = memberId });

        if (TryGetMvid(memberId, out var mvid) && !string.Equals(mvid, _contextManager.Mvid, StringComparison.OrdinalIgnoreCase))
            throw CreateContextError(memberId, mvid);

        // Check cache first
        if (_resolutionCache.TryGetValue(memberId, out var cached))
            return cached;

        var compilation = _contextManager.GetCompilation();

        // Try fast path with indexed members first
        var entity = _contextManager.FindMemberById(memberId) ??
                     ResolveMemberByHumanQualifiedName(memberId, compilation) ??
                     ResolveMemberByTokenId(memberId, compilation) ??
                     ResolveMemberByMetadataToken(memberId, compilation);

        if (entity?.MetadataToken.IsNil == true)
            entity = null;

        // Cache the result (including null results to avoid repeated failed lookups)
        _resolutionCache.TryAdd(memberId, entity);

        return entity;
    }

    /// <summary>
    /// Resolve a member ID specifically to a type
    /// </summary>
    public IType? ResolveType(string typeId)
    {
        var entity = ResolveMember(typeId);
        return entity as IType ?? (entity as IMember)?.DeclaringType;
    }

    /// <summary>
    /// Resolve a member ID specifically to a method
    /// </summary>
    public IMethod? ResolveMethod(string methodId)
    {
        return ResolveMember(methodId) as IMethod;
    }

    /// <summary>
    /// Resolve a member ID specifically to a field
    /// </summary>
    public IField? ResolveField(string fieldId)
    {
        return ResolveMember(fieldId) as IField;
    }

    /// <summary>
    /// Resolve a member ID specifically to a property
    /// </summary>
    public IProperty? ResolveProperty(string propertyId)
    {
        return ResolveMember(propertyId) as IProperty;
    }

    /// <summary>
    /// Normalize a member ID to a consistent format
    /// </summary>
    public string NormalizeMemberId(string memberId)
    {
        var entity = ResolveMember(memberId);
        if (entity == null)
            return memberId; // Return original if can't resolve

        return GenerateMemberId(entity);
    }

    /// <summary>
    /// Generate a consistent member ID from an IEntity
    /// </summary>
    public string GenerateMemberId(IEntity entity)
    {
        if (entity.MetadataToken.IsNil)
            throw new ToolErrorException("invalid_member_id", "Synthetic members without metadata tokens cannot be addressed.");

        var currentMvid = _contextManager.Mvid;
        var metadataFile = entity.ParentModule?.MetadataFile;
        string mvid;
        if (metadataFile == null)
        {
            mvid = currentMvid ?? new string('0', 32);
        }
        else if (entity.ParentModule == _contextManager.GetCompilation().MainModule && currentMvid != null)
        {
            mvid = currentMvid;
        }
        else
        {
            mvid = _moduleMvids.GetOrAdd(metadataFile, static file =>
                file.Metadata.GetGuid(file.Metadata.GetModuleDefinition().Mvid).ToString("N"));
            if (!string.Equals(mvid, currentMvid, StringComparison.OrdinalIgnoreCase) && metadataFile.FileName is { } path)
                _dependencyPaths.TryAdd(mvid, path);
        }

        var token = MetadataTokens.GetToken(entity.MetadataToken);
        var kind = entity switch
        {
            ITypeDefinition => 'T',
            IMethod => 'M',
            IField => 'F',
            IProperty => 'P',
            IEvent => 'E',
            _ => 'T'
        };

        return $"{mvid}:{token:X8}:{kind}";
    }

    internal static bool TryGetMvid(string input, out string mvid)
    {
        if (IsCanonicalMemberId(input))
        {
            mvid = input[..32];
            return true;
        }

        mvid = string.Empty;
        return false;
    }

    private static bool IsCanonicalMemberId(string input)
    {
        if (input.Length != 43 || input[32] != ':' || input[41] != ':')
            return false;

        var kind = input[42];
        if (kind is not ('T' or 'M' or 'P' or 'F' or 'E'))
            return false;

        for (var i = 0; i < 32; i++)
            if (!Uri.IsHexDigit(input[i]))
                return false;

        for (var i = 33; i < 41; i++)
            if (!Uri.IsHexDigit(input[i]))
                return false;

        return true;
    }

    private static bool IsZeroTokenMemberId(string input)
    {
        return IsCanonicalMemberId(input) && input.AsSpan(33, 8).SequenceEqual("00000000");
    }

    internal string? GetDependencyPath(string mvid) => _dependencyPaths.GetValueOrDefault(mvid);

    internal ToolErrorException CreateContextError(string memberId, string mvid, string code = "context_not_loaded")
    {
        var path = GetDependencyPath(mvid);
        return new ToolErrorException(code, "The member belongs to a different assembly context.",
            new { memberId, mvid, assemblyPath = path },
            path == null ? [new ToolErrorHint("list_contexts", new { includeRegistered = true }, "Activate the owning assembly alias, then retry with its contextAlias.")]
                : [new ToolErrorHint("load_assembly", new { assemblyPath = path, makeCurrent = false, contextAlias = "dependency-" + mvid[..8] }, "Load the defining assembly, then retry the canonical memberId.")]);
    }

    internal void EnsureOwnedEntity(IEntity entity)
    {
        if (entity.MetadataToken.IsNil)
            throw new ToolErrorException("invalid_member_id", "Synthetic members without metadata tokens cannot be addressed.");

        if (entity.ParentModule == _contextManager.GetCompilation().MainModule)
            return;

        var id = GenerateMemberId(entity);
        if (TryGetMvid(id, out var mvid) && !string.Equals(mvid, _contextManager.Mvid, StringComparison.OrdinalIgnoreCase))
            throw CreateContextError(id, mvid, "member_context_mismatch");
    }

    /// <summary>
    /// Get a human-readable signature for a member
    /// </summary>
    public string GetMemberSignature(IEntity entity)
    {
        return _signatureCache.GetOrAdd(GenerateMemberId(entity), _ => entity switch
        {
            IMethod method => FormatMethodSignature(method),
            IProperty property => FormatPropertySignature(property),
            IField field => FormatFieldSignature(field),
            IEvent evt => FormatEventSignature(evt),
            IType type => FormatTypeSignature(type),
            _ => entity.Name
        });
    }

    /// <summary>
    /// Check if a member ID is valid format
    /// </summary>
    public bool IsValidMemberId(string memberId)
    {
        if (string.IsNullOrWhiteSpace(memberId))
            return false;

        return Regex.IsMatch(memberId,
            @"^([0-9A-Fa-f]{32}:[0-9A-Fa-f]{8}:[TMFPE]|[TMFPE]:.*|0x[0-9A-Fa-f]+|\d+)$");
    }

    /// <summary>
    /// Clear the resolution cache
    /// </summary>
    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _resolutionCache.Clear();
            _signatureCache.Clear();
            _moduleMvids.Clear();
            _cacheVersion = _contextManager.ContextVersion;
        }
    }

    /// <summary>
    /// Get cache statistics
    /// </summary>
    public ResolverCacheStats GetCacheStats()
    {
        EnsureCacheCurrent();

        return new ResolverCacheStats(
            _resolutionCache.Count,
            _resolutionCache.Values.Count(value => value != null),
            _resolutionCache.Values.Count(value => value == null), _resolutionCache.Bytes + _signatureCache.Bytes);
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

            _resolutionCache.Clear();
            _signatureCache.Clear();
            _moduleMvids.Clear();
            _cacheVersion = version;
        }
    }

    private IEntity? ResolveMemberByTokenId(string memberId, ICompilation compilation)
    {
        // Handle hex tokens like "0x06000123"
        if (!memberId.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!int.TryParse(memberId.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out var token))
            return null;

        return ResolveMemberByToken(token, compilation);
    }

    private IEntity? ResolveMemberByHumanQualifiedName(string input, ICompilation compilation)
    {
        var value = input.Trim();
        char? kind = null;
        if (value.Length > 2 && value[1] == ':' && "TMFPE".Contains(value[0]))
        {
            kind = value[0];
            value = value[2..];
        }
        if (kind == 'T')
            return FindTypeDefinition(value, compilation);

        // ILSpy handles exact XML documentation signatures, including generic parameters and byrefs.
        if (kind == 'M' && value.Contains('('))
        {
            try
            {
                var exact = IdStringProvider.FindEntity(input, new SimpleTypeResolveContext(compilation.MainModule));
                if (exact != null)
                    return exact;
            }
            catch (ReflectionNameParseException) { }
        }
        string? parameters = null;
        var paren = value.IndexOf('(');
        if (paren >= 0)
        {
            if (!value.EndsWith(')'))
                return null;
            parameters = value[(paren + 1)..^1];
            value = value[..paren];
        }
        if (string.IsNullOrWhiteSpace(value))
            return null;

        if (value.Contains(':', StringComparison.Ordinal))
        {
            var parts = value.Split(':', 2);
            if (parts.Length == 2)
            {
                var member = ResolveMemberByTypeAndName(parts[0].Trim(), parts[1].Trim(), compilation, parameters, kind);
                if (member != null)
                    return member;
            }
        }

        for (var index = value.LastIndexOf('.'); index > 0; index = value.LastIndexOf('.', index - 1))
        {
            if (index >= value.Length - 1)
                continue;

            var member = ResolveMemberByTypeAndName(value[..index].Trim(), value[(index + 1)..].Trim(), compilation, parameters, kind);
            if (member != null)
                return member;
        }

        return kind == null && parameters == null ? FindTypeDefinition(value, compilation) : null;
    }

    private IEntity? ResolveMemberByTypeAndName(string typeName, string memberName, ICompilation compilation, string? parameters = null, char? kind = null)
    {
        var type = FindTypeDefinition(typeName, compilation);
        if (type == null)
            return null;

        var requested = memberName.Replace("#ctor", ".ctor");
        var matches = TypeSurfaceComparer.GetAddressableMembers(type)
            .Where(member => string.Equals(member.Name, requested, StringComparison.OrdinalIgnoreCase))
            .Where(member => kind == null || GetKind(member) == kind)
            .Where(member => parameters == null || member is IMethod method && ParametersMatch(method, parameters))
            .Cast<IEntity>().ToArray();
        if (matches.Length > 1)
        {
            var exactCase = matches.Where(member => string.Equals(member.Name, requested, StringComparison.Ordinal)).ToArray();
            if (exactCase.Length == 1)
                return exactCase[0];

            var candidates = matches.Select(member => SymbolResolutionDiagnostics.CreateMemberSummary((IMember)member, this)).ToArray();
            var hints = candidates.Take(3)
                .Select(c => new ToolErrorHint("get_decompiled_source", new { memberId = c.MemberId }, $"Use canonical memberId for {c.Signature}"))
                .ToArray();
            throw new ToolErrorException("ambiguous_member", "Specify the parameter types or use a canonical memberId.",
                new AmbiguousMemberDetails(typeName + "." + memberName, candidates), hints);
        }
        return matches.SingleOrDefault();
    }

    private static char GetKind(IMember member) => member switch { IMethod => 'M', IProperty => 'P', IField => 'F', IEvent => 'E', _ => '?' };

    private static bool ParametersMatch(IMethod method, string requested)
    {
        var id = IdStringProvider.GetIdString(method);
        var start = id.IndexOf('(');
        var actual = start < 0 ? "" : id[(start + 1)..^1];
        // Normalize C# primitive spellings without weakening namespace or overload identity.
        foreach (var (alias, full) in new[] { ("string", "System.String"), ("int", "System.Int32"), ("bool", "System.Boolean"), ("long", "System.Int64"), ("double", "System.Double"), ("float", "System.Single"), ("object", "System.Object"), ("byte", "System.Byte"), ("char", "System.Char"), ("short", "System.Int16"), ("decimal", "System.Decimal"), ("uint", "System.UInt32"), ("ulong", "System.UInt64"), ("ushort", "System.UInt16"), ("sbyte", "System.SByte") })
            requested = Regex.Replace(requested, $@"(?<![\w.]){alias}(?!\w)", full);
        return string.Equals(actual, requested.Replace(" ", ""), StringComparison.Ordinal);
    }

    private ITypeDefinition? FindTypeDefinition(string typeName, ICompilation compilation)
    {
        var direct = _contextManager.FindTypeByName(typeName);
        if (direct != null)
            return direct;

        var type = compilation.FindType(new ICSharpCode.Decompiler.TypeSystem.FullTypeName(typeName)).GetDefinition();
        if (type != null)
            return type;

        return _contextManager.GetAllTypes().FirstOrDefault(candidate =>
            string.Equals(candidate.FullName, typeName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.ReflectionName, typeName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.Name, typeName, StringComparison.OrdinalIgnoreCase)
            || candidate.FullName.EndsWith("." + typeName, StringComparison.OrdinalIgnoreCase)
            || candidate.ReflectionName.EndsWith("+" + typeName, StringComparison.OrdinalIgnoreCase));
    }

    private IEntity? ResolveMemberByMetadataToken(string memberId, ICompilation compilation)
    {
        // Handle decimal tokens
        if (!int.TryParse(memberId, out var token))
            return null;

        return ResolveMemberByToken(token, compilation);
    }

    private IEntity? ResolveMemberByToken(int token, ICompilation compilation)
    {
        try
        {
            var peFile = _contextManager.GetPEFile();
            _ = peFile.Metadata; // ensure metadata is loaded

            if (compilation.MainModule is not ICSharpCode.Decompiler.TypeSystem.MetadataModule module)
                return null;

            var handle = MetadataTokens.EntityHandle(token);
            return module.ResolveEntity(handle);
        }
        catch
        {
            return null;
        }
    }

    private string FormatMethodSignature(IMethod method)
    {
        var builder = CreateSignatureBuilder();
        var parameters = string.Join(", ", method.Parameters.Select(p => builder.ConvertParameter(p).ToString()));
        var typeParameters = method.TypeParameters.Count == 0 ? "" : "<" + string.Join(", ", method.TypeParameters.Select(p => p.Name)) + ">";
        return $"{FormatType(method.ReturnType)} {method.Name}{typeParameters}({parameters})";
    }

    private string FormatPropertySignature(IProperty property)
    {
        return $"{FormatType(property.ReturnType)} {property.Name}";
    }

    private string FormatFieldSignature(IField field)
    {
        return $"{FormatType(field.ReturnType)} {field.Name}";
    }

    private string FormatEventSignature(IEvent evt)
    {
        return $"event {FormatType(evt.ReturnType)} {evt.Name}";
    }

    internal static string FormatFastSignature(IMember member)
    {
        var sb = new System.Text.StringBuilder(64);
        if (member is IEvent)
            sb.Append("event ");
        AppendFastType(member.ReturnType, sb);
        sb.Append(' ').Append(member.Name);
        if (member is IMethod method)
        {
            if (method.TypeParameters.Count > 0)
            {
                sb.Append('<');
                for (var i = 0; i < method.TypeParameters.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(method.TypeParameters[i].Name);
                }
                sb.Append('>');
            }
            sb.Append('(');
            for (var i = 0; i < method.Parameters.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                var p = method.Parameters[i];
                if (p.IsParams)
                    sb.Append("params ");
                switch (p.ReferenceKind)
                {
                    case ReferenceKind.Ref:
                        sb.Append("ref ");
                        break;
                    case ReferenceKind.Out:
                        sb.Append("out ");
                        break;
                    case ReferenceKind.In:
                        sb.Append("in ");
                        break;
                    case ReferenceKind.RefReadOnly:
                        sb.Append("ref readonly ");
                        break;
                }
                AppendFastType(p.Type, sb);
                if (!string.IsNullOrEmpty(p.Name))
                    sb.Append(' ').Append(p.Name);
            }
            sb.Append(')');
        }
        return sb.ToString();
    }

    private static void AppendFastType(IType type, System.Text.StringBuilder sb, int depth = 0)
    {
        if (depth > 8)
        {
            sb.Append(type.Name);
            return;
        }

        switch (type)
        {
            case ByReferenceType byRef:
                AppendFastType(byRef.ElementType, sb, depth + 1);
                return;
            case ArrayType arrayType:
                AppendFastType(arrayType.ElementType, sb, depth + 1);
                sb.Append('[');
                if (arrayType.Dimensions > 1)
                    sb.Append(',', arrayType.Dimensions - 1);
                sb.Append(']');
                return;
            case PointerType pointerType:
                AppendFastType(pointerType.ElementType, sb, depth + 1);
                sb.Append('*');
                return;
            case TupleType tupleType:
                sb.Append('(');
                for (var i = 0; i < tupleType.ElementTypes.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendFastType(tupleType.ElementTypes[i], sb, depth + 1);
                    if (!tupleType.ElementNames.IsDefault && i < tupleType.ElementNames.Length && !string.IsNullOrEmpty(tupleType.ElementNames[i]))
                        sb.Append(' ').Append(tupleType.ElementNames[i]);
                }
                sb.Append(')');
                return;
            case ParameterizedType paramType:
                if (paramType.GenericType.IsKnownType(KnownTypeCode.NullableOfT) && paramType.TypeArguments.Count == 1)
                {
                    AppendFastType(paramType.TypeArguments[0], sb, depth + 1);
                    sb.Append('?');
                    return;
                }
                sb.Append(paramType.Name).Append('<');
                for (var i = 0; i < paramType.TypeArguments.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    AppendFastType(paramType.TypeArguments[i], sb, depth + 1);
                }
                sb.Append('>');
                return;
            default:
                sb.Append(type.Name);
                return;
        }
    }

    internal static string FormatType(IType type) => CreateSignatureBuilder().ConvertType(type).ToString();

    private static ICSharpCode.Decompiler.CSharp.Syntax.TypeSystemAstBuilder CreateSignatureBuilder() => new()
    {
        AlwaysUseShortTypeNames = true,
        UseKeywordsForBuiltinTypes = false,
        ShowAttributes = false,
        ShowConstantValues = false
    };

    private string FormatTypeSignature(IType type)
    {
        return type.FullName;
    }
}

/// <summary>
/// Resolver cache statistics
/// </summary>
public record ResolverCacheStats(int CachedResolutions, int SuccessfulResolutions, int FailedResolutions, long EstimatedBytes = 0);

internal sealed record AmbiguousMemberDetails(string Input, MemberSummary[] Candidates);
