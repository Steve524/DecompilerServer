using System.ComponentModel;
using ModelContextProtocol.Server;
using DecompilerServer.Services;

namespace DecompilerServer;

[McpServerToolType]
public static class GetOverridesTool
{
    [McpServerTool(ReadOnly = true), Description("Find override chain of a virtual/abstract/override method (base definition plus paged overrides).")]
    public static string GetOverrides(string methodId, int limit = 50, string? cursor = null, string? contextAlias = null)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            using var session = ToolSessionRouter.GetForMember(methodId, contextAlias);
            var contextManager = session.ContextManager;
            var inheritanceAnalyzer = session.InheritanceAnalyzer;
            var memberResolver = session.MemberResolver;

            if (!contextManager.IsLoaded)
            {
                throw new InvalidOperationException("No assembly loaded");
            }

            var method = ToolValidation.ResolveMethodOrThrow(session, methodId);

            var rootBase = inheritanceAnalyzer.FindBaseDefinition(method) ?? ((method.IsVirtual || method.IsAbstract || method.IsOverride) ? method : null);

            MemberSummary? baseDefinition = rootBase != null
                ? SymbolResolutionDiagnostics.CreateMemberSummary(rootBase, memberResolver)
                : null;

            var allOverrides = inheritanceAnalyzer.FindDerivedOverrideMethods(rootBase ?? method);

            var normalizedLimit = MemberSummaryModes.ClampLimit(limit, 50);
            var startIndex = ToolValidation.ParseCursor(cursor);
            var pageItems = allOverrides
                .Skip(startIndex)
                .Take(normalizedLimit)
                .Select(m => SymbolResolutionDiagnostics.CreateMemberSummary(m, memberResolver))
                .ToList();
            var nextOffset = (long)startIndex + normalizedLimit;
            var hasMore = nextOffset < allOverrides.Count;

            return new
            {
                baseDefinition,
                overrides = pageItems,
                hasMore,
                nextCursor = hasMore ? nextOffset.ToString() : null,
                totalEstimate = allOverrides.Count
            };
        });
    }
}
