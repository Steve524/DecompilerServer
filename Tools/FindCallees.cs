using System.ComponentModel;
using ModelContextProtocol.Server;
using DecompilerServer.Services;

namespace DecompilerServer;

[McpServerToolType]
public static class FindCalleesTool
{
    [McpServerTool(ReadOnly = true), Description("List direct callees of a method with targetMemberId, opcode, offset, and resolution.")]
    public static string FindCallees(string methodId, int limit = 100, string? cursor = null, string? contextAlias = null)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            using var session = ToolSessionRouter.GetForMember(methodId, contextAlias);
            var contextManager = session.ContextManager;
            var usageAnalyzer = session.UsageAnalyzer;

            if (!contextManager.IsLoaded)
            {
                throw new InvalidOperationException("No assembly loaded");
            }

            _ = ToolValidation.ResolveMethodOrThrow(session, methodId);
            var page = usageAnalyzer.FindCalleesPage(methodId, limit, cursor);
            var result = new SearchResult<CalleeReference>(ReferenceQuery.LinkLoadedTargets(page.Items), page.HasMore, page.NextCursor, page.TotalEstimate);

            return result;
        });
    }
}
