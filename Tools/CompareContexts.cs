using System.ComponentModel;
using DecompilerServer.Services;
using ICSharpCode.Decompiler.TypeSystem;
using ModelContextProtocol.Server;

namespace DecompilerServer;

[McpServerToolType]
public static class CompareContextsTool
{
    private static readonly BoundedCache<string, CachedContextComparison> ComparisonCache =
        new(16, 16 * 1024 * 1024, entry => 512L + entry.Items.Count * 160L);

    internal static void ClearCache() => ComparisonCache.Clear();

    [McpServerTool(ReadOnly = true), Description("Compare type surfaces of two loaded contexts (structural, not method bodies).")]
    public static string CompareContexts(
        string leftContextAlias,
        string rightContextAlias,
        string? namespaceFilter = null,
        bool deep = false,
        bool includeUnchanged = false,
        bool includeCompilerGenerated = false,
        int limit = 200,
        string? cursor = null)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            if (limit <= 0)
                throw new ArgumentException("limit must be greater than 0.", nameof(limit));

            using var left = ToolSessionRouter.GetForContext(leftContextAlias);
            using var right = ToolSessionRouter.GetForContext(rightContextAlias);

            var cacheKey = $"{left.ContextManager.LoadId}|{right.ContextManager.LoadId}|{namespaceFilter}|{deep}|{includeUnchanged}|{includeCompilerGenerated}";
            var computed = ComparisonCache.GetOrAdd(cacheKey, _ =>
            {
                var leftTypes = TypeKeyIndex.Build(
                    GetFilteredTypes(left.ContextManager, namespaceFilter, deep, includeCompilerGenerated),
                    out var leftCollisions);
                var rightTypes = TypeKeyIndex.Build(
                    GetFilteredTypes(right.ContextManager, namespaceFilter, deep, includeCompilerGenerated),
                    out var rightCollisions);

                var summary = new ContextComparisonSummary
                {
                    TotalLeftTypes = leftTypes.Count,
                    TotalRightTypes = rightTypes.Count
                };

                var typeNames = leftTypes.Keys.Union(rightTypes.Keys).OrderBy(name => name, StringComparer.Ordinal).ToArray();
                var perType = new (string Status, ContextTypeDiffItem? Item)[typeNames.Length];

                Parallel.For(0, typeNames.Length, i =>
                {
                    var typeName = typeNames[i];
                    leftTypes.TryGetValue(typeName, out var leftType);
                    rightTypes.TryGetValue(typeName, out var rightType);

                    var diff = TypeSurfaceComparer.Compare(leftType, rightType, left.MemberResolver, right.MemberResolver);
                    var status = DetermineStatus(diff);

                    ContextTypeDiffItem? item = null;
                    if (includeUnchanged || status != "unchanged")
                    {
                        item = new ContextTypeDiffItem
                        {
                            Status = status,
                            TypeName = typeName,
                            Namespace = leftType?.Namespace ?? rightType?.Namespace ?? string.Empty,
                            LeftExists = diff.LeftExists,
                            RightExists = diff.RightExists,
                            MemberDelta = status == "changed"
                                ? new TypeMemberDeltaSummary
                                {
                                    AddedOrRemovedMembers = diff.AddedMembers.Count + diff.RemovedMembers.Count,
                                    ChangedMembers = diff.ChangedMembers.Count
                                }
                                : null
                        };
                    }

                    perType[i] = (status, item);
                });

                var items = new List<ContextTypeDiffItem>();
                foreach (var (status, item) in perType)
                {
                    switch (status)
                    {
                        case "added":
                            summary.AddedTypes++;
                            break;
                        case "removed":
                            summary.RemovedTypes++;
                            break;
                        case "changed":
                            summary.ChangedTypes++;
                            break;
                        default:
                            summary.UnchangedTypes++;
                            break;
                    }

                    if (item != null)
                        items.Add(item);
                }

                var collisions = leftCollisions.Count + rightCollisions.Count > 0
                    ? new ContextTypeNameCollisions(leftCollisions, rightCollisions)
                    : null;

                return new CachedContextComparison(summary, items, collisions);
            });

