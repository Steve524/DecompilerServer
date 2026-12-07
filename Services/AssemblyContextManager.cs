using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Collections.Concurrent;
using System;

namespace DecompilerServer.Services;

/// <summary>
/// Manages the loaded assembly context, including PEFile, TypeSystem, and CSharpDecompiler instances.
/// Handles assembly loading, resolver configuration, and lazy indexing with enhanced caching.
/// </summary>
public class AssemblyContextManager : IDisposable
{
    private const PEStreamOptions AssemblyLoadOptions = PEStreamOptions.PrefetchEntireImage;

    private static long s_nextLoadId;

    private PEFile? _peFile;
    private DecompilerTypeSystem? _compilation;
    private CSharpDecompiler? _decompiler;
    private DecompilerSettings? _settings;
    private OwnedAssemblyResolver? _resolver;
    private bool _disposed;
    private long _contextVersion;
    private long _loadId;
    private readonly ReaderWriterLockSlim _lock = new();

    // Lazy indexes - built on-demand and cached
    private Lazy<ConcurrentDictionary<string, ITypeDefinition>> _typeByNameIndex = null!;
    private Lazy<ConcurrentDictionary<string, List<ITypeDefinition>>> _typesByNamespaceIndex = null!;
    private Lazy<HashSet<string>> _namespacesIndex = null!;
    private volatile bool _memberIndexWarmed;

    public AssemblyContextManager()
    {
        InitializeLazyIndexes();
    }

    private void InitializeLazyIndexes()
    {
        _typeByNameIndex = new Lazy<ConcurrentDictionary<string, ITypeDefinition>>(BuildTypeByNameIndex);
        _typesByNamespaceIndex = new Lazy<ConcurrentDictionary<string, List<ITypeDefinition>>>(BuildTypesByNamespaceIndex);
        _namespacesIndex = new Lazy<HashSet<string>>(BuildNamespacesIndex);
        _memberIndexWarmed = false;
    }

    internal long DependencyImageBytes => _resolver?.ResolvedImageBytes ?? 0;

    public bool IsLoaded => _peFile != null && _compilation != null && _decompiler != null;
    public bool IsReferenceAssembly { get; private set; }
    public string? AssemblyPath { get; private set; }
    public string? Mvid { get; private set; }
    public DateTime? LoadedAtUtc { get; private set; }
    public long ContextVersion => Interlocked.Read(ref _contextVersion);
    internal long LoadId => Interlocked.Read(ref _loadId);

    // Basic statistics with enhanced caching awareness
    public int TypeCount => _peFile?.Metadata.TypeDefinitions.Count ?? 0;
    public int MethodCount => _peFile?.Metadata.MethodDefinitions.Count ?? 0;
    public int NamespaceCount => IsLoaded ? _namespacesIndex.Value.Count : 0;
    public bool TypeIndexReady => _typeByNameIndex.IsValueCreated;
    public bool NamespaceIndexReady => _typesByNamespaceIndex.IsValueCreated;
    public bool MemberIndexReady => _memberIndexWarmed;

    /// <summary>
    /// Load an assembly directly by file path and initialize the decompilation context
    /// </summary>
    public void LoadAssemblyDirect(string assemblyPath, string[]? additionalSearchDirs = null)
    {
        LoadAssemblyCore(assemblyPath, unityGameDir: null, additionalSearchDirs);
    }

    /// <summary>
    /// Load an assembly and initialize the decompilation context with Unity auto-detection support
    /// </summary>
    public void LoadAssembly(string gameDir, string assemblyFile = "Assembly-CSharp.dll", string[]? additionalSearchDirs = null)
    {
        var assemblyPath = ResolveAssemblyPath(gameDir, assemblyFile);
        LoadAssemblyCore(assemblyPath, unityGameDir: gameDir, additionalSearchDirs);
    }

