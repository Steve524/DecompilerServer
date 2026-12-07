using ICSharpCode.Decompiler.TypeSystem;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;

namespace DecompilerServer.Services;

/// <summary>
/// Base class for search services providing common pagination and filtering functionality.
/// Supports cursor-based pagination, various search modes, and result caching.
/// </summary>
public abstract class SearchServiceBase
{
    protected readonly AssemblyContextManager _contextManager;
    protected readonly MemberResolver _memberResolver;
    private readonly BoundedCache<string, SearchResult<MemberSummary>> _searchCache = new(256, 8 * 1024 * 1024, result => 256 + result.Items.Sum(item => 256L + item.Signature.Length * 2));
    private readonly BoundedCache<string, SymbolIndexEntry[]> _symbolIndex = new(1, 64 * 1024 * 1024,
        entries => entries.Sum(e => 64L + (e.Name.Length + e.FullName.Length) * 2L));
    private int _symbolIndexBuilds;
    private readonly object _cacheLock = new();
    private long _cacheVersion = -1;

    protected SearchServiceBase(AssemblyContextManager contextManager, MemberResolver memberResolver)
    {
        _contextManager = contextManager;
        _memberResolver = memberResolver;
    }

    /// <summary>
    /// Search types with filters and pagination (cached)
    /// </summary>
    public SearchResult<MemberSummary> SearchTypes(
        string query,
        bool regex = false,
        string? namespaceFilter = null,
        bool includeNested = true,
        int limit = 50,
        string? cursor = null,
        bool includeCompilerGenerated = false)
    {
        EnsureCacheCurrent();
        var compiledRegex = ValidateAndCompileRegex(query, regex);

        // Create cache key from search parameters
        var cacheKey = $"types:{query}:{regex}:{namespaceFilter}:{includeNested}:{limit}:{cursor}:{includeCompilerGenerated}";

        // Check cache first
        if (_searchCache.TryGetValue(cacheKey, out var cachedResult))
            return cachedResult;

        var compilation = _contextManager.GetCompilation();
        var allTypes = _contextManager.GetAllTypes();

        // Apply filters using optimized indexes when possible
        var filteredTypes = FilterTypes(allTypes, query, compiledRegex, namespaceFilter, includeNested)
            .Where(type => includeCompilerGenerated || !TypeSurfaceComparer.IsCompilerGenerated(type));

        // Apply pagination
        var results = ApplyPagination(filteredTypes, limit, cursor, type => CreateTypeSummary(type));

        // Cache the result
        _searchCache.TryAdd(cacheKey, results);

        return results;
    }

    private IEnumerable<ITypeDefinition> FilterTypes(
        IEnumerable<ITypeDefinition> types,
        string query,
        Regex? compiledRegex,
        string? namespaceFilter,
        bool includeNested)
    {
        // Use optimized namespace filtering when possible
        if (!string.IsNullOrEmpty(namespaceFilter))
        {
            types = _contextManager.GetTypesInNamespace(namespaceFilter);
        }

        return types.Where(type =>
        {
            // Nested type filter
            if (!includeNested && type.DeclaringType != null)
                return false;

            // Name filter
            return MatchesQuery(type.Name, query, compiledRegex)
                || MatchesQuery(type.FullName, query, compiledRegex)
                || MatchesQuery(type.ReflectionName, query, compiledRegex);
        });
    }