            var startIndex = ToolValidation.ParseCursor(cursor);

            var pagedItems = computed.Items.Skip(startIndex).Take(limit).ToList();
            var hasMore = startIndex + limit < computed.Items.Count;

            return new ContextComparisonResult
            {
                LeftContextAlias = left.ContextAlias ?? leftContextAlias,
                RightContextAlias = right.ContextAlias ?? rightContextAlias,
                CompareMode = "surface",
                NamespaceFilter = namespaceFilter,
                Deep = deep,
                IncludeUnchanged = includeUnchanged,
                IncludeCompilerGenerated = includeCompilerGenerated,
                Summary = computed.Summary,
                Items = pagedItems,
                HasMore = hasMore,
                NextCursor = hasMore ? (startIndex + limit).ToString() : null,
                TotalEstimate = computed.Items.Count,
                TypeNameCollisions = computed.Collisions
            };
        });
    }

    private static IEnumerable<ITypeDefinition> GetFilteredTypes(
        AssemblyContextManager contextManager,
        string? namespaceFilter,
        bool deep,
        bool includeCompilerGenerated)
    {
        if (!contextManager.IsLoaded)
            throw new InvalidOperationException("No assembly loaded");

        IEnumerable<ITypeDefinition> types = contextManager.GetAllTypes();

        if (!includeCompilerGenerated)
        {
            types = types.Where(type => !TypeSurfaceComparer.IsCompilerGenerated(type));
        }

        if (string.IsNullOrWhiteSpace(namespaceFilter))
            return types;

        return deep
            ? types.Where(type =>
                type.Namespace == namespaceFilter ||
                type.Namespace.StartsWith(namespaceFilter + ".", StringComparison.Ordinal))
            : types.Where(type => type.Namespace == namespaceFilter);
    }

    private static string DetermineStatus(TypeSurfaceDiff diff)
    {
        if (!diff.LeftExists && diff.RightExists)
            return "added";

        if (diff.LeftExists && !diff.RightExists)
            return "removed";

        return diff.AddedMembers.Count > 0 || diff.RemovedMembers.Count > 0 || diff.ChangedMembers.Count > 0
            ? "changed"
            : "unchanged";
    }
    private sealed record CachedContextComparison(
        ContextComparisonSummary Summary,
        List<ContextTypeDiffItem> Items,
        ContextTypeNameCollisions? Collisions);
}

public sealed record ContextComparisonResult
{
    public required string LeftContextAlias { get; init; }
    public required string RightContextAlias { get; init; }
    public required string CompareMode { get; init; }
    public string? NamespaceFilter { get; init; }
    public bool Deep { get; init; }
    public bool IncludeUnchanged { get; init; }
    public bool IncludeCompilerGenerated { get; init; }
    public required ContextComparisonSummary Summary { get; init; }
    public required List<ContextTypeDiffItem> Items { get; init; }
    public bool HasMore { get; init; }
    public string? NextCursor { get; init; }
    public int TotalEstimate { get; init; }
    public ContextTypeNameCollisions? TypeNameCollisions { get; init; }
}

public sealed record ContextTypeNameCollisions(
    IReadOnlyList<TypeKeyCollision> Left,
    IReadOnlyList<TypeKeyCollision> Right);

public sealed record ContextComparisonSummary
{
    public int TotalLeftTypes { get; init; }
    public int TotalRightTypes { get; init; }
    public int AddedTypes { get; set; }
    public int RemovedTypes { get; set; }
    public int ChangedTypes { get; set; }
    public int UnchangedTypes { get; set; }
}

public sealed record ContextTypeDiffItem
{
    public required string Status { get; init; }
    public required string TypeName { get; init; }
    public required string Namespace { get; init; }
    public bool LeftExists { get; init; }
    public bool RightExists { get; init; }
    public TypeMemberDeltaSummary? MemberDelta { get; init; }
}

public sealed record TypeMemberDeltaSummary
{
    public int AddedOrRemovedMembers { get; init; }
    public int ChangedMembers { get; init; }
}
