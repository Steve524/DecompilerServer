using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DecompilerServer.Services;
using ModelContextProtocol.Server;

namespace DecompilerServer;

public partial class Program
{
    internal const string ServerInstructions = """
        DecompilerServer inspects .NET assemblies. Use search_symbols for fragments, resolve_member_id for qualified guesses, list_members on a type before guessing members, and compare_symbols/compare_contexts across loaded aliases.
        Params: search_types/search_members take query, not pattern; get_decompiled_source/find_usages take memberId; find_callers/find_callees/get_overrides take methodId; get_types_in_namespace takes ns.
        Callers/usages default to assembly scope (scope=workspace scans resident contexts). Batch entries report hasMore/nextStartLine; budgetTruncated means char cap hit. On errors, inspect structured error.details, candidates, and hints. Registered aliases activate on first use via contextAlias.
        Compact output is default (omitted false flags=false, omitted language=C#, source uses code); extended output is a startup env setting, not a tool arg.
        """;

    internal static void ConfigureMcpServerOptions(McpServerOptions options)
    {
        options.ServerInstructions = ServerInstructions;
    }

    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSingleton(ResponseFormatOptions.FromEnvironment());
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new StderrLoggerProvider());
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        // builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
        // builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Warning);
        builder.Services.AddHostedService<WorkspaceBootstrapService>();

        // Register DecompilerServer services as singletons for state persistence
        builder.Services.AddSingleton<DecompilerWorkspace>();
        builder.Services.AddSingleton<AssemblyContextManager>();
        builder.Services.AddSingleton<MemberResolver>();
        builder.Services.AddSingleton<DecompilerService>();
        builder.Services.AddSingleton<UsageAnalyzer>();
        builder.Services.AddSingleton<InheritanceAnalyzer>();
        builder.Services.AddSingleton<ResponseFormatter>();

        builder.Services
            .AddMcpServer(ConfigureMcpServerOptions) // core MCP server services
            .WithStdioServerTransport() // Codex talks to STDIO servers
            .WithToolsFromAssembly();   // auto-discover [McpServerTool]s in this assembly

        var app = builder.Build();

        // Initialize service locator
        ServiceLocator.SetServiceProvider(app.Services);

        await app.RunAsync();
    }
}
