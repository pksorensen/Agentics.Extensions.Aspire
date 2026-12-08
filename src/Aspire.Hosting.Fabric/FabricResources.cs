using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;

namespace Aspire.Hosting;

/// <summary>
/// A Fabric / Power BI tenant as an AppHost sees it: the service the apps query. A logical resource: under
/// <c>aspire publish</c>/<c>deploy</c> it is the real service (<c>api.powerbi.com</c>, <c>api.fabric.microsoft.com</c>),
/// and under <c>aspire start</c> with <c>RunAsEmulator</c> a local emulator (<c>{name}-emulator</c>) answers in its place.
/// </summary>
public sealed class FabricResource(string name) : Resource(name), IResourceWithWaitSupport
{
    public const string HttpEndpointName = "http";
    public const string PowerBiApiUrl = "https://api.powerbi.com/v1.0/myorg";
    public const string FabricApiUrl = "https://api.fabric.microsoft.com/v1";
    public const string PowerBiScope = "https://analysis.windows.net/powerbi/api/.default";

    public List<FabricWorkspaceResource> Workspaces { get; } = [];

    /// <summary>The emulator, under <c>RunAsEmulator</c> in run mode; otherwise null.</summary>
    public FabricEmulator? Emulator { get; internal set; }

    public bool IsEmulated => Emulator is not null;

    internal List<ParameterResource> GeneratedParameters { get; } = [];
}

/// <summary>A workspace. Its id is stable across runs under the emulator, and a parameter (<c>{name}-id</c>) when published.</summary>
public sealed class FabricWorkspaceResource(string name, string displayName, FabricResource parent)
    : Resource(name), IResourceWithParent<FabricResource>
{
    public FabricResource Parent { get; } = parent;
    public string DisplayName { get; } = displayName;
    public string Description { get; set; } = "";

    /// <summary>The id the emulator gives the workspace.</summary>
    public string EmulatedId => FabricExtensions.StableGuid($"fabric-workspace:{Parent.Name}:{Name}").ToString();

    /// <summary>The real workspace's id, under publish.</summary>
    public ParameterResource? IdParameter { get; internal set; }

    public List<FabricMember> Members { get; } = [];
    public List<FabricSemanticModelResource> Models { get; } = [];
}

/// <summary>A semantic model (a Power BI dataset): its definition, and under the emulator its data.</summary>
public sealed class FabricSemanticModelResource(string name, string displayName, string? source, FabricWorkspaceResource parent)
    : Resource(name), IResourceWithParent<FabricWorkspaceResource>
{
    public FabricWorkspaceResource Parent { get; } = parent;
    public string DisplayName { get; } = displayName;

    /// <summary>The model's definition, absolute: a <c>.pbip</c>, a <c>*.SemanticModel</c> folder, a <c>.pbit</c> or a <c>model.bim</c>.</summary>
    public string? Source { get; } = source;

    /// <summary>A folder of CSV files, one per table and named after it.</summary>
    public string? SeedData { get; internal set; }

    /// <summary>How many fact rows the emulator generates for the tables the CSVs leave empty.</summary>
    public int? GeneratedRows { get; internal set; }

    public int Seed { get; internal set; } = 42;

    public string EmulatedId => FabricExtensions.StableGuid($"fabric-model:{Parent.Parent.Name}:{Parent.Name}:{Name}").ToString();

    public ParameterResource? IdParameter { get; internal set; }
}

/// <summary>A workspace role assignment: a person by email, or an app or managed identity by client id.</summary>
public sealed record FabricMember(string Principal, string? ObjectId, string Role, string Kind, string? DisplayName = null);

/// <summary>Workspace roles, as Power BI names them.</summary>
public static class FabricRoles
{
    public const string Admin = "Admin";
    public const string Member = "Member";
    public const string Contributor = "Contributor";
    public const string Viewer = "Viewer";
}

/// <summary>How the Fabric emulator runs under <c>RunAsEmulator</c>.</summary>
public sealed class FabricEmulatorOptions
{
    /// <summary>A fixed host port, published without the Aspire proxy: the browser and the tenant's sign-in redirect use it.</summary>
    public int? HostPort { get; set; }

    /// <summary>The address the browser and apps use, if not <c>http://localhost:{HostPort}</c>.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Where models, rows and uploads are kept between runs. Default <c>.local/fabric/{name}</c> beside the AppHost.</summary>
    public string? DataDir { get; set; }

    /// <summary>Run <c>Fabric.Emulator</c> from source as a .NET project. Relative to the AppHost.</summary>
    public string? SourceProject { get; set; }

    /// <summary>Build the image from a checkout of this repository instead of pulling it.</summary>
    public string? DockerfileContext { get; set; }
    public string DockerfilePath { get; set; } = "src/Fabric.Emulator/Dockerfile";
    public string Image { get; set; } = FabricExtensions.DefaultImage;
    public string? Tag { get; set; }
}

/// <summary>The emulator behind a <see cref="FabricResource"/> in this run.</summary>
public sealed class FabricEmulator
{
    internal FabricEmulator(IResourceBuilder<IResourceWithEndpoints> runner, FabricEmulatorOptions options, string dataDir, bool container)
    {
        Runner = runner;
        Options = options;
        DataDir = dataDir;
        IsContainer = container;
    }

    public IResourceBuilder<IResourceWithEndpoints> Runner { get; }
    public FabricEmulatorOptions Options { get; }
    public string DataDir { get; }
    public bool IsContainer { get; }
    public IResourceBuilder<MicrosoftTenantResource>? Tenant { get; internal set; }
    internal string? SignInClientId { get; set; }
    internal string? SignInClientSecret { get; set; }

    public EndpointReference Endpoint => Runner.GetEndpoint(FabricResource.HttpEndpointName);

    /// <summary>The emulator's address: the pinned public URL, or its endpoint.</summary>
    public ReferenceExpression Url =>
        Options.PublicUrl is { } u ? ReferenceExpression.Create($"{u.TrimEnd('/')}")
        : Options.HostPort is { } p ? ReferenceExpression.Create($"http://localhost:{p.ToString(System.Globalization.CultureInfo.InvariantCulture)}")
        : ReferenceExpression.Create($"{Endpoint}");
}
