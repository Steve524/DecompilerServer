using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Encodings.Web;

namespace DecompilerServer.Services;

/// <summary>
/// Provides standardized JSON response formatting for all MCP server endpoints.
/// Ensures consistent response structure and error handling.
/// </summary>
public class ResponseFormatter
{
    private static readonly JsonSerializerOptions DefaultOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly ResponseFormatOptions DefaultFormat = ResponseFormatOptions.FromEnvironment();
    private static readonly JsonSerializerOptions CompactOptions = CreateCompactOptions();

    public static bool IsCompact => !(ServiceLocator.ResponseFormat ?? DefaultFormat).Extended;

    private static JsonSerializerOptions Options => IsCompact ? CompactOptions : DefaultOptions;

    private static JsonSerializerOptions CreateCompactOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type == typeof(SourceDocument))
            {
                RemoveProperties(typeInfo, "memberId", "totalLines", "hash", "includeHeader", "lines");
                OmitCSharpLanguage(typeInfo);
                var code = typeInfo.CreateJsonPropertyInfo(typeof(string), "code");
                code.Get = value => string.Join('\n', ((SourceDocument)value).Lines);
                typeInfo.Properties.Add(code);
            }
            else if (typeInfo.Type == typeof(SourceSlice))
            {
                RemoveProperties(typeInfo, "memberId", "hash");
                OmitCSharpLanguage(typeInfo);
            }
            else if (typeInfo.Type == typeof(CalleeReference))
            {
                RemoveProperties(typeInfo, "inMember", "inType", "resolved", "operandToken");
            }
            else if (typeInfo.Type == typeof(IlInstructionInfo))
            {
                RemoveProperties(typeInfo, "operandToken");
                typeInfo.Properties.First(property => property.Name == "operand").ShouldSerialize =
                    (value, _) => ((IlInstructionInfo)value).OperandToken == null;
            }
            else if (typeInfo.Type == typeof(MemberSummary) || typeInfo.Type == typeof(MemberDetails))
            {
                // Preserve fully qualified type names and symbols with no declaring type.
                // Ordinary members already carry declaringType + name.
                foreach (var property in typeInfo.Properties.Where(property => property.Name is "fullName" or "namespace"))
                    property.ShouldSerialize = (value, _) => value switch
                    {
                        MemberSummary summary => summary.Kind == "Type" || summary.DeclaringType == null,
                        MemberDetails details => details.Kind == "Type" || details.DeclaringType == null,
                        _ => true
                    };
                // Omit default-false modifier flags in compact mode (absent means false).
                foreach (var property in typeInfo.Properties.Where(property => property.Name is "isStatic" or "isAbstract" or "isVirtual" or "isOverride"))
                    property.ShouldSerialize = (_, value) => value is true;
            }
        });
        return new JsonSerializerOptions(DefaultOptions) { TypeInfoResolver = resolver };
    }

    private static void RemoveProperties(JsonTypeInfo typeInfo, params string[] names)
    {
        for (var index = typeInfo.Properties.Count - 1; index >= 0; index--)
            if (names.Contains(typeInfo.Properties[index].Name))
                typeInfo.Properties.RemoveAt(index);
    }

    private static void OmitCSharpLanguage(JsonTypeInfo typeInfo) =>
        typeInfo.Properties.First(property => property.Name == "language").ShouldSerialize =
            (_, value) => !Equals(value, "C#");

    /// <summary>
    /// Format a successful response with data
    /// </summary>
    public static string Success<T>(T data)
    {
        var response = new
        {
            status = "ok",
            data = data
        };

        return JsonSerializer.Serialize(response, Options);
    }

    /// <summary>
    /// Format a successful response with no data
    /// </summary>
    public static string Success()
    {
        var response = new
        {
            status = "ok"
        };

        return JsonSerializer.Serialize(response, Options);
    }

    /// <summary>
    /// Format an error response
    /// </summary>
    public static string Error(string message, string? details = null)
    {
        if (IsCompact)
            return ErrorWithCode("error", message, details);

        var response = new
        {
            status = "error",
            message = message,
            details = details
        };

        return JsonSerializer.Serialize(response, Options);
    }

    /// <summary>
    /// Format an error response with error code for structured error handling
    /// </summary>
    public static string Error(string code, string message, string? details = null)
    {
        return ErrorWithCode(code, message, details);
    }

    public static string ErrorWithCode(
        string code,
        string message,
        object? details = null,
        IEnumerable<ToolErrorHint>? hints = null)
    {
        if (IsCompact)
            return JsonSerializer.Serialize(new
            {
                status = "error",
                error = new { code, message, details, hints }
            }, Options);

        var response = new
        {
            status = "error",
            message = message,
            details = details,
            error = new
            {
                code = code,
                message = message,
                details = details,
                hints = hints
            }
        };

        return JsonSerializer.Serialize(response, Options);
    }

    /// <summary>
    /// Try to execute an operation and return formatted response
    /// </summary>
    public static string TryExecute<T>(Func<T> operation)
    {
        return TryExecuteInternal(() => Success(operation()));
    }

    /// <summary>
    /// Try to execute an operation that returns void and return formatted response
    /// </summary>
    public static string TryExecute(Action operation)
    {
        return TryExecuteInternal(() =>
        {
            operation();
            return Success();
        });
    }

    /// <summary>
    /// Internal method that handles exception catching and error formatting
    /// </summary>
    private static string TryExecuteInternal(Func<string> operation)
    {
        try
        {
            return operation();
        }
        catch (ToolErrorException ex)
        {
            return ErrorWithCode(ex.Code, ex.Message, ex.DetailsPayload, ex.Hints);
        }
        catch (ArgumentException ex)
        {
            return ErrorWithCode("invalid_argument", "Invalid argument", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            var code = ex.Message.Contains("No assembly", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("No context", StringComparison.OrdinalIgnoreCase)
                    ? "no_assembly_loaded"
                    : "invalid_operation";
            return ErrorWithCode(code, "Invalid operation", ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return ErrorWithCode("file_not_found", "File not found", ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return ErrorWithCode("not_supported", "Not supported", ex.Message);
        }
        catch (Exception ex)
        {
            return ErrorWithCode("internal_error", "Internal error", ex.Message);
        }
    }
}

/// <summary>
/// Server status information
/// </summary>
public record ServerStatus
{
    public bool Loaded { get; init; }
    public string? CurrentContextAlias { get; init; }
    public List<WorkspaceContextInfo>? LoadedContexts { get; init; }
    public string? Mvid { get; init; }
    public string? AssemblyPath { get; init; }
    public long? StartedAtUnix { get; init; }
    public object? Settings { get; init; }
    public object? Stats { get; init; }
    public IndexStatus? Indexes { get; init; }
}

/// <summary>
/// Index status information
/// </summary>
public record IndexStatus
{
    public int Namespaces { get; init; }
    public int Types { get; init; }
    public bool NameIndexReady { get; init; }
    public bool StringLiteralIndexReady { get; init; }
}

/// <summary>
/// Assembly information
/// </summary>
public record AssemblyInfo
{
    public string? ContextAlias { get; init; }
    public required string Mvid { get; init; }
    public required string AssemblyPath { get; init; }
    public int TypeCount { get; init; }
    public int MethodCount { get; init; }
    public int NamespaceCount { get; init; }
    public bool Warmed { get; init; }
    public bool IsCurrent { get; init; }
    public bool? IsReferenceAssembly { get; init; }
}

/// <summary>
/// Loaded workspace context list
/// </summary>
public record WorkspaceContextsResult
{
    public string? CurrentContextAlias { get; init; }
    public required List<WorkspaceContextInfo> Items { get; init; }
    public List<string>? RegisteredAliases { get; init; }
    public int RegisteredAliasCount { get; init; }
    public bool? HasMore { get; init; }
    public string? NextCursor { get; init; }
    public int? TotalEstimate { get; init; }
}

/// <summary>
/// Member details with full metadata
/// </summary>
public record MemberDetails
{
    public required string MemberId { get; init; }
    public required string Name { get; init; }
    public required string FullName { get; init; }
    public required string Kind { get; init; }
    public required string Signature { get; init; }
    public string? DeclaringType { get; init; }
    public string? Namespace { get; init; }
    public string? Accessibility { get; init; }
    public bool IsStatic { get; init; }
    public bool IsAbstract { get; init; }
    public bool IsVirtual { get; init; }
    public bool IsOverride { get; init; }
    public List<AttributeInfo>? Attributes { get; init; }
    public string? XmlDoc { get; init; }
    public string? BaseDefinitionId { get; init; }
    public List<string>? OverrideIds { get; init; }
    public int? OverrideCount { get; init; }
    public List<string>? ImplementorIds { get; init; }
}

/// <summary>
/// Attribute information
/// </summary>
public record AttributeInfo
{
    public required string FullName { get; init; }
    public List<object>? ConstructorArgs { get; init; }
}

/// <summary>
/// Generated code result
/// </summary>
public record GeneratedCodeResult(MemberSummary Target, string Code, List<string>? Notes);