    private void LoadAssemblyCore(string assemblyPath, string? unityGameDir, string[]? additionalSearchDirs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssemblyContextManager));

        _lock.EnterWriteLock();
        try
        {
            DisposeContext();

            if (!File.Exists(assemblyPath))
            {
                ThrowAssemblyNotFound(assemblyPath);
            }

            _resolver = new OwnedAssemblyResolver(assemblyPath);

            var assemblyDir = Path.GetDirectoryName(assemblyPath);
            if (assemblyDir != null && Directory.Exists(assemblyDir))
                _resolver.AddSearchDirectory(assemblyDir);

            if (unityGameDir != null)
            {
                AddUnitySearchPaths(_resolver, unityGameDir);
            }

            if (additionalSearchDirs != null)
            {
                foreach (var dir in additionalSearchDirs)
                {
                    if (Directory.Exists(dir))
                        _resolver.AddSearchDirectory(dir);
                }
            }

            // Prefetch the image so the source DLL is not kept locked while loaded.
            _peFile = CreatePEFile(assemblyPath);

            // Share a single DecompilerTypeSystem between analysis and CSharpDecompiler.
            _compilation = new DecompilerTypeSystem(_peFile, _resolver);

            var settings = CreateDefaultDecompilerSettings();
            _settings = CloneSettings(settings);
            _decompiler = new CSharpDecompiler(_compilation, settings);

            var moduleDef = _peFile.Metadata.GetModuleDefinition();
            Mvid = _peFile.Metadata.GetGuid(moduleDef.Mvid).ToString("N");
            IsReferenceAssembly = DetectReferenceAssembly(_peFile);
            AssemblyPath = assemblyPath;
            LoadedAtUtc = DateTime.UtcNow;
            Interlocked.Exchange(ref _loadId, Interlocked.Increment(ref s_nextLoadId));
        }
        catch
        {
            DisposeContext();
            throw;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    internal static void ThrowAssemblyNotFound(string assemblyPath)
    {
        var altHint = TryFindRootAssemblyFallback(assemblyPath);
        if (altHint != null)
        {
            throw new ToolErrorException(
                "file_not_found",
                $"Assembly not found: {assemblyPath}",
                new { assemblyPath, suggestedPath = altHint },
                [new ToolErrorHint("load_assembly", new { assemblyPath = altHint }, "Found assembly in the parent game root directory instead of the Managed subdirectory.")]);
        }

        throw new FileNotFoundException($"Assembly not found: {assemblyPath}");
    }

    private static string? TryFindRootAssemblyFallback(string assemblyPath)
    {
        try
        {
            var fileName = Path.GetFileName(assemblyPath);
            if (!string.Equals(fileName, "Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
                return null;

            var dir = Path.GetDirectoryName(assemblyPath);
            if (dir == null || !string.Equals(Path.GetFileName(dir), "Managed", StringComparison.OrdinalIgnoreCase))
                return null;

            var dataDir = Path.GetDirectoryName(dir);
            var gameRoot = dataDir != null ? Path.GetDirectoryName(dataDir) : null;
            if (gameRoot == null)
                return null;

            var candidate = Path.Combine(gameRoot, fileName);
            return File.Exists(candidate) ? candidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool DetectReferenceAssembly(PEFile peFile)
    {
        var metadata = peFile.Metadata;
        if (!metadata.IsAssembly)
            return false;

        foreach (var attrHandle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attr = metadata.GetCustomAttribute(attrHandle);
            string? typeName = null;
            string? typeNs = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                var memberRef = metadata.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                if (memberRef.Parent.Kind == HandleKind.TypeReference)
                {
                    var typeRef = metadata.GetTypeReference((TypeReferenceHandle)memberRef.Parent);
                    typeName = metadata.GetString(typeRef.Name);
                    typeNs = metadata.GetString(typeRef.Namespace);
                }
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var methodDef = metadata.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                var typeDef = metadata.GetTypeDefinition(methodDef.GetDeclaringType());
                typeName = metadata.GetString(typeDef.Name);
                typeNs = metadata.GetString(typeDef.Namespace);
            }

            if (typeName == "ReferenceAssemblyAttribute" && typeNs == "System.Runtime.CompilerServices")
                return true;
        }

        // Also detect stripped reference DLLs (e.g., Krafs.Rimworld.Ref) where all concrete managed methods have RVA == 0.
        // Returns false immediately on the very first non-zero RVA (O(1) on normal assemblies).
        var checkedManagedMethods = 0;
        foreach (var methodHandle in metadata.MethodDefinitions)
        {
            var methodDef = metadata.GetMethodDefinition(methodHandle);
            if ((methodDef.Attributes & (System.Reflection.MethodAttributes.Abstract | System.Reflection.MethodAttributes.PinvokeImpl)) != 0)
                continue;
            var codeType = methodDef.ImplAttributes & System.Reflection.MethodImplAttributes.CodeTypeMask;
            if (codeType != System.Reflection.MethodImplAttributes.IL)
                continue;
            if ((methodDef.ImplAttributes & System.Reflection.MethodImplAttributes.InternalCall) != 0)
                continue;
            if (methodDef.RelativeVirtualAddress != 0)
                return false;
            checkedManagedMethods++;
        }

        return checkedManagedMethods > 0;
    }

    /// <summary>
    /// Get the current decompiler instance
    /// </summary>
    public CSharpDecompiler GetDecompiler()
    {
        _lock.EnterReadLock();
        try
        {
            EnsureLoaded();
            return _decompiler!;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Get a snapshot of the current decompiler settings.
    /// </summary>
    public DecompilerSettings GetSettings()
    {
        _lock.EnterReadLock();
        try
        {
            EnsureLoaded();
            return CloneSettings(_settings!);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Get the current compilation/type system
    /// </summary>
    public ICompilation GetCompilation()
    {
        _lock.EnterReadLock();
        try
        {
            EnsureLoaded();
            return _compilation!;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Get the current PEFile
    /// </summary>
    public PEFile GetPEFile()
    {
        _lock.EnterReadLock();
        try
        {
            EnsureLoaded();
            return _peFile!;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Get all namespaces in the assembly (cached)
    /// </summary>
    public IEnumerable<string> GetNamespaces()
    {
        if (!IsLoaded) return Enumerable.Empty<string>();
        return _namespacesIndex.Value;
    }

    /// <summary>
    /// Get all types in the assembly
    /// </summary>
    public IEnumerable<ITypeDefinition> GetAllTypes()
    {
        if (!IsLoaded) return Enumerable.Empty<ITypeDefinition>();
        return _compilation!.MainModule.TypeDefinitions;
    }

    /// <summary>
    /// Get types in a specific namespace (cached)
    /// </summary>
    public IEnumerable<ITypeDefinition> GetTypesInNamespace(string namespaceName)
    {
        if (!IsLoaded) return Enumerable.Empty<ITypeDefinition>();
        return _typesByNamespaceIndex.Value.TryGetValue(namespaceName, out var types) ? types : Enumerable.Empty<ITypeDefinition>();
    }

    /// <summary>
    /// Find type by name (cached)
    /// </summary>
    public ITypeDefinition? FindTypeByName(string typeName)
    {
        if (!IsLoaded) return null;
        return _typeByNameIndex.Value.TryGetValue(typeName, out var type) ? type : null;
    }

    /// <summary>
    /// Find member by canonical ID in O(1) directly via PE metadata token tables.
    /// </summary>
    public IEntity? FindMemberById(string memberId)
    {
        if (!IsLoaded || string.IsNullOrEmpty(memberId) || memberId.Length != 43 || memberId[32] != ':' || memberId[41] != ':')
            return null;

        var currentMvid = Mvid;
        if (currentMvid == null || !memberId.AsSpan(0, 32).Equals(currentMvid.AsSpan(), StringComparison.OrdinalIgnoreCase))
            return null;

        if (!int.TryParse(memberId.AsSpan(33, 8), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var token) || token == 0)
            return null;

        var kind = memberId[42];
        var module = _compilation!.MainModule;
        try
        {
            var handle = MetadataTokens.EntityHandle(token);
            return kind switch
            {
                'T' when handle.Kind == HandleKind.TypeDefinition => module.GetDefinition((TypeDefinitionHandle)handle),
                'M' when handle.Kind == HandleKind.MethodDefinition => module.GetDefinition((MethodDefinitionHandle)handle),
                'F' when handle.Kind == HandleKind.FieldDefinition => module.GetDefinition((FieldDefinitionHandle)handle),
                'P' when handle.Kind == HandleKind.PropertyDefinition => module.GetDefinition((PropertyDefinitionHandle)handle),
                'E' when handle.Kind == HandleKind.EventDefinition => module.GetDefinition((EventDefinitionHandle)handle),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Warm up indexes for better performance
    /// </summary>
    public void WarmIndexes()
    {
        if (!IsLoaded) return;

        // Force creation of lazy type and namespace indexes; member token lookup is O(1) via metadata tables.
        _ = _typeByNameIndex.Value;
        _ = _typesByNamespaceIndex.Value;
        _ = _namespacesIndex.Value;
        _memberIndexWarmed = true;
    }

    /// <summary>
    /// Get cache statistics
    /// </summary>
    public IndexStats GetIndexStats()
    {
        var indexedMembers = 0;
        if (MemberIndexReady && _peFile != null)
        {
            var md = _peFile.Metadata;
            indexedMembers = TypeCount + md.MethodDefinitions.Count + md.FieldDefinitions.Count + md.PropertyDefinitions.Count + md.EventDefinitions.Count;
        }

        return new IndexStats(
            TypeIndexReady,
            NamespaceIndexReady,
            MemberIndexReady,
            TypeCount,
            NamespaceCount,
            indexedMembers);
    }

    /// <summary>
    /// Update decompiler settings
    /// </summary>
    public void UpdateSettings(DecompilerSettings settings)
    {
        _lock.EnterWriteLock();
        try
        {
            if (!IsLoaded) return;
            var settingsSnapshot = CloneSettings(settings);
            _settings = CloneSettings(settingsSnapshot);
            _decompiler = new CSharpDecompiler(_compilation!, settingsSnapshot);
            Interlocked.Increment(ref _contextVersion);
            Interlocked.Exchange(ref _loadId, Interlocked.Increment(ref s_nextLoadId));
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Unload the current assembly without disposing the manager instance.
    /// This keeps the singleton service reusable for subsequent loads.
    /// </summary>
    public void UnloadAssembly()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AssemblyContextManager));

        _lock.EnterWriteLock();
        try
        {
            DisposeContext();
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    internal static string ResolveAssemblyPath(string gameDir, string assemblyFile)
    {
        // If absolute path provided, use it
        if (Path.IsPathRooted(assemblyFile))
            return assemblyFile;

        // Try direct path in gameDir
        var assemblyPath = Path.Combine(gameDir, assemblyFile);
        if (File.Exists(assemblyPath))
            return assemblyPath;

        // Generate Unity data directory patterns
        var gameBaseName = Path.GetFileNameWithoutExtension(gameDir);
        var unityDataPatterns = new[]
        {
            // Standard Unity patterns
            new[] { "Managed" },
            new[] { "Data", "Managed" },
            new[] { $"{gameBaseName}_Data", "Managed" },

            // Platform-specific Unity patterns
            new[] { $"{gameBaseName}Win64_Data", "Managed" },
            new[] { $"{gameBaseName}Win32_Data", "Managed" },
            new[] { $"{gameBaseName}Linux_Data", "Managed" },
            new[] { $"{gameBaseName}Mac_Data", "Managed" },

            // Alternative Unity patterns
            new[] { $"{gameBaseName}x64_Data", "Managed" },
            new[] { $"{gameBaseName}x86_Data", "Managed" },

            // Unity standalone builds (macOS)
            new[] { "Contents", "Resources", "Data", "Managed" },

            // UWP builds
            new[] { "Package", "Managed" }
        };

        // Try all Unity path patterns
        foreach (var segments in unityDataPatterns)
        {
            var path = Path.Combine(new[] { gameDir }.Concat(segments).Append(assemblyFile).ToArray());
            if (File.Exists(path))
                return path;
        }

        // Return original path if not found (will throw FileNotFoundException later)
        return assemblyPath;
    }

    private ConcurrentDictionary<string, ITypeDefinition> BuildTypeByNameIndex()
    {
        var index = new ConcurrentDictionary<string, ITypeDefinition>();
        if (!IsLoaded) return index;

        // FullName and Name omit generic arity; lowest arity first makes a plain name mean the non-generic type.
        foreach (var type in _compilation!.MainModule.TypeDefinitions.OrderBy(type => type.TypeParameters.Count))
        {
            index.TryAdd(type.ReflectionName, type);
            index.TryAdd(type.FullName, type);
            index.TryAdd(type.Name, type);
        }
        return index;
    }

    private ConcurrentDictionary<string, List<ITypeDefinition>> BuildTypesByNamespaceIndex()
    {
        var index = new ConcurrentDictionary<string, List<ITypeDefinition>>();
        if (!IsLoaded) return index;

        foreach (var type in _compilation!.MainModule.TypeDefinitions)
        {
            var ns = type.Namespace ?? "";
            index.AddOrUpdate(ns, new List<ITypeDefinition> { type }, (_, list) => { list.Add(type); return list; });
        }
        return index;
    }

    private HashSet<string> BuildNamespacesIndex()
    {
        if (!IsLoaded) return new HashSet<string>();

        return _compilation!.MainModule.TypeDefinitions
            .Select(t => t.Namespace)
            .Where(ns => !string.IsNullOrEmpty(ns))
            .ToHashSet()!;
    }

    private void AddUnitySearchPaths(OwnedAssemblyResolver resolver, string gameDir)
    {
        // Generate Unity data directory patterns for dependency resolution
        var gameBaseName = Path.GetFileNameWithoutExtension(gameDir);
        var unityDataPatterns = new[]
        {
            // Standard Unity patterns
            new[] { "Managed" },
            new[] { "MonoBleedingEdge", "lib", "mono", "4.0" },
            new[] { "Data", "Managed" },
            new[] { "Data", "MonoBleedingEdge", "lib", "mono", "4.0" },
            new[] { $"{gameBaseName}_Data", "Managed" },

            // Platform-specific Unity patterns
            new[] { $"{gameBaseName}Win64_Data", "Managed" },
            new[] { $"{gameBaseName}Win32_Data", "Managed" },
            new[] { $"{gameBaseName}Linux_Data", "Managed" },
            new[] { $"{gameBaseName}Mac_Data", "Managed" },

            // Alternative Unity patterns
            new[] { $"{gameBaseName}x64_Data", "Managed" },
            new[] { $"{gameBaseName}x86_Data", "Managed" },

            // Unity standalone builds (macOS)
            new[] { "Contents", "Resources", "Data", "Managed" },

            // UWP builds
            new[] { "Package", "Managed" }
        };

        // Add all existing Unity search directories
        foreach (var segments in unityDataPatterns)
        {
            var path = Path.Combine(new[] { gameDir }.Concat(segments).ToArray());
            if (Directory.Exists(path))
                resolver.AddSearchDirectory(path);
        }
    }

    private void EnsureLoaded()
    {
        if (!IsLoaded)
            throw new InvalidOperationException("No assembly is loaded. Call LoadAssembly first.");
    }

    private static PEFile CreatePEFile(string assemblyPath)
    {
        return new PEFile(assemblyPath, AssemblyLoadOptions, MetadataReaderOptions.Default);
    }

    private static DecompilerSettings CreateDefaultDecompilerSettings()
    {
        return new DecompilerSettings
        {
            UsingDeclarations = true,
            ShowXmlDocumentation = true,
            NamedArguments = true,
            MakeAssignmentExpressions = true,
            AlwaysUseBraces = true,
            RemoveDeadCode = true,
            IntroduceIncrementAndDecrement = true
        };
    }

    private static DecompilerSettings CloneSettings(DecompilerSettings settings)
    {
        return new DecompilerSettings
        {
            UsingDeclarations = settings.UsingDeclarations,
            ShowXmlDocumentation = settings.ShowXmlDocumentation,
            NamedArguments = settings.NamedArguments,
            MakeAssignmentExpressions = settings.MakeAssignmentExpressions,
            AlwaysUseBraces = settings.AlwaysUseBraces,
            RemoveDeadCode = settings.RemoveDeadCode,
            IntroduceIncrementAndDecrement = settings.IntroduceIncrementAndDecrement
        };
    }

    private void DisposeContext()
    {
        Interlocked.Increment(ref _contextVersion);
        _decompiler = null;
        _settings = null;
        _compilation = null;
        _peFile?.Dispose();
        _peFile = null;
        _resolver?.Dispose();
        _resolver = null;
        AssemblyPath = null;
        Mvid = null;
        IsReferenceAssembly = false;
        LoadedAtUtc = null;

        // Recreate lazy indexes to reset them
        InitializeLazyIndexes();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _lock.EnterWriteLock();
            try
            {
                DisposeContext();
                _disposed = true;
            }
            finally
            {
                _lock.ExitWriteLock();
                _lock.Dispose();
            }
        }
    }
}

/// <summary>
/// Index statistics
/// </summary>
public record IndexStats(bool TypeIndexReady, bool NamespaceIndexReady, bool MemberIndexReady, int TypeCount,
    int NamespaceCount, int IndexedMemberCount);
