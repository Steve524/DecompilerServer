using System.ComponentModel;
using ModelContextProtocol.Server;
using DecompilerServer.Services;

namespace DecompilerServer;

[McpServerToolType]
public static class GetOverloadsTool
{
    [McpServerTool(ReadOnly = true), Description("Find overloads for a method name within its declaring type.")]
    public static string GetOverloads(string memberId, string? contextAlias = null)
    {
        return ResponseFormatter.TryExecute(() =>
        {
            using var session = ToolSessionRouter.GetForMember(memberId, contextAlias);
            var contextManager = session.ContextManager;
            var inheritanceAnalyzer = session.InheritanceAnalyzer;

            if (!contextManager.IsLoaded)
            {
                throw new InvalidOperationException("No assembly loaded");
            }

            IEnumerable<MemberSummary> overloads;
            try
            {
                var method = ToolValidation.ResolveMethodOrThrow(session, memberId);
                overloads = inheritanceAnalyzer.GetOverloads(session.MemberResolver.GenerateMemberId(method));
            }
            catch (ToolErrorException ex) when (ex.Code == "ambiguous_member" && ex.DetailsPayload is AmbiguousMemberDetails details)
            {
                // get_overloads is explicitly for overloaded names; return all matching method overloads.
                var methodCandidates = details.Candidates.Where(c => c.Kind is "Method" or "Constructor").ToArray();
                if (methodCandidates.Length == 0)
                    throw;
                overloads = methodCandidates;
            }

            var overloadList = overloads
                .OrderBy(m => GetParameterCount(m.Signature))
                .ThenBy(m => m.Signature)
                .ToList();

            var result = new SearchResult<MemberSummary>(overloadList, false, null, overloadList.Count);

            return result;
        });
    }

    private static int GetParameterCount(string signature)
    {
        // Simple parameter count extraction from signature
        // This counts commas in parameter list plus 1, handling empty parameter lists
        var paramStart = signature.IndexOf('(');
        var paramEnd = signature.IndexOf(')');

        if (paramStart == -1 || paramEnd == -1 || paramEnd <= paramStart)
            return 0;

        var paramSection = signature.Substring(paramStart + 1, paramEnd - paramStart - 1).Trim();
        if (string.IsNullOrEmpty(paramSection))
            return 0;

        return paramSection.Split(',').Length;
    }
}
