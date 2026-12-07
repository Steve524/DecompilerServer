using System.ComponentModel;
using ModelContextProtocol.Server;
using DecompilerServer.Services;

namespace DecompilerServer;

[McpServerToolType]
public static class FindDerivedTypesTool
{
    [McpServerTool(ReadOnly = true), Description("Find derived types of a base class. Optionally include indirect.")]
    public static string FindDerivedTypes(string baseTypeId, bool transitive = true, int limit = 100, string? cursor = null, string? contextAlias = null)
    {
        return ResponseFormatter.TryExecute(() =>
          {
              if (limit <= 0)
                  throw new ArgumentException("limit must be greater than 0.", nameof(limit));

              using var session = ToolSessionRouter.GetForMember(baseTypeId, contextAlias);
              var contextManager = session.ContextManager;
              var inheritanceAnalyzer = session.InheritanceAnalyzer;

              if (!contextManager.IsLoaded)
              {
                  throw new InvalidOperationException("No assembly loaded");
              }

              _ = ToolValidation.ResolveTypeOrThrow(session, baseTypeId);
              var allDerivedTypes = inheritanceAnalyzer.FindDerivedTypes(baseTypeId, int.MaxValue, null, transitive).ToList();
              var startIndex = ToolValidation.ParseCursor(cursor);
              var pageItems = allDerivedTypes.Skip(startIndex).Take(limit).ToList();
              var hasMore = startIndex + limit < allDerivedTypes.Count;
              var nextCursor = hasMore ? (startIndex + limit).ToString() : null;

              var result = new SearchResult<MemberSummary>(pageItems, hasMore, nextCursor, allDerivedTypes.Count);

              return result;
          });
    }
}
