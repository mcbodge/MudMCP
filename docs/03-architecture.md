# Architecture

This document provides a deep technical dive into the Mud MCP architecture, including component design, data flow, and implementation details.

## Table of Contents

- [System Architecture](#system-architecture)
  - [Entry Point Routing](#entry-point-routing)
- [Layer Design](#layer-design)
- [Core Components](#core-components)
- [Data Flow](#data-flow)
- [Domain Models](#domain-models)
- [MCP Protocol Implementation](#mcp-protocol-implementation)
- [Roslyn Parsing Pipeline](#roslyn-parsing-pipeline)
- [Caching Strategy](#caching-strategy)
  - [CLI Index Store](#cli-index-store)
- [Aspire Integration](#aspire-integration)

---

## System Architecture

### High-Level Overview

```
┌─────────────────────────────────────────────────────────────────────────┐
│                            MCP Clients                                   │
│    ┌──────────────┐    ┌──────────────┐    ┌──────────────┐            │
│    │GitHub Copilot│    │Claude Desktop│    │ MCP Inspector│            │
│    └──────────────┘    └──────────────┘    └──────────────┘            │
└─────────────────────────────────────────────────────────────────────────┘
                │ JSON-RPC over HTTP/stdio            │
                ▼                                     ▼
┌─────────────────────────────────────────────────────────────────────────┐
│                            Mud MCP Server                                │
│  ┌─────────────────────────────────────────────────────────────────┐   │
│  │                    Transport Layer                                │   │
│  │              HTTP Transport │ stdio Transport                     │   │
│  └─────────────────────────────────────────────────────────────────┘   │
│                                 │                                       │
│  ┌─────────────────────────────────────────────────────────────────┐   │
│  │                    MCP Protocol Handler                          │   │
│  │         Tool Registration │ Request Routing │ Response Format    │   │
│  └─────────────────────────────────────────────────────────────────┘   │
│                                 │                                       │
│  ┌─────────────────────────────────────────────────────────────────┐   │
│  │                       Tool Layer                                  │   │
│  │  ComponentListTools │ ComponentDetailTools │ ComponentSearchTools│   │
│  │  ComponentExampleTools │ ApiReferenceTools                       │   │
│  └─────────────────────────────────────────────────────────────────┘   │
│                                 │                                       │
│  ┌─────────────────────────────────────────────────────────────────┐   │
│  │                     Service Layer                                 │   │
│  │                    ComponentIndexer                               │   │
│  │        IVersionCacheManager │ IGitRepositoryService              │   │
│  └─────────────────────────────────────────────────────────────────┘   │
│                                 │                                       │
│  ┌─────────────────────────────────────────────────────────────────┐   │
│  │                     Parsing Layer                                 │   │
│  │  SemanticComponentParser │ RazorDocParser │ ExampleExtractor      │   │
│  │  MenuCategoryParser │ XmlDocParser (degraded fallback)            │   │
│  └─────────────────────────────────────────────────────────────────┘   │
│                                 │                                       │
│  ┌─────────────────────────────────────────────────────────────────┐   │
│  │                  Infrastructure Layer                             │   │
│  │              GitRepositoryService (LibGit2Sharp)                  │   │
│  │                     File System │ Memory Cache                    │   │
│  └─────────────────────────────────────────────────────────────────┘   │
└─────────────────────────────────────────────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────────────┐
│                     MudBlazor Repository                                 │
│                    (Cloned from GitHub)                                  │
│   src/MudBlazor/Components/  │  src/MudBlazor.Docs/Pages/Components/   │
└─────────────────────────────────────────────────────────────────────────┘
```

---

### Entry Point Routing

```text
muddocs args -> Program.cs: CliApp.IsCliInvocation(args)
  +-- true -> CliApp.RunAsync -> CliArgs -> CliCommands
  |             -> IndexStore (~/.muddocs/v9.0.0/store/*.json)
  |             -> CompactFormatter | Tools.Render* | CliJsonContext -> stdout
  |             index -> McpServerHost.RegisterCoreServices
  |                   -> ComponentIndexer.BuildIndexAsync -> index.json + store/
  +-- false -> McpServerHost.RunAsync
                +-- --stdio -> Generic Host + MCP stdio
                +-- default or --http -> WebApplication + MCP HTTP
                       -> /mcp, /health, /health/ready, /health/live
                IndexInitializationService -> ComponentIndexer -> store/
```

CLI routing applies when the first argument is `help`, `--help` or `-h`, or
starts with neither `-` nor `/` and contains no `=`. No arguments show CLI help
unless `MUDBLAZOR_VERSION` is set (IIS-style hosting), which stays on the MCP
path. `--stdio`, `--http`, `--version`, `--urls`, host `key=value` and `/key`
always stay on the MCP path.
`--http` explicitly selects the existing default transport; combining it with
`--stdio` is an error before version resolution.

`Program.cs` contains only the routing expression. Keeping host bootstrap
separate means compiling Main does not load ASP.NET Core, MCP, Roslyn or
LibGit2Sharp. Query commands construct no host, service collection,
configuration or logger factory; only `index` composes the indexing services.
The package and executable remain shared. See [CLI Mode](11-cli.md).

---

## Layer Design

### Transport Layer

Supports two transport mechanisms:

| Transport | Use Case | Configuration |
|-----------|----------|---------------|
| **HTTP** | Web-based clients, MCP Inspector | Default on port 8000 |
| **stdio** | CLI clients, Claude Desktop | `--stdio` flag |

```csharp
if (useStdio)
{
    builder.Services.AddMcpServer(options => { /* ... */ })
        .WithStdioServerTransport()
        .WithToolsFromAssembly();
}
else
{
    builder.Services.AddMcpServer(options => { /* ... */ })
        .WithHttpTransport()
        .WithToolsFromAssembly();
}
```

### MCP Protocol Handler

The `ModelContextProtocol.AspNetCore` package handles:
- JSON-RPC message parsing
- Tool discovery and registration
- Request routing to tool methods
- Response serialization

### Tool Layer

Static methods decorated with MCP attributes:

```csharp
[McpServerToolType]
public sealed class ComponentListTools
{
    [McpServerTool(Name = "list_components")]
    [Description("Lists all available MudBlazor components.")]
    public static async Task<string> ListComponentsAsync(
        IComponentIndexer indexer,           // DI injected
        ILogger<ComponentListTools> logger,  // DI injected
        [Description("Optional category filter")]
        string? category = null,             // Tool parameter
        CancellationToken cancellationToken = default)
    {
        // Implementation
    }
}
```

### Service Layer

Business logic and data management:

| Service | Responsibility |
|---------|----------------|
| `IComponentIndexer` | Builds and queries the component index |
| `IVersionCacheManager` | LRU cache of per-version repo clones and indexes |
| `IGitRepositoryService` | Manages Git operations |

### Parsing Layer

Roslyn-based source code analysis:

| Parser | Input | Output |
|--------|-------|--------|
| `SemanticComponentParser` | `src/MudBlazor/**/*.cs` (one reference-free `CSharpCompilation`) | Components and enums from type symbols: full base-chain member merge, partial-class merge, `<inheritdoc/>` resolution |
| `XmlDocParser` | `.cs` files | Degraded fallback (own-declared members only) when a component's type symbol can't be resolved |
| `RazorDocParser` | `*Page.razor` files | Descriptions, sections |
| `ExampleExtractor` | `*Example.razor` files | Code examples |
| `MenuCategoryParser` | `MudBlazor.Docs/Services/Menu/MenuService.cs` | Menu-derived category assignments |

---

## Core Components

### ComponentIndexer

The central service that coordinates all documentation operations:

MCP and CLI share pure `ComponentQueries` algorithms: search score ties are
broken by component name (ordinal-ignore-case), and same-category siblings are
inserted in name order before the related-results limit of 10. This makes tied
results deterministic; their order can differ from older releases.

```csharp
public sealed class ComponentIndexer : IComponentIndexer
{
    // In-memory indexes
    private readonly ConcurrentDictionary<string, ComponentInfo> _components;
    private readonly ConcurrentDictionary<string, ApiReference> _apiReferences;
    
    // State
    public bool IsIndexed { get; }
    public DateTimeOffset? LastIndexed { get; }
    
    // Operations
    public Task BuildIndexAsync(CancellationToken ct);
    public Task<ComponentInfo?> GetComponentAsync(string name, CancellationToken ct);
    public Task<IReadOnlyList<ComponentInfo>> SearchComponentsAsync(...);
}
```

**Index Building Process:**

```
┌──────────────────┐
│ EnsureRepository │─────▶ Clone or update Git repo
└────────┬─────────┘
         │
┌────────▼─────────┐
│InitializeCategories│─────▶ Load known category mappings
└────────┬─────────┘
         │
┌────────▼─────────┐
│  IndexComponents │─────▶ Parse all Mud*.cs files
└────────┬─────────┘
         │
┌────────▼─────────┐
│IndexDocumentation│─────▶ Parse *Page.razor files
└────────┬─────────┘
         │
┌────────▼─────────┐
│   IndexExamples  │─────▶ Parse *Example.razor files
└────────┬─────────┘
         │
┌────────▼─────────┐
│   Index Ready    │─────▶ ~85 components indexed
└──────────────────┘
```

### GitRepositoryService

Manages the MudBlazor repository clone:

```csharp
public sealed class GitRepositoryService : IGitRepositoryService
{
    public string RepositoryPath { get; }
    public bool IsAvailable { get; }
    public string? CurrentCommitHash { get; }
    
    public Task<bool> EnsureRepositoryAsync(CancellationToken ct);
    public Task ForceRefreshAsync(CancellationToken ct);
}
```

**Key behaviors:**
- Clones on first run if repository doesn't exist
- Fetches and hard resets to remote branch on updates
- Uses `LibGit2Sharp` for native Git operations
- Thread-safe with `SemaphoreSlim`

---

## Data Flow

### Tool Invocation Flow

```
┌─────────┐  JSON-RPC   ┌───────────┐  Method Call  ┌──────────┐
│ Client  │────────────▶│MCP Handler│──────────────▶│Tool Class│
└─────────┘             └───────────┘               └────┬─────┘
                                                         │ DI
                                                   ┌─────▼─────┐
                                                   │ Indexer   │
                                                   └─────┬─────┘
                                                         │ Query
                                                   ┌─────▼─────┐
                                                   │In-Memory  │
                                                   │  Index    │
                                                   └─────┬─────┘
                                                         │ Format
                                                   ┌─────▼─────┐
                                                   │ Markdown  │
                                                   │  Output   │
                                                   └─────┬─────┘
                                                         │
┌─────────┐  JSON-RPC   ┌───────────┐  Return      ┌────▼─────┐
│ Client  │◀────────────│MCP Handler│◀─────────────│  Result  │
└─────────┘             └───────────┘              └──────────┘
```

### Index Building Flow

```
┌──────────────────────────────────────────────────────────────┐
│                     Repository                                │
│  src/MudBlazor/Components/                                   │
│    Button/MudButton.razor.cs ───┐                            │
│    TextField/MudTextField.cs ───┼─▶ XmlDocParser             │
│    ...                       ───┘                             │
│                                                               │
│  src/MudBlazor.Docs/Pages/Components/                        │
│    Button/ButtonPage.razor ─────┐                            │
│    Button/ButtonBasicExample.razor ─┼─▶ RazorDocParser       │
│    ...                          ─┘    ExampleExtractor       │
└──────────────────────────────────────────────────────────────┘
                        │
                        ▼
┌──────────────────────────────────────────────────────────────┐
│                   ComponentIndexer                            │
│  ┌─────────────────────────────────────────────────────────┐ │
│  │ ConcurrentDictionary<string, ComponentInfo>              │ │
│  │   "MudButton" → ComponentInfo(...)                       │ │
│  │   "MudTextField" → ComponentInfo(...)                    │ │
│  │   ...                                                    │ │
│  └─────────────────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────────────┘
```

---

## Domain Models

All models are immutable C# records:

### ComponentInfo

```csharp
public sealed record ComponentInfo(
    string Name,                              // "MudButton"
    string Namespace,                         // "MudBlazor"
    string Summary,                           // "A Material Design button"
    string? Description,                      // Extended description
    string? Category,                         // "Buttons"
    string? BaseType,                         // "MudBaseButton"
    IReadOnlyList<ComponentParameter> Parameters,
    IReadOnlyList<ComponentEvent> Events,
    IReadOnlyList<ComponentMethod> Methods,
    IReadOnlyList<ComponentExample> Examples,
    IReadOnlyList<string> RelatedComponents,
    string? DocumentationUrl,
    string? SourceUrl
);
```

### ComponentParameter

```csharp
public sealed record ComponentParameter(
    string Name,           // "Color"
    string Type,           // "Color"
    string? Description,   // "The color of the button"
    string? DefaultValue,  // "Color.Default"
    bool IsRequired,       // false
    bool IsCascading,      // false
    string? Category       // "Appearance"
);
```

### Model Hierarchy

```
ComponentInfo
├── Parameters: List<ComponentParameter>
├── Events: List<ComponentEvent>
├── Methods: List<ComponentMethod>
│   └── Parameters: List<MethodParameter>
└── Examples: List<ComponentExample>
    └── Features: List<string>

ComponentCategory
└── ComponentNames: List<string>

ApiReference
├── Members: List<ApiMember>
└── EnumValues: List<EnumValue>
```

---

## MCP Protocol Implementation

### Tool Registration

Tools are discovered automatically via reflection:

```csharp
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new()
    {
        Name = "MudBlazor Documentation Server",
        Version = "1.0.0"
    };
})
.WithHttpTransport()
.WithToolsFromAssembly();  // Scans for [McpServerToolType]
```

### Tool Attributes

```csharp
[McpServerToolType]        // Marks class as containing tools
[McpServerTool(Name = "tool_name")]  // Marks method as a tool
[Description("...")]       // Used by LLMs to understand the tool
```

### Parameter Injection

Tools can inject services and receive parameters:

```csharp
public static async Task<string> MyToolAsync(
    // DI-injected services (no attributes needed)
    IComponentIndexer indexer,
    ILogger<MyTools> logger,
    
    // Tool parameters (require [Description])
    [Description("The component name")]
    string componentName,
    
    [Description("Max results (default: 10)")]
    int maxResults = 10,
    
    // CancellationToken (automatically populated)
    CancellationToken cancellationToken = default)
```

### Error Handling

Use `McpException` for protocol-level errors:

```csharp
if (component is null)
{
    throw new McpException(
        $"Component '{name}' not found. Use 'list_components' to see available components.");
}
```

---

## Roslyn Parsing Pipeline

### XmlDocParser

Extracts component metadata from C# source:

```csharp
public ComponentParseResult? ParseSourceCode(string sourceCode, string filePath)
{
    // 1. Parse syntax tree
    var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
    var root = syntaxTree.GetRoot();
    
    // 2. Find public class
    var classDeclaration = root.DescendantNodes()
        .OfType<ClassDeclarationSyntax>()
        .FirstOrDefault(c => c.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)));
    
    // 3. Extract XML documentation
    var xmlDoc = ExtractXmlDocumentation(classDeclaration);
    
    // 4. Extract parameters ([Parameter] attributed properties)
    var parameters = ExtractParameters(classDeclaration);
    
    // 5. Extract events (EventCallback properties)
    var events = ExtractEvents(classDeclaration);
    
    // 6. Extract public methods
    var methods = ExtractPublicMethods(classDeclaration);
    
    return new ComponentParseResult { /* ... */ };
}
```

### Parameter Detection

```csharp
// Looks for [Parameter] or [CascadingParameter] attributes
var hasParameterAttribute = property.AttributeLists
    .SelectMany(al => al.Attributes)
    .Any(a => a.Name.ToString() is "Parameter" or "CascadingParameter");
```

### Event Detection

```csharp
// Looks for EventCallback or EventCallback<T> types with [Parameter]
var typeName = property.Type.ToString();
if (typeName.StartsWith("EventCallback") && hasParameterAttribute)
{
    // Extract event args type from generic
    var eventArgsType = ExtractGenericArgument(typeName);
}
```

---

## Caching Strategy

### CLI Index Store

Alongside the unchanged schema-6 `index.json`, each version has a `store/`:

| File | Contents |
| --- | --- |
| `manifest.json` | Store schema 1, MudBlazor version, UTC build time, component/enum counts, three parsing options |
| `catalog.json` | Name-sorted components with example Razor and C# code removed |
| `components/<lowercase-name>.json` | One full component, including examples |
| `enums.json` | Name-sorted enums |

API references are derived rather than duplicated. Every full index build
writes the store; a cached load writes it if the manifest is absent, its schema
differs from `IndexStore.SchemaVersion`, or its version differs from the request.
Existing caches therefore migrate on MCP startup or explicit `muddocs index`.

Writes serialize into a unique temporary sibling directory, then rename the
old store aside and the new directory into place. A reader sees a complete old
or new store, or briefly no store (CLI exit 3), never a partial publication.
Write failures are warned on stderr without failing the MCP index build.

`IndexStoreJsonContext` and `CliJsonContext` use source-generated metadata:
minified camelCase JSON, default values omitted, synchronous `File.ReadAllBytes`
and typed span deserialization on the query path. Single-component queries read
the manifest and one component file (v9.0.0 median 4,525 bytes, p95 34,826,
max 111,853). Enum queries read 42,130 bytes; catalog-based search, list,
categories and related read 695,438 bytes, not the 2,360,116-byte minified
monolithic index. These are measured v9.0.0 sizes, not fixed schema limits.
See [CLI cache paths and lifecycle](11-cli.md#indexing).

### In-Memory Index

The primary cache is the `ConcurrentDictionary` in `ComponentIndexer`:

```csharp
private readonly ConcurrentDictionary<string, ComponentInfo> _components;
```

**Characteristics:**
- Thread-safe for concurrent reads
- Rebuilt on server restart
- ~85 components, minimal memory footprint

---

## Aspire Integration

### ServiceDefaults

The `MudDocs.ServiceDefaults` project provides:

```csharp
public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder)
{
    builder.ConfigureOpenTelemetry();      // Metrics, traces, logs
    builder.AddDefaultHealthChecks();      // Health endpoints
    builder.Services.AddServiceDiscovery(); // Service mesh support
    builder.Services.ConfigureHttpClientDefaults(http =>
    {
        http.AddStandardResilienceHandler(); // Retry policies
        http.AddServiceDiscovery();
    });
    return builder;
}
```

### AppHost

Orchestration via Aspire:

```csharp
var builder = DistributedApplication.CreateBuilder(args);
builder.AddDotnetProject("muddocs", "../MudDocs/MudDocs.csproj");
builder.Build().Run();
```

### OpenTelemetry

Automatic instrumentation:
- **Metrics**: ASP.NET Core, HTTP client, runtime
- **Traces**: Request traces with spans
- **Logs**: Structured logging to OTLP

Export to OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

---

## Health Checks

### Custom Health Check

```csharp
public class IndexerHealthCheck : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken)
    {
        if (!_indexer.IsIndexed)
            return HealthCheckResult.Degraded("Index not yet built");
        
        var components = await _indexer.GetAllComponentsAsync(cancellationToken);
        
        if (components.Count == 0)
            return HealthCheckResult.Degraded("Index is empty");
        
        return HealthCheckResult.Healthy(
            $"Index contains {components.Count} components",
            data: new Dictionary<string, object>
            {
                ["componentCount"] = components.Count,
                ["lastIndexed"] = _indexer.LastIndexed
            });
    }
}
```

### Endpoints

| Endpoint | Purpose |
|----------|---------|
| `/health` | Overall health (all checks) |
| `/health/ready` | Readiness (index built) |
| `/health/live` | Liveness (server running) |

---

## Next Steps

- [Best Practices](./04-best-practices.md) — Design patterns and implementation practices
- [Tools Reference](./05-tools-reference.md) — Detailed tool documentation
- [Configuration](./06-configuration.md) — All configuration options
