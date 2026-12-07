using ICSharpCode.Decompiler.TypeSystem;

namespace DecompilerServer.Services;

public static class SymbolResolutionDiagnostics
{
    public static ToolErrorException CreateUnresolvedMemberError(
        string input,
        AssemblyContextManager contextManager,
        MemberResolver memberResolver,
        string? expectedKind = null,
        string? contextAlias = null)
    {
        if (!contextManager.IsLoaded)
            return new ToolErrorException("no_assembly_loaded", "No assembly loaded");

        if (MemberResolver.TryGetMvid(input, out _))
            return new ToolErrorException("invalid_member_id", "The metadata token is not present in the owning assembly.", new { memberId = input, contextAlias });

        var symbol = SymbolParts.Parse(input);
        var hints = new List<ToolErrorHint>();
        var candidates = new List<MemberSummary>();
        MemberSummary? resolvedType = null;
        string code = "invalid_member_id";
        string message = $"Member ID '{input}' could not be resolved";

        if (!string.IsNullOrWhiteSpace(symbol.TypeName))
        {
            var type = FindBestType(symbol.TypeName!, contextManager);
            if (type != null)
            {
                resolvedType = CreateTypeSummary(type, memberResolver);
                hints.Add(new ToolErrorHint(
                    "get_members_of_type",
                    new { typeId = resolvedType.MemberId, mode = "signatures" },
                    "The type resolved; inspect its direct members."));

                if (!string.IsNullOrWhiteSpace(symbol.MemberName))
                {
                    var inheritedMatches = FindInheritedMembers(type, symbol.MemberName!, memberResolver, expectedKind).ToArray();
                    if (inheritedMatches.Length > 0)
                    {
                        candidates.AddRange(inheritedMatches);
                        var firstBase = inheritedMatches[0];
                        hints.Insert(0, new ToolErrorHint(
                            "get_decompiled_source",
                            new { memberId = firstBase.MemberId },
                            $"Member '{symbol.MemberName}' is inherited from '{firstBase.DeclaringType}'."));
                    }

                    candidates.AddRange(FindNearbyMembers(type, symbol.MemberName!, memberResolver, expectedKind));
                    code = "member_not_found";
                    message = inheritedMatches.Length > 0
                        ? $"Type '{type.FullName}' does not declare '{symbol.MemberName}' directly; inherited from '{inheritedMatches[0].DeclaringType}'."
                        : $"Type '{type.FullName}' was found, but member '{symbol.MemberName}' was not.";
                }
                else if (!string.Equals(expectedKind, "type", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.AddRange(FindInterestingMembers(type, memberResolver, expectedKind));
                    code = "member_not_found";
                    message = $"Type '{type.FullName}' was found, but no member name was supplied.";
                }
            }
            else
            {
                // Handle wrong-namespace type guesses like "Verse.Selector" (real: "RimWorld.Selector")
                // or 3-part inputs like "Verse.Selector.Select" (type segment: "Selector").
                // Collect and rank across both segments so a partial hit on the method name never hides an exact type match.
                var typeSegments = new List<string>(2);
                var typeLast = ExtractLastSegment(symbol.TypeName!);
                if (!string.IsNullOrWhiteSpace(typeLast))
                    typeSegments.Add(typeLast);
                if (!string.IsNullOrWhiteSpace(symbol.MemberName) && !typeSegments.Contains(symbol.MemberName!, StringComparer.OrdinalIgnoreCase))
                    typeSegments.Add(symbol.MemberName!);

                var combinedMatches = typeSegments
                    .SelectMany(segment => FindTypesByShortName(segment, contextManager, memberResolver, limit: 6)
                        .Select(summary => (Summary: summary, Rank: ScoreShortTypeMatch(summary.Name, segment))))
                    .OrderBy(item => item.Rank)
                    .ThenBy(item => item.Summary.Name.Length)
                    .ThenBy(item => item.Summary.FullName, StringComparer.OrdinalIgnoreCase)
                    .GroupBy(item => item.Summary.MemberId, StringComparer.Ordinal)
                    .Select(group => group.First().Summary)
                    .Take(6)
                    .ToList();

                if (combinedMatches.Count > 0)
                {
                    candidates.AddRange(combinedMatches);
                    hints.Add(new ToolErrorHint(
                        "resolve_member_id",
                        new { memberId = combinedMatches[0].MemberId, contextAlias },
                        $"Found type '{combinedMatches[0].FullName}' in namespace '{combinedMatches[0].Namespace}'."));
                }

                code = "type_not_found";
                message = $"Type '{(!string.IsNullOrWhiteSpace(symbol.MemberName) ? symbol.TypeName + "." + symbol.MemberName : symbol.TypeName)}' could not be found.";
            }
        }

        if (candidates.Count == 0)
        {
            var fallbackQuery = !string.IsNullOrWhiteSpace(symbol.MemberName)
                ? symbol.MemberName!
                : ExtractLastSegment(symbol.TypeName ?? input);
            candidates.AddRange(SearchSymbols(fallbackQuery, contextManager, memberResolver, expectedKind, limit: 6));
        }

        var query = !string.IsNullOrWhiteSpace(symbol.MemberName)
            ? symbol.MemberName!
            : !string.IsNullOrWhiteSpace(symbol.TypeName)
                ? ExtractLastSegment(symbol.TypeName!)
                : input;

        hints.Add(new ToolErrorHint(
            "search_symbols",
            new { query, kind = expectedKind, limit = 10, contextAlias },
            "Search canonical symbols before calling memberId follow-up tools."));

        if (!string.IsNullOrWhiteSpace(symbol.TypeName))
        {
            hints.Add(new ToolErrorHint(
                "search_types",
                new { query = ExtractLastSegment(symbol.TypeName!), limit = 10, contextAlias },
                "Find the canonical type memberId."));
        }

        var maxCandidates = ResponseFormatter.IsCompact ? 6 : 10;
        var details = new
        {
            input,
            contextAlias,
            expectedKind,
            parsed = ResponseFormatter.IsCompact
                ? null
                : new
                {
                    symbol.Prefix,
                    symbol.TypeName,
                    symbol.MemberName
                },
            resolvedType = resolvedType == null
                ? null
                : ResponseFormatter.IsCompact
                    ? (object)new { memberId = resolvedType.MemberId, fullName = resolvedType.FullName }
                    : resolvedType,
            candidates = candidates
                .GroupBy(candidate => candidate.MemberId, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(maxCandidates)
                .ToArray()
        };

        return new ToolErrorException(code, message, details, hints);
    }

    private static string ExtractLastSegment(string name)
    {
        var idx = name.LastIndexOfAny(['.', '+', ':']);
        return idx >= 0 && idx < name.Length - 1 ? name[(idx + 1)..] : name;
    }

    private static int ScoreShortTypeMatch(string typeName, string query)
    {
        if (string.Equals(typeName, query, StringComparison.Ordinal))
            return 0;
        if (string.Equals(typeName, query, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (typeName.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 2;
        return 3;
    }

    private static List<MemberSummary> FindTypesByShortName(
        string shortName,
        AssemblyContextManager contextManager,
        MemberResolver memberResolver,
        int limit)
    {
        return contextManager.GetAllTypes()
            .Where(type => !DecompilerServer.TypeSurfaceComparer.IsCompilerGenerated(type))
            .Where(type => string.Equals(type.Name, shortName, StringComparison.OrdinalIgnoreCase)
                || type.Name.Contains(shortName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(type => string.Equals(type.Name, shortName, StringComparison.Ordinal) ? 0
                : string.Equals(type.Name, shortName, StringComparison.OrdinalIgnoreCase) ? 1
                : type.Name.StartsWith(shortName, StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ThenBy(type => type.Name.Length)
            .ThenBy(type => type.FullName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(type => CreateTypeSummary(type, memberResolver))
            .ToList();
    }

    private static IEnumerable<MemberSummary> FindInheritedMembers(
        ITypeDefinition type,
        string memberName,
        MemberResolver memberResolver,
        string? expectedKind)
    {
        var normalizedKind = NormalizeKind(expectedKind);
        var visited = new HashSet<ITypeDefinition>();
        var queue = new Queue<ITypeDefinition>();
        foreach (var baseType in type.DirectBaseTypes)
        {
            if (baseType.GetDefinition() is { } def && visited.Add(def))
                queue.Enqueue(def);
        }

        var results = new List<MemberSummary>();
        while (queue.Count > 0 && results.Count < 4)
        {
            var current = queue.Dequeue();
            if (current.FullName == "System.Object")
                continue;

            foreach (var member in GetDirectMembers(current))
            {
                if (member.Accessibility == Accessibility.Private)
                    continue;
                if (!MatchesKind(member, normalizedKind))
                    continue;
                if (string.Equals(member.Name, memberName, StringComparison.OrdinalIgnoreCase))
                    results.Add(CreateMemberSummary(member, memberResolver));
            }

            foreach (var nextBase in current.DirectBaseTypes)
            {
                if (nextBase.GetDefinition() is { } def && visited.Add(def))
                    queue.Enqueue(def);
            }
        }

        return results;
    }

    public static ToolErrorException CreateWrongKindError(
        string input,
        string expectedKind,
        IEntity actual,
        MemberResolver memberResolver)
    {
        return new ToolErrorException(
            "wrong_symbol_kind",
            $"Symbol '{input}' resolved, but it is not a {expectedKind}.",
            new
            {
                input,
                expectedKind,
                actual = CreateSummary(actual, memberResolver)
            });
    }

    public static IReadOnlyList<MemberSummary> SearchSymbols(
        string query,
        AssemblyContextManager contextManager,
        MemberResolver memberResolver,
        string? kind = null,
        int limit = 50,
        bool includeCompilerGenerated = false)
    {
        if (!contextManager.IsLoaded)
            return Array.Empty<MemberSummary>();

        var normalizedKind = NormalizeKind(kind);
        var allTypes = FilterCompilerGeneratedTypes(contextManager.GetAllTypes(), includeCompilerGenerated).ToArray();
        var results = new List<MemberSummary>();

        if (normalizedKind == null || normalizedKind == "type")
        {
            results.AddRange(allTypes
                .Where(type => MatchesType(type, query))
                .Select(type => CreateTypeSummary(type, memberResolver)));
        }

        if (normalizedKind != "type")
        {
            foreach (var type in allTypes)
            {
                foreach (var member in GetDirectMembers(type))
                {
                    if (!includeCompilerGenerated && DecompilerServer.TypeSurfaceComparer.IsCompilerGenerated(member))
                        continue;

                    if (!MatchesKind(member, normalizedKind))
                        continue;

                    if (MatchesMember(member, query, memberResolver))
                        results.Add(CreateMemberSummary(member, memberResolver));
                }
            }
        }

        return results
            .OrderBy(summary => Rank(summary, query))
            .ThenBy(summary => summary.FullName, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, limit))
            .ToArray();
    }

    public static ITypeDefinition? FindBestType(string typeName, AssemblyContextManager contextManager)
    {
        var direct = contextManager.FindTypeByName(typeName);
        if (direct != null)
            return direct;

        var types = contextManager.GetAllTypes().ToArray();

        return types.FirstOrDefault(type => string.Equals(type.FullName, typeName, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(type => string.Equals(type.ReflectionName, typeName, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(type => string.Equals(type.Name, typeName, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(type => type.FullName.EndsWith("." + typeName, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(type => type.ReflectionName.EndsWith("+" + typeName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool MatchesType(ITypeDefinition type, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        return Contains(type.Name, query)
            || Contains(type.FullName, query)
            || Contains(type.ReflectionName, query);
    }

    public static bool MatchesMember(IMember member, string query, MemberResolver memberResolver)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var declaringType = member.DeclaringType;
        var signature = memberResolver.GetMemberSignature(member);

        return Contains(member.Name, query)
            || Contains(member.FullName, query)
            || Contains(signature, query)
            || (declaringType != null && Contains($"{declaringType.FullName}.{member.Name}", query))
            || (declaringType != null && Contains($"{declaringType.FullName}:{member.Name}", query));
    }

    private static IEnumerable<MemberSummary> FindNearbyMembers(
        ITypeDefinition type,
        string memberName,
        MemberResolver memberResolver,
        string? expectedKind)
    {
        var normalizedKind = NormalizeKind(expectedKind);
        var direct = GetDirectMembers(type)
            .Where(member => !DecompilerServer.TypeSurfaceComparer.IsCompilerGenerated(member))
            .Where(member => MatchesKind(member, normalizedKind))
            .ToArray();

        return direct
            .OrderBy(member => ScoreNearbyMember(member, memberName))
            .ThenBy(member => Math.Abs(member.Name.Length - memberName.Length))
            .ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(member => CreateMemberSummary(member, memberResolver));
    }

    private static int ScoreNearbyMember(IMember member, string query)
    {
        if (string.Equals(member.Name, query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (member.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) || query.StartsWith(member.Name, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (Contains(member.Name, query) || Contains(query, member.Name))
            return 2;
        if (ShareMeaningfulToken(member.Name, query))
            return 3;
        if (member.IsOverride || member.IsVirtual || member.IsAbstract)
            return 4;
        return 5;
    }

    private static IEnumerable<MemberSummary> FindInterestingMembers(
        ITypeDefinition type,
        MemberResolver memberResolver,
        string? expectedKind)
    {
        var normalizedKind = NormalizeKind(expectedKind);
        return GetDirectMembers(type)
            .Where(member => MatchesKind(member, normalizedKind))
            .OrderByDescending(member => member.IsOverride)
            .ThenByDescending(member => member.IsVirtual)
            .ThenBy(member => member.Name, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(member => CreateMemberSummary(member, memberResolver));
    }

    public static IEnumerable<IMember> GetDirectMembers(ITypeDefinition type)
    {
        return TypeSurfaceComparer.GetAddressableMembers(type);
    }

    public static string? NormalizeKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return null;

        return kind.Trim().ToLowerInvariant() switch
        {
            "ctor" or "constructor" => "method",
            "method" => "method",
            "field" => "field",
            "property" => "property",
            "event" => "event",
            "type" => "type",
            _ => kind.Trim().ToLowerInvariant()
        };
    }

    public static bool MatchesKind(IMember member, string? normalizedKind)
    {
        if (normalizedKind == null)
            return true;

        return normalizedKind switch
        {
            "method" => member is IMethod,
            "field" => member is IField,
            "property" => member is IProperty,
            "event" => member is IEvent,
            _ => true
        };
    }

    private static int Rank(MemberSummary summary, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return 100;

        var penalty = IsLikelyCompilerGenerated(summary) ? 100 : 0;

        if (string.Equals(summary.FullName, query, StringComparison.OrdinalIgnoreCase))
            return penalty;

        if (string.Equals(summary.Name, query, StringComparison.OrdinalIgnoreCase))
            return penalty + 1;

        if (summary.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase)
            || summary.FullName.EndsWith(":" + query, StringComparison.OrdinalIgnoreCase))
            return penalty + 2;

        if (!string.IsNullOrWhiteSpace(summary.DeclaringType)
            && (string.Equals(summary.DeclaringType, query, StringComparison.OrdinalIgnoreCase)
                || summary.DeclaringType.EndsWith("." + query, StringComparison.OrdinalIgnoreCase)
                || summary.DeclaringType.EndsWith("+" + query, StringComparison.OrdinalIgnoreCase)))
            return penalty + 3;

        return penalty + 10;
    }

    private static IEnumerable<ITypeDefinition> FilterCompilerGeneratedTypes(IEnumerable<ITypeDefinition> types, bool includeCompilerGenerated)
    {
        return includeCompilerGenerated
            ? types
            : types.Where(type => !DecompilerServer.TypeSurfaceComparer.IsCompilerGenerated(type));
    }

    private static bool IsLikelyCompilerGenerated(MemberSummary summary)
    {
        return StartsGenerated(summary.Name)
            || StartsGenerated(summary.FullName)
            || StartsGenerated(summary.DeclaringType)
            || ContainsGeneratedSegment(summary.FullName)
            || ContainsGeneratedSegment(summary.DeclaringType);
    }

    private static bool StartsGenerated(string? value)
    {
        return value?.StartsWith("<", StringComparison.Ordinal) == true;
    }

    private static bool ContainsGeneratedSegment(string? value)
    {
        return value?.Contains(".<", StringComparison.Ordinal) == true
            || value?.Contains("+<", StringComparison.Ordinal) == true;
    }

    private static bool Contains(string? text, string query)
    {
        return text != null && text.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShareMeaningfulToken(string left, string right)
    {
        var leftTokens = SplitIdentifier(left).Where(token => token.Length >= 4).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (leftTokens.Count == 0)
            return false;

        return SplitIdentifier(right).Any(token => token.Length >= 4 && leftTokens.Contains(token));
    }

    private static IEnumerable<string> SplitIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            yield break;

        var current = new List<char>();
        foreach (var ch in value)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                foreach (var token in Flush())
                    yield return token;
                continue;
            }

            if (current.Count > 0 && char.IsUpper(ch) && !char.IsUpper(current[^1]))
            {
                foreach (var token in Flush())
                    yield return token;
            }

            current.Add(ch);
        }

        foreach (var token in Flush())
            yield return token;

        IEnumerable<string> Flush()
        {
            if (current.Count == 0)
                yield break;

            var token = new string(current.ToArray());
            current.Clear();
            yield return token;
        }
    }

    private static MemberSummary CreateSummary(IEntity entity, MemberResolver memberResolver)
    {
        return entity switch
        {
            ITypeDefinition type => CreateTypeSummary(type, memberResolver),
            IMember member => CreateMemberSummary(member, memberResolver),
            _ => new MemberSummary
            {
                MemberId = memberResolver.GenerateMemberId(entity),
                Name = entity.Name,
                FullName = entity.FullName,
                Kind = entity.GetType().Name,
                DeclaringType = null,
                Namespace = null,
                Signature = memberResolver.GetMemberSignature(entity),
                Accessibility = "Unknown",
                IsStatic = false,
                IsAbstract = false
            }
        };
    }

    public static MemberSummary CreateTypeSummary(ITypeDefinition type, MemberResolver memberResolver)
    {
        return new MemberSummary
        {
            MemberId = memberResolver.GenerateMemberId(type),
            Name = type.Name,
            FullName = type.FullName,
            Kind = "Type",
            DeclaringType = type.DeclaringType?.FullName,
            Namespace = type.Namespace,
            Signature = memberResolver.GetMemberSignature(type),
            Accessibility = type.Accessibility.ToString(),
            IsStatic = type.IsStatic,
            IsAbstract = type.IsAbstract
        };
    }

    public static MemberSummary CreateMemberSummary(IMember member, MemberResolver memberResolver)
    {
        return new MemberSummary
        {
            MemberId = memberResolver.GenerateMemberId(member),
            Name = member.Name,
            FullName = member.FullName,
            Kind = GetMemberKind(member),
            DeclaringType = member.DeclaringType?.FullName,
            Namespace = member.DeclaringType?.Namespace,
            Signature = memberResolver.GetMemberSignature(member),
            Accessibility = member.Accessibility.ToString(),
            IsStatic = member.IsStatic,
            IsAbstract = member.IsAbstract,
            IsVirtual = member.IsVirtual,
            IsOverride = member.IsOverride
        };
    }

    private static string GetMemberKind(IMember member)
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

    private sealed record SymbolParts(string? Prefix, string? TypeName, string? MemberName)
    {
        public static SymbolParts Parse(string input)
        {
            var trimmed = input.Trim();
            string? prefix = null;
            var body = trimmed;

            if (trimmed.Length > 2 && trimmed[1] == ':' && "TMFPE".Contains(trimmed[0]))
            {
                prefix = trimmed[..1];
                body = trimmed[2..];
            }

            body = StripParameterList(body);

            if (prefix == "T")
                return new SymbolParts(prefix, body, null);

            var colonIndex = body.LastIndexOf(':');
            if (colonIndex > 0 && colonIndex < body.Length - 1)
                return new SymbolParts(prefix, body[..colonIndex], body[(colonIndex + 1)..]);

            var lastDot = body.LastIndexOf('.');
            if (lastDot > 0 && lastDot < body.Length - 1)
                return new SymbolParts(prefix, body[..lastDot], body[(lastDot + 1)..]);

            return new SymbolParts(prefix, body, null);
        }

        private static string StripParameterList(string value)
        {
            var paren = value.IndexOf('(');
            return paren >= 0 ? value[..paren] : value;
        }
    }
}
