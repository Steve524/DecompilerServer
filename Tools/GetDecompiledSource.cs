using System.ComponentModel;
using ModelContextProtocol.Server;
using DecompilerServer.Services;

namespace DecompilerServer;

[McpServerToolType]
public static class GetDecompiledSourceTool
{
    [McpServerTool(ReadOnly = true), Description("Decompile a type (prefers original source when available) or member snippet.")]
    public static string GetDecompiledSource(string memberId, bool includeHeader = true, string? contextAlias = null)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            using var session = ToolSessionRouter.GetForMember(memberId, contextAlias);
            var contextManager = session.ContextManager;
            var decompilerService = session.DecompilerService;

            if (!contextManager.IsLoaded)
            {
                throw new InvalidOperationException("No assembly loaded");
            }

            _ = ToolValidation.ResolveMemberOrThrow(session, memberId);
            var document = decompilerService.DecompileMember(memberId, includeHeader);
            return document;
        });
    }
}
