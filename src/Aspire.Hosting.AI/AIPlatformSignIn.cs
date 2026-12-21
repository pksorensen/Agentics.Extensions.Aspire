using System.Security.Cryptography;
using System.Text;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;

namespace Aspire.Hosting
{
    /// <summary>Options for <see cref="AIPlatformSignInExtensions.WithSignIn"/>.</summary>
    public sealed class AIPlatformSignInOptions
    {
        /// <summary>Client id (a GUID) of the public app registration developer tools sign in with
        /// (discovery <c>auth.clientId</c>). Default: derived from the tenant id and the platform name.</summary>
        public string? CliClientId { get; set; }

        /// <summary>Client id (a GUID) of the public app registration the browser portal signs in with.
        /// Default: derived like <see cref="CliClientId"/>.</summary>
        public string? PortalClientId { get; set; }

        /// <summary>Application ID URI of the platform's API: the audience of L2 tokens and the prefix of
        /// its scopes. Default <c>api://{platform host:port}/ai</c>.</summary>
        public string? Audience { get; set; }

        /// <summary>The app role (on the tenant's users, see <c>AddUser</c>) that makes a person a platform admin.</summary>
        public string AdminRole { get; set; } = "Platform.Admin";

        /// <summary>How the platform's own pages name the sign-in, e.g. "Tangkraft sign-in".
        /// Default: the tenant's primary domain.</summary>
        public string? DisplayName { get; set; }

        /// <summary>The loopback redirect URIs registered for <see cref="CliClientId"/> at the tenant, each with a host and a
        /// port, for the code grant with PKCE, e.g. <c>http://localhost:51789</c>. Agent setup (spec §8.22) publishes
        /// exactly these strings and is not served without any. Empty by default: this package does not register them.</summary>
        public IList<string> LoopbackRedirectUris { get; } = [];
    }