    /// <summary>
    /// Search members with rich filtering (cached)
    /// </summary>
    public SearchResult<MemberSummary> SearchMembers(
        string query,
        bool regex = false,
        string? namespaceFilter = null,
        string? declaringTypeFilter = null,
        string? attributeFilter = null,
        string? returnTypeFilter = null,
        string[]? paramTypeFilters = null,
        string? kind = null,
        string? accessibility = null,
        bool? isStatic = null,
        bool? isAbstract = null,
        bool? isVirtual = null,
        int? genericArity = null,
        int limit = 50,
        string? cursor = null,
        bool includeCompilerGenerated = false)
    {
        EnsureCacheCurrent();
        var compiledRegex = ValidateAndCompileRegex(query, regex);

        // Create cache key from search parameters
        var paramTypesKey = paramTypeFilters != null ? string.Join(",", paramTypeFilters) : "";
        var cacheKey = $"members:{query}:{regex}:{namespaceFilter}:{declaringTypeFilter}:{attributeFilter}:{returnTypeFilter}:{paramTypesKey}:{kind}:{accessibility}:{isStatic}:{isAbstract}:{isVirtual}:{genericArity}:{limit}:{cursor}:{includeCompilerGenerated}";

        // Check cache first
        if (_searchCache.TryGetValue(cacheKey, out var cachedResult))
            return cachedResult;

        // Filter types before enumerating members (preserves generic arity siblings and case-insensitivity).
        IEnumerable<ITypeDefinition> types = !string.IsNullOrEmpty(namespaceFilter)
            ? _contextManager.GetTypesInNamespace(namespaceFilter)
            : _contextManager.GetAllTypes();

        if (!string.IsNullOrEmpty(declaringTypeFilter))
            types = types.Where(t => MatchesDeclaringTypeDefinition(t, declaringTypeFilter));

        if (!includeCompilerGenerated)
            types = types.Where(t => !TypeSurfaceComparer.IsCompilerGenerated(t));

        var members = types.SelectMany(type => GetAllMembers(type))
            .Where(member => includeCompilerGenerated || !TypeSurfaceComparer.IsCompilerGenerated(member));

        // Apply filters
        var filteredMembers = FilterMembers(members, query, compiledRegex, attributeFilter,
            returnTypeFilter, paramTypeFilters, kind, accessibility, isStatic, isAbstract, isVirtual, genericArity);

        var results = ApplyPagination(filteredMembers, limit, cursor, member => CreateMemberSummary(member));

        // Cache the result
        _searchCache.TryAdd(cacheKey, results);

        return results;
    }

    private IEnumerable<IMember> FilterMembers(
        IEnumerable<IMember> members,
        string query,
        Regex? compiledRegex,
        string? attributeFilter,
        string? returnTypeFilter,
        string[]? paramTypeFilters,
        string? kind,
        string? accessibility,
        bool? isStatic,
        bool? isAbstract,
        bool? isVirtual,
        int? genericArity)
    {
        return members.Where(member =>
        {
            // Kind filter
            if (!string.IsNullOrEmpty(kind) && !MatchesKind(member, kind))
                return false;

            // Accessibility filter
            if (!string.IsNullOrEmpty(accessibility) && !MatchesAccessibility(member, accessibility))
                return false;

            // Static filter
            if (isStatic.HasValue && member.IsStatic != isStatic.Value)
                return false;

            // Abstract filter
            if (isAbstract.HasValue && member.IsAbstract != isAbstract.Value)
                return false;

            // Virtual filter
            if (isVirtual.HasValue && member.IsVirtual != isVirtual.Value)
                return false;

            // Generic arity filter
            if (genericArity.HasValue && !MatchesGenericArity(member, genericArity.Value))
                return false;

            // Return type filter
            if (!string.IsNullOrEmpty(returnTypeFilter) && !MatchesReturnType(member, returnTypeFilter))
                return false;

            // Parameter type filters
            if (paramTypeFilters != null && !MatchesParameterTypes(member, paramTypeFilters))
                return false;

            // Attribute filter
            if (!string.IsNullOrEmpty(attributeFilter) && !HasAttribute(member, attributeFilter))
                return false;

            // Name filter
            return MatchesMemberQuery(member, query, compiledRegex);
        });
    }

    /// <summary>
    /// Clear the search cache
    /// </summary>
    public void ClearSearchCache()
    {
        lock (_cacheLock)
        {
            _searchCache.Clear();
            _symbolIndex.Clear();
            _symbolIndexBuilds = 0;
            _cacheVersion = _contextManager.ContextVersion;
        }
    }

    /// <summary>
    /// Get search cache statistics
    /// </summary>
    public SearchCacheStats GetSearchCacheStats()
    {
        EnsureCacheCurrent();

        return new SearchCacheStats(
            _searchCache.Count,
            _searchCache.Values.Sum(r => r.Items.Count),
            _searchCache.Count > 0 ? _searchCache.Values.Average(r => r.Items.Count) : 0,
            _symbolIndexBuilds, _searchCache.Bytes + _symbolIndex.Bytes);
    }

