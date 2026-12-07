using System.ComponentModel;
using ModelContextProtocol.Server;
using DecompilerServer.Services;

namespace DecompilerServer;

[McpServerToolType]
public static class FindUsagesTool
{
    [McpServerTool(ReadOnly = true), Description("Find member usages (scope=assembly or workspace; paged).")]
    public static string FindUsages(string memberId, int limit = 100, string? cursor = null, string? contextAlias = null, string scope = "assembly")
    {
        return ResponseFormatter.TryExecute(() =>
        {
            using var session = ToolSessionRouter.GetForMember(memberId, contextAlias);
            var contextManager = session.ContextManager;

            if (!contextManager.IsLoaded)
            {
                throw new InvalidOperationException("No assembly loaded");
            }

            var target = ToolValidation.ResolveMemberOrThrow(session, memberId);
            return ReferenceQuery.Find(session, target, memberId, callersOnly: false, scope, limit, cursor);
        });
    }
}