    /// <summary>Brokered sign-in against a <c>MicrosoftTenant</c> emulator (spec §7.2, contracts C§3.5b).</summary>
    public static class AIPlatformSignInExtensions
    {
        /// <summary>
        /// People sign in to the platform at <paramref name="tenant"/>, the Entra emulator, instead of the
        /// built-in picker. The platform brokers the device flow (spec §7.2): <c>pks ai login</c> gets a
        /// code from the platform, the verification page sends the person to the tenant's sign-in page,
        /// and the tenant's own tokens come back. L2 accepts those tokens; the <see cref="AIPlatformSignInOptions.AdminRole"/>
        /// app role makes an admin.
        /// </summary>
        /// <remarks>
        /// Registers two public app registrations on the tenant (developer tools, and the portal) unless
        /// they exist, takes the platform's people from the tenant's <c>AddUser</c> calls (so
        /// <c>WithUser</c> cannot be combined with this), and makes the platform wait for the tenant.
        /// The tenant needs a fixed address (<c>MicrosoftTenantOptions.HostPort</c> or <c>PublicUrl</c>),
        /// because its issuer is compared byte for byte.
        /// </remarks>
        public static IResourceBuilder<AIGatewayResource> WithSignIn(this IResourceBuilder<AIGatewayResource> gateway,
            IResourceBuilder<MicrosoftTenantResource> tenant, Action<AIPlatformSignInOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(gateway);
            ArgumentNullException.ThrowIfNull(tenant);
            if (gateway.Resource.SignIn is not null)
                throw new InvalidOperationException($"WithSignIn was already called on '{gateway.Resource.Name}'.");
            if (gateway.Resource.Users.Count > 0)
                throw new InvalidOperationException(
                    $"'{gateway.Resource.Name}' has WithUser people and a sign-in tenant. With WithSignIn, people come from the tenant: use AddUser on '{tenant.Resource.Name}'.");

            var options = new AIPlatformSignInOptions();
            configure?.Invoke(options);
            var issuer = tenant.GetIssuer(); // throws when the tenant has no fixed address
            var platformName = gateway.Resource.Options?.Name ?? gateway.Resource.Name;
            var cli = options.CliClientId ?? DerivedClientId(tenant.Resource.TenantId, gateway.Resource.Name, "cli");
            var portal = options.PortalClientId ?? DerivedClientId(tenant.Resource.TenantId, gateway.Resource.Name, "portal");
            foreach (var (id, what) in new[] { (cli, nameof(options.CliClientId)), (portal, nameof(options.PortalClientId)) })
                if (!Guid.TryParse(id, out _)) throw new ArgumentException($"{what} '{id}' must be a GUID, as an Entra client id is.", nameof(configure));
            if (string.Equals(cli, portal, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The CLI and the portal need two app registrations with different client ids.", nameof(configure));
            if (options.Audience is { } audience && !audience.StartsWith("api://", StringComparison.Ordinal))
                throw new ArgumentException($"Audience '{audience}' must be an application ID URI (api://...).", nameof(configure));

            foreach (var uri in options.LoopbackRedirectUris)
                if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttp || !parsed.IsLoopback
                    || !uri.StartsWith($"http://{parsed.Host}:{parsed.Port}", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException($"Loopback redirect URI '{uri}' must be an http loopback address with a port, e.g. http://localhost:51789.", nameof(configure));

            Register(tenant, $"{platformName} · developer tools", cli);
            Register(tenant, $"{platformName} · Home", portal);

            gateway.Resource.SignIn = new AIPlatformSignInBinding(tenant.Resource, issuer, cli, portal,
                options.Audience?.TrimEnd('/'), options.AdminRole, options.DisplayName ?? tenant.Resource.PrimaryDomain, [.. options.LoopbackRedirectUris]);
            gateway.Resource.Dependencies.Add(tenant.Resource);
            if (gateway.Resource.Emulator is { } emulator && !emulator.Annotations.OfType<WaitAnnotation>().Any(w => ReferenceEquals(w.Resource, tenant.Resource)))
                emulator.Annotations.Add(new WaitAnnotation(tenant.Resource, WaitType.WaitUntilHealthy));
            return gateway;
        }

        private static void Register(IResourceBuilder<MicrosoftTenantResource> tenant, string displayName, string clientId)
        {
            if (tenant.Resource.Applications.Any(a => string.Equals(a.ClientId, clientId, StringComparison.OrdinalIgnoreCase))) return;
            tenant.AddPublicAppRegistration(displayName, clientId);
        }

        /// <summary>A stable GUID per tenant, platform and purpose, so client ids do not move between runs.</summary>
        internal static string DerivedClientId(string tenantId, string platform, string purpose)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"ai-platform/{tenantId.ToLowerInvariant()}/{platform}/{purpose}")).AsSpan(0, 16).ToArray();
            bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version nibble 8 (custom), as RFC 9562 allows
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
            return new Guid(bytes).ToString();
        }
    }
}

namespace Aspire.Hosting.AI
{
    /// <summary>What <c>WithSignIn</c> recorded on the gateway.</summary>
    internal sealed record AIPlatformSignInBinding(MicrosoftTenantResource Tenant, string Issuer, string CliClientId, string PortalClientId,
        string? Audience, string AdminRole, string DisplayName, IReadOnlyList<string> LoopbackRedirectUris)
    {
        /// <summary>The people the platform knows, from the tenant's directory. Admin = holds the admin role.
        /// Used for names and the demo user list; who is admin on L2 is decided by the token's <c>roles</c>.</summary>
        public List<AIPlatformUser> Users() =>
            Tenant.Users.Select(u => new AIPlatformUser(u.Email, u.DisplayName, u.Roles.Contains(AdminRole, StringComparer.Ordinal), JobTitle: u.JobTitle)).ToList();

        public AIPlatformSignInConfig ToConfig() => new(Issuer, CliClientId, PortalClientId, Audience, AdminRole, DisplayName,
            LoopbackRedirectUris: LoopbackRedirectUris.Count > 0 ? LoopbackRedirectUris : null);
    }
}