    internal SymbolIndexEntry[] GetSymbolIndex()
    {
        EnsureCacheCurrent();
        return _symbolIndex.GetOrAdd("symbols", _ =>
        {
            Interlocked.Increment(ref _symbolIndexBuilds);
            var list = new List<SymbolIndexEntry>(4096);
            foreach (var type in _contextManager.GetAllTypes())
            {
                var typeGenerated = TypeSurfaceComparer.IsCompilerGenerated(type);
                var typeFullName = type.FullName;
                var typeNamespace = type.Namespace;
                list.Add(new SymbolIndexEntry(type, type.Name, typeFullName, type.DeclaringType?.FullName, typeNamespace, SymbolKind.TypeDefinition, typeGenerated));
                foreach (var member in TypeSurfaceComparer.GetAddressableMembers(type))
                {
                    var memberGenerated = typeGenerated || TypeSurfaceComparer.IsCompilerGenerated(member);
                    list.Add(new SymbolIndexEntry(member, member.Name, member.FullName, typeFullName, typeNamespace, member.SymbolKind, memberGenerated));
                }
            }
            return list.ToArray();
        });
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

            _searchCache.Clear();
            _symbolIndex.Clear();
            _symbolIndexBuilds = 0;
            _cacheVersion = version;
        }
    }

    /// <summary>
    /// Create pagination helper for large result sets
    /// </summary>
    protected SearchResult<T> ApplyPagination<TSource, T>(
        IEnumerable<TSource> source,
        int limit,
        string? cursor,
        Func<TSource, T> selector)
    {
        var items = source.ToList();
        var startIndex = ToolValidation.ParseCursor(cursor);

        var pageItems = items
            .Skip(startIndex)
            .Take(limit)
            .Select(selector)
            .ToList();

        var hasMore = startIndex + limit < items.Count;
        var nextCursor = hasMore ? (startIndex + limit).ToString() : null;

        return new SearchResult<T>(pageItems, hasMore, nextCursor, items.Count);
    }

    private static Regex? ValidateAndCompileRegex(string query, bool regex)
    {
        if (!regex || string.IsNullOrEmpty(query))
            return null;

        try
        {
            return new Regex(query, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid regex pattern '{query}': {ex.Message}", nameof(query), ex);
        }
    }

    private static bool MatchesQuery(string text, string query, Regex? compiledRegex)
    {
        if (string.IsNullOrEmpty(query))
            return true;

        if (compiledRegex != null)
        {
            try
            {
                return compiledRegex.IsMatch(text);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        return text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesDeclaringTypeDefinition(ITypeDefinition declaringType, string declaringTypeFilter)
    {
        return string.Equals(declaringType.Name, declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(declaringType.FullName, declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(declaringType.ReflectionName, declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || declaringType.FullName.EndsWith("." + declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || declaringType.ReflectionName.EndsWith("+" + declaringTypeFilter, StringComparison.OrdinalIgnoreCase);
    }

    protected bool MatchesDeclaringType(IMember member, string declaringTypeFilter)
    {
        var declaringType = member.DeclaringType;
        if (declaringType == null)
            return false;

        return string.Equals(declaringType.Name, declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(declaringType.FullName, declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(declaringType.ReflectionName, declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || declaringType.FullName.EndsWith("." + declaringTypeFilter, StringComparison.OrdinalIgnoreCase)
            || declaringType.ReflectionName.EndsWith("+" + declaringTypeFilter, StringComparison.OrdinalIgnoreCase);
    }

    protected IEnumerable<IMember> GetAllMembers(ITypeDefinition type)
    {
        return TypeSurfaceComparer.GetAddressableMembers(type);
    }

    protected bool MatchesKind(IMember member, string kind)
    {
        if (string.Equals(kind, "constructor", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "ctor", StringComparison.OrdinalIgnoreCase))
            return member is IMethod { IsConstructor: true };

        var memberKind = member switch
        {
            IMethod => "method",
            IField => "field",
            IProperty => "property",
            IEvent => "event",
            _ => "unknown"
        };

        return string.Equals(memberKind, kind, StringComparison.OrdinalIgnoreCase);
    }

    protected bool MatchesAccessibility(IMember member, string accessibility)
    {
        var memberAccessibility = member.Accessibility.ToString().ToLowerInvariant();
        return string.Equals(memberAccessibility, accessibility, StringComparison.OrdinalIgnoreCase);
    }

    protected bool MatchesReturnType(IMember member, string returnTypeFilter)
    {
        var returnType = member.ReturnType != null ? MemberResolver.FormatType(member.ReturnType) : "";
        return returnType.Contains(returnTypeFilter, StringComparison.OrdinalIgnoreCase);
    }

    protected bool MatchesParameterTypes(IMember member, string[] paramTypeFilters)
    {
        if (member is not IMethod method)
            return false;

        var paramTypes = method.Parameters.Select(p => MemberResolver.FormatType(p.Type)).ToArray();

        // Check if all filters match any parameter type
        return paramTypeFilters.All(filter =>
            paramTypes.Any(paramType => paramType.Contains(filter, StringComparison.OrdinalIgnoreCase)));
    }

    protected bool MatchesGenericArity(IMember member, int genericArity)
    {
        return member switch
        {
            IMethod method => method.TypeParameters.Count == genericArity,
            IType type => type.TypeParameters.Count == genericArity,
            _ => genericArity == 0
        };
    }

    protected bool HasAttribute(IMember member, string attributeFilter)
    {
        return member.GetAttributes().Any(attr =>
            attr.AttributeType.FullName.Contains(attributeFilter, StringComparison.OrdinalIgnoreCase));
    }

    private bool MatchesMemberQuery(IMember member, string query, Regex? compiledRegex)
    {
        if (string.IsNullOrEmpty(query))
            return true;

        if (MatchesQuery(member.Name, query, compiledRegex) || MatchesQuery(member.FullName, query, compiledRegex))
            return true;

        var declaringType = member.DeclaringType;
        if (declaringType != null && (query.Contains(':') || compiledRegex != null) && MatchesQuery($"{declaringType.FullName}:{member.Name}", query, compiledRegex))
            return true;

        var fastSignature = MemberResolver.FormatFastSignature(member);
        return MatchesQuery(fastSignature, query, compiledRegex);
    }

    protected MemberSummary CreateTypeSummary(ITypeDefinition type)
    {
        return new MemberSummary
        {
            MemberId = _memberResolver.GenerateMemberId(type),
            Name = type.Name,
            FullName = type.FullName,
            Kind = "Type",
            DeclaringType = type.DeclaringType?.FullName,
            Namespace = type.Namespace,
            Signature = _memberResolver.GetMemberSignature(type),
            Accessibility = type.Accessibility.ToString(),
            IsStatic = type.IsStatic,
            IsAbstract = type.IsAbstract
        };
    }

    protected MemberSummary CreateMemberSummary(IMember member)
    {
        return new MemberSummary
        {
            MemberId = _memberResolver.GenerateMemberId(member),
            Name = member.Name,
            FullName = member.FullName,
            Kind = GetMemberKind(member),
            DeclaringType = member.DeclaringType?.FullName,
            Namespace = member.DeclaringType?.Namespace,
            Signature = _memberResolver.GetMemberSignature(member),
            Accessibility = member.Accessibility.ToString(),
            IsStatic = member.IsStatic,
            IsAbstract = member.IsAbstract,
            IsVirtual = member.IsVirtual,
            IsOverride = member.IsOverride
        };
    }

    private string GetMemberKind(IMember member)
    {
        return member switch
        {
            IMethod method when method.IsConstructor => "Constructor",
            IMethod => "Method",
            IField => "Field",
            IProperty => "Property",
            IEvent => "Event",
            _ => "Unknown"
        };
    }
}

/// <summary>
/// Search cache statistics
/// </summary>
public record SearchCacheStats(int CachedSearches, int TotalResults, double AverageResultsPerSearch, int SymbolIndexBuilds = 0, long EstimatedBytes = 0);

internal sealed record SymbolIndexEntry(IEntity Entity, string Name, string FullName, string? DeclaringType, string? Namespace, SymbolKind Kind, bool IsGenerated);

/// <summary>
/// Search result with pagination support
/// </summary>
public record SearchResult<T>(List<T> Items, bool HasMore, string? NextCursor, int TotalEstimate);

/// <summary>
/// Summary information about a member
/// </summary>
public record MemberSummary
{
    public required string MemberId { get; init; }
    public required string Name { get; init; }
    public required string FullName { get; init; }
    public required string Kind { get; init; }
    public required string? DeclaringType { get; init; }
    public required string? Namespace { get; init; }
    public required string Signature { get; init; }
    public required string Accessibility { get; init; }
    public required bool IsStatic { get; init; }
    public required bool IsAbstract { get; init; }
    public bool IsVirtual { get; init; }
    public bool IsOverride { get; init; }
    public string? Summary { get; init; }
}
